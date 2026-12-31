using DeviceHaven.Agent.Inventory;
using DeviceHaven.Agent.Linux;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent.Mac;

/// <summary>What a Mac is, from macOS's own tools. None of these ask the person for permission.</summary>
public sealed class MacInventoryCollector(ILogger<MacInventoryCollector> log) : IInventoryCollector
{
    public InventorySnapshot Collect()
    {
        MacSetup.TrimLog();
        var version = Read("/usr/bin/sw_vers", "-productVersion")?.Trim();
        var (hardware, drives) = MacFacts.ParseHardware(Read("/usr/sbin/system_profiler", 60_000, "-json", "SPHardwareDataType", "SPNVMeDataType") ?? "");
        var model = hardware.Model ?? Read("/usr/sbin/sysctl", "-n", "hw.model")?.Trim();
        var battery = MacFacts.ParseBattery(Read("/usr/sbin/ioreg", "-rn", "AppleSmartBattery", "-w0") ?? "");
        // Every program with its maker: macOS checks signatures, so this one takes a while.
        var apps = MacFacts.ParseApps(Read("/usr/sbin/system_profiler", 180_000, "-json", "SPApplicationsDataType") ?? "");
        var hostname = Read("/usr/sbin/scutil", "--get", "ComputerName")?.Trim();

        return new InventorySnapshot(
            Hostname: string.IsNullOrEmpty(hostname) ? Environment.MachineName : hostname.Length > 200 ? hostname[..200] : hostname,
            OsName: MacFacts.OsName(version),
            OsVersion: version ?? Environment.OSVersion.Version.ToString(),
            OsBuild: Read("/usr/bin/sw_vers", "-buildVersion")?.Trim(),
            Manufacturer: "Apple",
            Model: hardware.Name is { } name && model is not null ? $"{name} ({model})" : hardware.Name ?? model,
            SerialNumber: hardware.Serial,
            CpuName: hardware.Chip ?? Read("/usr/sbin/sysctl", "-n", "machdep.cpu.brand_string")?.Trim(),
            CpuCores: Environment.ProcessorCount,
            TotalMemoryBytes: long.TryParse(Read("/usr/sbin/sysctl", "-n", "hw.memsize"), out var memory) ? memory : GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
            LoggedOnUser: MacFacts.ConsoleUser()?.Name,
            Disks: Disks(),
            Apps: apps,
            CollectedAt: DateTimeOffset.UtcNow,
            Networks: Networks(),
            Drives: drives.Count > 0 ? drives : null,
            Batteries: battery is null ? null : [battery],
            Platform: AgentPlatforms.MacOS,
            Kind: MacFacts.Kind(hardware.Name, model),
            Mac: Health());
    }

    private MacHealth Health()
    {
        var (fileVault, note) = MacFacts.FileVault(Read("/usr/bin/fdesetup", "status") ?? "");
        return new MacHealth(
            FileVault: fileVault,
            FileVaultNote: note,
            FirewallOn: MacFacts.Firewall(Read("/usr/libexec/ApplicationFirewall/socketfilterfw", "--getglobalstate") ?? ""),
            Gatekeeper: MacFacts.Gatekeeper(Read("/usr/sbin/spctl", "--status") ?? ""),
            Sip: MacFacts.Sip(Read("/usr/bin/csrutil", "status") ?? ""),
            SecurityUpdates: Setting("CriticalUpdateInstall"),
            SystemUpdates: Setting("AutomaticallyInstallMacOSUpdates"),
            SshOn: Loaded("com.openssh.sshd"),
            ScreenSharingOn: Loaded("com.apple.screensharing"),
            Admins: MacFacts.Admins(Read("/usr/bin/dscl", ".", "-read", "/Groups/admin", "GroupMembership") ?? ""),
            RemoteScreen: MacScreenApp.InstalledVersion(),
            ScreenAllowed: MacScreenApp.LastState?.Screen,
            ControlAllowed: MacScreenApp.LastState?.Control);
    }

    /// <summary>A Software Update switch. Null when it was never touched, so there's nothing to read.</summary>
    private bool? Setting(string key) =>
        Read("/usr/bin/defaults", "read", "/Library/Preferences/com.apple.SoftwareUpdate", key)?.Trim() switch { "1" => true, "0" => false, _ => null };

    /// <summary>Whether launchd has the service (Remote Login, Screen Sharing) switched on.</summary>
    private static bool Loaded(string label) => LinuxFacts.Run("/bin/launchctl", ["print", $"system/{label}"], 10_000).Code == 0;

    private List<DiskInfo> Disks()
    {
        var list = new List<DiskInfo>();
        foreach (var volume in MacFacts.ExtraVolumes(Read("/sbin/mount") ?? "").Prepend("/").Take(20))
        {
            try
            {
                var d = new DriveInfo(volume);
                if (d.TotalSize > 0) list.Add(new DiskInfo(volume, d.TotalSize, d.AvailableFreeSpace, null));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { log.LogDebug(ex, "Couldn't read {Volume}", volume); }
        }
        return list;
    }

    private List<NetworkAdapter> Networks()
    {
        var ports = MacFacts.HardwarePorts(Read("/usr/sbin/networksetup", "-listallhardwareports") ?? "");
        return BasicInventoryCollector.ReadNetworks().Select(n => ports.GetValueOrDefault(n.Name) is { } port
            ? n with { Name = $"{port} ({n.Name})", Type = port == "Wi-Fi" ? "Wi-Fi" : port.Contains("Thunderbolt Bridge", StringComparison.Ordinal) ? "Thunderbolt" : "Ethernet" } : n).ToList();
    }

    private string? Read(string file, params string[] args) => Read(file, 20_000, args);

    /// <summary>What a tool printed. Some answer "off" with an exit code of 1, so the text counts either way.</summary>
    private string? Read(string file, int timeoutMs, params string[] args)
    {
        var (code, output, error) = LinuxFacts.Run(file, args, timeoutMs);
        if (code != 0) log.LogDebug("{File} ended with {Code}: {Error}", file, code, error.Trim());
        return code == -1 ? null : output.Length > 0 ? output : error;
    }
}
