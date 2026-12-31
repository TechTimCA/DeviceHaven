using System.Text.Json;
using System.Threading.Channels;
using DeviceHaven.Agent.Updates;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent;

/// <summary>
/// Runs commands from the server one at a time, away from the check-in loop,
/// so a long Windows Update install never holds up check-ins. Results are
/// saved until the server confirms it has them.
/// </summary>
#pragma warning disable CA1001 // A SemaphoreSlim whose wait handle is never used holds nothing to dispose.
public sealed class CommandRunner(AgentStore store, IUpdateService updates, ILogger<CommandRunner> log, IRemoteTools? tools = null, PackageInstaller? packages = null, ImageBuilder? images = null,
    IPcSecurity? security = null, Func<ServerClient>? server = null, IMonitor? monitor = null, ILostDevice? lost = null, ISystemActions? system = null,
    IVendorUpdates? vendor = null)
#pragma warning restore CA1001
{
    private readonly Channel<AgentCommand> _queue = Channel.CreateUnbounded<AgentCommand>();
    private readonly HashSet<Guid> _seen = [];
    private readonly SemaphoreSlim _scanLock = new(1, 1);

    /// <summary>Raised when there's something new to send to the server.</summary>
    public event Action? WorkFinished;

    private int _running;

    /// <summary>No command is running or waiting.</summary>
    public bool Idle => Volatile.Read(ref _running) == 0 && _queue.Reader.Count == 0;

    public void Enqueue(AgentCommand command)
    {
        lock (_seen)
        {
            if (!_seen.Add(command.Id)) return;   // never run the same command twice
        }
        // Quick tools (process list, services, event log) run straight away, even during a long install.
        if (CommandKinds.Tools.Contains(command.Kind))
            _ = Task.Run(() => ExecuteAsync(command, CancellationToken.None));
        else
            _queue.Writer.TryWrite(command);
    }

    private RemoteHost? _remoteHost;
    private RemoteHost _remote => _remoteHost ??= new RemoteHost(store, log);

    /// <summary>Asks the agent to check in soon (for example, after a tray request).</summary>
    public void RequestCheckIn() => WorkFinished?.Invoke();

    /// <summary>Runs a tool command now and waits for it (used by tests).</summary>
    public Task RunNowAsync(AgentCommand command) => ExecuteAsync(command, CancellationToken.None);

    /// <summary>Runs queued commands until cancelled.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        await foreach (var command in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            await ExecuteAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>Runs whatever is queued right now (used by tests).</summary>
    public async Task RunPendingAsync(CancellationToken ct)
    {
        while (_queue.Reader.TryRead(out var command)) await ExecuteAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>Scans for app and Windows updates and saves the report. One scan at a time.</summary>
    public async Task<UpdateReport?> ScanUpdatesAsync(CancellationToken ct)
    {
        if (!await _scanLock.WaitAsync(0, ct).ConfigureAwait(false)) return null;
        try
        {
            log.LogInformation("Scanning for updates");
            var report = await updates.ScanAsync(ct).ConfigureAwait(false);
            var hash = InventoryHash.Compute(report);
            store.Update(s =>
            {
                s.Updates = report;
                s.UpdatesHash = hash;
                s.LastUpdateScanAt = DateTimeOffset.UtcNow;
            });
            log.LogInformation("Update scan found {Apps} app, {Windows} Windows and {Packages} package update(s), {Mac} from macOS", report.Apps.Count, report.Windows.Count, report.Packages?.Count ?? 0, report.Mac?.Count ?? 0);
            WorkFinished?.Invoke();
            return report;
        }
        finally
        {
            _scanLock.Release();
        }
    }

    private async Task ExecuteAsync(AgentCommand command, CancellationToken ct)
    {
        CommandResult result;
        Interlocked.Increment(ref _running);
        try
        {
            result = await RunCommandAsync(command, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;   // shutting down; the server will see the command was never finished
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Command {Kind} failed", command.Kind);
            result = new CommandResult(command.Id, false, ex.Message, DateTimeOffset.UtcNow);
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }

        store.Update(s => s.PendingResults.Add(result));
        WorkFinished?.Invoke();
    }

    private async Task<CommandResult> RunCommandAsync(AgentCommand command, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        switch (command.Kind)
        {
            case CommandKinds.ScanInventory:
                store.Update(s => s.ForceInventory = true);
                return new CommandResult(command.Id, true, "Inventory will be sent with the next check-in", now);

            case CommandKinds.ScanUpdates:
            {
                var report = await ScanUpdatesAsync(ct).ConfigureAwait(false);
                return report is null
                    ? new CommandResult(command.Id, true, "A scan was already running", now)
                    : new CommandResult(command.Id, true, report.Mac is { } mac ? $"Found {report.Apps.Count} app and {mac.Count} macOS update(s)" : $"Found {report.Apps.Count} app and {report.Windows.Count} Windows update(s)", DateTimeOffset.UtcNow);
            }

            case CommandKinds.Notify:
            {
                var payload = Parse(command, ProtocolJson.Default.NotifyPayload);
                store.Update(s => s.Notify(NotificationKinds.Message, Clip(payload.Title, 80), Clip(payload.Message, 500)));
                return new CommandResult(command.Id, true, "Shown to the signed-in user", now);
            }

            case CommandKinds.RequestRestart:
            {
                var payload = Parse(command, ProtocolJson.Default.RestartPayload);
                if (payload.ForceInMinutes is { } force && system is not null)
                {
                    var warn = Math.Clamp(force, 0, 60);
                    system.Restart(TimeSpan.FromMinutes(warn), Clip(payload.Reason ?? "Your IT admin is restarting this PC. Save your work.", 500));
                    return new CommandResult(command.Id, true, warn == 0 ? "Restarting now" : $"Restarting in {warn} minutes", now);
                }
                var minutes = Math.Clamp(payload.DeadlineMinutes, 5, 10_080);
                RequestRestart(TimeSpan.FromMinutes(minutes), payload.Reason ?? "Your IT admin asked for a restart.", force: true);
                return new CommandResult(command.Id, true, $"Restart requested within {minutes} minutes", now);
            }

            case CommandKinds.InstallAppUpdates:
            {
                var job = Parse(command, ProtocolJson.Default.InstallUpdatesPayload);
                var keys = ValidKeys(job);
                var known = store.ReadState().Updates?.Apps.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase) ?? [];
                string NameOf(string id) => known.TryGetValue(id, out var a) ? a.Name : id;
                var open = job.IfOpen is null ? [] : updates.FindOpen(keys.Where(known.ContainsKey).Select(k => known[k]).ToList(), job.IfOpen == OpenAppModes.Close);
                var held = open.Select(k => new ItemResult(k, false, $"Waiting for {NameOf(k)} to be closed.", Waiting: true)).ToList();
                if (job.IfOpen == OpenAppModes.Ask) AskToClose(open, NameOf);
                keys = keys.Except(open, StringComparer.OrdinalIgnoreCase).ToList();
                if (keys.Count == 0) return new CommandResult(command.Id, true, held.Count == 0 ? "Nothing to update" : string.Join(" ", held.Select(h => h.Message)), now, held);
                store.Update(s => s.Notify(NotificationKinds.UpdatesInstalling, "Updating apps",
                    Summarise(keys.Select(k => known.TryGetValue(k, out var a) ? a.Name : k).ToList()) + ". Some apps may close briefly."));
                var items = await updates.InstallAppsAsync(keys, ct).ConfigureAwait(false);
                var tried = items.Count;
                var installed = items.Where(i => i.Success).Select(i => known.TryGetValue(i.Key, out var a) ? a.Name : i.Key).ToList();
                if (installed.Count > 0)
                    store.Update(s => s.Notify(NotificationKinds.UpdatesInstalled, "Apps updated", Summarise(installed)));
                await ScanUpdatesAsync(ct).ConfigureAwait(false);
                return new CommandResult(command.Id, items.All(i => i.Success), $"{installed.Count} of {tried} updated{(held.Count > 0 ? $"; {held.Count} waiting for the app to be closed" : "")}", DateTimeOffset.UtcNow, [.. items, .. held]);
            }

            case CommandKinds.InstallWindowsUpdates:
            {
                var keys = ValidKeys(Parse(command, ProtocolJson.Default.InstallUpdatesPayload));
                var known = store.ReadState().Updates?.Windows.ToDictionary(w => w.UpdateId, StringComparer.OrdinalIgnoreCase) ?? [];
                store.Update(s => s.Notify(NotificationKinds.UpdatesInstalling, "Installing Windows updates",
                    Summarise(keys.Select(k => known.TryGetValue(k, out var w) ? (w.Kb ?? w.Title) : k).ToList()) + ". You can keep working."));
                var (items, reboot) = await updates.InstallWindowsAsync(keys, ct).ConfigureAwait(false);
                var installed = items.Where(i => i.Success && i.Message is "Installed" or "Installed with errors")
                    .Select(i => known.TryGetValue(i.Key, out var w) ? (w.Kb ?? w.Title) : i.Key).ToList();
                if (installed.Count > 0)
                    store.Update(s => s.Notify(NotificationKinds.UpdatesInstalled, "Windows updated", Summarise(installed)));
                if (reboot)
                {
                    var hours = (store.ReadState().Settings ?? AgentSettings.Default).Normalize().RestartDeadlineHours;
                    RequestRestart(TimeSpan.FromHours(hours), "Windows updates were installed and need a restart to finish.");
                }
                await ScanUpdatesAsync(ct).ConfigureAwait(false);
                return new CommandResult(command.Id, items.All(i => i.Success),
                    $"{installed.Count} of {items.Count} installed{(reboot ? "; restart needed" : "")}", DateTimeOffset.UtcNow, items);
            }

            case CommandKinds.InstallLinuxUpdates:
            {
                var job = Parse(command, ProtocolJson.Default.InstallUpdatesPayload);
                var (items, reboot) = await updates.InstallLinuxAsync(ValidKeys(job, 1000), ct).ConfigureAwait(false);
                // Servers have nobody to ask: the ring says whether it restarts itself, in the maintenance window.
                if (reboot && job.Restart && items.Any(i => i.Success)) RequestRestart(TimeSpan.FromMinutes(5), "Updates were installed and need a restart to finish.", force: true);
                await ScanUpdatesAsync(ct).ConfigureAwait(false);
                return new CommandResult(command.Id, items.All(i => i.Success),
                    $"{items.Count(i => i.Success)} of {items.Count} installed{(reboot ? "; restart needed" : "")}", DateTimeOffset.UtcNow, items);
            }

            case CommandKinds.InstallMacUpdates:
            {
                var items = await updates.InstallMacAsync(ValidKeys(Parse(command, ProtocolJson.Default.InstallUpdatesPayload)), ct).ConfigureAwait(false);
                await ScanUpdatesAsync(ct).ConfigureAwait(false);
                store.Update(s => s.ForceInventory = true);
                var (done, waits) = (items.Count(i => i.Success), items.Count(i => i.Waiting));
                return new CommandResult(command.Id, items.All(i => i.Success || i.Waiting),
                    $"{done} of {items.Count} installed{(waits > 0 ? $"; {waits} waiting for somebody at the Mac" : "")}", DateTimeOffset.UtcNow, items);
            }

            case CommandKinds.InstallApps:
            case CommandKinds.UninstallApps:
            {
                var install = command.Kind == CommandKinds.InstallApps;
                var payload = Parse(command, ProtocolJson.Default.AppsPayload);
                var apps = payload.Apps.Where(a => PackageIds.IsValid(a.Id)).DistinctBy(a => a.Id, StringComparer.OrdinalIgnoreCase).Take(50).ToList();
                var names = apps.Select(a => Clip(a.Name, 80)).ToList();
                store.Update(s =>
                {
                    s.AppsInProgress.AddRange(names);
                    s.Notify(NotificationKinds.UpdatesInstalling, install ? "Installing apps" : "Removing apps",
                        Summarise(names) + (install ? ". You'll be told when it's ready." : "."));
                });
                IReadOnlyList<ItemResult> items;
                try
                {
                    var ids = apps.Select(a => a.Id).ToList();
                    items = install
                        ? await updates.InstallPackagesAsync(ids, ct).ConfigureAwait(false)
                        : await updates.UninstallPackagesAsync(ids, ct).ConfigureAwait(false);
                }
                finally
                {
                    store.Update(s => { foreach (var n in names) s.AppsInProgress.Remove(n); });
                }
                var byId = apps.ToDictionary(a => a.Id, a => a.Name, StringComparer.OrdinalIgnoreCase);
                var done = items.Where(i => i.Success).Select(i => byId.GetValueOrDefault(i.Key, i.Key)).ToList();
                var failed = items.Where(i => !i.Success).Select(i => byId.GetValueOrDefault(i.Key, i.Key)).ToList();
                if (done.Count > 0)
                    store.Update(s => s.Notify(NotificationKinds.UpdatesInstalled, install ? "Apps installed" : "Apps removed",
                        Summarise(done) + (install ? " is ready to use." : ".")));
                if (failed.Count > 0)
                    store.Update(s => s.Notify(NotificationKinds.Health, install ? "Couldn't install" : "Couldn't remove",
                        Summarise(failed) + ". Your IT admin can see why in the console."));
                store.Update(s => s.ForceInventory = true);   // so the console sees it right away
                return new CommandResult(command.Id, failed.Count == 0,
                    $"{done.Count} of {items.Count} {(install ? "installed" : "removed")}", DateTimeOffset.UtcNow, items);
            }

            case CommandKinds.RunScript:
            {
                if (Refused() is { } refused) return refused with { Id = command.Id };
                var payload = Parse(command, ProtocolJson.Default.ScriptPayload);
                if (payload.Body.Length is 0 or > 100_000) return new CommandResult(command.Id, false, "The script is empty or too long.", now);
                var timeout = TimeSpan.FromSeconds(Math.Clamp(payload.TimeoutSeconds, 10, 3600));
                log.LogInformation("Running script {Name} ({Command})", payload.Name, command.Id);
                var (exit, output) = await tools!.RunScriptAsync(command.Id, payload.Body, timeout, ct).ConfigureAwait(false);
                return new CommandResult(command.Id, exit == 0, $"Exit code {exit}", DateTimeOffset.UtcNow, Output: output);
            }

            case CommandKinds.ListProcesses:
                if (Refused() is { } r1) return r1 with { Id = command.Id };
                return Json(command, tools!.ListProcesses().ToList(), ProtocolJson.Default.ListProcessInfo, "processes");

            case CommandKinds.ListServices:
                if (Refused() is { } r2) return r2 with { Id = command.Id };
                return Json(command, tools!.ListServices().ToList(), ProtocolJson.Default.ListServiceInfo, "services");

            case CommandKinds.ReadEventLog:
            {
                if (Refused() is { } r3) return r3 with { Id = command.Id };
                var q = Parse(command, ProtocolJson.Default.EventLogPayload);
                if (!RemoteToolRules.Logs.Contains(q.Log)) return new CommandResult(command.Id, false, "That log can't be read from the console.", now);
                return Json(command, tools!.ReadEvents(q).ToList(), ProtocolJson.Default.ListEventInfo, "events");
            }

            case CommandKinds.StopProcess:
            {
                if (Refused() is { } r4) return r4 with { Id = command.Id };
                var p = Parse(command, ProtocolJson.Default.ProcessPayload);
                var message = tools!.StopProcess(p.Pid, p.Name);
                return new CommandResult(command.Id, message.StartsWith("Stopped", StringComparison.Ordinal), message, DateTimeOffset.UtcNow);
            }

            case CommandKinds.ControlService:
            {
                if (Refused() is { } r5) return r5 with { Id = command.Id };
                var p = Parse(command, ProtocolJson.Default.ServicePayload);
                if (p.Action is not ("start" or "stop" or "restart")) return new CommandResult(command.Id, false, "Unknown service action.", now);
                var message = await tools!.ControlServiceAsync(p.Name, p.Action, ct).ConfigureAwait(false);
                return new CommandResult(command.Id, message.Contains(" is now ", StringComparison.Ordinal), message, DateTimeOffset.UtcNow);
            }

            case CommandKinds.InstallPackage:
            case CommandKinds.UninstallPackage:
            {
                if (packages is null) return new CommandResult(command.Id, false, "Packages aren't available on this operating system.", now);
                var install = command.Kind == CommandKinds.InstallPackage;
                var payload = Parse(command, ProtocolJson.Default.PackagePayload);
                var name = Clip(payload.Name, 80);
                store.Update(s =>
                {
                    s.AppsInProgress.Add(name);
                    s.Notify(NotificationKinds.UpdatesInstalling, install ? "Installing an app" : "Removing an app",
                        install ? $"{name} is being installed. You'll be told when it's ready." : $"{name} is being removed.");
                });
                PackageInstaller.Outcome outcome;
                try
                {
                    outcome = install
                        ? await packages.InstallAsync(payload, ct).ConfigureAwait(false)
                        : await packages.UninstallAsync(payload, ct).ConfigureAwait(false);
                }
                finally
                {
                    store.Update(s => s.AppsInProgress.Remove(name));
                }
                if (outcome.Success)
                {
                    store.Update(s =>
                    {
                        s.ForceInventory = true;
                        if (outcome.Message.StartsWith("Installed", StringComparison.Ordinal) || outcome.Message.StartsWith("Removed", StringComparison.Ordinal))
                            s.Notify(NotificationKinds.UpdatesInstalled, install ? "App installed" : "App removed", install ? $"{name} is ready to use." : $"{name} was removed.");
                    });
                }
                if (outcome.RestartNeeded)
                {
                    var hours = (store.ReadState().Settings ?? AgentSettings.Default).Normalize().RestartDeadlineHours;
                    RequestRestart(TimeSpan.FromHours(hours), $"{name} was {(install ? "installed" : "removed")} and needs a restart to finish.");
                }
                return new CommandResult(command.Id, outcome.Success, outcome.Message, DateTimeOffset.UtcNow);
            }

            case CommandKinds.SendWake:
            {
                // Harmless on any PC (it only sends a broadcast on this PC's own private network), so allowed even with ALLOWSCRIPTS=0.
                var payload = Parse(command, ProtocolJson.Default.WakePayload);
                var sent = await WakeOnLan.SendAsync(payload.Macs, payload.Broadcasts, ct).ConfigureAwait(false);
                return new CommandResult(command.Id, sent > 0, sent > 0 ? $"Wake-up sent{(payload.For is { } who ? $" to {Clip(who, 64)}" : "")}" : "No valid network card address to wake", DateTimeOffset.UtcNow);
            }

            case CommandKinds.RotateAdminPassword:
            {
                // The new password reaches the server before it is put on the account, so it is never lost.
                if (security is null || server is null) return new CommandResult(command.Id, false, "Admin passwords are managed on Windows only.", now);
                var payload = Parse(command, ProtocolJson.Default.AdminRotatePayload);
                if (!AdminPasswords.IsAccountName(payload.Account)) return new CommandResult(command.Id, false, "That account name isn't allowed.", now);
                var token = store.LoadToken() ?? throw new InvalidOperationException("Not enrolled.");
                var password = AdminPasswords.Generate(payload.Length);
                using var client = server();
                await client.PostAsync("api/agent/admin-password", new AdminPasswordEscrow(payload.RotationId, payload.Account, password),
                    ProtocolJson.Default.AdminPasswordEscrow, token, ct).ConfigureAwait(false);
                var problem = security.SetAdminPassword(payload.Account, password);
                await client.PostAsync("api/agent/admin-password/applied", new AdminPasswordApplied(payload.RotationId, problem is null, problem),
                    ProtocolJson.Default.AdminPasswordApplied, token, ct).ConfigureAwait(false);
                if (problem is null) log.LogInformation("New password set for the local admin account {Account}", payload.Account);
                return new CommandResult(command.Id, problem is null, problem ?? $"New password set for {payload.Account}", DateTimeOffset.UtcNow);
            }

            case CommandKinds.BuildImage:
            {
                if (images is null) return new CommandResult(command.Id, false, "Images can only be built on Windows.", now);
#pragma warning disable CA1416 // Only Windows agents are given an image builder.
                return await images.RunAsync(command, Parse(command, ProtocolJson.Default.ImageBuildPayload), ct).ConfigureAwait(false);
#pragma warning restore CA1416
            }

            case CommandKinds.LostOn:
            {
                if (lost is null) return new CommandResult(command.Id, false, "Lost mode needs Windows.", now);
                var payload = Parse(command, ProtocolJson.Default.LostModePayload);
                lost.Enter(Clip(payload.Message, 500));
                if (!payload.BitLockerLock) return new CommandResult(command.Id, true, "Lost mode is on: the message is on the sign-in screen and anyone who signs in is locked out", now);
                var (ok, result) = lost.BitLockerLock();
                return new CommandResult(command.Id, ok, $"Lost mode is on. {result}", DateTimeOffset.UtcNow);
            }

            case CommandKinds.AdminGrant:
            {
                if (!OperatingSystem.IsWindows()) return new CommandResult(command.Id, false, "Admin rights need Windows.", now);
                var payload = Parse(command, ProtocolJson.Default.AdminGrantPayload);
                var minutes = Math.Clamp(payload.Minutes, 15, AdminRules.MaxGrantMinutes);
                var members = Interop.NetApi.AdminMembers() ?? [];
                if (members.Any(m => AdminRules.Same(m, payload.Account)))
                    return new CommandResult(command.Id, true, $"{payload.Account} is already an administrator, so nothing changed", now);
                if (Interop.NetApi.AddAdmin(payload.Account) is { } error) return new CommandResult(command.Id, false, error, now);
                var until = DateTimeOffset.UtcNow.AddMinutes(minutes);
                store.Update(s => { s.TempAdmins.RemoveAll(t => string.Equals(t.Account, payload.Account, StringComparison.OrdinalIgnoreCase)); s.TempAdmins.Add(new TempAdmin(payload.Account, until)); });
                return new CommandResult(command.Id, true, $"{payload.Account} is an administrator until {until.ToLocalTime():g}. They need to sign out and back in first.", now);
            }

            case CommandKinds.ScanVendorUpdates:
            {
                if (vendor is null) return new CommandResult(command.Id, false, "Driver and BIOS updates need Windows.", now);
                var ready = await vendor.PrepareAsync(ct).ConfigureAwait(false);
                var report = await ScanUpdatesAsync(ct).ConfigureAwait(false);
                var found = report?.Windows.Count(w => DriverTools.IsVendorKey(w.UpdateId)) ?? 0;
                return new CommandResult(command.Id, ready.Success, ready.Success ? $"The maker's tool offers {found} update(s)" : ready.Message, DateTimeOffset.UtcNow);
            }

            case CommandKinds.VendorUpdates:
            {
                if (vendor is null) return new CommandResult(command.Id, false, "Driver and BIOS updates need Windows.", now);
                var what = command.PayloadJson is null ? new DriverUpdatePayload() : Parse(command, ProtocolJson.Default.DriverUpdatePayload);
                store.Update(s => s.Notify(NotificationKinds.UpdatesInstalling, "Updating drivers",
                    "Your PC's maker's updates are installing. The screen may flicker briefly."));
                var outcome = await vendor.RunAsync(what, ct).ConfigureAwait(false);
                if (outcome.Success && !outcome.NothingToDo)
                    store.Update(s => s.Notify(NotificationKinds.UpdatesInstalled, "Drivers updated",
                        outcome.RestartNeeded ? "Restart when you can to finish." : "All done."));
                return new CommandResult(command.Id, outcome.Success, outcome.Message, DateTimeOffset.UtcNow);
            }

            case CommandKinds.Shutdown:
            {
                if (system is null) return new CommandResult(command.Id, false, "Shutting down isn't available on this operating system.", now);
                var payload = Parse(command, ProtocolJson.Default.ShutdownPayload);
                if (payload.SkipIfSignedIn && system.SomeoneSignedIn) return new CommandResult(command.Id, true, "Left on: someone is signed in", now);
                var minutes = Math.Clamp(payload.WarningMinutes, 0, 60);
                system.Shutdown(TimeSpan.FromMinutes(minutes), Clip(payload.Message ?? "This computer shuts down soon. Save your work.", 500));
                return new CommandResult(command.Id, true, minutes == 0 ? "Shutting down" : $"Shutting down in {minutes} minutes", now);
            }

            case CommandKinds.LostOff:
                if (lost is null) return new CommandResult(command.Id, false, "Lost mode needs Windows.", now);
                lost.Leave();
                return new CommandResult(command.Id, true, "Lost mode is off", now);

            case CommandKinds.Wipe:
            {
                if (lost is null) return new CommandResult(command.Id, false, "Resetting needs Windows.", now);
                if (!store.LoadConfig().ScriptsAllowed)
                    return new CommandResult(command.Id, false, "This PC was installed with remote scripts turned off, so it won't reset itself remotely.", now);
                var (ok, result) = lost.StartWipe();
                return new CommandResult(command.Id, ok, result, now);
            }

            case CommandKinds.Reimage:
            {
                if (system is null || !OperatingSystem.IsWindows()) return new CommandResult(command.Id, false, "Reinstalling needs Windows.", now);
                if (!store.LoadConfig().ScriptsAllowed)
                    return new CommandResult(command.Id, false, "This PC was installed with remote scripts turned off, so it won't reinstall itself remotely.", now);
                var payload = Parse(command, ProtocolJson.Default.ReimagePayload);
                if (system.StartFromNetworkOnce() is { } problem) return new CommandResult(command.Id, false, problem, now);
                var warn = Math.Clamp(payload.WarningMinutes, 0, 60);
                system.Restart(TimeSpan.FromMinutes(warn), Clip(payload.Message ?? "Your IT admin is reinstalling Windows on this PC. Save your work: everything on it will be erased.", 500));
                return new CommandResult(command.Id, true, warn == 0 ? "Restarting from the network now" : $"Restarting from the network in {warn} minutes", now);
            }

            case CommandKinds.Refresh:
            {
                if (lost is null || server is null || !OperatingSystem.IsWindows()) return new CommandResult(command.Id, false, "Refreshing needs Windows.", now);
                if (!store.LoadConfig().ScriptsAllowed)
                    return new CommandResult(command.Id, false, "This PC was installed with remote scripts turned off, so it won't reinstall itself remotely.", now);
                if (command.PayloadJson is null || JsonSerializer.Deserialize(command.PayloadJson, ProtocolJson.Default.RefreshPayload) is not { } refresh)
                    return new CommandResult(command.Id, false, "No refresh details.", now);
                // The agent's installer goes where the reset keeps it: C:\Recovery\OEM.
                var folder = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\", "Recovery", "OEM", "DeviceHaven");
                Directory.CreateDirectory(folder);
                var msi = Path.Combine(folder, "DeviceHaven-Agent.msi");
                using (var client = server())
                {
                    var token = store.LoadToken() ?? throw new InvalidOperationException("Not enrolled.");
                    var size = await client.DownloadAsync($"api/agent/update/{Uri.EscapeDataString(refresh.AgentVersion)}", token, msi, refresh.AgentSize, ct).ConfigureAwait(false);
                    string hash;
                    await using (var file = File.OpenRead(msi)) hash = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
                    if (size != refresh.AgentSize || !string.Equals(hash, refresh.AgentSha256, StringComparison.OrdinalIgnoreCase))
                        return new CommandResult(command.Id, false, "The agent installer didn't arrive intact, so nothing was changed.", now);
                }
                var (ok, result) = lost.StartRefresh(folder, refresh);
                return new CommandResult(command.Id, ok, result, now);
            }

            case CommandKinds.Defender:
            {
                if (monitor is null) return new CommandResult(command.Id, false, "Defender actions need Windows.", now);
                var payload = Parse(command, ProtocolJson.Default.DefenderPayload);
                log.LogInformation("Defender: {Action}", payload.Action);
                var (ok, result) = await monitor.RunDefenderAsync(payload.Action, ct).ConfigureAwait(false);
                store.Update(s => s.ForceDefender = true);   // send what it found at the next check-in
                return new CommandResult(command.Id, ok, result, DateTimeOffset.UtcNow);
            }

            case CommandKinds.ShellStart:
            {
                if (Refused() is { } refused) return refused with { Id = command.Id };
                if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return new CommandResult(command.Id, false, "The shell isn't available on this operating system yet.", now);
                var payload = Parse(command, ProtocolJson.Default.ShellPayload);
                return await ShellHost.ForAgent(store, log).RunAsync(command, payload, ct).ConfigureAwait(false);
            }

            case CommandKinds.RemoteStart:
            {
                var payload = Parse(command, ProtocolJson.Default.RemotePayload);
                return await _remote.RunAsync(command, payload, ct).ConfigureAwait(false);
            }

            default:
                return new CommandResult(command.Id, false, $"This agent doesn't know how to run '{command.Kind}'", now);
        }
    }

    /// <summary>What this agent allows, reported to the server with each check-in.</summary>
    public AgentCapabilities Capabilities()
    {
        var allowed = tools is not null && store.LoadConfig().ScriptsAllowed;
        return new AgentCapabilities(allowed, allowed, LiveConnection: true);
    }

    /// <summary>Scripts and remote tools: refused when the PC was installed with ALLOWSCRIPTS=0.</summary>
    private CommandResult? Refused()
    {
        if (tools is null) return new CommandResult(Guid.Empty, false, "Remote tools aren't available on this operating system.", DateTimeOffset.UtcNow);
        if (!store.LoadConfig().ScriptsAllowed)
            return new CommandResult(Guid.Empty, false, "Scripts and remote tools are switched off on this PC (installed with ALLOWSCRIPTS=0).", DateTimeOffset.UtcNow);
        return null;
    }

    private static CommandResult Json<T>(AgentCommand command, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, string what)
    {
        var json = JsonSerializer.Serialize(value, type);
        var count = value is System.Collections.ICollection c ? c.Count : 0;
        return new CommandResult(command.Id, true, $"{count} {what}", DateTimeOffset.UtcNow,
            Output: json.Length <= 400_000 ? json : null);
    }

    /// <summary>
    /// Sets (or brings forward) a restart deadline and tells the user once. <paramref name="force"/>
    /// (an admin's own request) restarts at the deadline; otherwise the ring's restart rules decide.
    /// </summary>
    public void RequestRestart(TimeSpan within, string reason, bool force = false)
    {
        var deadline = DateTimeOffset.UtcNow + within;
        store.Update(s =>
        {
            if (s.Restart is { Initiated: false } existing && existing.Deadline <= deadline)
            {
                existing.ForceAtDeadline |= force;
                return;
            }
            var planned = s.Restart is { Initiated: false, ScheduledFor: { } at } && at <= deadline ? at : (DateTimeOffset?)null;
            s.Restart = new RestartState { RequestedAt = DateTimeOffset.UtcNow, Deadline = deadline, Reason = reason, ScheduledFor = planned, ForceAtDeadline = force };
            s.Notify(NotificationKinds.Restart, "Restart needed",
                OperatingSystem.IsWindows() ? $"{reason} Pick a time that suits you before {deadline.ToLocalTime():ddd h:mm tt}, or restart now."
                    : $"{reason} Restart when it suits you before {deadline.ToLocalTime():ddd h:mm tt}.{(force ? " After that it restarts by itself." : "")}");
        });
    }

    private readonly Dictionary<string, DateTimeOffset> _asked = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A notice asking to close the apps, at most once a day for each one.</summary>
    private void AskToClose(IReadOnlyList<string> open, Func<string, string> nameOf)
    {
        var now = DateTimeOffset.UtcNow;
        var ask = open.Where(k => !_asked.TryGetValue(k, out var at) || now - at > TimeSpan.FromHours(20)).ToList();
        if (ask.Count == 0) return;
        foreach (var k in ask) _asked[k] = now;
        var names = Summarise(ask.Select(nameOf).ToList());
        store.Update(s => s.Notify(NotificationKinds.UpdatesInstalling, $"Please close {names}", "There's an update for it. Save your work and close it when it suits you, and it updates by itself within the hour."));
    }

    private static T Parse<T>(AgentCommand command, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) =>
        JsonSerializer.Deserialize(command.PayloadJson ?? "", type) ?? throw new InvalidOperationException("Missing payload");

    private static List<string> ValidKeys(InstallUpdatesPayload payload, int max = 100) =>
        payload.Keys.Where(k => !string.IsNullOrWhiteSpace(k) && k.Length <= 128).Distinct(StringComparer.OrdinalIgnoreCase).Take(max).ToList();

    private static string Summarise(IReadOnlyList<string> names) =>
        names.Count <= 3 ? string.Join(", ", names) : $"{string.Join(", ", names.Take(3))} and {names.Count - 3} more";

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];
}
