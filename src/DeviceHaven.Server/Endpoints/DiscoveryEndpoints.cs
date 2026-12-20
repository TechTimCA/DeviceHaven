using DeviceHaven.Server.Data;
using DeviceHaven.Server.Discovery;

namespace DeviceHaven.Server.Endpoints;

public sealed record DiscoverySettingsRequest(IReadOnlyList<string>? Networks, string? Schedule, bool AlertNew = false, IReadOnlyList<string>? IgnoredVendors = null);
public sealed record DiscoveryScanRequest(IReadOnlyList<string>? Networks = null);
public sealed record DiscoveryPcScanRequest(Guid DeviceId);
public sealed record DiscoveryNameRequest(string? Name);
public sealed record DiscoveryIgnoreRequest(bool Ignored);
public sealed record DiscoveryVendorRequest(string? Vendor, bool Ignored);
public sealed record UniFiRequest(string? Url, string? Site, string? ApiKey);

/// <summary>Network discovery: devices on your networks that DeviceHaven doesn't manage, and how they're found.</summary>
public static class DiscoveryEndpoints
{
    public static void MapDiscoveryAdmin(RouteGroupBuilder admin)
    {
        admin.MapGet("/discovery", (Store store, NetworkDiscovery discovery) =>
        {
            var s = store.GetDiscoverySettings();
            var devices = discovery.List(s);
            return Results.Ok(new
            {
                settings = new
                {
                    networks = s.Networks ?? [],
                    s.Schedule,
                    s.AlertNew,
                    ignoredVendors = s.IgnoredVendors ?? [],
                    unifi = s.UniFi is { } u ? new { u.Url, u.Site, u.Fingerprint, u.CheckedAt, u.Result, u.Clients } : null,
                },
                defaultNetworks = discovery.DefaultNetworks(),
                scanning = discovery.Progress,
                lastScan = store.GetLastDiscoveryScan(),
                pcScans = discovery.ListPcScans(),
                counts = new
                {
                    found = devices.Count,
                    managed = devices.Count(d => d.Status == "managed"),
                    unmanaged = devices.Count(d => d.Status == "unmanaged"),
                    ignored = devices.Count(d => d.Status == "ignored"),
                    newThisWeek = devices.Count(d => d.New && d.Status == "unmanaged"),
                },
                devices,
            });
        });

        admin.MapPut("/discovery/settings", (DiscoverySettingsRequest request, Store store) =>
        {
            var networks = (request.Networks ?? []).Select(n => n.Trim()).Where(n => n.Length > 0).ToList();
            var (ranges, error) = Ipv4Range.ParseList(networks);
            if (error is not null) return AgentEndpoints.Error(400, "networks", error);
            var schedule = request.Schedule?.Trim().ToLowerInvariant() ?? "off";
            if (!DiscoverySettings.Schedules.Contains(schedule)) return AgentEndpoints.Error(400, "schedule", "Scan off, daily or every 6 hours.");
            var vendors = (request.IgnoredVendors ?? []).Select(v => v.Trim()).Where(v => v.Length is > 0 and <= 100).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (vendors.Count > 200) return AgentEndpoints.Error(400, "vendors", "That's too many makers to ignore.");
            var old = store.GetDiscoverySettings();
            store.SaveDiscoverySettings(old with { Networks = ranges.Select(r => r.ToString()).ToList(), Schedule = schedule, AlertNew = request.AlertNew, IgnoredVendors = vendors });
            store.Audit(AdminEndpoints.Actor, "discovery.settings", ranges.Count > 0 ? string.Join(", ", ranges) : "the server's own networks",
                $"scan {schedule}, alert on new devices {(request.AlertNew ? "on" : "off")}");
            return Results.NoContent();
        });

        admin.MapPost("/discovery/scan", (DiscoveryScanRequest? request, NetworkDiscovery discovery) =>
        {
            if (discovery.Start(request?.Networks, AdminEndpoints.Actor) is { } problem)
                return AgentEndpoints.Error(discovery.Running is { IsCompleted: false } ? 409 : 400, "scan", problem);
            return Results.Accepted("/api/admin/discovery", discovery.Progress);
        });

        admin.MapPost("/discovery/pc-scan", (DiscoveryPcScanRequest request, NetworkDiscovery discovery) =>
        {
            var (job, error) = discovery.StartPcScan(request.DeviceId, AdminEndpoints.Actor);
            return job is not null ? Results.Ok(job) : AgentEndpoints.Error(400, "pc", error!);
        });

        admin.MapPut("/discovery/devices/{id:long}/name", (long id, DiscoveryNameRequest request, Store store) =>
        {
            var name = request.Name?.Trim() is { Length: > 0 } n ? n : null;
            if (name is { Length: > 100 }) return AgentEndpoints.Error(400, "name", "Keep the name to 100 characters.");
            if (store.GetDiscovered(id) is not { } row) return Results.NotFound();
            store.RenameDiscovered(id, name);
            store.Audit(AdminEndpoints.Actor, "discovery.renamed", row.Ip, name ?? "(name removed)");
            return Results.NoContent();
        });

        admin.MapPut("/discovery/devices/{id:long}/ignored", (long id, DiscoveryIgnoreRequest request, Store store) =>
        {
            if (store.GetDiscovered(id) is not { } row) return Results.NotFound();
            store.SetDiscoveredIgnored(id, request.Ignored);
            store.Audit(AdminEndpoints.Actor, request.Ignored ? "discovery.ignored" : "discovery.unignored", row.Name ?? row.Hostname ?? row.Ip, row.Mac);
            return Results.NoContent();
        });

        admin.MapDelete("/discovery/devices/{id:long}", (long id, Store store) =>
        {
            if (store.GetDiscovered(id) is not { } row) return Results.NotFound();
            store.DeleteDiscovered(id);
            store.Audit(AdminEndpoints.Actor, "discovery.forgotten", row.Name ?? row.Hostname ?? row.Ip, row.Mac);
            return Results.NoContent();
        });

        admin.MapPut("/discovery/vendors", (DiscoveryVendorRequest request, Store store) =>
        {
            if (request.Vendor?.Trim() is not { Length: > 0 and <= 100 } vendor) return AgentEndpoints.Error(400, "vendor", "Which maker?");
            var s = store.GetDiscoverySettings();
            var list = (s.IgnoredVendors ?? []).Where(v => !string.Equals(v, vendor, StringComparison.OrdinalIgnoreCase)).ToList();
            if (request.Ignored) list.Add(vendor);
            if (list.Count > 200) return AgentEndpoints.Error(400, "vendors", "That's too many makers to ignore.");
            store.SaveDiscoverySettings(s with { IgnoredVendors = list });
            store.Audit(AdminEndpoints.Actor, request.Ignored ? "discovery.vendor_ignored" : "discovery.vendor_unignored", vendor, null);
            return Results.NoContent();
        });

        admin.MapPut("/discovery/unifi", async (UniFiRequest request, NetworkDiscovery discovery, Store store, CancellationToken ct) =>
        {
            var (ok, message) = await discovery.SaveUniFiAsync(request.Url, request.Site, request.ApiKey, ct);
            if (!ok) return AgentEndpoints.Error(400, "unifi", message);
            store.Audit(AdminEndpoints.Actor, "discovery.unifi_saved", store.GetDiscoverySettings().UniFi?.Url, message);
            return Results.Ok(new { message });
        });

        admin.MapDelete("/discovery/unifi", (NetworkDiscovery discovery, Store store) =>
        {
            discovery.RemoveUniFi();
            store.Audit(AdminEndpoints.Actor, "discovery.unifi_removed", null, null);
            return Results.NoContent();
        });
    }

    /// <summary>A PC sending back its scan. The job's own token is the only key.</summary>
    public static void MapDiscoveryAgent(RouteGroupBuilder agent)
    {
        agent.MapPost("/discovery/jobs/{id:guid}/results", (Guid id, PcScanReport report, HttpContext http, NetworkDiscovery discovery) =>
        {
            var (status, error) = discovery.ReceivePcScan(id, http.Request.Headers["X-Job-Token"], report);
            return status switch
            {
                204 => Results.NoContent(),
                404 => Results.NotFound(),
                _ => AgentEndpoints.Error(status, "bad_scan", error ?? "Not accepted."),
            };
        });
    }
}
