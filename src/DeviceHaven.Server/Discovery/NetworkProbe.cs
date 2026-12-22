using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Discovery;

/// <summary>What one address answered: a ping, and which of the checked ports took a connection.</summary>
public sealed record ProbeHit(bool Replied, IReadOnlyList<int> OpenPorts)
{
    public bool Alive => Replied || OpenPorts.Count > 0;
}

/// <summary>Everything discovery does on the network, behind one interface so tests never touch a real network.</summary>
public interface INetworkProbe
{
    Task<ProbeHit> ProbeAsync(IPAddress address, IReadOnlyList<int> ports, CancellationToken ct);

    /// <summary>Addresses the server has talked to recently and their network cards (its ARP table): IP → MAC.</summary>
    IReadOnlyDictionary<string, string> Neighbours();

    Task<string?> NameOfAsync(IPAddress address, CancellationToken ct);

    /// <summary>The server's own IPv4 addresses on its private networks, with their prefix length.</summary>
    IReadOnlyList<(IPAddress Address, int Prefix)> LocalAddresses();
}

/// <summary>The real thing: ping, a short TCP connect to each port, the kernel's neighbour table and reverse DNS.</summary>
public sealed class SystemNetworkProbe(ILogger<SystemNetworkProbe> log) : INetworkProbe
{
    private static readonly TimeSpan PingWait = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan ConnectWait = TimeSpan.FromMilliseconds(700);
    private static readonly string[] VirtualAdapters = ["docker", "br-", "veth", "virbr", "cni", "flannel", "lxcbr", "vmnet", "vboxnet", "podman", "tailscale", "zt"];
    private bool _pingWarned;

    /// <summary>A container, VM or VPN network by its name, not one a cable or Wi-Fi is on.</summary>
    public static bool IsVirtual(string name) => VirtualAdapters.Any(v => name.StartsWith(v, StringComparison.OrdinalIgnoreCase));

    public async Task<ProbeHit> ProbeAsync(IPAddress address, IReadOnlyList<int> ports, CancellationToken ct)
    {
        var ping = PingAsync(address);
        var connects = ports.Select(p => ConnectAsync(address, p, ct)).ToList();
        await Task.WhenAll(connects.Cast<Task>().Append(ping));
        return new ProbeHit(ping.Result, connects.Where(c => c.Result > 0).Select(c => c.Result).Order().ToList());
    }

    private async Task<bool> PingAsync(IPAddress address)
    {
        try
        {
            using var p = new Ping();
            return (await p.SendPingAsync(address, (int)PingWait.TotalMilliseconds)).Status == IPStatus.Success;
        }
        catch (Exception ex) when (ex is PingException or PlatformNotSupportedException or InvalidOperationException or SocketException)
        {
            if (!_pingWarned) { _pingWarned = true; log.LogInformation("Ping isn't available to the server ({Message}); scanning by ports only", ex.Message); }
            return false;
        }
    }

    private static async Task<int> ConnectAsync(IPAddress address, int port, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ConnectWait);
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(address, port, timeout.Token);
            return port;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException) { return 0; }
    }

    public IReadOnlyDictionary<string, string> Neighbours()
    {
        var map = new Dictionary<string, string>();
        // Linux keeps it in /proc/net/arp: IP address, HW type, Flags, HW address, Mask, Device. Flags 0x2 means complete.
        const string arp = "/proc/net/arp";
        if (!OperatingSystem.IsLinux() || !File.Exists(arp)) return map;
        try
        {
            foreach (var line in File.ReadLines(arp).Skip(1))
            {
                var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (f.Length < 4 || !int.TryParse(f[2].Replace("0x", "", StringComparison.Ordinal), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var flags) || (flags & 2) == 0) continue;
                if (FoundKinds.Mac(f[3]) is { } mac && IPAddress.TryParse(f[0], out _)) map[f[0]] = mac;
            }
        }
        catch (IOException ex) { log.LogInformation("Couldn't read the neighbour table: {Message}", ex.Message); }
        return map;
    }

    public async Task<string?> NameOfAsync(IPAddress address, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var entry = await Dns.GetHostEntryAsync(address.ToString(), timeout.Token);
            var name = entry.HostName.TrimEnd('.');
            return name.Length == 0 || IPAddress.TryParse(name, out _) ? null : name;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ArgumentException) { return null; }
    }

    public IReadOnlyList<(IPAddress Address, int Prefix)> LocalAddresses()
    {
        var list = new List<(IPAddress, int)>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                if (IsVirtual(nic.Name)) continue;
                foreach (var u in nic.GetIPProperties().UnicastAddresses)
                    if (u.Address.AddressFamily == AddressFamily.InterNetwork && WakeOnLan.IsPrivate(u.Address)) list.Add((u.Address, u.PrefixLength));
            }
        }
        catch (NetworkInformationException ex) { log.LogInformation("Couldn't list the server's networks: {Message}", ex.Message); }
        return list;
    }
}
