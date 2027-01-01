using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent.Mac;

/// <summary>
/// The agent's part of a remote screen session on a Mac: who has to say yes, and passing messages between the server and
/// DeviceHaven Remote Screen. The rules are the same as on Windows; the app does only what it's told here.
/// </summary>
public static class MacRemoteScreen
{
    public const string NobodySignedIn = "Nobody is signed in to the Mac. Remote screen works once someone has signed in there.";
    public const string NotStarted = "The remote screen app didn't start on the Mac. Is it switched off in System Settings > Login Items?";
    // Shown as the reason the connection closed, which holds 123 bytes at most.
    public const string NotAllowed = "macOS doesn't allow it yet. A window on the Mac now shows what to switch on. Then connect again.";
    public const string Locked = "The Mac is locked. To connect anyway, allow remote screen at the sign-in screen in its group.";
    public const string AsksOnly = "This Mac only allows remote screen when someone at it says yes.";

    /// <summary>Says who's calling and hears what macOS allows and whether the screen is locked. Null when it doesn't answer.</summary>
    public static async Task<MacScreenState?> AskStateAsync(Stream app, string admin, CancellationToken ct)
    {
        await SendAsync(app, w => { w.WriteString("t", "start"); w.WriteString("admin", admin); }, ct).ConfigureAwait(false);
        using var answer = await WaitForAsync(app, "state", TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        return State(answer);
    }

    private static MacScreenState? State(JsonDocument? answer) => answer is null ? null : new(Is(answer, "screen"), Is(answer, "control"), Is(answer, "locked"));

    /// <summary>The next time the app says what macOS allows; null once its window is closed.</summary>
    public static async Task<MacScreenState?> NextStateAsync(Stream app, CancellationToken ct)
    {
        using var answer = await WaitForAsync(app, "state", TimeSpan.FromHours(1), ct).ConfigureAwait(false);
        return State(answer);
    }

    public static Task GuideAsync(Stream app, CancellationToken ct) => SendAsync(app, w => w.WriteString("t", "guide"), ct);

    /// <summary>Null when the session may start; otherwise why not.</summary>
    public static async Task<string?> PrepareAsync(Stream app, RemotePayload payload, bool scriptsAllowed, TimeSpan answerWithin, CancellationToken ct)
    {
        if (await AskStateAsync(app, payload.Admin, ct).ConfigureAwait(false) is not { } state) return NotStarted;
        MacScreenApp.LastState = state;
        if (!state.Screen)
        {
            await GuideAsync(app, ct).ConfigureAwait(false);
            return NotAllowed;
        }
        if (state.Locked)
        {
            if (!payload.AtSignIn && !payload.Unattended) return Locked;
            if (!scriptsAllowed) return AsksOnly;
        }
        else if (!payload.Unattended || !scriptsAllowed)   // a locked-down Mac always asks first
        {
            await SendAsync(app, w => { w.WriteString("t", "ask"); w.WriteBoolean("viewOnly", payload.ViewOnly); }, ct).ConfigureAwait(false);
            using var answer = await WaitForAsync(app, "answer", answerWithin, ct).ConfigureAwait(false);
            if (answer is null) return "Nobody answered the request at the Mac.";
            if (!Is(answer, "allow")) return "The person at the Mac said no.";
        }
        return null;
    }

    /// <summary>Starts the picture and passes messages both ways until either side leaves.</summary>
    public static async Task RelayAsync(Stream app, WebSocket socket, bool viewOnly, CancellationToken ct)
    {
        await SocketSendAsync("""{"t":"info","signin":false,"extras":true,"cad":false,"mac":true}""").ConfigureAwait(false);
        await SendAsync(app, w => { w.WriteString("t", "begin"); w.WriteBoolean("viewOnly", viewOnly); }, ct).ConfigureAwait(false);
        using var end = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var up = Task.Run(async () =>
        {
            try
            {
                while (await RemoteProtocol.ReadFrameAsync(app, end.Token).ConfigureAwait(false) is { } frame)
                    await socket.SendAsync(frame.Data, frame.Kind == RemoteProtocol.FrameText ? WebSocketMessageType.Text : WebSocketMessageType.Binary, true, end.Token).ConfigureAwait(false);
            }
            finally { await end.CancelAsync().ConfigureAwait(false); }
        }, CancellationToken.None);
        var down = Task.Run(async () =>
        {
            var buffer = new byte[64 * 1024];
            using var message = new MemoryStream();
            try
            {
                while (socket.State == WebSocketState.Open)
                {
                    message.SetLength(0);
                    WebSocketReceiveResult r;
                    do
                    {
                        r = await socket.ReceiveAsync(buffer, end.Token).ConfigureAwait(false);
                        if (r.MessageType == WebSocketMessageType.Close) return;
                        message.Write(buffer, 0, r.Count);
                    }
                    while (!r.EndOfMessage && message.Length < 65536);
                    // Only small text messages (clicks, keys, chat) go down to the Mac, and none that belong to the agent.
                    if (r.MessageType != WebSocketMessageType.Text || message.Length > 8192) continue;
                    var data = message.ToArray();
                    if (RemoteHost.KindOf(data) is null or "start" or "guide" or "ask" or "begin") continue;
                    await RemoteProtocol.WriteFrameAsync(app, RemoteProtocol.FrameText, data, end.Token).ConfigureAwait(false);
                }
            }
            finally { await end.CancelAsync().ConfigureAwait(false); }
        }, CancellationToken.None);
        try { await Task.WhenAll(up, down).ConfigureAwait(false); }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or InvalidDataException) { }

        Task SocketSendAsync(string json) => socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, ct);
    }

    private static async Task SendAsync(Stream app, Action<Utf8JsonWriter> write, CancellationToken ct)
    {
        using var bytes = new MemoryStream();
        await using (var w = new Utf8JsonWriter(bytes))
        {
            w.WriteStartObject();
            write(w);
            w.WriteEndObject();
        }
        await RemoteProtocol.WriteFrameAsync(app, RemoteProtocol.FrameText, bytes.ToArray(), ct).ConfigureAwait(false);
    }

    private static async Task<JsonDocument?> WaitForAsync(Stream app, string kind, TimeSpan within, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(within);
        try
        {
            while (await RemoteProtocol.ReadFrameAsync(app, limit.Token).ConfigureAwait(false) is { } frame)
                if (frame.Kind == RemoteProtocol.FrameText && RemoteHost.KindOf(frame.Data) == kind) return JsonDocument.Parse(frame.Data);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException) { }
        return null;
    }

    private static bool Is(JsonDocument m, string name) => m.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
