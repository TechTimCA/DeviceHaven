using DeviceHaven.Agent.Inventory;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent.Linux;

/// <summary>
/// What a Linux computer is, from /etc/os-release, /proc and /sys: the distribution, kernel, hardware
/// (or the hypervisor or container it runs in), memory, disks and network. Nothing to install.
/// </summary>
public sealed class LinuxInventoryCollector(ILogger<LinuxInventoryCollector> log) : IInventoryCollector
{
    public InventorySnapshot Collect()
    {
        var os = LinuxFacts.ParseOsRelease(LinuxFacts.ReadText("/etc/os-release") ?? LinuxFacts.ReadText("/usr/lib/os-release") ?? "");
        var kernel = LinuxFacts.ReadText("/proc/sys/kernel/osrelease");
        var osName = os.GetValueOrDefault("PRETTY_NAME") ?? os.GetValueOrDefault("NAME") ?? "Linux";
        var osVersion = os.GetValueOrDefault("VERSION_ID") ?? kernel ?? "";

        var vendor = Clean(LinuxFacts.ReadText("/sys/class/dmi/id/sys_vendor"));
        var product = Clean(LinuxFacts.ReadText("/sys/class/dmi/id/product_name"));
        var serial = Clean(LinuxFacts.ReadText("/sys/class/dmi/id/product_serial"));
        var board = LinuxFacts.ReadText("/proc/device-tree/model") ?? LinuxFacts.ReadText("/sys/firmware/devicetree/base/model");
        var container = Container();
        var proxmox = Directory.Exists("/etc/pve") || File.Exists("/usr/bin/pveversion");
        var battery = HasBattery();
        var kind = LinuxFacts.Kind(proxmox, container, vendor, product, board, LinuxFacts.ReadText("/sys/class/dmi/id/chassis_type"), battery);

        string? manufacturer = vendor, model = product;
        if (container is not null)
        {
            // A container sees its host's hardware facts, if any: describe the container instead.
            manufacturer = null;
            model = LinuxFacts.ContainerName(container);
            serial = null;
        }
        else if (board is not null && (vendor is null || product is null))
        {
            manufacturer = board.StartsWith("Raspberry Pi", StringComparison.OrdinalIgnoreCase) ? "Raspberry Pi" : manufacturer;
            model = board;
            serial ??= Clean(LinuxFacts.ReadText("/proc/device-tree/serial-number"));
        }

        var cpu = LinuxFacts.CpuName(LinuxFacts.ReadText("/proc/cpuinfo") ?? "");
        var memory = LinuxFacts.MemInfoBytes(LinuxFacts.ReadText("/proc/meminfo") ?? "", "MemTotal") ?? GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;

        return new InventorySnapshot(
            Hostname: Environment.MachineName,
            OsName: osName,
            OsVersion: osVersion,
            OsBuild: kernel,
            Manufacturer: manufacturer,
            Model: model,
            SerialNumber: serial,
            CpuName: cpu,
            CpuCores: Environment.ProcessorCount,
            TotalMemoryBytes: memory,
            LoggedOnUser: SignedIn(),
            Disks: Disks(),
            Apps: [],
            CollectedAt: DateTimeOffset.UtcNow,
            Networks: BasicInventoryCollector.ReadNetworks(),
            Platform: AgentPlatforms.Linux,
            Kind: kind);
    }

    /// <summary>"To be filled by O.E.M." and friends mean there's no answer.</summary>
    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim();
        return v.Contains("O.E.M", StringComparison.OrdinalIgnoreCase) || v.Equals("Default string", StringComparison.OrdinalIgnoreCase)
            || v.Equals("System Product Name", StringComparison.OrdinalIgnoreCase) || v.Equals("None", StringComparison.OrdinalIgnoreCase)
            || v.All(c => c == '0' || c == ' ')
            ? null : v;
    }

    private static string? Container()
    {
        if (LinuxFacts.ReadText("/run/systemd/container") is { Length: > 0 } systemd) return systemd;
        if (LinuxFacts.ReadText("/proc/1/environ") is { } environ && LinuxFacts.ContainerFromEnviron(environ) is { } c) return c;
        if (File.Exists("/.dockerenv")) return "docker";
        return null;
    }

    private static bool HasBattery()
    {
        try
        {
            return Directory.Exists("/sys/class/power_supply")
                && Directory.EnumerateDirectories("/sys/class/power_supply").Any(d => LinuxFacts.ReadText(Path.Combine(d, "type")) == "Battery");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private List<DiskInfo> Disks()
    {
        var list = new List<DiskInfo>();
        foreach (var mount in LinuxFacts.RealMounts(LinuxFacts.ReadText("/proc/mounts") ?? ""))
        {
            try
            {
                var d = new DriveInfo(mount);
                if (d.TotalSize <= 0) continue;
                list.Add(new DiskInfo(mount, d.TotalSize, d.AvailableFreeSpace, null));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                log.LogDebug(ex, "Couldn't read {Mount}", mount);
            }
            if (list.Count >= 20) break;
        }
        // Some containers show no real filesystem in /proc/mounts: report the root at least.
        if (list.Count == 0)
        {
            try
            {
                var root = new DriveInfo("/");
                list.Add(new DiskInfo("/", root.TotalSize, root.AvailableFreeSpace, null));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return list;
    }

    /// <summary>People signed in, from <c>who</c> (console and SSH sessions), or null when nobody is.</summary>
    private static string? SignedIn()
    {
        var who = LinuxFacts.Which("who");
        if (who is null) return null;
        var (code, output, _) = LinuxFacts.Run(who, [], 5_000);
        if (code != 0) return null;
        var names = output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault())
            .Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.Ordinal).Take(5).ToList();
        return names.Count == 0 ? null : string.Join(", ", names);
    }
}
