using System.Diagnostics;
using System.Globalization;
using System.Text;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent.Linux;

/// <summary>
/// Reading Linux's own files and tools. The parsers are pure functions of the text,
/// so they're tested on any operating system with samples from real machines.
/// </summary>
public static class LinuxFacts
{
    /// <summary>/etc/os-release: KEY=value lines, values optionally quoted.</summary>
    public static Dictionary<string, string> ParseOsRelease(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var eq = line.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0) continue;
            var value = line[(eq + 1)..].Trim();
            if (value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[^1] == value[0]) value = value[1..^1];
            map[line[..eq]] = value.Replace("\\\"", "\"", StringComparison.Ordinal);
        }
        return map;
    }

    /// <summary>A value from /proc/meminfo in bytes (the file gives kB).</summary>
    public static long? MemInfoBytes(string text, string key)
    {
        foreach (var line in text.Split('\n'))
        {
            if (!line.StartsWith(key + ":", StringComparison.Ordinal)) continue;
            var parts = line[(key.Length + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0 && long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var kb)) return kb * 1024;
        }
        return null;
    }

    /// <summary>The processor's name from /proc/cpuinfo: "model name" on Intel/AMD, "Model" or "Hardware" on ARM boards.</summary>
    public static string? CpuName(string text)
    {
        string? model = null, hardware = null, implementer = null;
        foreach (var line in text.Split('\n'))
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0) continue;
            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (value.Length == 0) continue;
            switch (key)
            {
                case "model name": return Squash(value);
                case "Model": model ??= value; break;
                case "Hardware": hardware ??= value; break;
                case "CPU implementer": implementer ??= value; break;
            }
        }
        return model ?? hardware ?? (implementer is null ? null : "ARM processor");
    }

    private static string Squash(string value) => string.Join(' ', value.Split(' ', StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Filesystems on real storage. Everything else in /proc/mounts (proc, cgroup, tmpfs, overlay...) is left out.</summary>
    private static readonly HashSet<string> RealFilesystems = new(StringComparer.Ordinal)
    {
        "ext2", "ext3", "ext4", "xfs", "btrfs", "zfs", "f2fs", "vfat", "exfat", "ntfs", "ntfs3", "fuseblk", "jfs", "reiserfs", "bcachefs",
    };

    /// <summary>Mount points of real filesystems in /proc/mounts, without repeats of the same device.</summary>
    public static List<string> RealMounts(string mounts)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>();
        foreach (var line in mounts.Split('\n'))
        {
            var f = line.Split(' ');
            if (f.Length < 3 || !RealFilesystems.Contains(f[2])) continue;
            var mount = Unescape(f[1]);
            if (mount.StartsWith("/boot/efi", StringComparison.Ordinal) || mount.StartsWith("/snap/", StringComparison.Ordinal)) continue;
            // ZFS datasets share their pool's space: one line for each pool is enough unless it's the root.
            var device = f[2] == "zfs" && mount != "/" ? "zfs:" + f[0].Split('/')[0] : f[0];
            if (!seen.Add(device) && mount != "/") continue;
            list.Add(mount);
        }
        // The root first, then the rest in order.
        return list.Distinct(StringComparer.Ordinal).OrderBy(m => m == "/" ? 0 : 1).ThenBy(m => m, StringComparer.Ordinal).ToList();
    }

    /// <summary>/proc/mounts writes spaces and tabs in paths as octal escapes.</summary>
    private static string Unescape(string path) =>
        path.Replace("\\040", " ", StringComparison.Ordinal).Replace("\\011", "\t", StringComparison.Ordinal).Replace("\\134", "\\", StringComparison.Ordinal);

    /// <summary>
    /// What kind of Linux computer this is, from what the system shows: a Proxmox host, a container,
    /// a virtual machine, a Raspberry Pi, a laptop, a desktop, or (otherwise) a server.
    /// </summary>
    public static string Kind(bool proxmox, string? container, string? sysVendor, string? productName, string? boardModel, string? chassisType, bool battery)
    {
        if (proxmox) return DeviceKinds.Proxmox;
        if (!string.IsNullOrEmpty(container)) return DeviceKinds.Container;
        if (boardModel?.Contains("Raspberry Pi", StringComparison.OrdinalIgnoreCase) == true) return DeviceKinds.RaspberryPi;
        if (IsVirtual(sysVendor, productName)) return DeviceKinds.VirtualMachine;
        if (int.TryParse(chassisType?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var chassis))
        {
            if (chassis is 8 or 9 or 10 or 14 or 30 or 31 or 32) return DeviceKinds.Laptop;
            if (chassis is 3 or 4 or 5 or 6 or 7 or 13 or 15 or 16 or 35 or 36) return DeviceKinds.Desktop;
        }
        if (battery) return DeviceKinds.Laptop;
        return DeviceKinds.Server;
    }

    /// <summary>Hypervisors' names for the "hardware" they show a guest.</summary>
    public static bool IsVirtual(string? vendor, string? product)
    {
        var text = $"{vendor} {product}";
        return text.Contains("QEMU", StringComparison.OrdinalIgnoreCase) || text.Contains("KVM", StringComparison.OrdinalIgnoreCase)
            || text.Contains("VMware", StringComparison.OrdinalIgnoreCase) || text.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Xen", StringComparison.OrdinalIgnoreCase) || text.Contains("Bochs", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Virtual Machine", StringComparison.OrdinalIgnoreCase) || text.Contains("Parallels", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Standard PC (", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The container system named in PID 1's environment (container=lxc), or by systemd in /run/systemd/container.</summary>
    public static string? ContainerFromEnviron(string environ)
    {
        foreach (var entry in environ.Split('\0'))
            if (entry.StartsWith("container=", StringComparison.Ordinal) && entry.Length > 10) return entry[10..];
        return null;
    }

    /// <summary>A friendly name for a container system.</summary>
    public static string ContainerName(string container) => container.ToLowerInvariant() switch
    {
        "lxc" or "lxc-libvirt" => "LXC container",
        "docker" => "Docker container",
        "podman" => "Podman container",
        "systemd-nspawn" => "systemd-nspawn container",
        "wsl" => "WSL",
        _ => $"{container} container",
    };

    /// <summary>The container system this runs in (lxc, docker...), or null on a computer or virtual machine of its own.</summary>
    public static string? Container()
    {
        if (ReadText("/run/systemd/container") is { Length: > 0 } systemd) return systemd;
        if (ReadText("/proc/1/environ") is { } environ && ContainerFromEnviron(environ) is { } c) return c;
        return File.Exists("/.dockerenv") ? "docker" : null;
    }

    public static bool IsContainer() => Container() is not null;

    // ---------- systemd ----------

    /// <summary>
    /// <c>systemctl list-units --type=service --all --no-legend --no-pager --plain</c>:
    /// UNIT LOAD ACTIVE SUB DESCRIPTION. Failed units can be marked with a leading "●".
    /// </summary>
    public static List<(string Unit, string Load, string Active, string Sub, string Description)> ParseListUnits(string text)
    {
        var list = new List<(string, string, string, string, string)>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimStart('●', '*', ' ', '\t').TrimEnd();
            var parts = line.Split((char[]?)null, 5, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4 || !parts[0].EndsWith(".service", StringComparison.Ordinal)) continue;
            list.Add((parts[0], parts[1], parts[2], parts[3], parts.Length > 4 ? parts[4].Trim() : ""));
        }
        return list;
    }

    /// <summary><c>systemctl list-unit-files --type=service --no-legend --no-pager</c>: UNIT STATE [PRESET].</summary>
    public static Dictionary<string, string> ParseUnitFiles(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in text.Split('\n'))
        {
            var parts = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && parts[0].EndsWith(".service", StringComparison.Ordinal)) map[parts[0]] = parts[1];
        }
        return map;
    }

    /// <summary>Services from systemd, in the console's words: Running, Stopped or Failed, and Automatic, Manual or Disabled.</summary>
    public static List<ServiceInfo> SystemdServices(string listUnits, string unitFiles)
    {
        var files = ParseUnitFiles(unitFiles);
        var list = new List<ServiceInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (unit, load, active, sub, description) in ParseListUnits(listUnits))
        {
            if (load == "not-found" || unit.Contains("@.", StringComparison.Ordinal)) continue;
            seen.Add(unit);
            var status = active switch
            {
                "active" => sub == "exited" ? "Done" : "Running",
                "failed" => "Failed",
                "activating" or "reloading" => "Starting",
                "deactivating" => "Stopping",
                _ => "Stopped",
            };
            list.Add(new ServiceInfo(ShortName(unit), description.Length > 0 ? description : ShortName(unit), status, StartType(files.GetValueOrDefault(unit), load)));
        }
        // Installed but not loaded (usually disabled): systemd doesn't list them as units.
        foreach (var (unit, state) in files)
        {
            if (seen.Contains(unit) || unit.Contains("@.", StringComparison.Ordinal) || state is "alias" or "generated" or "transient") continue;
            list.Add(new ServiceInfo(ShortName(unit), ShortName(unit), "Stopped", StartType(state, null)));
        }
        return list.OrderBy(s => s.Status == "Failed" ? 0 : 1).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string ShortName(string unit) => unit.EndsWith(".service", StringComparison.Ordinal) ? unit[..^8] : unit;

    private static string StartType(string? fileState, string? load) => (fileState, load) switch
    {
        ("enabled" or "enabled-runtime" or "linked" or "linked-runtime", _) => "Automatic",
        ("masked" or "masked-runtime", _) or (_, "masked") => "Disabled",
        ("disabled", _) => "Manual",
        _ => "Manual",   // static and indirect units start when something needs them
    };

    // ---------- OpenRC (Alpine) ----------

    /// <summary><c>rc-status --all --nocolor</c>: "Runlevel: default" headings, then " sshd   [  started  ]" lines.</summary>
    public static List<ServiceInfo> OpenRcServices(string rcStatus)
    {
        var list = new Dictionary<string, ServiceInfo>(StringComparer.Ordinal);
        var runlevel = "";
        foreach (var raw in rcStatus.Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.StartsWith("Runlevel:", StringComparison.Ordinal)) { runlevel = line[9..].Trim(); continue; }
            if (line.StartsWith("Dynamic Runlevel:", StringComparison.Ordinal)) { runlevel = "dynamic"; continue; }
            var open = line.LastIndexOf('[');
            var close = line.LastIndexOf(']');
            if (open <= 0 || close < open) continue;
            var name = line[..open].Trim();
            var state = line[(open + 1)..close].Trim();
            if (name.Length == 0 || name.Contains(' ', StringComparison.Ordinal)) continue;
            var status = state switch { "started" => "Running", "crashed" => "Failed", "starting" => "Starting", "stopping" => "Stopping", _ => "Stopped" };
            var start = runlevel is "" or "dynamic" or "hotplugged" or "manual" ? "Manual" : "Automatic";
            if (!list.TryGetValue(name, out var existing) || (existing.StartType == "Manual" && start == "Automatic"))
                list[name] = new ServiceInfo(name, name, status, start);
        }
        return list.Values.OrderBy(s => s.Status == "Failed" ? 0 : 1).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// <c>journalctl -o json</c>: one JSON object per line. MESSAGE can be a string, or an array of bytes
    /// when it isn't valid UTF-8.
    /// </summary>
    public static List<EventInfo> ParseJournal(string text, int max)
    {
        var list = new List<EventInfo>();
        foreach (var line in text.Split('\n'))
        {
            if (list.Count >= max) break;
            if (line.Length < 2 || line[0] != '{') continue;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(line);
                var root = doc.RootElement;
                var at = DateTimeOffset.UtcNow;
                if (Str(root, "__REALTIME_TIMESTAMP") is { } us && long.TryParse(us, NumberStyles.Integer, CultureInfo.InvariantCulture, out var micro))
                    at = DateTimeOffset.FromUnixTimeMilliseconds(micro / 1000);
                var priority = int.TryParse(Str(root, "PRIORITY"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : 6;
                var source = Str(root, "SYSLOG_IDENTIFIER") ?? Str(root, "_SYSTEMD_UNIT") ?? Str(root, "_COMM") ?? "";
                var message = Message(root);
                if (message.Length > 1000) message = message[..1000] + "…";
                list.Add(new EventInfo(at, Level(priority), source, priority, message.Trim()));
            }
            catch (System.Text.Json.JsonException) { }
        }
        return list;
    }

    private static string? Str(System.Text.Json.JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;

    private static string Message(System.Text.Json.JsonElement root)
    {
        if (!root.TryGetProperty("MESSAGE", out var m)) return "";
        if (m.ValueKind == System.Text.Json.JsonValueKind.String) return m.GetString() ?? "";
        if (m.ValueKind != System.Text.Json.JsonValueKind.Array) return "";
        var bytes = new List<byte>();
        foreach (var b in m.EnumerateArray()) if (b.TryGetByte(out var value)) bytes.Add(value);
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    /// <summary>syslog priorities in the console's words.</summary>
    public static string Level(int priority) => priority switch
    {
        <= 2 => "Critical",
        3 => "Error",
        4 => "Warning",
        5 or 6 => "Information",
        _ => "Verbose",
    };

    // ---------- Running tools ----------

    /// <summary>Runs a program (no shell) and returns its exit code and output. -1 if it isn't there or took too long.</summary>
    public static (int Code, string Output, string Error) Run(string file, IEnumerable<string> args, int timeoutMs = 30_000, Dictionary<string, string>? environment = null)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["LC_ALL"] = "C.UTF-8";
        psi.Environment["SYSTEMD_COLORS"] = "0";
        psi.Environment["SYSTEMD_PAGER"] = "";
        foreach (var (key, value) in environment ?? []) psi.Environment[key] = value;
        try
        {
            using var p = Process.Start(psi);
            if (p is null) return (-1, "", "");
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return (-1, "", "timed out");
            }
            p.WaitForExit();
            return (p.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
        }
        catch (System.ComponentModel.Win32Exception ex) { return (-1, "", ex.Message); }
    }

    /// <summary>The full path of a program on the usual PATH, or null.</summary>
    public static string? Which(string name)
    {
        foreach (var dir in new[] { "/usr/local/sbin", "/usr/local/bin", "/usr/sbin", "/usr/bin", "/sbin", "/bin" })
        {
            var path = Path.Combine(dir, name);
            if (File.Exists(path)) return path;
        }
        return null;
    }

    /// <summary>A small file's text, trimmed, or null if it can't be read. /proc and /sys files report a size of 0, so read them whole.</summary>
    public static string? ReadText(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path).Trim('\0', ' ', '\n', '\r', '\t') : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>User names by uid, from /etc/passwd.</summary>
    public static Dictionary<int, string> Users(string passwd)
    {
        var map = new Dictionary<int, string>();
        foreach (var line in passwd.Split('\n'))
        {
            var f = line.Split(':');
            if (f.Length >= 3 && int.TryParse(f[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var uid)) map.TryAdd(uid, f[0]);
        }
        return map;
    }

    /// <summary>The real uid in /proc/{pid}/status ("Uid:\treal\teffective\t...").</summary>
    public static int? StatusUid(string status)
    {
        foreach (var line in status.Split('\n'))
        {
            if (!line.StartsWith("Uid:", StringComparison.Ordinal)) continue;
            var parts = line[4..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var uid)) return uid;
        }
        return null;
    }

    /// <summary>
    /// A process's short name. .NET reads argv[0] when the kernel's 15-letter name is cut short, and some programs
    /// (Chrome, Postgres) write their whole command line there: keep the program's file name only.
    /// </summary>
    public static string ProcessName(string name)
    {
        var first = name.Trim().Split(' ', 2)[0];
        var slash = first.LastIndexOf('/');
        if (slash >= 0 && slash < first.Length - 1) first = first[(slash + 1)..];
        if (first.EndsWith(':')) first = first[..^1];
        return first.Length > 64 ? first[..64] : first.Length == 0 ? name : first;
    }
}
