using System.Text.Json;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using DeviceHaven.Server.Data;

namespace DeviceHaven.Server;

/// <summary>
/// Joins a console viewer to a PC for a remote screen session. The server is
/// only a relay: it never looks inside the picture or the clicks, it just
/// passes them between two WebSockets that each had to prove who they are
/// (the admin's sign-in, the PC's device token plus a one-time session token).
/// Sessions that nobody joins expire, and none lasts longer than four hours.
/// </summary>
public sealed class RemoteRelay(Store store, TimeProvider time, ILogger<RemoteRelay> log)
{
    public static readonly TimeSpan JoinTimeout = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan MaxLength = TimeSpan.FromHours(4);

    private readonly ConcurrentDictionary<Guid, Session> _sessions = new();

    public sealed class Session(Guid id, Guid deviceId, string hostname, string token, string admin, bool viewOnly, DateTimeOffset created, bool shell = false)
    {
        /// <summary>A live PowerShell and files session rather than a remote screen.</summary>
        public bool Shell { get; } = shell;
        public Guid Id { get; } = id;
        public Guid DeviceId { get; } = deviceId;
        public string Hostname { get; } = hostname;
        public string Token { get; } = token;
        public string Admin { get; } = admin;
        public bool ViewOnly { get; } = viewOnly;
        public DateTimeOffset Created { get; } = created;
        public DateTimeOffset? Started { get; set; }
        internal TaskCompletionSource<WebSocket> Pc { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<WebSocket> Viewer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int ViewerJoined;
        internal int PcJoined;
    }

    public IReadOnlyCollection<Session> Active => _sessions.Values.ToList();

    public Session Create(Guid deviceId, string hostname, string admin, bool viewOnly, bool shell = false)
    {
        Sweep();
        var session = new Session(Guid.NewGuid(), deviceId, hostname, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), admin, viewOnly, time.GetUtcNow(), shell);
        _sessions[session.Id] = session;
        return session;
    }

    public Session? Find(Guid id)
    {
        Sweep();
        return _sessions.TryGetValue(id, out var s) ? s : null;
    }

    public bool TokenMatches(Session session, string? token) =>
        token is not null && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(token), Encoding.ASCII.GetBytes(session.Token));

    private void Sweep()
    {
        var now = time.GetUtcNow();
        foreach (var s in _sessions.Values)
        {
            var stale = s.Started is null ? now - s.Created > JoinTimeout : now - s.Started > MaxLength;
            if (stale && _sessions.TryRemove(s.Id, out _))
            {
                s.Pc.TrySetCanceled();
                s.Viewer.TrySetCanceled();
            }
        }
    }

    /// <summary>The console's side. Waits for the PC, then relays until either side leaves.</summary>
    public async Task RunViewerAsync(Session session, WebSocket viewer, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref session.ViewerJoined, 1) == 1)
        {
            await CloseAsync(viewer, "Someone is already watching this session.").ConfigureAwait(false);
            return;
        }
        session.Viewer.TrySetResult(viewer);
        await SendTextAsync(viewer, session.Shell
            ? """{"t":"status","s":"Waiting for the PC…"}"""
            : """{"t":"status","s":"Waiting for the person at the computer to allow the connection…"}""", ct).ConfigureAwait(false);
        var prefix = session.Shell ? "shell" : "remote";

        WebSocket pc;
        using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            wait.CancelAfter(JoinTimeout);
            try { pc = await session.Pc.Task.WaitAsync(wait.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                _sessions.TryRemove(session.Id, out _);
                store.Audit(session.Admin, $"{prefix}.no_answer", session.Hostname);
                await CloseAsync(viewer, session.Shell
                    ? "The PC didn't connect. It may be offline, or need the newer agent."
                    : "The PC didn't connect. It may be offline, nobody is signed in, or the request wasn't answered.").ConfigureAwait(false);
                return;
            }
            catch (InvalidOperationException refused)
            {
                await CloseAsync(viewer, refused.Message).ConfigureAwait(false);
                return;
            }
        }

        session.Started = time.GetUtcNow();
        if (session.Shell) store.Audit(session.Admin, "shell.started", session.Hostname);
        else store.Audit(session.Admin, "remote.started", session.Hostname, session.ViewOnly ? "view only" : "view and control");
        await SendTextAsync(viewer, """{"t":"status","s":"Connected"}""", ct).ConfigureAwait(false);

        using var end = CancellationTokenSource.CreateLinkedTokenSource(ct);
        end.CancelAfter(MaxLength);
        var toViewer = PumpAsync(pc, viewer, fromViewer: false, session.ViewOnly, end, null);
        var toPc = PumpAsync(viewer, pc, fromViewer: true, session.ViewOnly, end, (kind, m) => AuditViewerAction(session, kind, m));
        await Task.WhenAny(toViewer, toPc).ConfigureAwait(false);
        await end.CancelAsync().ConfigureAwait(false);
        try { await Task.WhenAll(toViewer, toPc).ConfigureAwait(false); } catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { }

        _sessions.TryRemove(session.Id, out _);
        var minutes = Math.Max(1, (int)Math.Round((time.GetUtcNow() - session.Started.Value).TotalMinutes));
        store.Audit(session.Admin, $"{prefix}.ended", session.Hostname, $"{minutes} min");
        await CloseAsync(viewer, "Session ended").ConfigureAwait(false);
        await CloseAsync(pc, "Session ended").ConfigureAwait(false);
        session.Pc.TrySetCanceled(CancellationToken.None);
    }

    /// <summary>The PC's side: hands its socket to the waiting viewer and stays open until the session ends.</summary>
    public async Task RunPcAsync(Session session, WebSocket pc, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref session.PcJoined, 1) == 1)
        {
            await CloseAsync(pc, "Already connected").ConfigureAwait(false);
            return;
        }
        session.Pc.TrySetResult(pc);
        // The viewer's loop drives the relay; this request just has to stay alive until it's done.
        var joinBy = time.GetUtcNow() + JoinTimeout;
        try
        {
            while (pc.State is WebSocketState.Open && _sessions.ContainsKey(session.Id))
            {
                if (Volatile.Read(ref session.ViewerJoined) == 0 && time.GetUtcNow() > joinBy)
                {
                    _sessions.TryRemove(session.Id, out _);
                    await CloseAsync(pc, "Nobody is watching").ConfigureAwait(false);
                    return;
                }
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>The PC turned the request down (or nobody was there): tell the viewer straight away.</summary>
    public void Refused(Session session, string reason)
    {
        if (!_sessions.TryRemove(session.Id, out _)) return;
        store.Audit(session.Admin, "remote.refused", session.Hostname, reason);
        log.LogInformation("Remote session to {Host} refused: {Reason}", session.Hostname, reason);
        // The waiting viewer handler sees this and closes its own socket with the reason.
        session.Pc.TrySetException(new InvalidOperationException(reason));
    }

    /// <summary>Kinds of console message a view-only session lets through: chatting and picking a monitor.</summary>
    private static readonly HashSet<string> ViewOnlyKinds = ["chat", "monitor", "caps", "ack"];

    /// <summary>Files and clipboard use go in the audit log (names and sizes, never contents). In a PowerShell session, every command too.</summary>
    private void AuditViewerAction(Session session, string kind, JsonElement m)
    {
        static string? Text(JsonElement m, string name, int max = 300) =>
            m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { } s ? (s.Length > max ? s[..max] + "…" : s) : null;
        if (session.Shell)
        {
            switch (kind)
            {
                case "cmd": store.Audit(session.Admin, "shell.command", session.Hostname, Text(m, "s", 500)); break;
                case "get": store.Audit(session.Admin, "shell.file_downloaded", session.Hostname, Text(m, "path")); break;
                case "put":
                    var bytes = m.TryGetProperty("size", out var z) && z.TryGetInt64(out var b) ? b : 0;
                    store.Audit(session.Admin, "shell.file_uploaded", session.Hostname,
                        $"{Text(m, "path")?.TrimEnd('\\')}\\{Text(m, "name", 120)} ({bytes.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} bytes)");
                    break;
                case "del": store.Audit(session.Admin, "shell.deleted", session.Hostname, Text(m, "path")); break;
                case "ren": store.Audit(session.Admin, "shell.renamed", session.Hostname, $"{Text(m, "path")} to {Text(m, "name", 120)}"); break;
                case "mkdir": store.Audit(session.Admin, "shell.folder_created", session.Hostname, Text(m, "path")); break;
            }
            return;
        }
        switch (kind)
        {
            case "file":
                var name = m.TryGetProperty("name", out var n) ? n.GetString() : null;
                var size = m.TryGetProperty("size", out var z) && z.TryGetInt64(out var bytes) ? bytes : 0;
                store.Audit(session.Admin, "remote.file_sent", session.Hostname, $"{(name is { Length: > 120 } ? name[..120] : name)} ({size.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} bytes)");
                break;
            case "clip":
                store.Audit(session.Admin, "remote.clipboard_sent", session.Hostname);
                break;
            case "clipget":
                store.Audit(session.Admin, "remote.clipboard_read", session.Hostname);
                break;
            case "cad":
                store.Audit(session.Admin, "remote.ctrl_alt_del", session.Hostname);
                break;
        }
    }

    private static async Task PumpAsync(WebSocket from, WebSocket to, bool fromViewer, bool viewOnly, CancellationTokenSource end, Action<string, JsonElement>? seen)
    {
        var buffer = new byte[256 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (!end.IsCancellationRequested && from.State == WebSocketState.Open)
            {
                message.SetLength(0);
                WebSocketReceiveResult r;
                do
                {
                    r = await from.ReceiveAsync(buffer, end.Token).ConfigureAwait(false);
                    if (r.MessageType == WebSocketMessageType.Close) return;
                    message.Write(buffer, 0, r.Count);
                    if (message.Length > 16 * 1024 * 1024) return;   // nothing legitimate is this big
                }
                while (!r.EndOfMessage);

                // From the console only small text messages are allowed (clicks, keys, chat), and none at all
                // except chat in a view-only session. Pictures only ever flow from the PC.
                if (fromViewer)
                {
                    if (r.MessageType != WebSocketMessageType.Text || message.Length > 8192) continue;
                    string kind;
                    try
                    {
                        using var doc = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length));
                        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("t", out var t) || t.GetString() is not { } k) continue;
                        kind = k;
                        if (viewOnly && !ViewOnlyKinds.Contains(kind)) continue;
                        seen?.Invoke(kind, doc.RootElement);
                    }
                    catch (JsonException) { continue; }
                }

                await to.SendAsync(message.GetBuffer().AsMemory(0, (int)message.Length), r.MessageType, true, end.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
        finally { await end.CancelAsync().ConfigureAwait(false); }
    }

    private static Task SendTextAsync(WebSocket socket, string json, CancellationToken ct) =>
        socket.State == WebSocketState.Open
            ? socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, ct)
            : Task.CompletedTask;

    private static async Task CloseAsync(WebSocket socket, string reason)
    {
        if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
        try
        {
            using var t = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var r = reason.Length > 120 ? reason[..120] : reason;
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, r, t.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
    }
}
