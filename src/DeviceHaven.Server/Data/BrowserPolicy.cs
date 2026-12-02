using System.Globalization;
using System.Text.RegularExpressions;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Data;

/// <summary>
/// Chrome and Edge for a group: extensions installed for everyone, which others people may add,
/// blocked sites, and the built-in password manager. Becomes the browsers' own policies (locked in
/// their settings, shown at chrome://policy and edge://policy).
/// </summary>
public sealed partial record BrowserPolicy(
    IReadOnlyList<string>? ChromeExtensions = null,   // from the Chrome Web Store: installed in Chrome and Edge
    IReadOnlyList<string>? EdgeExtensions = null,     // from Edge Add-ons: installed in Edge
    bool OnlyListedExtensions = false,                 // block every extension not installed or allowed here
    IReadOnlyList<string>? AllowedExtensions = null,  // people may add these themselves
    IReadOnlyList<string>? BlockedSites = null,
    IReadOnlyList<string>? AllowedSites = null,        // exceptions to the blocked sites
    bool NoPasswordManager = false)
{
    public const int MaxItems = 100;
    private const string ChromeStore = "https://clients2.google.com/service/update2/crx";
    private const string EdgeStore = "https://edge.microsoft.com/extensionwebstorebase/v1/crx";
    private const string Chrome = @"Policies\Google\Chrome";
    private const string Edge = @"Policies\Microsoft\Edge";

    public bool IsEmpty => !OnlyListedExtensions && !NoPasswordManager
        && (ChromeExtensions?.Count ?? 0) + (EdgeExtensions?.Count ?? 0) + (AllowedExtensions?.Count ?? 0) + (BlockedSites?.Count ?? 0) + (AllowedSites?.Count ?? 0) == 0;

    public BrowserPolicy Normalize() => this with
    {
        ChromeExtensions = Ids(ChromeExtensions),
        EdgeExtensions = Ids(EdgeExtensions),
        AllowedExtensions = Ids(AllowedExtensions),
        BlockedSites = Sites(BlockedSites),
        AllowedSites = Sites(AllowedSites),
    };

    /// <summary>The first entry that isn't usable, so the console can say which.</summary>
    public string? Problem()
    {
        foreach (var id in (ChromeExtensions ?? []).Concat(EdgeExtensions ?? []).Concat(AllowedExtensions ?? []))
            if (!ExtensionId().IsMatch(id.Trim().ToLowerInvariant())) return $"\"{id}\" isn't an extension ID. It's the 32 letters at the end of the extension's store address.";
        foreach (var site in (BlockedSites ?? []).Concat(AllowedSites ?? []))
            if (!IsSite(site.Trim())) return $"\"{site}\" isn't a site address. Use something like example.com or https://example.com/games.";
        return null;
    }

    public IEnumerable<RegistryValue> Values()
    {
        var chrome = ChromeExtensions ?? [];
        var edge = EdgeExtensions ?? [];
        // Chrome Web Store extensions install in Edge too (Edge accepts the Chrome store's update address).
        foreach (var (path, list) in new[] { (Chrome, chrome.Select(id => $"{id};{ChromeStore}")), (Edge, chrome.Select(id => $"{id};{ChromeStore}").Concat(edge.Select(id => $"{id};{EdgeStore}"))) })
        {
            foreach (var v in Numbered(path + @"\ExtensionInstallForcelist", list)) yield return v;
            if (OnlyListedExtensions)
            {
                yield return Text(path + @"\ExtensionInstallBlocklist", "1", "*");
                foreach (var v in Numbered(path + @"\ExtensionInstallAllowlist", (AllowedExtensions ?? []).Concat(chrome).Concat(path == Edge ? edge : []).Distinct())) yield return v;
            }
            foreach (var v in Numbered(path + @"\URLBlocklist", BlockedSites ?? [])) yield return v;
            foreach (var v in Numbered(path + @"\URLAllowlist", AllowedSites ?? [])) yield return v;
            if (NoPasswordManager) yield return new RegistryValue("SOFTWARE", path, "PasswordManagerEnabled", "DWORD", "0");
        }
    }

    private static IEnumerable<RegistryValue> Numbered(string path, IEnumerable<string> items) =>
        items.Select((item, i) => Text(path, (i + 1).ToString(CultureInfo.InvariantCulture), item));

    private static RegistryValue Text(string path, string name, string value) => new("SOFTWARE", path, name, "SZ", value);

    private static List<string> Ids(IReadOnlyList<string>? ids) =>
        (ids ?? []).Select(i => i.Trim().ToLowerInvariant()).Where(i => ExtensionId().IsMatch(i)).Distinct(StringComparer.Ordinal).Take(MaxItems).ToList();

    private static List<string> Sites(IReadOnlyList<string>? sites) =>
        (sites ?? []).Select(s => s.Trim()).Where(IsSite).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxItems).ToList();

    /// <summary>The browsers' URL filter format: a host, or a host and path, with an optional scheme; * alone blocks everything.</summary>
    private static bool IsSite(string site) => site == "*" || SitePattern().IsMatch(site);

    [GeneratedRegex("^[a-p]{32}$")]
    private static partial Regex ExtensionId();

    [GeneratedRegex(@"^(https?://|\*://)?(\*\.|\.)?[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)*(:\d{1,5})?(/[^\s""]*)?$")]
    private static partial Regex SitePattern();
}
