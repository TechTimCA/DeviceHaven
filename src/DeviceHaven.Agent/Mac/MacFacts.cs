using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeviceHaven.Agent.Linux;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent.Mac;

/// <summary>Reads what macOS's own tools print. Text in, facts out, so the tests run on any system.</summary>
public static partial class MacFacts
{
    /// <summary>"macOS Sequoia 15.2": the version with Apple's name for it, where that's known.</summary>
    public static string OsName(string? productVersion)
    {
        var version = productVersion?.Trim();
        if (string.IsNullOrEmpty(version)) return "macOS";
        var name = version.Split('.')[0] switch { "14" => "Sonoma ", "15" => "Sequoia ", "26" => "Tahoe ", _ => "" };
        return $"macOS {name}{version}";
    }

    public sealed record Hardware(string? Name, string? Model, string? Chip, string? Serial);

    /// <summary><c>system_profiler -json SPHardwareDataType SPNVMeDataType</c>.</summary>
    public static (Hardware Hardware, List<PhysicalDrive> Drives) ParseHardware(string json)
    {
        var hardware = new Hardware(null, null, null, null);
        var drives = new List<PhysicalDrive>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            foreach (var h in Items(doc.RootElement, "SPHardwareDataType"))
            {
                hardware = new Hardware(Text(h, "machine_name"), Text(h, "machine_model"), Text(h, "chip_type") ?? Text(h, "cpu_type"), Text(h, "serial_number"));
                break;
            }
            foreach (var controller in Items(doc.RootElement, "SPNVMeDataType"))
            {
                foreach (var d in Items(controller, "_items"))
                {
                    var size = d.TryGetProperty("size_in_bytes", out var s) && s.TryGetInt64(out var bytes) ? bytes : 0;
                    var smart = Text(d, "smart_status");
                    drives.Add(new PhysicalDrive(Text(d, "device_model") ?? Text(d, "_name") ?? "SSD", "SSD", "NVMe", size,
                        smart is null ? "Unknown" : smart.StartsWith("Verified", StringComparison.OrdinalIgnoreCase) ? "Healthy"
                            : smart.StartsWith("Fail", StringComparison.OrdinalIgnoreCase) ? "Unhealthy" : "Unknown", null, null));
                }
            }
        }
        catch (JsonException) { }
        return (hardware, drives);
    }

    /// <summary>
    /// <c>system_profiler -json SPApplicationsDataType</c>: the apps people see, in the Applications folders. macOS's own
    /// helpers in /System and apps inside other apps are left out.
    /// </summary>
    /// <summary>macOS's version from its own tool: .NET can say 16 for macOS 26. It only changes with a restart.</summary>
    public static string SystemVersion => _systemVersion ??= Linux.LinuxFacts.Run("/usr/bin/sw_vers", ["-productVersion"], 10_000).Output.Trim();
    private static string? _systemVersion;

    public static List<InstalledApp> ParseApps(string json)
    {
        var list = new List<InstalledApp>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            foreach (var a in Items(doc.RootElement, "SPApplicationsDataType"))
            {
                if (Text(a, "_name") is not { } name || Text(a, "path") is not { } path || !AppPath().IsMatch(path)) continue;
                var signer = a.TryGetProperty("signed_by", out var by) && by.ValueKind == JsonValueKind.Array && by.GetArrayLength() > 0 && by[0].ValueKind == JsonValueKind.String ? by[0].GetString() : null;
                var publisher = signer is not null && Signer().Match(signer) is { Success: true } m ? m.Groups[1].Value.Trim()
                    : Text(a, "obtained_from") switch { "apple" => "Apple", "mac_app_store" => "App Store", _ => null };
                // Named as in the Applications folder. macOS's own list makes "zoom" of zoom.us.app.
                var file = path[(path.LastIndexOf('/') + 1)..];
                list.Add(new InstalledApp(file.EndsWith(".app", StringComparison.OrdinalIgnoreCase) ? file[..^4] : name, Text(a, "version"), publisher));
            }
        }
        catch (JsonException) { }
        return list.Distinct().OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).Take(2000).ToList();
    }

    [GeneratedRegex(@"^(/Applications|/Users/[^/]+/Applications)/(?:(?!\.app/).)+$")]
    private static partial Regex AppPath();

    [GeneratedRegex(@"^Developer ID Application: (.+?)(?: \([A-Z0-9]{10}\))?$")]
    private static partial Regex Signer();

    public static string Kind(string? machineName, string? model) =>
        (model ?? "").StartsWith("VirtualMac", StringComparison.OrdinalIgnoreCase) || (machineName ?? "").Contains("Virtual", StringComparison.OrdinalIgnoreCase) ? DeviceKinds.VirtualMachine
        : (machineName ?? model ?? "").StartsWith("MacBook", StringComparison.OrdinalIgnoreCase) ? DeviceKinds.Laptop : DeviceKinds.Desktop;

    /// <summary>
    /// The battery, from <c>ioreg -rn AppleSmartBattery</c>. macOS counts in mAh; the 11.4 V every MacBook battery is
    /// rated at (give or take 1%) turns that into the mWh the console shows. The health figure doesn't depend on it.
    /// </summary>
    public static BatteryInfo? ParseBattery(string ioreg)
    {
        long? Number(string key) => Regex.Match(ioreg, $"^[\\s|]*\"{key}\" = (\\d+)\\s*$", RegexOptions.Multiline) is { Success: true } m
            && long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
        var design = Number("DesignCapacity");
        var full = Number("NominalChargeCapacity") ?? Number("AppleRawMaxCapacity");
        if (design is null or 0 || full is null) return null;
        return new BatteryInfo("Internal battery", Mwh(design.Value), Mwh(full.Value), (int?)Number("CycleCount"));
        static long Mwh(long mah) => (long)Math.Round(mah * 11.4);
    }

    /// <summary>Other volumes from <c>mount</c>: drives on this Mac, not network shares, disk images or macOS's hidden ones.</summary>
    public static List<string> ExtraVolumes(string mount)
    {
        var list = new List<string>();
        foreach (var line in mount.Split('\n'))
        {
            if (MountLine().Match(line) is not { Success: true } m) continue;
            var flags = m.Groups[2].Value.Split(',', StringSplitOptions.TrimEntries);
            if (!flags.Contains("local") || flags.Contains("read-only") || flags.Contains("nobrowse")) continue;
            if (CryptexName().IsMatch(m.Groups[1].Value)) continue;   // parts of macOS that update on their own
            list.Add(m.Groups[1].Value);
        }
        return list;
    }

    [GeneratedRegex(@"_Cryptex(?: \d+)?$", RegexOptions.IgnoreCase)]
    private static partial Regex CryptexName();

    /// <summary>Each message once, the newest time: macOS repeats itself a lot. Newest first.</summary>
    public static List<EventInfo> WithoutRepeats(IEnumerable<EventInfo> events) =>
        events.OrderByDescending(e => e.At).DistinctBy(e => (e.Source, e.Message)).ToList();

    [GeneratedRegex(@"^/dev/\S+ on (/Volumes/.+) \(([^()]*)\)\s*$")]
    private static partial Regex MountLine();

    /// <summary>What people call each network adapter ("Wi-Fi" for en0), from <c>networksetup -listallhardwareports</c>.</summary>
    public static Dictionary<string, string> HardwarePorts(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        string? port = null;
        foreach (var line in text.Split('\n'))
        {
            if (line.StartsWith("Hardware Port:", StringComparison.Ordinal)) port = line[14..].Trim();
            else if (line.StartsWith("Device:", StringComparison.Ordinal) && port is not null) { map[line[7..].Trim()] = port; port = null; }
        }
        return map;
    }

    // ---------- Security ----------

    /// <summary><c>fdesetup status</c>. While it encrypts, the disk isn't protected yet: off, with a note.</summary>
    public static (bool? On, string? Note) FileVault(string text)
    {
        if (Regex.Match(text, @"Encryption in progress: Percent completed = (\d+)") is { Success: true } m) return (false, $"Encrypting, {m.Groups[1].Value}% done");
        if (text.Contains("Decryption in progress", StringComparison.OrdinalIgnoreCase)) return (false, "Being turned off");
        if (text.Contains("FileVault is On", StringComparison.OrdinalIgnoreCase)) return (true, null);
        if (text.Contains("FileVault is Off", StringComparison.OrdinalIgnoreCase))
            return (false, text.Contains("will be enabled", StringComparison.OrdinalIgnoreCase) ? "Turns on after the next restart" : null);
        return (null, null);
    }

    /// <summary><c>socketfilterfw --getglobalstate</c>.</summary>
    public static bool? Firewall(string text) =>
        text.Contains("disabled", StringComparison.OrdinalIgnoreCase) ? false : text.Contains("enabled", StringComparison.OrdinalIgnoreCase) || text.Contains("blocking all", StringComparison.OrdinalIgnoreCase) ? true : null;

    /// <summary><c>spctl --status</c>.</summary>
    public static bool? Gatekeeper(string text) =>
        text.Contains("assessments enabled", StringComparison.Ordinal) ? true : text.Contains("assessments disabled", StringComparison.Ordinal) ? false : null;

    /// <summary><c>csrutil status</c>. A custom configuration has parts switched off, so it counts as off.</summary>
    public static bool? Sip(string text) =>
        text.Contains("status: enabled", StringComparison.OrdinalIgnoreCase) && !text.Contains("Custom Configuration", StringComparison.OrdinalIgnoreCase) ? true
        : text.Contains("status: disabled", StringComparison.OrdinalIgnoreCase) || text.Contains("Custom Configuration", StringComparison.OrdinalIgnoreCase) ? false : null;

    /// <summary><c>dscl . -read /Groups/admin GroupMembership</c>, without root and service accounts.</summary>
    public static List<string> Admins(string text) =>
        text.Replace("GroupMembership:", "", StringComparison.Ordinal).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(n => n != "root" && !n.StartsWith('_')).Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase).Take(50).ToList();

    /// <summary>When the Mac started, from <c>sysctl -n kern.boottime</c>. (.NET's own clock stops while a Mac sleeps.)</summary>
    public static DateTimeOffset? BootTime(string text) =>
        Regex.Match(text, @"\bsec = (\d+)") is { Success: true } m && long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var sec) && sec > 0
            ? DateTimeOffset.FromUnixTimeSeconds(sec) : null;

    // ---------- Processes and services ----------

    /// <summary><c>ps -axo pid,user,rss,time,lstart,comm</c> in the C locale.</summary>
    public static List<ProcessInfo> ParseProcesses(string text)
    {
        var list = new List<ProcessInfo>();
        foreach (var line in text.Split('\n'))
        {
            if (PsLine().Match(line) is not { Success: true } m) continue;
            DateTimeOffset? started = DateTime.TryParseExact(Regex.Replace(m.Groups[5].Value, " +", " "), "ddd MMM d HH:mm:ss yyyy", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var at) ? at : null;
            list.Add(new ProcessInfo(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), ProgramName(m.Groups[6].Value),
                Math.Round(CpuSeconds(m.Groups[4].Value), 1), long.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) * 1024, m.Groups[2].Value, started));
        }
        return list.OrderByDescending(p => p.MemoryBytes).ToList();
    }

    [GeneratedRegex(@"^\s*(\d+)\s+(\S+)\s+(\d+)\s+([\d:.]+)\s+(\w{3} \w{3} +\d+ \d\d:\d\d:\d\d \d{4})\s+(.+?)\s*$")]
    private static partial Regex PsLine();

    /// <summary>"/Applications/Safari.app/Contents/MacOS/Safari" is Safari. Names keep their spaces.</summary>
    public static string ProgramName(string command)
    {
        var name = command.Trim();
        var slash = name.LastIndexOf('/');
        if (slash >= 0 && slash < name.Length - 1) name = name[(slash + 1)..];
        return name.Length > 64 ? name[..64] : name;
    }

    /// <summary>"12:34.56" and "1:02:03.44".</summary>
    public static double CpuSeconds(string time)
    {
        double total = 0;
        foreach (var part in time.Split(':'))
        {
            if (!double.TryParse(part, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n)) return 0;
            total = total * 60 + n;
        }
        return total;
    }

    /// <summary>
    /// <c>launchctl list</c> as root, with what <c>launchctl print-disabled system</c> says. Other makers' services come
    /// first: macOS has hundreds of its own.
    /// </summary>
    public static List<ServiceInfo> ParseServices(string list, string disabled)
    {
        var off = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in Regex.Matches(disabled, "\"([^\"]+)\" => (\\w+)"))
            if (m.Groups[2].Value is "disabled" or "true") off.Add(m.Groups[1].Value);
        var services = new List<ServiceInfo>();
        foreach (var line in list.Split('\n'))
        {
            var f = line.TrimEnd('\r').Split('\t');
            if (f.Length != 3 || f[2] is "Label" or "" || f[2].StartsWith("application.", StringComparison.Ordinal) || f[2].StartsWith("0x", StringComparison.Ordinal)) continue;
            services.Add(new ServiceInfo(f[2], f[2], f[0] == "-" ? "Stopped" : "Running", off.Contains(f[2]) ? "Disabled" : "Enabled"));
        }
        return services.OrderBy(s => IsApples(s.Name)).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static bool IsApples(string label) => label.StartsWith("com.apple.", StringComparison.OrdinalIgnoreCase) || label == "com.openssh.sshd";

    // ---------- Logs ----------

    /// <summary>One line of <c>log show --style ndjson</c>, or null for lines that aren't messages.</summary>
    public static EventInfo? ParseLogLine(string line)
    {
        if (!line.StartsWith('{')) return null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var e = doc.RootElement;
            if (Text(e, "eventMessage") is not { Length: > 0 } message || When(Text(e, "timestamp")) is not { } at) return null;
            var level = Text(e, "messageType") switch { "Fault" => "Critical", "Error" => "Error", "Debug" => "Verbose", _ => "Information" };
            var source = ProgramName(Text(e, "processImagePath") ?? Text(e, "subsystem") ?? "macOS");
            var pid = e.TryGetProperty("processID", out var p) && p.TryGetInt64(out var id) ? id : 0;
            return new EventInfo(at, level, source, pid, message.Length > 1000 ? message[..1000] + "…" : message);
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The first line of a macOS crash report (.ips): which program crashed, or that the whole Mac did.</summary>
    public static EventInfo? ParseCrashReport(string firstLine, DateTimeOffset written)
    {
        if (!firstLine.StartsWith('{')) return null;
        try
        {
            using var doc = JsonDocument.Parse(firstLine);
            var e = doc.RootElement;
            var at = When(Text(e, "timestamp")) ?? written;
            var type = Text(e, "bug_type");
            if (type == "210") return new EventInfo(at, "Critical", "macOS", 210, "The Mac stopped with a kernel panic and restarted.");
            if (type is not ("309" or "109" or "385")) return null;   // only crashes: the folder also holds usage and analytics files
            var app = Text(e, "app_name") ?? Text(e, "name");
            return app is null ? null : new EventInfo(at, "Error", app, 309, $"{app}{(Text(e, "app_version") is { Length: > 0 } v ? $" {v}" : "")} crashed.");
        }
        catch (JsonException) { return null; }
    }

    /// <summary>"2026-12-22 10:00:00.123456-0800" and "2026-12-22 10:00:00.00 -0800".</summary>
    private static DateTimeOffset? When(string? text)
    {
        if (text is null || Regex.Match(text, @"^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)(?:\.\d+)? ?([+-]\d\d):?(\d\d)$") is not { Success: true } m) return null;
        return DateTimeOffset.TryParseExact($"{m.Groups[1].Value} {m.Groups[2].Value}:{m.Groups[3].Value}", "yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null;
    }

    // ---------- Who's there ----------

    /// <summary>The person at the Mac's own screen from <c>stat -f "%u %Su" /dev/console</c>, or null at the sign-in window.</summary>
    public static (int Uid, string Name)? ParseConsoleUser(string text)
    {
        var f = text.Trim().Split(' ', 2);
        return f.Length == 2 && int.TryParse(f[0], NumberStyles.None, CultureInfo.InvariantCulture, out var uid) && uid >= 500 && !f[1].StartsWith('_') ? (uid, f[1]) : null;
    }

    public static (int Uid, string Name)? ConsoleUser() =>
        LinuxFacts.Run("/usr/bin/stat", ["-f", "%u %Su", "/dev/console"], 5_000) is { Code: 0 } r ? ParseConsoleUser(r.Output) : null;

    private static IEnumerable<JsonElement> Items(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object) : [];

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString()?.Trim() is { Length: > 0 } s ? s : null;
}
