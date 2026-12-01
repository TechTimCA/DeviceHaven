using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using DeviceHaven.Agent.Interop;
using DeviceHaven.Shared;
using Microsoft.Win32;

namespace DeviceHaven.Agent.Inventory;

/// <summary>
/// Reads hardware, Windows and installed-software details with WMI and the
/// registry. Every query is independent: if one fails, the rest still report.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsInventoryCollector(ILogger<WindowsInventoryCollector> log) : IInventoryCollector
{
    public InventorySnapshot Collect()
    {
        var system = QueryFirst("SELECT Manufacturer, Model, UserName FROM Win32_ComputerSystem");
        var bios = QueryFirst("SELECT SerialNumber FROM Win32_BIOS");
        var cpu = QueryFirst("SELECT Name, NumberOfLogicalProcessors FROM Win32_Processor");
        var os = QueryFirst("SELECT Caption, Version, BuildNumber, TotalVisibleMemorySize FROM Win32_OperatingSystem");

        var memoryKb = os.Number("TotalVisibleMemorySize");
        // Microsoft Defender's real-time protection. Missing when another antivirus product has taken over.
        var defender = QueryFirst("SELECT RealTimeProtectionEnabled FROM MSFT_MpComputerStatus", @"root\Microsoft\Windows\Defender");

        return new InventorySnapshot(
            Hostname: Environment.MachineName,
            OsName: os.Text("Caption") ?? "Windows",
            OsVersion: os.Text("Version") ?? Environment.OSVersion.Version.ToString(),
            OsBuild: ReadDisplayBuild() ?? os.Text("BuildNumber"),
            Manufacturer: system.Text("Manufacturer"),
            Model: system.Text("Model"),
            SerialNumber: bios.Text("SerialNumber"),
            CpuName: cpu.Text("Name"),
            CpuCores: (int)(cpu.Number("NumberOfLogicalProcessors") ?? Environment.ProcessorCount),
            TotalMemoryBytes: memoryKb is { } kb ? kb * 1024 : GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
            LoggedOnUser: system.Text("UserName"),
            Disks: ReadDisks(),
            Apps: ReadInstalledApps(),
            CollectedAt: DateTimeOffset.UtcNow,
            Networks: BasicInventoryCollector.ReadNetworks(),
            DefenderRealTimeOn: defender.Flag("RealTimeProtectionEnabled"),
            Drives: ReadPhysicalDrives(),
            Batteries: ReadBatteries(),
            Security: SecurityFacts.Read(log));
    }

    /// <summary>
    /// Drive health from Windows Storage, plus SSD wear and read errors from the
    /// drive's reliability counters (SMART). Temperature and power-on hours are
    /// left out on purpose: they change every scan and would defeat the "only
    /// send changes" inventory.
    /// </summary>
    private List<PhysicalDrive> ReadPhysicalDrives()
    {
        const string storage = @"root\Microsoft\Windows\Storage";
        var drives = new List<PhysicalDrive>();
        try
        {
            foreach (var disk in Wmi.Query(storage, "SELECT FriendlyName, DeviceId, MediaType, BusType, Size, HealthStatus FROM MSFT_PhysicalDisk", TimeSpan.FromSeconds(20)))
            {
                int? wear = null;
                long? readErrors = null;
                if (disk.Text("__RELPATH") is { } path)
                {
                    try
                    {
                        foreach (var counter in Wmi.Query(storage, $"ASSOCIATORS OF {{{path}}} WHERE ResultClass = MSFT_StorageReliabilityCounter", TimeSpan.FromSeconds(20)))
                        {
                            wear = (int?)counter.Number("Wear");
                            readErrors = counter.Number("ReadErrorsUncorrected");
                        }
                    }
                    catch (Exception ex) when (ex is COMException or TimeoutException or UnauthorizedAccessException)
                    {
                        log.LogDebug(ex, "Reliability counters unavailable for {Disk}", disk.Text("FriendlyName"));
                    }
                }

                drives.Add(new PhysicalDrive(
                    Name: disk.Text("FriendlyName") ?? $"Disk {disk.Text("DeviceId")}",
                    MediaType: disk.Number("MediaType") switch { 3 => "HDD", 4 => "SSD", 5 => "SCM", _ => null },
                    BusType: disk.Number("BusType") switch { 17 => "NVMe", 11 => "SATA", 7 => "USB", 10 => "SAS", 8 => "RAID", 3 => "ATA", _ => null },
                    SizeBytes: disk.Number("Size") ?? 0,
                    Health: disk.Number("HealthStatus") switch { 0 => "Healthy", 1 => "Warning", 2 => "Unhealthy", _ => "Unknown" },
                    WearPercent: wear,
                    ReadErrors: readErrors));
            }
        }
        catch (Exception ex) when (ex is COMException or TimeoutException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "Could not read drive health");
        }
        return drives;
    }

    /// <summary>Battery capacity now vs. when new, from the battery driver (laptops only).</summary>
    private List<BatteryInfo> ReadBatteries()
    {
        var design = ReadByInstance("SELECT InstanceName, DesignedCapacity, DeviceName FROM BatteryStaticData");
        if (design.Count == 0) return [];
        var full = ReadByInstance("SELECT InstanceName, FullChargedCapacity FROM BatteryFullChargedCapacity");
        var cycles = ReadByInstance("SELECT InstanceName, CycleCount FROM BatteryCycleCount");
        return design.Select(pair => new BatteryInfo(
                Name: pair.Value.Text("DeviceName") ?? "Battery",
                DesignCapacityMwh: pair.Value.Number("DesignedCapacity"),
                FullChargeCapacityMwh: full.TryGetValue(pair.Key, out var f) ? f.Number("FullChargedCapacity") : null,
                CycleCount: cycles.TryGetValue(pair.Key, out var c) && c.Number("CycleCount") is long n and > 0 ? (int)n : null))
            .ToList();

        Dictionary<string, Dictionary<string, object?>> ReadByInstance(string wql)
        {
            var result = new Dictionary<string, Dictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var item in Wmi.Query(@"root\wmi", wql, TimeSpan.FromSeconds(10)))
                    if (item.Text("InstanceName") is { } name) result[name] = item;
            }
            catch (Exception ex) when (ex is COMException or TimeoutException or UnauthorizedAccessException)
            {
                log.LogDebug(ex, "Battery query failed: {Query}", wql);
            }
            return result;
        }
    }

    private Dictionary<string, object?>? QueryFirst(string wql, string scope = @"root\cimv2")
    {
        try
        {
            return Wmi.Query(scope, wql, TimeSpan.FromSeconds(20)).FirstOrDefault();
        }
        catch (Exception ex) when (ex is COMException or TimeoutException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "WMI query failed: {Query}", wql);
        }
        return null;
    }

    private List<DiskInfo> ReadDisks()
    {
        var bitLocker = ReadBitLockerStatus();
        return DriveInfo.GetDrives()
            .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
            .Select(d => new DiskInfo(d.Name, d.TotalSize, d.AvailableFreeSpace,
                bitLocker.TryGetValue(d.Name.TrimEnd('\\'), out var on) ? on : null))
            .ToList();
    }

    /// <summary>ProtectionStatus 1 = on. Needs the agent to run as SYSTEM, which the service does.</summary>
    private Dictionary<string, bool> ReadBitLockerStatus()
    {
        var result = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var volume in Wmi.Query(@"root\CIMV2\Security\MicrosoftVolumeEncryption",
                "SELECT DriveLetter, ProtectionStatus FROM Win32_EncryptableVolume", TimeSpan.FromSeconds(20)))
            {
                if (volume.Text("DriveLetter") is { } letter)
                    result[letter] = volume.Number("ProtectionStatus") == 1;
            }
        }
        catch (Exception ex) when (ex is COMException or TimeoutException or UnauthorizedAccessException)
        {
            log.LogDebug(ex, "BitLocker status unavailable");
        }
        return result;
    }

    /// <summary>Installed programs from both the 64-bit and 32-bit uninstall lists.</summary>
    private List<InstalledApp> ReadInstalledApps()
    {
        var apps = new Dictionary<string, InstalledApp>(StringComparer.OrdinalIgnoreCase);
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var uninstall = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninstall is null) continue;
                foreach (var name in uninstall.GetSubKeyNames())
                {
                    using var key = uninstall.OpenSubKey(name);
                    if (key is null) continue;
                    var displayName = key.GetValue("DisplayName") as string;
                    if (string.IsNullOrWhiteSpace(displayName)) continue;
                    if (key.GetValue("SystemComponent") is int sc && sc == 1) continue;
                    if (key.GetValue("ParentKeyName") is not null) continue; // updates and patches
                    var app = new InstalledApp(displayName.Trim(), key.GetValue("DisplayVersion") as string, key.GetValue("Publisher") as string);
                    apps.TryAdd($"{app.Name}|{app.Version}", app);
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                log.LogWarning(ex, "Could not read installed programs ({View})", view);
            }
        }
        return apps.Values.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>"26H2"-style version name plus build, e.g. "26H2 (26300.1234)".</summary>
    private static string? ReadDisplayBuild()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        if (key is null) return null;
        var display = key.GetValue("DisplayVersion") as string;
        var build = key.GetValue("CurrentBuildNumber") as string;
        var ubr = key.GetValue("UBR") is int u ? $".{u}" : "";
        return display is null ? build : $"{display} ({build}{ubr})";
    }
}
