using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;

namespace DeviceHaven.Server;

/// <summary>
/// Live connections: each PC can keep one WebSocket open to the server. The
/// server only ever sends one word down it, "wake", meaning "check in now".
/// Jobs, results and data still travel over the normal check-in, so the live
/// link adds no new way to reach a PC; it just makes jobs start in seconds
/// instead of at the next scheduled check-in.
/// </summary>
public sealed class LiveHub
{
    private static readonly byte[] WakeMessage = Encoding.ASCII.GetBytes("wake");
    private readonly ConcurrentDictionary<Guid, Connection> _connections = new();
    private readonly ILogger<LiveHub> _log;

    public LiveHub(Store store, ILogger<LiveHub> log)
    {
        _log = log;
        store.CommandQueued += Wake;
    }

    public int Count => _connections.Count;

    public bool IsConnected(Guid deviceId) => _connections.ContainsKey(deviceId);

    public IReadOnlyCollection<Guid> Connected => _connections.Keys.ToList();

    public void Wake(Guid deviceId)
    {
        if (_connections.TryGetValue(deviceId, out var connection)) connection.Signals.Writer.TryWrite(true);
    }

    /// <summary>Closes every live connection (used when live connections are switched off).</summary>
    public void DisconnectAll()
    {
        foreach (var connection in _connections.Values) connection.Signals.Writer.TryComplete();
    }

    /// <summary>Runs one PC's connection until it closes.</summary>
    public async Task RunAsync(Guid deviceId, WebSocket socket, CancellationToken ct)
    {
        var connection = new Connection();
        if (_connections.TryRemove(deviceId, out var previous)) previous.Signals.Writer.TryComplete();
        _connections[deviceId] = connection;
        _log.LogDebug("Live connection opened for {Device}", deviceId);

        using var closed = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // The agent never sends anything but pings and a close; read until it goes away.
        var reader = Task.Run(async () =>
        {
            var buffer = new byte[64];
            try
            {
                while (socket.State == WebSocketState.Open)
                {
                    var r = await socket.ReceiveAsync(buffer, closed.Token).ConfigureAwait(false);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                }
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
            finally { closed.Cancel(); }
        }, CancellationToken.None);

        try
        {
            await foreach (var _ in connection.Signals.Reader.ReadAllAsync(closed.Token).ConfigureAwait(false))
            {
                await socket.SendAsync(WakeMessage, WebSocketMessageType.Text, endOfMessage: true, closed.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
        finally
        {
            _connections.TryRemove(new KeyValuePair<Guid, Connection>(deviceId, connection));
            if (socket.State == WebSocketState.Open)
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", timeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
            }
            await closed.CancelAsync().ConfigureAwait(false);
            await reader.ConfigureAwait(false);
            _log.LogDebug("Live connection closed for {Device}", deviceId);
        }
    }

    private sealed class Connection
    {
        // Several wakes in a row collapse into one: the agent only needs to check in once.
        public Channel<bool> Signals { get; } = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    }
}
