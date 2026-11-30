using DeviceHaven.Shared;

namespace DeviceHaven.Agent;

/// <summary>
/// Tells the person at the PC about problems they can act on (see
/// <see cref="HealthRules"/>): a nearly full system drive, Defender's
/// real-time protection off, BitLocker off, or a drive that may be failing.
/// Each is shown at most once a day, and only when "Health problems"
/// notifications are switched on in the console.
/// </summary>
public static class HealthChecks
{
    private static readonly TimeSpan RepeatAfter = TimeSpan.FromHours(24);

    public static IReadOnlyList<HealthRules.Problem> Find(InventorySnapshot inventory) =>
        HealthRules.Find(inventory, Path.GetPathRoot(Environment.SystemDirectory) is { Length: > 0 } root ? root : "C:\\")
            .Where(p => p.ForUser).ToList();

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
}
