using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeviceHaven.Shared;

/// <summary>
/// One Mac app from Homebrew's public list of apps ("casks"): where its maker's download is, and what's in it.
/// <see cref="Sha256"/> is null when the maker keeps one address for every version, so there's no checksum to compare.
/// </summary>
/// <param name="Apps">The apps in the download: "Firefox.app", or a path when it's in a folder there.</param>
/// <param name="Pkg">The installer package in the download, for apps that come as one.</param>
/// <param name="Choices">Parts of the package to leave out or put in (its maker's own names for them).</param>
/// <param name="Detect">What the app is called in the Applications folder, without ".app".</param>
/// <param name="Sure">False when <see cref="Detect"/> is only the app's title: then its receipt has to be on the Mac too.</param>
/// <param name="Remove">What removing it takes away besides the app: launchd services, package receipts, and files outside people's own folders.</param>
public sealed record MacApp(
    string Token,
    string Name,
    string? Description,
    string? Homepage,
    string Version,
    string Url,
    string? Sha256,
    IReadOnlyList<MacAppBundle> Apps,
    string? Pkg,
    IReadOnlyList<MacPkgChoice>? Choices,
    string Detect,
    bool Sure,
    IReadOnlyList<string>? BundleIds,
    MacAppRemoval? Remove,
    int MinMacOS = 0,
    string? Nested = null,
    string? UserAgent = null,
    string? Referer = null,
    bool IntelOnly = false)
{
    [JsonIgnore] public string Id => MacApps.IdOf(Token);
}

/// <param name="Source">Where it is in the download.</param>
/// <param name="Name">What it's called in the Applications folder, with ".app".</param>
public sealed record MacAppBundle(string Source, string Name);

public sealed record MacPkgChoice(string Id, string Attribute, int Setting);

public sealed record MacAppRemoval(IReadOnlyList<string> Services, IReadOnlyList<string> Receipts, IReadOnlyList<string> Files);

/// <summary>A new macOS version or another update from Apple. <see cref="Label"/> is softwareupdate's own name for it.</summary>
/// <param name="Restart">It needs a restart, and on a Mac with Apple silicon also somebody's password.</param>
/// <param name="Upgrade">A new macOS (26 to 27), not an update of the one it has.</param>
public sealed record MacUpdate(string Label, string Title, string Version, long? SizeBytes, bool Restart, bool Upgrade);

/// <summary>
/// Reading Homebrew's public list (formulae.brew.sh/api/cask.json). Homebrew itself isn't used or needed: the list says
/// where each app's own maker has the download, and DeviceHaven gets it from there. Apps that need more than putting
/// an app in place or running a package (their own installer programs, other apps first) are left out.
/// </summary>
public static class MacApps
{
    public const string Source = "https://formulae.brew.sh/api/cask.json";
    /// <summary>In front of a Mac app's name wherever apps have an id, so it's never mistaken for a winget one.</summary>
    public const string Prefix = "cask.";

    /// <summary>What the list calls ":fake" or ":browser": the few sites that only answer a browser.</summary>
    private const string Browser = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Safari/605.1.15";

    public static string IdOf(string token) => Prefix + token;
    public static bool IsId(string? id) => id is not null && id.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && id.Length > Prefix.Length && PackageIds.IsValid(id);
    public static string TokenOf(string id) => id[Prefix.Length..].ToLowerInvariant();
    /// <summary>The computers an app from the library is for.</summary>
    public static string PlatformOf(string id) => IsId(id) ? AgentPlatforms.MacOS : AgentPlatforms.Windows;

    private static readonly HashSet<string> Handled = new(StringComparer.Ordinal)
    {
        "app", "target", "pkg", "uninstall", "zap", "binary", "command_wrapper", "manpage", "bash_completion", "zsh_completion", "fish_completion",
        "generate_completions_from_executable", "postflight_steps", "uninstall_preflight_steps", "uninstall_postflight_steps", "qlplugin", "service", "generated_script",
    };

    /// <summary>Homebrew's names for macOS versions, for the few apps with another download on an older one.</summary>
    private static string? MacName(int major) => major switch { 14 => "sonoma", 15 => "sequoia", 26 => "tahoe", 27 => "golden_gate", _ => null };

    /// <summary>Reads the list one app at a time (it's 20 MB), keeping what DeviceHaven can install on a Mac with Apple silicon.</summary>
    /// <param name="macOS">The Mac's macOS version, or 0 for the newest.</param>
    public static async Task<List<MacApp>> ReadAsync(Stream json, int macOS, CancellationToken ct)
    {
        var list = new List<MacApp>();
        await foreach (var cask in JsonSerializer.DeserializeAsyncEnumerable(json, MacAppsJson.Default.JsonElement, ct).ConfigureAwait(false))
        {
            MacApp? app;
            try { app = Read(cask, macOS); }
            catch (Exception ex) when (ex is InvalidOperationException or FormatException or KeyNotFoundException) { continue; }   // not shaped as expected: leave that one out
            if (app is not null) list.Add(app);
        }
        return list;
    }

    /// <summary>One entry of the list, or null when it isn't something DeviceHaven installs.</summary>
    public static MacApp? Read(JsonElement cask, int macOS)
    {
        if (cask.ValueKind != JsonValueKind.Object || Text(cask, "token") is not { } token || !PackageIds.IsValid(IdOf(token))) return null;   // "firefox@beta" and the like aren't valid ids
        if (Flag(cask, "disabled") || Flag(cask, "deprecated")) return null;
        var version = Text(cask, "version");
        var url = Text(cask, "url");
        var sha = Text(cask, "sha256");
        if (MacName(macOS) is { } name && Get(cask, "variations") is { } variations && Get(variations, "arm64_" + name) is { } other)
            (version, url, sha) = (Text(other, "version") ?? version, Text(other, "url") ?? url, Text(other, "sha256") ?? sha);
        if (version is null or "latest" || url is null || !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return null;
        if (sha != "no_check" && (sha?.Length != 64 || !sha.All(char.IsAsciiHexDigit))) return null;

        var minimum = 0;
        if (Get(cask, "depends_on") is { } needs)
        {
            foreach (var need in needs.EnumerateObject())
            {
                if (need.Name == "macos") minimum = Minimum(need.Value);
                else if (need.Name == "arch")
                {
                    if (!need.Value.EnumerateArray().Any(a => Text(a, "type") == "arm")) return null;
                }
                else return null;   // another app, or a command-line tool, first
            }
        }
        if (macOS > 0 && minimum > macOS) return null;

        var apps = new List<MacAppBundle>();
        var bundleIds = new List<string>();
        List<string> services = [], receipts = [], files = [];
        string? pkg = null;
        List<MacPkgChoice>? choices = null;
        foreach (var artifact in Items(cask, "artifacts"))
        {
            foreach (var part in artifact.EnumerateObject())
            {
                if (!Handled.Contains(part.Name)) return null;
                switch (part.Name)
                {
                    case "app":
                        var source = part.Value.EnumerateArray().First().GetString()!;
                        var renamed = part.Value.EnumerateArray().Skip(1).Select(o => Text(o, "target")).FirstOrDefault(t => t is not null);
                        var target = renamed ?? source[(source.LastIndexOf('/') + 1)..];
                        if (!IsInside(source) || !target.EndsWith(".app", StringComparison.OrdinalIgnoreCase) || target.Contains('/', StringComparison.Ordinal)) return null;
                        apps.Add(new MacAppBundle(source, target));
                        break;
                    case "pkg":
                        if (pkg is not null) return null;   // two packages: which one depends on the Mac
                        pkg = part.Value.EnumerateArray().First().GetString()!;
                        if (!IsInside(pkg)) return null;
                        choices = part.Value.EnumerateArray().Skip(1).SelectMany(o => Items(o, "choices"))
                            .Select(c => new MacPkgChoice(Text(c, "choiceIdentifier")!, Text(c, "choiceAttribute")!, Get(c, "attributeSetting") is { ValueKind: JsonValueKind.Number } n ? n.GetInt32() : 0)).ToList();
                        break;
                    case "uninstall":
                        foreach (var u in part.Value.EnumerateArray())
                        {
                            bundleIds.AddRange(Strings(u, "quit"));
                            services.AddRange(Strings(u, "launchctl"));
                            receipts.AddRange(Strings(u, "pkgutil"));
                            files.AddRange(Strings(u, "delete"));
                        }
                        break;
                }
            }
        }
        if (apps.Count == 0 == pkg is null) return null;   // nothing to install, or both

        var title = Items(cask, "name").Select(n => n.GetString()).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? token;
        var known = apps.Count > 0 ? apps[0].Name : files.FirstOrDefault(IsApp) is { } file ? file["/Applications/".Length..] : null;
        services = services.Where(IsPlain).ToList();
        receipts = receipts.Where(IsPlain).ToList();
        files = files.Where(IsRemovable).ToList();
        var url1 = Get(cask, "url_specs");
        return new MacApp(token, title, Text(cask, "desc"), Text(cask, "homepage"), version, url, sha == "no_check" ? null : sha!.ToLowerInvariant(), apps, pkg,
            choices is { Count: > 0 } ? choices : null, known is null ? title : known[..^4], known is not null, bundleIds.Count > 0 ? bundleIds : null,
            services.Count + receipts.Count + files.Count > 0 ? new MacAppRemoval(services, receipts, files) : null, minimum,
            Get(cask, "container") is { } container && Text(container, "nested") is { } nested && IsInside(nested) ? nested : null,
            url1 is { } spec && Text(spec, "user_agent") is { } agent ? agent is ":fake" or ":browser" ? Browser : agent.StartsWith(':') ? null : agent : null, url1 is { } s2 ? Text(s2, "referer") : null,
            Get(cask, "caveats_rosetta") is { ValueKind: not JsonValueKind.False });
    }

    /// <summary>
    /// Whether the list has something newer than the copy on the Mac. Makers write the same version in different ways:
    /// the list's "16.118.26121929" is Word's 16.118 with its build, so <paramref name="build"/> (CFBundleVersion) counts too.
    /// </summary>
    public static bool IsNewer(string listed, string? installed, string? build)
    {
        var wanted = Bare(listed);
        if (installed is null || wanted.Length == 0 || !char.IsAsciiDigit(wanted[0])) return false;
        var parts = listed.Split(',');
        string have = Bare(installed), number = Bare(build ?? "");
        if (Same(wanted, have) || Same(wanted, number) || (parts.Length > 1 && number.Length > 0 && parts.Contains(number, StringComparer.Ordinal) && Same(wanted, have))) return false;
        if (have.Length > 0 && number.Length > 0 && Same(wanted, $"{have}.{number}")) return false;
        return have.Length > 0 && char.IsAsciiDigit(have[0]) && VersionOrder.Instance.Compare(wanted, have) > 0;
    }

    private static bool Same(string a, string b) => a.Length > 0 && b.Length > 0 && VersionOrder.Instance.Compare(a, b) == 0;

    /// <summary>"7.3.0 (93366)" as 7.3.0.93366, "1.2,345" as 1.2, "v2.1" as 2.1.</summary>
    public static string Bare(string version)
    {
        var v = version.Split(',')[0].Trim();
        if (v.Length > 1 && v[0] is 'v' or 'V' && char.IsAsciiDigit(v[1])) v = v[1..];
        var open = v.IndexOf(" (", StringComparison.Ordinal);
        if (open > 0 && v.EndsWith(')')) v = $"{v[..open]}.{v[(open + 2)..^1]}";
        var space = v.IndexOf(' ', StringComparison.Ordinal);
        return space > 0 ? v[..space] : v;
    }

    /// <summary>
    /// Which app of the list each program in the Applications folder is. Several can have the same name (a beta, another
    /// maker's): the bundle id decides, then the one whose name the list is sure about.
    /// </summary>
    public static MacApp? Match(IEnumerable<MacApp> sameName, string? bundleId, Func<MacApp, bool> hasReceipt) => sameName
        .Where(a => a.BundleIds is not { Count: > 0 } ids || bundleId is null || !a.Sure || ids.Contains(bundleId, StringComparer.OrdinalIgnoreCase) || a.Pkg is not null)
        .Where(a => a.Sure || hasReceipt(a))
        .OrderBy(a => bundleId is not null && a.BundleIds?.Contains(bundleId, StringComparer.OrdinalIgnoreCase) == true ? 0 : 1).ThenBy(a => a.Sure ? 0 : 1).ThenBy(a => a.Token.Length)
        .FirstOrDefault();

    /// <summary>A path that stays inside the download.</summary>
    public static bool IsInside(string path) => path.Length is > 0 and < 500 && path[0] is not '/' and not '~' and not '$' && !path.Split('/').Contains("..") && !path.Contains('\0', StringComparison.Ordinal);

    private static bool IsApp(string path) => path.StartsWith("/Applications/", StringComparison.Ordinal) && path.EndsWith(".app", StringComparison.OrdinalIgnoreCase) && path.Count(c => c == '/') == 2 && IsRemovable(path);

    /// <summary>
    /// Files removing an app may delete: named exactly, and only an app, or something in a folder where makers put their own parts.
    /// The list is somebody else's, so nothing that could be a whole system folder is taken from it.
    /// </summary>
    public static bool IsRemovable(string path)
    {
        if (path.Length > 500 || path.IndexOfAny(['*', '?', '[', '{', '~', '$', '\0', '\n']) >= 0) return false;
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (!path.StartsWith('/') || path.EndsWith('/') || parts.Contains("..") || parts.Contains(".")) return false;
        if (parts is ["Applications", var app]) return app.EndsWith(".app", StringComparison.OrdinalIgnoreCase);
        return parts.Length >= 3 && parts[0] == "Library" && parts[1] is "Application Support" or "LaunchAgents" or "LaunchDaemons" or "PrivilegedHelperTools" or "Preferences" or "Logs" or "Caches"
            && !parts[2].StartsWith("com.apple", StringComparison.OrdinalIgnoreCase) && !parts[2].Equals("Apple", StringComparison.OrdinalIgnoreCase) && !parts[2].Contains("devicehaven", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The name of a service or receipt: no wildcards, and never Apple's or DeviceHaven's own.</summary>
    public static bool IsPlain(string name) => name.Length is > 2 and < 200 && name.Contains('.', StringComparison.Ordinal) && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')
        && name[0] is not '-' and not '.' && !name.StartsWith("com.apple.", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("com.devicehaven", StringComparison.OrdinalIgnoreCase);

    private static int Minimum(JsonElement macos)
    {
        if (macos.ValueKind != JsonValueKind.Object) return 0;
        foreach (var rule in macos.EnumerateObject())
            if (rule.Name is ">=" or ">" or "==" && rule.Value.ValueKind == JsonValueKind.Array && rule.Value.EnumerateArray().Select(v => v.ToString()).FirstOrDefault() is { } first
                && int.TryParse(first.Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)) return major;
        return 0;
    }

    private static JsonElement? Get(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;
    private static string? Text(JsonElement e, string name) => Get(e, name) is { ValueKind: JsonValueKind.String } v && v.GetString() is { Length: > 0 } s ? s : null;
    private static bool Flag(JsonElement e, string name) => Get(e, name) is { ValueKind: JsonValueKind.True };
    private static IEnumerable<JsonElement> Items(JsonElement e, string name) => Get(e, name) is { ValueKind: JsonValueKind.Array } v ? v.EnumerateArray() : [];
    /// <summary>One string, or a list of them.</summary>
    private static IEnumerable<string> Strings(JsonElement e, string name) => Get(e, name) is not { } v ? []
        : v.ValueKind == JsonValueKind.String ? [v.GetString()!] : v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!) : [];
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

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(List<MacApp>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
public sealed partial class MacAppsJson : JsonSerializerContext;
