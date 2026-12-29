using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using DeviceHaven.Agent;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Security;
using DeviceHaven.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeviceHaven.Server.Tests;

/// <summary>App catalog, self-service from the tray, scripts, remote tools and the live connection.</summary>
public sealed class ToolsAndCatalogTests : IDisposable
{
    private const string FakeFingerprint = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;
    private readonly string _agentDir = Path.Combine(Path.GetTempPath(), "devicehaven-agent-tests", Guid.NewGuid().ToString("N"));

    public ToolsAndCatalogTests() => _admin = _factory.CreateAdminClient();

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
        try { Directory.Delete(_agentDir, recursive: true); } catch (IOException) { }
    }

    internal sealed class FakeTools : IRemoteTools
    {
        public List<string> Ran { get; } = [];
        public List<int> Stopped { get; } = [];

        public IReadOnlyList<ProcessInfo> ListProcesses() =>
            [new(4242, "chrome", 12.5, 400_000_000, null, DateTimeOffset.UtcNow), new(77, "notepad", 0.2, 20_000_000, null, null)];

        public string StopProcess(int pid, string? expectedName)
        {
            Stopped.Add(pid);
            return $"Stopped {expectedName} ({pid})";
        }

        public IReadOnlyList<ServiceInfo> ListServices() => [new("Spooler", "Print Spooler", "Running", "Automatic")];

        public Task<string> ControlServiceAsync(string name, string action, CancellationToken ct) =>
            Task.FromResult($"{name} is now running");

        public IReadOnlyList<EventInfo> ReadEvents(EventLogPayload query) =>
            [new(DateTimeOffset.UtcNow, "Error", "disk", 7, "The device has a bad block.")];

        public Task<(int ExitCode, string Output)> RunScriptAsync(Guid id, string body, TimeSpan timeout, CancellationToken ct)
        {
            Ran.Add(body);
            return Task.FromResult((0, "Hello from DESKTOP-TEST\n"));
        }
    }

    private sealed record Agent(AgentWorker Worker, AgentStore Store, UpdatesAndCommandsTests.FakeUpdates Updates, FakeTools Tools, Guid DeviceId);

    private async Task<Agent> EnrolledAgentAsync(bool allowScripts = true)
    {
        var code = await _factory.CreateCodeAsync();
        var store = new AgentStore(_agentDir);
        store.SaveConfig(new AgentConfig
        {
            ServerUrl = "https://devicehaven.test:8443", Fingerprint = FakeFingerprint, EnrollmentCode = code,
            AllowScripts = allowScripts ? null : false,
        });
        var updates = new UpdatesAndCommandsTests.FakeUpdates();
        var tools = new FakeTools();
        var runner = new CommandRunner(store, updates, NullLogger<CommandRunner>.Instance, tools);
        var worker = new AgentWorker(store, new UpdatesAndCommandsTests.Collector(), NullLogger<AgentWorker>.Instance,
            c => new ServerClient(c.ServerUrl!, c.Fingerprint!, _factory.Server.CreateHandler()), null, runner,
            new UpdatesAndCommandsTests.FakeSystem());
        await worker.RunOnceAsync(CancellationToken.None);
        return new Agent(worker, store, updates, tools, store.ReadState().DeviceId!.Value);
    }

    /// <summary>Check in, run what arrived (tools run straight away), and check in again to report.</summary>
    private static async Task CycleAsync(AgentWorker worker)
    {
        await worker.RunOnceAsync(CancellationToken.None);
        await worker.Runner.RunPendingAsync(CancellationToken.None);
        await Task.Delay(100);   // tool commands run on their own task
        await worker.RunOnceAsync(CancellationToken.None);
    }

    private async Task<CommandInfo> CommandAsync(Guid id) =>
        (await _admin.GetFromJsonAsync<CommandInfo>($"/api/admin/commands/{id}"))!;

    [Fact]
    public async Task Catalog_apps_install_and_uninstall_on_chosen_pcs()
    {
        var agent = await EnrolledAgentAsync();
        Assert.Equal(HttpStatusCode.OK, (await _admin.PostAsJsonAsync("/api/admin/catalog", new { id = "VideoLAN.VLC", name = "VLC media player" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.PostAsJsonAsync("/api/admin/catalog", new { id = "videolan.vlc" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync("/api/admin/catalog", new { id = "VLC --override \"/S\"" })).StatusCode);

        var job = await _admin.PostAsJsonAsync("/api/admin/catalog/jobs", new { appIds = new[] { "VideoLAN.VLC" }, deviceIds = new[] { agent.DeviceId } });
        Assert.Equal(1, (await job.Content.ReadFromJsonAsync<Dictionary<string, int>>())!["devices"]);
        await CycleAsync(agent.Worker);
        Assert.Equal(["VideoLAN.VLC"], agent.Updates.InstalledPackages);
        Assert.Contains(agent.Store.ReadState().Notifications, n => n.Title == "Apps installed" && n.Message.StartsWith("VLC media player", StringComparison.Ordinal));

        await _admin.PostAsJsonAsync("/api/admin/catalog/jobs", new { appIds = new[] { "VideoLAN.VLC" }, uninstall = true });
        await CycleAsync(agent.Worker);
        Assert.Equal(["VideoLAN.VLC"], agent.Updates.RemovedPackages);
    }

    [Fact]
    public async Task All_apps_shows_each_app_on_each_pc_and_retries_the_ones_that_failed()
    {
        var agent = await EnrolledAgentAsync();
        foreach (var (id, name) in new[] { ("VideoLAN.VLC", "VLC media player"), ("Valve.Steam", "Steam"), ("Google.Chrome", "Google Chrome"), ("Zoom.Zoom", "Zoom Workplace") })
            await _admin.PostAsJsonAsync("/api/admin/catalog", new { id, name, selfService = id == "Zoom.Zoom" });
        agent.Updates.Failing.Add("Valve.Steam");
        await _admin.PostAsJsonAsync("/api/admin/catalog/jobs", new { appIds = new[] { "VideoLAN.VLC", "Valve.Steam" }, deviceIds = new[] { agent.DeviceId } });

        // Sent but not picked up yet: pending.
        var waiting = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/apps/catalog/VideoLAN.VLC");
        Assert.Equal("pending", Assert.Single(waiting.GetProperty("devices").EnumerateArray()).GetProperty("status").GetString());

        await CycleAsync(agent.Worker);
        var apps = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/apps")).GetProperty("apps").EnumerateArray()
            .ToDictionary(a => a.GetProperty("name").GetString()!);
        Assert.Equal(["Google Chrome", "Steam", "VLC media player", "Zoom Workplace"], apps.Keys.Order(StringComparer.Ordinal));
        Assert.All(apps.Values, a => Assert.Equal("latest", a.GetProperty("keepsCurrent").GetString()));
        int Count(string app, string what) => apps[app].GetProperty("counts").GetProperty(what).GetInt32();
        Assert.Equal(1, Count("VLC media player", "installed"));
        Assert.Equal(1, Count("Steam", "failed"));                  // one failure doesn't fail the other app in the same job
        Assert.Equal(1, Count("Google Chrome", "installed"));       // never sent, but it's in the PC's installed programs
        Assert.Equal(0, Count("Zoom Workplace", "installed"));
        Assert.Equal("Every PC", Assert.Single(apps["Zoom Workplace"].GetProperty("available").EnumerateArray()).GetProperty("name").GetString());

        var steam = Assert.Single((await _admin.GetFromJsonAsync<JsonElement>("/api/admin/apps/catalog/Valve.Steam")).GetProperty("devices").EnumerateArray());
        Assert.Equal("failed", steam.GetProperty("status").GetString());
        Assert.Equal("Another installation is in progress (1618).", steam.GetProperty("detail").GetString());
        var chrome = Assert.Single((await _admin.GetFromJsonAsync<JsonElement>("/api/admin/apps/catalog/Google.Chrome")).GetProperty("devices").EnumerateArray());
        Assert.Equal("131.0", chrome.GetProperty("version").GetString());

        // Retry: only where it failed. A technician may do it.
        agent.Updates.Failing.Clear();
        using var tech = _factory.CreateAdminClient(Roles.Technician);
        var retry = await tech.PostAsJsonAsync("/api/admin/apps/catalog/Valve.Steam/retry", new { });
        Assert.Equal(1, (await retry.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("devices").GetInt32());
        Assert.Equal(0, (await (await _admin.PostAsJsonAsync("/api/admin/apps/catalog/VideoLAN.VLC/retry", new { })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("devices").GetInt32());
        await CycleAsync(agent.Worker);
        steam = Assert.Single((await _admin.GetFromJsonAsync<JsonElement>("/api/admin/apps/catalog/Valve.Steam")).GetProperty("devices").EnumerateArray());
        Assert.Equal("installed", steam.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.GetAsync("/api/admin/apps/catalog/Nope.Nope")).StatusCode);
    }

    [Fact]
    public async Task Self_service_apps_reach_the_tray_and_install_when_asked()
    {
        var agent = await EnrolledAgentAsync();
        await _admin.PostAsJsonAsync("/api/admin/catalog", new { id = "Mozilla.Firefox", name = "Mozilla Firefox", selfService = true });
        await _admin.PostAsJsonAsync("/api/admin/catalog", new { id = "Valve.Steam", name = "Steam", selfService = false });
        await agent.Worker.RunOnceAsync(CancellationToken.None);

        var state = agent.Store.ReadState();
        Assert.Equal(["Mozilla.Firefox"], state.SelfService.Select(a => a.Id));   // only self-service apps are offered

#pragma warning disable CA1416 // request handling isn't Windows-only
        var tray = new TrayPipeServer(agent.Store, new UpdatesAndCommandsTests.FakeSystem(), NullLogger<TrayPipeServer>.Instance, agent.Worker.Runner);
        var steam = tray.Handle(new TrayRequest(TrayActions.InstallApp, AppId: "Valve.Steam"), @"HOME\kid");
        var firefox = tray.Handle(new TrayRequest(TrayActions.InstallApp, AppId: "Mozilla.Firefox"), @"HOME\kid");
        var again = tray.Handle(new TrayRequest(TrayActions.InstallApp, AppId: "Mozilla.Firefox"), @"HOME\kid");
#pragma warning restore CA1416
        Assert.False(steam.Ok);
        Assert.True(firefox.Ok);
        Assert.False(again.Ok);                                                  // already on its way

        await CycleAsync(agent.Worker);
        Assert.Equal(["Mozilla.Firefox"], agent.Updates.InstalledPackages);
        var audit = await _admin.GetStringAsync("/api/admin/audit");
        Assert.Contains(@"self-service (HOME\\kid)", audit, StringComparison.Ordinal);
        Assert.Contains("selfservice.install", audit, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Server_refuses_self_service_for_apps_that_arent_offered()
    {
        var agent = await EnrolledAgentAsync();
        await _admin.PostAsJsonAsync("/api/admin/catalog", new { id = "Valve.Steam", name = "Steam", selfService = false });
        // A tampered agent claims Steam is self-service and asks for it.
        agent.Store.Update(s => s.SelfServiceRequests.Add(new SelfServiceRequest(Guid.NewGuid(), "Valve.Steam", "HOME\\kid", DateTimeOffset.UtcNow)));
        await CycleAsync(agent.Worker);

        Assert.Empty(agent.Updates.InstalledPackages);
        Assert.Contains("selfservice.refused", await _admin.GetStringAsync("/api/admin/audit"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Scripts_run_return_their_output_and_are_audited_by_hash()
    {
        var agent = await EnrolledAgentAsync();
        var saved = await _admin.PostAsJsonAsync("/api/admin/scripts", new { name = "Who am I", body = "hostname", timeoutSeconds = 60 });
        var scriptId = (await saved.Content.ReadFromJsonAsync<Dictionary<string, long>>())!["id"];

        var run = await _admin.PostAsJsonAsync("/api/admin/scripts/run", new { scriptId, deviceIds = new[] { agent.DeviceId } });
        var job = (await run.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("jobs")[0];
        await CycleAsync(agent.Worker);

        Assert.Equal(["hostname"], agent.Tools.Ran);
        var command = await CommandAsync(job.GetProperty("commandId").GetGuid());
        Assert.Equal(("done", "Hello from DESKTOP-TEST"), (command.Status, command.Output?.TrimEnd()));
        Assert.Contains($"sha256 {Store.ScriptHash("hostname")}", await _admin.GetStringAsync("/api/admin/audit"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pc_installed_with_ALLOWSCRIPTS_0_refuses_scripts_and_tools()
    {
        var agent = await EnrolledAgentAsync(allowScripts: false);
        var run = await _admin.PostAsJsonAsync("/api/admin/scripts/run", new { body = "Remove-Item C:\\ -Recurse", deviceIds = new[] { agent.DeviceId } });
        var job = (await run.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("jobs")[0];
        Assert.True(job.GetProperty("blocked").GetBoolean());                    // the console already knows
        await CycleAsync(agent.Worker);

        Assert.Empty(agent.Tools.Ran);
        var command = await CommandAsync(job.GetProperty("commandId").GetGuid());
        Assert.Equal("failed", command.Status);
        Assert.Contains("ALLOWSCRIPTS=0", command.Result, StringComparison.Ordinal);

        var tool = await _admin.PostAsJsonAsync($"/api/admin/devices/{agent.DeviceId}/tools", new { kind = "system.kill", pid = 4242, name = "chrome" });
        await CycleAsync(agent.Worker);
        Assert.Empty(agent.Tools.Stopped);
        Assert.Equal("failed", (await CommandAsync((await tool.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("commandId").GetGuid())).Status);
    }

    [Fact]
    public void Installer_can_lock_scripts_without_touching_the_rest()
    {
        var store = new AgentStore(_agentDir);
        store.SaveConfig(new AgentConfig { ServerUrl = "https://devicehaven.test:8443", Fingerprint = FakeFingerprint });
        Assert.Equal(0, Setup.Configure(["--allow-scripts", "0"], store));
        Assert.False(store.LoadConfig().ScriptsAllowed);
        Assert.Equal("https://devicehaven.test:8443", store.LoadConfig().ServerUrl);

        // An upgrade that passes the server details but leaves ALLOWSCRIPTS empty keeps the lock.
        Assert.Equal(0, Setup.Configure(["--server", "https://devicehaven.test:8443", "--fingerprint", FakeFingerprint, "--code", "", "--allow-scripts", ""], store));
        Assert.False(store.LoadConfig().ScriptsAllowed);
    }

    [Fact]
    public async Task Remote_tools_list_processes_services_and_events_and_stop_things()
    {
        var agent = await EnrolledAgentAsync();
        async Task<CommandInfo> ToolAsync(object body)
        {
            var response = await _admin.PostAsJsonAsync($"/api/admin/devices/{agent.DeviceId}/tools", body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var id = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("commandId").GetGuid();
            await CycleAsync(agent.Worker);
            var command = await CommandAsync(id);
            // On a busy computer the tool's own task can take longer than one cycle.
            for (var i = 0; i < 50 && command.Status is not ("done" or "failed"); i++)
            {
                await CycleAsync(agent.Worker);
                command = await CommandAsync(id);
            }
            return command;
        }

        var processes = await ToolAsync(new { kind = "system.processes" });
        Assert.Contains("\"name\":\"chrome\"", processes.Output, StringComparison.Ordinal);
        var stop = await ToolAsync(new { kind = "system.kill", pid = 4242, name = "chrome" });
        Assert.Equal(("done", "Stopped chrome (4242)"), (stop.Status, stop.Result));
        var services = await ToolAsync(new { kind = "system.services" });
        Assert.Contains("Print Spooler", services.Output, StringComparison.Ordinal);
        var events = await ToolAsync(new { kind = "system.events", log = "System", hours = 48 });
        Assert.Contains("bad block", events.Output, StringComparison.Ordinal);
        var badLog = await ToolAsync(new { kind = "system.events", log = "Security" });
        Assert.Equal("failed", badLog.Status);                                    // not on the agent's list

        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync($"/api/admin/devices/{agent.DeviceId}/tools", new { kind = "script.run" })).StatusCode);
        using var viewer = _factory.CreateAdminClient(Roles.Viewer);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync($"/api/admin/devices/{agent.DeviceId}/tools", new { kind = "system.processes" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/admin/scripts/run", new { body = "whoami" })).StatusCode);
    }

    [Fact]
    public async Task Live_connection_wakes_the_pc_when_a_job_is_queued()
    {
        var agent = await EnrolledAgentAsync();
        var token = agent.Store.LoadToken()!;
        var ws = _factory.Server.CreateWebSocketClient();
        ws.ConfigureRequest = r => r.Headers.Authorization = $"Bearer {token}";
        using var socket = await ws.ConnectAsync(new Uri("wss://localhost/api/agent/live"), CancellationToken.None);

        var hub = _factory.Services.GetRequiredService<LiveHub>();
        for (var i = 0; i < 50 && !hub.IsConnected(agent.DeviceId); i++) await Task.Delay(20);
        Assert.True(hub.IsConnected(agent.DeviceId));

        await _admin.PostAsJsonAsync($"/api/admin/devices/{agent.DeviceId}/commands", new { kind = CommandKinds.Notify, message = "Hi" });
        var buffer = new byte[16];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var received = await socket.ReceiveAsync(buffer, timeout.Token);
        Assert.Equal("wake", Encoding.ASCII.GetString(buffer, 0, received.Count));

        // No token, no connection.
        var anonymous = _factory.Server.CreateWebSocketClient();
        await Assert.ThrowsAnyAsync<Exception>(() => anonymous.ConnectAsync(new Uri("wss://localhost/api/agent/live"), CancellationToken.None));

        // Switching live connections off closes them.
        var settings = await _admin.GetFromJsonAsync<AgentSettings>("/api/admin/settings/agent");
        Assert.True(settings!.LiveConnection);
        await _admin.PutAsJsonAsync("/api/admin/settings/agent", settings with { LiveConnection = false });
        using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var closed = await socket.ReceiveAsync(buffer, closeTimeout.Token);
        Assert.Equal(WebSocketMessageType.Close, closed.MessageType);
    }
}
