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
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) return await RefuseAsync("Remote screen isn't available on Linux.").ConfigureAwait(false);
        if (Interlocked.Exchange(ref _running, 1) == 1) return await RefuseAsync("Another remote session is already running on this PC.").ConfigureAwait(false);
        System.Diagnostics.Process? helper = null;
        try
        {
            var scriptsAllowed = store.LoadConfig().ScriptsAllowed;
            if (OperatingSystem.IsMacOS())
            {
                if (await RunMacAsync(payload, scriptsAllowed, ct).ConfigureAwait(false) is { } reason) return await RefuseAsync(reason).ConfigureAwait(false);
                return new CommandResult(command.Id, true, $"Remote session ended after {Math.Max(1, (int)Math.Round((DateTimeOffset.UtcNow - started).TotalMinutes))} min", DateTimeOffset.UtcNow);
            }
            if (!OperatingSystem.IsWindows()) return Fail("Not available here.");
            if (payload.Unattended && !scriptsAllowed)
                payload = payload with { Unattended = false };   // a locked-down PC always asks first

            var console = ScreenHelper.ConsoleSession();
            var user = console is { } s ? ScreenHelper.SignedInUser(s) : null;
            var trayRunning = System.Diagnostics.Process.GetProcessesByName("DeviceHaven.Tray").Any(p => { using (p) return p.SessionId == console; });
            var locked = user is not null && console is { } ls && ScreenHelper.IsLocked(ls);
            // At the sign-in or lock screen there's nobody to ask: only groups set up for it connect.
            var nobodyThere = user is null || locked || !trayRunning;
            if (nobodyThere && !(payload.AtSignIn || payload.Unattended))
                return await RefuseAsync(user is null
                    ? "Nobody is signed in to the PC. To connect at the sign-in screen, allow it in the PC's group."
                    : locked ? "The PC is locked. To connect anyway, allow remote screen at the sign-in screen in the PC's group."
                    : "Nobody is signed in to the PC (or the tray app isn't running).").ConfigureAwait(false);
            if (nobodyThere && !scriptsAllowed)
                return await RefuseAsync("This PC only allows remote screen when someone at it says yes.").ConfigureAwait(false);

            var companion = user is not null && trayRunning;
            if (companion)
            {
                var ask = payload with { Unattended = payload.Unattended || locked };
                store.Update(st => { st.RemoteRequest = new TrayRemoteRequest(ask.SessionId, ask.Admin, ask.ViewOnly, ask.Unattended); st.RemoteAnswer = null; });
                WakeTray();

                // Wait for the person at the PC (or the tray, when unattended) to answer.
                bool? allowed = null;
                var deadline = DateTimeOffset.UtcNow + AnswerTimeout;
                while (allowed is null && DateTimeOffset.UtcNow < deadline)
                {
                    await Task.Delay(300, ct).ConfigureAwait(false);
                    var st = store.ReadState();
                    if (st.RemoteAnswer is { } answer && answer.SessionId == payload.SessionId) allowed = answer.Allow;
                }
                if (allowed != true)
                    return await RefuseAsync(allowed == false ? "The person at the PC said no." : "Nobody answered the request at the PC.").ConfigureAwait(false);
            }

            // The screen itself comes from a helper running as SYSTEM, so the sign-in screen and admin prompts can be seen too.
            if (console is { } session) helper = ScreenHelper.Start(session, $"--screen {payload.SessionId:N}", log);
            if (helper is null && !companion)
                return await RefuseAsync("The remote screen helper couldn't start on the PC.").ConfigureAwait(false);

            await BridgeAsync(payload, helper is not null, companion, ct).ConfigureAwait(false);
            var minutes = Math.Max(1, (int)Math.Round((DateTimeOffset.UtcNow - started).TotalMinutes));
            return new CommandResult(command.Id, true, $"Remote session ended after {minutes} min{(user is null ? " (at the sign-in screen)" : "")}", DateTimeOffset.UtcNow);
        }
        finally
        {
            if (helper is not null)
            {
                try { if (!helper.WaitForExit(3000)) helper.Kill(); } catch (InvalidOperationException) { }
                helper.Dispose();
            }
            store.Update(st => { if (st.RemoteRequest?.SessionId == payload.SessionId) st.RemoteRequest = null; });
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

    /// <summary>Messages from the console for the screen helper; the rest (chat, clipboard, files) go to the tray.</summary>
    private static readonly HashSet<string> ScreenKinds = ["m", "b", "w", "k", "monitor", "caps", "ack"];

    private ServerClient Client()
    {
        var config = store.LoadConfig();
        var url = store.ReadState().ActiveServerUrl ?? config.ServerUrl!;
        return new ServerClient(url, config.Fingerprint!);
    }

    /// <summary>A Mac: its own small app shows the screen. Returns why it couldn't, or null after a session.</summary>
    [SupportedOSPlatform("macos")]
    private async Task<string?> RunMacAsync(RemotePayload payload, bool scriptsAllowed, CancellationToken ct)
    {
        if (Mac.MacFacts.ConsoleUser() is not { } user) return Mac.MacRemoteScreen.NobodySignedIn;
        Mac.MacScreenApp.EndGuide();
        if (!await Mac.MacScreenApp.Busy.WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false)) return "The Mac is busy with another remote session.";
        System.Net.Sockets.NetworkStream? app = null;
        var handedOver = false;
        try
        {
            Mac.MacScreenApp.EnsureInstalled(log);
            app = await Mac.MacScreenApp.StartAsync(user.Uid, replace: true, log, ct).ConfigureAwait(false);
            if (app is null) return Mac.MacRemoteScreen.NotStarted;
            if (await Mac.MacRemoteScreen.PrepareAsync(app, payload, scriptsAllowed, AnswerTimeout, ct).ConfigureAwait(false) is { } reason)
            {
                if (reason != Mac.MacRemoteScreen.NotAllowed) return reason;
                // The window with the steps is open now: keep listening to hear when it's allowed.
                handedOver = true;
                _ = Mac.MacScreenApp.FollowGuideAsync(app, log);
                return reason;
            }
            using var socket = await OpenSocketAsync(payload, ct).ConfigureAwait(false);
            log.LogInformation("Remote session {Session} with {Admin} started", payload.SessionId, payload.Admin);
            await Mac.MacRemoteScreen.RelayAsync(app, socket, payload.ViewOnly, ct).ConfigureAwait(false);
            await CloseAsync(socket).ConfigureAwait(false);
            log.LogInformation("Remote session {Session} ended", payload.SessionId);
            return null;
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "Remote session failed");
            return "The remote screen app on the Mac stopped before the session began.";
        }
        finally
        {
            if (!handedOver)
            {
                if (app is not null) await app.DisposeAsync().ConfigureAwait(false);
                Mac.MacScreenApp.Busy.Release();
            }
        }
    }

    /// <summary>The agent's side of the session at the server.</summary>
    private async Task<ClientWebSocket> OpenSocketAsync(RemotePayload payload, CancellationToken ct)
    {
        var config = store.LoadConfig();
        var fingerprint = config.Fingerprint!;
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {store.LoadToken()}");
        socket.Options.SetRequestHeader("X-Remote-Token", payload.Token);
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        socket.Options.RemoteCertificateValidationCallback = (_, cert, _, _) => Fingerprint.Matches(cert, fingerprint);
        var uri = new UriBuilder(store.ReadState().ActiveServerUrl ?? config.ServerUrl!) { Scheme = "wss", Path = $"/api/agent/remote/{payload.SessionId}" }.Uri;
        using var connect = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connect.CancelAfter(TimeSpan.FromSeconds(30));
        try { await socket.ConnectAsync(uri, connect.Token).ConfigureAwait(false); }
        catch { socket.Dispose(); throw; }
        return socket;
    }

    private static async Task CloseAsync(ClientWebSocket socket)
    {
        if (socket.State != WebSocketState.Open) return;
        try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "ended", CancellationToken.None).ConfigureAwait(false); }
        catch (WebSocketException) { }
    }

    /// <summary>
    /// Joins the screen helper's pipe and the tray's pipe to the server, both ways, until any of them closes.
    /// With no helper, the tray does everything (as in earlier versions).
    /// </summary>
    [SupportedOSPlatform("windows")]
    private async Task BridgeAsync(RemotePayload payload, bool screenHelper, bool companion, CancellationToken ct)
    {
        await using var screen = screenHelper ? CreatePipe(RemoteProtocol.PipeName(payload.SessionId) + RemoteProtocol.ScreenPipeSuffix, systemOnly: true) : null;
        await using var tray = companion ? CreatePipe(RemoteProtocol.PipeName(payload.SessionId), systemOnly: false) : null;

        using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connect.CancelAfter(TimeSpan.FromSeconds(30));
            if (screen is not null) await screen.WaitForConnectionAsync(connect.Token).ConfigureAwait(false);
            if (tray is not null) await tray.WaitForConnectionAsync(connect.Token).ConfigureAwait(false);   // the tray connects after its "Allow"
        }
        using var socket = await OpenSocketAsync(payload, ct).ConfigureAwait(false);
        log.LogInformation("Remote session {Session} with {Admin} started{Where}", payload.SessionId, payload.Admin, companion ? "" : " at the sign-in screen");

        // Tell each side what it does and may do.
        string Start(string role) =>
            $$"""{"t":"start","role":"{{role}}","admin":"{{System.Text.Json.JsonEncodedText.Encode(payload.Admin)}}","viewOnly":{{(payload.ViewOnly ? "true" : "false")}}}""";
        if (screen is not null) await RemoteProtocol.WriteFrameAsync(screen, RemoteProtocol.FrameText, Encoding.UTF8.GetBytes(Start("screen")), ct).ConfigureAwait(false);
        if (tray is not null) await RemoteProtocol.WriteFrameAsync(tray, RemoteProtocol.FrameText, Encoding.UTF8.GetBytes(Start(screen is null ? "full" : "companion")), ct).ConfigureAwait(false);

        var send = new SemaphoreSlim(1, 1);
        async Task SendUpAsync(byte[] data, bool text, CancellationToken token)
        {
            await send.WaitAsync(token).ConfigureAwait(false);
            try { await socket.SendAsync(data, text ? WebSocketMessageType.Text : WebSocketMessageType.Binary, true, token).ConfigureAwait(false); }
            finally { send.Release(); }
        }

        using var end = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Let the console know what this session can do.
        var info = $$"""{"t":"info","signin":{{(companion ? "false" : "true")}},"extras":{{(companion ? "true" : "false")}},"cad":{{(screen is not null ? "true" : "false")}}}""";
        await SendUpAsync(Encoding.UTF8.GetBytes(info), true, end.Token).ConfigureAwait(false);

        Task Up(Stream pipe) => Task.Run(async () =>
        {
            try
            {
                while (!end.IsCancellationRequested && await RemoteProtocol.ReadFrameAsync(pipe, end.Token).ConfigureAwait(false) is { } frame)
                    await SendUpAsync(frame.Data, frame.Kind == RemoteProtocol.FrameText, end.Token).ConfigureAwait(false);
            }
            finally { await end.CancelAsync().ConfigureAwait(false); }
        }, CancellationToken.None);

        var tasks = new List<Task>();
        if (screen is not null) tasks.Add(Up(screen));
        if (tray is not null) tasks.Add(Up(tray));
        tasks.Add(Task.Run(async () =>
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
                    // Only small text messages (clicks, keys, chat) go down to the PC's side.
                    if (r.MessageType != WebSocketMessageType.Text || message.Length > 8192) continue;
                    var data = message.ToArray();
                    var kind = KindOf(data);
                    if (kind == "cad")
                    {
                        if (!payload.ViewOnly) ScreenHelper.SendCtrlAltDel(log);
                        continue;
                    }
                    if (kind == "end")
                    {
                        if (screen is not null) await RemoteProtocol.WriteFrameAsync(screen, RemoteProtocol.FrameText, data, end.Token).ConfigureAwait(false);
                        if (tray is not null) await RemoteProtocol.WriteFrameAsync(tray, RemoteProtocol.FrameText, data, end.Token).ConfigureAwait(false);
                        continue;
                    }
                    var target = screen is not null && kind is not null && ScreenKinds.Contains(kind) ? screen : tray;
                    if (target is not null) await RemoteProtocol.WriteFrameAsync(target, RemoteProtocol.FrameText, data, end.Token).ConfigureAwait(false);
                }
            }
            finally { await end.CancelAsync().ConfigureAwait(false); }
        }, CancellationToken.None));

        try { await Task.WhenAll(tasks).ConfigureAwait(false); }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or InvalidDataException) { }
        await CloseAsync(socket).ConfigureAwait(false);
        log.LogInformation("Remote session {Session} ended", payload.SessionId);
    }

    internal static string? KindOf(byte[] json)
    {
        try
        {
            var reader = new System.Text.Json.Utf8JsonReader(json);
            while (reader.Read())
                if (reader.TokenType == System.Text.Json.JsonTokenType.PropertyName && reader.CurrentDepth == 1 && reader.ValueTextEquals("t"))
                    return reader.Read() && reader.TokenType == System.Text.Json.JsonTokenType.String ? reader.GetString() : null;
        }
        catch (System.Text.Json.JsonException) { }
        return null;
    }

    /// <summary>The screen helper's pipe is for SYSTEM only; the tray's is for signed-in users too.</summary>
    [SupportedOSPlatform("windows")]
    private static NamedPipeServerStream CreatePipe(string name, bool systemOnly)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        if (!systemOnly)
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 1 << 20, 1 << 16, security);
    }
}
