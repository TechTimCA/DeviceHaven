using DeviceHaven.Server.Data;
using DeviceHaven.Server.Imaging;
using DeviceHaven.Server.Security;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Endpoints;

/// <summary>Security score, group settings, BitLocker recovery keys and managed admin passwords.</summary>
public static class SecurityEndpoints
{
    public static void MapSecurityAdmin(RouteGroupBuilder admin)
    {
        // Every PC's score, plus how many pass each check.
        admin.MapGet("/security", (Store store) =>
        {
            var pcs = store.ListDeviceSecurity();
            var checks = pcs.SelectMany(p => p.Score.Checks).GroupBy(c => c.Id).Select(g => new
            {
                id = g.Key,
                title = g.First().Title,
                fix = g.First().Fix,
                passed = g.Count(c => c.Passed == true),
                failed = g.Count(c => c.Passed == false),
                unknown = g.Count(c => c.Passed is null),
            }).ToList();
            return Results.Ok(new
            {
                average = pcs.Any(p => p.Score.Score is not null) ? (int?)Math.Round(pcs.Where(p => p.Score.Score is not null).Average(p => p.Score.Score!.Value)) : null,
                checks,
                devices = pcs.Select(p => new
                {
                    p.Id, p.Hostname, p.Group, p.LastSeen, score = p.Score.Score,
                    failing = p.Score.Checks.Where(c => c.Passed == false).Select(c => c.Title).ToList(),
                    policy = PolicyState(p),
                }),
            });
        });

        admin.MapGet("/policy-catalog", () => PolicyCatalog.Items.Select(t => new { t.Id, t.Group, t.Title, t.Description, t.Locked, t.Param, t.Note,
            Moved = PolicyCatalog.MovedToPolicies.Contains(t.Id) }));

        // One PC: its score, settings, keys (never the keys themselves) and admin password state.
        admin.MapGet("/devices/{id:guid}/security", (Guid id, Store store) =>
        {
            if (store.ListDeviceSecurity(id).FirstOrDefault() is not { } pc) return Results.NotFound();
            var (_, _, policy) = store.GetDeviceGroup(id);
            return Results.Ok(new
            {
                score = pc.Score.Score,
                checks = pc.Score.Checks,
                policy = new
                {
                    state = PolicyState(pc), result = pc.Policy, settings = policy.Settings?.Count ?? 0, registry = policy.Registry?.Count ?? 0,
                    printers = policy.Printers?.Count ?? 0, wifi = policy.Wifi?.Count ?? 0, certificates = policy.Certificates?.Count ?? 0,
                    // Agents older than 0.11 apply the settings but not printers, Wi-Fi or certificates.
                    extrasNeedNewerAgent = (policy.Printers?.Count ?? 0) + (policy.Wifi?.Count ?? 0) + (policy.Certificates?.Count ?? 0) > 0 && pc.Policy is { Extras: false },
                },
                recoveryKeys = store.ListRecoveryKeys(id),
                adminPassword = new
                {
                    enabled = policy.AdminPassword is { Enabled: true },
                    policy.AdminPassword?.Account,
                    history = store.ListAdminPasswords(id),
                },
            });
        });

        admin.MapPost("/devices/{id:guid}/recovery-keys/{protectorId}/reveal", (Guid id, string protectorId, Store store, EscrowService escrow) =>
        {
            if (store.GetDevice(id) is not { } detail) return Results.NotFound();
            if (escrow.RevealRecoveryKey(id, protectorId) is not { } password) return Results.NotFound();
            store.Audit(AdminEndpoints.Actor, "bitlocker.key_viewed", detail.Device.Hostname, protectorId.ToUpperInvariant());
            return Results.Ok(new { password });
        });

        // For the BitLocker recovery screen: type the first characters of the key ID it shows.
        admin.MapGet("/recovery-keys", (string? id, Store store) =>
            Results.Ok(string.IsNullOrWhiteSpace(id) ? [] : store.FindRecoveryKeys(id)));

        admin.MapPost("/devices/{id:guid}/admin-password/reveal", (Guid id, Store store, EscrowService escrow) =>
        {
            if (store.GetDevice(id) is not { } detail) return Results.NotFound();
            if (escrow.RevealAdminPassword(id) is not { } current) return Results.NotFound();
            var (_, _, policy) = store.GetDeviceGroup(id);
            var hours = policy.AdminPassword?.AfterRevealHours ?? 8;
            store.RotateAdminPasswordAt(id, store.Time.GetUtcNow().AddHours(hours));
            store.Audit(AdminEndpoints.Actor, "admin_password.viewed", detail.Device.Hostname, $"{current.Account}; changes again in {hours} h");
            return Results.Ok(new { account = current.Account, password = current.Password, setAt = current.SetAt, changesInHours = hours });
        });

        admin.MapPost("/devices/{id:guid}/admin-password/rotate", (Guid id, Store store, LiveHub live) =>
        {
            if (store.GetDevice(id) is not { } detail || detail.Device.Revoked) return Results.NotFound();
            var (_, _, policy) = store.GetDeviceGroup(id);
            if (policy.AdminPassword is not { Enabled: true } admin)
                return AgentEndpoints.Error(409, "not_managed", "Turn on admin passwords for this PC's group first.");
            if (store.RequestAdminRotation(id, admin, AdminEndpoints.Actor) is null)
                return AgentEndpoints.Error(409, "busy", "A new password is already on its way to this PC.");
            live.Wake(id);
            store.Audit(AdminEndpoints.Actor, "admin_password.rotate", detail.Device.Hostname, admin.Account);
            return Results.NoContent();
        });
    }

    private static string PolicyState(DeviceSecurity pc) =>
        pc.WantedPolicyHash is null ? "none"
        : pc.Policy is null ? "waiting"
        : pc.Policy.Hash != pc.WantedPolicyHash ? "waiting"
        : pc.Policy.Failed > 0 ? "errors" : "applied";
}
