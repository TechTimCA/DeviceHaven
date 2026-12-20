namespace DeviceHaven.Server.Endpoints;

public sealed record ServerUpdateRequest(string? BackupPassword);

/// <summary>New DeviceHaven releases, and updating this server to the newest one.</summary>
public static class ServerUpdateEndpoints
{
    public static void Map(RouteGroupBuilder admin)
    {
        admin.MapGet("/server/updates", (ServerUpdates updates) => Results.Ok(updates.Status()));

        // Look at the releases page now, rather than wait for the 6-hourly check.
        admin.MapPost("/server/updates/check", async (ServerUpdates updates, CancellationToken ct) =>
        {
            await updates.CheckAsync(ct);
            return Results.Ok(updates.Status());
        });

        // Update to the newest release: a backup first, then the root helper installs it. Signed-in full admins only.
        admin.MapPost("/server/updates/install", (ServerUpdateRequest request, ServerUpdates updates) =>
        {
            if (AdminEndpoints.CurrentPrincipal.Value is not { IsAdmin: true, IsApiKey: false } who)
                return AgentEndpoints.Error(StatusCodes.Status403Forbidden, "admins_only", "Only an admin, signed in to the console, can update the server.");
            try
            {
                var run = updates.Start(who.Name, request.BackupPassword);
                return Results.Accepted("/api/admin/server/updates", run);
            }
            catch (ServerUpdateException ex)
            {
                return AgentEndpoints.Error(ex.Status, ex.Code, ex.Message);
            }
        });
    }
}
