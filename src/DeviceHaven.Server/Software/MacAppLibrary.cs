using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Software;

/// <summary>
/// The app library for Macs: Homebrew's public list of apps (<see cref="MacApps"/>), kept on the server and refreshed
/// daily, with only the apps DeviceHaven can install by itself. Each Mac downloads the app from its maker and checks it.
/// </summary>
#pragma warning disable CA1001 // A SemaphoreSlim whose wait handle is never used holds nothing to dispose.
public sealed class MacAppLibrary(string folder, IHttpClientFactory httpFactory, TimeProvider time, ILogger<MacAppLibrary> log)
#pragma warning restore CA1001
{
    private static readonly TimeSpan RefreshAfter = TimeSpan.FromHours(24);
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private readonly Lock _read = new();
    private (DateTimeOffset At, IReadOnlyList<MacApp> Apps, IReadOnlyList<LibraryEntry> Entries, Dictionary<string, MacApp> ById)? _loaded;

    private string ListPath => Path.Combine(folder, "mac-apps.json");

    public DateTimeOffset? UpdatedAt => File.Exists(ListPath) ? File.GetLastWriteTimeUtc(ListPath) : null;

    /// <summary>Downloads the list if it's missing or a day old. Returns a reason when it couldn't.</summary>
    public async Task<string?> RefreshAsync(bool force, CancellationToken ct)
    {
        if (!force && UpdatedAt is { } at && time.GetUtcNow() - at < RefreshAfter) return null;
        // Someone else is already fetching it: use the old one meanwhile, or wait for the first.
        if (!await _refresh.WaitAsync(UpdatedAt is null ? TimeSpan.FromSeconds(60) : TimeSpan.Zero, ct)) return null;
        try
        {
            if (!force && UpdatedAt is { } now && time.GetUtcNow() - now < RefreshAfter) return null;
            Directory.CreateDirectory(folder);
            using var http = httpFactory.CreateClient("library");
            using var response = await http.GetAsync(new Uri(MacApps.Source), HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            var apps = await MacApps.ReadAsync(body, 0, ct);
            if (apps.Count == 0) throw new InvalidDataException("it has no apps in it.");
            await File.WriteAllBytesAsync(ListPath + ".part", JsonSerializer.SerializeToUtf8Bytes(apps, MacAppsJson.Default.ListMacApp), ct);
            File.Move(ListPath + ".part", ListPath, overwrite: true);
            log.LogInformation("Mac app library updated: {Count} apps", apps.Count);
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or JsonException or TaskCanceledException)
        {
            log.LogWarning(ex, "Couldn't update the Mac app library");
            return $"Couldn't download the list of Mac apps from {new Uri(MacApps.Source).Host}: {ex.Message}";
        }
        finally { _refresh.Release(); }
    }

    private (IReadOnlyList<LibraryEntry> Entries, Dictionary<string, MacApp> ById) Load()
    {
        if (UpdatedAt is not { } at) return ([], []);
        lock (_read)
        {
            if (_loaded is { } l && l.At == at) return (l.Entries, l.ById);
            IReadOnlyList<MacApp> apps;
            try { apps = JsonSerializer.Deserialize(File.ReadAllBytes(ListPath), MacAppsJson.Default.ListMacApp) ?? []; }
            catch (Exception ex) when (ex is JsonException or IOException) { log.LogWarning(ex, "The list of Mac apps couldn't be read"); return ([], []); }
            var entries = apps.Select(Entry).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
            var byId = apps.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
            _loaded = (at, apps, entries, byId);
            return (entries, byId);
        }
    }

    /// <summary>The list has no tags or makers' names: the category comes from the words of its one-line description, the publisher from its website.</summary>
    private static LibraryEntry Entry(MacApp a) =>
        new(a.Id, a.Name, a.Version.Split(',')[0], PublisherOf(a), LibraryCategories.For((a.Description ?? "").ToLowerInvariant().Split([' ', ',', '/', '(', ')', '.'], StringSplitOptions.RemoveEmptyEntries)));

    public static string PublisherOf(MacApp a) =>
        Uri.TryCreate(a.Homepage, UriKind.Absolute, out var uri) ? uri.Host == "github.com" && uri.Segments.Length > 1 ? uri.Segments[1].Trim('/') : uri.Host.StartsWith("www.", StringComparison.Ordinal) ? uri.Host[4..] : uri.Host : "";

    public MacApp? Get(string id) => Load().ById.GetValueOrDefault(id);
    public string? NewestVersion(string id) => Get(id)?.Version.Split(',')[0];

    public (LibraryPage Page, IReadOnlyList<LibraryCategory> Categories) Browse(string? category, string? publisher, string? query, int skip, int take) =>
        AppLibrary.BrowseIn(Load().Entries, category, publisher, query, skip, take, Popular);

    public IReadOnlyList<LibraryApp> Search(string query, Func<string, bool> inCatalog, int take = 20) =>
        Browse(null, null, query, 0, take).Page.Apps.Select(a => new LibraryApp(a.Id, a.Name, a.Version, inCatalog(a.Id))).ToList();

    public IReadOnlyList<(string Name, int Count)> Publishers() => AppLibrary.PublishersIn(Load().Entries);

    /// <summary>What the console shows before adding it.</summary>
    public (string? Category, string? Version) PortalFacts(string id) =>
        Get(id) is not { } a ? (null, null) : (Entry(a).Categories.Select(k => LibraryCategories.All.FirstOrDefault(c => c.Key == k).Name).FirstOrDefault(n => n is not null), NewestVersion(id));

    public LibraryDetails? Details(string id, bool inCatalog) => Get(id) is not { } a ? null
        : new LibraryDetails(a.Id, a.Name, a.Version.Split(',')[0], PublisherOf(a), a.Description, a.Homepage, null, null,
            "your server keeps installers for Windows apps only.", inCatalog,
            "Each Mac checks the download before installing it: its checksum where the list has one, and that Apple has checked it (notarized). An update has to come from the same maker as the copy on the Mac." + (a.IntelOnly ? " It's made for Intel Macs, so macOS asks to install Rosetta the first time it opens." : "")
            + (a.MinMacOS > 14 ? $" Needs macOS {a.MinMacOS} or newer." : ""));

    public static readonly IReadOnlySet<string> Popular = new[]
    {
        "google-chrome", "firefox", "microsoft-edge", "brave-browser", "zoom", "slack", "microsoft-teams", "microsoft-word", "microsoft-excel", "microsoft-powerpoint", "microsoft-outlook",
        "microsoft-onenote", "onedrive", "google-drive", "dropbox", "1password", "bitwarden", "keepassxc", "adobe-acrobat-reader", "vlc", "visual-studio-code", "rectangle", "the-unarchiver", "keka",
        "docker-desktop", "iterm2", "github", "spotify", "notion", "obsidian", "signal", "whatsapp", "discord", "libreoffice", "gimp", "inkscape", "handbrake-app", "obs", "audacity", "malwarebytes",
        "teamviewer", "rustdesk", "windows-app", "webex", "wireshark-app", "cyberduck", "thunderbird", "figma", "claude", "chatgpt",
    }.Select(MacApps.IdOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
}
