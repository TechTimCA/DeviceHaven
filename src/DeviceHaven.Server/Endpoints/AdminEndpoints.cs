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
    string InstallCommand,
    string? InternetUrl = null,
    string? InternetInstallCommand = null,
    string? LinuxInstallCommand = null,
    string? InternetLinuxInstallCommand = null,
    string? MacInstallCommand = null,
    string? InternetMacInstallCommand = null);

public sealed record DeviceCommandRequest(string Kind, string? Title, string? Message, int? DeadlineMinutes, int? ForceInMinutes = null);

public sealed record BroadcastRequest(string Kind, string? Title, string? Message, int? DeadlineMinutes, IReadOnlyList<Guid>? DeviceIds, int? ForceInMinutes = null);

public sealed record ApproveRequest(IReadOnlyList<ApprovalItem> Items);

public sealed record ServerInfo(string Version, string ServerUrl, string Fingerprint, int DeviceCount,
    string? InternetUrl = null, int AgentPort = 0, string? ConsoleNetworks = null);
public sealed record InternetAddressRequest(string? Url);
public sealed record AgentUpdateModeRequest(string? Mode);
public sealed record RemoteRequest(bool ViewOnly = false);

public sealed record NewUserRequest(string? Username, string? Password, string? Role, IReadOnlyList<long>? Groups = null);
public sealed record ScopeRequest(IReadOnlyList<long>? Groups);
public sealed record RoleRequest(string? Role);
public sealed record NewApiKeyRequest(string? Name, string? Role);
public sealed record Me(string Name, string Role, IReadOnlyList<long>? Groups = null);
public sealed record GroupRequest(string? Name, UpdatePolicy? Policy);
public sealed record CertificateInspectRequest(string? Store, string? File);
public sealed record DeviceGroupRequest(long GroupId);
public sealed record DeviceNameRequest(string? Name);
public sealed record DestinationRequest(string? Name, string? Kind, DestinationConfig? Config);
public sealed record DestinationUpdate(bool Enabled);
public sealed record CatalogAddRequest(string? Id, string? Name, string? Publisher, bool SelfService);
public sealed record CatalogUpdate(bool SelfService);
public sealed record AppJobRequest(IReadOnlyList<string>? AppIds, IReadOnlyList<Guid>? DeviceIds, bool Uninstall = false);
public sealed record PackageSettingsRequest(string? Name, string? Version, string? InstallArgs, string? UninstallArgs, string? DetectName, int? TimeoutMinutes, IReadOnlyList<long>? GroupIds);
public sealed record PackageJobRequest(IReadOnlyList<Guid>? DeviceIds, bool Uninstall = false);
public sealed record ScheduleRequest(string? Name, bool Enabled, string? Kind, string? ItemId, int? RestartMinutes, string? Message,
    ScheduleTargets? Targets, ScheduleWhen? When, bool WakeFirst, int? CatchUpHours);
public sealed record ScriptSaveRequest(string? Name, string? Description, string? Body, int TimeoutSeconds = 300);
public sealed record ScriptRunRequest(long? ScriptId, string? Name, string? Body, int TimeoutSeconds, IReadOnlyList<Guid>? DeviceIds);
public sealed record ToolRequest(string? Kind, int? Pid, string? Name, string? Action, string? Log, int? Hours, bool? ErrorsOnly);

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

            // Browsers open WebSockets as GET (HTTP/1.1) or CONNECT (HTTP/2) and can't add headers to them.
            // Their protection is the Origin check instead: a page on another site can't open one.
            if (http.WebSockets.IsWebSocketRequest)
            {
                if (!principal.IsApiKey && !SameOrigin(http))
                    return AgentEndpoints.Error(StatusCodes.Status403Forbidden, "origin", "Not allowed from another site.");
                if (!principal.CanAct) return AgentEndpoints.Error(StatusCodes.Status403Forbidden, "read_only", "Your account can view but not change anything.");
                CurrentPrincipal.Value = principal;
                if (principal.Groups is { } wsGroups)
                {
                    http.RequestServices.GetRequiredService<Store>().LimitTo(wsGroups);
                    if (Access.DeviceInPath(http.Request.Path.Value) is { } wsDevice && !Store.InScope(wsDevice)) return Results.NotFound();
                }
                return await next(context);
            }

            var reading = HttpMethods.IsGet(http.Request.Method);
            if (!reading && !principal.IsApiKey && !http.Request.Headers.ContainsKey(AuthEndpoints.CsrfHeader))
                return AgentEndpoints.Error(StatusCodes.Status400BadRequest, "csrf", "Missing request header.");
            if (Access.Problem(principal, http.Request.Method, http.Request.Path.Value ?? "") is { } denied) return denied;

            CurrentPrincipal.Value = principal;
            if (principal.Groups is { } groups)
            {
                var store = http.RequestServices.GetRequiredService<Store>();
                store.LimitTo(groups);
                // Anything about one PC: only PCs in this person's groups (others look like they don't exist).
                if (Access.DeviceInPath(http.Request.Path.Value) is { } deviceId && !Store.InScope(deviceId))
                    return Results.NotFound();
            }
            return await next(context);
        });

        admin.MapGet("/me", () => new Me(CurrentPrincipal.Value!.Name, CurrentPrincipal.Value.Role, CurrentPrincipal.Value.Groups));

        // ---------- People and API keys (admins only) ----------

        admin.MapGet("/users", (AuthService users) =>
            RequireAdmin() ?? Results.Ok(users.ListUsers()));

        admin.MapPost("/users", (NewUserRequest request, AuthService users, Store store) =>
        {
            if (RequireAdmin() is { } denied) return denied;
            var role = request.Role ?? Roles.Viewer;
            if (!Roles.IsValid(role)) return AgentEndpoints.Error(400, "invalid_role", "Role must be admin, technician or viewer.");
            if (AuthService.UsernameProblem(request.Username) is { } u) return AgentEndpoints.Error(400, "invalid_username", u);
            if (Passwords.Problem(request.Password, request.Username) is { } p) return AgentEndpoints.Error(400, "weak_password", p);
            if (ScopeProblem(store, request.Groups) is { } scopeProblem) return AgentEndpoints.Error(400, "invalid_groups", scopeProblem);
            if (users.CreateUser(request.Username!, request.Password!, role) is not { } id)
                return AgentEndpoints.Error(409, "exists", "That username is already taken.");
            if (request.Groups is not null && role != Roles.Admin) users.SetScope(id, request.Groups.Distinct().ToList());
            store.Audit(Actor, "user.created", request.Username!.Trim(), $"Role {role}{(request.Groups is { } g && role != Roles.Admin ? $", groups {string.Join(", ", g)}" : "")}");
            return Results.Ok(new { id });
        });

        admin.MapPut("/users/{id:long}/role", (long id, RoleRequest request, AuthService users, Store store) =>
        {
            if (RequireAdmin() is { } denied) return denied;
            if (!Roles.IsValid(request.Role)) return AgentEndpoints.Error(400, "invalid_role", "Role must be admin, technician or viewer.");
            var target = users.ListUsers().FirstOrDefault(x => x.Id == id);
            if (target is null) return Results.NotFound();
            if (target.Role == Roles.Admin && request.Role != Roles.Admin && users.CountAdmins() == 1)
                return AgentEndpoints.Error(409, "last_admin", "There must always be at least one admin.");
            users.SetRole(id, request.Role!);
            store.Audit(Actor, "user.role_changed", target.Username, request.Role);
            return Results.NoContent();
        });

        admin.MapPut("/users/{id:long}/scope", (long id, ScopeRequest request, AuthService users, Store store) =>
        {
            if (RequireAdmin() is { } denied) return denied;
            var target = users.ListUsers().FirstOrDefault(x => x.Id == id);
            if (target is null) return Results.NotFound();
            if (ScopeProblem(store, request.Groups) is { } problem) return AgentEndpoints.Error(400, "invalid_groups", problem);
            users.SetScope(id, request.Groups?.Distinct().ToList());
            var names = store.ListGroups().Where(g => request.Groups?.Contains(g.Id) == true).Select(g => g.Name);
            store.Audit(Actor, "user.scope_changed", target.Username, request.Groups is null ? "Every group" : string.Join(", ", names));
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
            if (!Roles.IsValid(role)) return AgentEndpoints.Error(400, "invalid_role", "Role must be admin, technician or viewer.");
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

        admin.MapGet("/server", (Store store, CertificateProvider certs, IOptions<ServerOptions> options, ServerAddresses addresses, AccessGate gate) =>
            new ServerInfo(
                typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
                options.Value.ResolvePublicUrl(),
                Fingerprint.Display(certs.Fingerprint),
                store.ListDevices().Count(d => !d.Revoked),
                addresses.InternetUrl, options.Value.AgentPort, gate.ConsoleNetworksText));

        // ---------- Remote screen ----------

        admin.MapPost("/devices/{id:guid}/remote", (Guid id, RemoteRequest request, Store store, RemoteRelay relay) =>
        {
            if (store.GetDevice(id) is not { } detail || detail.Device.Revoked) return Results.NotFound();
            var (_, groupName, policy) = store.GetDeviceGroup(id);
            var session = relay.Create(id, detail.Device.Hostname, Actor!, request.ViewOnly);
            var payload = System.Text.Json.JsonSerializer.Serialize(
                new RemotePayload(session.Id, session.Token, Actor!, request.ViewOnly, policy.RemoteUnattended, policy.RemoteAtSignIn), ProtocolJson.Default.RemotePayload);
            store.CreateCommand(id, CommandKinds.RemoteStart, payload, Actor!);
            store.Audit(Actor, "remote.requested", detail.Device.Hostname,
                $"{(request.ViewOnly ? "view only" : "view and control")}{(policy.RemoteUnattended ? $", unattended ({groupName})" : ", user asked to allow")}");
            return Results.Ok(new { sessionId = session.Id, unattended = policy.RemoteUnattended });
        });

        // The console's side of a session (a WebSocket). Admins only, and only the admin who asked.
        admin.Map("/remote/{sessionId:guid}", async (Guid sessionId, HttpContext http, RemoteRelay relay) =>
        {
            if (!http.WebSockets.IsWebSocketRequest) return Results.BadRequest();
            if (CurrentPrincipal.Value is not { CanAct: true } me) return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (relay.Find(sessionId) is not { } session || session.Admin != me.Name) return Results.NotFound();
            using var socket = await http.WebSockets.AcceptWebSocketAsync();
            await relay.RunViewerAsync(session, socket, http.RequestAborted);
            return Results.Empty;
        });

        // ---------- Agent updates ----------

        admin.MapGet("/agent-updates", (Store store, AgentPackage package) =>
        {
            var current = package.Current;
            var devices = store.ListDevices().Where(d => !d.Revoked).ToList();
            return new
            {
                mode = store.GetAgentUpdateMode(),
                available = current,
                outdated = current is null ? 0 : devices.Count(d => AgentUpdateOffer.IsNewer(current.Version, d.AgentVersion)),
                total = devices.Count,
            };
        });

        admin.MapPut("/agent-updates", (AgentUpdateModeRequest request, Store store) =>
        {
            if (request.Mode is not (AgentUpdateModes.Automatic or AgentUpdateModes.Staged or AgentUpdateModes.Manual))
                return AgentEndpoints.Error(400, "invalid_mode", "Choose auto, staged or manual.");
            store.SetAgentUpdateMode(request.Mode);
            store.Audit(Actor, "agent_updates.mode", request.Mode);
            return Results.NoContent();
        });

        admin.MapPost("/devices/{id:guid}/update-agent", (Guid id, Store store, AgentPackage package) =>
        {
            if (package.Current is null) return AgentEndpoints.Error(409, "no_package", "This server doesn't carry an agent installer.");
            if (!store.RequestAgentUpdate(id, true)) return Results.NotFound();
            store.Audit(Actor, "agent_update.requested", id.ToString(), package.Current.Version);
            return Results.NoContent();
        });

        // The address PCs away from home use (forwarded on your router to the agent port).
        admin.MapPut("/server/internet-address", (InternetAddressRequest request, Store store) =>
        {
            var (url, error) = ServerAddresses.Validate(request.Url);
            if (error is not null) return AgentEndpoints.Error(400, "invalid_url", error);
            store.SetInternetUrl(url);
            store.Audit(Actor, "server.internet_address", url ?? "(removed)");
            return Results.Ok(new { internetUrl = url });
        });

        // Network settings: the address PCs use at home, where the console opens from, and trusted proxies.
        admin.MapGet("/server/network", (HttpContext http, NetworkConfig network, AccessGate gate, IOptions<ServerOptions> options) =>
        {
            var saved = network.Saved;
            var home = options.Value.ResolvePublicUrl();
            return Results.Ok(new
            {
                homeUrl = saved.HomeUrl, consoleNetworks = saved.ConsoleNetworks, trustedProxies = saved.TrustedProxies,
                effectiveHomeUrl = home, homeWarning = NetworkConfig.AddressWarning(home),
                effective = network.Effective, consoleNetworksText = gate.ConsoleNetworksText,
                proxiesSeen = gate.UntrustedProxiesSeen(), yourAddress = http.Connection.RemoteIpAddress?.ToString(),
            });
        });

        admin.MapPut("/server/network", (NetworkSettings request, HttpContext http, NetworkConfig network, AccessGate gate, Store store) =>
        {
            string? home = null;
            if (!string.IsNullOrWhiteSpace(request.HomeUrl))
            {
                var (url, error) = ServerAddresses.Validate(request.HomeUrl);
                if (error is not null) return AgentEndpoints.Error(400, "invalid_url", "Enter the home address like https://192.168.1.225:8443");
                home = url;
            }
            if (AccessGate.Problem(request.ConsoleNetworks, allowWords: true) is { } c) return AgentEndpoints.Error(400, "invalid_networks", c);
            if (AccessGate.Problem(request.TrustedProxies, allowWords: false) is { } p) return AgentEndpoints.Error(400, "invalid_proxies", p);
            var settings = new NetworkSettings(home, Trim(request.ConsoleNetworks), Trim(request.TrustedProxies));

            // Never lock yourself out: the console must still open from where you are now.
            var probe = new AccessGate(Options.Create(new ServerOptions { ConsoleNetworks = settings.ConsoleNetworks ?? network.Effective.ConsoleNetworks }),
                TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<AccessGate>.Instance);
            if (http.Connection.RemoteIpAddress is { } me && !probe.ConsoleAllowedFrom(me))
                return AgentEndpoints.Error(400, "lockout", $"That would stop the console opening from where you are now ({me}). Include your own network.");

            store.SaveNetworkSettings(settings);
            network.Apply();
            store.Audit(Actor, "server.network_changed", null,
                $"Home address: {settings.HomeUrl ?? "(default)"}; console from: {settings.ConsoleNetworks ?? "(default)"}; trusted proxies: {settings.TrustedProxies ?? "(none)"}");
            return Results.Ok(new { saved = true });

            static string? Trim(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        });

        admin.MapGet("/enrollment-codes", (Store store) => store.ListEnrollmentCodes());

        admin.MapDelete("/enrollment-codes/{id}", (string id, Store store) =>
        {
            if (!store.CancelEnrollmentCode(id)) return Results.NotFound();
            store.Audit(Actor, "enrollment_code.cancelled", id);
            return Results.NoContent();
        });

        admin.MapPost("/enrollment-codes", (CreateEnrollmentCodeRequest request, Store store,
            CertificateProvider certs, IOptions<ServerOptions> options, ServerAddresses addresses, AgentPackage package) =>
        {
            var hours = Math.Clamp(request.ValidHours ?? 24, 1, 168);
            var uses = Math.Clamp(request.MaxUses ?? 1, 1, 1000);
            var (code, expires) = store.CreateEnrollmentCode(TimeSpan.FromHours(hours), request.Note, uses);
            var url = options.Value.ResolvePublicUrl();
            var fingerprint = certs.Fingerprint;
            store.Audit(Actor, "enrollment_code.created", null, $"Valid {hours}h for {uses} PC(s){(request.Note is null ? "" : $": {request.Note}")}");
            string Command(string server) => $"msiexec /i DeviceHaven-Agent.msi /qn SERVERURL=\"{server}\" ENROLLCODE=\"{code}\" FINGERPRINT=\"{fingerprint}\"";
            var internet = addresses.InternetUrl;
            var linux = package.LinuxRuntimes.Count > 0;
            var mac = package.Program(AgentRuntimes.MacArm64) is not null;
            string Mac(string server) => MacInstallScript.Command(server, certs.PublicKeyPin, code);
            string Linux(string server) => LinuxInstallScript.Command(server, certs.PublicKeyPin, code);
            return Results.Ok(new EnrollmentCodeResponse(
                code, expires, uses, url, Fingerprint.Display(fingerprint), Command(url),
                internet, internet is null ? null : Command(internet),
                linux ? Linux(url) : null, linux && internet is not null ? Linux(internet) : null,
                mac ? Mac(url) : null, mac && internet is not null ? Mac(internet) : null));
        });

        admin.MapGet("/devices", (Store store, LiveHub live) =>
            store.ListDevices().Select(d => d with { Live = live.IsConnected(d.Id) }));

        admin.MapGet("/devices/{id:guid}", (Guid id, Store store, LiveHub live) =>
            store.GetDevice(id) is { } device
                ? Results.Ok(device with { Device = device.Device with { Live = live.IsConnected(id) } })
                : Results.NotFound());

        admin.MapDelete("/devices/{id:guid}", (Guid id, Store store) =>
        {
            if (!store.RevokeDevice(id)) return Results.NotFound();
            store.Audit(Actor, "device.revoked", id.ToString());
            return Results.NoContent();
        });

        // Is this PC healthy, and if not, why: the Diagnostics tab.
        admin.MapGet("/devices/{id:guid}/diagnostics", (Guid id, DeviceDiagnostics diagnostics) =>
            diagnostics.For(id) is { } report ? Results.Ok(report) : Results.NotFound());

        admin.MapGet("/devices/{id:guid}/updates", (Guid id, Store store) => store.GetDeviceUpdates(id));

        admin.MapGet("/devices/{id:guid}/commands", (Guid id, Store store) => store.ListCommands(id));

        // One job with its full output: poll this after sending a tool or script.
        admin.MapGet("/commands/{id:guid}", (Guid id, Store store) =>
            store.GetCommand(id) is { } command && (command.DeviceId is not { } owner || Store.InScope(owner)) ? Results.Ok(command) : Results.NotFound());

        // ---------- App catalog ----------

        admin.MapGet("/catalog", (Store store) => new
        {
            apps = store.ListCatalog(),
            suggestions = CatalogSuggestions.Apps.Select(a => new { id = a.Id, name = a.Name, publisher = a.Publisher }),
        });

        admin.MapPost("/catalog", async (CatalogAddRequest request, Store store, DeviceHaven.Server.Software.MacAppLibrary macs, CancellationToken stop) =>
        {
            var id = request.Id?.Trim();
            if (!PackageIds.IsValid(id))
                return AgentEndpoints.Error(400, "invalid_id", "That isn't a winget package ID. Find IDs with \"winget search <name>\" or at winget.run.");
            var name = string.IsNullOrWhiteSpace(request.Name) ? id! : request.Name.Trim();
            if (name.Length > 100) return AgentEndpoints.Error(400, "invalid_name", "Names can be up to 100 characters.");
            string? detect = null;
            if (MacApps.IsId(id))
            {
                // Which app it is on a Mac comes from the library, never from what was typed.
                if (macs.UpdatedAt is null && await macs.RefreshAsync(false, stop) is { } problem) return AgentEndpoints.Error(502, "library", problem);
                if (macs.Get(id!) is not { } mac) return AgentEndpoints.Error(404, "not_in_library", "That Mac app isn't in the app library.");
                (id, detect) = (mac.Id, mac.Detect);
            }
            if (!store.AddCatalogApp(id!, name, request.Publisher?.Trim() is { Length: > 0 and <= 100 } p ? p : null, request.SelfService && detect is null, Actor!, detect))
                return AgentEndpoints.Error(409, "exists", "That app is already in the catalog.");
            store.Audit(Actor, "catalog.added", id, request.SelfService ? "self-service" : null);
            return Results.Ok();
        });

        admin.MapPut("/catalog/{id}", (string id, CatalogUpdate request, Store store) =>
        {
            if (!store.SetSelfService(id, request.SelfService, Actor!)) return Results.NotFound();
            store.Audit(Actor, request.SelfService ? "catalog.self_service_on" : "catalog.self_service_off", id);
            return Results.NoContent();
        });

        admin.MapDelete("/catalog/{id}", (string id, Store store) =>
        {
            if (!store.RemoveCatalogApp(id)) return Results.NotFound();
            store.Audit(Actor, "catalog.removed", id);
            return Results.NoContent();
        });

        // Install or remove catalog apps on chosen PCs (or every PC).
        admin.MapPost("/catalog/jobs", (AppJobRequest request, Store store) =>
        {
            var catalog = store.ListCatalog();
            var apps = (request.AppIds ?? []).Select(a => catalog.FirstOrDefault(c => string.Equals(c.Id, a, StringComparison.OrdinalIgnoreCase)))
                .OfType<CatalogEntry>().DistinctBy(a => a.Id).ToList();
            if (apps.Count == 0) return AgentEndpoints.Error(400, "no_apps", "Pick at least one app from the catalog.");
            var devices = Targets(store, request.DeviceIds);
            var kind = request.Uninstall ? CommandKinds.UninstallApps : CommandKinds.InstallApps;
            var count = store.QueueAppJob(kind, apps, devices, Actor!);
            if (count == 0 && devices.Count > 0) return apps.All(a => a.Platform == AgentPlatforms.MacOS)
                ? AgentEndpoints.Error(400, "macs_only", "These are Mac apps, and none of the devices you picked is a Mac.")
                : AgentEndpoints.Error(400, "windows_only", "These are Windows apps, and none of the devices you picked runs Windows.");
            store.Audit(Actor, request.Uninstall ? "apps.uninstall_sent" : "apps.install_sent", $"{count} PC(s)", string.Join(", ", apps.Select(a => a.Id)));
            return Results.Ok(new { devices = count });
        });

        // ---------- Your own packages (MSI/EXE) ----------

        admin.MapGet("/packages", (Store store, PackageFiles files) => new { packages = store.ListPackages(), maxMB = files.MaxBytes / (1024 * 1024) });

        admin.MapGet("/packages/{id:guid}", (Guid id, Store store) =>
            store.GetPackage(id) is { } package ? Results.Ok(new { package, devices = store.ListDeployments(id) }) : Results.NotFound());

        // The file is the request body; its name and the settings come in the query string.
        admin.MapPost("/packages", async (HttpContext http, Store store, PackageFiles files, Uploads uploads) =>
        {
            var q = http.Request.Query;
            var (upload, uploadError) = UploadEndpoints.Named(http, uploads);
            if (uploadError is not null) return uploadError;
            using var uploaded = upload is null ? null : new UploadedBody(upload);
            var fileName = Path.GetFileName(upload?.FileName ?? q["fileName"].ToString());
            if (PackageKinds.FromFileName(fileName) is not { } kind)
                return AgentEndpoints.Error(400, "file_type", "Upload an .msi or .exe file.");
            var settings = PackageSettingsFrom(q, Path.GetFileNameWithoutExtension(fileName));
            if (CheckPackageSettings(settings, kind) is { } problem) return problem;

            AllowBigBody(http, files);
            var (saved, error) = await files.ReceiveAsync(uploaded?.Stream ?? http.Request.Body, kind, http.RequestAborted);
            if (saved is null) return AgentEndpoints.Error(400, "bad_file", error!);
            var id = Guid.NewGuid();
            files.Keep(saved, id);
            store.AddPackage(id, fileName, kind, saved.Sha256, saved.SizeBytes, settings, Actor);
            store.Audit(Actor, "package.added", settings.Name, $"{fileName}, {settings.Version}, SHA-256 {saved.Sha256}");
            return Results.Ok(store.GetPackage(id));
        });

        // A newer version: replaces the file. PCs in assigned groups get it at their next check-in.
        admin.MapPost("/packages/{id:guid}/file", async (Guid id, HttpContext http, Store store, PackageFiles files, Uploads uploads) =>
        {
            if (store.GetPackage(id) is not { } package) return Results.NotFound();
            var (upload, uploadError) = UploadEndpoints.Named(http, uploads);
            if (uploadError is not null) return uploadError;
            using var uploaded = upload is null ? null : new UploadedBody(upload);
            var fileName = Path.GetFileName(upload?.FileName ?? http.Request.Query["fileName"].ToString());
            if (PackageKinds.FromFileName(fileName) is not { } kind)
                return AgentEndpoints.Error(400, "file_type", "Upload an .msi or .exe file.");
            var version = Clip(http.Request.Query["version"].ToString().Trim(), 50);
            if (string.IsNullOrEmpty(version)) return AgentEndpoints.Error(400, "version", "Give the new version number.");
            if (version == package.Version) return AgentEndpoints.Error(400, "version", "That's the version already uploaded. Give the new version number.");
            if (kind == PackageKinds.Exe && string.IsNullOrWhiteSpace(package.InstallArgs))
                return AgentEndpoints.Error(400, "install_args", "Set the silent install switches for this package first.");

            AllowBigBody(http, files);
            var (saved, error) = await files.ReceiveAsync(uploaded?.Stream ?? http.Request.Body, kind, http.RequestAborted);
            if (saved is null) return AgentEndpoints.Error(400, "bad_file", error!);
            files.Keep(saved, id);
            store.ReplacePackageFile(id, fileName, kind, saved.Sha256, saved.SizeBytes, version);
            store.StageAppChange(Store.PackageKey(id), package.Name, version, store.RequiredOn(Store.PackageKey(id)), newVersion: true, Actor);
            store.Audit(Actor, "package.new_version", package.Name, $"{package.Version} → {version}, SHA-256 {saved.Sha256}");
            return Results.Ok(store.GetPackage(id));
        });

        admin.MapPut("/packages/{id:guid}", (Guid id, PackageSettingsRequest request, Store store) =>
        {
            if (store.GetPackage(id) is not { } package) return Results.NotFound();
            var settings = new PackageSettings(
                (request.Name ?? package.Name).Trim(), (request.Version ?? package.Version).Trim(),
                Blank(request.InstallArgs), Blank(request.UninstallArgs), Blank(request.DetectName),
                request.TimeoutMinutes ?? package.TimeoutMinutes, request.GroupIds ?? package.GroupIds);
            if (CheckPackageSettings(settings, package.Kind) is { } problem) return problem;
            var had = store.RequiredOn(Store.PackageKey(id));
            store.UpdatePackage(id, settings);
            store.StageAppChange(Store.PackageKey(id), settings.Name, settings.Version, had, newVersion: settings.Version != package.Version, Actor);
            store.Audit(Actor, "package.updated", settings.Name,
                settings.GroupIds.Count > 0 ? $"assigned to group(s) {string.Join(", ", settings.GroupIds)}" : "not assigned to any group");
            return Results.Ok(store.GetPackage(id));
        });

        admin.MapDelete("/packages/{id:guid}", (Guid id, Store store, PackageFiles files) =>
        {
            if (store.GetPackage(id) is not { } package) return Results.NotFound();
            store.DeletePackage(id);
            files.Remove(id);
            store.Audit(Actor, "package.deleted", package.Name, package.Version);
            return Results.NoContent();
        });

        admin.MapPost("/packages/{id:guid}/jobs", (Guid id, PackageJobRequest request, Store store) =>
        {
            if (store.GetPackage(id) is not { } package) return Results.NotFound();
            if (!request.Uninstall && package.Kind == PackageKinds.Exe && string.IsNullOrWhiteSpace(package.InstallArgs))
                return AgentEndpoints.Error(400, "install_args", "Set the silent install switches for this package first.");
            var devices = Targets(store, request.DeviceIds);
            var count = store.QueuePackageJob(package, !request.Uninstall, devices, Actor);
            if (count == 0 && devices.Count > 0) return AgentEndpoints.Error(400, "windows_only", "These are Windows apps, and none of the devices you picked runs Windows.");
            store.Audit(Actor, request.Uninstall ? "package.uninstall_sent" : "package.install_sent", package.Name, $"{package.Version} to {count} PC(s)");
            return Results.Ok(new { devices = count });
        });

        ImagingEndpoints.MapImagingAdmin(admin);
        SecurityEndpoints.MapSecurityAdmin(admin);
        DeviceToolsEndpoints.MapDeviceToolsAdmin(admin);
        MonitoringEndpoints.MapMonitoringAdmin(admin);
        AutomationEndpoints.MapAutomationAdmin(admin);
        LostEndpoints.MapLostAdmin(admin);
        ConfigurationEndpoints.MapConfigurationAdmin(admin);
        PolicyEndpoints.MapPolicyAdmin(admin);
        ViewEndpoints.MapViewAdmin(admin);
        UploadEndpoints.MapUploadAdmin(admin);
        LibraryEndpoints.MapLibraryAdmin(admin);
        AppEndpoints.MapAppsAdmin(admin);
        UpdateRingEndpoints.MapRingsAdmin(admin);
        QualityUpdateEndpoints.MapQualityAdmin(admin);
        BaselineEndpoints.MapBaselineAdmin(admin);
        VulnerabilityEndpoints.MapVulnerabilityAdmin(admin);
        RequestEndpoints.MapRequestAdmin(admin);
        SignInEndpoints.MapSignInAdmin(admin);
        BackupEndpoints.MapBackupAdmin(admin);
        RolloutEndpoints.MapRolloutAdmin(admin);
        ServerUpdateEndpoints.Map(admin);
        ImagingEndpoints.MapNetworkBootAdmin(admin);
        DiscoveryEndpoints.MapDiscoveryAdmin(admin);

        // ---------- Wake-on-LAN ----------

        admin.MapPost("/devices/{id:guid}/wake", async (Guid id, WakeService wake, HttpContext http) =>
        {
            var result = await wake.WakeAsync(id, Actor, http.RequestAborted);
            return result.Sent ? Results.Ok(result) : AgentEndpoints.Error(409, "cant_wake", result.Message);
        });

        // ---------- Scheduled jobs ----------

        admin.MapGet("/schedules", (Store store) => new { schedules = store.ListSchedules(), timeZone = store.Time.LocalTimeZone.DisplayName });

        admin.MapPost("/schedules", (ScheduleRequest request, Store store) => SaveSchedule(null, request, store));
        admin.MapPut("/schedules/{id:long}", (long id, ScheduleRequest request, Store store) =>
            store.GetSchedule(id) is null ? Results.NotFound() : SaveSchedule(id, request, store));

        admin.MapDelete("/schedules/{id:long}", (long id, Store store) =>
        {
            if (store.GetSchedule(id) is not { } job) return Results.NotFound();
            store.DeleteSchedule(id);
            store.Audit(Actor, "schedule.deleted", job.Name);
            return Results.NoContent();
        });

        admin.MapPost("/schedules/{id:long}/run", async (long id, Store store, Scheduler scheduler, HttpContext http) =>
        {
            if (store.GetSchedule(id) is not { } job) return Results.NotFound();
            var result = await scheduler.RunAsync(job, store.Time.GetUtcNow(), http.RequestAborted);
            store.Audit(Actor, "schedule.run_now", job.Name, result);
            return Results.Ok(new { result });
        });

        // ---------- Scripts ----------

        admin.MapGet("/scripts", (Store store) => store.ListScripts());

        // Ready-made scripts that ship with DeviceHaven.
        admin.MapGet("/script-library", () => ScriptLibrary.Items.Select(x => new
        {
            x.Id, x.Category, x.Title, x.Description, x.Body, x.TimeoutSeconds, x.Changes, x.NeedsRestart,
        }));

        admin.MapPost("/scripts", (ScriptSaveRequest request, Store store) => SaveScript(null, request, store));
        admin.MapPut("/scripts/{id:long}", (long id, ScriptSaveRequest request, Store store) =>
            store.ListScripts().Any(s => s.Id == id) ? SaveScript(id, request, store) : Results.NotFound());

        admin.MapDelete("/scripts/{id:long}", (long id, Store store) =>
        {
            if (!store.DeleteScript(id)) return Results.NotFound();
            store.Audit(Actor, "script.deleted", id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return Results.NoContent();
        });

        // Run a saved script, or one typed in, on chosen PCs. Returns one job per PC to poll.
        admin.MapPost("/scripts/run", (ScriptRunRequest request, Store store) =>
        {
            string name, body;
            var timeout = request.TimeoutSeconds;
            if (request.ScriptId is { } scriptId)
            {
                if (store.ListScripts().FirstOrDefault(s => s.Id == scriptId) is not { } saved) return Results.NotFound();
                (name, body, timeout) = (saved.Name, saved.Body, saved.TimeoutSeconds);
            }
            else
            {
                name = string.IsNullOrWhiteSpace(request.Name) ? "Quick script" : request.Name.Trim();
                body = request.Body ?? "";
            }
            if (body.Trim().Length == 0 || body.Length > 100_000) return AgentEndpoints.Error(400, "invalid_script", "The script is empty or over 100,000 characters.");
            timeout = Math.Clamp(timeout <= 0 ? 300 : timeout, 10, 3600);

            var devices = Targets(store, request.DeviceIds);
            if (store.GetApprovalSettings().ScriptPcs is { } limit && devices.Count > limit)
            {
                var change = store.CreateChangeRequest(ChangeKinds.Script, $"Run {Clip(name, 100)} on {devices.Count} PCs",
                    System.Text.Json.JsonSerializer.Serialize(new ScriptChange(Clip(name, 100)!, body, timeout, devices)), Actor!);
                return Results.Accepted(value: new { request = change, message = $"Sent for approval: scripts on more than {limit} PCs need a second admin." });
            }
            return Results.Ok(new { jobs = RunScript(store, Clip(name, 100)!, body, timeout, devices, Actor!) });
        });

        // ---------- Remote tools (processes, services, event log) ----------

        admin.MapPost("/devices/{id:guid}/tools", (Guid id, ToolRequest request, Store store) =>
        {
            if (store.GetDevice(id) is not { } detail || detail.Device.Revoked) return Results.NotFound();
            string? payload = null;
            switch (request.Kind)
            {
                case CommandKinds.ListProcesses or CommandKinds.ListServices:
                    break;
                case CommandKinds.StopProcess when request.Pid is > 4:
                    payload = System.Text.Json.JsonSerializer.Serialize(new ProcessPayload(request.Pid.Value, Clip(request.Name, 260)), ProtocolJson.Default.ProcessPayload);
                    break;
                case CommandKinds.ControlService when request.Action is "start" or "stop" or "restart" && request.Name is { Length: > 0 and <= 256 }:
                    payload = System.Text.Json.JsonSerializer.Serialize(new ServicePayload(request.Name, request.Action), ProtocolJson.Default.ServicePayload);
                    break;
                case CommandKinds.ReadEventLog:
                    payload = System.Text.Json.JsonSerializer.Serialize(new EventLogPayload(request.Log ?? "System", Math.Clamp(request.Hours ?? 24, 1, 720), 200, request.ErrorsOnly ?? true), ProtocolJson.Default.EventLogPayload);
                    break;
                default:
                    return AgentEndpoints.Error(400, "invalid_tool", "Unknown tool, or details missing.");
            }
            var commandId = store.CreateCommand(id, request.Kind!, payload, Actor!);
            // Looking is logged too; changing something (stopping a process or service) always is.
            store.Audit(Actor, $"tool.{request.Kind}", detail.Device.Hostname, request.Kind switch
            {
                CommandKinds.StopProcess => $"{request.Name} ({request.Pid})",
                CommandKinds.ControlService => $"{request.Action} {request.Name}",
                CommandKinds.ReadEventLog => request.Log,
                _ => null,
            });
            return Results.Ok(new { commandId, blocked = store.ScriptsAllowed(id) == false });
        });

        // Scan now, send a message, ask for a restart: one PC.
        admin.MapPost("/devices/{id:guid}/commands", (Guid id, DeviceCommandRequest request, Store store) =>
        {
            if (store.GetDevice(id) is not { Device.Revoked: false }) return Results.NotFound();
            var (payload, error) = BuildPayload(request.Kind, request.Title, request.Message, request.DeadlineMinutes, request.ForceInMinutes);
            if (error is not null) return AgentEndpoints.Error(StatusCodes.Status400BadRequest, "invalid_command", error);
            var commandId = store.CreateCommand(id, request.Kind, payload, Actor);
            store.Audit(Actor, $"command.{request.Kind}", id.ToString(), Describe(request.Kind, request.Title, request.Message, request.DeadlineMinutes, request.ForceInMinutes));
            return Results.Ok(new { id = commandId });
        });

        // The same, for several PCs or all of them.
        admin.MapPost("/commands/broadcast", (BroadcastRequest request, Store store) =>
        {
            var (payload, error) = BuildPayload(request.Kind, request.Title, request.Message, request.DeadlineMinutes, request.ForceInMinutes);
            if (error is not null) return AgentEndpoints.Error(StatusCodes.Status400BadRequest, "invalid_command", error);
            var targets = store.ListDevices().Where(d => !d.Revoked)
                .Where(d => request.DeviceIds is not { Count: > 0 } || request.DeviceIds.Contains(d.Id)).ToList();
            foreach (var device in targets) store.CreateCommand(device.Id, request.Kind, payload, Actor);
            store.Audit(Actor, $"command.{request.Kind}", $"{targets.Count} device(s)", Describe(request.Kind, request.Title, request.Message, request.DeadlineMinutes, request.ForceInMinutes));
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

        admin.MapGet("/groups", (Store store) => store.ListGroups().Where(g => Store.GroupInScope(g.Id))
            .Select(g => g with { Policy = Security.WifiSecrets.ForConsole(g.Policy) }).ToList());

        // Reads a certificate file the console is about to add to a group, so what's shown is what the file says.
        admin.MapPost("/certificates/inspect", (CertificateInspectRequest request) =>
        {
            byte[] file;
            try { file = Convert.FromBase64String(request.File ?? ""); }
            catch (FormatException) { return AgentEndpoints.Error(400, "invalid_certificate", "That file couldn't be read."); }
            var (certificate, error) = Security.Certificates.FromFile(request.Store ?? "", file);
            return certificate is null ? AgentEndpoints.Error(400, "invalid_certificate", error!) : Results.Ok(certificate);
        });

        admin.MapPost("/groups", (GroupRequest request, Store store, Security.WifiSecrets wifi) =>
        {
            if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Trim().Length > 64)
                return AgentEndpoints.Error(400, "invalid_name", "Give the group a name of up to 64 characters.");
            UpdatePolicy? policy = null;
            if (BlockedAppProblem(request.Policy) is { } blockedProblem) return AgentEndpoints.Error(400, "invalid_app", blockedProblem);
            if (request.Policy?.Browser?.Problem() is { } browserProblem) return AgentEndpoints.Error(400, "invalid_browser", browserProblem);
            if (request.Policy is not null)
            {
                var (sealedPolicy, error) = wifi.Seal(request.Policy, UpdatePolicy.Default);
                if (error is not null) return AgentEndpoints.Error(400, "invalid_wifi", error);
                policy = sealedPolicy;
            }
            if (store.CreateGroup(request.Name) is not { } id) return AgentEndpoints.Error(409, "exists", "There's already a group with that name.");
            if (policy is not null) store.UpdateGroup(id, request.Name, KeepUpdateSettings(policy, UpdatePolicy.Default));
            store.Audit(Actor, "group.created", request.Name.Trim());
            return Results.Ok(new { id });
        });

        admin.MapPut("/groups/{id:long}", (long id, GroupRequest request, Store store, Security.WifiSecrets wifi) =>
        {
            var existing = store.ListGroups().FirstOrDefault(g => g.Id == id);
            if (existing is null) return Results.NotFound();
            var name = string.IsNullOrWhiteSpace(request.Name) ? existing.Name : request.Name.Trim();
            if (name.Length > 64) return AgentEndpoints.Error(400, "invalid_name", "Group names can be up to 64 characters.");
            var policy = request.Policy ?? existing.Policy;
            if (BlockedAppProblem(request.Policy) is { } blockedProblem) return AgentEndpoints.Error(400, "invalid_app", blockedProblem);
            if (request.Policy?.Browser?.Problem() is { } browserProblem) return AgentEndpoints.Error(400, "invalid_browser", browserProblem);
            if (request.Policy is not null)
            {
                var (sealedPolicy, error) = wifi.Seal(request.Policy, existing.Policy);
                if (error is not null) return AgentEndpoints.Error(400, "invalid_wifi", error);
                policy = sealedPolicy;
            }
            // Update settings live in update rings now; the group keeps what it had (for the record), whatever is sent.
            policy = KeepUpdateSettings(policy, existing.Policy).Normalize();
            if (!store.UpdateGroup(id, name, policy)) return AgentEndpoints.Error(409, "exists", "There's already a group with that name.");
            store.Audit(Actor, "group.policy_changed", name,
                $"Windows {(policy.WindowsManaged ? "only through DeviceHaven" : "as Windows decides")}; " +
                $"settings {policy.Settings?.Count ?? 0} + {policy.Registry?.Count ?? 0} registry; blocked programs {string.Join(", ", policy.BlockedApps ?? [])}; admins {(policy.AdminRights is { } ar ? $"only {string.Join(", ", ar.Allowed ?? [])}" : "not managed")}; browsers {(policy.Browser is { } b ? $"{(b.ChromeExtensions?.Count ?? 0) + (b.EdgeExtensions?.Count ?? 0)} extensions installed, {(b.OnlyListedExtensions ? "others blocked" : "others allowed")}, {b.BlockedSites?.Count ?? 0} sites blocked{(b.NoPasswordManager ? ", no password manager" : "")}" : "not set")}; printers {policy.Printers?.Count ?? 0}; Wi-Fi {string.Join(", ", (policy.Wifi ?? []).Select(w => w.Ssid))}; " +
                $"certificates {string.Join(", ", (policy.Certificates ?? []).Select(c => $"{c.Subject} ({c.Store}, {c.Thumbprint[..8]})"))}; admin passwords {(policy.AdminPassword is { } a ? $"on ({a.Account}, {a.RotateDays}d)" : "off")}; remote at sign-in {(policy.RemoteAtSignIn ? "on" : "off")}");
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

        admin.MapPut("/devices/{id:guid}/group", (Guid id, DeviceGroupRequest request, Store store, AutomationEngine automation) =>
        {
            var group = store.ListGroups().FirstOrDefault(g => g.Id == request.GroupId);
            if (group is not null && !Store.GroupInScope(group.Id))
                return AgentEndpoints.Error(403, "not_your_group", "You can only move PCs into your own groups.");
            var before = store.GetDevice(id)?.Device.GroupId;
            if (group is null || !store.SetDeviceGroup(id, request.GroupId)) return Results.NotFound();
            store.Audit(Actor, "device.group_changed", id.ToString(), group.Name);
            if (before != request.GroupId) automation.Fire(AutomationTriggers.JoinedGroup, id, request.GroupId);
            return Results.NoContent();
        });

        admin.MapPut("/devices/{id:guid}/name", (Guid id, DeviceNameRequest request, Store store) =>
        {
            var name = request.Name?.Trim();
            if (name is { Length: > 64 }) return AgentEndpoints.Error(400, "name_too_long", "Keep the name to 64 characters or fewer.");
            if (name is not null && name.Any(char.IsControl)) return AgentEndpoints.Error(400, "invalid_name", "The name can't contain line breaks or control characters.");
            if (!store.SetDisplayName(id, name)) return Results.NotFound();
            store.Audit(Actor, "device.renamed", id.ToString(), string.IsNullOrEmpty(name) ? "(computer name)" : name);
            return Results.NoContent();
        });

        admin.MapGet("/updates", (Store store) => store.WithRollout(store.ListUpdateGroups()));

        admin.MapPost("/updates/decline", (ApproveRequest request, Store store) =>
        {
            var count = store.Decline(request.Items ?? [], Actor!);
            store.Audit(Actor, "updates.declined", null, string.Join(", ", (request.Items ?? []).Take(20).Select(i => $"{i.Kind}:{i.Key}")));
            return Results.Ok(new { declined = count });
        });

        admin.MapPost("/updates/undecline", (ApproveRequest request, Store store) =>
        {
            var count = store.Decline(request.Items ?? [], Actor!, declined: false);
            store.Audit(Actor, "updates.undeclined", null, string.Join(", ", (request.Items ?? []).Take(20).Select(i => $"{i.Kind}:{i.Key}")));
            return Results.Ok(new { restored = count });
        });

        admin.MapPost("/updates/approve", (ApproveRequest request, Store store) =>
        {
            store.Decline(request.Items ?? [], Actor!, declined: false);   // approving by hand takes a decline away
            var count = store.Approve(request.Items ?? [], Actor);
            store.Audit(Actor, "updates.approved", null,
                string.Join(", ", (request.Items ?? []).Take(20).Select(i => $"{i.Kind}:{i.Key}")) + $" ({count} install(s))");
            return Results.Ok(new { installs = count });
        });

        admin.MapGet("/settings/agent", (Store store) => store.GetAgentSettings());

        admin.MapPut("/settings/agent", (AgentSettings settings, Store store, LiveHub live) =>
        {
            // The logo's fingerprint is set only by uploading a logo.
            var logo = store.GetAgentSettings().App?.LogoSha256;
            var saved = store.SaveAgentSettings(settings with { App = (settings.App ?? WindowsAppSettings.Default) with { LogoSha256 = logo } });
            if (!saved.LiveConnection) live.DisconnectAll();
            store.Audit(Actor, "settings.agent.changed", null,
                $"Check-in {saved.CheckInSeconds}s, inventory {saved.InventoryMinutes}m, jitter {saved.JitterPercent}%");
            return saved;
        });

        // The logo in the DeviceHaven app on PCs: a PNG sent as the request body.
        admin.MapGet("/settings/app-logo", (Store store) => store.GetAppLogo() is { } png ? Results.File(png, "image/png") : Results.NotFound());
        admin.MapPut("/settings/app-logo", async (HttpContext http, Store store) =>
        {
            using var body = new MemoryStream();
            var buffer = new byte[16384];
            int n;
            while ((n = await http.Request.Body.ReadAsync(buffer, http.RequestAborted)) > 0)
            {
                body.Write(buffer, 0, n);
                if (body.Length > Store.MaxLogoBytes) return AgentEndpoints.Error(400, "too_big", "The logo can be up to 256 KB.");
            }
            var png = body.ToArray();
            if (Store.CheckLogo(png) is { } problem) return AgentEndpoints.Error(400, "logo", problem);
            var saved = store.SetAppLogo(png);
            store.Audit(Actor, "settings.app_logo", null, $"{png.Length / 1024} KB");
            return Results.Ok(saved);
        });
        admin.MapDelete("/settings/app-logo", (Store store) =>
        {
            var saved = store.SetAppLogo(null);
            store.Audit(Actor, "settings.app_logo", null, "removed");
            return Results.Ok(saved);
        });

        admin.MapGet("/audit", (int? take, Store store) => store.ReadAudit(take ?? 100));
    }

    /// <summary>True when the request's Origin is this server (the console page itself).</summary>
    private static bool SameOrigin(HttpContext http) =>
        Uri.TryCreate(http.Request.Headers.Origin.ToString(), UriKind.Absolute, out var origin)
        && string.Equals(origin.Authority, http.Request.Host.Value, StringComparison.OrdinalIgnoreCase)
        && origin.Scheme == Uri.UriSchemeHttps;

    /// <summary>Why a blocked-program entry can't be used, so the console can say so instead of dropping it.</summary>
    internal static string? BlockedAppProblem(UpdatePolicy? policy)
    {
        foreach (var raw in policy?.BlockedApps ?? [])
        {
            var name = AppBlocking.Normalize(raw);
            if (!AppBlocking.IsFileName(name)) return $"\"{raw}\" isn't a program file name. Use the name of the .exe, like steam.exe.";
            if (AppBlocking.IsProtected(name)) return $"{name} is part of Windows or DeviceHaven, so it can't be blocked.";
        }
        return (policy?.BlockedApps?.Count ?? 0) > AppBlocking.MaxApps ? $"A group can block up to {AppBlocking.MaxApps} programs." : null;
    }

    private static IResult SaveScript(long? id, ScriptSaveRequest request, Store store)
    {
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Trim().Length > 100) return AgentEndpoints.Error(400, "invalid_name", "Give the script a name of up to 100 characters.");
        if (string.IsNullOrWhiteSpace(request.Body) || request.Body.Length > 100_000) return AgentEndpoints.Error(400, "invalid_script", "The script is empty or over 100,000 characters.");
        var saved = store.SaveScript(id, request.Name.Trim(), Clip(request.Description?.Trim(), 300), request.Body,
            Math.Clamp(request.TimeoutSeconds <= 0 ? 300 : request.TimeoutSeconds, 10, 3600), Actor!);
        store.Audit(Actor, id is null ? "script.created" : "script.changed", request.Name.Trim(), $"sha256 {Store.ScriptHash(request.Body)}");
        return Results.Ok(new { id = saved });
    }

    /// <summary>The PCs a job goes to: the ones chosen, or every active PC.</summary>
    /// <summary>Sends a script to PCs: right away, or once a second admin approved it.</summary>
    internal static IReadOnlyList<object> RunScript(Store store, string name, string body, int timeout, IReadOnlyList<Guid> devices, string actor)
    {
        var payload = System.Text.Json.JsonSerializer.Serialize(new ScriptPayload(name, body, timeout), ProtocolJson.Default.ScriptPayload);
        var jobs = devices.Select(d => (object)new { deviceId = d, commandId = store.CreateCommand(d, CommandKinds.RunScript, payload, actor), blocked = store.ScriptsAllowed(d) == false }).ToList();
        store.Audit(actor, "script.run", $"{jobs.Count} PC(s)", $"{name} (sha256 {Store.ScriptHash(body)}, {body.Length} chars)");
        return jobs;
    }

    private static List<Guid> Targets(Store store, IReadOnlyList<Guid>? chosen)
    {
        var active = store.ListDevices().Where(d => !d.Revoked).Select(d => d.Id).ToList();
        return chosen is { Count: > 0 } ? active.Where(chosen.Contains).ToList() : active;
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static PackageSettings PackageSettingsFrom(IQueryCollection q, string defaultName)
    {
        var groups = q["groups"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(g => long.TryParse(g, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0)
            .Where(n => n > 0).ToList();
        return new PackageSettings(
            Blank(q["name"]) ?? defaultName, Blank(q["version"]) ?? "1.0",
            Blank(q["installArgs"]), Blank(q["uninstallArgs"]), Blank(q["detectName"]),
            int.TryParse(q["timeoutMinutes"], System.Globalization.CultureInfo.InvariantCulture, out var t) ? t : 60, groups);
    }

    private static IResult? CheckPackageSettings(PackageSettings s, string kind)
    {
        if (string.IsNullOrWhiteSpace(s.Name) || s.Name.Length > 100) return AgentEndpoints.Error(400, "name", "Give the package a name (up to 100 characters).");
        if (string.IsNullOrWhiteSpace(s.Version) || s.Version.Length > 50) return AgentEndpoints.Error(400, "version", "Give a version (up to 50 characters).");
        foreach (var text in new[] { s.InstallArgs, s.UninstallArgs, s.DetectName })
            if (text is not null && (text.Length > 1000 || text.Any(char.IsControl)))
                return AgentEndpoints.Error(400, "args", "Switches must be one line of up to 1,000 characters.");
        if (kind == PackageKinds.Exe && s.InstallArgs is null)
            return AgentEndpoints.Error(400, "install_args", "Give the silent install switches for this EXE (for example /S, /quiet or /verysilent). Without them it would wait for someone to click through it.");
        if (s.TimeoutMinutes is < 5 or > 240) return AgentEndpoints.Error(400, "timeout", "The time limit must be 5–240 minutes.");
        return null;
    }

    private static IResult SaveSchedule(long? id, ScheduleRequest r, Store store)
    {
        var name = r.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 100) return AgentEndpoints.Error(400, "name", "Give the job a name (up to 100 characters).");
        if (r.Kind is not { } kind || !ScheduleKinds.All.Contains(kind)) return AgentEndpoints.Error(400, "kind", "Choose what the job does.");
        if (r.When is not { } when) return AgentEndpoints.Error(400, "when", "Choose when it runs.");
        if (when.Problem() is { } whenProblem) return AgentEndpoints.Error(400, "when", whenProblem);
        var targets = r.Targets ?? new ScheduleTargets(false, null, null);
        if (targets.IsEmpty) return AgentEndpoints.Error(400, "targets", "Choose which PCs it runs on.");
        string? item = null;
        switch (kind)
        {
            case ScheduleKinds.Script:
                if (!long.TryParse(r.ItemId, out var scriptId) || store.ListScripts().All(x => x.Id != scriptId))
                    return AgentEndpoints.Error(400, "item", "Choose a script from your library.");
                item = scriptId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                break;
            case ScheduleKinds.InstallPackage or ScheduleKinds.UninstallPackage:
                if (!Guid.TryParse(r.ItemId, out var packageId) || store.GetPackage(packageId) is null)
                    return AgentEndpoints.Error(400, "item", "Choose one of your packages.");
                item = packageId.ToString();
                break;
        }
        if (kind == ScheduleKinds.Restart && r.RestartMinutes is not (>= 5 and <= 10_080))
            return AgentEndpoints.Error(400, "restart", "Give people between 5 minutes and 7 days to restart.");
        var shutdown = kind is ScheduleKinds.Shutdown or ScheduleKinds.ShutdownIdle;
        if (shutdown && r.RestartMinutes is not (>= 0 and <= 60))
            return AgentEndpoints.Error(400, "restart", "Warn people between 0 and 60 minutes before shutting down.");
        if (r.CatchUpHours is < 0 or > 168) return AgentEndpoints.Error(400, "catch_up", "Catch-up time must be 0–168 hours.");
        if (r.Message is { Length: > 500 }) return AgentEndpoints.Error(400, "message", "The message is over 500 characters.");

        var save = new ScheduleSave(name, r.Enabled, kind, item, kind == ScheduleKinds.Restart || shutdown ? r.RestartMinutes : null,
            kind == ScheduleKinds.Restart || shutdown ? Blank(r.Message) : null, targets, when, r.WakeFirst && kind != ScheduleKinds.Wake, r.CatchUpHours ?? 12);
        var saved = store.SaveSchedule(id, save, Actor);
        store.Audit(Actor, id is null ? "schedule.created" : "schedule.updated", name, $"{kind}, {when.Describe()}{(r.Enabled ? "" : ", paused")}");
        return Results.Ok(store.GetSchedule(saved));
    }

    private static void AllowBigBody(HttpContext http, PackageFiles files)
    {
        if (http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = files.MaxBytes + 1;
    }

    private static string? Clip(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];

    /// <summary>Only the safe kinds can be sent this way; installs go through approvals.</summary>
    /// <summary>A group's update settings from before update rings: kept as they were, never changed from the console.</summary>
    internal static UpdatePolicy KeepUpdateSettings(UpdatePolicy incoming, UpdatePolicy existing) => incoming with
    {
        WindowsAuto = existing.WindowsAuto, WindowsDelayDays = existing.WindowsDelayDays, SkipDrivers = existing.SkipDrivers,
        AppsAuto = existing.AppsAuto, AppAllowList = existing.AppAllowList, AppDelayDays = existing.AppDelayDays, Window = existing.Window,
        RolloutAfter = existing.RolloutAfter, RolloutPercent = existing.RolloutPercent, DeadlineDays = existing.DeadlineDays,
    };

    internal static (string? Payload, string? Error) BuildPayload(string kind, string? title, string? message, int? deadlineMinutes, int? forceInMinutes = null)
    {
        switch (kind)
        {
            case CommandKinds.ScanInventory or CommandKinds.ScanUpdates:
                return (null, null);
            case CommandKinds.VendorUpdates:
                return (System.Text.Json.JsonSerializer.Serialize(new DriverUpdatePayload(), ProtocolJson.Default.DriverUpdatePayload), null);
            case CommandKinds.Notify:
                if (string.IsNullOrWhiteSpace(message)) return (null, "A message is required.");
                if (message.Length > 500) return (null, "Messages can be up to 500 characters.");
                var t = string.IsNullOrWhiteSpace(title) ? "Message from IT" : title.Trim();
                if (t.Length > 80) return (null, "Titles can be up to 80 characters.");
                return (System.Text.Json.JsonSerializer.Serialize(new NotifyPayload(t, message.Trim()), ProtocolJson.Default.NotifyPayload), null);
            case CommandKinds.RequestRestart:
                if (forceInMinutes is < 0 or > 60) return (null, "A forced restart's warning must be between 0 and 60 minutes.");
                var minutes = forceInMinutes is { } f ? Math.Max(5, f) : deadlineMinutes ?? 240;
                if (minutes is < 5 or > 10_080) return (null, "The restart deadline must be between 5 minutes and 7 days.");
                var reason = string.IsNullOrWhiteSpace(message) ? null : message.Trim();
                if (reason is { Length: > 200 }) return (null, "The reason can be up to 200 characters.");
                return (System.Text.Json.JsonSerializer.Serialize(new RestartPayload(minutes, reason, forceInMinutes), ProtocolJson.Default.RestartPayload), null);
            default:
                return (null, $"'{kind}' can't be sent this way.");
        }
    }

    private static string Describe(string kind, string? title, string? message, int? deadlineMinutes, int? forceInMinutes = null) => kind switch
    {
        CommandKinds.Notify => $"{title ?? "Message from IT"}: {message}",
        CommandKinds.RequestRestart when forceInMinutes is { } f => $"Forced restart {(f == 0 ? "now" : $"in {f} minutes")}{(message is null ? "" : $": {message}")}",
        CommandKinds.RequestRestart => $"Restart within {deadlineMinutes ?? 240} minutes{(message is null ? "" : $": {message}")}",
        _ => "",
    };

    /// <summary>Who made the current request, set by the group filter above.</summary>
    internal static readonly AsyncLocal<Principal?> CurrentPrincipal = new();

    internal static string Actor => CurrentPrincipal.Value?.Name ?? "unknown";

    private static string? ScopeProblem(Store store, IReadOnlyList<long>? groups)
    {
        if (groups is null) return null;
        if (groups.Count == 0) return "Pick at least one group, or let them see every group.";
        var known = store.ListGroups().Select(g => g.Id).ToHashSet();
        return groups.All(known.Contains) ? null : "One of those groups doesn't exist any more.";
    }

    private static IResult? RequireAdmin() =>
        CurrentPrincipal.Value is { IsAdmin: true } ? null
            : AgentEndpoints.Error(StatusCodes.Status403Forbidden, "admins_only", "Only admins can do that.");
}
