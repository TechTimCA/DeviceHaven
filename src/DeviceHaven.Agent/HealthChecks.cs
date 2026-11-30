using DeviceHaven.Shared;

namespace DeviceHaven.Agent;

/// <summary>
/// Problems worth telling the person at the PC about: a nearly full system
/// drive, Microsoft Defender's real-time protection off, or BitLocker off on
/// the system drive. Each is shown at most once a day, and only when "Health
/// problems" notifications are switched on in the console.
/// </summary>
public static class HealthChecks
{
    public const double LowDiskPercent = 10;
    public const long LowDiskBytes = 10L * 1024 * 1024 * 1024; // 10 GB
    private static readonly TimeSpan RepeatAfter = TimeSpan.FromHours(24);

    public sealed record Problem(string Key, string Title, string Message);

    public static IReadOnlyList<Problem> Find(InventorySnapshot inventory)
    {
        var problems = new List<Problem>();
        var system = SystemDisk(inventory);

        if (system is { SizeBytes: > 0 } disk)
        {
            var percent = 100.0 * disk.FreeBytes / disk.SizeBytes;
            if (percent < LowDiskPercent || disk.FreeBytes < LowDiskBytes)
            {
                problems.Add(new Problem($"disk:{disk.Name}", "Disk almost full",
                    $"Only {disk.FreeBytes / 1_073_741_824.0:0.#} GB is free on {disk.Name.TrimEnd('\\')}. Delete files you don't need, or empty the Recycle Bin."));
            }
        }

        if (inventory.DefenderRealTimeOn == false)
        {
            problems.Add(new Problem("defender", "Virus protection is off",
                "Microsoft Defender real-time protection is turned off. Open Windows Security to turn it back on, or ask your IT admin."));
        }

        if (system?.BitLockerOn == false)
        {
            problems.Add(new Problem("bitlocker", "Drive isn't encrypted",
                "BitLocker is off on this PC's main drive, so its files could be read if it were lost or stolen. Your IT admin can see this in the DeviceHaven console."));
        }

        return problems;
    }

    /// <summary>Adds a tray notification for each problem not already shown in the last day.</summary>
    public static void NotifyProblems(InventorySnapshot inventory, AgentStateData state, DateTimeOffset now)
    {
        var current = Find(inventory);
        foreach (var p in current)
        {
            if (state.HealthNotifiedAt.TryGetValue(p.Key, out var last) && now - last < RepeatAfter) continue;
            state.Notify(NotificationKinds.Health, p.Title, p.Message);
            state.HealthNotifiedAt[p.Key] = now;
        }

        // A problem that has been fixed is forgotten, so it's reported again if it comes back.
        foreach (var key in state.HealthNotifiedAt.Keys.Except(current.Select(p => p.Key)).ToList())
            state.HealthNotifiedAt.Remove(key);
    }

    private static DiskInfo? SystemDisk(InventorySnapshot inventory)
    {
        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
        return inventory.Disks.FirstOrDefault(d => string.Equals(d.Name, systemRoot, StringComparison.OrdinalIgnoreCase))
            ?? inventory.Disks.FirstOrDefault(d => d.Name.StartsWith("C:", StringComparison.OrdinalIgnoreCase))
            ?? (OperatingSystem.IsWindows() ? null : inventory.Disks.FirstOrDefault(d => d.Name == "/"));
    }
}
