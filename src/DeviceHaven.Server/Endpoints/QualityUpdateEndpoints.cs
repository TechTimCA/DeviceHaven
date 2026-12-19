using DeviceHaven.Server.Data;

namespace DeviceHaven.Server.Endpoints;

public sealed record UpdateKeyRequest(string? Key);
public sealed record UpdatePauseRequest(string? Key, bool Paused);
public sealed record UpdateRingApproveRequest(string? Key, IReadOnlyList<long>? RingIds);

/// <summary>
/// Windows quality updates ring by ring (Updates, Quality updates) and the overview. Technicians can approve and ask
/// PCs to check; pausing, pushing to every PC and rolling back reach every ring, so they're for admins.
/// </summary>
public static class QualityUpdateEndpoints
{
    public static void MapQualityAdmin(RouteGroupBuilder admin)
    {
        admin.MapGet("/updates/quality", (Store store) => store.ListQualityUpdates());
        admin.MapGet("/updates/overview", (Store store) => store.UpdatesOverview());

        admin.MapPost("/updates/quality/pause", (UpdatePauseRequest request, Store store) =>
        {
            if (request.Key is not { Length: > 0 } key) return AgentEndpoints.Error(400, "no_update", "Say which update.");
            if (!store.PauseUpdate(key, request.Paused, AdminEndpoints.Actor!)) return Results.NotFound();
            store.Audit(AdminEndpoints.Actor, request.Paused ? "updates.paused" : "updates.resumed", Name(store, key), null);
            return Results.NoContent();
        });

        admin.MapPost("/updates/quality/push", (UpdateKeyRequest request, Store store) =>
        {
            if (request.Key is not { Length: > 0 } key) return AgentEndpoints.Error(400, "no_update", "Say which update.");
            if (store.PushUpdate(key, AdminEndpoints.Actor!) is not { } count) return Results.NotFound();
            store.Audit(AdminEndpoints.Actor, "updates.pushed", Name(store, key), $"Pushed to every PC now ({count} new install(s)); waits, gates and maintenance windows skipped");
            return Results.Ok(new { installs = count });
        });

        admin.MapPost("/updates/quality/approve", (UpdateRingApproveRequest request, Store store) =>
        {
            if (request.Key is not { Length: > 0 } key) return AgentEndpoints.Error(400, "no_update", "Say which update.");
            var count = store.ApproveForRings(key, request.RingIds, AdminEndpoints.Actor!);
            var rings = request.RingIds is { Count: > 0 } ids
                ? string.Join(", ", ids.Select(id => store.GetRing(id)?.Name).Where(n => n is not null))
                : "every ring";
            store.Audit(AdminEndpoints.Actor, "updates.approved", Name(store, key), $"For {rings} ({count} install(s))");
            return Results.Ok(new { installs = count });
        });

        admin.MapPost("/updates/quality/rollback", (UpdateKeyRequest request, Store store) =>
        {
            if (request.Key is not { Length: > 0 } key) return AgentEndpoints.Error(400, "no_update", "Say which update.");
            var name = Name(store, key);
            var (sent, skipped, error) = store.RollBackUpdate(key, AdminEndpoints.Actor!);
            if (error is not null) return AgentEndpoints.Error(400, "cannot_roll_back", error);
            store.Audit(AdminEndpoints.Actor, "updates.rolled_back", name,
                $"Removing it from {sent} PC(s){(skipped > 0 ? $"; {skipped} have scripts turned off" : "")}; declined so it doesn't come back");
            return Results.Ok(new { sent, skipped });
        });

        admin.MapPost("/updates/scan", (Store store) =>
        {
            var count = store.ScanAllForUpdates(AdminEndpoints.Actor!);
            store.Audit(AdminEndpoints.Actor, "updates.scan_all", null, $"{count} PC(s)");
            return Results.Ok(new { pcs = count });
        });
    }

    private static string Name(Store store, string key) =>
        store.UpdateTitle(key) is { } title ? $"{title} ({key})" : key;
}
