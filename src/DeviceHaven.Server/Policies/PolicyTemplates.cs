namespace DeviceHaven.Server.Policies;

/// <summary>A ready-made starting point for a new policy. Everything in it can be changed before saving.</summary>
public sealed record PolicyTemplate(string Id, string Name, string Description, IReadOnlyDictionary<string, string> Settings);

public static class PolicyTemplates
{
    private static Dictionary<string, string> Of(params (string Id, string Value)[] items) =>
        items.ToDictionary(i => i.Id, i => i.Value, StringComparer.Ordinal);

    public static readonly IReadOnlyList<PolicyTemplate> All =
    [
        new("blank", "Start empty", "Nothing is managed until you turn settings on.", Of()),
        new("secure-office", "Secure office", "Locks quickly, asks for a password everywhere, installs updates on a deadline.", Of(
            ("lock-after", "10"), ("screen-saver", "scrnsave.scr"), ("screen-saver-after", "10"), ("screen-saver-password", "1"), ("wake-password", "1"),
            ("screen-off-plugged", "10"), ("screen-off-battery", "5"), ("sleep-plugged", "30"), ("sleep-battery", "15"),
            ("updates-auto", "install"), ("active-hours", "8-18"), ("delay-quality", "3"), ("deadline-quality", "7"), ("deadline-feature", "14"),
            ("pause-updates", "blocked"))),
        new("kids", "Kids' PCs", "Locks when left alone, sleeps to save power, and updates can't be put off.", Of(
            ("lock-after", "15"), ("wake-password", "1"), ("screen-off-plugged", "15"), ("screen-off-battery", "5"),
            ("sleep-plugged", "60"), ("sleep-battery", "20"),
            ("updates-auto", "install"), ("active-hours", "7-22"), ("deadline-quality", "3"), ("pause-updates", "blocked"))),
        new("always-on", "Always-on PC", "Never sleeps, so it's there for remote access. Restarts for updates only at night.", Of(
            ("screen-off-plugged", "30"), ("sleep-plugged", "0"), ("button-plugged", "3"),
            ("updates-auto", "install"), ("active-hours", "6-23"), ("delay-quality", "0"), ("deadline-quality", "3"))),
        new("laptops", "Laptops: save battery", "Screen off and sleep quickly on battery; the lid puts it to sleep.", Of(
            ("screen-off-plugged", "10"), ("screen-off-battery", "3"), ("sleep-plugged", "30"), ("sleep-battery", "10"),
            ("lid-plugged", "1"), ("lid-battery", "1"), ("button-battery", "1"), ("wake-password", "1"))),
    ];
}
