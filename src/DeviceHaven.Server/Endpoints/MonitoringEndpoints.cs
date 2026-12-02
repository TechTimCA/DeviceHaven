using DeviceHaven.Server.Data;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Endpoints;

public sealed record DefenderActionRequest(string? Action, IReadOnlyList<Guid>? DeviceIds);

/// <summary>Performance history and the Defender centre.</summary>
public static class MonitoringEndpoints
{
    public static void MapMonitoringAdmin(RouteGroupBuilder admin)
    {
        admin.MapGet("/devices/{id:guid}/performance", (Guid id, string? range, Store store) =>
        {
            if (store.GetDevice(id) is null) return Results.NotFound();
            var r = range is "1h" or "24h" or "7d" or "30d" ? range : "24h";
            var points = store.GetPerf(id, r);
            var latest = store.GetPerf(id, "1h").LastOrDefault();
            return Results.Ok(new { range = r, points, latest });
        });

        admin.MapGet("/defender", (Store store) =>
        {
            var pcs = store.ListDefender();
            var withReport = pcs.Where(p => p.Report is { Error: null }).ToList();
            return Results.Ok(new
            {
                protectedCount = withReport.Count(p => p.Report!.RealTime == true),
                reporting = withReport.Count,
                outdated = withReport.Count(p => p.Report!.SignatureAgeDays > 3),
                activeThreats = withReport.Sum(p => p.Report!.Detections.Count(d => d.Active)),
                devices = pcs.Select(p => new { p.Id, p.Hostname, p.Group, p.LastSeen, report = p.Report, reportAt = p.ReportAt }),
            });
        });

        admin.MapPost("/defender/actions", (DefenderActionRequest request, Store store) =>
        {
            if (request.Action is not { } action || !DefenderPayload.All.Contains(action))
                return AgentEndpoints.Error(StatusCodes.Status400BadRequest, "invalid_action", "Pick a quick scan, full scan, definition update or removing threats.");
            var targets = store.ListDevices().Where(d => !d.Revoked && (request.DeviceIds is not { Count: > 0 } ids || ids.Contains(d.Id))).ToList();
            var payload = System.Text.Json.JsonSerializer.Serialize(new DefenderPayload(action), ProtocolJson.Default.DefenderPayload);
            foreach (var d in targets) store.CreateCommand(d.Id, CommandKinds.Defender, payload, AdminEndpoints.Actor);
            var what = action switch
            {
                DefenderPayload.QuickScan => "quick scan", DefenderPayload.FullScan => "full scan",
                DefenderPayload.UpdateDefinitions => "definition update", _ => "threat removal",
            };
            store.Audit(AdminEndpoints.Actor, "defender.action", targets.Count == 1 ? targets[0].Hostname : $"{targets.Count} device(s)", what);
            return Results.Ok(new { devices = targets.Count });
        });
    }
}
