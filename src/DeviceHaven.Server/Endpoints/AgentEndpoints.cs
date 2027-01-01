using DeviceHaven.Server.Data;
using DeviceHaven.Shared;
using Microsoft.AspNetCore.Mvc;

namespace DeviceHaven.Server.Endpoints;

/// <summary>The only endpoints agents can reach.</summary>
public static class AgentEndpoints
{
    public const string EnrollRateLimit = "enroll";
    private const long MaxCheckInBytes = 4 * 1024 * 1024;

    public static void MapAgentEndpoints(this WebApplication app)
    {
        var agent = app.MapGroup("/api/agent");

        agent.MapPost("/enroll", (EnrollRequest request, HttpContext http, Store store, ILogger<Program> log, AutomationEngine automation) =>
        {
            if (string.IsNullOrWhiteSpace(request.EnrollmentCode) || string.IsNullOrWhiteSpace(request.Hostname))
                return Error(StatusCodes.Status400BadRequest, "invalid_request", "Enrolment code and hostname are required.");

            if (request.ProtocolVersion != ProtocolVersion.Current)
                return Error(StatusCodes.Status400BadRequest, "protocol_mismatch",
                    $"This server speaks protocol {ProtocolVersion.Current}; the agent sent {request.ProtocolVersion}.");

            var ip = ClientIp(http);
            var result = store.Enroll(request, ip);
            if (result is null)
            {
                store.Audit($"agent@{ip}", "enroll.rejected", request.Hostname, "Unknown, used or expired code");
                log.LogWarning("Rejected enrolment from {Ip} for {Host}", ip, request.Hostname);
                // Same answer for every kind of bad code, so it can't be probed.
                return Error(StatusCodes.Status403Forbidden, "enrollment_refused", "That enrolment code is not valid.");
            }

            store.Audit($"agent@{ip}", "device.enrolled", result.DeviceId.ToString(), request.Hostname);
            log.LogInformation("Enrolled {Host} as {DeviceId}", request.Hostname, result.DeviceId);
            automation.Fire(AutomationTriggers.Enrolled, result.DeviceId);   // what it does waits for the PC's first check-in
            return Results.Ok(result);
        }).RequireRateLimiting(EnrollRateLimit);

        agent.MapPost("/checkin", (CheckInRequest request, HttpContext http, Store store, ServerAddresses addresses, AgentUpdateRules updates, Security.EscrowService escrow, Security.WifiSecrets wifiSecrets, Software.AppLibrary library, Software.MacAppLibrary macs) =>
        {
            var device = store.Authenticate(BearerToken(http));
            if (device is null)
                return Error(StatusCodes.Status401Unauthorized, "unauthorized", "Device token not recognised.");

            string? storedHash = device.InventoryHash;
            if (request.Inventory is not null)
            {
                storedHash = InventoryHash.Compute(request.Inventory);
            }

            store.RecordCheckIn(device.Id, request.AgentVersion, ClientIp(http),
                request.Inventory, storedHash, request.AgentTime);
            store.SaveRestartPlan(device.Id, request.Restart);

            if (request.Results is { Count: > 0 })
                store.RecordResults(device.Id, request.Results);

            string? updatesHash = device.UpdatesHash;
            if (request.Updates is not null)
            {
                updatesHash = InventoryHash.Compute(request.Updates);
                store.SaveUpdateReport(device.Id, request.Updates, updatesHash);
            }

            // Group rules: approve what the policy allows (and whose ring delay has passed).
            store.AutoApprove(device.Id);

            if (request.Capabilities is { } caps) store.SaveCapabilities(device.Id, caps);
            if (request.Perf is { Count: > 0 } perf) store.SavePerf(device.Id, perf);
            var defenderRequested = false;
            if (request.Defender is { } defender) store.SaveDefender(device.Id, defender, request.DefenderHash);
            else if (request.DefenderHash is { } heldDefender && !string.Equals(heldDefender, store.GetDefenderHash(device.Id), StringComparison.OrdinalIgnoreCase)) defenderRequested = true;
            if (request.SelfServiceRequests is { Count: > 0 } wanted) store.HandleSelfService(device.Id, device.Hostname, wanted);

            // Ask for a full inventory or update list if the server doesn't hold the version the agent has.
            var inventoryRequested = request.InventoryHash is not null
                && !string.Equals(request.InventoryHash, storedHash, StringComparison.OrdinalIgnoreCase);
            var updatesRequested = request.UpdatesHash is not null
                && !string.Equals(request.UpdatesHash, updatesHash, StringComparison.OrdinalIgnoreCase);

            // BitLocker keys: save them when sent; ask for them when the PC's set differs from what's saved (a restored backup, say).
            var escrowRequested = false;
            if (request.RecoveryKeys is { } keys) escrow.SaveRecoveryKeys(device.Id, keys, request.EscrowHash);
            else if (request.EscrowHash is { } held && !string.Equals(held, store.GetEscrowHash(device.Id), StringComparison.OrdinalIgnoreCase)) escrowRequested = true;

            // GPO changes that roll out in stages: from here on this PC has those whose turn it is.
            if (request.DevicePolicyHash is not null) store.OfferPolicyRollouts(device.Id);

            // The group's settings: send them when the PC holds a different set. Only agents that report keys know about them.
            if (request.PolicyResult is { } policyResult) store.SavePolicyResult(device.Id, policyResult);
            PolicyPayload? policy = null;
            if (request.EscrowHash is not null)
            {
                var groupPolicy = store.GroupSettingsFor(device.Id, store.GetDeviceGroup(device.Id).Policy, request.DevicePolicyHash is not null, wifiSecrets.Open);
                if (!string.Equals(request.PolicyHash, groupPolicy.Hash, StringComparison.Ordinal)) policy = groupPolicy;
            }

            // Device policies: agents that know about them say which set they hold (empty for none). Send the PC's set when it differs.
            DevicePolicyPayload? devicePolicy = null;
            if (request.DevicePolicyHash is { } heldPolicy)
            {
                store.SaveDevicePolicyState(device.Id, heldPolicy, request.DevicePolicyResult);
                if (request.DevicePolicyResult is not null) store.CompletePolicyRefresh(device.Id);
                var wantedPolicy = store.ResolveDevicePolicy(device.Id).Payload;
                // Refresh policy now: send it even when the PC holds it, so the agent applies and checks it again, and reports.
                if (!string.Equals(heldPolicy, wantedPolicy.Hash, StringComparison.Ordinal) | store.TakePolicyRefresh(device.Id)) devicePolicy = wantedPolicy;
            }

            // A PC installed from an image: pre-staged group at its first inventory, then its after-install steps.
            if (request.Inventory is { } snapshot) store.InstallInventory(device.Id, snapshot);
            if (request.Inventory is { } inventory) store.ApplyPrestaged(device.Id, inventory, inventory.Networks?.Select(n => n.MacAddress).OfType<string>() ?? []);
            store.AdvanceSetupRun(device.Id);
            store.EnforceAppAssignments(device.Id);
            var selfService = store.SelfServiceAppsFor(device.Id);
            var portal = store.PortalAppsFor(device.Id, id => MacApps.IsId(id) ? macs.PortalFacts(id) : library.PortalFacts(id));
            var agentUpdate = updates.OfferFor(device.Id, request.AgentVersion, request.Runtime);
            if (agentUpdate is null && store.AgentUpdateRequested(device.Id)) store.RequestAgentUpdate(device.Id, false);   // done (or nothing newer)
            return Results.Ok(new CheckInResponse(store.GetAgentSettingsFor(device.Id) with { ServerUrls = addresses.ForAgents() }, inventoryRequested,
                store.TakePendingCommands(device.Id), updatesRequested, selfService, agentUpdate, escrowRequested, policy, defenderRequested, devicePolicy, portal));
        }).WithMetadata(new RequestSizeLimitAttribute(MaxCheckInBytes));

        // The agent installer this server carries. Enrolled PCs only; same pinned connection as check-ins.
        agent.MapGet("/update/{version}", (string version, string? runtime, HttpContext http, Store store, AgentPackage package) =>
        {
            if (store.Authenticate(BearerToken(http)) is null) return Error(StatusCodes.Status401Unauthorized, "unauthorized", "Device token not recognised.");
            if (package.For(runtime) is not { } offer || offer.Version != version) return Results.NotFound();
            return string.IsNullOrEmpty(runtime)
                ? Results.File(package.FilePath, "application/x-msi", AgentPackage.FileName)
                : Results.File(package.ProgramPath(runtime)!, "application/octet-stream", AgentPackage.ProgramFileName);
        });

        // Linux: the install script and the agent it downloads. Open to anyone, like the Windows installer you copy
        // around; enrolling still needs a code. curl pins this server's key, and the script checks the download.
        agent.MapGet("/install/linux.sh", (HttpContext http, AgentPackage package, Security.CertificateProvider certs, ServerAddresses addresses) =>
        {
            var runtimes = package.LinuxRuntimes;
            if (runtimes.Count == 0) return Results.Text("echo 'DeviceHaven: this server has no Linux agent yet. Update the server.' >&2; exit 1\n", "text/x-shellscript", statusCode: 404);
            var server = LinuxInstallScript.ServerFrom(http.Request) ?? addresses.HomeUrl;
            var script = LinuxInstallScript.Build(server, certs.Fingerprint, certs.PublicKeyPin, package.Program(runtimes[0])!.Version,
                runtimes.ToDictionary(r => r, r => package.Program(r)!.Sha256));
            if (script is null) return Results.Text("echo 'DeviceHaven: the server address looks wrong.' >&2; exit 1\n", "text/x-shellscript", statusCode: 400);
            http.Response.Headers.CacheControl = "no-store";
            return Results.Text(script, "text/x-shellscript");
        });

        // The same for Macs with Apple silicon.
        agent.MapGet("/install/macos.sh", (HttpContext http, AgentPackage package, Security.CertificateProvider certs, ServerAddresses addresses) =>
        {
            if (package.Program(AgentRuntimes.MacArm64) is not { } mac) return Results.Text("echo 'DeviceHaven: this server has no Mac agent yet. Update the server.' >&2; exit 1\n", "text/x-shellscript", statusCode: 404);
            var script = MacInstallScript.Build(LinuxInstallScript.ServerFrom(http.Request) ?? addresses.HomeUrl, certs.Fingerprint, certs.PublicKeyPin, mac.Version, mac.Sha256);
            if (script is null) return Results.Text("echo 'DeviceHaven: the server address looks wrong.' >&2; exit 1\n", "text/x-shellscript", statusCode: 400);
            http.Response.Headers.CacheControl = "no-store";
            return Results.Text(script, "text/x-shellscript");
        });

        agent.MapGet("/install/{runtime}", (string runtime, AgentPackage package) =>
            package.Program(runtime) is null
                ? Results.NotFound()
                : Results.File(package.ProgramPath(runtime)!, "application/octet-stream", AgentPackage.ProgramFileName));

        ImagingEndpoints.MapImagingAgent(agent);
        DiscoveryEndpoints.MapDiscoveryAgent(agent);

        // The logo for the DeviceHaven app on the PC; the check-in settings say when it changed.
        agent.MapGet("/app-logo", (HttpContext http, Store store) =>
        {
            if (store.Authenticate(BearerToken(http)) is null) return Error(StatusCodes.Status401Unauthorized, "unauthorized", "Device token not recognised.");
            return store.GetAppLogo() is { } png ? Results.File(png, "image/png") : Results.NotFound();
        });

        // Your own packages: only PCs that were sent the package may download it.
        agent.MapGet("/packages/{id:guid}/file", (Guid id, HttpContext http, Store store, PackageFiles files) =>
        {
            var device = store.Authenticate(BearerToken(http));
            if (device is null) return Error(StatusCodes.Status401Unauthorized, "unauthorized", "Device token not recognised.");
            if (store.GetPackage(id) is not { } package || !store.PackageSentTo(id, device.Id) || !File.Exists(files.PathFor(id))) return Results.NotFound();
            return Results.File(files.PathFor(id), "application/octet-stream", package.FileName, enableRangeProcessing: true);
        });

        // Managed admin password: the PC sends the new password before it sets it, then says whether setting it worked.
        agent.MapPost("/admin-password", (AdminPasswordEscrow escrowed, HttpContext http, Store store, Security.EscrowService escrow) =>
        {
            var device = store.Authenticate(BearerToken(http));
            if (device is null) return Error(StatusCodes.Status401Unauthorized, "unauthorized", "Device token not recognised.");
            return escrow.StageAdminPassword(device.Id, escrowed)
                ? Results.NoContent()
                : Error(StatusCodes.Status409Conflict, "not_requested", "This server didn't ask for that password change.");
        });
        agent.MapPost("/admin-password/applied", (AdminPasswordApplied applied, HttpContext http, Store store) =>
        {
            var device = store.Authenticate(BearerToken(http));
            if (device is null) return Error(StatusCodes.Status401Unauthorized, "unauthorized", "Device token not recognised.");
            if (!store.FinishAdminPassword(device.Id, applied.RotationId, applied.Applied, applied.Message)) return Results.NotFound();
            store.Audit($"device:{device.Hostname}", applied.Applied ? "admin_password.changed" : "admin_password.failed", device.Id.ToString(), applied.Message);
            return Results.NoContent();
        });

        // Remote screen: the PC's side of a session it was asked to join (device token + one-time session token).
        agent.Map("/remote/{sessionId:guid}", async (Guid sessionId, HttpContext http, Store store, RemoteRelay relay) =>
        {
            if (!http.WebSockets.IsWebSocketRequest) return Results.BadRequest();
            var device = store.Authenticate(BearerToken(http));
            var session = relay.Find(sessionId);
            if (device is null || session is null || session.DeviceId != device.Id || !relay.TokenMatches(session, http.Request.Headers["X-Remote-Token"]))
                return Error(StatusCodes.Status401Unauthorized, "unauthorized", "Not your session.");
            using var socket = await http.WebSockets.AcceptWebSocketAsync();
            await relay.RunPcAsync(session, socket, http.RequestAborted);
            return Results.Empty;
        });

        agent.MapPost("/remote/{sessionId:guid}/refuse", (Guid sessionId, RemoteRefusal refusal, HttpContext http, Store store, RemoteRelay relay) =>
        {
            var device = store.Authenticate(BearerToken(http));
            var session = relay.Find(sessionId);
            if (device is null || session is null || session.DeviceId != device.Id || !relay.TokenMatches(session, http.Request.Headers["X-Remote-Token"]))
                return Error(StatusCodes.Status401Unauthorized, "unauthorized", "Not your session.");
            relay.Refused(session, string.IsNullOrWhiteSpace(refusal.Reason) ? "Refused" : refusal.Reason.Length > 200 ? refusal.Reason[..200] : refusal.Reason);
            return Results.NoContent();
        });

        // Live connection: a WebSocket the server uses to say "check in now". Same device token as check-ins.
        agent.Map("/live", async (HttpContext http, Store store, LiveHub hub) =>
        {
            if (!http.WebSockets.IsWebSocketRequest) return Results.BadRequest();
            var device = store.Authenticate(BearerToken(http));
            if (device is null) return Error(StatusCodes.Status401Unauthorized, "unauthorized", "Device token not recognised.");
            if (!store.GetAgentSettings().LiveConnection) return Error(StatusCodes.Status403Forbidden, "live_off", "Live connections are switched off.");

            using var socket = await http.WebSockets.AcceptWebSocketAsync();
            await hub.RunAsync(device.Id, socket, http.RequestAborted);
            return Results.Empty;
        });
    }

    /// <summary>The address the agent connected from, shown as IPv4 when it is an IPv4-mapped address.</summary>
    internal static string? ClientIp(HttpContext http)
    {
        var ip = http.Connection.RemoteIpAddress;
        if (ip is null) return null;
        return (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();
    }

    internal static string? BearerToken(HttpContext http)
    {
        var header = http.Request.Headers.Authorization.ToString();
        return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : null;
    }

    internal static IResult Error(int status, string code, string message) =>
        Results.Json(new ApiError(code, message), ProtocolJson.Default.ApiError, statusCode: status);
}

public sealed record RemoteRefusal(string? Reason);
