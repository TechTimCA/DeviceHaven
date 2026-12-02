using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Endpoints;

public sealed record LostRequest(string? Message, bool BitLockerLock = false);

public sealed record WipeRequest(string? Confirm);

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

        admin.MapPost("/devices/{id:guid}/wipe", (Guid id, WipeRequest request, Store store) =>
        {
            if (store.GetDevice(id) is not { Device: { Revoked: false } device }) return Results.NotFound();
            if (!string.Equals(request.Confirm?.Trim(), device.Hostname, StringComparison.OrdinalIgnoreCase))
                return AgentEndpoints.Error(400, "confirm", $"Type the PC's name, {device.Hostname}, to confirm.");
            if (device.ScriptsAllowed == false)
                return AgentEndpoints.Error(409, "scripts_off", "This PC was installed with remote scripts turned off, so it won't reset itself remotely.");
            if (device.WipeRequestedAt is not null) return AgentEndpoints.Error(409, "already", "A reset has already been sent to this PC.");
            store.CreateCommand(id, CommandKinds.Wipe, null, AdminEndpoints.Actor!, expiresAt: store.Time.GetUtcNow() + Wait);
            store.SetWipeRequested(id);
            store.Audit(AdminEndpoints.Actor, "device.wipe_requested", device.Hostname, "reset to factory settings");
            return Results.NoContent();
        });
    }
}
