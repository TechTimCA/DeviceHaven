using DeviceHaven.Server.Data;
using Microsoft.Extensions.Options;

namespace DeviceHaven.Server;

/// <summary>
/// The addresses agents can reach the server on: the home address (this
/// server's name on your network) and, if you set one, an internet address
/// such as https://devicehaven.example.com:8444 that your router forwards to
/// the agent port. Agents get both and use whichever works, so a laptop moves
/// between home and away on its own. Every address leads to the same pinned
/// certificate, so adding one never weakens the trust.
/// </summary>
public sealed class ServerAddresses(Store store, IOptions<ServerOptions> options)
{
    public string HomeUrl => options.Value.ResolvePublicUrl();

    public string? InternetUrl => store.GetInternetUrl();

    public IReadOnlyList<string> ForAgents() =>
        new[] { HomeUrl, InternetUrl }.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Checks an internet address: https, a real host name or IP, an optional port, nothing else.</summary>
    public static (string? Url, string? Error) Validate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return (null, null);
        var t = text.Trim();
        if (!t.Contains("://", StringComparison.Ordinal)) t = "https://" + t;
        if (!Uri.TryCreate(t, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.HostNameType == UriHostNameType.Unknown
            || uri.AbsolutePath != "/" || uri.Query.Length > 0 || !string.IsNullOrEmpty(uri.UserInfo))
            return (null, "Enter an address like https://devicehaven.example.com:8444");
        return (uri.GetLeftPart(UriPartial.Authority), null);
    }
}
