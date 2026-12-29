using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;

namespace DeviceHaven.Server;

/// <summary>
/// Runs scheduled jobs. Every 30 seconds it looks for jobs that are due, sends them to their
/// PCs, and (if asked) wakes the PCs five minutes first. PCs that are off get the job when they
/// come back, within the job's catch-up time; after that it's dropped rather than run late.
/// A run the server missed by more than an hour (it was off) is skipped, not run late.
/// </summary>
public sealed class Scheduler(Store store, WakeService wake, PackageFiles files, TimeProvider time, ILogger<Scheduler> log, Security.EscrowService? escrow = null) : BackgroundService
{
    public static readonly TimeSpan WakeAhead = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MissedLimit = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunDueAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Scheduled jobs check failed"); }
            try { escrow?.QueueDueRotations(); }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Admin password check failed"); }
            try { await Task.Delay(TimeSpan.FromSeconds(30), time, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    private readonly SemaphoreSlim _one = new(1, 1);

    public async Task RunDueAsync(CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try { await RunDueCoreAsync(ct); }
        finally { _one.Release(); }
    }

    private async Task RunDueCoreAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        foreach (var job in store.ListSchedules().Where(j => j.Enabled && j.NextRunAt is not null))
        {
            var due = job.NextRunAt!.Value;
            if (job.WakeFirst && now >= due - WakeAhead && now < due && store.ClaimWake(job.Id, due))
                await WakeTargetsAsync(job, ct);
            if (now < due) continue;

            if (now - due > MissedLimit)
            {
                store.MarkScheduleRun(job.Id, now, $"Skipped the run due {due.ToLocalTime():g}: the server was off then.", job.When.Repeat == "once");
                continue;
            }
            var result = await RunAsync(job, due, ct);
            store.MarkScheduleRun(job.Id, due, result, job.When.Repeat == "once");
            store.Audit($"schedule: {job.Name}", "schedule.ran", job.Name, result);
        }
    }

    /// <summary>Sends the job to its PCs now. Returns a one-line result.</summary>
    public async Task<string> RunAsync(ScheduledJob job, DateTimeOffset runFor, CancellationToken ct)
    {
        var actor = $"schedule: {job.Name}";
        var pcs = store.ScheduleTargetsNow(job.Targets);
        if (pcs.Count == 0) return "No PCs to send it to.";
        // Waiting longer than the catch-up time for a PC that's off means it's skipped there.
        var expires = runFor + (job.CatchUpHours > 0 ? TimeSpan.FromHours(job.CatchUpHours) : TimeSpan.FromMinutes(15));

        switch (job.Kind)
        {
            case ScheduleKinds.Script:
            {
                if (!long.TryParse(job.ItemId, out var scriptId) || store.ListScripts().FirstOrDefault(s => s.Id == scriptId) is not { } script)
                    return "Not run: its script has been deleted.";
                var payload = JsonSerializer.Serialize(new ScriptPayload(script.Name, script.Body, script.TimeoutSeconds), ProtocolJson.Default.ScriptPayload);
                foreach (var pc in pcs) store.CreateCommand(pc.Id, CommandKinds.RunScript, payload, actor, expiresAt: expires);
                store.Audit(actor, "script.run", $"{pcs.Count} PC(s)", $"{script.Name} (sha256 {Store.ScriptHash(script.Body)}, {script.Body.Length} chars)");
                return $"Script \"{script.Name}\" sent to {pcs.Count} PC(s).";
            }
            case ScheduleKinds.InstallPackage or ScheduleKinds.UninstallPackage:
            {
                if (!Guid.TryParse(job.ItemId, out var packageId) || store.GetPackage(packageId) is not { } package || !File.Exists(files.PathFor(packageId)))
                    return "Not run: its package has been deleted.";
                var install = job.Kind == ScheduleKinds.InstallPackage;
                var sent = store.QueuePackageJob(package, install, pcs.Select(p => p.Id).ToList(), actor, expires);
                return $"{(install ? "Installing" : "Removing")} {package.Name} {package.Version} on {sent} PC(s).";
            }
            case ScheduleKinds.Restart:
            {
                var minutes = Math.Clamp(job.RestartMinutes ?? 15, 5, 10_080);
                var payload = JsonSerializer.Serialize(new RestartPayload(minutes, job.Message ?? "Scheduled restart from your IT admin."), ProtocolJson.Default.RestartPayload);
                foreach (var pc in pcs) store.CreateCommand(pc.Id, CommandKinds.RequestRestart, payload, actor, expiresAt: expires);
                return $"Restart within {minutes} min asked of {pcs.Count} PC(s).";
            }
            case ScheduleKinds.Shutdown or ScheduleKinds.ShutdownIdle:
            {
                var idle = job.Kind == ScheduleKinds.ShutdownIdle;
                var minutes = Math.Clamp(job.RestartMinutes ?? (idle ? 1 : 10), 0, 60);
                var payload = JsonSerializer.Serialize(new ShutdownPayload(minutes, job.Message ?? "Scheduled shutdown from your IT admin. Save your work.", idle), ProtocolJson.Default.ShutdownPayload);
                foreach (var pc in pcs) store.CreateCommand(pc.Id, CommandKinds.Shutdown, payload, actor, expiresAt: expires);
                return idle ? $"Shutdown sent to {pcs.Count} PC(s); any with someone signed in stay on." : $"Shutdown in {minutes} min sent to {pcs.Count} PC(s).";
            }
            case ScheduleKinds.Drivers:
            {
                var payload = JsonSerializer.Serialize(new DriverUpdatePayload(), ProtocolJson.Default.DriverUpdatePayload);
                foreach (var pc in pcs) store.CreateCommand(pc.Id, CommandKinds.VendorUpdates, payload, actor, expiresAt: expires);
                return $"Driver and BIOS updates sent to {pcs.Count} PC(s).";
            }
            case ScheduleKinds.ScanUpdates:
            {
                foreach (var pc in pcs) store.CreateCommand(pc.Id, CommandKinds.ScanUpdates, null, actor, expiresAt: expires);
                return $"Update check sent to {pcs.Count} PC(s).";
            }
            case ScheduleKinds.Wake:
                return await WakeTargetsAsync(job, ct);
            default:
                return $"Unknown job kind {job.Kind}.";
        }
    }

    private async Task<string> WakeTargetsAsync(ScheduledJob job, CancellationToken ct)
    {
        var woken = 0;
        foreach (var pc in store.ScheduleTargetsNow(job.Targets))
            if ((await wake.WakeAsync(pc.Id, $"schedule: {job.Name}", ct)).Sent) woken++;
        return $"Wake-up sent to {woken} PC(s).";
    }
}
