using DeviceHaven.Server.Data;
using DeviceHaven.Shared;
using DeviceHaven.Server.Software;

namespace DeviceHaven.Server.Endpoints;

public sealed record LibraryPackageRequest(string? Id, IReadOnlyList<long>? GroupIds);

/// <summary>The app library: find an app by name, see how it would install, then add it to the catalog or make a package.</summary>
public static class LibraryEndpoints
{
    public static void MapLibraryAdmin(RouteGroupBuilder admin)
    {
        // Search by name. With nothing typed: your catalog and the suggested apps.
        admin.MapGet("/library", async (HttpContext http, AppLibrary library, Store store) =>
        {
            var q = http.Request.Query["q"].ToString().Trim();
            bool InCatalog(string id) => store.GetCatalogApp(id) is not null;
            string? problem = null;
            if (library.UpdatedAt is null) problem = await library.RefreshAsync(false, http.RequestAborted);
            else _ = library.RefreshAsync(false, CancellationToken.None);   // a day old: refresh in the background
            var results = q.Length >= 2 ? library.Search(q, InCatalog) : [];
            // Without the internet, search your catalog and the suggestions instead.
            if (results.Count == 0 && q.Length >= 2 && library.UpdatedAt is null)
                results = store.ListCatalog().Select(a => (a.Id, a.Name)).Concat(CatalogSuggestions.Apps.Select(a => (a.Id, a.Name)))
                    .Where(a => a.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || a.Id.Contains(q, StringComparison.OrdinalIgnoreCase))
                    .DistinctBy(a => a.Id, StringComparer.OrdinalIgnoreCase).Take(20)
                    .Select(a => new LibraryApp(a.Id, a.Name, "", InCatalog(a.Id))).ToList();
            return Results.Ok(new { results, updatedAt = library.UpdatedAt, problem });
        });

        admin.MapGet("/library/app", async (HttpContext http, AppLibrary library, Store store) =>
        {
            var id = http.Request.Query["id"].ToString().Trim();
            if (!PackageIds.IsValid(id)) return AgentEndpoints.Error(400, "id", "That isn't an app ID.");
            var (details, problem) = await library.DetailsAsync(id, store.GetCatalogApp(id) is not null, http.RequestAborted);
            return details is null ? AgentEndpoints.Error(404, "app", problem!) : Results.Ok(details);
        });

        // Make a package from the app: the server downloads its installer in the background.
        admin.MapPost("/library/package", async (LibraryPackageRequest r, HttpContext http, AppLibrary library, Store store, PackageFiles files) =>
        {
            if (!PackageIds.IsValid(r.Id)) return AgentEndpoints.Error(400, "id", "That isn't an app ID.");
            var (details, problem) = await library.DetailsAsync(r.Id!, false, http.RequestAborted);
            if (details is null) return AgentEndpoints.Error(404, "app", problem!);
            if (details.Package is null) return AgentEndpoints.Error(409, "no_package", details.WhyNoPackage ?? "No installer for a package.");
            var groups = (r.GroupIds ?? []).Where(g => store.ListGroups().Any(x => x.Id == g)).ToList();
            return Results.Ok(library.StartPackage(details, files, store, AdminEndpoints.Actor, groups));
        });

        admin.MapGet("/library/jobs/{id:guid}", (Guid id, AppLibrary library) =>
            library.GetJob(id) is { } job ? Results.Ok(job) : Results.NotFound());
    }
}
