using System.Net.WebSockets;
using System.Text;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent;

/// <summary>
/// Keeps one WebSocket open to the server (when live connections are on) so
/// jobs start within seconds. The server only ever sends "wake"; the agent
/// then checks in as usual. Nothing is accepted over this link except that
/// one word, so it adds no new way to control the PC. Idle cost: one socket
/// and a ping every 30 seconds.
/// </summary>
public sealed class LiveLink(AgentStore store, Action wake, ILogger log)
{
    private static readonly TimeSpan MinRetry = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxRetry = TimeSpan.FromMinutes(10);
    private readonly Random _random = new();

    public async Task RunAsync(CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            var settings = (store.ReadState().Settings ?? AgentSettings.Default).Normalize();
            var token = store.LoadToken();
            var config = store.LoadConfig();
            // Use whichever address check-ins last reached (home or internet).
            if (store.ReadState().ActiveServerUrl is { } active) config.ServerUrl = active;
            if (!settings.LiveConnection || token is null || config.ServerUrl is null || config.Fingerprint is null)
            {
                await Task.Delay(TimeSpan.FromMinutes(1), ct).ConfigureAwait(false);
                continue;
            }

            var connectedAt = DateTimeOffset.UtcNow;
            try
            {
                await ConnectAndListenAsync(config, token, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is WebSocketException or HttpRequestException or OperationCanceledException or IOException)
            {
                log.LogDebug(ex, "Live connection dropped");
            }

            // A connection that stayed up a while resets the back-off; quick failures back off up to 10 minutes.
            failures = DateTimeOffset.UtcNow - connectedAt > TimeSpan.FromMinutes(5) ? 0 : failures + 1;
            var wait = TimeSpan.FromSeconds(Math.Min(MaxRetry.TotalSeconds, MinRetry.TotalSeconds * Math.Pow(2, Math.Min(failures, 6))));
            await Task.Delay(wait * (0.8 + _random.NextDouble() * 0.4), ct).ConfigureAwait(false);
        }
    }

    private async Task ConnectAndListenAsync(AgentConfig config, string token, CancellationToken ct)
    {
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
        socket.Options.SetRequestHeader("User-Agent", $"DeviceHaven-Agent/{AgentInfo.Version}");
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(90);   // a server that went away is noticed, and reconnected to, within two minutes
        var fingerprint = config.Fingerprint!;
        socket.Options.RemoteCertificateValidationCallback = (_, certificate, _, _) => Fingerprint.Matches(certificate, fingerprint);

        var uri = new UriBuilder(config.ServerUrl!) { Scheme = "wss", Path = "/api/agent/live" }.Uri;
        using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connect.CancelAfter(TimeSpan.FromSeconds(20));
            await socket.ConnectAsync(uri, connect.Token).ConfigureAwait(false);
        }
        log.LogInformation("Live connection open");
        wake();   // catch anything queued while we were disconnected

        var buffer = new byte[64];
        while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            var result = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) break;
            if (result.MessageType == WebSocketMessageType.Text && Encoding.ASCII.GetString(buffer, 0, result.Count) == "wake")
                wake();
        }
    }
}
