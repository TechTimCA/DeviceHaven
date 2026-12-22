using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent;

/// <summary>
/// Finds a Windows update's files on Microsoft's Update Catalog (catalog.update.microsoft.com), the same
/// place an admin would download them by hand. Used by the image builder to add the newest update.
/// </summary>
public static partial class UpdateCatalog
{
    private const string Site = "https://www.catalog.update.microsoft.com/";

    /// <summary>Feature update names, so the right row is picked when one KB covers several versions.</summary>
    private static readonly Dictionary<int, string> Versions = new()
    {
        [19045] = "22H2", [22621] = "22H2", [22631] = "23H2", [26100] = "24H2", [26200] = "25H2", [26300] = "26H2",
    };

    public sealed record Found(string Title, IReadOnlyList<Uri> Files);

    /// <summary>The update's title and download addresses, or a plain reason it couldn't be found.</summary>
    public static async Task<(Found? Update, string? Problem)> FindAsync(HttpClient http, ImageLatestUpdate wanted, CancellationToken ct)
    {
        string search;
        try
        {
            search = await http.GetStringAsync(new Uri($"{Site}Search.aspx?q={Uri.EscapeDataString(wanted.Kb)}"), ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            return (null, $"Couldn't reach Microsoft's Update Catalog from this PC ({ex.Message}).");
        }

        var rows = Rows().Matches(search).Select(m => (Id: m.Groups[1].Value, Title: WebUtility.HtmlDecode(m.Groups[2].Value).Trim())).ToList();
        var pick = Pick(rows.Select(r => r.Title).ToList(), wanted);
        if (pick is null) return (null, $"Microsoft's Update Catalog has no {wanted.Kb} for this Windows version and {wanted.Arch}.");
        var id = rows.First(r => r.Title == pick).Id;

        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["updateIDs"] = $"[{{\"size\":0,\"languages\":\"\",\"uidInfo\":\"{id}\",\"updateID\":\"{id}\"}}]",
            ["updateIDsBlockedForImport"] = "", ["wsusApiPresent"] = "", ["contentImport"] = "", ["sku"] = "",
            ["serverName"] = "", ["ssl"] = "", ["portNumber"] = "", ["version"] = "",
        });
        string dialog;
        try
        {
            using var response = await http.PostAsync(new Uri($"{Site}DownloadDialog.aspx"), form, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            dialog = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            return (null, $"Microsoft's Update Catalog didn't give the download for {wanted.Kb} ({ex.Message}).");
        }
        var files = FileUrls(dialog);
        return files.Count == 0
            ? (null, $"Microsoft's Update Catalog listed {wanted.Kb} but gave no files to download.")
            : (new Found(pick, files), null);
    }

    /// <summary>The catalog row for this build and processor: a cumulative update, not Server or Dynamic (setup-only) ones.</summary>
    public static string? Pick(IReadOnlyList<string> titles, ImageLatestUpdate wanted)
    {
        var arch = wanted.Arch.Equals("ARM64", StringComparison.OrdinalIgnoreCase) ? "arm64-based" : "x64-based";
        var product = wanted.Build >= 22000 ? "Windows 11" : "Windows 10";
        var candidates = titles.Where(t =>
                t.Contains(wanted.Kb, StringComparison.OrdinalIgnoreCase)
                && t.Contains("Cumulative Update", StringComparison.OrdinalIgnoreCase)
                && !t.Contains(".NET", StringComparison.OrdinalIgnoreCase)
                && !t.Contains("Dynamic", StringComparison.OrdinalIgnoreCase)
                && !t.Contains("Server", StringComparison.OrdinalIgnoreCase)
                && t.Contains(product, StringComparison.OrdinalIgnoreCase)
                && t.Contains(arch, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (Versions.TryGetValue(wanted.Build, out var version) && candidates.FirstOrDefault(t => t.Contains(version, StringComparison.OrdinalIgnoreCase)) is { } exact)
            return exact;
        return candidates.FirstOrDefault();
    }

    /// <summary>The download links in the catalog's download dialog (several when a checkpoint update comes with it).</summary>
    public static IReadOnlyList<Uri> FileUrls(string dialog) =>
        FileUrl().Matches(dialog).Select(m => m.Groups[1].Value)
            .Where(u => Uri.TryCreate(u, UriKind.Absolute, out var x) && x.Scheme == Uri.UriSchemeHttps
                        && (x.Host.EndsWith(".microsoft.com", StringComparison.OrdinalIgnoreCase) || x.Host.EndsWith(".windowsupdate.com", StringComparison.OrdinalIgnoreCase))
                        && (x.AbsolutePath.EndsWith(".msu", StringComparison.OrdinalIgnoreCase) || x.AbsolutePath.EndsWith(".cab", StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(u => new Uri(u)).ToList();

    /// <summary>
    /// Microsoft names update files after their SHA-1 (…-x64_d4ad0ca6….msu). When the name has one,
    /// the downloaded file must match it.
    /// </summary>
    public static bool MatchesName(string fileName, Stream content)
    {
        var m = HashInName().Match(fileName);
        if (!m.Success) return true;
#pragma warning disable CA5350 // Microsoft's own file names use SHA-1; this only checks the download wasn't damaged.
        var sha1 = Convert.ToHexStringLower(SHA1.HashData(content));
#pragma warning restore CA5350
        return string.Equals(sha1, m.Groups[1].Value, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Orders update files so a checkpoint update (the lower KB number) goes in first.</summary>
    public static IReadOnlyList<string> InstallOrder(IEnumerable<string> files) =>
        files.OrderBy(f => KbNumber().Match(Path.GetFileName(f)) is { Success: true } m ? long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : long.MaxValue)
            .ThenBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();

    [GeneratedRegex("""id=['"]([0-9a-fA-F-]{36})_link['"][^>]*>\s*([^<]+?)\s*</a>""")]
    private static partial Regex Rows();

    [GeneratedRegex("""\.url\s*=\s*'([^']+)'""")]
    private static partial Regex FileUrl();

    [GeneratedRegex("""_([0-9a-fA-F]{40})\.(?:msu|cab)$""", RegexOptions.IgnoreCase)]
    private static partial Regex HashInName();

    [GeneratedRegex("""kb(\d{6,8})""", RegexOptions.IgnoreCase)]
    private static partial Regex KbNumber();
}
