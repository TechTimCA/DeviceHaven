using DeviceHaven.Shared;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Software;

namespace DeviceHaven.Server.Endpoints;

public sealed record AppRetryRequest(IReadOnlyList<Guid>? DeviceIds);
public sealed record AppAssignmentsRequest(IReadOnlyList<AppAssignmentInput>? Assignments);

/// <summary>
/// Apps: catalog apps (always latest, with winget) and packages (an approved version kept on the server)
/// in one list, with where each stands on every PC.
/// </summary>
public static class AppEndpoints
{
    /// <summary>The newest version of an app, from the list its computers use.</summary>
    private static Func<string, string?> Newest(AppLibrary windows, MacAppLibrary macs) => id => MacApps.IsId(id) ? macs.NewestVersion(id) : windows.NewestVersion(id);

    public static void MapAppsAdmin(RouteGroupBuilder admin)
    {
        admin.MapGet("/apps", (Store store, AppLibrary library, MacAppLibrary macs) => new { apps = store.ListApps(Newest(library, macs)) });

        admin.MapGet("/apps/catalog/{id}", (string id, Store store, AppLibrary library, MacAppLibrary macs) =>
            store.GetCatalogAppStatus(id, Newest(library, macs)) is { } a ? Results.Ok(new { app = a.App, devices = a.Devices }) : Results.NotFound());

        admin.MapGet("/apps/package/{id:guid}", (Guid id, Store store) =>
            store.GetPackageAppStatus(id) is { } a ? Results.Ok(new { app = a.App, devices = a.Devices }) : Results.NotFound());

        // Assignments: Required, Available, Uninstall and Excluded, to every PC, groups, smart groups or single PCs.
        admin.MapPut("/apps/catalog/{id}/assignments", (string id, AppAssignmentsRequest request, Store store, AppLibrary library, MacAppLibrary macs) =>
        {
            if (store.GetCatalogApp(id) is not { } app) return Results.NotFound();
            return SaveAssignments(store, Store.CatalogKey(app.Id), app.Name, request, (MacApps.IsId(app.Id) ? macs.PortalFacts(app.Id) : library.PortalFacts(app.Id)).Category,
                () => store.GetCatalogAppStatus(app.Id, Newest(library, macs))?.App);
        });

        admin.MapPut("/apps/package/{id:guid}/assignments", (Guid id, AppAssignmentsRequest request, Store store) =>
        {
            if (store.GetPackage(id) is not { } package) return Results.NotFound();
            return SaveAssignments(store, Store.PackageKey(id), package.Name, request, null, () => store.GetPackageAppStatus(id)?.App);
        });

        // Retry the PCs where it failed (all of them, or the ones given).
        admin.MapPost("/apps/catalog/{id}/retry", (string id, AppRetryRequest request, Store store) =>
        {
            if (store.GetCatalogApp(id) is not { } app) return Results.NotFound();
            var count = store.RetryCatalogApp(app, request.DeviceIds, AdminEndpoints.Actor);
            if (count > 0) store.Audit(AdminEndpoints.Actor, "apps.retry", app.Name, $"{count} PC(s)");
            return Results.Ok(new { devices = count });
        });

        admin.MapPost("/apps/package/{id:guid}/retry", (Guid id, AppRetryRequest request, Store store) =>
        {
            if (store.GetPackage(id) is not { } package) return Results.NotFound();
            var count = store.RetryPackage(package, request.DeviceIds, AdminEndpoints.Actor);
            if (count > 0) store.Audit(AdminEndpoints.Actor, "package.retry", package.Name, $"{package.Version} to {count} PC(s)");
            return Results.Ok(new { devices = count });
        });
    }

    private static IResult SaveAssignments(Store store, string key, string name, AppAssignmentsRequest request, string? category, Func<ManagedApp?> reload)
    {
        var wanted = request.Assignments ?? [];
        var had = store.RequiredOn(key);
        if (store.SetAppAssignments(key, wanted, AdminEndpoints.Actor!, category) is { } problem)
            return AgentEndpoints.Error(400, "invalid_assignments", problem);
        var app = reload();
        store.StageAppChange(key, name, app?.PackageId is null ? null : app.Version, had, newVersion: false, AdminEndpoints.Actor);
        string Names(IReadOnlyList<AppTarget>? list) => list is { Count: > 0 } ? string.Join(", ", list.Select(t => t.Name)) : "none";
        store.Audit(AdminEndpoints.Actor, "apps.assignments", name, app is null ? null
            : $"Required: {Names(app.Required)}; Available: {Names(app.Available)}; Uninstall: {Names(app.Uninstall)}; Excluded: {Names(app.Excluded)}");
        return Results.Ok(new { app });
    }
}
