using System.Text.RegularExpressions;
using DeviceHaven.Server.Security;

namespace DeviceHaven.Server.Endpoints;

public sealed record MicrosoftSignInRequest(bool Enabled, string? TenantId, string? ClientId, string? ClientSecret,
    string? AdminGroup, string? TechnicianGroup, string? ViewerGroup);

/// <summary>Settings for signing in with Microsoft Entra ID (admins only).</summary>
public static partial class SignInEndpoints
{
    [GeneratedRegex("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")]
    private static partial Regex GuidPattern();

    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9.-]{1,250}\.[a-zA-Z]{2,}$")]
    private static partial Regex DomainPattern();

    public static void MapSignInAdmin(RouteGroupBuilder admin)
    {
        admin.MapGet("/sign-in/microsoft", (HttpContext http, EntraSignIn entra) =>
        {
            if (!AdminEndpoints.CurrentPrincipal.Value!.IsAdmin) return AgentEndpoints.Error(403, "admins_only", "Only admins can see that.");
            var s = entra.Settings;
            return Results.Ok(new
            {
                s.Enabled, s.TenantId, s.ClientId, secretSet = s.SecretSealed is not null,
                s.AdminGroup, s.TechnicianGroup, s.ViewerGroup, ready = entra.Ready,
                redirectUri = EntraSignIn.RedirectUri(http),
            });
        });

        admin.MapPut("/sign-in/microsoft", (MicrosoftSignInRequest r, EntraSignIn entra, Data.Store store) =>
        {
            if (!AdminEndpoints.CurrentPrincipal.Value!.IsAdmin) return AgentEndpoints.Error(403, "admins_only", "Only admins can change sign-in.");
            var tenant = r.TenantId?.Trim();
            var client = r.ClientId?.Trim();
            if (tenant is { Length: > 0 } && !GuidPattern().IsMatch(tenant) && !DomainPattern().IsMatch(tenant))
                return AgentEndpoints.Error(400, "tenant", "The tenant is its directory ID (a GUID) or a domain like contoso.onmicrosoft.com.");
            if (client is { Length: > 0 } && !GuidPattern().IsMatch(client))
                return AgentEndpoints.Error(400, "client", "The application (client) ID is a GUID from the app registration's overview page.");
            foreach (var g in new[] { r.AdminGroup, r.TechnicianGroup, r.ViewerGroup })
                if (g is { Length: > 0 } && !GuidPattern().IsMatch(g.Trim()))
                    return AgentEndpoints.Error(400, "group", "Groups are their object IDs (GUIDs) from Entra ID.");

            var before = entra.Settings;
            var secret = r.ClientSecret is null ? before.SecretSealed : r.ClientSecret.Trim().Length == 0 ? null : entra.Seal(r.ClientSecret);
            var saved = new EntraSettings(r.Enabled, Blank(tenant), Blank(client), secret, Blank(r.AdminGroup), Blank(r.TechnicianGroup), Blank(r.ViewerGroup));
            if (saved.Enabled && (saved.TenantId is null || saved.ClientId is null || saved.SecretSealed is null))
                return AgentEndpoints.Error(400, "incomplete", "To turn it on, fill in the tenant, the application ID and a client secret.");
            entra.Save(saved);
            if (before.TenantId != saved.TenantId) entra.Reset();
            store.Audit(AdminEndpoints.Actor, "signin.microsoft_settings", saved.TenantId,
                $"{(saved.Enabled ? "On" : "Off")}, app {saved.ClientId}, secret {(r.ClientSecret is null ? "kept" : secret is null ? "removed" : "changed")}");
            return Results.Ok(new { saved.Enabled, ready = entra.Ready });
        });
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
