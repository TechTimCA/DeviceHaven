using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DeviceHaven.Server.Imaging;

/// <summary>
/// A read-only TFTP server (RFC 1350) with the options Windows' boot manager uses to load
/// Windows PE quickly: block size (RFC 2348), transfer size (RFC 2349) and window size (RFC 7440).
/// It serves only what <see cref="Open"/> hands it; there is no folder on disk behind it, and
/// nothing can be written.
/// </summary>
public sealed class TftpServer(Func<string, IPAddress, Stream?> open, Func<IPAddress, bool> allowed, ILogger log) : IAsyncDisposable
{
    private const ushort Rrq = 1, Wrq = 2, Data = 3, Ack = 4, Error = 5, Oack = 6;
    private UdpClient? _listener;
    private CancellationTokenSource? _stop;
    private Task? _loop;

    public Func<string, IPAddress, Stream?> Open => open;
    /// <summary>Told about each file a PC asks for and how it went, for the console.</summary>
    public Action<IPAddress, string, TftpOutcome, long>? Observe { get; init; }
    public int Port { get; private set; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(2);
    public int Retries { get; init; } = 5;

    public void Start(IPEndPoint at)
    {
        _listener = new UdpClient(at);
        Port = ((IPEndPoint)_listener.Client.LocalEndPoint!).Port;
        _stop = new CancellationTokenSource();
        _loop = Task.Run(() => ListenAsync(_stop.Token));
    }

    private async Task ListenAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult request;
            try { request = await _listener!.ReceiveAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (SocketException) { continue; }
            catch (ObjectDisposedException) { return; }
            _ = Task.Run(() => ServeAsync(request.Buffer, request.RemoteEndPoint, ct), ct);
        }
    }

    private async Task ServeAsync(byte[] packet, IPEndPoint client, CancellationToken ct)
    {
        // Each transfer gets its own port (its "transfer ID"), as the protocol requires.
        using var udp = new UdpClient(new IPEndPoint(client.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
        string? sending = null;
        try
        {
            if (packet.Length < 4) return;
            if (!allowed(client.Address))
            {
                Observe?.Invoke(client.Address, "", TftpOutcome.Refused, 0);
                // Not from your network: no answer at all, but say so, or a refused PC looks like silence.
                log.LogWarning("TFTP: ignored a request from {Client}: it isn't on a network allowed to use the console", client.Address);
                return;
            }
            var opcode = BinaryPrimitives.ReadUInt16BigEndian(packet);
            if (opcode == Wrq) { await SendErrorAsync(udp, client, 2, "This server is read-only.", ct).ConfigureAwait(false); return; }
            if (opcode != Rrq) return;

            var fields = Encoding.ASCII.GetString(packet, 2, packet.Length - 2).Split('\0');
            if (fields.Length < 2) return;
            var name = fields[0];
            var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 2; i + 1 < fields.Length; i += 2)
                if (fields[i].Length > 0) options[fields[i]] = fields[i + 1];

            Stream? opened;
            try { opened = open(name, client.Address); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "TFTP: {Client} asked for {File}: couldn't open it", client.Address, name);
                await SendErrorAsync(udp, client, 0, "The server couldn't read that file.", ct).ConfigureAwait(false);
                return;
            }
            await using var file = opened;
            if (file is null)
            {
                log.LogInformation("TFTP: {Client} asked for {File}: not found", client.Address, name);
                Observe?.Invoke(client.Address, name, TftpOutcome.NotFound, 0);
                await SendErrorAsync(udp, client, 1, "File not found.", ct).ConfigureAwait(false);
                return;
            }
            log.LogInformation("TFTP: sending {File} ({Size:N0} bytes) to {Client}{Options}", name, file.Length, client.Address,
                options.Count == 0 ? "" : " with " + string.Join(", ", options.Select(o => $"{o.Key} {o.Value}")));
            Observe?.Invoke(client.Address, name, TftpOutcome.Sending, file.Length);

            var blockSize = 512;
            var window = 1;
            var timeout = Timeout;
            var accepted = new List<(string, string)>();
            if (options.TryGetValue("blksize", out var b) && int.TryParse(b, out var bs) && bs >= 8)
            {
                blockSize = Math.Min(bs, 65464);
                accepted.Add(("blksize", blockSize.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            }
            if (options.TryGetValue("windowsize", out var w) && int.TryParse(w, out var ws) && ws >= 1)
            {
                window = Math.Min(ws, 64);
                accepted.Add(("windowsize", window.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            }
            if (options.TryGetValue("timeout", out var t) && int.TryParse(t, out var ts) && ts is >= 1 and <= 255)
            {
                timeout = TimeSpan.FromSeconds(ts);
                accepted.Add(("timeout", ts.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            }
            if (options.ContainsKey("tsize")) accepted.Add(("tsize", file.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)));

            if (accepted.Count > 0)
            {
                // Options agreed: the client confirms with ACK 0 before data starts.
                var oack = new List<byte> { 0, (byte)Oack };
                foreach (var (k, v) in accepted) { oack.AddRange(Encoding.ASCII.GetBytes(k)); oack.Add(0); oack.AddRange(Encoding.ASCII.GetBytes(v)); oack.Add(0); }
                if (!await SendAndWaitAsync(udp, client, oack.ToArray(), 0, timeout, ct).ConfigureAwait(false))
                {
                    // Normal when a boot manager only wanted the size; it asks again for the file itself.
                    log.LogDebug("TFTP: {Client} didn't go on with {File} after the options", client.Address, name);
                    return;
                }
            }

            sending = name;
            if (await SendFileAsync(udp, client, file, blockSize, window, timeout, ct).ConfigureAwait(false))
            {
                log.LogInformation("TFTP: {Client} received all of {File}", client.Address, name);
                Observe?.Invoke(client.Address, name, TftpOutcome.Received, file.Length);
            }
            else
            {
                log.LogWarning("TFTP: {Client} stopped answering while getting {File}", client.Address, name);
                Observe?.Invoke(client.Address, name, TftpOutcome.Stopped, file.Length);
            }
        }
        catch (IOException ex) when (ex.Message.StartsWith("The client", StringComparison.Ordinal))
        {
            log.LogInformation("TFTP: {Client} stopped the transfer of {File} part-way", client.Address, sending);
            if (sending is not null) Observe?.Invoke(client.Address, sending, TftpOutcome.Stopped, 0);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            log.LogWarning(ex, "TFTP: a transfer to {Client} failed", client.Address);
        }
    }

    /// <summary>Sends blocks a window at a time; the client acknowledges the last block it got in order, and sending resumes after it.</summary>
    private async Task<bool> SendFileAsync(UdpClient udp, IPEndPoint client, Stream file, int blockSize, int window, TimeSpan timeout, CancellationToken ct)
    {
        var total = (file.Length / blockSize) + 1;          // the last block is always short (possibly empty)
        long next = 1;                                      // first block not yet acknowledged
        var buffer = new byte[4 + blockSize];
        var retries = 0;
        while (next <= total)
        {
            var last = Math.Min(total, next + window - 1);
            for (var block = next; block <= last; block++)
            {
                file.Position = (block - 1) * blockSize;
                var read = 0;
                int n;
                while (read < blockSize && (n = await file.ReadAsync(buffer.AsMemory(4 + read, blockSize - read), ct).ConfigureAwait(false)) > 0) read += n;
                BinaryPrimitives.WriteUInt16BigEndian(buffer, Data);
                BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(2), (ushort)(block & 0xFFFF));   // block numbers roll over past 65535
                await udp.SendAsync(buffer.AsMemory(0, 4 + read), client, ct).ConfigureAwait(false);
            }

            var acked = await WaitForAckAsync(udp, client, next, last, timeout, ct).ConfigureAwait(false);
            if (acked is null)
            {
                if (++retries > Retries) return false;   // the client has gone
                continue;                          // send the window again
            }
            retries = 0;
            next = acked.Value + 1;
        }
        return true;
    }

    /// <summary>The highest block in [from, to] the client acknowledged, or null on time-out.</summary>
    private static async Task<long?> WaitForAckAsync(UdpClient udp, IPEndPoint client, long from, long to, TimeSpan timeout, CancellationToken ct)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(timeout);
        while (true)
        {
            UdpReceiveResult r;
            try { r = await udp.ReceiveAsync(wait.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
            if (!r.RemoteEndPoint.Equals(client) || r.Buffer.Length < 4) continue;
            var op = BinaryPrimitives.ReadUInt16BigEndian(r.Buffer);
            if (op == Error) throw new IOException("The client stopped the transfer.");
            if (op != Ack) continue;
            var number = BinaryPrimitives.ReadUInt16BigEndian(r.Buffer.AsSpan(2));
            // Map the 16-bit number back onto the window we sent. An ACK for the block before the window
            // means "nothing new arrived": the caller sends the window again straight away.
            for (var block = to; block >= from - 1; block--)
                if ((ushort)(block & 0xFFFF) == number) return block;
        }
    }

    private async Task<bool> SendAndWaitAsync(UdpClient udp, IPEndPoint client, byte[] packet, ushort ackFor, TimeSpan timeout, CancellationToken ct)
    {
        for (var attempt = 0; attempt <= Retries; attempt++)
        {
            await udp.SendAsync(packet, client, ct).ConfigureAwait(false);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(timeout);
            try
            {
                while (true)
                {
                    var r = await udp.ReceiveAsync(wait.Token).ConfigureAwait(false);
                    if (!r.RemoteEndPoint.Equals(client) || r.Buffer.Length < 4) continue;
                    var op = BinaryPrimitives.ReadUInt16BigEndian(r.Buffer);
                    if (op == Error) return false;
                    if (op == Ack && BinaryPrimitives.ReadUInt16BigEndian(r.Buffer.AsSpan(2)) == ackFor) return true;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        return false;
    }

    private static Task SendErrorAsync(UdpClient udp, IPEndPoint client, ushort code, string message, CancellationToken ct)
    {
        var bytes = new byte[4 + Encoding.ASCII.GetByteCount(message) + 1];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, Error);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(2), code);
        Encoding.ASCII.GetBytes(message, bytes.AsSpan(4));
        return udp.SendAsync(bytes, client, ct).AsTask();
    }

    public async ValueTask DisposeAsync()
    {
        if (_stop is not null) await _stop.CancelAsync().ConfigureAwait(false);
        _listener?.Dispose();
        if (_loop is not null) { try { await _loop.ConfigureAwait(false); } catch (OperationCanceledException) { } }
        _stop?.Dispose();
    }
}
