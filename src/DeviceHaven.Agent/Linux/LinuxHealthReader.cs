using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent.Linux;

/// <summary>
/// Drive health (SMART), ZFS pools, software RAID, failed services, and how the computer can be reached:
/// SSH sign-in, firewall and automatic updates. Reads only; anything it can't read is left out.
/// </summary>
public sealed partial class LinuxHealthReader(ILogger log)
{
    public LinuxHealth Read(bool container, string? driveNote)
    {
        var pools = new List<StoragePool>();
        var failed = new List<string>();
        try
        {
            if (!container)
            {
                if (LinuxFacts.Which("zpool") is { } zpool && Directory.Exists("/proc/spl/kstat/zfs"))
                    pools.AddRange(ParseZpool(LinuxFacts.Run(zpool, ["status"], 30_000).Output));
                pools.AddRange(ParseMdstat(LinuxFacts.ReadText("/proc/mdstat") ?? ""));
            }
            failed = FailedServices();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) { log.LogWarning(ex, "Couldn't read storage pools or services"); }

        var (sshOn, passwords, root) = Ssh();
        var (firewall, firewallOn) = Firewall();
        if (container && firewallOn != true) (firewall, firewallOn) = (null, null);   // its host's firewall is the one that counts
        return new LinuxHealth(LinuxPackageManager.Find(), sshOn, passwords, root, firewall, firewallOn, AutomaticUpdates(),
            failed.Count > 0 ? failed : null, pools.Count > 0 ? pools : null, driveNote);
    }

    // ---------- Drives ----------

    /// <summary>The computer's drives, with their own health report where smartmontools is installed.</summary>
    public (IReadOnlyList<PhysicalDrive> Drives, string? Note) Drives(bool virtualMachine)
    {
        if (LinuxFacts.Which("lsblk") is not { } lsblk) return ([], null);
        var list = ParseLsblk(LinuxFacts.Run(lsblk, ["-J", "-b", "-d", "-o", "NAME,MODEL,SIZE,ROTA,TRAN,TYPE"], 15_000).Output);
        if (virtualMachine) return ([], null);   // a virtual disk's health is its host's
        var smart = LinuxFacts.Which("smartctl");
        var drives = new List<PhysicalDrive>();
        foreach (var d in list.Take(32))
        {
            var report = smart is null ? null : ParseSmart(LinuxFacts.Run(smart, ["-j", "-H", "-A", "-i", "/dev/" + d.Device], 30_000).Output);
            drives.Add(d.Drive with
            {
                Health = report?.Health ?? "Unknown",
                WearPercent = report?.Wear,
                ReadErrors = report?.Errors,
            });
        }
        return (drives, drives.Count > 0 && smart is null ? "Install the smartmontools package on it to see whether its drives are failing." : null);
    }

    /// <summary><c>lsblk -J -b -d</c>: real drives only. Older versions write numbers and true/false as text.</summary>
    public static List<(string Device, PhysicalDrive Drive)> ParseLsblk(string json)
    {
        var list = new List<(string, PhysicalDrive)>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("blockdevices", out var devices)) return list;
            foreach (var d in devices.EnumerateArray())
            {
                string? T(string name) => d.TryGetProperty(name, out var v) ? v.ValueKind == JsonValueKind.Null ? null : v.ToString().Trim() : null;
                var name = T("name");
                if (name is null || T("type") != "disk" || !long.TryParse(T("size"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var size) || size == 0) continue;
                if (DeviceWithoutHealth().IsMatch(name)) continue;
                var spins = T("rota") is "1" or "True" or "true";
                var bus = T("tran")?.ToUpperInvariant() switch { "NVME" => "NVMe", { Length: > 0 } b => b, _ => null };
                list.Add((name, new PhysicalDrive($"{T("model") ?? "Drive"} ({name})", spins ? "HDD" : "SSD", bus, size, "Unknown", null, null)));
            }
        }
        catch (JsonException) { }
        return list;
    }

    [GeneratedRegex(@"^(zram|loop|ram|sr|fd|zd|nbd|rbd|dm-|md)\d|^mmcblk\d+boot")]
    private static partial Regex DeviceWithoutHealth();

    /// <summary>
    /// <c>smartctl -j -H -A -i</c>. Errors are the ones that mean lost data: NVMe media errors, or on SATA sectors that
    /// can't be read or are waiting to be replaced. Replaced sectors alone are a warning.
    /// </summary>
    public static (string Health, int? Wear, long? Errors)? ParseSmart(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            bool? passed = root.TryGetProperty("smart_status", out var status) && status.TryGetProperty("passed", out var p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False ? p.GetBoolean() : null;
            int? wear = null;
            long? errors = null;
            long replaced = 0;
            if (root.TryGetProperty("nvme_smart_health_information_log", out var nvme))
            {
                if (nvme.TryGetProperty("percentage_used", out var used) && used.TryGetInt32(out var u)) wear = Math.Min(u, 255);
                if (nvme.TryGetProperty("media_errors", out var media) && media.TryGetInt64(out var m)) errors = m;
            }
            if (root.TryGetProperty("ata_smart_attributes", out var ata) && ata.TryGetProperty("table", out var table))
                foreach (var a in table.EnumerateArray())
                {
                    if (!a.TryGetProperty("id", out var idValue) || !idValue.TryGetInt32(out var id)) continue;
                    long raw = a.TryGetProperty("raw", out var r) && r.TryGetProperty("value", out var v) && v.TryGetInt64(out var n) ? n : 0;
                    int? value = a.TryGetProperty("value", out var normal) && normal.TryGetInt32(out var nv) ? nv : null;
                    switch (id)
                    {
                        case 5: replaced = raw; break;
                        case 197 or 198: errors = Math.Max(errors ?? 0, raw); break;
                        // "Life left" on SSDs, counted down from 100: wear levelling, percent lifetime, media wearout.
                        case 177 or 202 or 231 or 233 when value is >= 0 and <= 100: wear = Math.Max(wear ?? 0, 100 - value.Value); break;
                    }
                }
            if (passed is null && wear is null && errors is null) return null;
            return (passed == false ? "Unhealthy" : replaced > 0 ? "Warning" : passed == true ? "Healthy" : "Unknown", wear, errors);
        }
        catch (JsonException) { return null; }
    }

    // ---------- ZFS and software RAID ----------

    /// <summary><c>zpool status</c>: "pool:", "state:", "status:" and "errors:" for each pool. A pool that's ONLINE can still have errors.</summary>
    public static List<StoragePool> ParseZpool(string text)
    {
        var list = new List<StoragePool>();
        foreach (var block in ZpoolStart().Split(text).Skip(1))
        {
            string? name = null, state = null, scan = null, errors = null, bad = null;
            foreach (var raw in ("pool:" + block).Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("pool:", StringComparison.Ordinal)) name = line[5..].Trim();
                else if (line.StartsWith("state:", StringComparison.Ordinal)) state = line[6..].Trim();
                else if (line.StartsWith("scan:", StringComparison.Ordinal)) scan = line[5..].Trim();
                else if (line.StartsWith("errors:", StringComparison.Ordinal)) errors = line[7..].Trim();
                else if (bad is null && state is not null)
                {
                    // NAME STATE READ WRITE CKSUM: the first member that isn't well.
                    var f = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    if (f.Length >= 5 && f[0] != name && f[0] != "NAME" && ZpoolState().IsMatch(f[1]) && (f[1] != "ONLINE" || f[2] != "0" || f[3] != "0" || f[4] != "0"))
                        bad = f[1] == "ONLINE" ? $"{f[0]} has errors (read {f[2]}, write {f[3]}, checksum {f[4]})" : $"{f[0]} is {f[1]}";
                }
            }
            if (string.IsNullOrEmpty(name) || state is null) continue;
            var lost = errors is not null && !errors.StartsWith("No known", StringComparison.Ordinal);
            var detail = string.Join(". ", new[] { bad, lost ? errors!.TrimEnd('.') : null, bad is null && !lost ? scan : null }.Where(x => !string.IsNullOrEmpty(x)));
            list.Add(new StoragePool(name, "ZFS", state, state == "ONLINE" && !lost && bad is null, detail.Length == 0 ? null : detail));
        }
        return list;
    }

    [GeneratedRegex(@"^\s*pool:", RegexOptions.Multiline)]
    private static partial Regex ZpoolStart();

    [GeneratedRegex("^(ONLINE|DEGRADED|FAULTED|OFFLINE|UNAVAIL|REMOVED)$")]
    private static partial Regex ZpoolState();

    /// <summary>/proc/mdstat: "md0 : active raid1 sdb1[1] sda1[0]", then "... [2/2] [UU]". An underscore is a missing drive.</summary>
    public static List<StoragePool> ParseMdstat(string text)
    {
        var list = new List<StoragePool>();
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (MdLine().Match(lines[i]) is not { Success: true } m) continue;
            var next = i + 1 < lines.Length ? lines[i + 1] : "";
            var after = i + 2 < lines.Length ? lines[i + 2] : "";
            var count = MdCount().Match(next);
            var missing = count.Success ? int.Parse(count.Groups[1].Value, CultureInfo.InvariantCulture) - int.Parse(count.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
            var broken = m.Groups["rest"].Value.Contains("(F)", StringComparison.Ordinal);
            var active = m.Groups["state"].Value == "active";
            var work = MdWork().Match(after);
            var detail = string.Join(". ", new[]
            {
                missing > 0 ? $"{missing} of {count.Groups[1].Value} drives missing" : null, broken ? "A drive has failed" : null,
                work.Success ? $"{(work.Groups[1].Value == "recovery" ? "Rebuilding" : "Checking")}, {work.Groups[2].Value}% done" : null,
            }.Where(x => x is not null));
            list.Add(new StoragePool(m.Groups["name"].Value, m.Groups["level"].Value.ToUpperInvariant().Replace("RAID", "RAID ", StringComparison.Ordinal), missing > 0 ? "degraded" : m.Groups["state"].Value,
                active && missing <= 0 && !broken, detail.Length == 0 ? null : detail));
        }
        return list;
    }

    [GeneratedRegex(@"^(?<name>md\S+) : (?<state>\w+)(?: \((?:auto-)?read-only\))? (?<level>raid\d+|linear)(?<rest>.*)$")]
    private static partial Regex MdLine();

    [GeneratedRegex(@"\[(\d+)/(\d+)\]")]
    private static partial Regex MdCount();

    // The percentage changes at every reading, so it's rounded down: otherwise the inventory would be sent every time.
    [GeneratedRegex(@"(recovery|resync|check|reshape)\s*=\s*(\d+)")]
    private static partial Regex MdWork();

    // ---------- Services ----------

    private static List<string> FailedServices()
    {
        if (LinuxFacts.Which("systemctl") is not { } systemctl || !Directory.Exists("/run/systemd/system")) return [];
        var (_, output, _) = LinuxFacts.Run(systemctl, ["list-units", "--type=service", "--state=failed", "--no-legend", "--no-pager", "--plain"], 15_000);
        return LinuxFacts.ParseListUnits(output).Where(u => u.Active == "failed").Select(u => u.Unit[..^8]).Order(StringComparer.Ordinal).Take(20).ToList();
    }

    // ---------- SSH, firewall, automatic updates ----------

    private static (bool? On, bool? Passwords, string? Root) Ssh()
    {
        if (LinuxFacts.Which("sshd") is not { } sshd) return (false, null, null);
        var on = System.Diagnostics.Process.GetProcessesByName("sshd").Length > 0
            || (LinuxFacts.Which("systemctl") is { } s && Directory.Exists("/run/systemd/system") && LinuxFacts.Run(s, ["is-active", "ssh.socket"], 10_000).Output.Trim() == "active");
        if (!on) return (false, null, null);
        var (code, output, _) = LinuxFacts.Run(sshd, ["-T"], 10_000);
        if (code != 0) return (true, null, null);
        var (passwords, root) = ParseSshd(output);
        return (true, passwords, root);
    }

    /// <summary><c>sshd -T</c>: the settings in force, one on each line, whatever files they came from.</summary>
    public static (bool? Passwords, string? Root) ParseSshd(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in text.Split('\n'))
        {
            var parts = line.Trim().Split(' ', 2);
            if (parts.Length == 2) map.TryAdd(parts[0], parts[1].Trim());
        }
        if (!map.TryGetValue("passwordauthentication", out var password)) return (null, null);
        // PAM asks for the password itself under keyboard-interactive, so both have to be off.
        var keyboard = map.GetValueOrDefault("kbdinteractiveauthentication") ?? map.GetValueOrDefault("challengeresponseauthentication");
        var passwords = password == "yes" || (keyboard == "yes" && map.GetValueOrDefault("usepam") == "yes");
        return (passwords, map.GetValueOrDefault("permitrootlogin") switch { "yes" => passwords ? "yes" : "keys", "no" => "no", null => null, _ => "keys" });
    }

    private static (string? Name, bool? On) Firewall()
    {
        if (LinuxFacts.ReadText("/etc/ufw/ufw.conf") is { } ufw && UfwOn().IsMatch(ufw)) return ("ufw", true);
        if (LinuxFacts.Which("firewall-cmd") is { } fw && LinuxFacts.Run(fw, ["--state"], 10_000).Output.Trim() == "running") return ("firewalld", true);
        if (LinuxFacts.Which("pve-firewall") is { } pve && LinuxFacts.Run(pve, ["status"], 15_000) is { Code: 0 } status)
            return ("Proxmox firewall", status.Output.Contains("enabled/running", StringComparison.Ordinal));
        if (LinuxFacts.Which("nft") is { } nft && LinuxFacts.Run(nft, ["list", "ruleset"], 10_000) is { Code: 0 } rules)
            return ("nftables", DropsInput(rules.Output));
        if (LinuxFacts.Which("iptables") is { } ipt && LinuxFacts.Run(ipt, ["-S", "INPUT"], 10_000) is { Code: 0 } input)
            return ("iptables", InputRules(input.Output));
        return (null, null);
    }

    [GeneratedRegex(@"^\s*ENABLED\s*=\s*yes", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex UfwOn();

    /// <summary>nftables refuses incoming traffic when an input chain drops by default or has a drop or reject rule. Docker's own forwarding rules don't count.</summary>
    public static bool DropsInput(string ruleset)
    {
        var input = false;
        foreach (var raw in ruleset.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("chain ", StringComparison.Ordinal)) { input = false; continue; }
            if (line.Contains("hook input", StringComparison.Ordinal)) input = true;
            if (input && (line.Contains("policy drop", StringComparison.Ordinal) || LineDrops().IsMatch(line))) return true;
            if (line == "}") input = false;
        }
        return false;
    }

    [GeneratedRegex(@"(^|\s)(drop|reject)(\s|$)")]
    private static partial Regex LineDrops();

    /// <summary><c>iptables -S INPUT</c>: "-P INPUT DROP", or rules that drop or reject.</summary>
    public static bool InputRules(string text) =>
        text.Split('\n').Any(l => l.Trim() == "-P INPUT DROP" || (l.StartsWith("-A INPUT", StringComparison.Ordinal) && (l.Contains("-j DROP", StringComparison.Ordinal) || l.Contains("-j REJECT", StringComparison.Ordinal))));

    /// <summary>Whether the distribution installs security updates by itself (unattended-upgrades or dnf-automatic). Null where there's no such tool.</summary>
    private static bool? AutomaticUpdates()
    {
        if (LinuxFacts.Which("apt-config") is { } apt)
            return LinuxFacts.Which("unattended-upgrade") is not null
                && AptOn().IsMatch(LinuxFacts.Run(apt, ["dump", "APT::Periodic::Unattended-Upgrade"], 10_000).Output);
        if (LinuxFacts.Which("dnf") is not null && LinuxFacts.Which("systemctl") is { } systemctl)
            return new[] { "dnf-automatic.timer", "dnf-automatic-install.timer", "dnf5-automatic.timer" }
                .Any(t => LinuxFacts.Run(systemctl, ["is-enabled", t], 10_000).Output.Trim() == "enabled");
        return null;
    }

    [GeneratedRegex("Unattended-Upgrade \"([1-9]\\d*|always)\"")]
    private static partial Regex AptOn();
}
