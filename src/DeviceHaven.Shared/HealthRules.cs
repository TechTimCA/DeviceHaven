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

    public static readonly IReadOnlyList<string> All =
        [Offline, LowDisk, DefenderOff, BitLockerOff, DriveProblem, BatteryWorn, UpdateFailed, RestartOverdue, ThreatFound, DefenderOutdated, CpuHigh, MemoryHigh];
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
            if (percent < LowDiskPercent || disk.FreeBytes < LowDiskBytes)
            {
                problems.Add(new Problem($"disk:{disk.Name}", ProblemKinds.LowDisk, "Disk almost full",
                    $"Only {disk.FreeBytes / 1_073_741_824.0:0.#} GB is free on {disk.Name.TrimEnd('\\')}. Delete files you don't need, or empty the Recycle Bin."));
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

        foreach (var drive in inventory.Drives ?? [])
        {
            if (!drive.HasProblem) continue;
            var why = drive.Health is "Warning" or "Unhealthy" ? $"Windows reports its health as {drive.Health.ToLowerInvariant()}"
                : drive.WearPercent >= 90 ? $"it has used {drive.WearPercent}% of its rated life"
                : $"it has had {drive.ReadErrors} read error{(drive.ReadErrors == 1 ? "" : "s")} it couldn't fix";
            problems.Add(new Problem($"drive:{drive.Name}", ProblemKinds.DriveProblem, "A drive may be failing",
                $"{drive.Name}: {why}. Back up your files and let your IT admin know."));
        }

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
