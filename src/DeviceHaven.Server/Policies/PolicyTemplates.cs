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
        new("secure-office", "Secure office", "Locks quickly, asks for a password everywhere, installs updates on a deadline, and keeps Windows' protection on.", Of(
            ("lock-after", "10"), ("screen-saver", "scrnsave.scr"), ("screen-saver-after", "10"), ("screen-saver-password", "1"), ("wake-password", "1"),
            ("screen-off-plugged", "10"), ("screen-off-battery", "5"), ("sleep-plugged", "30"), ("sleep-battery", "15"),
            ("updates-auto", "install"), ("active-hours", "8-18"), ("delay-quality", "3"), ("deadline-quality", "7"), ("deadline-feature", "14"),
            ("pause-updates", "blocked"),
            ("defender", "on"), ("network-protection", "1"), ("smartscreen", "Warn"), ("firewall", "on"), ("uac", "on"), ("autoplay", "on"),
            ("remote-assistance", "on"), ("printer-drivers", "on"), ("guest-shares", "on"), ("llmnr", "on"),
            ("edge-smartscreen", "on"), ("chrome-safe-browsing", "1"), ("hide-last-user", "on"), ("lock-screen-notifications", "on"))),
        new("kids", "Kids' PCs", "Safe search and YouTube Restricted Mode, no private windows, locks when left alone, and updates can't be put off.", Of(
            ("lock-after", "15"), ("wake-password", "1"), ("screen-off-plugged", "15"), ("screen-off-battery", "5"),
            ("sleep-plugged", "60"), ("sleep-battery", "20"),
            ("updates-auto", "install"), ("active-hours", "7-22"), ("deadline-quality", "3"), ("pause-updates", "blocked"),
            ("edge-safesearch", "strict"), ("edge-youtube", "2"), ("edge-inprivate", "blocked"), ("edge-extensions", "on"),
            ("chrome-safesearch", "on"), ("chrome-youtube", "2"), ("chrome-incognito", "blocked"), ("chrome-extensions", "on"),
            ("defender", "on"), ("network-protection", "1"), ("smartscreen", "Warn"), ("uac-standard-users", "on"),
            ("block-regedit", "on"), ("block-cmd", "on"), ("block-run", "on"), ("theme-change", "on"))),
        new("always-on", "Always-on PC", "Never sleeps, so it's there for remote access. Restarts for updates only at night.", Of(
            ("screen-off-plugged", "30"), ("sleep-plugged", "0"), ("button-plugged", "3"),
            ("updates-auto", "install"), ("active-hours", "6-23"), ("delay-quality", "0"), ("deadline-quality", "3"))),
        new("laptops", "Laptops: save battery", "Screen off and sleep quickly on battery; the lid puts it to sleep.", Of(
            ("screen-off-plugged", "10"), ("screen-off-battery", "3"), ("sleep-plugged", "30"), ("sleep-battery", "10"),
            ("lid-plugged", "1"), ("lid-battery", "1"), ("button-battery", "1"), ("wake-password", "1"))),
        new("quiet-windows", "Quiet Windows", "No ads, suggestions, Copilot or extras, and the least data sent to Microsoft.", Of(
            ("diagnostic-data", "1"), ("feedback-prompts", "on"), ("advertising-id", "on"), ("tailored-experiences", "on"), ("activity-history", "on"),
            ("start-web-search", "on"), ("suggested-apps", "on"), ("windows-tips", "on"), ("spotlight", "on"), ("copilot", "on"), ("recall", "on"),
            ("click-to-do", "on"), ("widgets", "on"),
            ("edge-first-run", "on"), ("edge-new-tab", "on"), ("edge-copilot", "on"), ("edge-shopping", "on"), ("edge-background", "on"))),
    ];
}
