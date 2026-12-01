using System.IO.Pipes;
using System.Net.WebSockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent;

/// <summary>
/// Runs the PC's side of a remote screen session. The agent (a service)
/// can't see the user's screen, so the tray app in their session does the
/// capturing and clicking; the agent asks it, waits for the person's answer,
/// then joins the tray's pipe to the server's relay. Nothing is captured
/// until the person allows it, unless the PC's group is set to unattended.
/// </summary>
public sealed class RemoteHost(AgentStore store, ILogger log)
{
    public static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(75);
    private int _running;

    /// <summary>Wakes the tray apps so they see the request now, not at their next poll.</summary>
    public static Action WakeTray { get; set; } = () => { };

    public async Task<CommandResult> RunAsync(AgentCommand command, RemotePayload payload, CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        if (!OperatingSystem.IsWindows()) return Fail("Remote screen needs Windows.");
        if (Interlocked.Exchange(ref _running, 1) == 1) return await RefuseAsync("Another remote session is already running on this PC.").ConfigureAwait(false);
        try
        {
            if (payload.Unattended && !store.LoadConfig().ScriptsAllowed)
                payload = payload with { Unattended = false };   // a locked PC always asks first
            if (System.Diagnostics.Process.GetProcessesByName("DeviceHaven.Tray") is not { Length: > 0 } trays)
                return await RefuseAsync("Nobody is signed in to the PC (or the tray app isn't running).").ConfigureAwait(false);
            foreach (var t in trays) t.Dispose();

            store.Update(s => { s.RemoteRequest = new TrayRemoteRequest(payload.SessionId, payload.Admin, payload.ViewOnly, payload.Unattended); s.RemoteAnswer = null; });
            WakeTray();

            // Wait for the person at the PC (or the tray, when unattended) to answer.
            bool? allowed = null;
            var deadline = DateTimeOffset.UtcNow + AnswerTimeout;
            while (allowed is null && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(300, ct).ConfigureAwait(false);
                var s = store.ReadState();
                if (s.RemoteAnswer is { } answer && answer.SessionId == payload.SessionId) allowed = answer.Allow;
            }
            if (allowed != true)
                return await RefuseAsync(allowed == false ? "The person at the PC said no." : "Nobody answered the request at the PC.").ConfigureAwait(false);

            await BridgeAsync(payload, ct).ConfigureAwait(false);
            var minutes = Math.Max(1, (int)Math.Round((DateTimeOffset.UtcNow - started).TotalMinutes));
            return new CommandResult(command.Id, true, $"Remote session ended after {minutes} min", DateTimeOffset.UtcNow);
        }
        finally
        {
            store.Update(s => { if (s.RemoteRequest?.SessionId == payload.SessionId) s.RemoteRequest = null; });
            Interlocked.Exchange(ref _running, 0);
        }

        CommandResult Fail(string message) => new(command.Id, false, message, DateTimeOffset.UtcNow);

        async Task<CommandResult> RefuseAsync(string reason)
        {
            try
            {
                using var client = Client();
                await client.RefuseRemoteAsync(payload.SessionId, payload.Token, store.LoadToken()!, reason, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or ServerRejectedException) { }
            log.LogInformation("Remote session refused: {Reason}", reason);
            return Fail(reason);
        }
    }

    private ServerClient Client()
    {
        var config = store.LoadConfig();
        var url = store.ReadState().ActiveServerUrl ?? config.ServerUrl!;
        return new ServerClient(url, config.Fingerprint!);
    }

    /// <summary>Joins the tray's pipe to the server, both ways, until either end closes.</summary>
    [SupportedOSPlatform("windows")]
    private async Task BridgeAsync(RemotePayload payload, CancellationToken ct)
    {
        var config = store.LoadConfig();
        var url = store.ReadState().ActiveServerUrl ?? config.ServerUrl!;
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {store.LoadToken()}");
        socket.Options.SetRequestHeader("X-Remote-Token", payload.Token);
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        var fingerprint = config.Fingerprint!;
        socket.Options.RemoteCertificateValidationCallback = (_, cert, _, _) => Fingerprint.Matches(cert, fingerprint);
        var uri = new UriBuilder(url) { Scheme = "wss", Path = $"/api/agent/remote/{payload.SessionId}" }.Uri;

        // Only the signed-in users (and SYSTEM) may open this session's pipe.
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        await using var pipe = NamedPipeServerStreamAcl.Create(RemoteProtocol.PipeName(payload.SessionId), PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 1 << 20, 1 << 16, security);

        using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connect.CancelAfter(TimeSpan.FromSeconds(30));
            await pipe.WaitForConnectionAsync(connect.Token).ConfigureAwait(false);   // the tray connects after its "Allow"
            await socket.ConnectAsync(uri, connect.Token).ConfigureAwait(false);
        }
        log.LogInformation("Remote session {Session} with {Admin} started", payload.SessionId, payload.Admin);

        // Tell the tray what it may do.
        var hello = $$"""{"t":"start","admin":"{{System.Text.Json.JsonEncodedText.Encode(payload.Admin)}}","viewOnly":{{(payload.ViewOnly ? "true" : "false")}}}""";
        await RemoteProtocol.WriteFrameAsync(pipe, RemoteProtocol.FrameText, Encoding.UTF8.GetBytes(hello), ct).ConfigureAwait(false);

        using var end = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var up = Task.Run(async () =>
        {
            try
            {
                while (!end.IsCancellationRequested && await RemoteProtocol.ReadFrameAsync(pipe, end.Token).ConfigureAwait(false) is { } frame)
                {
                    await socket.SendAsync(frame.Data, frame.Kind == RemoteProtocol.FrameText ? WebSocketMessageType.Text : WebSocketMessageType.Binary,
                        true, end.Token).ConfigureAwait(false);
                }
            }
            finally { await end.CancelAsync().ConfigureAwait(false); }
        }, CancellationToken.None);
        var down = Task.Run(async () =>
        {
            var buffer = new byte[64 * 1024];
            using var message = new MemoryStream();
            try
            {
                while (!end.IsCancellationRequested && socket.State == WebSocketState.Open)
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
                    // Only small text messages (clicks, keys, chat) go down to the tray.
                    if (r.MessageType != WebSocketMessageType.Text || message.Length > 8192) continue;
                    await RemoteProtocol.WriteFrameAsync(pipe, RemoteProtocol.FrameText, message.ToArray(), end.Token).ConfigureAwait(false);
                }
            }
            finally { await end.CancelAsync().ConfigureAwait(false); }
        }, CancellationToken.None);

        try { await Task.WhenAll(up, down).ConfigureAwait(false); }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or InvalidDataException) { }
        if (socket.State == WebSocketState.Open)
        {
            try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "ended", CancellationToken.None).ConfigureAwait(false); }
            catch (WebSocketException) { }
        }
        log.LogInformation("Remote session {Session} ended", payload.SessionId);
    }
}
