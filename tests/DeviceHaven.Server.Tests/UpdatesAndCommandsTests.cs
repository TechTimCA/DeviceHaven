using System.Net;
using System.Net.Http.Json;
using DeviceHaven.Agent;
using DeviceHaven.Agent.Inventory;
using DeviceHaven.Agent.Updates;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Security;
using DeviceHaven.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeviceHaven.Server.Tests;

/// <summary>Commands, update reports, approvals, notifications and restarts, end to end.</summary>
public sealed class UpdatesAndCommandsTests : IDisposable
{
    private const string FakeFingerprint = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;
    private readonly string _agentDir = Path.Combine(Path.GetTempPath(), "devicehaven-agent-tests", Guid.NewGuid().ToString("N"));

    public UpdatesAndCommandsTests() => _admin = _factory.CreateAdminClient();

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
        try { Directory.Delete(_agentDir, recursive: true); } catch (IOException) { }
    }

    internal sealed class FakeUpdates : IUpdateService
    {
        public List<AppUpdate> Apps { get; } =
        [
            new("Google.Chrome", "Google Chrome", "131.0.1", "132.0.2", "winget"),
            new("7zip.7zip", "7-Zip", "23.01", "24.09", "winget"),
        ];
        public List<WindowsUpdate> Windows { get; } =
        [
            new("11111111-2222-3333-4444-555555555555", "2026-11 Cumulative Update for Windows 11", "KB5050001", "Critical", ["Security Updates"], 600_000_000, true),
        ];
        public List<string> InstalledApps { get; } = [];
        public List<string> InstalledWindows { get; } = [];
        public List<string> InstalledPackages { get; } = [];
        public List<string> RemovedPackages { get; } = [];

        /// <summary>Package ids whose install fails, with winget's message.</summary>
        public HashSet<string> Failing { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<IReadOnlyList<ItemResult>> InstallPackagesAsync(IReadOnlyList<string> ids, CancellationToken ct)
        {
            InstalledPackages.AddRange(ids.Where(i => !Failing.Contains(i)));
            return Task.FromResult<IReadOnlyList<ItemResult>>(ids.Select(i => Failing.Contains(i)
                ? new ItemResult(i, false, "Another installation is in progress (1618).")
                : new ItemResult(i, true, "Installed")).ToList());
        }

        public Task<IReadOnlyList<ItemResult>> UninstallPackagesAsync(IReadOnlyList<string> ids, CancellationToken ct)
        {
            RemovedPackages.AddRange(ids);
            return Task.FromResult<IReadOnlyList<ItemResult>>(ids.Select(i => new ItemResult(i, true, "Removed")).ToList());
        }

        /// <summary>Apps somebody has open.</summary>
        public HashSet<string> Open { get; } = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<string> FindOpen(IReadOnlyList<AppUpdate> apps, bool close)
        {
            if (close) Open.Clear();
            return apps.Select(a => a.Id).Where(Open.Contains).ToList();
        }

        public Task<UpdateReport> ScanAsync(CancellationToken ct) =>
            Task.FromResult(new UpdateReport(Apps.ToList(), Windows.ToList(), DateTimeOffset.UtcNow, false));

        public Task<IReadOnlyList<ItemResult>> InstallAppsAsync(IReadOnlyList<string> ids, CancellationToken ct)
        {
            InstalledApps.AddRange(ids);
            Apps.RemoveAll(a => ids.Contains(a.Id));
            return Task.FromResult<IReadOnlyList<ItemResult>>(ids.Select(i => new ItemResult(i, true, "Installed")).ToList());
        }

        public Task<(IReadOnlyList<ItemResult> Results, bool RebootRequired)> InstallWindowsAsync(IReadOnlyList<string> updateIds, CancellationToken ct)
        {
            InstalledWindows.AddRange(updateIds);
            Windows.RemoveAll(w => updateIds.Contains(w.UpdateId));
            return Task.FromResult<(IReadOnlyList<ItemResult>, bool)>((updateIds.Select(i => new ItemResult(i, true, "Installed")).ToList(), true));
        }
    }

    [Fact]
    public async Task A_forced_restart_carries_its_warning_and_old_agents_still_restart_soon()
    {
        using var admin = _factory.CreateAdminClient();
        var bad = await admin.PostAsJsonAsync("/api/admin/commands/broadcast", new { kind = "restart.request", forceInMinutes = 90 });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var (payload, error) = DeviceHaven.Server.Endpoints.AdminEndpoints.BuildPayload(CommandKinds.RequestRestart, null, null, 240, 0);
        Assert.Null(error);
        var restart = System.Text.Json.JsonSerializer.Deserialize(payload!, ProtocolJson.Default.RestartPayload)!;
        Assert.Equal((0, 5), (restart.ForceInMinutes, restart.DeadlineMinutes));
    }

    internal sealed class FakeSystem : ISystemActions
    {
        public List<TimeSpan> Restarts { get; } = [];
        public DateTimeOffset BootTime { get; set; } = DateTimeOffset.UtcNow.AddDays(-1);
        public void Restart(TimeSpan delay, string message) => Restarts.Add(delay);
        public List<TimeSpan> Shutdowns { get; } = [];
        public bool SomeoneSignedIn { get; set; }
        public void Shutdown(TimeSpan delay, string message) => Shutdowns.Add(delay);
        public string? NetworkProblem { get; set; }
        public int NetworkStarts { get; private set; }
        public string? StartFromNetworkOnce() { if (NetworkProblem is null) NetworkStarts++; return NetworkProblem; }
    }

    internal sealed class Collector : IInventoryCollector
    {
        public InventorySnapshot Collect() => ServerSecurityTests.SampleInventory();
    }

    private async Task<(AgentWorker Worker, AgentStore Store, FakeUpdates Updates, FakeSystem System, Guid DeviceId)> EnrolledAgentAsync()
    {
        var code = await _factory.CreateCodeAsync();
        var store = new AgentStore(_agentDir);
        store.SaveConfig(new AgentConfig { ServerUrl = "https://devicehaven.test:8443", Fingerprint = FakeFingerprint, EnrollmentCode = code });
        var updates = new FakeUpdates();
        var system = new FakeSystem();
        var runner = new CommandRunner(store, updates, NullLogger<CommandRunner>.Instance, system: system);
        var worker = new AgentWorker(store, new Collector(), NullLogger<AgentWorker>.Instance,
            c => new ServerClient(c.ServerUrl!, c.Fingerprint!, _factory.Server.CreateHandler()), null, runner, system);
        await worker.RunOnceAsync(CancellationToken.None);
        return (worker, store, updates, system, store.ReadState().DeviceId!.Value);
    }

    /// <summary>Check in, run any commands received, then check in again to report the results.</summary>
    private static async Task CycleAsync(AgentWorker worker)
    {
        await worker.RunOnceAsync(CancellationToken.None);
        await worker.Runner.RunPendingAsync(CancellationToken.None);
        await worker.RunOnceAsync(CancellationToken.None);
    }

    [Fact]
    public void Winget_upgrade_table_is_parsed_from_real_output()
    {
        const string output =
            "   - \r   \\ \r                                                                                                                        \r" +
            "Name                                   Id                         Version        Available      Source\n" +
            "--------------------------------------------------------------------------------------------------------\n" +
            "Google Chrome                          Google.Chrome              131.0.6778.86  131.0.6778.109 winget\n" +
            "Microsoft Visual C++ 2015-2022 Redist… Microsoft.VCRedist.2015+.x64 14.38.33135.0 14.42.34433.0 winget\n" +
            "7-Zip 23.01 (x64)                      7zip.7zip                  23.01          24.09          winget\n" +
            "3 upgrades available.\n";

        var updates = WingetClient.ParseUpgradeTable(output);

        Assert.Equal(3, updates.Count);
        Assert.Equal(("Google.Chrome", "131.0.6778.86", "131.0.6778.109"), (updates[0].Id, updates[0].CurrentVersion, updates[0].AvailableVersion));
        Assert.Equal("Microsoft.VCRedist.2015+.x64", updates[1].Id);
        Assert.Equal("14.42.34433.0", updates[1].AvailableVersion);
        Assert.Equal(("7zip.7zip", "7-Zip 23.01 (x64)"), (updates[2].Id, updates[2].Name));
    }

    [Fact]
    public void Winget_output_with_no_upgrades_gives_an_empty_list()
    {
        Assert.Empty(WingetClient.ParseUpgradeTable("No installed package found matching input criteria.\n"));
        Assert.False(WingetClient.IsValidId("Bad Id; rm -rf"));
        Assert.True(WingetClient.IsValidId("Microsoft.VCRedist.2015+.x64"));
    }

    [Fact]
    public async Task Message_from_the_console_reaches_the_tray_and_is_marked_done()
    {
        var (worker, store, _, _, deviceId) = await EnrolledAgentAsync();

        var send = await _admin.PostAsJsonAsync($"/api/admin/devices/{deviceId}/commands",
            new { kind = CommandKinds.Notify, title = "Heads up", message = "Server maintenance tonight at 9 pm." });
        Assert.Equal(HttpStatusCode.OK, send.StatusCode);

        await CycleAsync(worker);

        var note = store.ReadState().Notifications.Single(n => n.Kind == NotificationKinds.Message);
        Assert.Equal(("Heads up", "Server maintenance tonight at 9 pm."), (note.Title, note.Message));
        var commands = _factory.Services.GetRequiredService<Store>().ListCommands(deviceId);
        Assert.Equal("done", commands.Single(c => c.Kind == CommandKinds.Notify).Status);
    }

    [Fact]
    public async Task Bad_commands_are_refused()
    {
        var (_, _, _, _, deviceId) = await EnrolledAgentAsync();
        var tooLong = await _admin.PostAsJsonAsync($"/api/admin/devices/{deviceId}/commands",
            new { kind = CommandKinds.Notify, message = new string('x', 501) });
        var install = await _admin.PostAsJsonAsync($"/api/admin/devices/{deviceId}/commands",
            new { kind = CommandKinds.InstallAppUpdates, message = "Google.Chrome" });

        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, install.StatusCode);   // installs only through approvals
    }

    [Fact]
    public async Task Updates_are_reported_approved_installed_and_cleared()
    {
        var (worker, store, updates, system, deviceId) = await EnrolledAgentAsync();
        await worker.Runner.ScanUpdatesAsync(CancellationToken.None);
        await worker.RunOnceAsync(CancellationToken.None);

        // The console sees both apps and the Windows update.
        var groups = await _admin.GetFromJsonAsync<List<UpdateGroup>>("/api/admin/updates");
        Assert.Equal(3, groups!.Count);

        // Approve Chrome only.
        var approve = await _admin.PostAsJsonAsync("/api/admin/updates/approve",
            new { items = new[] { new { kind = UpdateKinds.App, key = "Google.Chrome" } } });
        Assert.Equal(HttpStatusCode.OK, approve.StatusCode);
        var pending = await _admin.GetFromJsonAsync<DeviceUpdateState>($"/api/admin/devices/{deviceId}/updates");
        Assert.Equal("approved", pending!.Updates.Single(u => u.Key == "Google.Chrome").ApprovalStatus);
        Assert.Null(pending.Updates.Single(u => u.Key == "7zip.7zip").ApprovalStatus);

        await CycleAsync(worker);

        Assert.Equal(["Google.Chrome"], updates.InstalledApps);          // only what was approved
        Assert.Contains(store.ReadState().Notifications, n => n.Kind == NotificationKinds.UpdatesInstalled && n.Message.Contains("Google Chrome", StringComparison.Ordinal));
        var after = await _admin.GetFromJsonAsync<DeviceUpdateState>($"/api/admin/devices/{deviceId}/updates");
        Assert.DoesNotContain(after!.Updates, u => u.Key == "Google.Chrome");   // gone after the re-scan
        Assert.Empty(system.Restarts);
    }

    [Fact]
    public async Task An_open_app_waits_and_updates_once_its_closed()
    {
        var (worker, agent, updates, _, deviceId) = await EnrolledAgentAsync();
        var store = _factory.Services.GetRequiredService<Store>();
        await worker.Runner.ScanUpdatesAsync(CancellationToken.None);
        await worker.RunOnceAsync(CancellationToken.None);
        updates.Open.Add("Google.Chrome");
        store.Approve([new ApprovalItem(UpdateKinds.App, "Google.Chrome", null), new ApprovalItem(UpdateKinds.App, "7zip.7zip", null)], "tim");
        await CycleAsync(worker);

        Assert.Equal(["7zip.7zip"], updates.InstalledApps);
        var ring = store.ListRingsRaw().Single(r => r.IsDefault);
        var chrome = store.RingApps(ring.Id).Single(a => a.Id == "Google.Chrome");
        Assert.Equal(("open", 1, "131.0.1", "132.0.2"), (chrome.State, chrome.Open, chrome.From, chrome.Version));
        Assert.Equal("done", store.RingApps(ring.Id).Single(a => a.Id == "7zip.7zip").State);
        Assert.Empty(store.UpdateHistory(30, "failed", null, null, null, false).Rows);   // waiting isn't failing
        Assert.DoesNotContain(agent.ReadState().Notifications, n => n.Title.Contains("close", StringComparison.Ordinal));

        // Still open an hour later, and after a week people are asked.
        _factory.Time.Advance(TimeSpan.FromHours(1));
        await CycleAsync(worker);
        Assert.DoesNotContain("Google.Chrome", updates.InstalledApps);
        _factory.Time.Advance(TimeSpan.FromDays(7));
        await CycleAsync(worker);
        Assert.Contains(agent.ReadState().Notifications, n => n.Title == "Please close Google Chrome");

        updates.Open.Clear();
        _factory.Time.Advance(TimeSpan.FromHours(1));
        await CycleAsync(worker);
        Assert.Contains("Google.Chrome", updates.InstalledApps);
        Assert.DoesNotContain(store.ListUpdateGroups(), g => g.Kind == UpdateKinds.App);
    }

    [Theory]
    [InlineData(@"C:\Program Files\Google\Chrome\Application", null, @"C:\Program Files\Google\Chrome\Application")]
    [InlineData("", "\"C:\\Program Files\\7-Zip\\7zFM.exe\",0", @"C:\Program Files\7-Zip")]
    [InlineData(null, @"C:\Users\sam\AppData\Roaming\Zoom\bin\Zoom.exe,0", @"C:\Users\sam\AppData\Roaming\Zoom\bin")]
    [InlineData(null, @"C:\Windows\Installer\{A}\icon.exe", null)]
    [InlineData(@"C:\Program Files\", null, null)]
    [InlineData(null, @"C:\ProgramData\Package Cache\{B}\setup.exe", null)]
    public void An_apps_folder_is_only_used_when_its_its_own(string? location, string? icon, string? folder) =>
        Assert.Equal(folder, OpenApps.FolderOf(location, icon));

    [Fact]
    public void Winget_names_match_installed_names()
    {
        Assert.True(OpenApps.SameApp("7-Zip 24.08 (x64)", "7-Zip"));
        Assert.True(OpenApps.SameApp("Microsoft Visual Studio Code (User)", "Microsoft Visual Studio C…"));
        Assert.False(OpenApps.SameApp("Gitea", "Git"));
    }

    [Fact]
    public async Task Windows_updates_that_need_a_restart_never_interrupt_someone_signed_in()
    {
        var (worker, store, updates, system, _) = await EnrolledAgentAsync();
        system.SomeoneSignedIn = true;
        await worker.Runner.ScanUpdatesAsync(CancellationToken.None);
        await worker.RunOnceAsync(CancellationToken.None);

        await _admin.PostAsJsonAsync("/api/admin/updates/approve",
            new { items = new[] { new { kind = UpdateKinds.Windows, key = "11111111-2222-3333-4444-555555555555" } } });
        await CycleAsync(worker);

        Assert.Single(updates.InstalledWindows);
        var state = store.ReadState();
        Assert.NotNull(state.Restart);
        Assert.False(state.Restart!.ForceAtDeadline);
        Assert.Contains(state.Notifications, n => n.Kind == NotificationKinds.Restart);
        Assert.Empty(system.Restarts);

        store.Update(s => s.Restart!.Deadline = DateTimeOffset.UtcNow.AddMinutes(-1));
        await worker.RunOnceAsync(CancellationToken.None);
        Assert.Empty(system.Restarts);                                    // overdue, but someone is using it

        system.SomeoneSignedIn = false;                                   // they signed out
        await worker.RunOnceAsync(CancellationToken.None);
        Assert.Equal([TimeSpan.FromMinutes(1)], system.Restarts);
        await worker.RunOnceAsync(CancellationToken.None);
        Assert.Single(system.Restarts);                                   // once

        system.BootTime = DateTimeOffset.UtcNow;                          // the PC restarted
        await worker.RunOnceAsync(CancellationToken.None);
        Assert.Null(store.ReadState().Restart);
    }

    [Fact]
    public async Task A_ring_that_restarts_anyway_warns_for_15_minutes_at_the_deadline()
    {
        var (worker, store, _, system, deviceId) = await EnrolledAgentAsync();
        system.SomeoneSignedIn = true;
        var group = await CreateGroupAsync("Strict", new { });
        await RingAsync("Strict", new { restarts = new { forceAtDeadline = true, reminderHours = 2 }, restartDeadlineHours = 8 }, group);
        await MoveAsync(deviceId, group);
        await worker.RunOnceAsync(CancellationToken.None);
        var settings = store.ReadState().Settings!;
        Assert.Equal((true, 2, 8), (settings.Restarts!.ForceAtDeadline, settings.Restarts.ReminderHours, settings.RestartDeadlineHours));

        worker.Runner.RequestRestart(TimeSpan.FromHours(8), "Updates were installed.");
        await worker.RunOnceAsync(CancellationToken.None);
        Assert.Empty(system.Restarts);
        store.Update(s => s.Restart!.Deadline = DateTimeOffset.UtcNow.AddMinutes(-1));
        await worker.RunOnceAsync(CancellationToken.None);
        Assert.Equal([TimeSpan.FromMinutes(15)], system.Restarts);
    }

    [Fact]
    public async Task People_can_plan_their_restart_up_to_the_deadline()
    {
        var (worker, store, _, system, _) = await EnrolledAgentAsync();
        system.SomeoneSignedIn = true;
        var tray = new TrayPipeServer(store, system, NullLogger<TrayPipeServer>.Instance);
        Assert.False(tray.Handle(new TrayRequest(TrayActions.ScheduleRestart, At: DateTimeOffset.UtcNow.AddHours(1))).Ok);   // nothing to plan

        worker.Runner.RequestRestart(TimeSpan.FromHours(24), "Updates were installed.");
        var late = tray.Handle(new TrayRequest(TrayActions.ScheduleRestart, At: DateTimeOffset.UtcNow.AddHours(30)));
        Assert.False(late.Ok);
        var tonight = DateTimeOffset.UtcNow.AddHours(6);
        var planned = tray.Handle(new TrayRequest(TrayActions.ScheduleRestart, At: tonight));
        Assert.True(planned.Ok);
        Assert.Equal(tonight, planned.Status!.Restart!.ScheduledFor);
        Assert.False(planned.Status.Restart.ForceAtDeadline);

        await worker.RunOnceAsync(CancellationToken.None);
        Assert.Empty(system.Restarts);                                    // not yet
        store.Update(s => s.Restart!.ScheduledFor = DateTimeOffset.UtcNow.AddMinutes(-1));
        await worker.RunOnceAsync(CancellationToken.None);
        Assert.Equal([TimeSpan.FromMinutes(2)], system.Restarts);         // at the time they picked

        var cleared = tray.Handle(new TrayRequest(TrayActions.ScheduleRestart));
        Assert.False(cleared.Ok);                                         // already restarting
    }

    [Fact]
    public async Task Approving_an_update_a_pc_never_reported_does_nothing()
    {
        var (worker, _, _, _, _) = await EnrolledAgentAsync();
        await worker.Runner.ScanUpdatesAsync(CancellationToken.None);
        await worker.RunOnceAsync(CancellationToken.None);

        var response = await _admin.PostAsJsonAsync("/api/admin/updates/approve",
            new { items = new[] { new { kind = UpdateKinds.App, key = "Evil.Package" } } });
        var body = await response.Content.ReadFromJsonAsync<Dictionary<string, int>>();
        Assert.Equal(0, body!["installs"]);
    }

    [Fact]
    public async Task Restart_request_from_the_console_sets_a_deadline()
    {
        var (worker, store, _, _, deviceId) = await EnrolledAgentAsync();
        await _admin.PostAsJsonAsync($"/api/admin/devices/{deviceId}/commands",
            new { kind = CommandKinds.RequestRestart, deadlineMinutes = 60, message = "New drivers installed." });
        await CycleAsync(worker);

        var restart = store.ReadState().Restart!;
        Assert.InRange(restart.Deadline, DateTimeOffset.UtcNow.AddMinutes(55), DateTimeOffset.UtcNow.AddMinutes(61));
        Assert.Equal("New drivers installed.", restart.Reason);
    }

    [Fact]
    public async Task Tray_can_read_status_and_ask_for_a_restart_only()
    {
        var (worker, store, _, system, _) = await EnrolledAgentAsync();
#pragma warning disable CA1416 // the pipe itself is Windows-only; the request handling isn't
        var tray = new TrayPipeServer(store, system, NullLogger<TrayPipeServer>.Instance);
        var status = tray.Handle(new TrayRequest(TrayActions.Status));
        var restart = tray.Handle(new TrayRequest(TrayActions.RestartNow));
        var other = tray.Handle(new TrayRequest("runCommand"));
#pragma warning restore CA1416

        Assert.True(status.Ok);
        Assert.True(status.Status!.Enrolled);
        Assert.True(status.Status.Connected);
        Assert.True(restart.Ok);
        Assert.Single(system.Restarts);
        Assert.False(other.Ok);
        await Task.CompletedTask;
        GC.KeepAlive(worker);
    }

    // ---------- Groups, rings, auto-approval and maintenance windows ----------

    private const string CumulativeUpdate = "11111111-2222-3333-4444-555555555555";
    private const string DriverUpdate = "99999999-2222-3333-4444-555555555555";

    private async Task<long> CreateGroupAsync(string name, object policy)
    {
        var created = await _admin.PostAsJsonAsync("/api/admin/groups", new { name, policy });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        return (await created.Content.ReadFromJsonAsync<Dictionary<string, long>>())!["id"];
    }

    /// <summary>A ring with these settings, assigned to a group.</summary>
    private async Task<long> RingAsync(string name, object settings, long groupId)
    {
        var created = await _admin.PostAsJsonAsync("/api/admin/update-rings", new { name });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("ring").GetProperty("id").GetInt64();
        var saved = await _admin.PutAsJsonAsync($"/api/admin/update-rings/{id}",
            new { name, settings, assigned = new[] { new { kind = "group", target = groupId.ToString(System.Globalization.CultureInfo.InvariantCulture), excluded = false } } });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        return id;
    }

    /// <summary>Sets the settings of the Everyone ring (every PC no other ring covers).</summary>
    private async Task SetEveryoneAsync(object settings)
    {
        var id = _factory.Services.GetRequiredService<Store>().ListRingsRaw().Single(r => r.IsDefault).Id;
        Assert.Equal(HttpStatusCode.OK, (await _admin.PutAsJsonAsync($"/api/admin/update-rings/{id}", new { settings })).StatusCode);
    }

    private async Task MoveAsync(Guid deviceId, long groupId) =>
        Assert.Equal(HttpStatusCode.NoContent,
            (await _admin.PutAsJsonAsync($"/api/admin/devices/{deviceId}/group", new { groupId })).StatusCode);

    private async Task<DeviceUpdateState> UpdatesFor(Guid deviceId) =>
        (await _admin.GetFromJsonAsync<DeviceUpdateState>($"/api/admin/devices/{deviceId}/updates"))!;

    [Fact]
    public void Maintenance_windows_handle_days_hours_and_overnight()
    {
        var weeknights = new MaintenanceWindow([1, 2, 3, 4, 5], 22, 5);    // Mon-Fri 10 pm to 5 am
        var wednesday = new DateTime(2026, 11, 25);
        Assert.True(weeknights.Contains(wednesday.AddHours(23)));
        Assert.True(weeknights.Contains(wednesday.AddHours(2)));          // Tuesday night's window
        Assert.False(weeknights.Contains(wednesday.AddHours(12)));
        Assert.True(weeknights.Contains(new DateTime(2026, 11, 28, 3, 0, 0)));   // Friday night runs into Saturday
        Assert.False(weeknights.Contains(new DateTime(2026, 11, 28, 23, 0, 0))); // but not Saturday night
        Assert.True(new MaintenanceWindow([0, 6], 0, 0).Contains(new DateTime(2026, 11, 29, 15, 0, 0)));
        Assert.Equal("Mon, Tue, Wed, Thu, Fri, 10 pm to 5 am", weeknights.Describe());
    }

    [Fact]
    public async Task Test_group_gets_security_updates_automatically_but_never_drivers()
    {
        var (worker, _, updates, _, deviceId) = await EnrolledAgentAsync();
        updates.Windows.Add(new(DriverUpdate, "Intel - Display - 31.0.101", null, null, ["Drivers"], 50_000_000, true));
        var test = await CreateGroupAsync("Test PCs", new { });
        await RingAsync("Test PCs", new { quality = "security", drivers = "off" }, test);
        await MoveAsync(deviceId, test);

        await worker.Runner.ScanUpdatesAsync(CancellationToken.None);
        await worker.RunOnceAsync(CancellationToken.None);               // report, and the rules approve

        var state = await UpdatesFor(deviceId);
        Assert.Equal("approved", state.Updates.Single(u => u.Key == CumulativeUpdate).ApprovalStatus);
        Assert.Null(state.Updates.Single(u => u.Key == DriverUpdate).ApprovalStatus);
        Assert.Null(state.Updates.Single(u => u.Key == "Google.Chrome").ApprovalStatus);   // apps are off

        await CycleAsync(worker);
        Assert.Equal([CumulativeUpdate], updates.InstalledWindows);
        var audit = await _admin.GetStringAsync("/api/admin/audit");
        Assert.Contains("auto-approve (Test PCs)", audit, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_DeviceHaven_installs_windows_updates_when_the_group_says_so()
    {
        const string definitions = "77777777-2222-3333-4444-555555555555";
        var (worker, _, updates, _, deviceId) = await EnrolledAgentAsync();
        updates.Windows.Add(new(definitions, "Security Intelligence Update for Microsoft Defender Antivirus - KB2267602", "KB2267602", null, ["Definition Updates"], 100_000_000, true));
        var locked = await CreateGroupAsync("Locked down", new { settings = new[] { "wu-auto-mode=4" } });
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PutAsJsonAsync($"/api/admin/groups/{locked}",
            new { policy = new { windowsManaged = true, settings = new[] { "wu-auto-mode=4" } } })).StatusCode);
        Assert.Contains("only through DeviceHaven", await _admin.GetStringAsync("/api/admin/audit"), StringComparison.Ordinal);
        await MoveAsync(deviceId, locked);

        await worker.Runner.ScanUpdatesAsync(CancellationToken.None);
        await worker.RunOnceAsync(CancellationToken.None);
        var state = await UpdatesFor(deviceId);
        Assert.True(state.WindowsManaged);
        Assert.Equal("approved", state.Updates.Single(u => u.Key == definitions).ApprovalStatus);   // virus definitions don't wait
        Assert.Null(state.Updates.Single(u => u.Key == CumulativeUpdate).ApprovalStatus);          // everything else waits for you

        await CycleAsync(worker);
        Assert.Equal([definitions], updates.InstalledWindows);

        // What the PCs are told: Windows doesn't install on its own and Settings can't either, whatever else the group says.
        var store = _factory.Services.GetRequiredService<Store>();
        IReadOnlyList<RegistryValue> Values() => Server.Imaging.PolicyCatalog.Resolve(store.ListGroups().First(g => g.Id == locked).Policy).Values;
        Assert.Equal("1", Values().Single(v => v.Name == "NoAutoUpdate").Value);
        Assert.Equal("1", Values().Single(v => v.Name == "SetDisableUXWUAccess").Value);
        Assert.Equal("1", Values().Single(v => v.Name == "NoAutoRebootWithLoggedOnUsers").Value);   // DeviceHaven restarts, not Windows
        Assert.Equal("0", Values().Single(v => v.Name == "AllowOptionalContent").Value);
        Assert.Equal("1", Values().Single(v => v.Name == "SetAllowOptionalContent").Value);

        // Switched off: back to the group's own Windows Update settings.
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PutAsJsonAsync($"/api/admin/groups/{locked}",
            new { policy = new { windowsManaged = false, settings = new[] { "wu-auto-mode=4" } } })).StatusCode);
        Assert.Equal("0", Values().Single(v => v.Name == "NoAutoUpdate").Value);
        Assert.DoesNotContain(Values(), v => v.Name == "SetDisableUXWUAccess");
        Assert.False((await UpdatesFor(deviceId)).WindowsManaged);
    }

    [Fact]
    public async Task A_declined_update_is_never_auto_approved_until_approved_by_hand()
    {
        var (worker, _, updates, _, deviceId) = await EnrolledAgentAsync();
        Assert.Equal(HttpStatusCode.OK, (await _admin.PostAsJsonAsync("/api/admin/updates/decline",
            new { items = new[] { new { kind = "windows", key = CumulativeUpdate } } })).StatusCode);
        await SetEveryoneAsync(new { quality = "all" });

        await worker.Runner.ScanUpdatesAsync(CancellationToken.None);
        await worker.RunOnceAsync(CancellationToken.None);
        Assert.Equal("declined", (await UpdatesFor(deviceId)).Updates.Single(u => u.Key == CumulativeUpdate).ApprovalStatus);
        var list = await _admin.GetFromJsonAsync<List<UpdateGroup>>("/api/admin/updates");
        Assert.NotNull(list!.Single(u => u.Key == CumulativeUpdate).DeclinedAt);
        await CycleAsync(worker);
        Assert.Empty(updates.InstalledWindows);

        // Approving it by hand takes the decline away and installs it.
        await _admin.PostAsJsonAsync("/api/admin/updates/approve", new { items = new[] { new { kind = "windows", key = CumulativeUpdate } } });
        await CycleAsync(worker);
        Assert.Equal([CumulativeUpdate], updates.InstalledWindows);
        Assert.Contains("updates.declined", await _admin.GetStringAsync("/api/admin/audit"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Shutdowns_warn_first_and_leave_pcs_alone_when_asked_to_while_someone_is_signed_in()
    {
        var (worker, _, _, system, deviceId) = await EnrolledAgentAsync();
        var store = _factory.Services.GetRequiredService<Store>();
        store.CreateCommand(deviceId, CommandKinds.Shutdown, System.Text.Json.JsonSerializer.Serialize(new ShutdownPayload(10, "Lights out"), ProtocolJson.Default.ShutdownPayload), "tests");
        await CycleAsync(worker);
        Assert.Equal([TimeSpan.FromMinutes(10)], system.Shutdowns);

        system.SomeoneSignedIn = true;
        store.CreateCommand(deviceId, CommandKinds.Shutdown, System.Text.Json.JsonSerializer.Serialize(new ShutdownPayload(1, null, SkipIfSignedIn: true), ProtocolJson.Default.ShutdownPayload), "tests");
        await CycleAsync(worker);
        Assert.Single(system.Shutdowns);
        Assert.Contains(store.ListCommands(deviceId), c => c.Kind == CommandKinds.Shutdown && c.Result == "Left on: someone is signed in");
    }

    [Fact]
    public async Task Ring_delays_hold_updates_until_they_have_been_out_long_enough()
    {
        var (worker, _, updates, _, deviceId) = await EnrolledAgentAsync();
        await SetEveryoneAsync(new { quality = "all", qualityDelayDays = 3, appsAuto = "listed", appAllowList = new[] { "7zip.7zip" }, appDelayDays = 2 });

        await worker.Runner.ScanUpdatesAsync(CancellationToken.None);
        await worker.RunOnceAsync(CancellationToken.None);
        Assert.All((await UpdatesFor(deviceId)).Updates, u => Assert.Null(u.ApprovalStatus));

        _factory.Time.Advance(TimeSpan.FromDays(2.1));
        await worker.RunOnceAsync(CancellationToken.None);
        var day2 = await UpdatesFor(deviceId);
        Assert.Equal("approved", day2.Updates.Single(u => u.Key == "7zip.7zip").ApprovalStatus);
        Assert.Null(day2.Updates.Single(u => u.Key == "Google.Chrome").ApprovalStatus);   // not on the list
        Assert.Null(day2.Updates.Single(u => u.Key == CumulativeUpdate).ApprovalStatus);

        _factory.Time.Advance(TimeSpan.FromDays(1));
        await worker.RunOnceAsync(CancellationToken.None);
        Assert.Equal("approved", (await UpdatesFor(deviceId)).Updates.Single(u => u.Key == CumulativeUpdate).ApprovalStatus);
        GC.KeepAlive(updates);
    }

    [Fact]
    public async Task Approved_installs_wait_for_the_maintenance_window()
    {
        var (worker, store, updates, _, deviceId) = await EnrolledAgentAsync();
        // The test clock is Wednesday 6 pm UTC. Window: every day, 1 am to 5 am.
        var nightly = await CreateGroupAsync("Nightly", new { });
        await RingAsync("Nightly", new { window = new { days = new[] { 0, 1, 2, 3, 4, 5, 6 }, startHour = 1, endHour = 5 } }, nightly);
        await MoveAsync(deviceId, nightly);
        await worker.Runner.ScanUpdatesAsync(CancellationToken.None);
        await worker.RunOnceAsync(CancellationToken.None);

        await _admin.PostAsJsonAsync("/api/admin/updates/approve",
            new { items = new[] { new { kind = UpdateKinds.App, key = "Google.Chrome" } } });
        await _admin.PostAsJsonAsync($"/api/admin/devices/{deviceId}/commands",
            new { kind = CommandKinds.Notify, message = "Messages aren't held." });
        await CycleAsync(worker);

        Assert.Empty(updates.InstalledApps);
        Assert.Contains(store.ReadState().Notifications, n => n.Message == "Messages aren't held.");
        Assert.Equal("1 am to 5 am", store.ReadState().Settings!.Maintenance!.Describe()[^12..]);

        _factory.Time.Advance(TimeSpan.FromHours(8));                     // 2 am Thursday
        await CycleAsync(worker);
        Assert.Equal(["Google.Chrome"], updates.InstalledApps);
    }

    [Fact]
    public async Task Forced_restart_waits_for_the_maintenance_window()
    {
        var (worker, store, _, system, deviceId) = await EnrolledAgentAsync();
        var notToday = (int)DateTime.Now.AddDays(3).DayOfWeek;
        var group = await CreateGroupAsync("Weekly", new { });
        await RingAsync("Weekly", new { window = new { days = new[] { notToday }, startHour = 0, endHour = 0 } }, group);
        await MoveAsync(deviceId, group);
        await _admin.PostAsJsonAsync($"/api/admin/devices/{deviceId}/commands",
            new { kind = CommandKinds.RequestRestart, deadlineMinutes = 60 });
        await CycleAsync(worker);

        store.Update(s => s.Restart!.Deadline = DateTimeOffset.UtcNow.AddMinutes(-1));
        await worker.RunOnceAsync(CancellationToken.None);
        Assert.Empty(system.Restarts);                                    // deadline passed, window shut

        await _admin.PutAsJsonAsync($"/api/admin/devices/{deviceId}/group", new { groupId = 1 });   // Everyone: any time
        await worker.RunOnceAsync(CancellationToken.None);               // picks up the new settings
        await worker.RunOnceAsync(CancellationToken.None);               // and acts on them
        Assert.Single(system.Restarts);
    }

    [Fact]
    public async Task Deleting_a_group_moves_its_pcs_to_everyone_and_everyone_stays()
    {
        var (_, _, _, _, deviceId) = await EnrolledAgentAsync();
        var lab = await CreateGroupAsync("Lab", new { });
        await MoveAsync(deviceId, lab);
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.PostAsJsonAsync("/api/admin/groups", new { name = "lab" })).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await _admin.DeleteAsync($"/api/admin/groups/{lab}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.DeleteAsync("/api/admin/groups/1")).StatusCode);

        var devices = await _admin.GetFromJsonAsync<List<DeviceSummary>>("/api/admin/devices");
        Assert.Equal((1L, "Everyone"), (devices!.Single().GroupId, devices!.Single().GroupName));
        var groups = await _admin.GetFromJsonAsync<List<GroupInfo>>("/api/admin/groups");
        Assert.Equal(1, groups!.Single().DeviceCount);
    }

    [Fact]
    public async Task Viewers_can_see_groups_but_not_change_them()
    {
        using var viewer = _factory.CreateAdminClient(Roles.Viewer);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/admin/groups")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/admin/groups", new { name = "Sneaky" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync("/api/admin/groups/1", new { policy = new { appsAuto = "all" } })).StatusCode);
    }
}
