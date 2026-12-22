using DeviceHaven.Server.Data;

namespace DeviceHaven.Server.Endpoints;

public sealed record RingCreateRequest(string? Name, long? CopyFrom);
public sealed record RingMoveRequest(string? Direction);
public sealed record RingPauseRequest(bool Paused);

/// <summary>
/// Update rings: which updates install by themselves on which PCs, how long they wait, and when.
/// Every PC is in exactly one ring. Only full admins (not limited to some groups) change rings,
/// because a ring reaches across groups.
/// </summary>
public static class UpdateRingEndpoints
{
    public static void MapRingsAdmin(RouteGroupBuilder admin)
    {
        admin.MapGet("/update-rings", (Store store) =>
        {
            var rings = store.ListRings();
            var resolver = store.RingResolver();
            var groups = store.ListGroups().Select(g =>
            {
                var m = resolver.ForGroup(g.Id);
                return new { id = g.Id, name = g.Name, ringId = m.Ring?.Id, ring = m.Ring?.Name, why = m.From };
            });
            return new { rings, groups };
        });

        admin.MapGet("/update-rings/{id:long}", (long id, Store store) =>
            store.GetRing(id) is { } ring ? Results.Ok(new { ring, history = store.RingHistory(id) }) : Results.NotFound());

        admin.MapGet("/update-rings/{id:long}/apps", (long id, Store store) =>
            store.GetRing(id) is null ? Results.NotFound() : Results.Ok(store.RingApps(id)));

        admin.MapPost("/update-rings", (RingCreateRequest request, Store store) =>
        {
            if (FullAdminOnly() is { } denied) return denied;
            var (id, error) = store.CreateRing(request.Name, request.CopyFrom, AdminEndpoints.Actor);
            if (error is not null || id is null) return AgentEndpoints.Error(400, "invalid_ring", error ?? "The ring could not be made.");
            var ring = store.GetRing(id.Value)!;
            var from = request.CopyFrom is { } c && store.GetRing(c) is { } source ? $"Copied from {source.Name}" : null;
            store.Audit(AdminEndpoints.Actor, "updates.ring_created", Store.RingAuditTarget(ring), from);
            return Results.Ok(new { ring });
        });

        admin.MapPut("/update-rings/{id:long}", (long id, RingSave request, Store store) =>
        {
            if (FullAdminOnly() is { } denied) return denied;
            if (store.GetRing(id) is not { } before) return Results.NotFound();
            if (store.SaveRing(id, request, AdminEndpoints.Actor) is { } problem) return AgentEndpoints.Error(400, "invalid_ring", problem);
            var ring = store.GetRing(id)!;
            store.Audit(AdminEndpoints.Actor, "updates.ring_saved", Store.RingAuditTarget(ring), Describe(before, ring, store));
            return Results.Ok(new { ring });
        });

        admin.MapDelete("/update-rings/{id:long}", (long id, Store store) =>
        {
            if (FullAdminOnly() is { } denied) return denied;
            if (store.GetRing(id) is not { } ring) return Results.NotFound();
            if (store.DeleteRing(id) is { } problem) return AgentEndpoints.Error(400, "invalid_ring", problem);
            store.Audit(AdminEndpoints.Actor, "updates.ring_deleted", Store.RingAuditTarget(ring),
                ring.Pcs > 0 ? $"{ring.Pcs} PC(s) move to the ring that covers them next" : null);
            return Results.NoContent();
        });

        admin.MapPost("/update-rings/{id:long}/move", (long id, RingMoveRequest request, Store store) =>
        {
            if (FullAdminOnly() is { } denied) return denied;
            if (store.GetRing(id) is not { } ring) return Results.NotFound();
            var direction = request.Direction?.ToLowerInvariant() switch { "up" => -1, "down" => 1, _ => 0 };
            if (direction == 0) return AgentEndpoints.Error(400, "invalid_direction", "Move a ring up or down.");
            if (store.MoveRing(id, direction) is { } problem) return AgentEndpoints.Error(400, "invalid_move", problem);
            var after = store.GetRing(id)!;
            store.Audit(AdminEndpoints.Actor, "updates.ring_moved", Store.RingAuditTarget(after), $"From {ring.Order} to {after.Order}");
            return Results.Ok(new { ring = after });
        });

        admin.MapPost("/update-rings/{id:long}/pause", (long id, RingPauseRequest request, Store store) =>
        {
            if (FullAdminOnly() is { } denied) return denied;
            if (store.GetRing(id) is not { } ring) return Results.NotFound();
            if (ring.Settings.Paused != request.Paused) store.PauseRing(id, request.Paused, AdminEndpoints.Actor);
            store.Audit(AdminEndpoints.Actor, request.Paused ? "updates.ring_paused" : "updates.ring_resumed", Store.RingAuditTarget(ring));
            return Results.Ok(new { ring = store.GetRing(id) });
        });
    }

    private static IResult? FullAdminOnly() => Store.Scope is null ? null
        : AgentEndpoints.Error(403, "forbidden", "Only admins who can see every group can change update rings.");

    /// <summary>What a save changed, in words for the audit log.</summary>
    internal static string? Describe(UpdateRing before, UpdateRing after, Store store)
    {
        var changes = new List<string>();
        var (a, b) = (before.Settings, after.Settings);
        if (!before.Name.Equals(after.Name, StringComparison.Ordinal)) changes.Add($"Renamed from {before.Name}");
        if (a.Quality != b.Quality || a.QualityDelayDays != b.QualityDelayDays)
            changes.Add($"Windows updates: {b.Quality}{(b.Quality == QualityModes.Approve ? "" : $" after {b.QualityDelayDays}d")}");
        if (a.QualityDeadlineDays != b.QualityDeadlineDays)
            changes.Add(b.QualityDeadlineDays is { } d ? $"Deadline {d}d" : "No deadline");
        static string Mode(string m) => m switch { DriverModes.Auto => "automatic", DriverModes.Never => "off", _ => "only approved ones" };
        if (a.Drivers != b.Drivers) changes.Add($"Drivers {Mode(b.Drivers)}");
        if (a.Firmware != b.Firmware) changes.Add($"BIOS and firmware {Mode(b.Firmware)}");
        if (a.DriverDelayDays != b.DriverDelayDays) changes.Add($"Drivers wait {b.DriverDelayDays ?? b.QualityDelayDays}d");
        if (a.WindowsVersion != b.WindowsVersion) changes.Add(b.WindowsVersion is { } wv ? $"Moves PCs to Windows 11 {wv} and keeps them there" : "PCs stay on the Windows version they have");
        if (a.AppsAuto != b.AppsAuto || a.AppDelayDays != b.AppDelayDays || !(a.AppAllowList ?? []).SequenceEqual(b.AppAllowList ?? []))
            changes.Add($"Apps {b.AppsAuto} after {b.AppDelayDays}d");
        if (a.IfAppOpen != b.IfAppOpen) changes.Add($"If an app is open: {b.IfAppOpen}");
        string Rules(RingSettings r) => string.Join(", ", (r.AppExceptions ?? []).Select(x => $"{x.Id} {(x.Mode == RingAppModes.Wait ? $"after {x.Days}d" : x.Mode)}"));
        if (Rules(a) != Rules(b)) changes.Add($"App exceptions: {(b.AppExceptions is null ? "none" : Rules(b))}");
        if (a.Window?.Describe() != b.Window?.Describe()) changes.Add($"Window {b.Window?.Describe() ?? "any time"}");
        if (a.GateRingId != b.GateRingId || a.GatePercent != b.GatePercent)
            changes.Add(b.GateRingId is { } g ? $"Starts when {store.GetRing(g)?.Name ?? $"ring {g}"} reaches {b.GatePercent}%" : "Starts right away");
        string Targets(UpdateRing r) => string.Join(", ", r.Assigned.Select(t => (t.Excluded ? "not " : "") + (t.Name ?? t.Target)));
        if (Targets(before) != Targets(after)) changes.Add($"Assigned to: {(after.Assigned.Count == 0 ? "nothing" : Targets(after))}");
        return changes.Count == 0 ? null : string.Join("; ", changes);
    }
}
