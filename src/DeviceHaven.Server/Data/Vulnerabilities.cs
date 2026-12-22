using System.Globalization;
using System.Text.Json;
using DeviceHaven.Server.Vulnerabilities;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Data;

/// <summary>One known vulnerability on one PC.</summary>
public sealed record VulnFinding(string Cve, string Product, string ProductName, string? Installed, string? FixVersion, string? Kb, string? Winget);

/// <summary>A CVE as the console shows it, with every PC that has it.</summary>
public sealed record VulnItem(
    string Cve, string Product, string ProductName, string Kind, string? Title, double? Score, string Severity,
    bool Exploited, bool Ransomware, DateTimeOffset? Published, string Fix, IReadOnlyList<VulnDevice> Devices);

public sealed record VulnDevice(Guid Id, string Hostname, string? Installed);

/// <summary>One fix (an app update or a Windows cumulative update) and everything it takes care of.</summary>
public sealed record VulnFix(
    string Product, string ProductName, string Kind, string Fix, string? Winget, int Devices, int Cves, int Exploited,
    string WorstSeverity, IReadOnlyList<VulnDevice> DeviceList);

public sealed record VulnSummary(int Devices, int Affected, int Exploited, int Critical, int Total, int Unsupported, bool HasData);

public sealed record VulnReport(VulnSummary Summary, IReadOnlyList<VulnFix> Fixes, IReadOnlyList<VulnItem> Items,
    IReadOnlyList<FeedStatus> Feeds, bool Enabled, bool NvdKey, bool Refreshing, IReadOnlyList<string> Coverage,
    IReadOnlyList<VulnUnsupported> UnsupportedDevices);

public sealed record VulnUnsupported(Guid Id, string Hostname, string Build, string? Product);

public sealed record DeviceVulns(Guid Id, string? WindowsBuild, bool? WindowsSupported, IReadOnlyList<VulnItem> Items, bool HasData,
    IReadOnlyList<VulnFix>? Fixes = null);

public sealed partial class Store
{
    private sealed record CveInfo(string Id, string? Title, double? Score, string Severity, bool Exploited, bool Ransomware, DateTimeOffset? Published);
    private sealed record WinFix(string Cve, int FixedRevision, string? Kb);

    private sealed class VulnIndex
    {
        public Dictionary<string, CveInfo> Cves { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<int, List<WinFix>> Windows { get; } = [];
        public Dictionary<int, string> BuildNames { get; } = [];
        public Dictionary<int, DateTimeOffset> BuildLatest { get; } = [];
        public DateTimeOffset? NewestRelease { get; set; }
        public Dictionary<string, List<AppRange>> Apps { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool HasData => Cves.Count > 0;
    }

    private sealed class Agg(VulnFinding first)
    {
        public VulnFinding First { get; } = first;
        public List<VulnDevice> Devices { get; } = [];
        public string? FixVersion { get; set; }
        public string? Kb { get; set; }
    }

    private VulnIndex? _vulnIndex;
    private readonly Lock _vulnLock = new();

    public void InvalidateVulnIndex()
    {
        lock (_vulnLock) _vulnIndex = null;
    }

    private VulnIndex Index()
    {
        lock (_vulnLock)
        {
            if (_vulnIndex is { } ready) return ready;
            var index = new VulnIndex();
            using var c = Db.Open();
            var kev = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT cve, ransomware FROM vuln_kev";
                using var r = cmd.ExecuteReader();
                while (r.Read()) kev[r.GetString(0)] = r.GetInt64(1) != 0;
            }
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT id, title, score, severity, exploited, published FROM vuln_cves";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var id = r.GetString(0);
                    var inKev = kev.TryGetValue(id, out var ransomware);
                    index.Cves[id] = new CveInfo(id, r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetDouble(2),
                        r.GetString(3), r.GetInt64(4) != 0 || inKev, ransomware, ParseDate(r, 5));
                }
            }
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT cve, build, fixed_revision, kb, product, released FROM vuln_windows";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var build = r.GetInt32(1);
                    if (!index.Windows.TryGetValue(build, out var list)) index.Windows[build] = list = [];
                    list.Add(new WinFix(r.GetString(0), r.GetInt32(2), r.IsDBNull(3) ? null : r.GetString(3)));
                    if (!r.IsDBNull(4)) index.BuildNames.TryAdd(build, ShortWindowsName(r.GetString(4)));
                    if (ParseDate(r, 5) is { } released)
                    {
                        if (!index.BuildLatest.TryGetValue(build, out var have) || have < released) index.BuildLatest[build] = released;
                        if (index.NewestRelease is null || index.NewestRelease < released) index.NewestRelease = released;
                    }
                }
            }
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT cve, product, exact, start_incl, start_excl, end_incl, end_excl FROM vuln_app_ranges";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var product = r.GetString(1);
                    if (!index.Apps.TryGetValue(product, out var list)) index.Apps[product] = list = [];
                    list.Add(new AppRange(r.GetString(0), product, N(r, 2), N(r, 3), N(r, 4), N(r, 5), N(r, 6)));
                }
            }
            return _vulnIndex = index;

            static string? N(Microsoft.Data.Sqlite.SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
        }
    }

    /// <summary>"Windows 11 Version 24H2 for x64-based Systems" reads "Windows 11 Version 24H2".</summary>
    private static string ShortWindowsName(string name) =>
        System.Text.RegularExpressions.Regex.Replace(name, @"\s+for\s+(x64|ARM64|32-bit|x86)[- ]based Systems$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    // ---------- Matching ----------

    /// <summary>
    /// Is this Windows build still getting security fixes? False when Microsoft's last two months of releases
    /// have nothing for it while they do for other builds. Null when there's no Windows data yet.
    /// </summary>
    private static bool? Supported(VulnIndex index, int build) =>
        index.NewestRelease is not { } newest ? null
        : index.BuildLatest.TryGetValue(build, out var latest) && newest - latest <= TimeSpan.FromDays(62);

    private static List<VulnFinding> FindingsFor(VulnIndex index, InventoryFacts facts)
    {
        var list = new List<VulnFinding>();
        if (VulnCatalog.WindowsBuild(facts.OsBuild) is { } win && index.Windows.TryGetValue(win.Build, out var fixes))
        {
            var name = index.BuildNames.GetValueOrDefault(win.Build) ?? $"Windows build {win.Build}";
            foreach (var f in fixes.Where(f => f.FixedRevision > win.Revision))
                list.Add(new VulnFinding(f.Cve, $"windows:{win.Build}", name, $"{win.Build}.{win.Revision}", $"{win.Build}.{f.FixedRevision}", f.Kb, null));
        }
        foreach (var (key, version) in facts.Apps)
        {
            if (!index.Apps.TryGetValue(key, out var ranges)) continue;
            var product = VulnCatalog.Find(key);
            var hits = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in ranges.Where(r => VulnCatalog.InRange(version, r.Exact, r.StartIncl, r.StartExcl, r.EndIncl, r.EndExcl)))
            {
                var fixedIn = r.EndExcl;
                if (!hits.TryGetValue(r.Cve, out var have) || (fixedIn is not null && (have is null || VulnCatalog.Compare(fixedIn, have) > 0)))
                    hits[r.Cve] = fixedIn;
            }
            foreach (var (cve, fixedIn) in hits)
                list.Add(new VulnFinding(cve, key, product?.Name ?? key, version, fixedIn, null, product?.Winget));
        }
        return list;
    }

    private static string FixText(string kind, string productName, string? fixVersion, string? kb) => kind == "windows"
        ? $"Install the latest Windows cumulative update{(kb is null ? "" : $" ({kb} or later)")}"
        : fixVersion is null ? $"Update {productName} to the latest version" : $"Update {productName} to {fixVersion} or later";

    /// <summary>Every known vulnerability on every PC, grouped by CVE and by fix.</summary>
    public VulnReport BuildVulnReport(IReadOnlyList<FeedStatus> feeds, bool enabled, bool nvdKey, bool refreshing)
    {
        var index = Index();
        var devices = ListDevices().Where(d => !d.Revoked).ToDictionary(d => d.Id);
        RefreshFactsCache();
        var byCve = new Dictionary<(string Cve, string Product), Agg>();
        var unsupported = new List<VulnUnsupported>();
        foreach (var (id, d) in devices)
        {
            if (!_factsCache.TryGetValue(id, out var cached)) continue;
            var facts = cached.Facts;
            if (VulnCatalog.WindowsBuild(facts.OsBuild) is { } win && Supported(index, win.Build) == false)
                unsupported.Add(new VulnUnsupported(id, d.Hostname, $"{win.Build}.{win.Revision}", index.BuildNames.GetValueOrDefault(win.Build)));
            foreach (var f in FindingsFor(index, facts))
            {
                var key = (f.Cve, f.Product);
                if (!byCve.TryGetValue(key, out var entry)) byCve[key] = entry = new Agg(f) { FixVersion = f.FixVersion, Kb = f.Kb };
                entry.Devices.Add(new VulnDevice(id, d.Hostname, f.Installed));
                if (f.FixVersion is not null && (entry.FixVersion is null || VulnCatalog.Compare(f.FixVersion, entry.FixVersion) > 0))
                {
                    entry.FixVersion = f.FixVersion;
                    entry.Kb = f.Kb ?? entry.Kb;
                }
            }
        }

        var items = byCve.Select(x =>
        {
            var info = index.Cves.GetValueOrDefault(x.Key.Cve);
            var kind = x.Key.Product.StartsWith("windows:", StringComparison.Ordinal) ? "windows" : "app";
            return new VulnItem(x.Key.Cve, x.Key.Product, x.Value.First.ProductName, kind, info?.Title, info?.Score, info?.Severity ?? "unknown",
                info?.Exploited ?? false, info?.Ransomware ?? false, info?.Published,
                FixText(kind, x.Value.First.ProductName, x.Value.FixVersion, x.Value.Kb),
                x.Value.Devices.OrderBy(v => v.Hostname, StringComparer.OrdinalIgnoreCase).ToList());
        })
        .OrderByDescending(i => i.Exploited).ThenByDescending(i => VulnCatalog.SeverityRank(i.Severity)).ThenByDescending(i => i.Score ?? 0)
        .ThenByDescending(i => i.Devices.Count).ThenBy(i => i.Cve, StringComparer.Ordinal)
        .ToList();

        var fixesOut = items.GroupBy(i => i.Product).Select(g =>
        {
            var first = g.First();
            var newest = g.Select(i => byCve[(i.Cve, i.Product)]).Aggregate((a, b) =>
                b.FixVersion is not null && (a.FixVersion is null || VulnCatalog.Compare(b.FixVersion, a.FixVersion) > 0) ? b : a);
            var deviceList = g.SelectMany(i => i.Devices).GroupBy(v => v.Id).Select(v => v.First())
                .OrderBy(v => v.Hostname, StringComparer.OrdinalIgnoreCase).ToList();
            return new VulnFix(g.Key, first.ProductName, first.Kind, FixText(first.Kind, first.ProductName, newest.FixVersion, newest.Kb),
                first.Kind == "app" ? VulnCatalog.Find(g.Key)?.Winget : null, deviceList.Count, g.Count(), g.Count(i => i.Exploited),
                g.OrderByDescending(i => VulnCatalog.SeverityRank(i.Severity)).First().Severity, deviceList);
        })
        .OrderByDescending(f => f.Exploited).ThenByDescending(f => VulnCatalog.SeverityRank(f.WorstSeverity))
        .ThenByDescending(f => f.Devices).ThenByDescending(f => f.Cves)
        .ToList();

        var affected = items.SelectMany(i => i.Devices).Select(d => d.Id).Distinct().Count();
        var summary = new VulnSummary(devices.Count, affected, items.Count(i => i.Exploited), items.Count(i => i.Severity == "critical"),
            items.Count, unsupported.Count, index.HasData);
        var coverage = VulnCatalog.Products.Select(p => p.Name).Prepend("Windows 10 and 11, Windows Server").ToList();
        return new VulnReport(summary, fixesOut, items, feeds, enabled, nvdKey, refreshing, coverage,
            unsupported.OrderBy(u => u.Hostname, StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <summary>One PC's vulnerabilities, worst first.</summary>
    public DeviceVulns? GetDeviceVulns(Guid id)
    {
        var device = GetDevice(id);
        if (device is null) return null;
        var index = Index();
        RefreshFactsCache();
        if (!_factsCache.TryGetValue(id, out var cached)) return new DeviceVulns(id, null, null, [], index.HasData);
        var facts = cached.Facts;
        var win = VulnCatalog.WindowsBuild(facts.OsBuild);
        var findings = FindingsFor(index, facts);
        var items = findings.Select(f =>
        {
            var info = index.Cves.GetValueOrDefault(f.Cve);
            var kind = f.Product.StartsWith("windows:", StringComparison.Ordinal) ? "windows" : "app";
            return new VulnItem(f.Cve, f.Product, f.ProductName, kind, info?.Title, info?.Score, info?.Severity ?? "unknown",
                info?.Exploited ?? false, info?.Ransomware ?? false, info?.Published, FixText(kind, f.ProductName, f.FixVersion, f.Kb),
                [new VulnDevice(id, device.Device.Hostname, f.Installed)]);
        })
        .OrderByDescending(i => i.Exploited).ThenByDescending(i => VulnCatalog.SeverityRank(i.Severity)).ThenByDescending(i => i.Score ?? 0)
        .ToList();
        var me = new VulnDevice(id, device.Device.Hostname, null);
        var fixes = findings.GroupBy(f => f.Product).Select(g =>
        {
            var kind = g.Key.StartsWith("windows:", StringComparison.Ordinal) ? "windows" : "app";
            var newest = g.Aggregate((a, b) => b.FixVersion is not null && (a.FixVersion is null || VulnCatalog.Compare(b.FixVersion, a.FixVersion) > 0) ? b : a);
            var mine = items.Where(i => i.Product == g.Key).ToList();
            return new VulnFix(g.Key, newest.ProductName, kind, FixText(kind, newest.ProductName, newest.FixVersion, newest.Kb),
                kind == "app" ? VulnCatalog.Find(g.Key)?.Winget : null, 1, mine.Count, mine.Count(i => i.Exploited),
                mine.OrderByDescending(i => VulnCatalog.SeverityRank(i.Severity)).First().Severity, [me]);
        })
        .OrderByDescending(f => f.Exploited).ThenByDescending(f => VulnCatalog.SeverityRank(f.WorstSeverity)).ThenByDescending(f => f.Cves)
        .ToList();
        return new DeviceVulns(id, win is { } w ? $"{w.Build}.{w.Revision}" : null, win is { } b ? Supported(index, b.Build) : null, items, index.HasData, fixes);
    }

    /// <summary>Counts for the device list: all known vulnerabilities and the actively exploited ones. Null without data.</summary>
    private (int Total, int Exploited)? VulnCounts(Guid id)
    {
        var index = Index();
        if (!index.HasData || !_factsCache.TryGetValue(id, out var cached)) return null;
        var findings = FindingsFor(index, cached.Facts);
        return (findings.Select(f => f.Cve).Distinct().Count(),
            findings.Where(f => index.Cves.GetValueOrDefault(f.Cve)?.Exploited == true).Select(f => f.Cve).Distinct().Count());
    }

    // ---------- Feed data ----------

    public VulnSettings GetVulnSettings() =>
        GetSettingJson("vuln.settings") is { } json ? JsonSerializer.Deserialize<VulnSettings>(json) ?? new VulnSettings() : new VulnSettings();

    public void SaveVulnSettings(VulnSettings settings) => SetSettingJson("vuln.settings", JsonSerializer.Serialize(settings));

    public FeedStatus? GetFeedStatus(string source) =>
        GetSettingJson($"vuln.status.{source}") is { } json ? JsonSerializer.Deserialize<FeedStatus>(json) : null;

    public void SetFeedStatus(FeedStatus status) => SetSettingJson($"vuln.status.{status.Source}", JsonSerializer.Serialize(status));

    public string? GetFeedMarker(string key)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT value FROM vuln_feed_state WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    public void SetFeedMarker(string key, string value)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO vuln_feed_state (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    private static void UpsertCves(Microsoft.Data.Sqlite.SqliteConnection c, Microsoft.Data.Sqlite.SqliteTransaction tx, IEnumerable<CveRecord> cves, string now)
    {
        foreach (var cve in cves.GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase).Select(g => g.First()))
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO vuln_cves (id, title, score, severity, exploited, published, updated_at)
                VALUES ($id, $title, $score, $sev, $exp, $pub, $now)
                ON CONFLICT(id) DO UPDATE SET title = COALESCE(excluded.title, title), score = COALESCE(excluded.score, score),
                    severity = CASE WHEN excluded.severity = 'unknown' THEN severity ELSE excluded.severity END,
                    exploited = MAX(exploited, excluded.exploited), published = COALESCE(excluded.published, published), updated_at = excluded.updated_at
                """;
            cmd.Parameters.AddWithValue("$id", cve.Id);
            cmd.Parameters.AddWithValue("$title", (object?)cve.Title ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$score", (object?)cve.Score ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$sev", cve.Severity);
            cmd.Parameters.AddWithValue("$exp", cve.Exploited ? 1 : 0);
            cmd.Parameters.AddWithValue("$pub", (object?)cve.Published?.ToString("O", CultureInfo.InvariantCulture) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Replaces one monthly release's Windows fixes. A CVE fixed again later keeps the newest fixed revision.</summary>
    public void ReplaceWindowsFixes(string doc, DateTimeOffset released, IReadOnlyList<CveRecord> cves, IReadOnlyList<WindowsFix> fixes)
    {
        var now = Time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        using (var del = c.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM vuln_windows WHERE doc = $doc";
            del.Parameters.AddWithValue("$doc", doc);
            del.ExecuteNonQuery();
        }
        UpsertCves(c, tx, cves.Select(x => x.Published is null ? x with { Published = released } : x), now);
        foreach (var f in fixes)
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO vuln_windows (cve, build, fixed_revision, kb, product, doc, released)
                VALUES ($cve, $build, $rev, $kb, $product, $doc, $released)
                ON CONFLICT(cve, build) DO UPDATE SET fixed_revision = excluded.fixed_revision, kb = excluded.kb,
                    product = excluded.product, doc = excluded.doc, released = excluded.released
                WHERE excluded.fixed_revision > vuln_windows.fixed_revision
                """;
            cmd.Parameters.AddWithValue("$cve", f.Cve);
            cmd.Parameters.AddWithValue("$build", f.Build);
            cmd.Parameters.AddWithValue("$rev", f.FixedRevision);
            cmd.Parameters.AddWithValue("$kb", (object?)f.Kb ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$product", (object?)f.Product ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$doc", doc);
            cmd.Parameters.AddWithValue("$released", released.ToString("O", CultureInfo.InvariantCulture));
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        InvalidateVulnIndex();
    }

    /// <summary>Replaces an app's affected versions: all of them, or only the CVEs in this update.</summary>
    public void ReplaceAppRanges(string product, bool all, IReadOnlyList<CveRecord> cves, IReadOnlyList<AppRange> ranges)
    {
        var now = Time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        if (all)
        {
            using var del = c.CreateCommand();
            del.Transaction = tx;
            del.CommandText = "DELETE FROM vuln_app_ranges WHERE product = $p";
            del.Parameters.AddWithValue("$p", product);
            del.ExecuteNonQuery();
        }
        else
        {
            foreach (var id in cves.Select(x => x.Id).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                using var del = c.CreateCommand();
                del.Transaction = tx;
                del.CommandText = "DELETE FROM vuln_app_ranges WHERE product = $p AND cve = $cve";
                del.Parameters.AddWithValue("$p", product);
                del.Parameters.AddWithValue("$cve", id);
                del.ExecuteNonQuery();
            }
        }
        UpsertCves(c, tx, cves, now);
        foreach (var r in ranges)
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO vuln_app_ranges (cve, product, exact, start_incl, start_excl, end_incl, end_excl)
                VALUES ($cve, $p, $exact, $si, $se, $ei, $ee)
                """;
            cmd.Parameters.AddWithValue("$cve", r.Cve);
            cmd.Parameters.AddWithValue("$p", product);
            cmd.Parameters.AddWithValue("$exact", (object?)r.Exact ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$si", (object?)r.StartIncl ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$se", (object?)r.StartExcl ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ei", (object?)r.EndIncl ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ee", (object?)r.EndExcl ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        InvalidateVulnIndex();
    }

    public void ReplaceKev(IReadOnlyList<KevEntry> entries)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        using (var del = c.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM vuln_kev";
            del.ExecuteNonQuery();
        }
        foreach (var e in entries.GroupBy(x => x.Cve, StringComparer.OrdinalIgnoreCase).Select(g => g.First()))
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO vuln_kev (cve, added, ransomware) VALUES ($cve, $added, $r)";
            cmd.Parameters.AddWithValue("$cve", e.Cve);
            cmd.Parameters.AddWithValue("$added", (object?)e.Added ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$r", e.Ransomware ? 1 : 0);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        InvalidateVulnIndex();
    }

    public int CountWindowsFixes() => CountOf("SELECT COUNT(DISTINCT cve) FROM vuln_windows");

    public int CountAppRanges() => CountOf("SELECT COUNT(DISTINCT cve) FROM vuln_app_ranges");

    private int CountOf(string sql)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    // ---------- Fixing ----------

    /// <summary>
    /// Fixes one product's vulnerabilities on the PCs that have them (or only <paramref name="only"/>):
    /// approves the waiting security updates (Windows) or app update (apps); PCs with nothing waiting
    /// are asked to scan (Windows) or to update the app with winget directly.
    /// </summary>
    public VulnFixResult FixVulnerability(string product, IReadOnlyList<Guid>? only, string actor)
    {
        var index = Index();
        RefreshFactsCache();
        var affected = ListDevices().Where(d => !d.Revoked && (only is not { Count: > 0 } || only.Contains(d.Id)))
            .Where(d => _factsCache.TryGetValue(d.Id, out var cached) && FindingsFor(index, cached.Facts).Any(f => f.Product == product))
            .Select(d => d.Id).ToList();
        if (affected.Count == 0) return new VulnFixResult(0, 0, 0, 0, null);

        var windows = product.StartsWith("windows:", StringComparison.Ordinal);
        var catalog = windows ? null : VulnCatalog.Find(product);
        if (!windows && catalog?.Winget is null)
            return new VulnFixResult(affected.Count, 0, 0, 0, $"DeviceHaven can't update {catalog?.Name ?? product} for you. Update it on each PC.");

        var waiting = new Dictionary<string, List<Guid>>(StringComparer.OrdinalIgnoreCase);
        var covered = new HashSet<Guid>();
        using (var c = Db.Open())
        {
            foreach (var device in affected)
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = windows
                    ? $"SELECT u.key FROM device_updates u WHERE u.device_id = $d AND u.kind = 'windows' AND ({IsSecurityUpdate} OR u.title LIKE '%Cumulative Update%')"
                    : "SELECT key FROM device_updates WHERE device_id = $d AND kind = 'app' AND key = $key COLLATE NOCASE";
                cmd.Parameters.AddWithValue("$d", device.ToString());
                if (!windows) cmd.Parameters.AddWithValue("$key", catalog!.Winget!);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var key = r.GetString(0);
                    if (!waiting.TryGetValue(key, out var list)) waiting[key] = list = [];
                    list.Add(device);
                    covered.Add(device);
                }
            }
        }

        var items = waiting.Select(w => new ApprovalItem(windows ? UpdateKinds.Windows : UpdateKinds.App, w.Key, w.Value)).ToList();
        Decline(items, actor, declined: false);
        var installs = items.Count > 0 ? Approve(items, actor) : 0;

        var scans = 0;
        var direct = 0;
        foreach (var device in affected.Where(d => !covered.Contains(d)))
        {
            if (windows)
            {
                CreateCommand(device, CommandKinds.ScanUpdates, null, actor);
                scans++;
            }
            else
            {
                var payload = JsonSerializer.Serialize(new InstallUpdatesPayload([catalog!.Winget!]), ProtocolJson.Default.InstallUpdatesPayload);
                CreateCommand(device, CommandKinds.InstallAppUpdates, payload, actor);
                direct++;
            }
        }
        return new VulnFixResult(affected.Count, installs, scans, direct, null);
    }
}

/// <summary>What a fix did: approved installs, PCs asked to scan for updates first, and app updates sent straight to the PC.</summary>
public sealed record VulnFixResult(int Devices, int Installs, int Scans, int Direct, string? Manual);
