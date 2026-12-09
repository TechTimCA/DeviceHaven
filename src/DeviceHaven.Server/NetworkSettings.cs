using System.Net;
using System.Text.Json;
using DeviceHaven.Server.Data;
using Microsoft.Extensions.Options;

namespace DeviceHaven.Server;

/// <summary>Applies the saved network settings on top of server.json, at start-up and whenever they're saved.</summary>
public sealed class NetworkConfig
{
    private readonly Store _store;
    private readonly ServerOptions _options;
    private readonly AccessGate _gate;
    private readonly string? _fileUrl, _fileConsole, _fileProxies;

    public NetworkConfig(Store store, IOptions<ServerOptions> options, AccessGate gate)
    {
        _store = store;
        _options = options.Value;
        _gate = gate;
        _fileUrl = _options.PublicUrl;
        _fileConsole = _options.ConsoleNetworks;
        _fileProxies = _options.TrustedProxies;
    }

    public NetworkSettings Saved => _store.GetNetworkSettings();

    /// <summary>What's in effect: the console's setting where there is one, otherwise server.json's.</summary>
    public NetworkSettings Effective
    {
        get
        {
            var s = Saved;
            return new(Blank(s.HomeUrl) ?? Blank(_fileUrl), Blank(s.ConsoleNetworks) ?? Blank(_fileConsole), Blank(s.TrustedProxies) ?? Blank(_fileProxies));
        }
    }

    public void Apply()
    {
        var e = Effective;
        _options.PublicUrl = e.HomeUrl;
        _gate.Reload(e.ConsoleNetworks, e.TrustedProxies);
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>
    /// Why an address might not work for PCs away from your home network: a bare name like "devicehaven" is only
    /// known to your home DNS. Null when it looks fine.
    /// </summary>
    public static string? AddressWarning(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        if (IPAddress.TryParse(uri.Host, out _)) return null;
        return uri.Host.Contains('.', StringComparison.Ordinal)
            ? null
            : $"\"{uri.Host}\" is a name only your home network knows. PCs connecting through a VPN or from another network may not find it; use the server's IP address or a full name like devicehaven.example.com.";
    }
}
