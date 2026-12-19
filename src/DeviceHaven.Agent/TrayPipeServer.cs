using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent;

/// <summary>
/// Answers the tray app over a local named pipe. Nothing on the network can
/// reach it. The tray can read status, ask for a restart, and ask for an app
/// from the self-service list (the server checks that request again).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class TrayPipeServer(AgentStore store, ISystemActions system, ILogger<TrayPipeServer> log, CommandRunner? runner = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = CreatePipe();
                await pipe.WaitForConnectionAsync(stoppingToken).ConfigureAwait(false);
                var connected = pipe;
                pipe = null;
                _ = Task.Run(() => ServeAsync(connected, stoppingToken), stoppingToken);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Tray connection failed");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false);
            }
            finally
            {
                if (pipe is not null) await pipe.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>SYSTEM owns the pipe; signed-in users may connect to it. Nobody can connect from another PC.</summary>
    private static NamedPipeServerStream CreatePipe()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        return NamedPipeServerStreamAcl.Create(TrayPipe.Name, PipeDirection.InOut, 8, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 4096, 65536, security);
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        await using var _ = pipe;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);
            var line = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            if (line is null || line.Length > 4096) return;

            var request = JsonSerializer.Deserialize(line, TrayJson.Default.TrayRequest);
            string? user = null;
            try { user = pipe.GetImpersonationUserName(); } catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException) { }
            var reply = Handle(request, user);
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(reply, TrayJson.Default.TrayReply) + "\n");
            await pipe.WriteAsync(bytes, timeout.Token).ConfigureAwait(false);
            await pipe.FlushAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or JsonException or OperationCanceledException)
        {
            log.LogDebug(ex, "Tray request ignored");
        }
    }

    public TrayReply Handle(TrayRequest? request, string? user = null)
    {
        switch (request?.Action)
        {
            case TrayActions.Status:
                return new TrayReply(true, null, BuildStatus());

            case TrayActions.Portal:
                return new TrayReply(true, null, BuildStatus(portal: true));

            case TrayActions.SyncNow:
                if (runner is null) return new TrayReply(false, "DeviceHaven is starting. Try again in a minute.", BuildStatus());
                runner.RequestCheckIn();
                return new TrayReply(true, "Checking in with your IT team now", BuildStatus());

            case TrayActions.RestartNow:
                store.Update(s =>
                {
                    if (s.Restart is not null) s.Restart.Initiated = true;
                });
                system.Restart(TimeSpan.FromSeconds(30), "DeviceHaven is restarting this PC to finish updates, as you asked.");
                return new TrayReply(true, "Restarting in 30 seconds", BuildStatus());

            case TrayActions.ScheduleRestart:
            {
                var restart = store.ReadState().Restart;
                if (restart is null || restart.Initiated) return new TrayReply(false, "There's no restart to plan.", BuildStatus());
                if (request.At is { } at)
                {
                    var latest = restart.Deadline > DateTimeOffset.UtcNow ? restart.Deadline : DateTimeOffset.UtcNow.AddHours(1);
                    if (at > latest.AddMinutes(1))
                        return new TrayReply(false, $"Pick a time before {restart.Deadline.ToLocalTime():ddd h:mm tt}.", BuildStatus());
                    if (at < DateTimeOffset.UtcNow.AddMinutes(-1)) return new TrayReply(false, "That time has passed.", BuildStatus());
                }
                store.Update(s => { if (s.Restart is not null) s.Restart.ScheduledFor = request.At; });
                log.LogInformation("Restart {Plan} by {User}", request.At is { } when ? $"planned for {when:u}" : "plan cleared", user ?? "the user");
                return new TrayReply(true, request.At is { } t ? $"Restart planned for {t.ToLocalTime():ddd h:mm tt}" : "Restart plan cleared", BuildStatus());
            }

            case TrayActions.RemoteAnswer:
            {
                var waiting = store.ReadState().RemoteRequest;
                if (waiting is null || request.Id != waiting.SessionId) return new TrayReply(false, "That request has ended.", BuildStatus());
                store.Update(s => s.RemoteAnswer = new RemoteAnswerState(waiting.SessionId, request.Allow == true));
                log.LogInformation("Remote session from {Admin} {Answer} by {User}", waiting.Admin, request.Allow == true ? "allowed" : "declined", user ?? "the user");
                return new TrayReply(true, null, BuildStatus());
            }

            case TrayActions.InstallApp:
            {
                var state = store.ReadState();
                var app = state.SelfService.FirstOrDefault(a => string.Equals(a.Id, request.AppId, StringComparison.OrdinalIgnoreCase))
                    ?? state.PortalApps.Where(a => string.Equals(a.Id, request.AppId, StringComparison.OrdinalIgnoreCase)).Select(a => new CatalogApp(a.Id, a.Name)).FirstOrDefault();
                if (app is null) return new TrayReply(false, "That app isn't offered on this PC.", BuildStatus());
                if (state.SelfServiceRequests.Count >= 5 || state.SelfServiceRequests.Any(r => string.Equals(r.AppId, app.Id, StringComparison.OrdinalIgnoreCase)))
                    return new TrayReply(false, "That request is already on its way.", BuildStatus());
                store.Update(s =>
                {
                    s.SelfServiceRequests.Add(new SelfServiceRequest(Guid.NewGuid(), app.Id, user, DateTimeOffset.UtcNow));
                    s.Notify(NotificationKinds.UpdatesInstalling, "Request sent", $"{app.Name} will install shortly. You'll get a notification when it's ready.");
                });
                runner?.RequestCheckIn();
                log.LogInformation("Self-service request for {App} from {User}", app.Id, user ?? "unknown user");
                return new TrayReply(true, $"{app.Name} will install shortly.", BuildStatus());
            }

            default:
                return new TrayReply(false, "Unknown request", null);
        }
    }

    private WindowsBranding? _branding;

    private TrayStatus BuildStatus(bool portal = false)
    {
        var state = store.ReadState();
        var config = store.LoadConfig();
        var settings = (state.Settings ?? AgentSettings.Default).Normalize();
        var connected = state.LastCheckInAt is { } last
            && DateTimeOffset.UtcNow - last < TimeSpan.FromSeconds(settings.CheckInSeconds * 3 + 120);
        return new TrayStatus(
            Environment.MachineName,
            config.ServerUrl,
            state.DeviceId is not null,
            connected,
            state.LastCheckInAt,
            settings.ShowTrayIcon,
            (state.Updates?.Apps.Count ?? 0) + (state.Updates?.Windows.Count ?? 0),
            state.Restart is { } r ? new RestartInfo(r.Deadline, r.Reason, r.Initiated, r.ScheduledFor,
                r.ForceAtDeadline || (settings.Restarts ?? RestartRules.Default).ForceAtDeadline, (settings.Restarts ?? RestartRules.Default).ReminderHours) : null,
            state.Notifications.TakeLast(20).ToList(),
            settings.NotifyRestart,
            state.SelfService,
            state.AppsInProgress.ToList(),
            state.AgentUpdating,
            state.RemoteRequest,
            connected ? null : state.ConnectionProblem,
            portal ? BuildPortal(settings.App ?? WindowsAppSettings.Default, config.ServerUrl) : null,
            (settings.App ?? WindowsAppSettings.Default).DisplayName,
            portal ? state.PortalApps : null,
            state.SelfServiceRequests.Select(r => r.AppId).ToList());
    }

    private PortalInfo BuildPortal(WindowsAppSettings app, string? serverUrl)
    {
        _branding ??= new WindowsBranding(store, log);
        var server = Uri.TryCreate(serverUrl, UriKind.Absolute, out var u) ? u.Host : null;
        return new PortalInfo(app, _branding.CurrentLogo(app), InventoryCache.ForPortal(), server);
    }
}
