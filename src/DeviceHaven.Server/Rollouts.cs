using DeviceHaven.Server.Data;

namespace DeviceHaven.Server;

/// <summary>
/// Keeps staged rollouts moving: every minute it notes how devices got on, starts the next stage of what works,
/// pauses what fails on too many, and sends an alert when it does.
/// </summary>
public sealed class RolloutMonitor(Store store, AgentPackage package, LiveHub live, AlertMonitor alerts, TimeProvider time, ILogger<RolloutMonitor> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromMinutes(1), time, stoppingToken); }
            catch (OperationCanceledException) { return; }
            try { await RunOnceAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Checking staged rollouts failed"); }
        }
    }

    public async Task RunOnceAsync(CancellationToken ct)
    {
        if (package.Current is { } offer && store.GetAgentUpdateMode() == AgentUpdateModes.Staged) store.AgentRollout(offer.Version, package.LinuxRuntimes.Count > 0);
        var tick = store.CheckRollouts();
        foreach (var id in tick.Wake) live.Wake(id);
        foreach (var r in tick.Paused)
            await alerts.DeliverAsync(new AlertMessage("problem", null, "DeviceHaven server", "rollout_paused", $"The rollout of {r.Title} paused itself",
                $"{r.Reason} No more devices get it until you decide: look at Devices > Staged rollouts.", time.GetUtcNow(), alerts.PublicUrl + "/#rollouts"), ct);
    }
}
