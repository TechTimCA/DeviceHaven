using System.Text.RegularExpressions;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent.Linux;

/// <summary>Reading what apt, dnf, zypper and apk print. Pure functions of the text, tested with samples.</summary>
public static partial class LinuxPackages
{
    /// <summary>
    /// <c>apt-get -s dist-upgrade</c>: "Inst name [current] (new repository, repository [arch])". Lines without a
    /// [current] version are new packages the updates bring with them, so they aren't updates of their own.
    /// </summary>
    public static List<PackageUpdate> ParseApt(string text)
    {
        var list = new List<PackageUpdate>();
        foreach (var line in text.Split('\n'))
        {
            if (AptInst().Match(line) is not { Success: true } m) continue;
            var sources = m.Groups["from"].Value;
            var security = sources.Contains("-security", StringComparison.OrdinalIgnoreCase);
            var name = m.Groups["name"].Value;
            var first = sources.Split(',').Select(s => s.Trim()).FirstOrDefault(s => !security || s.Contains("ecurity", StringComparison.Ordinal)) ?? sources;
            list.Add(new PackageUpdate(name, m.Groups["old"].Value, m.Groups["new"].Value, security, first.Trim(), NeedsRestart(name)));
        }
        return list;
    }

    [GeneratedRegex(@"^Inst (?<name>\S+) \[(?<old>[^\]]+)\] \((?<new>\S+) (?<from>.*?)(?: \[[^\]]*\])?\)")]
    private static partial Regex AptInst();

    /// <summary>
    /// <c>dnf check-update</c>: "name.arch  version  repository", until "Obsoleting Packages". yum wraps long names onto
    /// their own line. <paramref name="advisories"/> is the list of security notices, one package version on each line.
    /// </summary>
    public static List<PackageUpdate> ParseDnf(string text, string advisories, IReadOnlyDictionary<string, string> installed)
    {
        var fixes = advisories.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var list = new List<PackageUpdate>();
        var parts = new List<string>();
        foreach (var raw in text.Split('\n'))
        {
            if (raw.StartsWith("Obsoleting", StringComparison.OrdinalIgnoreCase)) break;
            var words = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0) { parts.Clear(); continue; }
            if (!char.IsWhiteSpace(raw[0])) parts.Clear();   // a new package; indented lines carry on from the one before
            parts.AddRange(words);
            if (parts.Count != 3) continue;
            var dot = parts[0].LastIndexOf('.');
            if (dot <= 0 || !parts[1].Any(char.IsAsciiDigit) || !parts[1].Contains('-', StringComparison.Ordinal)) continue;
            var (name, arch, version) = (parts[0][..dot], parts[0][(dot + 1)..], parts[1]);
            var colon = version.IndexOf(':', StringComparison.Ordinal);   // the epoch: "1:3.0.7-1" is written "openssl-1:3.0.7-1" or without it
            var bare = version[(colon + 1)..];
            var security = fixes.Contains($"{name}-{version}.{arch}") || fixes.Contains($"{name}-{bare}.{arch}");
            if (list.All(p => p.Name != name))
                list.Add(new PackageUpdate(name, installed.GetValueOrDefault(name), version, security, parts[2], NeedsRestart(name)));
        }
        return list;
    }

    /// <summary><c>rpm -qa --qf '%{NAME}\t%{EPOCHNUM}:%{VERSION}-%{RELEASE}\n'</c>. A kernel is there several times: the last one counts.</summary>
    public static Dictionary<string, string> ParseRpm(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n'))
        {
            var tab = line.IndexOf('\t', StringComparison.Ordinal);
            if (tab <= 0) continue;
            var version = line[(tab + 1)..].Trim();
            map[line[..tab]] = version.StartsWith("0:", StringComparison.Ordinal) ? version[2..] : version;
        }
        return map;
    }

    /// <summary>
    /// <c>zypper list-updates</c>: a table, "v | repository | name | current | available | arch".
    /// <paramref name="patch"/> is what <c>zypper patch --category security --dry-run</c> would upgrade.
    /// </summary>
    public static List<PackageUpdate> ParseZypper(string text, string patch)
    {
        var fixes = ZypperUpgrades(patch);
        var list = new List<PackageUpdate>();
        foreach (var line in text.Split('\n'))
        {
            var f = line.Split('|').Select(x => x.Trim()).ToArray();
            if (f.Length < 6 || f[0] != "v" || f[2].Length == 0) continue;
            list.Add(new PackageUpdate(f[2], f[3], f[4], fixes.Contains(f[2]), f[1], NeedsRestart(f[2])));
        }
        return list.DistinctBy(p => p.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>The indented names under "The following 3 packages are going to be upgraded:".</summary>
    private static HashSet<string> ZypperUpgrades(string text)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var on = false;
        foreach (var line in text.Split('\n'))
        {
            if (line.StartsWith("The following", StringComparison.Ordinal)) { on = line.Contains("package", StringComparison.Ordinal) && line.Contains("upgraded", StringComparison.Ordinal); continue; }
            if (!line.StartsWith("  ", StringComparison.Ordinal)) { on = false; continue; }
            if (on) names.UnionWith(line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        }
        return names;
    }

    /// <summary><c>apk version -l '&lt;'</c>: "busybox-1.36.1-r5 &lt; 1.36.1-r7". Alpine doesn't mark security fixes.</summary>
    public static List<PackageUpdate> ParseApk(string text)
    {
        var list = new List<PackageUpdate>();
        foreach (var line in text.Split('\n'))
            if (ApkLine().Match(line) is { Success: true } m)
                list.Add(new PackageUpdate(m.Groups["name"].Value, m.Groups["old"].Value, m.Groups["new"].Value, false, "Alpine", NeedsRestart(m.Groups["name"].Value)));
        return list;
    }

    [GeneratedRegex(@"^(?<name>\S+?)-(?<old>\d[^\s-]*-r\d+)\s+<\s+(?<new>\S+)")]
    private static partial Regex ApkLine();

    /// <summary>A new kernel, C library, systemd or processor microcode is only used after a restart.</summary>
    public static bool NeedsRestart(string name) =>
        name.StartsWith("linux-image", StringComparison.Ordinal) || name.StartsWith("proxmox-kernel", StringComparison.Ordinal) || name.StartsWith("pve-kernel", StringComparison.Ordinal)
        || name is "kernel" or "kernel-core" or "kernel-default" or "linux-generic" or "linux-virtual" or "linux-lts" or "linux-virt" or "linux-rpi" or "raspberrypi-kernel"
            or "libc6" or "glibc" or "systemd" or "dbus" or "intel-microcode" or "amd64-microcode" or "microcode_ctl" or "ucode-intel";

    /// <summary>Package names the console can send. Anything else (an option, a path) is refused before a package manager sees it.</summary>
    public static bool IsName(string name) => name.Length is > 0 and <= 128 && PackageName().IsMatch(name);

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9+._:-]*$")]
    private static partial Regex PackageName();

    /// <summary>The last useful lines of a package manager's output, for the console.</summary>
    public static string Reason(string output, string error)
    {
        var lines = (error + "\n" + output).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("W:", StringComparison.Ordinal) && !l.StartsWith("WARNING", StringComparison.Ordinal)).ToList();
        var errors = lines.Where(l => l.StartsWith("E:", StringComparison.Ordinal) || l.StartsWith("Error", StringComparison.OrdinalIgnoreCase) || l.StartsWith("ERROR", StringComparison.Ordinal) || l.StartsWith("Problem", StringComparison.Ordinal)).Take(4).ToList();
        var text = string.Join(" ", errors.Count > 0 ? errors : lines.TakeLast(3)).Replace("E: ", "", StringComparison.Ordinal);
        return text.Length == 0 ? "The package manager gave no reason." : text.Length > 400 ? text[..400] + "…" : text;
    }

    /// <summary>Whether a failure is one package's doing (it would remove or break something), so the others are worth trying on their own.</summary>
    public static bool OnePackagesFault(string reason) =>
        reason.Contains("removed", StringComparison.OrdinalIgnoreCase) || reason.Contains("unmet dep", StringComparison.OrdinalIgnoreCase)
        || reason.Contains("held broken", StringComparison.OrdinalIgnoreCase) || reason.Contains("conflict", StringComparison.OrdinalIgnoreCase)
        || reason.Contains("nothing provides", StringComparison.OrdinalIgnoreCase) || reason.Contains("Problem", StringComparison.Ordinal);
}
