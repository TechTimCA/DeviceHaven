using System.Globalization;
using System.Text.RegularExpressions;
using DeviceHaven.Agent.Linux;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent.Mac;

/// <summary>
/// macOS updates, with Apple's own softwareupdate. Ones without a restart (Safari, security data, the command line
/// tools) install quietly. On Apple silicon the rest need the password of somebody who uses the Mac, which an agent
/// never has: DeviceHaven downloads them and asks the person at the Mac to press Update.
/// </summary>
public static partial class MacSoftwareUpdate
{
    private const string Tool = "/usr/sbin/softwareupdate";
    private const string Settings = "/Library/Preferences/com.apple.SoftwareUpdate";
    private static readonly string[] Switches = ["AutomaticCheckEnabled", "AutomaticDownload", "ConfigDataInstall", "CriticalUpdateInstall", "AutomaticallyInstallMacOSUpdates"];

    /// <summary>
    /// <c>softwareupdate --list</c>: "* Label: Safari18.5" and, on the next line, "Title: Safari, Version: 18.5, Size:
    /// 172521KiB, Recommended: YES, Action: restart,".
    /// </summary>
    public static List<MacUpdate> Parse(string text, string? macOS)
    {
        _ = int.TryParse((macOS ?? "").Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var current);
        var list = new List<MacUpdate>();
        string? label = null;
        foreach (var line in text.Split('\n'))
        {
            if (LabelLine().Match(line) is { Success: true } l) { label = l.Groups[1].Value.Trim(); continue; }
            if (label is null || Details().Match(line) is not { Success: true } d) continue;
            if (IsLabel(label))
            {
                var (title, version) = (d.Groups["title"].Value.Trim(), d.Groups["version"].Value.Trim());
                long? size = long.TryParse(d.Groups["size"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var kib) ? kib * 1024 : null;
                var upgrade = title.StartsWith("macOS ", StringComparison.Ordinal) && current > 0
                    && int.TryParse(version.Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var next) && next > current;
                list.Add(new MacUpdate(label, title, version, size, line.Contains("Action: restart", StringComparison.OrdinalIgnoreCase) || title.StartsWith("macOS ", StringComparison.Ordinal), upgrade));
            }
            label = null;
        }
        return list.DistinctBy(u => u.Label, StringComparer.Ordinal).ToList();
    }

    [GeneratedRegex(@"^\s*\*\s+(?:Label:\s*)?(.+?)\s*$")]
    private static partial Regex LabelLine();

    [GeneratedRegex(@"^\s+Title:\s*(?<title>.+?),\s*Version:\s*(?<version>[^,]*),\s*Size:\s*(?<size>\d+)\s*Ki?B")]
    private static partial Regex Details();

    /// <summary>A label the console can send back. Nothing that softwareupdate would read as an option.</summary>
    public static bool IsLabel(string label) => label.Length is > 0 and <= 128 && label[0] != '-' && label.All(c => !char.IsControl(c));

    public static List<MacUpdate> List(string? macOS)
    {
        var (code, output, error) = LinuxFacts.Run(Tool, ["--list"], 600_000);
        var found = Parse(output, macOS);
        // Nothing found is only good news when it says so: without a connection it can end just as calmly.
        if (found.Count == 0 && (code != 0 || !(output + error).Contains("No new software", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException(error == "timed out" ? "Apple's update service didn't answer in time." : Last(error, output));
        return found;
    }

    public static List<ItemResult> Install(IReadOnlyList<string> labels, string? macOS, Func<MacUpdate, string> ask, ILogger log)
    {
        var waiting = List(macOS);
        var results = new List<ItemResult>();
        foreach (var label in labels)
        {
            if (waiting.FirstOrDefault(u => u.Label == label) is not { } update) { results.Add(new ItemResult(label, true, "Already installed, or replaced by a newer one")); continue; }
            log.LogInformation("Installing {Update}", update.Label);
            if (update.Restart)
            {
                // Best effort: if it isn't downloaded now, Software Update does it when the person presses Update.
                var (got, o, e) = LinuxFacts.Run(Tool, ["--download", update.Label, "--agree-to-license"], 3 * 3_600_000);
                var ready = got == 0 && !(o + e).Contains("rror", StringComparison.Ordinal);
                if (!ready) log.LogWarning("Couldn't download {Update} ahead of time: {Why}", update.Label, Last(e, o));
                results.Add(new ItemResult(label, false, $"{(ready ? "Downloaded. " : "")}{ask(update)}", Waiting: true));
                continue;
            }
            var (code, output, error) = LinuxFacts.Run(Tool, ["--install", update.Label, "--agree-to-license"], 3_600_000);
            results.Add(new ItemResult(label, code == 0, code == 0 ? "Installed" : Last(error, output)));
        }
        // softwareupdate can say it's fine and leave an update where it was: what it still lists wasn't installed.
        if (results.Any(r => r.Success && r.Message == "Installed"))
        {
            HashSet<string> left = [];
            try { left = List(macOS).Select(u => u.Label).ToHashSet(StringComparer.Ordinal); }
            catch (InvalidOperationException ex) { log.LogWarning(ex, "Couldn't check what's left after installing"); }
            results = results.Select(r => r.Success && r.Message == "Installed" && left.Contains(r.Key) ? r with { Success = false, Message = "macOS still lists it after installing it. It may need a restart first." } : r).ToList();
        }
        return results;
    }

    /// <summary>Turns on macOS's own automatic updates, the switches in System Settings. Only what's off is touched.</summary>
    public static void TurnOnAutomatic(ILogger log)
    {
        foreach (var name in Switches)
        {
            if (LinuxFacts.Run("/usr/bin/defaults", ["read", Settings, name], 10_000).Output.Trim() == "1") continue;
            var (code, _, error) = LinuxFacts.Run("/usr/bin/defaults", ["write", Settings, name, "-bool", "true"], 10_000);
            if (code == 0) log.LogInformation("Turned on {Name} in Software Update", name);
            else log.LogWarning("Couldn't turn on {Name}: {Error}", name, error.Trim());
        }
    }

    private static string Last(string error, string output)
    {
        var lines = (error + "\n" + output).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("Software Update Tool", StringComparison.Ordinal) && !l.StartsWith("Finding available", StringComparison.Ordinal)).ToList();
        var text = string.Join(" ", lines.TakeLast(3));
        return text.Length == 0 ? "softwareupdate gave no reason." : text.Length > 400 ? text[..400] + "…" : text;
    }
}
