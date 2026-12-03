using System.Text.Json;
using DeviceHaven.Server.Data;

namespace DeviceHaven.Server.Endpoints;

public sealed record DecisionRequest(string? Note);

/// <summary>Four-eyes approvals: list, approve, reject or cancel requests, and choose what needs one.</summary>
public static class RequestEndpoints
{
    public static void MapRequestAdmin(RouteGroupBuilder admin)
    {
        admin.MapGet("/requests", (Store store) =>
        {
            var me = AdminEndpoints.CurrentPrincipal.Value!;
            var all = store.ListChangeRequests();
            return new
            {
                settings = store.GetApprovalSettings(),
                requests = me.IsAdmin ? all : all.Where(r => string.Equals(r.RequestedBy, me.Name, StringComparison.OrdinalIgnoreCase)).ToList(),
            };
        });

        admin.MapPut("/requests/settings", (ApprovalSettings request, Store store) =>
        {
            if (!AdminEndpoints.CurrentPrincipal.Value!.IsAdmin)
                return AgentEndpoints.Error(403, "admins_only", "Only admins can change what needs a second admin.");
            if (request.ScriptPcs is < 1 or > 100_000) return AgentEndpoints.Error(400, "invalid", "Pick how many PCs a script can run on without a second admin.");
            store.SaveApprovalSettings(request);
            store.Audit(AdminEndpoints.Actor, "requests.settings", null,
                $"Erasing a PC: {(request.Wipe ? "needs a second admin" : "no approval")}; scripts: {(request.ScriptPcs is { } n ? $"more than {n} PCs need a second admin" : "no approval")}");
            return Results.Ok(request);
        });

        admin.MapPost("/requests/{id:long}/approve", (long id, DecisionRequest? body, Store store) =>
        {
            var me = AdminEndpoints.CurrentPrincipal.Value!;
            if (!me.IsAdmin) return AgentEndpoints.Error(403, "admins_only", "Only admins can approve.");
            if (store.GetChangeRequest(id) is not { Status: "pending" } pending) return AgentEndpoints.Error(409, "decided", "That request isn't waiting any more.");
            if (string.Equals(pending.RequestedBy, me.Name, StringComparison.OrdinalIgnoreCase))
                return AgentEndpoints.Error(403, "own_request", "Someone else has to approve your own request.");
            if (store.DecideChangeRequest(id, "approved", me.Name, Clip(body?.Note)) is not { } decided)
                return AgentEndpoints.Error(409, "decided", "That request isn't waiting any more.");

            var actor = $"{decided.RequestedBy} (approved by {me.Name})";
            store.Audit(me.Name, "request.approved", decided.Summary, $"Requested by {decided.RequestedBy}");
            switch (decided.Kind)
            {
                case ChangeKinds.Wipe:
                {
                    var wipe = JsonSerializer.Deserialize<WipeChange>(decided.Payload)!;
                    if (store.GetDevice(wipe.DeviceId) is not { Device: { Revoked: false } device } || device.WipeRequestedAt is not null)
                        return Results.Ok(new { done = false, message = "Approved, but the PC was removed or already erased." });
                    LostEndpoints.Wipe(store, wipe.DeviceId, device.Hostname, actor);
                    return Results.Ok(new { done = true, message = $"{device.Hostname} will be erased at its next check-in." });
                }
                case ChangeKinds.Script:
                {
                    var script = JsonSerializer.Deserialize<ScriptChange>(decided.Payload)!;
                    var live = store.ListDevices().Where(d => !d.Revoked && script.DeviceIds.Contains(d.Id)).Select(d => d.Id).ToList();
                    var jobs = AdminEndpoints.RunScript(store, script.Name, script.Body, script.TimeoutSeconds, live, actor);
                    return Results.Ok(new { done = true, message = $"{script.Name} sent to {jobs.Count} PC(s)." });
                }
                default:
                    return Results.Ok(new { done = false, message = "Approved." });
            }
        });

        admin.MapPost("/requests/{id:long}/reject", (long id, DecisionRequest? body, Store store) =>
        {
            var me = AdminEndpoints.CurrentPrincipal.Value!;
            if (!me.IsAdmin) return AgentEndpoints.Error(403, "admins_only", "Only admins can reject.");
            if (store.DecideChangeRequest(id, "rejected", me.Name, Clip(body?.Note)) is not { } decided)
                return AgentEndpoints.Error(409, "decided", "That request isn't waiting any more.");
            store.Audit(me.Name, "request.rejected", decided.Summary, $"Requested by {decided.RequestedBy}{(body?.Note is { Length: > 0 } n ? $": {n}" : "")}");
            return Results.NoContent();
        });

        admin.MapDelete("/requests/{id:long}", (long id, Store store) =>
        {
            var me = AdminEndpoints.CurrentPrincipal.Value!;
            if (store.GetChangeRequest(id) is not { Status: "pending" } pending) return AgentEndpoints.Error(409, "decided", "That request isn't waiting any more.");
            if (!string.Equals(pending.RequestedBy, me.Name, StringComparison.OrdinalIgnoreCase) && !me.IsAdmin)
                return AgentEndpoints.Error(403, "not_yours", "You can only cancel your own requests.");
            store.DecideChangeRequest(id, "cancelled", me.Name, null);
            store.Audit(me.Name, "request.cancelled", pending.Summary);
            return Results.NoContent();
        });
    }

    private static string? Clip(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim().Length > 300 ? s.Trim()[..300] : s.Trim();
}
