using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Endpoints;

public sealed record LostRequest(string? Message, bool BitLockerLock = false);

public sealed record WipeRequest(string? Confirm);

public sealed record AdminGrantRequest(string? Account, int Minutes);

/// <summary>A lost or stolen PC: lost mode, and resetting it to factory settings.</summary>
public static class LostEndpoints
{
    /// <summary>A lost PC may be off for weeks; the command waits for it.</summary>
    private static readonly TimeSpan Wait = TimeSpan.FromDays(60);

    public static void MapLostAdmin(RouteGroupBuilder admin)
    {
        admin.MapPost("/devices/{id:guid}/lost", (Guid id, LostRequest request, Store store) =>
        {
            if (store.GetDevice(id) is not { Device: { Revoked: false } device }) return Results.NotFound();
            var message = request.Message?.Trim() ?? "";
            if (message.Length is 0 or > 500) return AgentEndpoints.Error(400, "invalid_message", "Write what the sign-in screen should say (up to 500 characters), such as who to call.");
            if (request.BitLockerLock && !store.ListRecoveryKeys(id).Any(k => k.RemovedAt is null))
                return AgentEndpoints.Error(400, "no_recovery_key", "DeviceHaven doesn't have this PC's BitLocker recovery key, so locking it with BitLocker could shut you out too. Turn on lost mode without it.");
            store.CreateCommand(id, CommandKinds.LostOn, JsonSerializer.Serialize(new LostModePayload(message, request.BitLockerLock), ProtocolJson.Default.LostModePayload),
                AdminEndpoints.Actor!, expiresAt: store.Time.GetUtcNow() + Wait);
            store.SetLost(id, message);
            store.Audit(AdminEndpoints.Actor, "device.lost_on", device.Hostname, request.BitLockerLock ? "with BitLocker lock" : null);
            return Results.NoContent();
        });

        admin.MapDelete("/devices/{id:guid}/lost", (Guid id, Store store) =>
        {
            if (store.GetDevice(id) is not { Device: { LostAt: not null } device }) return Results.NotFound();
            store.CreateCommand(id, CommandKinds.LostOff, null, AdminEndpoints.Actor!, expiresAt: store.Time.GetUtcNow() + Wait);
            store.SetLost(id, null);
            store.Audit(AdminEndpoints.Actor, "device.lost_off", device.Hostname);
            return Results.NoContent();
        });

        // Temporary admin rights for one account on one PC.
        admin.MapPost("/devices/{id:guid}/admin-grant", (Guid id, AdminGrantRequest request, Store store) =>
        {
            if (store.GetDevice(id) is not { Device: { Revoked: false } device }) return Results.NotFound();
            var account = request.Account?.Trim() ?? "";
            if (!AdminRules.IsEntry(account)) return AgentEndpoints.Error(400, "account", "Enter the account as it signs in, like OFFICE\\sam, AzureAD\\sam@example.com, or just sam for an account on this PC.");
            if (request.Minutes is not (>= 15 and <= AdminRules.MaxGrantMinutes)) return AgentEndpoints.Error(400, "minutes", "Choose between 15 minutes and 7 days.");
            store.CreateCommand(id, CommandKinds.AdminGrant, JsonSerializer.Serialize(new AdminGrantPayload(account, request.Minutes), ProtocolJson.Default.AdminGrantPayload),
                AdminEndpoints.Actor!, expiresAt: store.Time.GetUtcNow().AddHours(4));
            store.Audit(AdminEndpoints.Actor, "device.admin_granted", device.Hostname, $"{account} for {request.Minutes} min");
            return Results.NoContent();
        });

        // Reinstall Windows keeping people's files: apps and settings go; the agent puts itself back and enrols again.
        admin.MapPost("/devices/{id:guid}/refresh", (Guid id, WipeRequest request, Store store, AgentPackage agent, Security.CertificateProvider certs, ServerAddresses addresses) =>
        {
            if (store.GetDevice(id) is not { Device: { Revoked: false } device }) return Results.NotFound();
            if (!string.Equals(request.Confirm?.Trim(), device.Hostname, StringComparison.OrdinalIgnoreCase))
                return AgentEndpoints.Error(400, "confirm", $"Type the PC's name, {device.Hostname}, to confirm.");
            if (device.ScriptsAllowed == false)
                return AgentEndpoints.Error(409, "scripts_off", "This PC was installed with remote scripts turned off, so it won't reinstall itself remotely.");
            if (!device.OsName.Contains("Windows", StringComparison.OrdinalIgnoreCase)) return AgentEndpoints.Error(409, "windows", "Only Windows PCs can be refreshed.");
            if (agent.Current is not { } msi) return AgentEndpoints.Error(409, "no_agent", "This server has no agent installer for the PC to put back.");
            // The PC enrols again as a new entry in the same group; the old entry stays until you remove it.
            var (code, _) = store.CreateEnrollmentCode(TimeSpan.FromDays(14), $"Refresh: {device.Hostname}", 1, device.GroupId);
            var payload = new RefreshPayload(string.Join(' ', addresses.ForAgents()), certs.Fingerprint, code, msi.Version, msi.SizeBytes, msi.Sha256);
            store.CreateCommand(id, CommandKinds.Refresh, JsonSerializer.Serialize(payload, ProtocolJson.Default.RefreshPayload), AdminEndpoints.Actor!,
                expiresAt: store.Time.GetUtcNow().AddDays(14));
            store.Audit(AdminEndpoints.Actor, "device.refresh_requested", device.Hostname, "reinstall Windows keeping files");
            return Results.NoContent();
        });

        admin.MapPost("/devices/{id:guid}/wipe", (Guid id, WipeRequest request, Store store) =>
        {
            if (store.GetDevice(id) is not { Device: { Revoked: false } device }) return Results.NotFound();
            if (!string.Equals(request.Confirm?.Trim(), device.Hostname, StringComparison.OrdinalIgnoreCase))
                return AgentEndpoints.Error(400, "confirm", $"Type the PC's name, {device.Hostname}, to confirm.");
            if (device.ScriptsAllowed == false)
                return AgentEndpoints.Error(409, "scripts_off", "This PC was installed with remote scripts turned off, so it won't reset itself remotely.");
            if (device.WipeRequestedAt is not null) return AgentEndpoints.Error(409, "already", "A reset has already been sent to this PC.");
            if (store.GetApprovalSettings().Wipe)
            {
                var pending = store.CreateChangeRequest(ChangeKinds.Wipe, $"Erase {device.Hostname} (reset to factory settings)",
                    System.Text.Json.JsonSerializer.Serialize(new WipeChange(id, device.Hostname)), AdminEndpoints.Actor!);
                return Results.Accepted(value: new { request = pending, message = "Sent for approval. Another admin has to approve before the PC is erased." });
            }
            Wipe(store, id, device.Hostname, AdminEndpoints.Actor!);
            return Results.NoContent();
        });
    }

    /// <summary>Sends the erase: right away, or once a second admin approved it.</summary>
    internal static void Wipe(Store store, Guid id, string hostname, string actor)
    {
        store.CreateCommand(id, CommandKinds.Wipe, null, actor, expiresAt: store.Time.GetUtcNow() + Wait);
        store.SetWipeRequested(id);
        store.Audit(actor, "device.wipe_requested", hostname, "reset to factory settings");
    }
}
