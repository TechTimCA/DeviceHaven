namespace DeviceHaven.Shared;

/// <summary>Kinds of problem DeviceHaven watches for. Used for PC notifications and console alerts.</summary>
public static class ProblemKinds
{
    public const string Offline = "offline";
    public const string LowDisk = "low_disk";
    public const string DefenderOff = "defender_off";
    public const string BitLockerOff = "bitlocker_off";
    public const string DriveProblem = "drive_problem";
    public const string BatteryWorn = "battery_worn";
    public const string UpdateFailed = "update_failed";
    public const string RestartOverdue = "restart_overdue";
    public const string ThreatFound = "threat_found";
    public const string DefenderOutdated = "defender_outdated";
    public const string CpuHigh = "cpu_high";
    public const string MemoryHigh = "memory_high";
    public const string ServiceFailed = "service_failed";
    public const string FileVaultOff = "filevault_off";

    public static readonly IReadOnlyList<string> All =
        [Offline, LowDisk, DefenderOff, BitLockerOff, DriveProblem, BatteryWorn, UpdateFailed, RestartOverdue, ThreatFound, DefenderOutdated, CpuHigh, MemoryHigh, ServiceFailed, FileVaultOff];
}

/// <summary>
/// Problems that can be read from a PC's inventory. The agent uses these to
/// warn the person at the PC; the server uses the same rules for alerts, so
/// both always agree on what counts as a problem.
/// </summary>
public static class HealthRules
{
    public const double LowDiskPercent = 10;
    public const long LowDiskBytes = 10L * 1024 * 1024 * 1024; // 10 GB
    public const int WornBatteryPercent = 60;

    /// <param name="Key">Unique per PC, e.g. "disk:C:\" or "drive:Samsung SSD 980".</param>
    /// <param name="ForUser">Worth telling the person at the PC (they can do something about it).</param>
    public sealed record Problem(string Key, string Kind, string Title, string Message, bool ForUser = true);

    public static IReadOnlyList<Problem> Find(InventorySnapshot inventory, string systemRoot = "C:\\")
    {
        var problems = new List<Problem>();
        var system = SystemDisk(inventory, systemRoot);

        if (system is { SizeBytes: > 0 } disk)
        {
            var percent = 100.0 * disk.FreeBytes / disk.SizeBytes;
            var linux = disk.Name == "/";   // containers and small servers run well on a few gigabytes: there only the share counts
            if (percent < LowDiskPercent || (!linux && disk.FreeBytes < LowDiskBytes))
            {
                problems.Add(new Problem($"disk:{disk.Name}", ProblemKinds.LowDisk, "Disk almost full",
                    $"Only {disk.FreeBytes / 1_073_741_824.0:0.#} GB is free on {disk.Name.TrimEnd('\\')}. Delete files you don't need{(linux ? "" : ", or empty the Recycle Bin")}."));
            }
        }

        if (inventory.DefenderRealTimeOn == false)
        {
            problems.Add(new Problem("defender", ProblemKinds.DefenderOff, "Virus protection is off",
                "Microsoft Defender real-time protection is turned off. Open Windows Security to turn it back on, or ask your IT admin."));
        }

        if (system?.BitLockerOn == false)
        {
            problems.Add(new Problem("bitlocker", ProblemKinds.BitLockerOff, "Drive isn't encrypted",
                "BitLocker is off on this PC's main drive, so its files could be read if it were lost or stolen. Your IT admin can see this in the DeviceHaven console."));
        }

        if (inventory.Mac is { FileVault: false } mac)
        {
            problems.Add(new Problem("filevault", ProblemKinds.FileVaultOff, "Disk isn't encrypted",
                $"FileVault is off on this Mac{(mac.FileVaultNote is { } note ? $" ({char.ToLowerInvariant(note[0])}{note[1..]})" : "")}, so its files could be read if it were lost or stolen. Turn it on in System Settings > Privacy & Security."));
        }

        foreach (var drive in inventory.Drives ?? [])
        {
            if (!drive.HasProblem) continue;
            var why = drive.Health is "Warning" or "Unhealthy" ? $"{(inventory.Linux is not null ? "its own health check" : inventory.Mac is not null ? "macOS" : "Windows")} reports its health as {drive.Health.ToLowerInvariant()}"
                : drive.WearPercent >= 90 ? $"it has used {drive.WearPercent}% of its rated life"
                : $"it has had {drive.ReadErrors} read error{(drive.ReadErrors == 1 ? "" : "s")} it couldn't fix";
            problems.Add(new Problem($"drive:{drive.Name}", ProblemKinds.DriveProblem, "A drive may be failing",
                $"{drive.Name}: {why}. Back up your files and let your IT admin know."));
        }

        foreach (var pool in inventory.Linux?.Pools ?? [])
        {
            if (pool.Healthy) continue;
            problems.Add(new Problem($"pool:{pool.Name}", ProblemKinds.DriveProblem, "Storage needs attention",
                $"{pool.Kind} {pool.Name} is {pool.State.ToLowerInvariant()}{(pool.Detail is { } detail ? $": {detail}" : "")}. Check its drives and replace a failed one before another goes.", ForUser: false));
        }

        if (inventory.Linux?.FailedServices is { Count: > 0 } failed)
            problems.Add(new Problem("services", ProblemKinds.ServiceFailed, failed.Count == 1 ? "A service failed" : $"{failed.Count} services failed",
                $"{string.Join(", ", failed.Take(5))}{(failed.Count > 5 ? $" and {failed.Count - 5} more" : "")} stopped with an error. The system log says why.", ForUser: false));

        foreach (var battery in inventory.Batteries ?? [])
        {
            if (battery.HealthPercent is { } health && health < WornBatteryPercent)
            {
                problems.Add(new Problem($"battery:{battery.Name}", ProblemKinds.BatteryWorn, "Battery is worn",
                    $"{battery.Name} holds {health}% of its original charge{(battery.CycleCount is { } c ? $" after {c} charge cycles" : "")}.",
                    ForUser: false));
            }
        }

        return problems;
    }

    public static DiskInfo? SystemDisk(InventorySnapshot inventory, string systemRoot = "C:\\") =>
        inventory.Disks.FirstOrDefault(d => string.Equals(d.Name, systemRoot, StringComparison.OrdinalIgnoreCase))
        ?? inventory.Disks.FirstOrDefault(d => d.Name.StartsWith("C:", StringComparison.OrdinalIgnoreCase))
        ?? inventory.Disks.FirstOrDefault(d => d.Name == "/");
}
