using System.Runtime.Versioning;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent;

/// <summary>Ends temporary admin rights on time, whether or not the server can be reached.</summary>
[SupportedOSPlatform("windows")]
public sealed class AdminGrantExpiry(AgentStore store, ILogger<AdminGrantExpiry> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { EndExpired(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { log.LogWarning(ex, "Couldn't end temporary admin rights"); }
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken).ConfigureAwait(false);
        }
    }

    private void EndExpired()
    {
        var state = store.ReadState();
        var now = DateTimeOffset.UtcNow;
        var expired = state.TempAdmins.Where(t => t.Until <= now).ToList();
        if (expired.Count == 0) return;
        var allowed = state.Policy?.AdminRights?.Allowed ?? [];
        var members = Interop.NetApi.AdminMembers() ?? [];
        foreach (var grant in expired)
        {
            foreach (var m in members.Where(m => AdminRules.Same(m, grant.Account) && !AdminRules.Matches(m, allowed)))
            {
                if (Interop.NetApi.RemoveAdmin(m.Sid) is { } error) { log.LogWarning("Couldn't end admin rights for {Account}: {Error}", grant.Account, error); return; }
                log.LogInformation("Temporary admin rights ended for {Account}", grant.Account);
            }
        }
        store.Update(s => s.TempAdmins.RemoveAll(t => t.Until <= now));
    }
}
