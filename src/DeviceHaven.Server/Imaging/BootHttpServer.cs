using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DeviceHaven.Server.Imaging;

/// <summary>
/// A small read-only HTTP server for PCs starting from the network: iPXE fetches wimboot and Windows PE
/// from it, which is far faster than TFTP. Like <see cref="TftpServer"/>, it serves only what
/// <see cref="Open"/> hands it (no folder on disk behind it), answers only GET and HEAD, and closes each
/// connection after one file. It is plain HTTP because iPXE can't check this server's own certificate; the
/// files on it are the same ones TFTP gives anyone on the network, and nothing secret is among them.
/// </summary>
public sealed class BootHttpServer(Func<string, IPAddress, Stream?> open, Func<IPAddress, bool> allowed, ILogger log) : IAsyncDisposable
{
    private const int MaxHeader = 8192;
    private TcpListener? _listener;
    private CancellationTokenSource? _stop;
    private Task? _loop;

    public Func<string, IPAddress, Stream?> Open => open;
    /// <summary>Told about each file a PC asks for and how it went, for the console.</summary>
    public Action<IPAddress, string, TftpOutcome, long>? Observe { get; init; }
    public int Port { get; private set; }
    public TimeSpan HeaderTimeout { get; init; } = TimeSpan.FromSeconds(15);

    public void Start(IPEndPoint at)
    {
        _listener = new TcpListener(at);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _stop = new CancellationTokenSource();
        _loop = Task.Run(() => ListenAsync(_stop.Token));
    }

    private async Task ListenAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener!.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { continue; }
            _ = Task.Run(() => ServeAsync(client, ct), ct);
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken ct)
    {
        using var _ = client;
        var from = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
        if (from.IsIPv4MappedToIPv6) from = from.MapToIPv4();
        if (!allowed(from))
        {
            Observe?.Invoke(from, "", TftpOutcome.Refused, 0);
            log.LogWarning("Boot HTTP: ignored a request from {Client}: it isn't on a network allowed to use the console", from);
            return;
        }
        var stream = client.GetStream();
        string? name = null;
        try
        {
            using var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            headerTimeout.CancelAfter(HeaderTimeout);
            var header = await ReadHeaderAsync(stream, headerTimeout.Token).ConfigureAwait(false);
            if (header is null) return;
            var parts = header.Split("\r\n", 2)[0].Split(' ');
            if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
            {
                await WriteStatusAsync(stream, "400 Bad Request", ct).ConfigureAwait(false);
                return;
            }
            var head = parts[0] == "HEAD";
            if (!head && parts[0] != "GET")
            {
                await WriteStatusAsync(stream, "405 Method Not Allowed", ct).ConfigureAwait(false);
                return;
            }
            name = Uri.UnescapeDataString(parts[1].Split('?', 2)[0]).TrimStart('/');

            Stream? opened;
            try { opened = open(name, from); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Boot HTTP: {Client} asked for {File}: couldn't open it", from, name);
                await WriteStatusAsync(stream, "500 Internal Server Error", ct).ConfigureAwait(false);
                return;
            }
            await using var file = opened;
            if (file is null)
            {
                log.LogInformation("Boot HTTP: {Client} asked for {File}: not found", from, name);
                Observe?.Invoke(from, name, TftpOutcome.NotFound, 0);
                await WriteStatusAsync(stream, "404 Not Found", ct).ConfigureAwait(false);
                return;
            }
            var length = file.Length;
            var response = $"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: {length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(response), ct).ConfigureAwait(false);
            if (head) return;
            log.LogInformation("Boot HTTP: sending {File} ({Size:N0} bytes) to {Client}", name, length, from);
            Observe?.Invoke(from, name, TftpOutcome.Sending, length);
            await file.CopyToAsync(stream, 1 << 20, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            log.LogInformation("Boot HTTP: {Client} received all of {File}", from, name);
            Observe?.Invoke(from, name, TftpOutcome.Received, length);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            if (name is not null)
            {
                log.LogWarning("Boot HTTP: {Client} stopped receiving {File}: {Reason}", from, name, ex.Message);
                Observe?.Invoke(from, name, TftpOutcome.Stopped, 0);
            }
        }
    }

    /// <summary>The request line and headers, or null if the PC sent nothing sensible.</summary>
    private static async Task<string?> ReadHeaderAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[MaxHeader];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), ct).ConfigureAwait(false);
            if (read == 0) return null;
            length += read;
            var text = Encoding.ASCII.GetString(buffer, 0, length);
            var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end >= 0) return text[..end];
        }
        return null;
    }

    private static Task WriteStatusAsync(NetworkStream stream, string status, CancellationToken ct) =>
        stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), ct).AsTask();

    public async ValueTask DisposeAsync()
    {
        if (_stop is null) return;
        await _stop.CancelAsync().ConfigureAwait(false);
        _listener?.Stop();
        if (_loop is not null) { try { await _loop.ConfigureAwait(false); } catch (OperationCanceledException) { } }
        _stop.Dispose();
    }
}
