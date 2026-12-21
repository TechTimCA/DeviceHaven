using System.Collections.Frozen;
using System.Text;

namespace DeviceHaven.Server.Discovery;

/// <summary>
/// Who made a network card, from the first half of its MAC address. The list is the IEEE's public registry, downloaded
/// by the server when it's first needed and once a month after that; it isn't shipped with DeviceHaven.
/// </summary>
#pragma warning disable CA1001 // A SemaphoreSlim whose wait handle is never used holds nothing to dispose.
public sealed class OuiVendors(string folder, IHttpClientFactory http, IHostEnvironment environment, TimeProvider time, ILogger<OuiVendors> log)
#pragma warning restore CA1001
{
    public const string HttpClientName = "oui";
    public const string Source = "https://standards-oui.ieee.org/oui/oui.csv";
    private static readonly TimeSpan RefreshAfter = TimeSpan.FromDays(30);

    /// <summary>Tests hand in the download here; with none, a test server never reaches the internet.</summary>
    public HttpMessageHandler? HandlerOverride { get; set; }

    private FrozenDictionary<string, string>? _byPrefix;
    private DateTime _loadedFrom;
    private readonly SemaphoreSlim _one = new(1, 1);

    public string PathOf => Path.Combine(folder, "oui.csv");
    public int Count => _byPrefix?.Count ?? 0;

    /// <summary>The maker, or null when it isn't known. A made-up (randomised) address says so.</summary>
    public string? Lookup(string? mac)
    {
        if (FoundKinds.Mac(mac) is not { } m) return null;
        if (FoundKinds.IsRandomMac(m)) return "Private (random) address";
        Load();
        return _byPrefix is { } map && map.TryGetValue(m[..8].Replace(":", "", StringComparison.Ordinal), out var name) ? name : null;
    }

    /// <summary>Downloads the list when there's none or it's a month old. Never throws: without it, makers just aren't shown.</summary>
    public async Task RefreshAsync(CancellationToken ct)
    {
        if (HandlerOverride is null && environment.IsEnvironment("Testing")) return;
        var path = PathOf;
        if (File.Exists(path) && time.GetUtcNow().UtcDateTime - File.GetLastWriteTimeUtc(path) < RefreshAfter) return;
        await _one.WaitAsync(ct);
        try
        {
            if (File.Exists(path) && time.GetUtcNow().UtcDateTime - File.GetLastWriteTimeUtc(path) < RefreshAfter) return;
            using var client = HandlerOverride is { } h ? new HttpClient(h, disposeHandler: false) : http.CreateClient(HttpClientName);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            var text = await client.GetStringAsync(Source, timeout.Token);
            var parsed = Parse(text);
            if (parsed.Count < 1000 && HandlerOverride is null) { log.LogWarning("The IEEE list of network card makers looked wrong ({Count} entries); kept the old one", parsed.Count); return; }
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(path + ".tmp", text, Encoding.UTF8, ct);
            File.Move(path + ".tmp", path, overwrite: true);
            _byPrefix = parsed;
            _loadedFrom = File.GetLastWriteTimeUtc(path);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            log.LogInformation("Couldn't download the list of network card makers: {Message}", ex.Message);
        }
        finally { _one.Release(); }
    }

    private void Load()
    {
        var path = PathOf;
        if (!File.Exists(path)) return;
        var stamp = File.GetLastWriteTimeUtc(path);
        if (_byPrefix is not null && stamp == _loadedFrom) return;
        try
        {
            _byPrefix = Parse(File.ReadAllText(path));
            _loadedFrom = stamp;
        }
        catch (IOException) { }
    }

    /// <summary>The IEEE's CSV: Registry,Assignment,Organization Name,Organization Address. Names are tidied a little.</summary>
    public static FrozenDictionary<string, string> Parse(string csv)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in csv.Split('\n'))
        {
            var cells = Cells(line.TrimEnd('\r'));
            if (cells.Count < 3 || cells[1].Length != 6 || !cells[1].All(char.IsAsciiHexDigit)) continue;
            var name = Tidy(cells[2]);
            if (name.Length > 0) map.TryAdd(cells[1].ToUpperInvariant(), name);
        }
        return map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static string Tidy(string name)
    {
        var n = name.Trim();
        foreach (var end in new[] { ", Inc.", " Inc.", ", Inc", " Inc", " Co.,Ltd.", " Co., Ltd.", " CO.,LTD", " Co.,Ltd", " Corporation", " Corp.", " Ltd.", " Ltd", " LLC", " GmbH", " AG", " Limited" })
            if (n.EndsWith(end, StringComparison.OrdinalIgnoreCase) && n.Length > end.Length + 2) { n = n[..^end.Length].TrimEnd(' ', ','); break; }
        return n.Length > 80 ? n[..80] : n;
    }

    private static List<string> Cells(string line)
    {
        var cells = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { cell.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else cell.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { cells.Add(cell.ToString()); cell.Clear(); if (cells.Count == 3) break; }
            else cell.Append(c);
        }
        if (cells.Count < 3) cells.Add(cell.ToString());
        return cells;
    }
}
