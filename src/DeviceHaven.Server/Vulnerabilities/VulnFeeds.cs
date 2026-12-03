using System.Globalization;
using System.Net;
using System.Text.Json;
using DeviceHaven.Server.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace DeviceHaven.Server.Vulnerabilities;

/// <summary>A CVE as DeviceHaven keeps it: enough to rank it and say what it is.</summary>
public sealed record CveRecord(string Id, string? Title, double? Score, string Severity, bool Exploited, DateTimeOffset? Published);

/// <summary>Versions of one app a CVE affects (one NVD match).</summary>
public sealed record AppRange(string Cve, string Product, string? Exact, string? StartIncl, string? StartExcl, string? EndIncl, string? EndExcl);

/// <summary>A Windows CVE fixed in a build: PCs on that build below the fixed revision still have it.</summary>
public sealed record WindowsFix(string Cve, int Build, int FixedRevision, string? Kb, string? Product);

public sealed record KevEntry(string Cve, string? Added, bool Ransomware);

/// <summary>Reads the three public sources: Microsoft's monthly security updates, the NVD, and CISA's known exploited list.</summary>
public static class VulnParsers
{
    private static readonly string[] Severities = ["Critical", "Important", "Moderate", "Low"];

    /// <summary>One page of the NVD CVE API (2.0), keeping only the matches for <paramref name="product"/> on Windows.</summary>
    public static (int Total, List<CveRecord> Cves, List<AppRange> Ranges) ParseNvdPage(JsonElement root, VulnProduct product)
    {
        var total = root.TryGetProperty("totalResults", out var t) && t.TryGetInt32(out var n) ? n : 0;
        var cves = new List<CveRecord>();
        var ranges = new List<AppRange>();
        if (!root.TryGetProperty("vulnerabilities", out var list) || list.ValueKind != JsonValueKind.Array) return (total, cves, ranges);

        var vendor = VulnCatalog.Unescape(product.Vendor);
        var name = VulnCatalog.Unescape(product.Product);
        foreach (var item in list.EnumerateArray())
        {
            if (!item.TryGetProperty("cve", out var cve) || Str(cve, "id") is not { } id) continue;
            if (Str(cve, "vulnStatus") is "Rejected") continue;

            var found = new List<AppRange>();
            if (cve.TryGetProperty("configurations", out var configs) && configs.ValueKind == JsonValueKind.Array)
            {
                foreach (var config in configs.EnumerateArray())
                {
                    if (!config.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array) continue;
                    var matches = nodes.EnumerateArray()
                        .Where(node => !(node.TryGetProperty("negate", out var neg) && neg.ValueKind == JsonValueKind.True))
                        .SelectMany(node => node.TryGetProperty("cpeMatch", out var m) && m.ValueKind == JsonValueKind.Array ? m.EnumerateArray().ToList() : [])
                        .ToList();

                    // "App running on X": when every platform it names is another operating system, it isn't a Windows problem.
                    var platforms = matches.Where(m => !Bool(m, "vulnerable")).Select(m => Str(m, "criteria") ?? "").ToList();
                    if (Str(config, "operator") is "AND" && platforms.Count > 0
                        && platforms.All(p => !p.Contains(":microsoft:windows", StringComparison.OrdinalIgnoreCase))
                        && platforms.Any(p => p.StartsWith("cpe:2.3:o:", StringComparison.OrdinalIgnoreCase)))
                        continue;

                    foreach (var m in matches.Where(m => Bool(m, "vulnerable")))
                    {
                        if (Str(m, "criteria") is not { } criteria) continue;
                        var parts = VulnCatalog.CpeParts(criteria);
                        if (parts.Count < 13) continue;
                        if (!string.Equals(VulnCatalog.Unescape(parts[3]), vendor, StringComparison.OrdinalIgnoreCase)
                            || !string.Equals(VulnCatalog.Unescape(parts[4]), name, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (!VulnCatalog.ForWindows(parts[10])) continue;
                        var version = parts[5];
                        if (version == "-") continue;
                        var exact = version == "*" ? null : VulnCatalog.Unescape(version);
                        var range = new AppRange(id, product.Key, exact,
                            exact is null ? Str(m, "versionStartIncluding") : null, exact is null ? Str(m, "versionStartExcluding") : null,
                            exact is null ? Str(m, "versionEndIncluding") : null, exact is null ? Str(m, "versionEndExcluding") : null);
                        if (range.Exact is null && range.StartIncl is null && range.StartExcl is null && range.EndIncl is null && range.EndExcl is null) continue;
                        if (!found.Contains(range)) found.Add(range);
                    }
                }
            }
            if (found.Count == 0) continue;

            var (score, severity) = NvdScore(cve);
            var exploited = cve.TryGetProperty("cisaExploitAdd", out var kev) && kev.ValueKind == JsonValueKind.String;
            cves.Add(new CveRecord(id, Title(cve), score, VulnCatalog.SeverityOf(score, severity), exploited, Date(Str(cve, "published"))));
            ranges.AddRange(found);
        }
        return (total, cves, ranges);
    }

    private static (double? Score, string? Severity) NvdScore(JsonElement cve)
    {
        if (!cve.TryGetProperty("metrics", out var metrics)) return (null, null);
        foreach (var key in new[] { "cvssMetricV31", "cvssMetricV40", "cvssMetricV30", "cvssMetricV2" })
        {
            if (!metrics.TryGetProperty(key, out var list) || list.ValueKind != JsonValueKind.Array) continue;
            var all = list.EnumerateArray().ToList();
            var pick = all.FirstOrDefault(x => Str(x, "type") == "Primary");
            if (pick.ValueKind != JsonValueKind.Object) pick = all.FirstOrDefault();
            if (pick.ValueKind != JsonValueKind.Object || !pick.TryGetProperty("cvssData", out var data)) continue;
            var score = data.TryGetProperty("baseScore", out var s) && s.TryGetDouble(out var d) ? d : (double?)null;
            return (score, Str(data, "baseSeverity") ?? Str(pick, "baseSeverity"));
        }
        return (null, null);
    }

    private static string? Title(JsonElement cve)
    {
        if (!cve.TryGetProperty("descriptions", out var list) || list.ValueKind != JsonValueKind.Array) return null;
        var text = list.EnumerateArray().FirstOrDefault(d => Str(d, "lang") == "en") is { ValueKind: JsonValueKind.Object } en ? Str(en, "value") : null;
        return Short(text);
    }

    /// <summary>
    /// One month of Microsoft's security updates (the CVRF API's JSON). Keeps Windows fixes that name the
    /// build they're fixed in (FixedBuild "10.0.26100.4946"), plus each CVE's severity, score and whether
    /// it was exploited before the fix.
    /// </summary>
    public static (List<CveRecord> Cves, List<WindowsFix> Fixes) ParseMsrc(JsonElement root)
    {
        var products = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.TryGetProperty("ProductTree", out var tree)) CollectProducts(tree, products);

        var cves = new List<CveRecord>();
        var fixes = new List<WindowsFix>();
        if (!root.TryGetProperty("Vulnerability", out var list) || list.ValueKind != JsonValueKind.Array) return (cves, fixes);

        foreach (var v in list.EnumerateArray())
        {
            if (Str(v, "CVE") is not { Length: > 0 } id) continue;
            var found = new Dictionary<int, WindowsFix>();
            if (v.TryGetProperty("Remediations", out var rems) && rems.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in rems.EnumerateArray())
                {
                    if (Str(r, "FixedBuild") is not { } fixedBuild || !fixedBuild.StartsWith("10.0.", StringComparison.Ordinal)) continue;
                    if (Value(r, "SubType") is { } sub && !sub.Contains("Security Update", StringComparison.OrdinalIgnoreCase)) continue;
                    if (VulnCatalog.WindowsBuild(fixedBuild) is not { } build) continue;
                    var names = Ids(r).Select(p => products.GetValueOrDefault(p)).OfType<string>().ToList();
                    var windows = names.Where(x => x.Contains("Windows", StringComparison.OrdinalIgnoreCase)
                        && !x.Contains("Hotpatch", StringComparison.OrdinalIgnoreCase)).ToList();
                    if (windows.Count == 0) continue;
                    var kb = Value(r, "Description") is { } desc && desc.All(char.IsAsciiDigit) && desc.Length is >= 6 and <= 8 ? $"KB{desc}" : null;
                    var product = windows.FirstOrDefault(x => !x.Contains("Server", StringComparison.OrdinalIgnoreCase)) ?? windows[0];
                    if (!found.TryGetValue(build.Build, out var have) || have.FixedRevision < build.Revision)
                        found[build.Build] = new WindowsFix(id, build.Build, build.Revision, kb ?? have?.Kb, product);
                }
            }
            if (found.Count == 0) continue;

            string? rating = null;
            var exploited = false;
            if (v.TryGetProperty("Threats", out var threats) && threats.ValueKind == JsonValueKind.Array)
            {
                foreach (var th in threats.EnumerateArray())
                {
                    var text = Value(th, "Description") ?? "";
                    if (text.Contains("Exploited:", StringComparison.OrdinalIgnoreCase))
                        exploited |= text.Contains("Exploited:Yes", StringComparison.OrdinalIgnoreCase);
                    else if (Severities.FirstOrDefault(s => string.Equals(s, text, StringComparison.OrdinalIgnoreCase)) is { } sev
                        && (rating is null || Array.IndexOf(Severities, sev) < Array.IndexOf(Severities, rating)))
                        rating = sev;
                }
            }
            double? score = null;
            if (v.TryGetProperty("CVSSScoreSets", out var sets) && sets.ValueKind == JsonValueKind.Array)
                foreach (var s in sets.EnumerateArray())
                    if (s.TryGetProperty("BaseScore", out var b) && b.TryGetDouble(out var d) && (score is null || d > score)) score = d;

            cves.Add(new CveRecord(id, Short(Value(v, "Title")), score, VulnCatalog.SeverityOf(score, rating), exploited, null));
            fixes.AddRange(found.Values);
        }
        return (cves, fixes);
    }

    private static void CollectProducts(JsonElement e, Dictionary<string, string> into)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                if (Str(e, "ProductID") is { } pid && Str(e, "Value") is { } name) into.TryAdd(pid, name);
                foreach (var p in e.EnumerateObject()) CollectProducts(p.Value, into);
                break;
            case JsonValueKind.Array:
                foreach (var x in e.EnumerateArray()) CollectProducts(x, into);
                break;
        }
    }

    private static IEnumerable<string> Ids(JsonElement e) =>
        e.TryGetProperty("ProductID", out var ids) && ids.ValueKind == JsonValueKind.Array
            ? ids.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)
            : [];

    /// <summary>CISA's Known Exploited Vulnerabilities catalog.</summary>
    public static List<KevEntry> ParseKev(JsonElement root)
    {
        var list = new List<KevEntry>();
        if (!root.TryGetProperty("vulnerabilities", out var items) || items.ValueKind != JsonValueKind.Array) return list;
        foreach (var x in items.EnumerateArray())
        {
            if (Str(x, "cveID") is not { Length: > 0 } id) continue;
            list.Add(new KevEntry(id, Str(x, "dateAdded"),
                string.Equals(Str(x, "knownRansomwareCampaignUse"), "Known", StringComparison.OrdinalIgnoreCase)));
        }
        return list;
    }

    // ---------- JSON helpers ----------

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>A string, or the "Value" of an object (Microsoft's data wraps most text that way).</summary>
    private static string? Value(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Object => Str(v, "Value"),
            _ => null,
        };
    }

    private static bool Bool(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static DateTimeOffset? Date(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    private static string? Short(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Length <= 300 ? text.Trim() : text[..297].TrimEnd() + "...";
}

/// <summary>Where each source stands: when it was last checked, whether that worked, and how much it holds.</summary>
public sealed record FeedStatus(string Source, DateTimeOffset? CheckedAt, bool Ok, string? Error, int Count);

/// <summary>Settings for the lookups: whether the server may fetch the data, and an optional NVD API key (faster).</summary>
public sealed record VulnSettings(bool Enabled = true, string? NvdKeySealed = null);

/// <summary>
/// Keeps the vulnerability data current: Microsoft's monthly security updates (Windows), the NVD (the apps in
/// <see cref="VulnCatalog"/>) and CISA's known exploited list. Runs a few minutes after start, then every 12 hours,
/// or straight away when someone asks.
/// </summary>
public sealed class VulnFeeds(Store store, IHttpClientFactory http, TimeProvider time, IOptions<ServerOptions> options,
    IDataProtectionProvider protection, ILogger<VulnFeeds> log) : BackgroundService
{
    public const string HttpClientName = "vulnfeeds";
    public const string MsrcUpdates = "https://api.msrc.microsoft.com/cvrf/v3.0/updates";
    public const string NvdCves = "https://services.nvd.nist.gov/rest/json/cves/2.0";
    public const string KevUrl = "https://www.cisa.gov/sites/default/files/feeds/known_exploited_vulnerabilities.json";

    private static readonly TimeSpan Every = TimeSpan.FromHours(12);
    private readonly SemaphoreSlim _kick = new(0, 1);
    private readonly SemaphoreSlim _running = new(1, 1);
    private IDataProtector Protector => protection.CreateProtector("DeviceHaven.VulnFeeds.NvdKey");

    /// <summary>Pause between NVD requests (it allows 5 per 30 seconds without a key, 50 with one). Tests set zero.</summary>
    public TimeSpan? NvdDelayOverride { get; set; }

    public bool Running => _running.CurrentCount == 0;

    private volatile bool _force;

    /// <summary>Checks every source straight away (in the background).</summary>
    public void RefreshSoon()
    {
        _force = true;
        try { _kick.Release(); } catch (SemaphoreFullException) { }
    }

    public string SealKey(string key) => Protector.Protect(key.Trim());

    private string? NvdKey(VulnSettings s)
    {
        if (s.NvdKeySealed is null) return null;
        try { return Protector.Unprotect(s.NvdKeySealed); }
        catch (System.Security.Cryptography.CryptographicException) { return null; }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.VulnerabilityFeeds) return;
        try { await Task.Delay(TimeSpan.FromMinutes(2), time, stoppingToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            var force = _force;
            _force = false;
            try { await RefreshAsync(force, stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { log.LogWarning(ex, "Vulnerability data refresh failed"); }

            try { await _kick.WaitAsync(TimeSpan.FromMinutes(30), stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Brings each source up to date. With <paramref name="force"/>, checks every source now whatever its age.</summary>
    public async Task RefreshAsync(bool force, CancellationToken ct)
    {
        var settings = store.GetVulnSettings();
        if (!settings.Enabled) return;
        if (!await _running.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            using var client = http.CreateClient(HttpClientName);
            var now = time.GetUtcNow();
            if (force || Due("msrc", now)) await RunSource("msrc", () => RefreshMsrcAsync(client, now, ct)).ConfigureAwait(false);
            if (force || Due("kev", now)) await RunSource("kev", () => RefreshKevAsync(client, ct)).ConfigureAwait(false);
            if (force || Due("nvd", now)) await RunSource("nvd", () => RefreshNvdAsync(client, NvdKey(settings), now, ct)).ConfigureAwait(false);
        }
        finally
        {
            store.InvalidateVulnIndex();
            _running.Release();
        }
    }

    private bool Due(string source, DateTimeOffset now) =>
        store.GetFeedStatus(source) is not { CheckedAt: { } at, Ok: true } || now - at >= Every;

    private async Task RunSource(string source, Func<Task<int>> work)
    {
        try
        {
            var count = await work().ConfigureAwait(false);
            store.SetFeedStatus(new FeedStatus(source, time.GetUtcNow(), true, null, count));
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or InvalidDataException)
        {
            log.LogWarning("Vulnerability source {Source} failed: {Message}", source, ex.Message);
            var before = store.GetFeedStatus(source);
            store.SetFeedStatus(new FeedStatus(source, time.GetUtcNow(), false, Friendly(ex), before?.Count ?? 0));
        }
    }

    private static string Friendly(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests } => "The source is limiting requests. DeviceHaven tries again later; an NVD API key makes this rarer.",
        HttpRequestException { StatusCode: { } code } => $"The source answered {(int)code} {code}.",
        HttpRequestException => "Couldn't reach the source. Check the server can reach the internet.",
        TaskCanceledException => "The source took too long to answer.",
        _ => "The source sent data DeviceHaven couldn't read.",
    };

    private static async Task<JsonDocument> GetJsonAsync(HttpClient client, string url, CancellationToken ct, string? apiKey = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/json");
        if (apiKey is not null) request.Headers.TryAddWithoutValidation("apiKey", apiKey);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"{(int)response.StatusCode}", null, response.StatusCode);
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
    }

    /// <summary>The last two years of monthly releases; a month is read again only when Microsoft revises it.</summary>
    private async Task<int> RefreshMsrcAsync(HttpClient client, DateTimeOffset now, CancellationToken ct)
    {
        using var index = await GetJsonAsync(client, MsrcUpdates, ct).ConfigureAwait(false);
        if (!index.RootElement.TryGetProperty("value", out var docs) || docs.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("No list of releases");

        var wanted = docs.EnumerateArray()
            .Select(d => (Id: S(d, "ID"), Title: S(d, "DocumentTitle"), Url: S(d, "CvrfUrl"),
                Released: DateTimeOffset.TryParse(S(d, "InitialReleaseDate"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var r) ? r : (DateTimeOffset?)null,
                Revised: S(d, "CurrentReleaseDate")))
            .Where(d => d.Id is not null && d.Url is not null && d.Released is { } at && now - at <= TimeSpan.FromDays(730)
                && (d.Title ?? "").Contains("Security Update", StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var doc in wanted)
        {
            ct.ThrowIfCancellationRequested();
            if (store.GetFeedMarker($"msrc:{doc.Url}") == doc.Revised) continue;
            using var json = await GetJsonAsync(client, doc.Url!, ct).ConfigureAwait(false);
            var (cves, fixes) = VulnParsers.ParseMsrc(json.RootElement);
            store.ReplaceWindowsFixes(doc.Url!, doc.Released!.Value, cves, fixes);
            store.SetFeedMarker($"msrc:{doc.Url}", doc.Revised ?? "");
        }
        return store.CountWindowsFixes();

        static string? S(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    private async Task<int> RefreshKevAsync(HttpClient client, CancellationToken ct)
    {
        using var json = await GetJsonAsync(client, KevUrl, ct).ConfigureAwait(false);
        var list = VulnParsers.ParseKev(json.RootElement);
        if (list.Count == 0) throw new InvalidDataException("Empty catalog");
        store.ReplaceKev(list);
        return list.Count;
    }

    /// <summary>
    /// Each catalog app: everything once a month, and in between only CVEs changed since the last look
    /// (the NVD asks for at most one such look every two hours, and ranges of 120 days or less).
    /// </summary>
    private async Task<int> RefreshNvdAsync(HttpClient client, string? apiKey, DateTimeOffset now, CancellationToken ct)
    {
        var delay = NvdDelayOverride ?? (apiKey is null ? TimeSpan.FromSeconds(6.5) : TimeSpan.FromSeconds(0.8));
        var first = true;
        foreach (var product in VulnCatalog.Products)
        {
            var marker = store.GetFeedMarker($"nvd:{product.Key}");
            var last = DateTimeOffset.TryParse(marker?.Split('|')[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var l) ? l : (DateTimeOffset?)null;
            var lastFull = DateTimeOffset.TryParse(marker?.Split('|').ElementAtOrDefault(1), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var f) ? f : (DateTimeOffset?)null;
            var full = last is null || lastFull is null || now - lastFull.Value > TimeSpan.FromDays(30) || now - last.Value > TimeSpan.FromDays(110);
            if (!full && now - last!.Value < TimeSpan.FromHours(2)) continue;

            var cves = new List<CveRecord>();
            var ranges = new List<AppRange>();
            var start = 0;
            while (true)
            {
                if (!first) await Task.Delay(delay, time, ct).ConfigureAwait(false);
                first = false;
                var url = $"{NvdCves}?virtualMatchString={Uri.EscapeDataString($"cpe:2.3:a:{product.Key}")}&resultsPerPage=2000&startIndex={start}";
                if (!full)
                {
                    var from = last!.Value.AddHours(-1).ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'+00:00'", CultureInfo.InvariantCulture);
                    var to = now.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'+00:00'", CultureInfo.InvariantCulture);
                    url += $"&lastModStartDate={Uri.EscapeDataString(from)}&lastModEndDate={Uri.EscapeDataString(to)}";
                }
                using var json = await GetJsonAsync(client, url, ct, apiKey).ConfigureAwait(false);
                var page = VulnParsers.ParseNvdPage(json.RootElement, product);
                cves.AddRange(page.Cves);
                ranges.AddRange(page.Ranges);
                var got = json.RootElement.TryGetProperty("resultsPerPage", out var rp) && rp.TryGetInt32(out var x) ? x : 0;
                start += Math.Max(got, 1);
                if (got == 0 || start >= page.Total) break;
            }
            store.ReplaceAppRanges(product.Key, full, cves, ranges);
            store.SetFeedMarker($"nvd:{product.Key}",
                $"{now.ToString("O", CultureInfo.InvariantCulture)}|{(full ? now : lastFull!.Value).ToString("O", CultureInfo.InvariantCulture)}");
        }
        return store.CountAppRanges();
    }
}
