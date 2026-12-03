using System.Globalization;
using System.Text.RegularExpressions;

namespace DeviceHaven.Server.Vulnerabilities;

/// <summary>
/// An app DeviceHaven checks for known vulnerabilities: how its name looks in Windows'
/// installed programs list, its CPE vendor and product in the NVD, and its winget ID for the fix.
/// </summary>
public sealed record VulnProduct(string Vendor, string Product, string Name, string NamePattern, string? Winget, string? NotPattern = null)
{
    /// <summary>"vendor:product", as the NVD names it (escapes such as \+ kept).</summary>
    public string Key => $"{Vendor}:{Product}";

    private Regex? _name, _not;

    public bool Matches(string appName) =>
        (_name ??= new Regex(NamePattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50))).IsMatch(appName)
        && (NotPattern is null || !(_not ??= new Regex(NotPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50))).IsMatch(appName));
}

public static partial class VulnCatalog
{
    /// <summary>
    /// Common Windows apps with a reliable version number in the installed programs list.
    /// Windows itself comes from Microsoft's monthly security update data instead.
    /// </summary>
    public static readonly IReadOnlyList<VulnProduct> Products =
    [
        new("google", "chrome", "Google Chrome", @"^Google Chrome$", "Google.Chrome"),
        new("microsoft", "edge_chromium", "Microsoft Edge", @"^Microsoft Edge$", "Microsoft.Edge"),
        new("mozilla", "firefox", "Mozilla Firefox", @"^Mozilla Firefox\b", "Mozilla.Firefox", @"\bESR\b"),
        new("mozilla", "firefox_esr", "Mozilla Firefox ESR", @"^Mozilla Firefox\b.*\bESR\b", "Mozilla.Firefox.ESR"),
        new("mozilla", "thunderbird", "Mozilla Thunderbird", @"^Mozilla Thunderbird\b", "Mozilla.Thunderbird"),
        new("adobe", "acrobat_reader_dc", "Adobe Acrobat Reader", @"^Adobe Acrobat Reader\b", "Adobe.Acrobat.Reader.64-bit"),
        new("foxit", "pdf_reader", "Foxit PDF Reader", @"^Foxit (PDF )?Reader\b", "Foxit.FoxitReader"),
        new("7-zip", "7-zip", "7-Zip", @"^7-Zip\b", "7zip.7zip"),
        new("rarlab", "winrar", "WinRAR", @"^WinRAR\b", "RARLab.WinRAR"),
        new("notepad-plus-plus", @"notepad\+\+", "Notepad++", @"^Notepad\+\+", "Notepad++.Notepad++"),
        new("videolan", "vlc_media_player", "VLC media player", @"^VLC media player\b", "VideoLAN.VLC"),
        new("libreoffice", "libreoffice", "LibreOffice", @"^LibreOffice\b", "TheDocumentFoundation.LibreOffice"),
        new("putty", "putty", "PuTTY", @"^PuTTY\b", "PuTTY.PuTTY"),
        new("winscp", "winscp", "WinSCP", @"^WinSCP\b", "WinSCP.WinSCP"),
        new("filezilla-project", "filezilla_client", "FileZilla", @"^FileZilla\b", "TimKosse.FileZilla.Client", @"Server"),
        new("wireshark", "wireshark", "Wireshark", @"^Wireshark\b", "WiresharkFoundation.Wireshark"),
        new("git-scm", "git", "Git", @"^Git( version [\d.]+)?$", "Git.Git"),
        new("nodejs", "node.js", "Node.js", @"^Node\.js\b", "OpenJS.NodeJS.LTS"),
        new("microsoft", "visual_studio_code", "Visual Studio Code", @"^Microsoft Visual Studio Code\b", "Microsoft.VisualStudioCode"),
        new("microsoft", "powershell", "PowerShell 7", @"^PowerShell 7\b", "Microsoft.PowerShell"),
        new("teamviewer", "teamviewer", "TeamViewer", @"^TeamViewer\b", "TeamViewer.TeamViewer"),
        new("anydesk", "anydesk", "AnyDesk", @"^AnyDesk\b", "AnyDeskSoftwareGmbH.AnyDesk"),
        new("keepass", "keepass", "KeePass", @"^KeePass Password Safe 2\b", "DominikReichl.KeePass"),
        new("oracle", "vm_virtualbox", "Oracle VirtualBox", @"^Oracle (VM )?VirtualBox\b", "Oracle.VirtualBox"),
        new("docker", "desktop", "Docker Desktop", @"^Docker Desktop\b", "Docker.DockerDesktop"),
        new("apple", "itunes", "iTunes", @"^iTunes$", "Apple.iTunes"),
    ];

    private static readonly Dictionary<string, VulnProduct> ByKey =
        Products.ToDictionary(p => p.Key, StringComparer.OrdinalIgnoreCase);

    public static VulnProduct? Find(string key) => ByKey.GetValueOrDefault(key);

    /// <summary>The catalog product an installed app is, or null when DeviceHaven doesn't check it.</summary>
    public static VulnProduct? ForApp(string? name) =>
        string.IsNullOrWhiteSpace(name) ? null : Products.FirstOrDefault(p => p.Matches(name.Trim()));

    // ---------- Versions ----------

    /// <summary>
    /// Compares two version numbers part by part ("131.0.6778.86" vs "131.0.6778.85"), ignoring
    /// anything after the numbers ("6.2.11 (52130)"). Missing parts count as 0.
    /// Null when either has no number to compare.
    /// </summary>
    public static int? Compare(string? a, string? b)
    {
        var x = Parts(a);
        var y = Parts(b);
        if (x is null || y is null) return null;
        for (var i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            var p = i < x.Length ? x[i] : 0;
            var q = i < y.Length ? y[i] : 0;
            if (p != q) return p < q ? -1 : 1;
        }
        return 0;
    }

    private static long[]? Parts(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return null;
        var m = VersionPattern().Match(version);
        if (!m.Success) return null;
        return m.Value.Split('.', '_').Select(s => long.TryParse(s.Length > 15 ? s[..15] : s, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0).ToArray();
    }

    [GeneratedRegex(@"\d+(?:[._]\d+)*")]
    private static partial Regex VersionPattern();

    /// <summary>A range of affected versions from one NVD match: an exact version, or start and end bounds.</summary>
    public static bool InRange(string installed, string? exact, string? startIncl, string? startExcl, string? endIncl, string? endExcl)
    {
        if (exact is not null) return Compare(installed, exact) == 0;
        if (startIncl is not null && Compare(installed, startIncl) is not >= 0) return false;
        if (startExcl is not null && Compare(installed, startExcl) is not > 0) return false;
        if (endIncl is not null && Compare(installed, endIncl) is not <= 0) return false;
        if (endExcl is not null && Compare(installed, endExcl) is not < 0) return false;
        // A match with no bounds at all means every version: too broad to trust for one app.
        return startIncl is not null || startExcl is not null || endIncl is not null || endExcl is not null;
    }

    // ---------- CPE names ----------

    /// <summary>Splits "cpe:2.3:a:vendor:product:version:..." on its unescaped colons.</summary>
    public static IReadOnlyList<string> CpeParts(string cpe)
    {
        var parts = new List<string>();
        var current = new System.Text.StringBuilder();
        for (var i = 0; i < cpe.Length; i++)
        {
            var ch = cpe[i];
            if (ch == '\\' && i + 1 < cpe.Length) { current.Append(ch).Append(cpe[++i]); continue; }
            if (ch == ':') { parts.Add(current.ToString()); current.Clear(); continue; }
            current.Append(ch);
        }
        parts.Add(current.ToString());
        return parts;
    }

    /// <summary>Removes CPE escapes, so "notepad\+\+" reads "notepad++".</summary>
    public static string Unescape(string value) => UnescapePattern().Replace(value, "$1");

    [GeneratedRegex(@"\\(.)")]
    private static partial Regex UnescapePattern();

    /// <summary>
    /// The CPE's target platform is one Windows PCs run: anything, not applicable, or Windows.
    /// Android, iPhone, macOS and Linux builds of the same app are left out.
    /// </summary>
    public static bool ForWindows(string targetSoftware) =>
        targetSoftware is "*" or "-" || targetSoftware.Contains("windows", StringComparison.OrdinalIgnoreCase);

    // ---------- Windows builds ----------

    /// <summary>
    /// Reads "26100.4946", "10.0.26100.4946" or what agents send, "24H2 (26100.4946)", into its build (26100)
    /// and revision (4946).
    /// </summary>
    public static (int Build, int Revision)? WindowsBuild(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        var open = text.IndexOf('(');
        if (open >= 0 && text.IndexOf(')', open) is var close and > 0) text = text[(open + 1)..close].Trim();
        var parts = text.Split('.');
        if (parts.Length == 4 && parts[0] == "10" && parts[1] == "0") parts = parts[2..];
        return parts.Length >= 2
            && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var build)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var revision)
            && build > 10_000
            ? (build, revision)
            : null;
    }

    /// <summary>A short severity word from a CVSS base score, the way NVD bands them.</summary>
    public static string SeverityOf(double? score, string? fallback = null) => score switch
    {
        >= 9.0 => "critical",
        >= 7.0 => "high",
        >= 4.0 => "medium",
        > 0 => "low",
        _ => fallback?.ToLowerInvariant() switch
        {
            "critical" => "critical",
            "important" or "high" => "high",
            "moderate" or "medium" => "medium",
            "low" => "low",
            _ => "unknown",
        },
    };

    public static int SeverityRank(string severity) => severity switch
    {
        "critical" => 4,
        "high" => 3,
        "medium" => 2,
        "low" => 1,
        _ => 0,
    };
}
