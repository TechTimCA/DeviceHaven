using System.Collections.Concurrent;
using System.Globalization;
using System.Xml.Linq;

namespace DeviceHaven.Server.Imaging;

/// <summary>A PC maker's driver pack for one model, from its public catalog.</summary>
public sealed record VendorPack(
    string Vendor,                         // Dell, HP, Lenovo
    string Model,                          // the model's name, as the maker writes it
    IReadOnlyList<string> MatchModels,     // what Windows calls the PC (Win32_ComputerSystem.Model), or Lenovo machine types
    string Version,
    DateTimeOffset Released,
    string Url,
    string Sha256,
    long SizeBytes,
    string Format,                         // cab or exe
    string Os);                            // Windows 11, Windows 10

/// <summary>
/// The driver pack catalogs Dell, HP and Lenovo publish for deploying Windows. DeviceHaven keeps a copy (checked once a
/// day, or when asked), finds the pack for each PC model, and says when a newer one is out.
/// </summary>
#pragma warning disable CA1001 // A SemaphoreSlim whose wait handle is never used holds nothing to dispose.
public sealed class DriverCatalogs(ImagingFiles files, IHttpClientFactory http, ILogger<DriverCatalogs> log)
#pragma warning restore CA1001
{
    public const string HttpClientName = "driver-catalogs";
    public static readonly string[] Vendors = ["Dell", "HP", "Lenovo"];
    private static readonly TimeSpan RefreshAfter = TimeSpan.FromHours(24);

    private static readonly Dictionary<string, (string Url, string? InCab)> Sources = new()
    {
        ["Dell"] = ("https://downloads.dell.com/catalog/DriverPackCatalog.cab", "DriverPackCatalog.xml"),
        ["HP"] = ("https://hpia.hpcloud.hp.com/downloads/driverpackcatalog/HPClientDriverPackCatalog.cab", "HPClientDriverPackCatalog.xml"),
        ["Lenovo"] = ("https://download.lenovo.com/cdrt/td/catalogv2.xml", null),
    };

    private readonly SemaphoreSlim _refresh = new(1, 1);
    private readonly ConcurrentDictionary<string, (DateTime Stamp, IReadOnlyList<VendorPack> Packs)> _parsed = new();
    private readonly ConcurrentDictionary<string, string> _problems = new();

    public string Folder => Path.Combine(files.Root, "catalogs");
    public string PathOf(string vendor) => Path.Combine(Folder, vendor.ToLowerInvariant() + ".xml");

    /// <summary>When each maker's catalog was last downloaded (null: never), and why the last try failed.</summary>
    public IReadOnlyList<(string Vendor, DateTimeOffset? CheckedAt, string? Problem)> Status() =>
        Vendors.Select(v => (v, File.Exists(PathOf(v)) ? new DateTimeOffset(File.GetLastWriteTimeUtc(PathOf(v)), TimeSpan.Zero) : (DateTimeOffset?)null,
            _problems.TryGetValue(v, out var p) ? p : null)).ToList();

    /// <summary>True when a catalog is missing or a day old.</summary>
    public bool Stale => Vendors.Any(v => !File.Exists(PathOf(v)) || DateTime.UtcNow - File.GetLastWriteTimeUtc(PathOf(v)) > RefreshAfter);

    /// <summary>Downloads the catalogs that are missing or old (all of them when forced). Returns what went wrong, if anything.</summary>
    public async Task<IReadOnlyList<string>> RefreshAsync(bool force, CancellationToken ct)
    {
        if (!await _refresh.WaitAsync(force ? TimeSpan.FromMinutes(5) : TimeSpan.Zero, ct)) return [];
        var problems = new List<string>();
        try
        {
            Directory.CreateDirectory(Folder);
            foreach (var vendor in Vendors)
            {
                var path = PathOf(vendor);
                if (!force && File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < RefreshAfter) continue;
                var (url, inCab) = Sources[vendor];
                try
                {
                    using var client = http.CreateClient(HttpClientName);
                    var bytes = await client.GetByteArrayAsync(new Uri(url), ct);
                    var xml = inCab is null ? bytes : Cab.Extract(bytes, inCab);
                    Parse(vendor, XDocument.Load(new MemoryStream(xml)));   // only keep a catalog that reads
                    await File.WriteAllBytesAsync(path + ".part", xml, ct);
                    File.Move(path + ".part", path, overwrite: true);
                    _problems.TryRemove(vendor, out _);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or TaskCanceledException or System.Xml.XmlException)
                {
                    log.LogWarning(ex, "Couldn't download the {Vendor} driver catalog", vendor);
                    var problem = $"Couldn't get {vendor}'s driver catalog from {new Uri(url).Host}: {ex.Message}";
                    _problems[vendor] = problem;
                    problems.Add(problem);
                }
            }
            return problems;
        }
        finally { _refresh.Release(); }
    }

    /// <summary>Every pack in a maker's catalog (from the copy on disk), for Windows 11 and 10, 64-bit.</summary>
    public IReadOnlyList<VendorPack> Packs(string vendor)
    {
        var path = PathOf(vendor);
        if (!File.Exists(path)) return [];
        var stamp = File.GetLastWriteTimeUtc(path);
        if (_parsed.TryGetValue(vendor, out var cached) && cached.Stamp == stamp) return cached.Packs;
        try
        {
            var packs = Parse(vendor, XDocument.Load(path));
            _parsed[vendor] = (stamp, packs);
            return packs;
        }
        catch (Exception ex) when (ex is IOException or System.Xml.XmlException)
        {
            log.LogWarning(ex, "Couldn't read the {Vendor} driver catalog", vendor);
            return [];
        }
    }

    /// <summary>Dell, HP, Lenovo, Microsoft, or "virtual" for a virtual machine; null for anyone else.</summary>
    public static string? VendorOf(string? manufacturer, string? model = null)
    {
        var m = (manufacturer ?? "").Trim();
        if (m.StartsWith("Dell", StringComparison.OrdinalIgnoreCase)) return "Dell";
        if (m.Equals("HP", StringComparison.OrdinalIgnoreCase) || m.StartsWith("Hewlett", StringComparison.OrdinalIgnoreCase) || m.StartsWith("HP ", StringComparison.OrdinalIgnoreCase)) return "HP";
        if (m.StartsWith("Lenovo", StringComparison.OrdinalIgnoreCase)) return "Lenovo";
        var mo = model ?? "";
        if (m.StartsWith("VMware", StringComparison.OrdinalIgnoreCase) || m.StartsWith("QEMU", StringComparison.OrdinalIgnoreCase) || m.StartsWith("innotek", StringComparison.OrdinalIgnoreCase)
            || m.StartsWith("Xen", StringComparison.OrdinalIgnoreCase) || m.Contains("Parallels", StringComparison.OrdinalIgnoreCase)
            || mo.Equals("Virtual Machine", StringComparison.OrdinalIgnoreCase) || mo.StartsWith("VMware", StringComparison.OrdinalIgnoreCase) || mo.StartsWith("Standard PC", StringComparison.OrdinalIgnoreCase))
            return "virtual";
        if (m.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase)) return "Microsoft";
        return null;
    }

    /// <summary>The newest pack for a PC model, Windows 11 first, then Windows 10.</summary>
    public VendorPack? Find(string? manufacturer, string? model)
    {
        var vendor = VendorOf(manufacturer, model);
        if (string.IsNullOrWhiteSpace(model) || vendor is not ("Dell" or "HP" or "Lenovo")) return null;
        var m = model.Trim();
        var all = Packs(vendor);
        IEnumerable<VendorPack> matches = vendor == "Lenovo"
            ? all.Where(p => m.Length >= 4 && p.MatchModels.Contains(m[..4], StringComparer.OrdinalIgnoreCase))
            : all.Where(p => p.MatchModels.Any(x => SameModel(x, m)));
        var list = matches.ToList();
        var best = list.Where(p => p.Os == "Windows 11").MaxBy(p => p.Released) ?? list.MaxBy(p => p.Released);
        // A pack can cover several models: name it after this one.
        return best is null || vendor == "Lenovo" ? best : best with { Model = best.MatchModels.FirstOrDefault(x => SameModel(x, m)) ?? best.Model };
    }

    /// <summary>Same model name, with or without the maker's name in front ("HP Elite Mini 800 G9" = "Elite Mini 800 G9").</summary>
    private static bool SameModel(string a, string b)
    {
        static string Bare(string s) => s.Trim() is var t && (t.StartsWith("HP ", StringComparison.OrdinalIgnoreCase) || t.StartsWith("Dell ", StringComparison.OrdinalIgnoreCase)) ? t[(t.IndexOf(' ') + 1)..].Trim() : t;
        return string.Equals(Bare(a), Bare(b), StringComparison.OrdinalIgnoreCase);
    }

    internal static IReadOnlyList<VendorPack> Parse(string vendor, XDocument doc) => vendor switch
    {
        "Dell" => ParseDell(doc),
        "HP" => ParseHp(doc),
        "Lenovo" => ParseLenovo(doc),
        _ => [],
    };

    private static string? Os(string text) =>
        text.Contains("11", StringComparison.Ordinal) ? "Windows 11" : text.Contains("10", StringComparison.Ordinal) ? "Windows 10" : null;

    private static IReadOnlyList<VendorPack> ParseDell(XDocument doc)
    {
        var root = doc.Root ?? throw new System.Xml.XmlException("Empty catalog.");
        var ns = root.Name.Namespace;
        var host = (string?)root.Attribute("baseLocation") is { Length: > 0 } b ? b : "downloads.dell.com";
        var list = new List<VendorPack>();
        foreach (var p in root.Descendants(ns + "DriverPackage"))
        {
            var oses = p.Descendants(ns + "OperatingSystem").Where(o => (string?)o.Attribute("osArch") == "x64").Select(o => (string?)o.Attribute("osCode") ?? "").ToList();
            var os = oses.Contains("Windows11") ? "Windows 11" : oses.Contains("Windows10") ? "Windows 10" : null;
            var models = p.Descendants(ns + "Model").Select(m => ((string?)m.Attribute("name"))?.Trim()).OfType<string>().Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var sha = p.Element(ns + "Cryptography")?.Elements(ns + "Hash").FirstOrDefault(h => (string?)h.Attribute("algorithm") == "SHA256")?.Value.Trim();
            var path = (string?)p.Attribute("path");
            if (os is null || models.Count == 0 || sha is not { Length: 64 } || string.IsNullOrEmpty(path)) continue;
            var format = path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? "exe" : path.EndsWith(".cab", StringComparison.OrdinalIgnoreCase) ? "cab" : null;
            if (format is null) continue;
            list.Add(new VendorPack("Dell", models[0], models, (string?)p.Attribute("dellVersion") ?? "", Date((string?)p.Attribute("dateTime")),
                $"https://{host}/{Uri.EscapeDataString(path).Replace("%2F", "/", StringComparison.Ordinal)}", sha.ToLowerInvariant(), Long((string?)p.Attribute("size")), format, os));
        }
        return list;
    }

    private static IReadOnlyList<VendorPack> ParseHp(XDocument doc)
    {
        var softpaqs = doc.Descendants("SoftPaq").Where(s => s.Element("Id") is not null)
            .GroupBy(s => (string)s.Element("Id")!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var list = new List<VendorPack>();
        foreach (var bySoftpaq in doc.Descendants("ProductOSDriverPack")
            .Where(p => ((string?)p.Element("Architecture") ?? "64-bit").Contains("64", StringComparison.Ordinal))
            .GroupBy(p => (string?)p.Element("SoftPaqId") ?? "", StringComparer.OrdinalIgnoreCase))
        {
            if (!softpaqs.TryGetValue(bySoftpaq.Key, out var sp)) continue;
            var names = bySoftpaq.Select(p => ((string?)p.Element("SystemName"))?.Trim()).OfType<string>().Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var os = bySoftpaq.Select(p => Os((string?)p.Element("OSName") ?? "")).OfType<string>().OrderByDescending(o => o).FirstOrDefault();
            var url = ((string?)sp.Element("Url"))?.Trim();
            var sha = ((string?)sp.Element("SHA256"))?.Trim();
            if (names.Count == 0 || os is null || url is null || !url.StartsWith("http", StringComparison.OrdinalIgnoreCase) || sha is not { Length: 64 }) continue;
            list.Add(new VendorPack("HP", names[0], names, ((string?)sp.Element("Version"))?.Trim() ?? "", Date((string?)sp.Element("DateReleased")),
                url.Replace("http://", "https://", StringComparison.OrdinalIgnoreCase), sha.ToLowerInvariant(), Long((string?)sp.Element("Size")), "exe", os));
        }
        return list;
    }

    private static IReadOnlyList<VendorPack> ParseLenovo(XDocument doc)
    {
        var list = new List<VendorPack>();
        foreach (var m in doc.Descendants("Model"))
        {
            // "ThinkPad T14 Gen 5 Type 21ML 21MM": the machine types are listed anyway.
            var name = ((string?)m.Attribute("name"))?.Trim() is { } n ? System.Text.RegularExpressions.Regex.Replace(n, @"\s+Type(\s+[0-9A-Za-z]{4})+$", "") : null;
            var types = m.Element("Types")?.Elements("Type").Select(t => t.Value.Trim().ToUpperInvariant()).Where(t => t.Length == 4).Distinct().ToList() ?? [];
            if (string.IsNullOrEmpty(name) || types.Count == 0) continue;
            foreach (var s in m.Elements("SCCM"))
            {
                var os = (string?)s.Attribute("os") switch { "win11" => "Windows 11", "win10" => "Windows 10", _ => null };
                var url = s.Value.Trim();
                var sha = ((string?)s.Attribute("crc"))?.Trim();
                if (os is null || !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || sha is not { Length: 64 }) continue;
                var date = (string?)s.Attribute("date") ?? "";
                var version = (string?)s.Attribute("version") is { Length: > 0 } v && v != "*" ? $"{v}, {date}" : date;
                list.Add(new VendorPack("Lenovo", name, types, version, Date(date), url, sha.ToLowerInvariant(), 0,
                    url.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? "exe" : "zip", os));
            }
        }
        return list.Where(p => p.Format == "exe").ToList();
    }

    private static DateTimeOffset Date(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : DateTimeOffset.MinValue;

    private static long Long(string? text) => long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
}
