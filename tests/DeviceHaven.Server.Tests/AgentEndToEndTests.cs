using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using DeviceHaven.Agent;
using DeviceHaven.Agent.Inventory;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeviceHaven.Server.Tests;

/// <summary>Runs the real agent loop against the real server, in memory.</summary>
public sealed class AgentEndToEndTests : IDisposable
{
    private readonly TestServerFactory _factory = new();
    private readonly string _agentDir = Path.Combine(Path.GetTempPath(), "devicehaven-agent-tests", Guid.NewGuid().ToString("N"));
    private const string FakeFingerprint = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    public void Dispose()
    {
        _factory.Dispose();
        try { Directory.Delete(_agentDir, recursive: true); } catch (IOException) { }
    }

    private sealed class FixedCollector(InventorySnapshot snapshot) : IInventoryCollector
    {
        public int Calls { get; private set; }
        public InventorySnapshot Current { get; set; } = snapshot;
        public InventorySnapshot Collect() { Calls++; return Current; }
    }

    private (AgentWorker Worker, AgentStore Store, FixedCollector Collector) CreateAgent(string code)
    {
        var store = new AgentStore(_agentDir);
        store.SaveConfig(new AgentConfig { ServerUrl = "https://devicehaven.test:8443", Fingerprint = FakeFingerprint, EnrollmentCode = code });
        var collector = new FixedCollector(ServerSecurityTests.SampleInventory());
        var worker = new AgentWorker(store, collector, NullLogger<AgentWorker>.Instance,
            config => new ServerClient(config.ServerUrl!, config.Fingerprint!, _factory.Server.CreateHandler()));
        return (worker, store, collector);
    }

    [Fact]
    public async Task Agent_enrols_reports_inventory_and_forgets_the_code()
    {
        var code = await _factory.CreateCodeAsync();
        var (worker, store, _) = CreateAgent(code);

        var wait = await worker.RunOnceAsync(CancellationToken.None);

        var state = store.LoadState();
        Assert.NotNull(state.DeviceId);
        Assert.NotNull(store.LoadToken());
        Assert.Null(store.LoadConfig().EnrollmentCode);
        Assert.InRange(wait.TotalSeconds, AgentSettings.MinCheckInSeconds, AgentSettings.MaxCheckInSeconds);

        var device = _factory.Services.GetRequiredService<Store>().GetDevice(state.DeviceId!.Value);
        Assert.Equal("OptiPlex 7020", device!.Inventory!.Model);
    }

    [Fact]
    public async Task Unchanged_inventory_is_not_sent_again()
    {
        var code = await _factory.CreateCodeAsync();
        var (worker, store, collector) = CreateAgent(code);
        await worker.RunOnceAsync(CancellationToken.None);
        var firstReport = _factory.Services.GetRequiredService<Store>().GetDevice(store.LoadState().DeviceId!.Value)!.InventoryAt;

        // Not due yet: the agent checks in without collecting or sending inventory.
        var callsBefore = collector.Calls;
        _factory.Time.Advance(TimeSpan.FromMinutes(5));
        await worker.RunOnceAsync(CancellationToken.None);

        Assert.Equal(callsBefore, collector.Calls);
        var after = _factory.Services.GetRequiredService<Store>().GetDevice(store.LoadState().DeviceId!.Value)!;
        Assert.Equal(firstReport, after.InventoryAt);
        Assert.True(after.Device.LastSeen > firstReport);
    }

    [Fact]
    public async Task Agent_settings_follow_the_server()
    {
        var code = await _factory.CreateCodeAsync();
        _factory.Services.GetRequiredService<Store>().SaveAgentSettings(AgentSettings.Default with { CheckInSeconds = 3600, JitterPercent = 0 });
        var (worker, store, _) = CreateAgent(code);

        var wait = await worker.RunOnceAsync(CancellationToken.None);

        Assert.Equal(3600, store.LoadState().Settings!.CheckInSeconds);
        Assert.Equal(3600, wait.TotalSeconds, precision: 0);
    }

    [Fact]
    public void Agent_refuses_a_server_with_the_wrong_certificate()
    {
        using var key = ECDsa.Create();
        var request = new CertificateRequest("CN=imposter", key, HashAlgorithmName.SHA256);
        using var imposter = request.CreateSelfSigned(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));
        using var real = new CertificateRequest("CN=real", ECDsa.Create(), HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));

        var pinned = Fingerprint.Of(real);
        Assert.True(Fingerprint.Matches(real, pinned));
        Assert.True(Fingerprint.Matches(real, Fingerprint.Display(pinned).ToLowerInvariant()));
        Assert.False(Fingerprint.Matches(imposter, pinned));
        Assert.False(Fingerprint.Matches(null, pinned));
        Assert.False(Fingerprint.Matches(real, "too-short"));
    }

    [Fact]
    public void Check_in_timing_spreads_out_but_stays_in_bounds()
    {
        var settings = AgentSettings.Default with { CheckInSeconds = 300, JitterPercent = 20 };
        var random = new Random(42);
        var waits = Enumerable.Range(0, 500).Select(_ => settings.NextCheckInDelay(random).TotalSeconds).ToList();

        Assert.All(waits, w => Assert.InRange(w, 240, 360));
        Assert.True(waits.Max() - waits.Min() > 60, "jitter should spread check-ins out");
    }

    private sealed class FakeInstallerSettings(PendingConfig? pending) : IPendingConfigSource
    {
        public PendingConfig? Pending { get; private set; } = pending;
        public bool Configured { get; private set; }
        public PendingConfig? Read() => Pending;
        public void Clear() => Pending = null;
        public void MarkConfigured() => Configured = true;
    }

    [Fact]
    public async Task Agent_enrols_from_settings_left_by_the_installer_and_deletes_them()
    {
        var code = await _factory.CreateCodeAsync();
        var store = new AgentStore(_agentDir);
        var installer = new FakeInstallerSettings(new PendingConfig("https://devicehaven.test:8443", Fingerprint.Display(FakeFingerprint).ToLowerInvariant(), code));
        var worker = new AgentWorker(store, new FixedCollector(ServerSecurityTests.SampleInventory()), NullLogger<AgentWorker>.Instance,
            config => new ServerClient(config.ServerUrl!, config.Fingerprint!, _factory.Server.CreateHandler()), installer);

        await worker.RunOnceAsync(CancellationToken.None);

        Assert.Null(installer.Pending);                      // registry key removed
        Assert.True(installer.Configured);                   // upgrades won't ask again
        Assert.NotNull(store.LoadState().DeviceId);          // enrolled
        Assert.Null(store.LoadConfig().EnrollmentCode);      // code not kept
        Assert.Equal(FakeFingerprint, store.LoadConfig().Fingerprint);
    }

    [Fact]
    public async Task An_upgraded_agent_puts_back_the_mark_the_upgrade_removed()
    {
        // Enrolled earlier; an upgrade then ran the old version's uninstall step, which removed the mark.
        var code = await _factory.CreateCodeAsync();
        var (first, store, _) = CreateAgent(code);
        await first.RunOnceAsync(CancellationToken.None);
        var installer = new FakeInstallerSettings(null);
        var upgraded = new AgentWorker(store, new FixedCollector(ServerSecurityTests.SampleInventory()), NullLogger<AgentWorker>.Instance,
            config => new ServerClient(config.ServerUrl!, config.Fingerprint!, _factory.Server.CreateHandler()), installer);

        await upgraded.RunOnceAsync(CancellationToken.None);

        Assert.True(installer.Configured);                   // the next upgrade won't ask for the server
    }

    [Fact]
    public async Task Installing_with_a_code_for_another_server_moves_the_PC_there()
    {
        // Enrolled with an old server (as on a PC that once ran a test server of its own)...
        var store = new AgentStore(_agentDir);
        store.SaveConfig(new AgentConfig { ServerUrl = "https://old-pc:8443", Fingerprint = new string('B', 64) });
        store.SaveToken("old-token");
        store.Update(s => { s.DeviceId = Guid.NewGuid(); s.ActiveServerUrl = "https://old-pc:8443"; });

        // ...then installed again with this server's address, fingerprint and a code.
        var code = await _factory.CreateCodeAsync();
        var installer = new FakeInstallerSettings(new PendingConfig("https://devicehaven.test:8443", FakeFingerprint, code));
        var worker = new AgentWorker(store, new FixedCollector(ServerSecurityTests.SampleInventory()), NullLogger<AgentWorker>.Instance,
            config => new ServerClient(config.ServerUrl!, config.Fingerprint!, _factory.Server.CreateHandler()), installer);
        await worker.RunOnceAsync(CancellationToken.None);

        Assert.NotEqual("old-token", store.LoadToken());
        Assert.Equal("https://devicehaven.test:8443", store.LoadConfig().ServerUrl);
        using var admin = _factory.CreateAdminClient();
        var devices = await admin.GetStringAsync("/api/admin/devices");
        Assert.Contains(store.LoadState().DeviceId!.Value.ToString(), devices);
    }

    [Fact]
    public async Task Reinstalling_for_the_same_server_keeps_the_enrolment()
    {
        var code = await _factory.CreateCodeAsync();
        var (worker, store, _) = CreateAgent(code);
        await worker.RunOnceAsync(CancellationToken.None);
        var id = store.LoadState().DeviceId;

        var again = await _factory.CreateCodeAsync();
        var installer = new FakeInstallerSettings(new PendingConfig("https://devicehaven.test:8443", FakeFingerprint, again));
        var worker2 = new AgentWorker(store, new FixedCollector(ServerSecurityTests.SampleInventory()), NullLogger<AgentWorker>.Instance,
            config => new ServerClient(config.ServerUrl!, config.Fingerprint!, _factory.Server.CreateHandler()), installer);
        await worker2.RunOnceAsync(CancellationToken.None);
        Assert.Equal(id, store.LoadState().DeviceId);
    }

    [Fact]
    public void Installer_settings_are_validated()
    {
        var store = new AgentStore(_agentDir);
        Assert.NotNull(InstallerSettings.Apply(new PendingConfig("http://plain:8443", FakeFingerprint, "X"), store));
        Assert.NotNull(InstallerSettings.Apply(new PendingConfig("https://ok:8443", "12:34", "X"), store));
        Assert.NotNull(InstallerSettings.Apply(new PendingConfig(null, FakeFingerprint, "X"), store));
        Assert.Null(InstallerSettings.Apply(new PendingConfig("https://ok:8443", FakeFingerprint, null), store));
        Assert.Null(store.LoadConfig().EnrollmentCode);
    }

    [Fact]
    public async Task An_upgraded_agent_sends_fresh_inventory_straight_away()
    {
        var code = await _factory.CreateCodeAsync();
        var (worker, store, collector) = CreateAgent(code);
        await worker.RunOnceAsync(CancellationToken.None);
        var id = store.LoadState().DeviceId!.Value;

        // Pretend the last inventory came from an older agent that didn't report networks.
        store.Update(s => s.LastInventoryAgentVersion = "0.1.8");
        var calls = collector.Calls;
        _factory.Time.Advance(TimeSpan.FromMinutes(2));
        await worker.RunOnceAsync(CancellationToken.None);

        Assert.True(collector.Calls > calls, "a new agent version should collect inventory without waiting an hour");
        Assert.Equal(AgentInfo.Version, store.LoadState().LastInventoryAgentVersion);
        Assert.Equal("192.168.10.25", _factory.Services.GetRequiredService<Store>().GetDevice(id)!.Device.PrimaryIp);
    }

    [Fact]
    public void Notifications_switched_off_in_the_console_are_not_shown()
    {
        var state = new AgentStateData { Settings = AgentSettings.Default with { NotifyHealth = false, NotifyMessages = false } };
        state.Notify(NotificationKinds.Health, "Disk almost full", "x");
        state.Notify(NotificationKinds.Message, "Hello", "x");
        state.Notify(NotificationKinds.UpdatesInstalled, "Apps updated", "x");
        Assert.Equal(["Apps updated"], state.Notifications.Select(n => n.Title));
    }

    [Fact]
    public void Health_problems_are_shown_once_a_day_and_forgotten_when_fixed()
    {
        var full = ServerSecurityTests.SampleInventory() with
        {
            Disks = [new DiskInfo(@"C:\", 256_000_000_000, 4_000_000_000, false)],
            DefenderRealTimeOn = false,
        };
        var state = new AgentStateData();
        var now = DateTimeOffset.UtcNow;

        HealthChecks.NotifyProblems(full, state, now);
        Assert.Equal(3, state.Notifications.Count);              // disk, Defender, BitLocker

        HealthChecks.NotifyProblems(full, state, now.AddHours(2));
        Assert.Equal(3, state.Notifications.Count);              // not repeated within a day

        var fixedDisk = full with { Disks = [new DiskInfo(@"C:\", 256_000_000_000, 120_000_000_000, false)] };
        HealthChecks.NotifyProblems(fixedDisk, state, now.AddHours(3));
        Assert.DoesNotContain(state.HealthNotifiedAt.Keys, k => k.StartsWith("disk:", StringComparison.Ordinal));

        HealthChecks.NotifyProblems(full, state, now.AddHours(4));
        Assert.Equal(4, state.Notifications.Count);              // disk filled up again: shown again
    }

    [Fact]
    public void Notification_settings_survive_a_round_trip_and_default_to_on()
    {
        var json = """{"checkInSeconds":60,"inventoryMinutes":60,"jitterPercent":10,"liveConnection":false,"showTrayIcon":true}""";
        var old = System.Text.Json.JsonSerializer.Deserialize(json, ProtocolJson.Default.AgentSettings)!;
        Assert.True(old.NotifyUpdates && old.NotifyRestart && old.NotifyHealth && old.NotifyMessages);
    }

    [Fact]
    public void Setup_rejects_bad_install_arguments()
    {
        var store = new AgentStore(_agentDir);
        Assert.Equal(2, Setup.Configure(["--server", "http://insecure:8443", "--fingerprint", FakeFingerprint], store));
        Assert.Equal(2, Setup.Configure(["--server", "https://ok:8443", "--fingerprint", "1234"], store));
        Assert.Equal(0, Setup.Configure(["--server", "https://ok:8443/extra/path", "--fingerprint", FakeFingerprint, "--code", "AAAA-BBBB-CCCC-DDDD"], store));
        Assert.Equal("https://ok:8443", store.LoadConfig().ServerUrl);
    }
}
