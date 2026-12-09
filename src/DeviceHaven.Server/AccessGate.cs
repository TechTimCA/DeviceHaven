using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;

namespace DeviceHaven.Server;

/// <summary>An address range like 192.168.1.0/24 or fd00::/8.</summary>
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

    /// <summary>Who may open the console, and which proxies are trusted to say who a visitor really is.</summary>
    private sealed record Rules(IReadOnlyList<IpRange> Console, bool ConsoleFromAnywhere, IReadOnlyList<IpRange> Proxies);

    private volatile Rules _rules;
    private readonly int _agentPort;
    private readonly TimeProvider _time;
    private readonly ILogger<AccessGate> _log;
    private readonly ConcurrentDictionary<IPAddress, Strikes> _strikes = new();
    private readonly ConcurrentDictionary<IPAddress, DateTimeOffset> _seenProxies = new();

    public AccessGate(IOptions<ServerOptions> options, TimeProvider time, ILogger<AccessGate> log)
    {
        _time = time;
        _log = log;
        _agentPort = options.Value.AgentPort;
        _rules = Build(options.Value.ConsoleNetworks, options.Value.TrustedProxies);
    }

    /// <summary>Applies new console networks and trusted proxies straight away (from the console's settings).</summary>
    public void Reload(string? consoleNetworks, string? trustedProxies) => _rules = Build(consoleNetworks, trustedProxies);

    private Rules Build(string? consoleNetworks, string? trustedProxies)
    {
        var configured = Split(consoleNetworks);
        var anywhere = configured.Any(c => c.Equals("any", StringComparison.OrdinalIgnoreCase));
        var ranges = new List<IpRange>();
        foreach (var text in configured.Length == 0 || configured.Any(c => c.Equals("local", StringComparison.OrdinalIgnoreCase))
                     ? LocalNetworks.Concat(configured) : configured)
        {
            if (text.Equals("local", StringComparison.OrdinalIgnoreCase) || text.Equals("any", StringComparison.OrdinalIgnoreCase)) continue;
            if (IpRange.TryParse(text, out var range)) ranges.Add(range!);
            else _log.LogWarning("Ignoring console network '{Range}': not an address or range", text);
        }
        var proxies = new List<IpRange>();
        foreach (var text in Split(trustedProxies))
        {
            if (IpRange.TryParse(text, out var range)) proxies.Add(range!);
            else _log.LogWarning("Ignoring trusted proxy '{Range}': not an address or range", text);
        }
        return new Rules(ranges, anywhere, proxies);
    }

    private static string[] Split(string? text) => (text ?? "").Split([',', ';', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Checks a list of addresses or ranges; returns the problem, or null when every entry is fine.</summary>
    public static string? Problem(string? text, bool allowWords)
    {
        foreach (var t in Split(text))
        {
            if (allowWords && (t.Equals("local", StringComparison.OrdinalIgnoreCase) || t.Equals("any", StringComparison.OrdinalIgnoreCase))) continue;
            if (!IpRange.TryParse(t, out _)) return $"'{t}' isn't an address or range like 192.168.1.0/24.";
        }
        return null;
    }

    public string ConsoleNetworksText => _rules.ConsoleFromAnywhere ? "anywhere" : string.Join(", ", _rules.Console);

    /// <summary>Proxies that passed on visitors' addresses but aren't trusted yet (seen in the last day), to suggest in the console.</summary>
    public IReadOnlyList<string> UntrustedProxiesSeen()
    {
        var since = _time.GetUtcNow().AddDays(-1);
        return _seenProxies.Where(p => p.Value > since && !_rules.Proxies.Any(r => r.Contains(p.Key)))
            .Select(p => p.Key.ToString()).Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// When the request comes from a proxy you trust (a Cloudflare tunnel, Nginx Proxy Manager), the visitor's real
    /// address is the last one in X-Forwarded-For that isn't one of your proxies. From anywhere else the header is
    /// ignored, so nobody can pretend to be at home by sending it.
    /// </summary>
    public void UseRealAddress(HttpContext context)
    {
        var peer = context.Connection.RemoteIpAddress;
        if (peer is null || !context.Request.Headers.TryGetValue("X-Forwarded-For", out var header)) return;
        if (peer.IsIPv4MappedToIPv6) peer = peer.MapToIPv4();
        var proxies = _rules.Proxies;
        if (!proxies.Any(r => r.Contains(peer)))
        {
            if (_seenProxies.Count < 100 || _seenProxies.ContainsKey(peer)) _seenProxies[peer] = _time.GetUtcNow();
            return;
        }
        var hops = header.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = hops.Length - 1; i >= 0; i--)
        {
            if (!IPAddress.TryParse(hops[i], out var hop)) return;   // garbled: keep the proxy's address
            if (hop.IsIPv4MappedToIPv6) hop = hop.MapToIPv4();
            if (i > 0 && proxies.Any(r => r.Contains(hop))) continue;
            context.Connection.RemoteIpAddress = hop;
            return;
        }
    }

    public bool ConsoleAllowedFrom(IPAddress? ip)
    {
        var rules = _rules;
        return rules.ConsoleFromAnywhere || (ip is not null && rules.Console.Any(r => r.Contains(ip)));
    }

    public static bool IsAgentPath(PathString path) =>
        path.StartsWithSegments("/api/agent") || path.Equals("/api/health", StringComparison.OrdinalIgnoreCase);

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
