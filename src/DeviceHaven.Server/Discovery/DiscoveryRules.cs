using System.Net;

namespace DeviceHaven.Server.Discovery;

/// <summary>The kinds of device discovery tells apart, from its open ports and who made its network card.</summary>
public static class DeviceKinds
{
    public const string Windows = "windows";
    public const string Linux = "linux";
    public const string Proxmox = "proxmox";
    public const string Printer = "printer";
    public const string Apple = "apple";
    public const string Network = "network";
    public const string Unknown = "unknown";
    public static readonly IReadOnlyList<string> All = [Windows, Linux, Proxmox, Printer, Apple, Network, Unknown];

    /// <summary>Ports checked on every address: SSH, web, file sharing, Remote Desktop, screen sharing, Proxmox, printing, iPhone sync.</summary>
    public static readonly IReadOnlyList<int> Ports = [22, 80, 443, 445, 3389, 5900, 8006, 9100, 631, 62078];

    private static readonly string[] NetworkMakers =
    [
        "Ubiquiti", "Cisco", "Meraki", "Netgear", "TP-LINK", "TP-Link", "MikroTik", "Routerboard", "Aruba", "Juniper", "Zyxel", "ZyXEL",
        "D-Link", "Fortinet", "SonicWall", "Ruckus", "EnGenius", "Grandstream", "Synology", "QNAP", "Netgate", "Draytek", "ASUSTek",
    ];
    private static readonly string[] PrinterMakers = ["Brother", "Canon", "Seiko Epson", "Epson", "Lexmark", "Kyocera", "Xerox", "Ricoh", "Konica", "Zebra"];
    private static readonly string[] LinuxMakers = ["Raspberry Pi"];

    /// <summary>
    /// A best guess, in this order: a Proxmox host answers on 8006; printers on 9100 or 631; Apple by its maker or the iPhone
    /// sync port; network gear (and NAS boxes) by its maker; Windows by Remote Desktop, or file sharing without SSH; then SSH.
    /// </summary>
    public static string Guess(IReadOnlyCollection<int> ports, string? vendor, string? hostname = null)
    {
        bool Has(int p) => ports.Contains(p);
        bool Maker(string[] names) => vendor is { Length: > 0 } v && names.Any(n => v.Contains(n, StringComparison.OrdinalIgnoreCase));
        if (Has(8006)) return Proxmox;
        if (Has(3389)) return Windows;
        if (Has(9100) || Has(631) || Maker(PrinterMakers)) return Printer;
        if (Has(62078) || Maker(["Apple"])) return Apple;
        if (Maker(NetworkMakers)) return Network;
        if (Has(445) && !Has(22)) return Windows;
        if (Has(22) || Maker(LinuxMakers)) return Linux;
        if (hostname is { Length: > 0 } h && (h.StartsWith("DESKTOP-", StringComparison.OrdinalIgnoreCase) || h.StartsWith("LAPTOP-", StringComparison.OrdinalIgnoreCase))) return Windows;
        return Unknown;
    }

    /// <summary>"AA:BB:CC:DD:EE:FF" from any common way of writing it; null if it isn't a real one.</summary>
    public static string? Mac(string? text)
    {
        if (DeviceHaven.Shared.WakeOnLan.ParseMac(text) is not { } b) return null;
        return string.Join(':', b.Select(x => x.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)));
    }

    /// <summary>A MAC address the device made up (phones and laptops do this on Wi-Fi), so its maker can't be told.</summary>
    public static bool IsRandomMac(string? mac) =>
        DeviceHaven.Shared.WakeOnLan.ParseMac(mac) is { } b && (b[0] & 0x02) != 0;
}

/// <summary>A PC DeviceHaven manages, by the network addresses it reports.</summary>
public sealed record ManagedAddresses(Guid DeviceId, string Name, IReadOnlySet<string> Macs, IReadOnlySet<string> Ips);

/// <summary>Which managed PC (if any) a found device is: by its network card first, then by its address.</summary>
public static class DiscoveryMatch
{
    public static ManagedAddresses? Find(IReadOnlyList<ManagedAddresses> managed, string? mac, string? ip)
    {
        if (DeviceKinds.Mac(mac) is { } m && managed.FirstOrDefault(d => d.Macs.Contains(m)) is { } byMac) return byMac;
        // An address alone only counts when no PC reports a different card for it (addresses move between devices).
        if (ip is { Length: > 0 } && IPAddress.TryParse(ip, out _))
        {
            var byIp = managed.Where(d => d.Ips.Contains(ip)).ToList();
            if (byIp.Count == 1 && (mac is null || byIp[0].Macs.Count == 0)) return byIp[0];
        }
        return null;
    }
}
