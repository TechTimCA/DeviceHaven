using System.Net.Security;
using System.Security.Cryptography;
using System.Text.Json;

namespace DeviceHaven.Server.Discovery;

/// <summary>A device the UniFi controller knows: its name there, and the switch or access point it's connected to.</summary>
public sealed record UniFiClient(string Mac, string? Ip, string? Name, string? Uplink, bool Wired);

/// <summary>What reading the controller gave: its clients, the certificate it showed, or why it didn't work.</summary>
public sealed record UniFiResult(IReadOnlyList<UniFiClient>? Clients, string? Fingerprint, string? Error);

/// <summary>
/// Reads the client list from a UniFi controller (UniFi OS console or the Network application) with a read-only API
/// key, through UniFi's own Integration API. Controllers usually have their own certificate: the first time you save
/// the settings DeviceHaven remembers the certificate it sees, and after that trusts only that one.
/// </summary>
public sealed class UniFiSource
{
    private const int MaxClients = 5000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Tests hand in a fake controller here.</summary>
    public HttpMessageHandler? HandlerOverride { get; set; }

    /// <summary>Checks the address: https, a host, no path beyond the console's own.</summary>
    public static (Uri? Uri, string? Error) CheckUrl(string? url)
    {
        if (!Uri.TryCreate(url?.Trim().TrimEnd('/'), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(uri.Host)
            || !string.IsNullOrEmpty(uri.Query) || uri.UserInfo.Length > 0)
            return (null, "Enter the controller's address, starting https://, like https://192.168.1.1 or https://unifi.example.lan:8443.");
        return (uri, null);
    }

    /// <summary>
    /// The clients on the chosen site (by its short name or display name; the first site when blank). With no saved
    /// certificate fingerprint, any certificate is accepted once and its fingerprint returned, to be saved.
    /// </summary>
    public async Task<UniFiResult> FetchAsync(string url, string? site, string apiKey, string? fingerprint, CancellationToken ct)
    {
        var (uri, problem) = CheckUrl(url);
        if (uri is null) return new(null, null, problem);
        string? seen = null;
        var handler = HandlerOverride ?? new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                {
                    if (cert is null) return false;
                    seen = Convert.ToHexString(SHA256.HashData(cert.GetRawCertData()));
                    if (fingerprint is { Length: > 0 }) return string.Equals(seen, fingerprint, StringComparison.OrdinalIgnoreCase);
                    return true;   // first contact: remembered by the caller, checked from then on
                },
            },
            ConnectTimeout = TimeSpan.FromSeconds(10),
        };
        using var client = new HttpClient(handler, disposeHandler: HandlerOverride is null) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.Add("X-API-KEY", apiKey);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        var root = uri.ToString().TrimEnd('/');
        try
        {
            // UniFi OS consoles put the Network application under /proxy/network; a self-hosted one serves it directly.
            string? api = null;
            JsonElement sites = default;
            foreach (var prefix in new[] { "/proxy/network/integration/v1", "/integration/v1" })
            {
                using var res = await client.GetAsync($"{root}{prefix}/sites?limit=200", ct);
                if (res.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                    return new(null, seen, "The controller didn't accept the API key. Create one in UniFi Network under Settings, Control Plane, Integrations.");
                if (!res.IsSuccessStatusCode) continue;
                sites = (await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct), cancellationToken: ct)).RootElement.Clone();
                api = $"{root}{prefix}";
                break;
            }
            if (api is null) return new(null, seen, "That address doesn't answer like a UniFi controller (UniFi Network 9 or later is needed for API keys).");
            var siteId = PickSite(sites, site);
            if (siteId is null) return new(null, seen, site is { Length: > 0 } ? $"The controller has no site called \"{site}\"." : "The controller has no sites.");

            var uplinks = new Dictionary<string, string>();
            foreach (var d in await PagesAsync(client, $"{api}/sites/{siteId}/devices", ct))
                if (Str(d, "id") is { } id) uplinks[id] = Str(d, "name") ?? Str(d, "model") ?? "UniFi device";

            var clients = new List<UniFiClient>();
            foreach (var c in await PagesAsync(client, $"{api}/sites/{siteId}/clients", ct))
            {
                if (DeviceKinds.Mac(Str(c, "macAddress")) is not { } mac) continue;
                var uplink = Str(c, "uplinkDeviceId") is { } u && uplinks.TryGetValue(u, out var n) ? n : null;
                clients.Add(new UniFiClient(mac, Str(c, "ipAddress"), Clip(Str(c, "name")), Clip(uplink), string.Equals(Str(c, "type"), "WIRED", StringComparison.OrdinalIgnoreCase)));
            }
            return new(clients, seen, null);
        }
        catch (HttpRequestException ex) when (fingerprint is { Length: > 0 } && seen is not null && !string.Equals(seen, fingerprint, StringComparison.OrdinalIgnoreCase))
        {
            _ = ex;
            return new(null, seen, "The controller's certificate has changed since you saved it. If you replaced it, save the UniFi settings again to trust the new one.");
        }
        catch (HttpRequestException ex) { return new(null, seen, $"Couldn't reach the controller: {ex.Message}"); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { return new(null, seen, "The controller didn't answer in time."); }
        catch (JsonException) { return new(null, seen, "The controller's answer wasn't what DeviceHaven expected."); }
    }

    private static string? PickSite(JsonElement sites, string? wanted)
    {
        if (!sites.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return null;
        foreach (var s in data.EnumerateArray())
            if (wanted is not { Length: > 0 } || string.Equals(Str(s, "internalReference"), wanted.Trim(), StringComparison.OrdinalIgnoreCase)
                || string.Equals(Str(s, "name"), wanted.Trim(), StringComparison.OrdinalIgnoreCase))
                return Str(s, "id");
        return null;
    }

    private static async Task<List<JsonElement>> PagesAsync(HttpClient client, string url, CancellationToken ct)
    {
        var list = new List<JsonElement>();
        for (var offset = 0; offset < MaxClients;)
        {
            using var res = await client.GetAsync($"{url}?offset={offset}&limit=200", ct);
            if (!res.IsSuccessStatusCode) break;
            var page = (await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct), cancellationToken: ct)).RootElement;
            if (!page.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) break;
            var n = 0;
            foreach (var item in data.EnumerateArray()) { list.Add(item.Clone()); n++; }
            offset += n;
            var total = page.TryGetProperty("totalCount", out var t) && t.TryGetInt32(out var tc) ? tc : offset;
            if (n == 0 || offset >= total) break;
        }
        return list;
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    private static string? Clip(string? s) => s is null ? null : s.Length > 100 ? s[..100] : s;
}
