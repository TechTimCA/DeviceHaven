using DeviceHaven.Shared;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace DeviceHaven.Server.Software;

/// <summary>One app as the library browser shows it.</summary>
public sealed record LibraryEntry(string Id, string Name, string Version, string Publisher, IReadOnlyList<string> Categories);

/// <summary>A category with how many apps it has.</summary>
public sealed record LibraryCategory(string Key, string Name, int Count);

/// <summary>A page of the library: the apps, and how many matched in all.</summary>
public sealed record LibraryPage(IReadOnlyList<LibraryEntry> Apps, int Total);

/// <summary>
/// Browsing the library by category and publisher. winget apps carry free-form tags ("browser", "pdf", "vpn",
/// in many languages); these turn them into a short list of categories anyone understands.
/// </summary>
public static class LibraryCategories
{
    public const string Popular = "popular";

    public static readonly IReadOnlyList<(string Key, string Name, string[] Tags)> All =
    [
        ("browsers", "Browsers", ["browser", "web-browser", "webbrowser", "浏览器", "网页浏览器", "chromium", "gecko"]),
        ("communication", "Chat, email and meetings", ["chat", "email", "mail", "e-mail", "messenger", "messaging", "instant-messaging", "meeting", "meetings",
            "conference", "video-conferencing", "videoconferencing", "voip", "voice-chat", "teams", "slack", "zoom", "webinar", "电子邮件", "邮件", "会议", "聊天"]),
        ("office", "Office and productivity", ["office", "productivity", "pdf", "document", "documents", "word-processor", "spreadsheet", "notes", "note-taking",
            "calendar", "todo", "to-do", "task-management", "project-management", "presentation", "ebook", "e-book", "办公", "文档", "笔记"]),
        ("security", "Security and passwords", ["security", "privacy", "encryption", "password", "password-manager", "passwords", "antivirus", "anti-virus",
            "malware", "firewall", "2fa", "authenticator", "authentication", "endpoint-security", "安全"]),
        ("remote", "Remote access", ["remote-desktop", "remote-access", "remote-control", "remote-support", "rdp", "vnc", "ssh", "sftp", "teamviewer", "远程"]),
        ("network", "Network and VPN", ["network", "networking", "vpn", "wireguard", "openvpn", "proxy", "dns", "ftp", "wifi", "wi-fi", "network-monitoring", "网络", "代理"]),
        ("cloud", "Cloud storage and backup", ["cloud", "cloud-storage", "sync", "synchronization", "backup", "file-sync", "file-sharing", "drive", "onedrive",
            "dropbox", "storage", "备份", "同步"]),
        ("utilities", "Utilities", ["utility", "utilities", "tool", "tools", "file-manager", "clipboard", "compression", "archive", "archiver", "zip", "7z",
            "screenshot", "screen-capture", "launcher", "tray", "keyboard", "mouse", "uninstaller", "cleaner", "disk", "partition", "system-utility"]),
        ("system", "System and hardware", ["driver", "drivers", "hardware", "benchmark", "system", "system-monitor", "monitoring", "performance", "diagnostics",
            "firmware", "bios", "gpu", "cpu", "printer", "printing", "usb", "runtime", "redistributable", "vcredist", "dotnet"]),
        ("media", "Audio and video", ["audio", "video", "music", "player", "media", "media-player", "multimedia", "streaming", "podcast", "recording", "record",
            "obs", "youtube", "音频", "视频", "音乐", "播放器", "多媒体"]),
        ("design", "Graphics and design", ["image", "images", "photo", "photos", "photography", "design", "graphics", "3d", "cad", "diagram", "drawing",
            "paint", "illustration", "image-editor", "vector", "图像", "图片", "设计"]),
        ("developer", "Developer tools", ["developer-tools", "development", "develop", "programming", "programming-language", "ide", "git", "code", "coding",
            "editor", "text-editor", "compiler", "sdk", "jdk", "python", "nodejs", "javascript", "database", "sql", "docker", "kubernetes", "devops",
            "terminal", "powershell", "cli", "编程", "开发", "代码"]),
        ("ai", "AI assistants", ["ai", "llm", "chatbot", "large-language-model", "chatgpt", "openai", "copilot", "claude", "gpt", "人工智能", "大语言模型"]),
        ("education", "Education", ["education", "educational", "learning", "teaching", "school", "math", "mathematics", "science", "教育"]),
        ("games", "Games", ["game", "games", "gaming", "videogame", "video-game", "emulator", "game-launcher", "steam", "游戏"]),
    ];

    private static readonly Dictionary<string, string[]> ByTag = All
        .SelectMany(c => c.Tags.Select(t => (Tag: t, c.Key)))
        .GroupBy(x => x.Tag, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => g.Select(x => x.Key).ToArray(), StringComparer.OrdinalIgnoreCase);

    /// <summary>The categories an app's tags put it in, in the order of <see cref="All"/>.</summary>
    public static IReadOnlyList<string> For(IEnumerable<string> tags)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in tags) if (ByTag.TryGetValue(t.Trim(), out var k)) keys.UnionWith(k);
        return All.Where(c => keys.Contains(c.Key)).Select(c => c.Key).ToList();
    }

    public static bool IsKnown(string key) => key == Popular || All.Any(c => c.Key == key);
}

public sealed partial class AppLibrary
{
    private (DateTimeOffset At, IReadOnlyList<LibraryEntry> Apps)? _browse;
    private readonly Lock _browseLock = new();

    /// <summary>Every app in the library, newest version of each, with its publisher and categories. Read once per download.</summary>
    public IReadOnlyList<LibraryEntry> Entries()
    {
        if (UpdatedAt is not { } at || !File.Exists(IndexPath)) return [];
        lock (_browseLock)
        {
            if (_browse is { } b && b.At == at) return b.Apps;
            var apps = ReadEntries();
            _browse = (at, apps);
            return apps;
        }
    }

    private (IReadOnlyList<LibraryEntry> Apps, Dictionary<string, LibraryEntry> ById)? _byId;

    /// <summary>A catalog app's category (its first, by name) and newest version, for the Apps page on PCs.</summary>
    public (string? Category, string? Version) PortalFacts(string id)
    {
        var apps = Entries();
        if (apps.Count == 0) return (null, null);
        Dictionary<string, LibraryEntry> byId;
        lock (_browseLock)
        {
            if (_byId is not { } cached || !ReferenceEquals(cached.Apps, apps))
                _byId = cached = (apps, apps.GroupBy(a => a.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase));
            byId = cached.ById;
        }
        if (!byId.TryGetValue(id, out var e)) return (null, null);
        var category = e.Categories.Select(k => LibraryCategories.All.FirstOrDefault(c => c.Key == k).Name).FirstOrDefault(n => n is not null);
        return (category, e.Version);
    }

    private List<LibraryEntry> ReadEntries()
    {
        using var c = Open();
        var newest = new Dictionary<long, (string Id, string Name, string Version)>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                SELECT m.id, i.id, n.name, v.version FROM manifest m
                JOIN ids i ON i.rowid = m.id JOIN names n ON n.rowid = m.name JOIN versions v ON v.rowid = m.version
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var key = r.GetInt64(0);
                var row = (r.GetString(1), r.GetString(2), r.GetString(3));
                if (!newest.TryGetValue(key, out var have) || VersionOrder.Instance.Compare(row.Item3, have.Version) > 0) newest[key] = row;
            }
        }
        var tags = new Dictionary<long, List<string>>();
        try
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT DISTINCT m.id, t.tag FROM tags_map tm JOIN tags t ON t.rowid = tm.tag JOIN manifest m ON m.rowid = tm.manifest";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (!tags.TryGetValue(r.GetInt64(0), out var list)) tags[r.GetInt64(0)] = list = [];
                list.Add(r.GetString(1));
            }
        }
        catch (SqliteException) { /* an index without tags: no categories, the rest still works */ }
        // Firefox and Thunderbird come in a hundred languages (Mozilla.Firefox.de, Mozilla.Firefox.pt-BR...): show the main one only.
        var ids = newest.Values.Select(v => v.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return newest
            .Where(kv => !IsLanguageBuild(kv.Value.Id, ids))
            .Select(kv => new LibraryEntry(kv.Value.Id, kv.Value.Name, kv.Value.Version, PublisherOf(kv.Value.Id),
                LibraryCategories.For(tags.TryGetValue(kv.Key, out var t) ? t : [])))
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static readonly HashSet<string> NotLanguages = new(StringComparer.Ordinal) { "dev", "lts", "gui", "ui", "cli", "app", "pro", "max", "web", "net", "sdk", "api", "bin", "ce", "ee", "x64", "x86", "arm" };

    /// <summary>True for an ID like Mozilla.Firefox.de, the German build of an app (Mozilla.Firefox) the library also has.</summary>
    public static bool IsLanguageBuild(string id, IReadOnlySet<string> ids)
    {
        var m = LanguageSuffix().Match(id);
        return m.Success && !NotLanguages.Contains(m.Groups[2].Value) && ids.Contains(m.Groups[1].Value);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^(.+)\.([a-z]{2,3}(?:-[A-Za-z0-9]{2,4})?)$")]
    private static partial System.Text.RegularExpressions.Regex LanguageSuffix();

    /// <summary>The publisher part of a winget ID: "Mozilla" for Mozilla.Firefox.</summary>
    public static string PublisherOf(string id)
    {
        var dot = id.IndexOf('.');
        return dot > 0 ? id[..dot] : id;
    }

    /// <summary>A page of apps in a category (or "popular"), from a publisher, matching words; with counts per category.</summary>
    public (LibraryPage Page, IReadOnlyList<LibraryCategory> Categories) Browse(string? category, string? publisher, string? query, int skip, int take,
        IReadOnlySet<string> popular) => BrowseIn(Entries(), category, publisher, query, skip, take, popular);

    internal static (LibraryPage Page, IReadOnlyList<LibraryCategory> Categories) BrowseIn(IReadOnlyList<LibraryEntry> all, string? category, string? publisher, string? query, int skip, int take,
        IReadOnlySet<string> popular)
    {
        IEnumerable<LibraryEntry> matching = all;
        var q = query?.Trim() ?? "";
        if (q.Length > 0)
            matching = matching.Where(e => e.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || e.Id.Contains(q, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(publisher))
            matching = matching.Where(e => e.Publisher.Equals(publisher.Trim(), StringComparison.OrdinalIgnoreCase));
        var before = matching.ToList();
        var counts = LibraryCategories.All
            .Select(c => new LibraryCategory(c.Key, c.Name, before.Count(e => e.Categories.Contains(c.Key))))
            .Prepend(new LibraryCategory(LibraryCategories.Popular, "Popular for businesses", before.Count(e => popular.Contains(e.Id))))
            .ToList();
        IEnumerable<LibraryEntry> shown = category switch
        {
            null or "" => before,
            LibraryCategories.Popular => before.Where(e => popular.Contains(e.Id)),
            _ => before.Where(e => e.Categories.Contains(category)),
        };
        // Popular apps first, then an app called exactly that (Mozilla.Firefox for "firefox"), then names that start with the words.
        if (q.Length > 0)
            shown = shown.OrderBy(e => popular.Contains(e.Id) ? 0 : 1)
                .ThenBy(e => e.Id[(e.Id.LastIndexOf('.') + 1)..].Equals(q, StringComparison.OrdinalIgnoreCase) ? 0 : Rank(e.Name, e.Id, q) + 1)
                .ThenBy(e => e.Name.Length).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase);
        var list = shown.ToList();
        return (new LibraryPage(list.Skip(Math.Max(0, skip)).Take(Math.Clamp(take, 1, 200)).ToList(), list.Count), counts);
    }

    /// <summary>Publishers with the most apps, for the publisher filter.</summary>
    public IReadOnlyList<(string Name, int Count)> Publishers(int take = 400) => PublishersIn(Entries(), take);

    internal static IReadOnlyList<(string Name, int Count)> PublishersIn(IReadOnlyList<LibraryEntry> entries, int take = 400) =>
        entries.Where(e => e.Publisher.Length > 0).GroupBy(e => e.Publisher, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Name: g.First().Publisher, Count: g.Count()))
            .OrderByDescending(p => p.Count).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Take(take).ToList();
}
