using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;
using Microsoft.Data.Sqlite;
using YamlDotNet.RepresentationModel;

namespace DeviceHaven.Server.Software;

/// <summary>An app found by name in the library.</summary>
public sealed record LibraryApp(string Id, string Name, string Version, bool InCatalog);

/// <summary>One way to install an app, from its winget manifest.</summary>
public sealed record LibraryInstaller(string Architecture, string Type, string Url, string Sha256, string? Scope, string? Silent, string? Custom, string? ProductCode);

/// <summary>
/// What DeviceHaven would make of an app: the installer it picks (64-bit, for the whole PC, a type that
/// installs silently) and the switches that keep it silent. Package is null when no installer suits a package;
/// the catalog (winget) can still install it.
/// </summary>
public sealed record LibraryDetails(string Id, string Name, string Version, string? Publisher, string? Description, string? Homepage, string? License,
    LibraryPackagePlan? Package, string? WhyNoPackage, bool InCatalog);

public sealed record LibraryPackagePlan(string FileName, string Kind, string Url, string Sha256, string InstallerType, string Architecture,
    string? InstallArgs, string? DetectName, string SwitchesNote);

/// <summary>A package being made from the library: the server downloads the installer in the background.</summary>
public sealed record LibraryJob(Guid Id, string AppId, string Name, string Status, long Received, long? Total, Guid? PackageId, string? Message);

/// <summary>
/// The app library: winget's public list of about 16,000 Windows apps (the index winget itself downloads, from
/// cdn.winget.microsoft.com), kept on the server and refreshed daily. Type a name, pick the app, and either add
/// it to the catalog (PCs install the newest with winget) or make a package: the server downloads the installer,
/// checks it against the SHA-256 in its manifest and fills in the silent switches for its installer type.
/// </summary>
#pragma warning disable CA1001 // A SemaphoreSlim whose wait handle is never used holds nothing to dispose.
public sealed partial class AppLibrary(string folder, IHttpClientFactory httpFactory, TimeProvider time, ILogger<AppLibrary> log)
#pragma warning restore CA1001
{
    public const string Source = "https://cdn.winget.microsoft.com/cache/";
    private static readonly TimeSpan RefreshAfter = TimeSpan.FromHours(24);
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private readonly ConcurrentDictionary<Guid, LibraryJob> _jobs = new();

    private string IndexPath => Path.Combine(folder, "index.db");

    /// <summary>When the list was last downloaded, or null if never.</summary>
    public DateTimeOffset? UpdatedAt => File.Exists(IndexPath) ? File.GetLastWriteTimeUtc(IndexPath) : null;

    /// <summary>Downloads the list if it's missing or a day old. Returns a reason when it couldn't.</summary>
    public async Task<string?> RefreshAsync(bool force, CancellationToken ct)
    {
        if (!force && UpdatedAt is { } at && time.GetUtcNow() - at < RefreshAfter) return null;
        if (!await _refresh.WaitAsync(0, ct)) return null;   // someone else is already fetching it
        try
        {
            Directory.CreateDirectory(folder);
            var msix = Path.Combine(folder, "source.msix.part");
            using (var http = httpFactory.CreateClient("library"))
            using (var response = await http.GetAsync(new Uri(Source + "source.msix"), HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                await using var body = await response.Content.ReadAsStreamAsync(ct);
                await using var file = File.Create(msix);
                await body.CopyToAsync(file, ct);
            }
            var fresh = Path.Combine(folder, "index.db.part");
            using (var zip = ZipFile.OpenRead(msix))
            {
                var entry = zip.GetEntry("Public/index.db") ?? throw new InvalidDataException("The download has no app list in it.");
                entry.ExtractToFile(fresh, overwrite: true);
            }
            File.Delete(msix);
            File.Move(fresh, IndexPath, overwrite: true);
            log.LogInformation("App library updated");
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or TaskCanceledException)
        {
            log.LogWarning(ex, "Couldn't update the app library");
            return $"Couldn't download the app list from {new Uri(Source).Host}: {ex.Message}";
        }
        finally { _refresh.Release(); }
    }

    // Not pooled, so nothing keeps the old list open when a new one takes its place.
    private SqliteConnection Open()
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = IndexPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        c.Open();
        return c;
    }

    /// <summary>Apps whose name or ID contains the words, best matches first (a name that starts with them before one that only contains them).</summary>
    public IReadOnlyList<LibraryApp> Search(string query, Func<string, bool> inCatalog, int take = 20)
    {
        var q = query.Trim();
        if (q.Length < 2 || !File.Exists(IndexPath)) return [];
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT i.id, n.name, v.version FROM manifest m
            JOIN ids i ON i.rowid = m.id JOIN names n ON n.rowid = m.name JOIN versions v ON v.rowid = m.version
            WHERE n.name LIKE $q ESCAPE '\' OR i.id LIKE $q ESCAPE '\'
            LIMIT 5000
            """;
        cmd.Parameters.AddWithValue("$q", "%" + q.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%");
        using var r = cmd.ExecuteReader();
        var rows = new List<(string Id, string Name, string Version)>();
        while (r.Read()) rows.Add((r.GetString(0), r.GetString(1), r.GetString(2)));
        return rows.GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.MaxBy(x => x.Version, VersionOrder.Instance))
            .OrderBy(x => Rank(x.Name, x.Id, q)).ThenBy(x => x.Name.Length).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Take(take)
            .Select(x => new LibraryApp(x.Id, x.Name, x.Version, inCatalog(x.Id)))
            .ToList();
    }

    private static int Rank(string name, string id, string q) =>
        name.Equals(q, StringComparison.OrdinalIgnoreCase) ? 0
        : name.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 1
        : name.Contains(" " + q, StringComparison.OrdinalIgnoreCase) || id.Contains("." + q, StringComparison.OrdinalIgnoreCase) ? 2
        : 3;

    /// <summary>The newest version the library knows for an app, or null if the list isn't here or doesn't have it.</summary>
    public string? NewestVersion(string id)
    {
        try { return Latest(id)?.Version; }
        catch (SqliteException) { return null; }
    }

    /// <summary>The newest version of one app and where its manifest is.</summary>
    private (string Name, string Version, string Path)? Latest(string id)
    {
        if (!File.Exists(IndexPath)) return null;
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT n.name, v.version, m.pathpart FROM manifest m
            JOIN ids i ON i.rowid = m.id JOIN names n ON n.rowid = m.name JOIN versions v ON v.rowid = m.version
            WHERE i.id = $id COLLATE NOCASE
            """;
        cmd.Parameters.AddWithValue("$id", id);
        var rows = new List<(string Name, string Version, long Part)>();
        using (var r = cmd.ExecuteReader())
            while (r.Read()) rows.Add((r.GetString(0), r.GetString(1), r.GetInt64(2)));
        if (rows.Count == 0) return null;
        var best = rows.MaxBy(x => x.Version, VersionOrder.Instance);
        // The manifest's path is a chain of parts: manifests / a / AgileBits / 1Password / 8.12.48 / b1e1
        var parts = new List<string>();
        long? part = best.Part;
        using var walk = c.CreateCommand();
        walk.CommandText = "SELECT parent, pathpart FROM pathparts WHERE rowid = $p";
        var p = walk.Parameters.Add("$p", SqliteType.Integer);
        for (var guard = 0; part is not null && guard < 20; guard++)
        {
            p.Value = part;
            using var r = walk.ExecuteReader();
            if (!r.Read()) break;
            parts.Add(r.GetString(1));
            part = r.IsDBNull(0) ? null : r.GetInt64(0);
        }
        parts.Reverse();
        return (best.Name, best.Version, string.Join('/', parts));
    }

    /// <summary>The app's details from its manifest, and the package DeviceHaven would make from it.</summary>
    public async Task<(LibraryDetails? Details, string? Problem)> DetailsAsync(string id, bool inCatalog, CancellationToken ct)
    {
        if (Latest(id) is not { } latest) return (null, "That app isn't in the library.");
        string yaml;
        try
        {
            using var http = httpFactory.CreateClient("library");
            yaml = await http.GetStringAsync(new Uri(Source + latest.Path), ct);
        }
        catch (HttpRequestException ex) { return (null, $"Couldn't read the app's details from {new Uri(Source).Host}: {ex.Message}"); }
        return (Describe(id, latest.Name, latest.Version, yaml, inCatalog), null);
    }

    /// <summary>Reads a winget manifest (the merged form the index serves) and picks the installer for a package.</summary>
    public static LibraryDetails Describe(string id, string name, string version, string yaml, bool inCatalog)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        var root = stream.Documents.Count > 0 ? stream.Documents[0].RootNode as YamlMappingNode : null;
        string? Text(YamlMappingNode? map, string key) =>
            map is not null && map.Children.TryGetValue(new YamlScalarNode(key), out var v) && v is YamlScalarNode s && !string.IsNullOrWhiteSpace(s.Value) ? s.Value!.Trim() : null;
        YamlMappingNode? Map(YamlMappingNode? map, string key) =>
            map is not null && map.Children.TryGetValue(new YamlScalarNode(key), out var v) ? v as YamlMappingNode : null;

        var topSwitches = Map(root, "InstallerSwitches");
        var installers = new List<LibraryInstaller>();
        var displayNames = new Dictionary<LibraryInstaller, string?>();
        if (root is not null && root.Children.TryGetValue(new YamlScalarNode("Installers"), out var list) && list is YamlSequenceNode seq)
        {
            foreach (var node in seq.Children.OfType<YamlMappingNode>())
            {
                var switches = Map(node, "InstallerSwitches");
                var installer = new LibraryInstaller(
                    Text(node, "Architecture") ?? "neutral",
                    (Text(node, "InstallerType") ?? Text(root, "InstallerType") ?? "").ToLowerInvariant(),
                    Text(node, "InstallerUrl") ?? "",
                    (Text(node, "InstallerSha256") ?? "").ToLowerInvariant(),
                    Text(node, "Scope") ?? Text(root, "Scope"),
                    Text(switches, "Silent") ?? Text(topSwitches, "Silent") ?? Text(switches, "SilentWithProgress") ?? Text(topSwitches, "SilentWithProgress"),
                    Text(switches, "Custom") ?? Text(topSwitches, "Custom"),
                    Text(node, "ProductCode") ?? Text(root, "ProductCode"));
                installers.Add(installer);
                var arp = node.Children.TryGetValue(new YamlScalarNode("AppsAndFeaturesEntries"), out var e) && e is YamlSequenceNode entries
                    ? entries.Children.OfType<YamlMappingNode>().Select(m => Text(m, "DisplayName")).FirstOrDefault(n => n is not null) : null;
                displayNames[installer] = arp;
            }
        }
        var appName = Text(root, "PackageName") ?? name;
        var (plan, why) = Plan(id, appName, Text(root, "PackageVersion") ?? version, installers, displayNames);
        return new LibraryDetails(id, appName, Text(root, "PackageVersion") ?? version, Text(root, "Publisher"),
            Text(root, "ShortDescription") ?? Text(root, "Description"), Text(root, "PackageUrl") ?? Text(root, "PublisherUrl"), Text(root, "License"),
            plan, why, inCatalog);
    }

    /// <summary>Installer types DeviceHaven can run silently, best first, and the switches winget itself would use.</summary>
    private static readonly string[] TypeOrder = ["msi", "wix", "burn", "inno", "nullsoft", "exe"];

    private static (LibraryPackagePlan? Plan, string? Why) Plan(string id, string name, string version, List<LibraryInstaller> installers,
        Dictionary<LibraryInstaller, string?> displayNames)
    {
        static int ArchRank(string a) => a.ToLowerInvariant() switch { "x64" => 0, "neutral" => 1, "x86" => 2, _ => 9 };
        static int ScopeRank(string? s) => s?.ToLowerInvariant() switch { "machine" => 0, null => 1, _ => 2 };
        var usable = installers
            .Where(i => i.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && i.Sha256.Length == 64 && ArchRank(i.Architecture) < 9
                        && Array.IndexOf(TypeOrder, i.Type) >= 0 && (i.Type != "exe" || i.Silent is not null))
            .OrderBy(i => ScopeRank(i.Scope)).ThenBy(i => ArchRank(i.Architecture)).ThenBy(i => Array.IndexOf(TypeOrder, i.Type))
            .ToList();
        if (usable.FirstOrDefault() is not { } pick)
        {
            var types = string.Join(", ", installers.Select(i => i.Type).Where(t => t.Length > 0).Distinct());
            return (null, installers.Count == 0 ? "Its manifest lists no installer."
                : $"Its installer ({types}) isn't one DeviceHaven can make a package from. Add it to the app catalog instead: winget installs it silently.");
        }
        var msi = pick.Type is "msi" or "wix";
        var (switches, note) = pick.Type switch
        {
            "msi" or "wix" => (pick.Custom, "An MSI: DeviceHaven installs it quietly with no restart (msiexec /qn)."),
            "burn" => (Join("/quiet /norestart", pick.Custom), "A WiX bundle: /quiet /norestart."),
            "inno" => (Join("/SP- /VERYSILENT /SUPPRESSMSGBOXES /NORESTART", pick.Custom), "An Inno Setup installer: /VERYSILENT."),
            "nullsoft" => (Join("/S", pick.Custom), "A Nullsoft (NSIS) installer: /S."),
            _ => (Join(pick.Silent!, pick.Custom), "Switches from the app's winget manifest."),
        };
        if (pick.Type is "burn" or "inno" or "nullsoft" && pick.Silent is { } own) (switches, note) = (Join(own, pick.Custom), "Switches from the app's winget manifest.");
        var file = Path.GetFileName(new Uri(pick.Url).AbsolutePath);
        var extension = msi ? ".msi" : ".exe";
        if (!file.EndsWith(extension, StringComparison.OrdinalIgnoreCase) || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            file = $"{id}-{version}{extension}";
        return (new LibraryPackagePlan(file, msi ? PackageKinds.Msi : PackageKinds.Exe, pick.Url, pick.Sha256, pick.Type, pick.Architecture,
            switches, displayNames.GetValueOrDefault(pick) ?? name, note), null);
    }

    private static string? Join(string? a, string? b) => string.Join(' ', new[] { a, b }.Where(s => !string.IsNullOrWhiteSpace(s))) is { Length: > 0 } s ? s : null;

    // ---------- Making a package in the background ----------

    public LibraryJob? GetJob(Guid id) => _jobs.TryGetValue(id, out var j) ? j : null;

    /// <summary>Starts downloading the installer into a new package. The job reports progress until it's done.</summary>
    public LibraryJob StartPackage(LibraryDetails app, PackageFiles files, Store store, string actor, IReadOnlyList<long> groupIds)
    {
        var plan = app.Package!;
        var job = new LibraryJob(Guid.NewGuid(), app.Id, app.Name, "downloading", 0, null, null, null);
        _jobs[job.Id] = job;
        _ = Task.Run(async () =>
        {
            try
            {
                using var http = httpFactory.CreateClient("library");
                http.Timeout = TimeSpan.FromHours(2);
                using var response = await http.GetAsync(new Uri(plan.Url), HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();
                var total = response.Content.Headers.ContentLength;
                await using var body = new ProgressStream(await response.Content.ReadAsStreamAsync(), n => _jobs[job.Id] = _jobs[job.Id] with { Received = n, Total = total });
                var (saved, error) = await files.ReceiveAsync(body, plan.Kind, CancellationToken.None);
                if (saved is null) { _jobs[job.Id] = _jobs[job.Id] with { Status = "failed", Message = error }; return; }
                if (!string.Equals(saved.Sha256, plan.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    files.Discard(saved);
                    _jobs[job.Id] = _jobs[job.Id] with { Status = "failed", Message = "The download didn't match the fingerprint in the app's manifest, so it wasn't kept." };
                    return;
                }
                var id = Guid.NewGuid();
                files.Keep(saved, id);
                var settings = new PackageSettings(app.Name.Length > 100 ? app.Name[..100] : app.Name, app.Version.Length > 50 ? app.Version[..50] : app.Version,
                    plan.InstallArgs, null, plan.DetectName, 60, groupIds);
                store.AddPackage(id, plan.FileName, plan.Kind, saved.Sha256, saved.SizeBytes, settings, actor);
                store.Audit(actor, "package.added", settings.Name, $"from the app library ({app.Id}), {plan.FileName}, SHA-256 {saved.Sha256}");
                _jobs[job.Id] = _jobs[job.Id] with { Status = "done", PackageId = id, Received = saved.SizeBytes, Total = saved.SizeBytes };
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
            {
                _jobs[job.Id] = _jobs[job.Id] with { Status = "failed", Message = $"Couldn't download it: {ex.Message}" };
            }
        });
        return job;
    }

    /// <summary>Counts bytes as they're read, for the progress bar.</summary>
    private sealed class ProgressStream(Stream inner, Action<long> onRead) : Stream
    {
        private long _read;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) { var n = inner.Read(buffer, offset, count); Report(n); return n; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) { var n = await inner.ReadAsync(buffer, ct); Report(n); return n; }
        private void Report(int n) { _read += n; onRead(_read); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }
}

/// <summary>Orders version strings the way people read them: 8.12.48 after 8.9.1, numbers before words.</summary>
public sealed class VersionOrder : IComparer<string>
{
    public static readonly VersionOrder Instance = new();

    public int Compare(string? x, string? y)
    {
        var a = (x ?? "").Split('.', '-', '+', '_');
        var b = (y ?? "").Split('.', '-', '+', '_');
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var pa = i < a.Length ? a[i] : "0";
            var pb = i < b.Length ? b[i] : "0";
            var na = long.TryParse(pa, NumberStyles.None, CultureInfo.InvariantCulture, out var ia);
            var nb = long.TryParse(pb, NumberStyles.None, CultureInfo.InvariantCulture, out var ib);
            var c = na && nb ? ia.CompareTo(ib) : na ? 1 : nb ? -1 : string.Compare(pa, pb, StringComparison.OrdinalIgnoreCase);
            if (c != 0) return c;
        }
        return 0;
    }
}
