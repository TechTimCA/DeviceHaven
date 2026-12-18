using DeviceHaven.Server.Data;
using DeviceHaven.Server.Software;

namespace DeviceHaven.Server.Endpoints;

public sealed record AppRetryRequest(IReadOnlyList<Guid>? DeviceIds);

/// <summary>
/// Apps: catalog apps (always latest, with winget) and packages (an approved version kept on the server)
/// in one list, with where each stands on every PC.
/// </summary>
public static class AppEndpoints
{
    public static void MapAppsAdmin(RouteGroupBuilder admin)
    {
        admin.MapGet("/apps", (Store store, AppLibrary library) => new { apps = store.ListApps(library.NewestVersion) });

        admin.MapGet("/apps/catalog/{id}", (string id, Store store, AppLibrary library) =>
            store.GetCatalogAppStatus(id, library.NewestVersion) is { } a ? Results.Ok(new { app = a.App, devices = a.Devices }) : Results.NotFound());

        admin.MapGet("/apps/package/{id:guid}", (Guid id, Store store) =>
            store.GetPackageAppStatus(id) is { } a ? Results.Ok(new { app = a.App, devices = a.Devices }) : Results.NotFound());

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
}
