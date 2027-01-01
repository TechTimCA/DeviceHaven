using System.Diagnostics;
using DeviceHaven.Agent.Inventory;
using DeviceHaven.Agent.Updates;
using DeviceHaven.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeviceHaven.Agent;

/// <summary>
/// The agent's main loop: enrol once, then check in on the schedule the
/// server sets. Jobs from the server run separately (see
/// <see cref="CommandRunner"/>), so a long install never delays a check-in.
/// Between check-ins the agent sleeps and uses almost no CPU.
/// </summary>
public sealed class AgentWorker : BackgroundService
{
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(15);
    private readonly Random _random = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly AgentStore _store;
    private readonly IInventoryCollector _collector;
    private readonly ILogger<AgentWorker> _log;
    private readonly Func<AgentConfig, ServerClient> _clientFactory;
    private readonly IPendingConfigSource? _installerSettings;
    private readonly CommandRunner _runner;
    private readonly ISystemActions _system;

    public AgentWorker(
        AgentStore store,
        IInventoryCollector collector,
        ILogger<AgentWorker> log,
        Func<AgentConfig, ServerClient>? clientFactory = null,
        IPendingConfigSource? installerSettings = null,
        CommandRunner? runner = null,
        ISystemActions? system = null,
        SelfUpdater? selfUpdater = null,
        IPcSecurity? security = null,
        IMonitor? monitor = null)
    {
        _security = security;
        _monitor = monitor;
        _selfUpdater = selfUpdater;
        _store = store;
        _collector = collector;
        _log = log;
        _clientFactory = clientFactory ?? (c => new ServerClient(c.ServerUrl!, c.Fingerprint!));
        _installerSettings = installerSettings;
        _runner = runner ?? new CommandRunner(store, new UpdateService(NullLogger<UpdateService>.Instance), NullLogger<CommandRunner>.Instance);
        _system = system ?? new SystemActions(NullLogger<SystemActions>.Instance);
        _runner.WorkFinished += Wake;
    }

    public CommandRunner Runner => _runner;

    private readonly SelfUpdater? _selfUpdater;
    private readonly IPcSecurity? _security;
    private readonly IMonitor? _monitor;
    private WindowsBranding? _branding;

    /// <summary>The self-update started by the last check-in, if any (tests wait on it).</summary>
    public Task<bool>? LastSelfUpdate { get; private set; }

    /// <summary>Lets the tray (or anything else) ask for a check-in now.</summary>
    public void CheckInSoon() => Wake();

    /// <summary>Check in early: a job finished, so the server should hear about it soon.</summary>
    private void Wake()
    {
        if (_wake.CurrentCount == 0)
        {
            try { _wake.Release(); } catch (SemaphoreFullException) { }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        LowerPriority();
        var justUpdated = _selfUpdater?.NoteStartup() ?? false;
        // After an update the old tray app has closed: start it again for whoever is signed in.
        if (OperatingSystem.IsWindows())
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(justUpdated ? 5 : 60), stoppingToken).ConfigureAwait(false);
#pragma warning disable CA1416 // Checked above; the analyzer doesn't follow the check into this lambda.
                TrayLauncher.EnsureRunning(_log);
#pragma warning restore CA1416
            }, stoppingToken);
        }
        var jobs = Task.Run(() => _runner.RunAsync(stoppingToken), stoppingToken);
        var live = Task.Run(() => new LiveLink(_store, Wake, _log).RunAsync(stoppingToken), stoppingToken);
        var failures = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan wait;
            try
            {
                wait = await RunOnceAsync(stoppingToken).ConfigureAwait(false);
                failures = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (AgentNotConfiguredException ex)
            {
                _log.LogError("Agent is not configured: {Reason}. Retrying in 5 minutes.", ex.Message);
                wait = TimeSpan.FromMinutes(5);
            }
            catch (Exception ex)
            {
                failures++;
                wait = Backoff(failures);
                _log.LogWarning(ex, "Check-in failed ({Failures} in a row). Next try in {Wait}.", failures, wait);
                var problem = ConnectionProblems.Describe(ex, _store.LoadConfig().ServerUrl);
                try { _store.Update(s => s.ConnectionProblem = problem); } catch (IOException) { }
            }

            try
            {
                // Sleep until the next check-in, or until a job finishes (whichever is first),
                // but never more often than every 5 seconds.
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false);
                if (_runner.Idle) MemoryTrim.WhenIdle();
                await WaitAsync(wait - TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
        }

        try { await jobs.ConfigureAwait(false); } catch (OperationCanceledException) { }
        try { await live.ConfigureAwait(false); } catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Waits for the next check-in, or for something to report. On Macs and Linux timers stand still while the computer
    /// sleeps, so the clock on the wall decides there: after a night asleep it checks in within half a minute of waking.
    /// </summary>
    private async Task WaitAsync(TimeSpan wait, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            await _wake.WaitAsync(wait > TimeSpan.Zero ? wait : TimeSpan.Zero, ct).ConfigureAwait(false);
            return;
        }
        var until = DateTimeOffset.UtcNow + wait;
        while (until - DateTimeOffset.UtcNow is var left && left > TimeSpan.Zero)
            if (await _wake.WaitAsync(left < WakeCheck ? left : WakeCheck, ct).ConfigureAwait(false)) return;
        await _wake.WaitAsync(TimeSpan.Zero, ct).ConfigureAwait(false);   // as on Windows: a signal that came in meanwhile is answered by this check-in
    }

    private static readonly TimeSpan WakeCheck = TimeSpan.FromSeconds(30);

    /// <summary>One enrol-or-check-in cycle. Returns how long to wait before the next.</summary>
    public async Task<TimeSpan> RunOnceAsync(CancellationToken ct)
    {
        ApplyInstallerSettings();
        if (OperatingSystem.IsWindows()) ImageCleanup.TryRun(_log);
        var config = _store.LoadConfig();
        if (string.IsNullOrWhiteSpace(config.ServerUrl) || string.IsNullOrWhiteSpace(config.Fingerprint))
            throw new AgentNotConfiguredException("server address or fingerprint missing from agent.json");
        MarkConfiguredOnce();

        var state = _store.ReadState();
        var token = _store.LoadToken();
        using var client = _clientFactory(config);

        if (token is null || state.DeviceId is null)
        {
            if (string.IsNullOrWhiteSpace(config.EnrollmentCode))
                throw new AgentNotConfiguredException("not enrolled and no enrolment code was provided");

            var snapshot = _collector.Collect();
            var enrolRequest = new EnrollRequest(config.EnrollmentCode, snapshot.Hostname, snapshot.OsName, snapshot.OsVersion, AgentInfo.Version);
            EnrollResponse? enrolled = null;
            Exception? unreachable = null;
            // Try each address the installer was given (a PC imaged at home may be first switched on somewhere else).
            foreach (var url in CandidateUrls(config, state))
            {
                try
                {
                    using var enrolClient = url == config.ServerUrl ? null : _clientFactory(new AgentConfig { ServerUrl = url, Fingerprint = config.Fingerprint });
                    enrolled = await (enrolClient ?? client).EnrollAsync(enrolRequest, ct).ConfigureAwait(false);
                    if (url != config.ServerUrl) _store.Update(s => s.ActiveServerUrl = url);
                    break;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or IOException)
                {
                    unreachable ??= ex;
                }
            }
            if (enrolled is null) throw unreachable ?? new HttpRequestException("No server address could be reached.");

            _store.SaveToken(enrolled.DeviceToken);
            state = _store.Update(s =>
            {
                s.DeviceId = enrolled.DeviceId;
                s.Settings = enrolled.Settings;
                s.LastInventoryHash = null;
                s.LastInventoryAt = null;
                s.AcceptedUpdatesHash = null;
            });

            // The code is single-use; don't keep it lying around.
            config.EnrollmentCode = null;
            _store.SaveConfig(config);
            token = enrolled.DeviceToken;
            _log.LogInformation("Enrolled with the server as device {DeviceId}.", enrolled.DeviceId);
        }

        // Already enrolled: a code passed again (for example on an upgrade) isn't needed, so don't keep it.
        if (!string.IsNullOrEmpty(config.EnrollmentCode))
        {
            config.EnrollmentCode = null;
            _store.SaveConfig(config);
        }

        var settings = (state.Settings ?? AgentSettings.Default).Normalize();
        HandleRestart(state);

        // Collect inventory when it's due (or the admin asked); only send it if it changed.
        InventorySnapshot? inventory = null;
        var hash = state.LastInventoryHash;
        var collectedAt = state.LastInventoryAt;
        var due = state.ForceInventory || state.LastInventoryAt is null
            || state.LastInventoryAgentVersion != AgentInfo.Version
            || DateTimeOffset.UtcNow - state.LastInventoryAt > TimeSpan.FromMinutes(settings.InventoryMinutes);
        if (due)
        {
            var collected = _collector.Collect();
            InventoryCache.Set(collected);
            _store.Update(s => HealthChecks.NotifyProblems(collected, s, DateTimeOffset.UtcNow));
            var newHash = InventoryHash.Compute(collected);
            collectedAt = DateTimeOffset.UtcNow;
            if (state.ForceInventory || !string.Equals(newHash, hash, StringComparison.Ordinal))
            {
                inventory = collected;
                hash = newHash;
            }
        }

        // Look for updates on the schedule the admin set, in the background.
        if (state.LastUpdateScanAt is null || DateTimeOffset.UtcNow - state.LastUpdateScanAt > TimeSpan.FromHours(settings.UpdateScanHours))
            _ = Task.Run(() => _runner.ScanUpdatesAsync(ct), ct);

        // BitLocker recovery keys: read with the inventory, and again until the server has the current set.
        var escrowHash = state.LastEscrowHash;
        IReadOnlyList<RecoveryKey>? recoveryKeys = null;
        if (_security is not null && (due || state.AcceptedEscrowHash is null || state.AcceptedEscrowHash != state.LastEscrowHash))
        {
            var read = _security.ReadRecoveryKeys();
            escrowHash = RecoveryKeys.Hash(read);
            if (escrowHash != state.AcceptedEscrowHash) recoveryKeys = read;
        }
        var policyResult = state.PolicyResultSent ? null : state.PolicyResult;
        var devicePolicyResult = state.DevicePolicyResultSent ? null : state.DevicePolicyResult;

        // Performance minutes not sent yet, and Defender's state when it's due or something changed it.
        var perf = _monitor?.PendingSamples();
        DefenderReport? defender = null;
        string? defenderHash = null;
        if (_monitor is not null && (due || state.ForceDefender || state.AcceptedDefenderHash is null))
        {
            var read = _monitor.ReadDefender();
            if (read is not null)
            {
                defenderHash = DefenderHash.Compute(read);
                if (defenderHash != state.AcceptedDefenderHash || state.ForceDefender) defender = read;
            }
        }

        var results = state.PendingResults.ToList();
        var selfService = state.SelfServiceRequests.ToList();
        var sendUpdates = state.Updates is not null && state.UpdatesHash != state.AcceptedUpdatesHash;
        var request = new CheckInRequest(AgentInfo.Version, DateTimeOffset.UtcNow, hash, inventory,
            results.Count > 0 ? results : null, state.UpdatesHash, sendUpdates ? state.Updates : null,
            selfService.Count > 0 ? selfService : null, _runner.Capabilities(),
            _security is null ? null : escrowHash, recoveryKeys, _security is null ? null : state.Policy?.Hash, policyResult,
            perf is { Count: > 0 } ? perf : null, defenderHash ?? state.AcceptedDefenderHash, defender,
            _security is null ? null : state.DevicePolicy?.Hash ?? "", devicePolicyResult,
            AgentInfo.UpdateRuntime,
            state.Restart is { } r ? new RestartPlan(r.RequestedAt, r.Deadline, r.ScheduledFor, r.Reason) : null);

        var response = await CheckInRoamingAsync(config, state, token, request, ct).ConfigureAwait(false);

        var sentIds = results.Select(r => r.Id).ToHashSet();
        var sentRequests = selfService.Select(r => r.RequestId).ToHashSet();
        state = _store.Update(s =>
        {
            s.PendingResults.RemoveAll(r => sentIds.Contains(r.Id));
            s.SelfServiceRequests.RemoveAll(r => sentRequests.Contains(r.RequestId));
            s.SelfService = response.SelfService?.Where(a => PackageIds.IsValid(a.Id)).Take(100).ToList() ?? [];
            s.PortalApps = response.Portal?.Where(a => PackageIds.IsValid(a.Id)).Take(300).ToList() ?? [];
            s.LastInventoryHash = hash;
            s.LastInventoryAt = collectedAt;
            if (due) s.LastInventoryAgentVersion = AgentInfo.Version;
            if (inventory is not null) s.ForceInventory = false;
            s.Settings = response.Settings.Normalize();
            s.LastCheckInAt = DateTimeOffset.UtcNow;
            s.ConnectionProblem = null;
            if (sendUpdates) s.AcceptedUpdatesHash = request.UpdatesHash;
            if (response.UpdatesRequested) s.AcceptedUpdatesHash = null;   // send the full list next time
            s.LastEscrowHash = escrowHash;
            if (recoveryKeys is not null) s.AcceptedEscrowHash = escrowHash;
            if (response.EscrowRequested) s.AcceptedEscrowHash = null;
            if (policyResult is not null && s.PolicyResult == policyResult) s.PolicyResultSent = true;
            if (response.Policy is { } policy) s.Policy = AgentStore.SealSecrets(policy);
            if (devicePolicyResult is not null && s.DevicePolicyResult is { } held && held.Hash == devicePolicyResult.Hash && held.At == devicePolicyResult.At) s.DevicePolicyResultSent = true;
            if (response.DevicePolicy is { } devicePolicy) s.DevicePolicy = devicePolicy;
            if (defender is not null) { s.AcceptedDefenderHash = defenderHash; s.ForceDefender = false; }
            if (response.DefenderRequested) s.AcceptedDefenderHash = null;
        });
        if (perf is { Count: > 0 }) _monitor!.Sent(perf[^1].At);

        // The DeviceHaven app's logo and desktop icon, as the admin set them.
        if ((OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) && state.Settings?.App is { } app)
        {
            try
            {
                _branding ??= new WindowsBranding(_store, _log);
                var server = new AgentConfig { ServerUrl = state.ActiveServerUrl ?? config.ServerUrl, Fingerprint = config.Fingerprint };
                await _branding.ApplyAsync(app, () => _clientFactory(server), token, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "Couldn't put the app's branding on this PC");
            }
        }

        // The group's settings: put them on now if they changed, and check them again every few minutes.
        if (_security is not null && state.Policy is { } wanted
            && (response.Policy is not null || state.PolicyResult is null || state.PolicyResult.Hash != wanted.Hash
                || DateTimeOffset.UtcNow - state.PolicyResult.At > IPcSecurity.PolicyRecheck))
        {
            try
            {
                var report = _security.ApplyPolicy(wanted);
                var previous = state.PolicyResult;
                var changed = previous is null || previous.Hash != report.Hash || previous.Applied != report.Applied || previous.Failed != report.Failed
                    || report.Corrected is { Count: > 0 };
                state = _store.Update(s =>
                {
                    s.PolicyResult = report;
                    if (changed) s.PolicyResultSent = false;
                });
                if (changed) Wake();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogError(ex, "Applying the group's settings failed");
            }
        }

        // The device policy: put it on when it changed, and check it again every few minutes (after the group's
        // settings, so a setting that moved from those to a policy ends up the policy's).
        if (_security is not null && state.DevicePolicy is { } wantedPolicy
            && (response.DevicePolicy is not null || state.DevicePolicyResult is null || state.DevicePolicyResult.Hash != wantedPolicy.Hash
                || DateTimeOffset.UtcNow - state.DevicePolicyResult.At > IPcSecurity.PolicyRecheck))
        {
            try
            {
                if (_security.ApplyDevicePolicy(wantedPolicy) is { } report)
                {
                    // The server sends the policy when it changed or when someone chose Refresh policy now: report either way.
                    var news = response.DevicePolicy is not null || DevicePolicyEngine.IsNews(state.DevicePolicyResult, report);
                    state = _store.Update(s =>
                    {
                        s.DevicePolicyResult = report;
                        if (news) s.DevicePolicyResultSent = false;
                    });
                    if (news) Wake();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogError(ex, "Applying the device policy failed");
            }
        }

        foreach (var command in response.Commands) _runner.Enqueue(command);

        // A newer agent is available from the server: update in the background.
        if (response.AgentUpdate is { } offer && _selfUpdater is not null && AgentUpdateOffer.IsNewer(offer.Version, AgentInfo.Version))
        {
            var url = _store.ReadState().ActiveServerUrl ?? config.ServerUrl!;
            var fingerprint = config.Fingerprint;
            LastSelfUpdate = Task.Run(async () =>
            {
                try
                {
                    using var updateClient = _clientFactory(new AgentConfig { ServerUrl = url, Fingerprint = fingerprint });
                    return await _selfUpdater.TryUpdateAsync(offer, updateClient, token, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogError(ex, "Agent self-update to {Version} failed", offer.Version);
                    _store.Update(s => s.AgentUpdating = false);
                    return false;
                }
            }, ct);
        }

        return state.Settings!.NextCheckInDelay(_random);
    }

    /// <summary>
    /// The addresses to try, best first: the one that last worked, then the
    /// installed one, then any others the server has told us about (home and
    /// internet). All must present the same pinned certificate.
    /// </summary>
    public static IReadOnlyList<string> CandidateUrls(AgentConfig config, AgentStateData state) =>
        new[] { state.ActiveServerUrl, config.ServerUrl }
            .Concat(config.OtherServerUrls ?? [])
            .Concat(state.Settings?.ServerUrls ?? [])
            .OfType<string>()
            .Where(u => Uri.TryCreate(u, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .ToList();

    /// <summary>Checks in on the first address that answers, so a laptop works at home and away.</summary>
    private async Task<CheckInResponse> CheckInRoamingAsync(AgentConfig config, AgentStateData state, string token, CheckInRequest request, CancellationToken ct)
    {
        Exception? first = null;
        foreach (var url in CandidateUrls(config, state))
        {
            try
            {
                using var client = _clientFactory(new AgentConfig { ServerUrl = url, Fingerprint = config.Fingerprint });
                var response = await CheckInAsync(client, token, request, ct).ConfigureAwait(false);
                if (!string.Equals(state.ActiveServerUrl, url, StringComparison.OrdinalIgnoreCase))
                {
                    _store.Update(s => s.ActiveServerUrl = url);
                    _log.LogInformation("Reached the server at {Url}", url);
                }
                return response;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or IOException)
            {
                // Can't reach it this way (away from home, or offline): try the next address.
                first ??= ex;
                _log.LogDebug(ex, "Server not reachable at {Url}", url);
            }
        }
        throw first ?? new HttpRequestException("No server address to try.");
    }

    private async Task<CheckInResponse> CheckInAsync(ServerClient client, string token, CheckInRequest request, CancellationToken ct)
    {
        try
        {
            var response = await client.CheckInAsync(token, request, ct).ConfigureAwait(false);

            // The server lost or never got our inventory (e.g. restored from backup): send it now.
            if (response.InventoryRequested && request.Inventory is null)
            {
                var full = _collector.Collect();
                InventoryCache.Set(full);
                response = await client.CheckInAsync(token,
                    request with { InventoryHash = InventoryHash.Compute(full), Inventory = full, Results = null, Updates = null }, ct).ConfigureAwait(false);
            }
            return response;
        }
        catch (ServerRejectedException ex) when (ex.Status == System.Net.HttpStatusCode.Unauthorized)
        {
            _log.LogError("The server no longer recognises this device (it may have been removed). Re-install the agent with a new enrolment code.");
            throw;
        }
    }

    /// <summary>
    /// Restarts only when it won't interrupt anyone: at the time the person picked, when nobody is
    /// signed in (in the maintenance window, if there is one), or at the deadline when the ring (or the
    /// admin's own request) says to restart anyway after a warning. Otherwise the PC is just overdue
    /// and the app keeps reminding. Clears the request once the PC has restarted.
    /// </summary>
    private void HandleRestart(AgentStateData state)
    {
        if (state.Restart is not { } restart) return;

        if (_system.BootTime > restart.RequestedAt)
        {
            _store.Update(s => s.Restart = null);
            return;
        }
        if (restart.Initiated) return;

        var now = DateTimeOffset.UtcNow;
        var settings = (state.Settings ?? AgentSettings.Default).Normalize();
        var rules = settings.Restarts ?? RestartRules.Default;
        var window = settings.Maintenance;
        var inWindow = window is null || window.Contains(DateTime.Now);

        (TimeSpan Warning, string Message, string Log)? go = null;
        if (restart.ScheduledFor is { } at && now >= at)
            go = (TimeSpan.FromMinutes(2), "Your PC will restart in 2 minutes, at the time you picked, to finish updates. Please save your work. (DeviceHaven)",
                "Restarting at the time the user picked");
        else if (rules.WhenNobodySignedIn && inWindow && !_system.SomeoneSignedIn)
            go = (TimeSpan.FromMinutes(1), "Restarting to finish updates. (DeviceHaven)", "Nobody is signed in; restarting to finish updates");
        else if ((rules.ForceAtDeadline || restart.ForceAtDeadline) && now >= restart.Deadline && inWindow)
            go = (TimeSpan.FromMinutes(RestartRules.ForceWarningMinutes),
                $"Your PC will restart in {RestartRules.ForceWarningMinutes} minutes to finish updates. The restart deadline has passed. Please save your work. (DeviceHaven)",
                "Restart deadline reached; restarting after a warning");

        if (go is not { } g) return;
        _log.LogInformation("{Why}", g.Log);
        _system.Restart(g.Warning, g.Message);
        _store.Update(s => { if (s.Restart is not null) s.Restart.Initiated = true; });
    }

    private bool _markedConfigured;

    /// <summary>
    /// Tells future installers this PC is set up, once per start. An upgrade's uninstall step removes the
    /// mark, so the agent puts it back; without it the next upgrade asked for the server again.
    /// </summary>
    private void MarkConfiguredOnce()
    {
        if (_markedConfigured || _installerSettings is null) return;
        try
        {
            _installerSettings.MarkConfigured();
            _markedConfigured = true;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Couldn't record that this PC is set up; the next upgrade may ask for the server");
            _markedConfigured = true;   // don't retry every check-in
        }
    }

    /// <summary>Picks up settings left by the MSI (first install, or a reinstall with new values).</summary>
    private void ApplyInstallerSettings()
    {
        var pending = _installerSettings?.Read();
        if (pending is null) return;
        var error = InstallerSettings.Apply(pending, _store);
        if (error is null)
        {
            _installerSettings!.MarkConfigured();
            _log.LogInformation("Applied settings from the installer. Server: {Server}", pending.ServerUrl);
        }
        else
        {
            _log.LogError("Installer settings were rejected: {Reason}", error);
        }
        _installerSettings!.Clear();
    }

    private TimeSpan Backoff(int failures)
    {
        var seconds = Math.Min(MaxBackoff.TotalSeconds, 30 * Math.Pow(2, Math.Min(failures - 1, 10)));
        return TimeSpan.FromSeconds(seconds * (0.8 + _random.NextDouble() * 0.4));
    }

    private void LowerPriority()
    {
        try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal; }
        catch (Exception ex) { _log.LogDebug(ex, "Could not lower process priority"); }
    }

    public override void Dispose()
    {
        _wake.Dispose();
        base.Dispose();
    }
}

public sealed class AgentNotConfiguredException(string message) : Exception(message);
