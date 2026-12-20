using DeviceHaven.Server.Data;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Endpoints;

/// <summary>Asset details for each PC, and live PowerShell and files sessions.</summary>
public static class DeviceToolsEndpoints
{
    public static void MapDeviceToolsAdmin(RouteGroupBuilder admin)
    {
        // ---------- Asset details ----------

        admin.MapGet("/assets", (Store store) => store.ListAssets().Select(a => Shape(a.DeviceId, a.Asset, a.UpdatedAt, a.UpdatedBy)));

        admin.MapGet("/devices/{id:guid}/asset", (Guid id, Store store) =>
        {
            if (store.GetDevice(id) is null) return Results.NotFound();
            var entry = store.GetAsset(id);
            return Results.Ok(Shape(id, entry?.Asset ?? new DeviceAsset(), entry?.UpdatedAt, entry?.UpdatedBy));
        });

        admin.MapPut("/devices/{id:guid}/asset", (Guid id, DeviceAsset request, Store store) =>
        {
            if (store.GetDevice(id) is not { } detail || detail.Device.Revoked) return Results.NotFound();
            var (asset, problem) = request.Normalize();
            if (problem is not null) return AgentEndpoints.Error(StatusCodes.Status400BadRequest, "invalid_asset", problem);
            var before = store.GetAsset(id)?.Asset ?? new DeviceAsset();
            store.SaveAsset(id, asset!, AdminEndpoints.Actor);
            var changed = Changes(before, asset!);
            if (changed.Count > 0) store.Audit(AdminEndpoints.Actor, "asset.changed", detail.Device.Hostname, string.Join(", ", changed));
            var saved = store.GetAsset(id);
            return Results.Ok(Shape(id, saved?.Asset ?? new DeviceAsset(), saved?.UpdatedAt, saved?.UpdatedBy));
        });

        // ---------- Live PowerShell and files ----------

        admin.MapPost("/devices/{id:guid}/shell", (Guid id, Store store, RemoteRelay relay) =>
        {
            if (store.GetDevice(id) is not { } detail || detail.Device.Revoked) return Results.NotFound();
            if (detail.Device.ScriptsAllowed == false)
                return AgentEndpoints.Error(StatusCodes.Status409Conflict, "scripts_off",
                    "This computer was installed with scripts switched off, so it refuses the shell and file access.");
            var session = relay.Create(id, detail.Device.Hostname, AdminEndpoints.Actor, viewOnly: false, shell: true);
            var payload = System.Text.Json.JsonSerializer.Serialize(new ShellPayload(session.Id, session.Token, AdminEndpoints.Actor), ProtocolJson.Default.ShellPayload);
            store.CreateCommand(id, CommandKinds.ShellStart, payload, AdminEndpoints.Actor);
            store.Audit(AdminEndpoints.Actor, "shell.requested", detail.Device.Hostname);
            return Results.Ok(new { sessionId = session.Id });
        });
    }

    private static object Shape(Guid deviceId, DeviceAsset a, DateTimeOffset? updatedAt, string? updatedBy) => new
    {
        deviceId, a.AssetTag, a.AssignedTo, a.Location, a.PurchaseDate, a.PurchasePrice, a.Supplier, a.WarrantyEnds, a.Notes,
        tags = a.Tags ?? [], updatedAt, updatedBy,
    };

    /// <summary>Which details changed, in words, for the audit log (values only for the short, non-private ones).</summary>
    private static List<string> Changes(DeviceAsset before, DeviceAsset after)
    {
        var list = new List<string>();
        void Check<T>(string name, T? a, T? b, bool showValue = true)
        {
            if (EqualityComparer<T?>.Default.Equals(a, b)) return;
            list.Add(showValue && b is not null ? $"{name}: {b}" : b is null ? $"{name} cleared" : name);
        }
        Check("asset tag", before.AssetTag, after.AssetTag);
        Check("assigned to", before.AssignedTo, after.AssignedTo);
        Check("location", before.Location, after.Location);
        Check("purchased", before.PurchaseDate, after.PurchaseDate);
        Check("price", before.PurchasePrice, after.PurchasePrice, showValue: false);
        Check("supplier", before.Supplier, after.Supplier);
        Check("warranty ends", before.WarrantyEnds, after.WarrantyEnds);
        Check("notes", before.Notes, after.Notes, showValue: false);
        if (!(before.Tags ?? []).SequenceEqual(after.Tags ?? [], StringComparer.Ordinal))
            list.Add(after.Tags is { Count: > 0 } t ? $"tags: {string.Join(", ", t)}" : "tags cleared");
        return list;
    }
}
