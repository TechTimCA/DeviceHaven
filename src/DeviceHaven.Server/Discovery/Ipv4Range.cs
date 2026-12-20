using System.Globalization;
using System.Net;
using System.Net.Sockets;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Discovery;

/// <summary>
/// A network to scan, like 192.168.1.0/24, or one address. Only private networks (10.x, 172.16 to 31.x, 192.168.x)
/// and at most a /22 (1,024 addresses) each, so a typo can't turn into a scan of someone else's network.
/// </summary>
public readonly record struct Ipv4Range(uint Network, int Prefix)
{
    public const int LargestPrefix = 22;
    public const int MaxRanges = 8;
    public const int MaxAddresses = 4096;

    public uint Size => 1u << (32 - Prefix);

    /// <summary>The addresses a device can have: without the network and broadcast addresses, except in a /31 or /32.</summary>
    public IEnumerable<IPAddress> Hosts()
    {
        var first = Prefix <= 30 ? Network + 1 : Network;
        var last = Prefix <= 30 ? Network + Size - 2 : Network + Size - 1;
        for (var a = first; a <= last && a >= first; a++) yield return ToAddress(a);
    }

    public int HostCount => Prefix <= 30 ? (int)Size - 2 : (int)Size;

    public bool Contains(IPAddress address) =>
        ToUInt(address) is { } a && (a & Mask(Prefix)) == Network;

    public override string ToString() => $"{ToAddress(Network)}/{Prefix.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>"192.168.1.0/24", "192.168.1.7" (one address) or "192.168.1.7/24" (its network). Null with the reason when it can't be scanned.</summary>
    public static (Ipv4Range? Range, string? Error) Parse(string? text)
    {
        var t = (text ?? "").Trim();
        if (t.Length == 0) return (null, "Enter a network, like 192.168.1.0/24.");
        var slash = t.IndexOf('/', StringComparison.Ordinal);
        var addressText = slash < 0 ? t : t[..slash];
        var prefix = 32;
        if (slash >= 0 && !int.TryParse(t[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out prefix))
            return (null, $"\"{t}\" isn't a network. Write it like 192.168.1.0/24.");
        if (!IPAddress.TryParse(addressText, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork || addressText.Count(c => c == '.') != 3)
            return (null, $"\"{t}\" isn't a network. Write it like 192.168.1.0/24.");
        if (prefix is < 0 or > 32) return (null, $"\"{t}\": the number after / is between 22 and 32.");
        if (prefix < LargestPrefix)
            return (null, $"{t} is too big to scan in one go: at most a /{LargestPrefix} (1,024 addresses). Split it into smaller networks, like {ToAddress(ToUInt(ip)!.Value & Mask(24))}/24.");
        if (!WakeOnLan.IsPrivate(ip))
            return (null, $"{t} isn't a private network. DeviceHaven scans only your own networks: 10.x, 172.16 to 172.31.x and 192.168.x.");
        return (new Ipv4Range(ToUInt(ip)!.Value & Mask(prefix), prefix), null);
    }

    /// <summary>A list of networks, one per line or separated by commas. Duplicates go; the total is capped.</summary>
    public static (IReadOnlyList<Ipv4Range> Ranges, string? Error) ParseList(IEnumerable<string>? lines)
    {
        var list = new List<Ipv4Range>();
        foreach (var line in (lines ?? []).SelectMany(l => (l ?? "").Split([',', '\n', '\r', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        {
            var (range, error) = Parse(line);
            if (error is not null) return ([], error);
            if (!list.Contains(range!.Value)) list.Add(range.Value);
        }
        if (list.Count > MaxRanges) return ([], $"Scan at most {MaxRanges} networks at a time.");
        if (list.Sum(r => r.HostCount) > MaxAddresses) return ([], $"That's more than {MaxAddresses:N0} addresses. Scan fewer or smaller networks.");
        return (list, null);
    }

    /// <summary>The network a server or PC address is on, kept to a /24 when its own network is bigger than a /22.</summary>
    public static Ipv4Range? Around(IPAddress address, int prefix)
    {
        if (ToUInt(address) is not { } a || !WakeOnLan.IsPrivate(address)) return null;
        var p = prefix < LargestPrefix ? 24 : Math.Min(prefix, 32);
        return new Ipv4Range(a & Mask(p), p);
    }

    public static uint Mask(int prefix) => prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);

    public static uint? ToUInt(IPAddress? address)
    {
        if (address is null) return null;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetwork) return null;
        var b = address.GetAddressBytes();
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }

    public static IPAddress ToAddress(uint a) => new([(byte)(a >> 24), (byte)(a >> 16), (byte)(a >> 8), (byte)a]);
}
