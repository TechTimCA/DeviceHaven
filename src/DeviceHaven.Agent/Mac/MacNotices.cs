using System.Diagnostics;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent.Mac;

/// <summary>
/// Messages from IT and restart warnings, as a small window on the Mac's screen. The agent runs without a screen of
/// its own, so macOS's osascript shows it, as the person who's signed in.
/// </summary>
public sealed class MacNotices(AgentStore store, ILogger<MacNotices> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var shown = DateTimeOffset.UtcNow;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            var waiting = store.ReadState().Notifications.Where(n => n.CreatedAt > shown && (n.Kind is NotificationKinds.Message or NotificationKinds.Restart)).ToList();
            if (waiting.Count == 0 || MacFacts.ConsoleUser() is null) continue;   // nobody there yet: keep them for when somebody is
            foreach (var n in waiting.TakeLast(3)) Show(n.Title, n.Message, TimeSpan.FromHours(8), log);
            shown = waiting.Max(n => n.CreatedAt);
        }
    }

    /// <summary>Shows it and carries on. It closes by itself after <paramref name="stays"/>.</summary>
    public static void Show(string title, string message, TimeSpan stays, ILogger log)
    {
        if (MacFacts.ConsoleUser() is not { } user) return;
        try { using var p = Process.Start(Command(user.Uid, user.Name, title, message, stays)); }
        catch (System.ComponentModel.Win32Exception ex) { log.LogDebug(ex, "Couldn't show a message"); }
    }

    /// <summary>The words travel as arguments, never as part of the script.</summary>
    public static ProcessStartInfo Command(int uid, string user, string title, string message, TimeSpan stays)
    {
        var psi = new ProcessStartInfo("/bin/launchctl") { UseShellExecute = false };
        foreach (var a in new[]
        {
            "asuser", uid.ToString(System.Globalization.CultureInfo.InvariantCulture), "/usr/bin/sudo", "-u", user, "/usr/bin/osascript",
            "-e", "on run argv",
            "-e", $"display dialog (item 2 of argv) with title (item 1 of argv) buttons {{\"OK\"}} default button 1 with icon note giving up after {(int)Math.Clamp(stays.TotalSeconds, 10, 28_800)}",
            "-e", "end run", "--", title, message,
        }) psi.ArgumentList.Add(a);
        return psi;
    }
}
