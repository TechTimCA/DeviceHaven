using DeviceHaven.Server.Data;
using DeviceHaven.Shared;
using DeviceHaven.Server.Software;

namespace DeviceHaven.Server.Endpoints;

public sealed record LibraryPackageRequest(string? Id, IReadOnlyList<long>? GroupIds);

/// <summary>The app library: find an app by name, see how it would install, then add it to the catalog or make a package.</summary>
public static class LibraryEndpoints
{
    /// <summary>?platform=macos asks for Mac apps; anything else is Windows, as before there were Macs.</summary>
    private static bool ForMacs(HttpContext http) => http.Request.Query["platform"] == AgentPlatforms.MacOS;

    public static void MapLibraryAdmin(RouteGroupBuilder admin)
    {
        // Search by name. With nothing typed: your catalog and the suggested apps.
        admin.MapGet("/library", async (HttpContext http, AppLibrary library, MacAppLibrary macs, Store store) =>
        {
            var q = http.Request.Query["q"].ToString().Trim();
            bool InCatalog(string id) => store.GetCatalogApp(id) is not null;
            string? problem = null;
            if (ForMacs(http))
            {
                if (macs.UpdatedAt is null) problem = await macs.RefreshAsync(false, http.RequestAborted);
                else _ = macs.RefreshAsync(false, CancellationToken.None);
                return Results.Ok(new { results = q.Length >= 2 ? macs.Search(q, InCatalog) : [], updatedAt = macs.UpdatedAt, problem });
            }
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

        // Browse: a page of apps by category, publisher and words, with how many each category has.
        // Each app says whether you already manage it, and where (its page in All apps).
        admin.MapGet("/library/browse", async (HttpContext http, AppLibrary library, MacAppLibrary macs, Store store) =>
        {
            var query = http.Request.Query;
            string? problem = null;
            var mac = ForMacs(http);
            if (mac)
            {
                if (macs.UpdatedAt is null) problem = await macs.RefreshAsync(false, http.RequestAborted);
                else _ = macs.RefreshAsync(false, CancellationToken.None);
            }
            else if (library.UpdatedAt is null) problem = await library.RefreshAsync(false, http.RequestAborted);
            else _ = library.RefreshAsync(false, CancellationToken.None);
            var category = query["category"].ToString().Trim();
            if (category.Length > 0 && !LibraryCategories.IsKnown(category)) return AgentEndpoints.Error(400, "category", "There's no such category.");
            var skip = int.TryParse(query["skip"], out var s) ? s : 0;
            var take = int.TryParse(query["take"], out var t) ? t : 50;
            var popular = CatalogSuggestions.Apps.Select(a => a.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var (page, categories) = mac ? macs.Browse(category, query["publisher"].ToString(), query["q"].ToString(), skip, take)
                : library.Browse(category, query["publisher"].ToString(), query["q"].ToString(), skip, take, popular);
            var catalog = store.ListCatalog().ToDictionary(a => a.Id, a => a.Id, StringComparer.OrdinalIgnoreCase);
            var packages = store.ListPackages().GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);
            var apps = page.Apps.Select(a => new
            {
                a.Id, a.Name, a.Version, a.Publisher, a.Categories,
                managed = catalog.ContainsKey(a.Id) ? $"catalog/{a.Id}" : !mac && packages.TryGetValue(a.Name, out var pid) ? $"package/{pid}" : null,
            });
            return Results.Ok(new { apps, total = page.Total, categories, updatedAt = mac ? macs.UpdatedAt : library.UpdatedAt, problem });
        });

        admin.MapGet("/library/publishers", (HttpContext http, AppLibrary library, MacAppLibrary macs) =>
            Results.Ok(new { publishers = (ForMacs(http) ? macs.Publishers() : library.Publishers()).Select(p => new { name = p.Name, count = p.Count }) }));

        admin.MapGet("/library/app", async (HttpContext http, AppLibrary library, MacAppLibrary macs, Store store) =>
        {
            var id = http.Request.Query["id"].ToString().Trim();
            if (!PackageIds.IsValid(id)) return AgentEndpoints.Error(400, "id", "That isn't an app ID.");
            if (MacApps.IsId(id) && macs.UpdatedAt is null) await macs.RefreshAsync(false, http.RequestAborted);
            if (MacApps.IsId(id)) return macs.Details(id, store.GetCatalogApp(id) is not null) is { } m ? Results.Ok(m) : AgentEndpoints.Error(404, "app", "That app isn't in the library.");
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
