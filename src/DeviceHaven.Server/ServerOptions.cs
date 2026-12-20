namespace DeviceHaven.Server;

/// <summary>Bound from the "DeviceHaven" section of appsettings.json.</summary>
public sealed class ServerOptions
{
    public const string Section = "DeviceHaven";

    /// <summary>HTTPS port agents and the dashboard connect to.</summary>
    public int Port { get; set; } = 8443;

    /// <summary>
    /// A second HTTPS port that answers agents only (check-ins, enrolment,
    /// live link). This is the one to forward on your router so PCs away from
    /// home can report in; the console isn't reachable on it. 0 turns it off.
    /// </summary>
    public int AgentPort { get; set; } = 8444;

    /// <summary>
    /// Where people may open the console from: "local" (the default: home
    /// networks, Tailscale and VPN ranges), extra ranges such as
    /// "local, 203.0.113.0/24", or "any".
    /// </summary>
    public string? ConsoleNetworks { get; set; }

    /// <summary>Folder holding DeviceHaven-Agent.msi and version.txt. Defaults to "agent" next to the server.</summary>
    public string? AgentPackageFolder { get; set; }

    /// <summary>Folder holding DeviceHaven.Boot.exe (the network install program). Defaults to "boot" next to the server.</summary>
    public string? BootHelperFolder { get; set; }

    /// <summary>UDP port for network boot (TFTP). PCs always ask on 69; change it only for testing.</summary>
    public int TftpPort { get; set; } = 69;

    /// <summary>
    /// TCP port PCs starting from the network load Windows PE from, over plain HTTP (iPXE can't check this
    /// server's own certificate). Only the boot files are on it, and only while network installs are on.
    /// </summary>
    public int BootHttpPort { get; set; } = 8080;

    /// <summary>Largest MSI/EXE you can upload as a package, in MB.</summary>
    public int PackageMaxMB { get; set; } = 2048;

    /// <summary>
    /// Where the database, certificate and keys live. Defaults to
    /// %ProgramData%\DeviceHaven\Server on Windows.
    /// </summary>
    public string? DataDirectory { get; set; }

    /// <summary>
    /// The address agents should use, put into the install command shown
    /// with each enrolment code. Defaults to https://{machine name}:{port}.
    /// </summary>
    public string? PublicUrl { get; set; }

    /// <summary>
    /// Proxies in front of this server (a Cloudflare tunnel, Nginx Proxy Manager), as addresses or ranges. Requests
    /// from them carry the visitor's real address in X-Forwarded-For, which sign-in limits, the console network rule
    /// and the audit log then use. Empty: no proxy is trusted and the header is ignored. Can also be set in the console.
    /// </summary>
    public string? TrustedProxies { get; set; }

    /// <summary>Enrolment attempts allowed per IP address per minute.</summary>
    public int EnrollPerMinute { get; set; } = 10;

    /// <summary>Sign-in attempts allowed per IP address per minute (on top of the per-account lock).</summary>
    public int LoginPerMinute { get; set; } = 10;

    /// <summary>Checks for problems and sends alerts once a minute. Tests switch it off and run checks themselves.</summary>
    public bool AlertMonitor { get; set; } = true;

    /// <summary>
    /// Downloads vulnerability data (Microsoft security updates, the NVD, CISA's known exploited list) every
    /// 12 hours. Tests switch it off; it can also be turned off in the console.
    /// </summary>
    public bool VulnerabilityFeeds { get; set; } = true;

    /// <summary>Looks for a new DeviceHaven release on GitHub every 6 hours. Tests switch it off.</summary>
    public bool UpdateChecks { get; set; } = true;

    public string ResolveDataDirectory()
    {
        var dir = DataDirectory;
        if (string.IsNullOrWhiteSpace(dir))
        {
            dir = OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DeviceHaven", "Server")
                : "/var/lib/devicehaven";
        }
        Directory.CreateDirectory(dir);
        // Linux: only the service account may open the data folder (database, certificate, keys).
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
            catch (UnauthorizedAccessException) { }
        }
        return dir;
    }

    /// <summary>
    /// The address PCs are told to use. With none set, it's this server's own IPv4 address on the network,
    /// not its computer name: a bare name like "devicehaven" only works where the local DNS knows it, so PCs
    /// connecting through a VPN or from another network couldn't find the server.
    /// </summary>
    public string ResolvePublicUrl() =>
        string.IsNullOrWhiteSpace(PublicUrl)
            ? $"https://{LocalAddress() ?? Environment.MachineName.ToLowerInvariant()}:{Port}"
            : PublicUrl.TrimEnd('/');

    /// <summary>The server's main IPv4 address: the one on the network with a gateway, private ranges first.</summary>
    internal static string? LocalAddress()
    {
        try
        {
            var candidates = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up
                    && n.NetworkInterfaceType is not (System.Net.NetworkInformation.NetworkInterfaceType.Loopback
                        or System.Net.NetworkInformation.NetworkInterfaceType.Tunnel))
                .Select(n => (Props: n.GetIPProperties(), Name: n.Name))
                .Where(n => !n.Name.StartsWith("docker", StringComparison.OrdinalIgnoreCase) && !n.Name.StartsWith("br-", StringComparison.Ordinal)
                    && !n.Name.StartsWith("veth", StringComparison.Ordinal) && !n.Name.StartsWith("tailscale", StringComparison.OrdinalIgnoreCase))
                .SelectMany(n => n.Props.UnicastAddresses
                    .Where(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                        && !System.Net.IPAddress.IsLoopback(a.Address) && !a.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                    .Select(a => (Address: a.Address, HasGateway: n.Props.GatewayAddresses.Any(g =>
                        g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !g.Address.Equals(System.Net.IPAddress.Any)))))
                .OrderByDescending(a => a.HasGateway)
                .ThenByDescending(a => DeviceHaven.Shared.WakeOnLan.IsPrivate(a.Address))
                .ToList();
            return candidates.Count > 0 ? candidates[0].Address.ToString() : null;
        }
        catch (System.Net.NetworkInformation.NetworkInformationException) { return null; }
    }
}
