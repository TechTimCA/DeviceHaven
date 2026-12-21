using DeviceHaven.Server.Data;
using DeviceHaven.Server.Policies;
using DeviceHaven.Shared;

namespace DeviceHaven.Server;

public static class DiagnosticStates
{
    public const string Ok = "ok", Warning = "warning", Problem = "problem", Unknown = "unknown";
}

/// <summary>One thing looked at on a PC: how it is, what was seen, and (when something's wrong) what to do.</summary>
public sealed record DiagnosticCheck(string Id, string Title, string State, string Detail, string? Fix = null);

public sealed record DiagnosticJob(string Kind, DateTimeOffset At, string? Message);

public sealed record DiagnosticReport(string State, string Summary, IReadOnlyList<DiagnosticCheck> Checks, IReadOnlyList<DiagnosticJob> FailedJobs);

/// <summary>
/// Answers "is this PC healthy, and if not, why?" from what the server already knows: check-ins, the clock, the agent,
/// jobs, policies, updates and disk space. Asks the PC nothing, so it works for PCs that are off too.
/// </summary>
public sealed class DeviceDiagnostics(Store store, LiveHub live, AgentPackage package, TimeProvider time)
{
    private static readonly TimeSpan StuckAfter = TimeSpan.FromHours(1);

    public DiagnosticReport? For(Guid id)
    {
        if (store.GetDevice(id) is not { } detail) return null;
        var device = detail.Device;
        var now = time.GetUtcNow();
        var interval = TimeSpan.FromSeconds(store.GetAgentSettingsFor(id).CheckInSeconds);
        var online = live.IsConnected(id) || (device.LastSeen is { } seen && now - seen <= (3 * interval) + TimeSpan.FromMinutes(1));
        var windows = device.Platform == AgentPlatforms.Windows;   // the script library is PowerShell
        var jobs = store.ListCommands(id, 200);

        List<DiagnosticCheck> checks =
        [
            Contact(device, now, interval, online),
            LiveConnection(id, online),
            Clock(id, windows),
            Agent(device),
            Jobs(jobs, now, online),
            Policy(id, interval, now),
            Updates(id, windows, now),
            Disk(detail.Inventory, windows),
            Inventory(detail, now),
        ];
        var failed = jobs.Where(j => j.Status == "failed" && now - (j.CompletedAt ?? j.CreatedAt) < TimeSpan.FromDays(14))
            .Take(5).Select(j => new DiagnosticJob(j.Kind, j.CompletedAt ?? j.CreatedAt, j.Result)).ToList();

        var problems = checks.Count(c => c.State == DiagnosticStates.Problem);
        var warnings = checks.Count(c => c.State == DiagnosticStates.Warning);
        var state = problems > 0 ? DiagnosticStates.Problem : warnings > 0 ? DiagnosticStates.Warning : DiagnosticStates.Ok;
        var parts = new[] { Count(problems, "problem"), Count(warnings, "warning") }.OfType<string>().ToList();
        return new DiagnosticReport(state, parts.Count == 0 ? "Everything looks healthy" : string.Join(" and ", parts), checks, failed);
    }

    private static string? Count(int n, string what) => n == 0 ? null : n == 1 ? $"1 {what}" : $"{n} {what}s";

    private static DiagnosticCheck Contact(DeviceSummary d, DateTimeOffset now, TimeSpan interval, bool online)
    {
        const string title = "Checking in";
        if (d.Revoked) return new("contact", title, DiagnosticStates.Problem, "This PC was removed, so the server refuses its check-ins.", "Install the agent again with a new code to bring it back.");
        if (d.LastSeen is not { } seen) return new("contact", title, DiagnosticStates.Problem, "Enrolled, but it has never checked in.", "Check that the DeviceHaven agent service is running on the PC and that it can reach the server.");
        var away = now - seen;
        if (online) return new("contact", title, DiagnosticStates.Ok, $"Last heard from {Ago(away)}. It checks in every {Span(interval)}.");
        return new("contact", title, away > TimeSpan.FromDays(7) ? DiagnosticStates.Problem : DiagnosticStates.Warning,
            $"Nothing for {Span(away)}. It should check in every {Span(interval)}.",
            "Usually it's off, asleep or away from the network. If it's on, check the DeviceHaven agent service and its connection to the server.");
    }

    private DiagnosticCheck LiveConnection(Guid id, bool online) =>
        live.IsConnected(id) ? new("live", "Live connection", DiagnosticStates.Ok, "Connected. Jobs start within seconds.")
        : online ? new("live", "Live connection", DiagnosticStates.Warning, "Not connected, though the PC is checking in. Jobs wait for the next check-in, and remote screen won't work.",
            "Something between the PC and the server may be blocking WebSockets, such as a proxy or a firewall that inspects HTTPS.")
        : new("live", "Live connection", DiagnosticStates.Unknown, "The PC is offline.");

    private DiagnosticCheck Clock(Guid id, bool windows)
    {
        const string title = "Clock";
        if (store.GetClockOffset(id) is not { } offset) return new("clock", title, DiagnosticStates.Unknown, "Known after its next check-in.");
        var off = TimeSpan.FromSeconds(Math.Abs(offset));
        if (off < TimeSpan.FromMinutes(1)) return new("clock", title, DiagnosticStates.Ok, "Matches the server's.");
        return new("clock", title, off >= TimeSpan.FromMinutes(5) ? DiagnosticStates.Problem : DiagnosticStates.Warning,
            $"{Span(off)} {(offset > 0 ? "ahead of" : "behind")} the server's.",
            (windows ? "A wrong clock breaks sign-in to a domain and secure websites. Run \"Fix the clock\" from the script library. "
                : "A wrong clock breaks secure connections. Check that time sync is on (timedatectl); a container uses its host's clock. ")
            + "If many devices show this, check the server's own clock.");
    }

    private DiagnosticCheck Agent(DeviceSummary d)
    {
        const string title = "Agent version";
        if (package.For(d.Platform == AgentPlatforms.Linux ? AgentRuntimes.Linux[0] : null) is not { } offer || !AgentUpdateOffer.IsNewer(offer.Version, d.AgentVersion))
            return new("agent", title, DiagnosticStates.Ok, $"{d.AgentVersion}, up to date.");
        return new("agent", title, DiagnosticStates.Warning, $"{d.AgentVersion}. The server has {offer.Version}.",
            store.GetAgentUpdateMode() switch
            {
                AgentUpdateModes.Automatic => "It updates itself at a coming check-in. If it stays on the old version, look in the agent's log on the PC.",
                AgentUpdateModes.Staged => "Agent updates roll out in stages, so it may still be waiting for its turn: see Staged rollouts. To update it now, choose Update agent in its More menu.",
                _ => "Choose Update agent in the PC's More menu.",
            });
    }

    private static DiagnosticCheck Jobs(IReadOnlyList<CommandInfo> jobs, DateTimeOffset now, bool online)
    {
        const string title = "Jobs";
        var waiting = jobs.Where(j => j.Status == "pending").ToList();
        var stuck = jobs.Where(j => j.Status is "pending" or "sent" && now - j.CreatedAt > StuckAfter).ToList();
        if (online && stuck.Count > 0)
            return new("jobs", title, DiagnosticStates.Warning, $"{Count(stuck.Count, "job")} not finished, the oldest sent {Ago(now - stuck.Min(j => j.CreatedAt))}.",
                "Long installs can take over an hour. If nothing changes, restart the PC: see the Activity tab for which jobs.");
        if (waiting.Count > 0) return new("jobs", title, DiagnosticStates.Ok, $"{Count(waiting.Count, "job")} waiting for the PC's next check-in.");
        return jobs.FirstOrDefault(j => j.Status is "done" or "failed") is { Status: "failed" } last
            ? new("jobs", title, DiagnosticStates.Warning, $"The last job failed: {last.Result ?? "no reason given"}", "See the failed jobs below, and its output in the Activity tab.")
            : new("jobs", title, DiagnosticStates.Ok, "Nothing waiting, and the last one worked.");
    }

    private DiagnosticCheck Policy(Guid id, TimeSpan interval, DateTimeOffset now)
    {
        const string title = "Policies";
        var (settings, wanted) = store.ResolveDevicePolicy(id);
        if (store.GetDevicePolicyState(id) is not { } held)
            return settings.Count == 0 ? new("policy", title, DiagnosticStates.Ok, "No policy settings apply to it.")
                : new("policy", title, DiagnosticStates.Unknown, $"{Count(settings.Count, "setting")} for it, but the PC hasn't reported yet.");
        var failed = held.Report?.Results.Where(r => r.State == PolicyStates.Failed).ToList() ?? [];
        if (failed.Count > 0)
            return new("policy", title, DiagnosticStates.Problem,
                $"{Count(failed.Count, "setting")} couldn't be applied: {string.Join("; ", failed.Take(3).Select(f => (PolicySettings.Find(f.Id)?.Title ?? f.Id) + (f.Detail is { Length: > 0 } why ? $" ({why})" : "")))}.",
                "See the Policy tab for every setting and where it comes from.");
        if (!string.Equals(held.HeldHash, wanted.Hash, StringComparison.Ordinal))
            return new("policy", title, DiagnosticStates.Warning, "The latest changes haven't reached this PC yet.", $"They go out at its next check-in, within {Span(interval)} when it's on.");
        return settings.Count == 0 ? new("policy", title, DiagnosticStates.Ok, "No policy settings apply to it.")
            : new("policy", title, DiagnosticStates.Ok, $"{Count(settings.Count, "setting")} applied. Confirmed {Ago(now - held.At)}.");
    }

    private DiagnosticCheck Updates(Guid id, bool windows, DateTimeOffset now)
    {
        const string title = "Updates";
        var u = store.GetDeviceUpdates(id);
        if (u.Error is { Length: > 0 } error) return new("updates", title, DiagnosticStates.Problem, $"The last check for updates had a problem: {error}", windows ? "Run \"Reset Windows Update\" from the script library, then choose Scan now." : "Choose Scan now to try again.");
        if (u.RebootPending) return new("updates", title, DiagnosticStates.Warning, "A restart is needed to finish installing updates.", "Choose Restart in the PC's More menu.");
        if (u.ScannedAt is not { } scanned) return new("updates", title, DiagnosticStates.Unknown, "Not checked yet.");
        return new("updates", title, DiagnosticStates.Ok, $"{(u.Updates.Count == 0 ? "None waiting" : $"{u.Updates.Count} waiting")}. Checked {Ago(now - scanned)}.");
    }

    private static DiagnosticCheck Disk(InventorySnapshot? inventory, bool windows)
    {
        const string title = "Disk space";
        // Under 2 GB are boot, recovery and helper partitions, which are meant to be nearly full.
        var fullest = inventory?.Disks.Where(d => d.SizeBytes >= 2L << 30).MinBy(d => (double)d.FreeBytes / d.SizeBytes);
        if (fullest is null) return new("disk", title, DiagnosticStates.Unknown, "Not reported yet.");
        var free = 100.0 * fullest.FreeBytes / fullest.SizeBytes;
        var gb = fullest.FreeBytes / 1024.0 / 1024 / 1024;
        var text = $"{fullest.Name} has {gb.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)} GB free ({free.ToString("0", System.Globalization.CultureInfo.InvariantCulture)}%).";
        return free >= 10 ? new("disk", title, DiagnosticStates.Ok, text)
            : new("disk", title, free < 5 ? DiagnosticStates.Problem : DiagnosticStates.Warning, text, "Updates and apps can fail to install when a drive is this full." + (windows ? " The script library has clean-up scripts." : ""));
    }

    private static DiagnosticCheck Inventory(DeviceDetail d, DateTimeOffset now) =>
        d.InventoryAt is { } at ? new("inventory", "Inventory", DiagnosticStates.Ok, $"Last changed {Ago(now - at)}.")
            : new("inventory", "Inventory", DiagnosticStates.Unknown, "Not sent yet. It comes with the first full scan.");

    private static string Ago(TimeSpan t) => t < TimeSpan.FromMinutes(1) ? "just now" : Span(t) + " ago";

    private static string Span(TimeSpan t) =>
        t.TotalSeconds < 90 ? Plural((int)Math.Round(t.TotalSeconds), "second")
        : t.TotalMinutes < 90 ? Plural((int)Math.Round(t.TotalMinutes), "minute")
        : t.TotalHours < 36 ? Plural((int)Math.Round(t.TotalHours), "hour")
        : Plural((int)Math.Round(t.TotalDays), "day");

    private static string Plural(int n, string unit) => n == 1 ? $"1 {unit}" : $"{n} {unit}s";
}
