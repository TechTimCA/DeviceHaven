using DeviceHaven.Shared;

namespace DeviceHaven.Agent;

/// <summary>
/// What the DeviceHaven app on this computer may ask the agent, however it's connected (the named pipe on Windows, a socket
/// on a Mac): the status, a restart, an app from the list IT offers (the server checks that again), a check-in, and on a Mac
/// the window that explains how to let IT see the screen. Never a command or a setting.
/// </summary>
public sealed class AppRequests(AgentStore store, ISystemActions system, ILogger log, CommandRunner? runner = null,
    Func<string>? setUpRemote = null, Func<RemoteHelp>? remote = null)
{
    private static string Computer => OperatingSystem.IsMacOS() ? "Mac" : "PC";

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
                system.Restart(TimeSpan.FromSeconds(30), $"DeviceHaven is restarting this {Computer} to finish updates, as you asked.");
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
                if (app is null) return new TrayReply(false, $"That app isn't offered on this {Computer}.", BuildStatus());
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

            case TrayActions.SetUpRemote when setUpRemote is not null:
                return new TrayReply(true, setUpRemote(), BuildStatus());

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
        var waiting = OperatingSystem.IsMacOS() ? MacUpdates(state.Updates) : null;
        return new TrayStatus(
            OperatingSystem.IsMacOS() ? InventoryCache.Latest?.Hostname ?? Environment.MachineName : Environment.MachineName,
            config.ServerUrl,
            state.DeviceId is not null,
            connected,
            state.LastCheckInAt,
            settings.ShowTrayIcon,
            waiting?.Count ?? (state.Updates?.Apps.Count ?? 0) + (state.Updates?.Windows.Count ?? 0),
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
            state.SelfServiceRequests.Select(r => r.AppId).ToList(),
            remote?.Invoke(),
            waiting);
    }

    private PortalInfo BuildPortal(WindowsAppSettings app, string? serverUrl)
    {
        _branding ??= new WindowsBranding(store, log);
        var server = Uri.TryCreate(serverUrl, UriKind.Absolute, out var u) ? u.Host : null;
        return new PortalInfo(app, _branding.CurrentLogo(app), InventoryCache.ForPortal(), server);
    }

    /// <summary>What's waiting on a Mac. A whole new macOS is IT's or the person's own choice, so it isn't nagged about.</summary>
    public static IReadOnlyList<WaitingUpdate> MacUpdates(UpdateReport? found) => found is null ? [] :
        [.. (found.Mac ?? []).Where(u => !u.Upgrade).Select(u => new WaitingUpdate(u.Title, u.Title.Contains(u.Version, StringComparison.Ordinal) ? null : u.Version, u.Restart)),
         .. found.Apps.Select(a => new WaitingUpdate(a.Name, a.AvailableVersion))];
}
