using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace DeviceHaven.Shared;

/// <summary>
/// Wake-on-LAN "magic packets": 6 × 0xFF then the PC's network card address 16 times,
/// sent as a UDP broadcast on the PC's own network. Routers don't pass broadcasts on,
/// so the packet must come from the same network: the server when it's there, or
/// another PC that's online at the same place.
/// </summary>
public static class WakeOnLan
{
    public const int MaxMacs = 8;
    public const int MaxBroadcasts = 4;

    /// <summary>"AA-BB-CC-DD-EE-FF", "aa:bb:cc:dd:ee:ff" or "AABBCCDDEEFF" → 6 bytes; null if it isn't one (or is all zeros/ones).</summary>
    public static byte[]? ParseMac(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var hex = text.Replace("-", "", StringComparison.Ordinal).Replace(":", "", StringComparison.Ordinal).Trim();
        if (hex.Length != 12) return null;
        var bytes = new byte[6];
        for (var i = 0; i < 6; i++)
            if (!byte.TryParse(hex.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i])) return null;
        if (bytes.All(b => b == 0) || bytes.All(b => b == 0xFF)) return null;
        return bytes;
    }

    public static string FormatMac(byte[] mac) => string.Join('-', mac.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));

    public static byte[] Packet(byte[] mac)
    {
        var packet = new byte[102];
        for (var i = 0; i < 6; i++) packet[i] = 0xFF;
        for (var i = 1; i <= 16; i++) Buffer.BlockCopy(mac, 0, packet, i * 6, 6);
        return packet;
    }

    /// <summary>
    /// Only broadcasts on private networks: the global broadcast address, or a private
    /// address ending in .255. Stops a wake request being turned into traffic aimed at the internet.
    /// </summary>
    public static bool IsAllowedBroadcast(string? text) =>
        IPAddress.TryParse(text, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork
        && (ip.Equals(IPAddress.Broadcast) || (ip.GetAddressBytes()[3] == 255 && IsPrivate(ip)));

    public static bool IsPrivate(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b.Length == 4 && (b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168));
    }

    /// <summary>The /24 broadcast address for a private IPv4 address (home networks are almost always /24).</summary>
    public static string? SubnetBroadcast(string? ipv4) =>
        IPAddress.TryParse(ipv4, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork && IsPrivate(ip)
            ? $"{ip.GetAddressBytes()[0]}.{ip.GetAddressBytes()[1]}.{ip.GetAddressBytes()[2]}.255"
            : null;

    /// <summary>Sends a packet for each address to each broadcast address, on ports 9 and 7. Returns packets sent.</summary>
    public static async Task<int> SendAsync(IEnumerable<string> macs, IEnumerable<string> broadcasts, CancellationToken ct)
    {
        var packets = macs.Select(ParseMac).OfType<byte[]>().Take(MaxMacs).Select(Packet).ToList();
        var targets = broadcasts.Where(IsAllowedBroadcast).Distinct().Take(MaxBroadcasts).Select(IPAddress.Parse).ToList();
        if (targets.Count == 0) targets.Add(IPAddress.Broadcast);
        using var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        var sent = 0;
        foreach (var packet in packets)
        {
            foreach (var target in targets)
            {
                foreach (var port in new[] { 9, 7 })
                {
                    try { await udp.SendAsync(packet, new IPEndPoint(target, port), ct).ConfigureAwait(false); sent++; }
                    catch (SocketException) { }
                }
            }
        }
        return sent;
    }
}
