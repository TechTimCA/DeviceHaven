using System.Text.Json;
using System.Text.RegularExpressions;
using DeviceHaven.Server.Data;

namespace DeviceHaven.Server.Endpoints;

/// <summary>The device list's extra columns, and saved list views.</summary>
public static partial class ViewEndpoints
{
    /// <summary>Saved views are the one thing viewers may change: their own views only.</summary>
    public const string ViewsPath = "/api/admin/views";

    public static void MapViewAdmin(RouteGroupBuilder admin)
    {
        admin.MapGet("/devices/facts", (Store store) => store.ListDeviceFacts());

        admin.MapGet("/views/{page}", (string page, Store store) =>
            !PagePattern().IsMatch(page)
                ? AgentEndpoints.Error(400, "invalid_page", "Unknown list.")
                : Results.Ok(store.ListViews(page, AdminEndpoints.Actor)));

        admin.MapPost("/views/{page}", (string page, SavedViewRequest request, Store store) =>
        {
            if (!PagePattern().IsMatch(page)) return AgentEndpoints.Error(400, "invalid_page", "Unknown list.");
            var name = request.Name?.Trim() ?? "";
            if (name.Length is 0 or > 60) return AgentEndpoints.Error(400, "invalid_name", "Give the view a name of up to 60 characters.");
            if (request.State.ValueKind != JsonValueKind.Object) return AgentEndpoints.Error(400, "invalid_state", "The view's settings are missing.");
            var state = request.State.GetRawText();
            if (state.Length > Store.MaxViewStateBytes) return AgentEndpoints.Error(400, "too_big", "That view has too many settings to save.");
            var principal = AdminEndpoints.CurrentPrincipal.Value!;
            if (request.Shared && !principal.IsAdmin)
                return AgentEndpoints.Error(403, "read_only", "Only admins can share a view with every technician.");

            var existing = store.ListViews(page, principal.Name)
                .FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));
            if (existing is not null && !string.Equals(existing.Owner, principal.Name, StringComparison.OrdinalIgnoreCase))
                return AgentEndpoints.Error(409, "exists", $"{existing.Owner} already shares a view called {existing.Name}. Pick another name.");

            var id = store.SaveView(page, name, principal.Name, request.Shared, state);
            if (request.Shared) store.Audit(principal.Name, "view.shared", name, $"List: {page}");
            return Results.Ok(store.GetView(id));
        });

        admin.MapDelete("/views/{id:long}", (long id, Store store) =>
        {
            if (store.GetView(id) is not { } view) return Results.NotFound();
            var principal = AdminEndpoints.CurrentPrincipal.Value!;
            var mine = string.Equals(view.Owner, principal.Name, StringComparison.OrdinalIgnoreCase);
            if (!mine && !(view.Shared && principal.IsAdmin))
                return AgentEndpoints.Error(403, "not_yours", "You can only delete your own views.");
            store.DeleteView(id);
            if (view.Shared) store.Audit(principal.Name, "view.deleted", view.Name, $"List: {view.Page}");
            return Results.NoContent();
        });
    }

    [GeneratedRegex("^[a-z][a-z-]{0,31}$")]
    private static partial Regex PagePattern();
}
