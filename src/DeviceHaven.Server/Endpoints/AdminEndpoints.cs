using DeviceHaven.Server.Data;
using DeviceHaven.Server.Security;
using DeviceHaven.Shared;
using Microsoft.Extensions.Options;

namespace DeviceHaven.Server.Endpoints;

public sealed record CreateEnrollmentCodeRequest(int? ValidHours, string? Note, int? MaxUses);

public sealed record EnrollmentCodeResponse(
    string Code,
    DateTimeOffset ExpiresAt,
    int MaxUses,
    string ServerUrl,
    string Fingerprint,
    string InstallCommand);

public sealed record DeviceCommandRequest(string Kind, string? Title, string? Message, int? DeadlineMinutes);

public sealed record BroadcastRequest(string Kind, string? Title, string? Message, int? DeadlineMinutes, IReadOnlyList<Guid>? DeviceIds);

public sealed record ApproveRequest(IReadOnlyList<ApprovalItem> Items);

public sealed record ServerInfo(string Version, string ServerUrl, string Fingerprint, int DeviceCount);

public sealed record NewUserRequest(string? Username, string? Password, string? Role);
public sealed record RoleRequest(string? Role);
public sealed record NewApiKeyRequest(string? Name, string? Role);
public sealed record Me(string Name, string Role);
public sealed record GroupRequest(string? Name, UpdatePolicy? Policy);
public sealed record DeviceGroupRequest(long GroupId);
public sealed record DestinationRequest(string? Name, string? Kind, DestinationConfig? Config);
public sealed record DestinationUpdate(bool Enabled);

/// <summary>
/// Dashboard API. Every request needs a signed-in person (who has passed
/// two-step sign-in) or an API key. Read-only accounts can look but not change.
/// </summary>
public static class AdminEndpoints
{
    public static void MapAdminEndpoints(this WebApplication app)
    {
        var admin = app.MapGroup("/api/admin").AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var principal = AuthEndpoints.Resolve(http, http.RequestServices.GetRequiredService<AuthService>());
            if (principal is null)
                return AgentEndpoints.Error(StatusCodes.Status401Unauthorized, "signin_required", "Please sign in.");

            var reading = HttpMethods.IsGet(http.Request.Method);
            if (!reading && !principal.IsApiKey && !http.Request.Headers.ContainsKey(AuthEndpoints.CsrfHeader))
                return AgentEndpoints.Error(StatusCodes.Status400BadRequest, "csrf", "Missing request header.");
            if (!reading && !principal.IsAdmin)
                return AgentEndpoints.Error(StatusCodes.Status403Forbidden, "read_only", "Your account can view but not change anything.");

            CurrentPrincipal.Value = principal;
            return await next(context);
        });

        admin.MapGet("/me", () => new Me(CurrentPrincipal.Value!.Name, CurrentPrincipal.Value.Role));

        // ---------- People and API keys (admins only) ----------

        admin.MapGet("/users", (AuthService users) =>
            RequireAdmin() ?? Results.Ok(users.ListUsers()));

        admin.MapPost("/users", (NewUserRequest request, AuthService users, Store store) =>
        {
            if (RequireAdmin() is { } denied) return denied;
            var role = request.Role ?? Roles.Viewer;
            if (!Roles.IsValid(role)) return AgentEndpoints.Error(400, "invalid_role", "Role must be admin or viewer.");
            if (AuthService.UsernameProblem(request.Username) is { } u) return AgentEndpoints.Error(400, "invalid_username", u);
            if (Passwords.Problem(request.Password, request.Username) is { } p) return AgentEndpoints.Error(400, "weak_password", p);
            if (users.CreateUser(request.Username!, request.Password!, role) is not { } id)
                return AgentEndpoints.Error(409, "exists", "That username is already taken.");
            store.Audit(Actor, "user.created", request.Username!.Trim(), $"Role {role}");
            return Results.Ok(new { id });
        });

        admin.MapPut("/users/{id:long}/role", (long id, RoleRequest request, AuthService users, Store store) =>
        {
            if (RequireAdmin() is { } denied) return denied;
            if (!Roles.IsValid(request.Role)) return AgentEndpoints.Error(400, "invalid_role", "Role must be admin or viewer.");
            var target = users.ListUsers().FirstOrDefault(x => x.Id == id);
            if (target is null) return Results.NotFound();
            if (target.Role == Roles.Admin && request.Role != Roles.Admin && users.CountAdmins() == 1)
                return AgentEndpoints.Error(409, "last_admin", "There must always be at least one admin.");
            users.SetRole(id, request.Role!);
            store.Audit(Actor, "user.role_changed", target.Username, request.Role);
            return Results.NoContent();
        });

        admin.MapPost("/users/{id:long}/reset-mfa", (long id, AuthService users, Store store) =>
        {
            if (RequireAdmin() is { } denied) return denied;
            var target = users.ListUsers().FirstOrDefault(x => x.Id == id);
            if (target is null || !users.ResetMfa(id)) return Results.NotFound();
            store.Audit(Actor, "user.mfa_reset", target.Username);
            return Results.NoContent();
        });

        admin.MapPost("/users/{id:long}/reset-password", (long id, AuthService users, Store store) =>
        {
            if (RequireAdmin() is { } denied) return denied;
            var target = users.ListUsers().FirstOrDefault(x => x.Id == id);
            if (target is null) return Results.NotFound();
            var password = Passwords.NewRandom();
            users.SetPassword(id, password);
            store.Audit(Actor, "user.password_reset", target.Username);
            return Results.Ok(new { password });
        });

        admin.MapDelete("/users/{id:long}", (long id, AuthService users, Store store) =>
        {
            if (RequireAdmin() is { } denied) return denied;
            var target = users.ListUsers().FirstOrDefault(x => x.Id == id);
            if (target is null) return Results.NotFound();
            if (target.Role == Roles.Admin && users.CountAdmins() == 1)
                return AgentEndpoints.Error(409, "last_admin", "You can't remove the last admin.");
            users.DeleteUser(id);
            store.Audit(Actor, "user.deleted", target.Username);
            return Results.NoContent();
        });

        admin.MapGet("/api-keys", (AuthService users) => RequireAdmin() ?? Results.Ok(users.ListApiKeys()));

        admin.MapPost("/api-keys", (NewApiKeyRequest request, AuthService users, Store store) =>
        {
            if (RequireAdmin() is { } denied) return denied;
            var role = request.Role ?? Roles.Viewer;
            if (!Roles.IsValid(role)) return AgentEndpoints.Error(400, "invalid_role", "Role must be admin or viewer.");
            if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 64) return AgentEndpoints.Error(400, "invalid_name", "Give the key a name of up to 64 characters.");
            var (id, key) = users.CreateApiKey(request.Name, role, Actor);
            store.Audit(Actor, "api_key.created", request.Name.Trim(), $"Role {role}");
            return Results.Ok(new { id, key });
        });

        admin.MapDelete("/api-keys/{id:long}", (long id, AuthService users, Store store) =>
        {
            if (RequireAdmin() is { } denied) return denied;
            if (!users.DeleteApiKey(id)) return Results.NotFound();
            store.Audit(Actor, "api_key.deleted", id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return Results.NoContent();
        });

        // ---------- Devices ----------

        admin.MapGet("/server", (Store store, CertificateProvider certs, IOptions<ServerOptions> options) =>
            new ServerInfo(
                typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
                options.Value.ResolvePublicUrl(),
                Fingerprint.Display(certs.Fingerprint),
                store.ListDevices().Count(d => !d.Revoked)));

        admin.MapPost("/enrollment-codes", (CreateEnrollmentCodeRequest request, Store store,
            CertificateProvider certs, IOptions<ServerOptions> options) =>
        {
            var hours = Math.Clamp(request.ValidHours ?? 24, 1, 168);
            var uses = Math.Clamp(request.MaxUses ?? 1, 1, 1000);
            var (code, expires) = store.CreateEnrollmentCode(TimeSpan.FromHours(hours), request.Note, uses);
            var url = options.Value.ResolvePublicUrl();
            var fingerprint = certs.Fingerprint;
            store.Audit(Actor, "enrollment_code.created", null, $"Valid {hours}h for {uses} PC(s){(request.Note is null ? "" : $": {request.Note}")}");
            return Results.Ok(new EnrollmentCodeResponse(
                code, expires, uses, url, Fingerprint.Display(fingerprint),
                $"msiexec /i DeviceHaven-Agent.msi /qn SERVERURL=\"{url}\" ENROLLCODE=\"{code}\" FINGERPRINT=\"{fingerprint}\""));
        });

        admin.MapGet("/devices", (Store store) => store.ListDevices());

        admin.MapGet("/devices/{id:guid}", (Guid id, Store store) =>
            store.GetDevice(id) is { } device ? Results.Ok(device) : Results.NotFound());

        admin.MapDelete("/devices/{id:guid}", (Guid id, Store store) =>
        {
            if (!store.RevokeDevice(id)) return Results.NotFound();
            store.Audit(Actor, "device.revoked", id.ToString());
            return Results.NoContent();
        });

        admin.MapGet("/devices/{id:guid}/updates", (Guid id, Store store) => store.GetDeviceUpdates(id));

        admin.MapGet("/devices/{id:guid}/commands", (Guid id, Store store) => store.ListCommands(id));

        // Scan now, send a message, ask for a restart: one PC.
        admin.MapPost("/devices/{id:guid}/commands", (Guid id, DeviceCommandRequest request, Store store) =>
        {
            if (store.GetDevice(id) is not { Device.Revoked: false }) return Results.NotFound();
            var (payload, error) = BuildPayload(request.Kind, request.Title, request.Message, request.DeadlineMinutes);
            if (error is not null) return AgentEndpoints.Error(StatusCodes.Status400BadRequest, "invalid_command", error);
            var commandId = store.CreateCommand(id, request.Kind, payload, Actor);
            store.Audit(Actor, $"command.{request.Kind}", id.ToString(), Describe(request.Kind, request.Title, request.Message, request.DeadlineMinutes));
            return Results.Ok(new { id = commandId });
        });

        // The same, for several PCs or all of them.
        admin.MapPost("/commands/broadcast", (BroadcastRequest request, Store store) =>
        {
            var (payload, error) = BuildPayload(request.Kind, request.Title, request.Message, request.DeadlineMinutes);
            if (error is not null) return AgentEndpoints.Error(StatusCodes.Status400BadRequest, "invalid_command", error);
            var targets = store.ListDevices().Where(d => !d.Revoked)
                .Where(d => request.DeviceIds is not { Count: > 0 } || request.DeviceIds.Contains(d.Id)).ToList();
            foreach (var device in targets) store.CreateCommand(device.Id, request.Kind, payload, Actor);
            store.Audit(Actor, $"command.{request.Kind}", $"{targets.Count} device(s)", Describe(request.Kind, request.Title, request.Message, request.DeadlineMinutes));
            return Results.Ok(new { devices = targets.Count });
        });

        // ---------- Reports ----------

        admin.MapGet("/reports", () => Store.ReportNames.Select(r => new { name = r.Name, title = r.Title }));
        admin.MapGet("/reports/{name}", (string name, Store store) =>
            store.BuildReport(name) is { } report ? Results.Ok(report) : Results.NotFound());

        // ---------- Alerts ----------

        admin.MapGet("/alerts", (Store store, AlertDestinations destinations) => new
        {
            settings = store.GetAlertSettings(),
            destinations = destinations.List(),
            active = store.ListActiveProblems(),
            history = store.ListAlertHistory(100),
        });

        admin.MapPut("/alerts/settings", (AlertSettings request, Store store) =>
        {
            var saved = store.SaveAlertSettings(request);
            store.Audit(Actor, "alerts.settings_changed", null,
                $"{string.Join(", ", saved.Kinds ?? [])}; offline after {saved.OfflineHours}h; restart after {saved.RestartOverdueHours}h; fixed alerts {(saved.NotifyResolved ? "on" : "off")}");
            return Results.Ok(saved);
        });

        admin.MapPost("/alerts/destinations", (DestinationRequest request, AlertDestinations destinations, Store store) =>
        {
            var (id, error) = destinations.Add(request.Name, request.Kind, request.Config ?? new DestinationConfig());
            if (error is not null) return AgentEndpoints.Error(400, "invalid_destination", error);
            store.Audit(Actor, "alerts.destination_added", request.Name?.Trim(), request.Kind);
            return Results.Ok(new { id });
        });

        admin.MapPut("/alerts/destinations/{id:long}", (long id, DestinationUpdate request, Store store) =>
        {
            if (!store.SetDestinationEnabled(id, request.Enabled)) return Results.NotFound();
            store.Audit(Actor, request.Enabled ? "alerts.destination_enabled" : "alerts.destination_paused", id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return Results.NoContent();
        });

        admin.MapDelete("/alerts/destinations/{id:long}", (long id, Store store) =>
        {
            if (!store.DeleteDestination(id)) return Results.NotFound();
            store.Audit(Actor, "alerts.destination_deleted", id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return Results.NoContent();
        });

        admin.MapPost("/alerts/destinations/{id:long}/test", async (long id, AlertMonitor monitor, AlertDestinations destinations, TimeProvider time,
            Microsoft.Extensions.Options.IOptions<ServerOptions> options, CancellationToken ct) =>
        {
            if (destinations.List().All(d => d.Id != id)) return Results.NotFound();
            var result = await monitor.DeliverAsync(new AlertMessage("test", null, "DeviceHaven", "test", "Test alert",
                "If you can read this, DeviceHaven alerts reach you here.", time.GetUtcNow(), options.Value.ResolvePublicUrl()), ct, id);
            return Results.Ok(new { result });
        });

        // ---------- Groups and update policies ----------

        admin.MapGet("/groups", (Store store) => store.ListGroups());

        admin.MapPost("/groups", (GroupRequest request, Store store) =>
        {
            if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Trim().Length > 64)
                return AgentEndpoints.Error(400, "invalid_name", "Give the group a name of up to 64 characters.");
            if (store.CreateGroup(request.Name) is not { } id) return AgentEndpoints.Error(409, "exists", "There's already a group with that name.");
            if (request.Policy is not null) store.UpdateGroup(id, request.Name, request.Policy);
            store.Audit(Actor, "group.created", request.Name.Trim());
            return Results.Ok(new { id });
        });

        admin.MapPut("/groups/{id:long}", (long id, GroupRequest request, Store store) =>
        {
            var existing = store.ListGroups().FirstOrDefault(g => g.Id == id);
            if (existing is null) return Results.NotFound();
            var name = string.IsNullOrWhiteSpace(request.Name) ? existing.Name : request.Name.Trim();
            if (name.Length > 64) return AgentEndpoints.Error(400, "invalid_name", "Group names can be up to 64 characters.");
            var policy = (request.Policy ?? existing.Policy).Normalize();
            if (!store.UpdateGroup(id, name, policy)) return AgentEndpoints.Error(409, "exists", "There's already a group with that name.");
            store.Audit(Actor, "group.policy_changed", name,
                $"Windows {policy.WindowsAuto} after {policy.WindowsDelayDays}d{(policy.SkipDrivers ? ", no drivers" : "")}; apps {policy.AppsAuto} after {policy.AppDelayDays}d; window {policy.Window?.Describe() ?? "any time"}");
            return Results.NoContent();
        });

        admin.MapDelete("/groups/{id:long}", (long id, Store store) =>
        {
            var existing = store.ListGroups().FirstOrDefault(g => g.Id == id);
            if (existing is null) return Results.NotFound();
            if (existing.IsDefault) return AgentEndpoints.Error(409, "default_group", "The Everyone group can't be deleted.");
            store.DeleteGroup(id);
            store.Audit(Actor, "group.deleted", existing.Name, $"{existing.DeviceCount} PC(s) moved to Everyone");
            return Results.NoContent();
        });

        admin.MapPut("/devices/{id:guid}/group", (Guid id, DeviceGroupRequest request, Store store) =>
        {
            var group = store.ListGroups().FirstOrDefault(g => g.Id == request.GroupId);
            if (group is null || !store.SetDeviceGroup(id, request.GroupId)) return Results.NotFound();
            store.Audit(Actor, "device.group_changed", id.ToString(), group.Name);
            return Results.NoContent();
        });

        admin.MapGet("/updates", (Store store) => store.ListUpdateGroups());

        admin.MapPost("/updates/approve", (ApproveRequest request, Store store) =>
        {
            var count = store.Approve(request.Items ?? [], Actor);
            store.Audit(Actor, "updates.approved", null,
                string.Join(", ", (request.Items ?? []).Take(20).Select(i => $"{i.Kind}:{i.Key}")) + $" ({count} install(s))");
            return Results.Ok(new { installs = count });
        });

        admin.MapGet("/settings/agent", (Store store) => store.GetAgentSettings());

        admin.MapPut("/settings/agent", (AgentSettings settings, Store store) =>
        {
            var saved = store.SaveAgentSettings(settings);
            store.Audit(Actor, "settings.agent.changed", null,
                $"Check-in {saved.CheckInSeconds}s, inventory {saved.InventoryMinutes}m, jitter {saved.JitterPercent}%");
            return saved;
        });

        admin.MapGet("/audit", (int? take, Store store) => store.ReadAudit(take ?? 100));
    }

    /// <summary>Only the safe kinds can be sent this way; installs go through approvals.</summary>
    internal static (string? Payload, string? Error) BuildPayload(string kind, string? title, string? message, int? deadlineMinutes)
    {
        switch (kind)
        {
            case CommandKinds.ScanInventory or CommandKinds.ScanUpdates:
                return (null, null);
            case CommandKinds.Notify:
                if (string.IsNullOrWhiteSpace(message)) return (null, "A message is required.");
                if (message.Length > 500) return (null, "Messages can be up to 500 characters.");
                var t = string.IsNullOrWhiteSpace(title) ? "Message from IT" : title.Trim();
                if (t.Length > 80) return (null, "Titles can be up to 80 characters.");
                return (System.Text.Json.JsonSerializer.Serialize(new NotifyPayload(t, message.Trim()), ProtocolJson.Default.NotifyPayload), null);
            case CommandKinds.RequestRestart:
                var minutes = deadlineMinutes ?? 240;
                if (minutes is < 5 or > 10_080) return (null, "The restart deadline must be between 5 minutes and 7 days.");
                var reason = string.IsNullOrWhiteSpace(message) ? null : message.Trim();
                if (reason is { Length: > 200 }) return (null, "The reason can be up to 200 characters.");
                return (System.Text.Json.JsonSerializer.Serialize(new RestartPayload(minutes, reason), ProtocolJson.Default.RestartPayload), null);
            default:
                return (null, $"'{kind}' can't be sent this way.");
        }
    }

    private static string Describe(string kind, string? title, string? message, int? deadlineMinutes) => kind switch
    {
        CommandKinds.Notify => $"{title ?? "Message from IT"}: {message}",
        CommandKinds.RequestRestart => $"Restart within {deadlineMinutes ?? 240} minutes{(message is null ? "" : $": {message}")}",
        _ => "",
    };

    /// <summary>Who made the current request, set by the group filter above.</summary>
    internal static readonly AsyncLocal<Principal?> CurrentPrincipal = new();

    internal static string Actor => CurrentPrincipal.Value?.Name ?? "unknown";

    private static IResult? RequireAdmin() =>
        CurrentPrincipal.Value is { IsAdmin: true } ? null
            : AgentEndpoints.Error(StatusCodes.Status403Forbidden, "admins_only", "Only admins can do that.");
}
