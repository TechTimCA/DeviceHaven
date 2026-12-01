using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;

namespace DeviceHaven.Server;

/// <summary>An address range like 192.168.6.0/24 or fd00::/8.</summary>
public sealed record IpRange(IPAddress Network, int PrefixLength)
{
    public static bool TryParse(string text, out IpRange? range)
    {
        range = null;
        var parts = text.Trim().Split('/');
        if (!IPAddress.TryParse(parts[0], out var ip)) return false;
        var max = ip.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        var prefix = max;
        if (parts.Length == 2 && (!int.TryParse(parts[1], out prefix) || prefix < 0 || prefix > max)) return false;
        if (parts.Length > 2) return false;
        range = new IpRange(ip, prefix);
        return true;
    }

    public bool Contains(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != Network.AddressFamily) return false;
        var a = address.GetAddressBytes();
        var n = Network.GetAddressBytes();
        var bits = PrefixLength;
        for (var i = 0; i < a.Length && bits > 0; i++, bits -= 8)
        {
            var mask = bits >= 8 ? 0xFF : (byte)(0xFF << (8 - bits));
            if ((a[i] & mask) != (n[i] & mask)) return false;
        }
        return true;
    }

    public override string ToString() => $"{Network}/{PrefixLength}";
}

/// <summary>
/// Decides who may reach what. Two doors:
/// <list type="bullet">
/// <item>The <b>agent port</b> (8444, the one you forward on your router) answers only
/// agent check-ins, enrolment and the live link. The console and sign-in don't exist there.</item>
/// <item>The <b>console port</b> (8443) answers the console only from your own networks
/// (home LAN, Tailscale, WireGuard/VPN). Agents may use it too, from anywhere.</item>
/// </list>
/// Addresses that keep sending bad device tokens are blocked for an hour.
/// </summary>
public sealed class AccessGate
{
    /// <summary>Private and VPN ranges: loopback, RFC 1918, Tailscale (CGNAT), IPv6 unique-local and link-local.</summary>
    public static readonly IReadOnlyList<string> LocalNetworks =
        ["127.0.0.0/8", "::1/128", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "100.64.0.0/10", "fc00::/7", "fe80::/10"];

    private const int MaxBadTokens = 30;
    private static readonly TimeSpan BadTokenWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan BlockFor = TimeSpan.FromHours(1);

    private readonly IReadOnlyList<IpRange> _consoleNetworks;
    private readonly bool _consoleFromAnywhere;
    private readonly int _agentPort;
    private readonly TimeProvider _time;
    private readonly ILogger<AccessGate> _log;
    private readonly ConcurrentDictionary<IPAddress, Strikes> _strikes = new();

    public AccessGate(IOptions<ServerOptions> options, TimeProvider time, ILogger<AccessGate> log)
    {
        _time = time;
        _log = log;
        _agentPort = options.Value.AgentPort;
        var configured = (options.Value.ConsoleNetworks ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries);
        _consoleFromAnywhere = configured.Any(c => c.Equals("any", StringComparison.OrdinalIgnoreCase));
        var ranges = new List<IpRange>();
        foreach (var text in configured.Length == 0 || configured.Any(c => c.Equals("local", StringComparison.OrdinalIgnoreCase))
                     ? LocalNetworks.Concat(configured) : configured)
        {
            if (text.Equals("local", StringComparison.OrdinalIgnoreCase) || text.Equals("any", StringComparison.OrdinalIgnoreCase)) continue;
            if (IpRange.TryParse(text, out var range)) ranges.Add(range!);
            else log.LogWarning("Ignoring console network '{Range}': not an address or range", text);
        }
        _consoleNetworks = ranges;
    }

    public string ConsoleNetworksText => _consoleFromAnywhere ? "anywhere" : string.Join(", ", _consoleNetworks);

    public static bool IsAgentPath(PathString path) =>
        path.StartsWithSegments("/api/agent") || path.Equals("/api/health", StringComparison.OrdinalIgnoreCase);

    public bool ConsoleAllowedFrom(IPAddress? ip) =>
        _consoleFromAnywhere || (ip is not null && _consoleNetworks.Any(r => r.Contains(ip)));

    /// <summary>Returns a status code to stop the request with, or null to let it through.</summary>
    public int? Check(HttpContext context)
    {
        var ip = context.Connection.RemoteIpAddress;
        var agentPath = IsAgentPath(context.Request.Path);

        if (agentPath && ip is not null && IsBlocked(ip)) return StatusCodes.Status429TooManyRequests;

        // The internet-facing port: agents only. Everything else simply isn't there.
        if (_agentPort > 0 && context.Connection.LocalPort == _agentPort)
            return agentPath ? null : StatusCodes.Status404NotFound;

        // The console port: agents from anywhere, people only from your own networks.
        if (agentPath || ConsoleAllowedFrom(ip)) return null;
        return StatusCodes.Status403Forbidden;
    }

    /// <summary>Counts bad device tokens per address and blocks persistent guessers.</summary>
    public void Observe(HttpContext context)
    {
        if (context.Response.StatusCode != StatusCodes.Status401Unauthorized || !IsAgentPath(context.Request.Path)) return;
        var ip = context.Connection.RemoteIpAddress;
        if (ip is null || IPAddress.IsLoopback(ip)) return;
        var now = _time.GetUtcNow();
        var strikes = _strikes.AddOrUpdate(ip,
            _ => new Strikes(1, now, null),
            (_, s) => now - s.WindowStart > BadTokenWindow ? new Strikes(1, now, s.BlockedUntil) : s with { Count = s.Count + 1 });
        if (strikes.Count >= MaxBadTokens && !(strikes.BlockedUntil > now))
        {
            _strikes[ip] = strikes with { BlockedUntil = now + BlockFor, Count = 0, WindowStart = now };
            _log.LogWarning("Blocked {Ip} for an hour after {Count} bad device tokens", ip, MaxBadTokens);
        }
        if (_strikes.Count > 10_000) _strikes.Clear();   // never let the table grow without limit
    }

    private bool IsBlocked(IPAddress ip) =>
        _strikes.TryGetValue(ip, out var s) && s.BlockedUntil is { } until && until > _time.GetUtcNow();

    private sealed record Strikes(int Count, DateTimeOffset WindowStart, DateTimeOffset? BlockedUntil);
}
