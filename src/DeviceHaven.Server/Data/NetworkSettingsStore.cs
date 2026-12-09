using System.Text.Json;

namespace DeviceHaven.Server.Data;

/// <summary>
/// Network settings changed in the console: the address PCs use at home, where the console opens from, and the
/// proxies trusted to pass on visitors' real addresses. Anything left empty falls back to server.json.
/// </summary>
public sealed record NetworkSettings(string? HomeUrl = null, string? ConsoleNetworks = null, string? TrustedProxies = null);

public sealed partial class Store
{
    private const string NetworkKey = "server.network";

    public NetworkSettings GetNetworkSettings() =>
        GetSettingJson(NetworkKey) is { } json ? JsonSerializer.Deserialize<NetworkSettings>(json) ?? new() : new();

    public void SaveNetworkSettings(NetworkSettings settings) => SetSettingJson(NetworkKey, JsonSerializer.Serialize(settings));
}

