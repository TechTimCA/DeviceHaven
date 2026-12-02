using System.Net;
using System.Net.Http.Json;
using DeviceHaven.Agent;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeviceHaven.Server.Tests;

/// <summary>Lost mode and resetting a PC, end to end with a stand-in for the Windows parts (never a real reset).</summary>
public sealed class LostTests : IDisposable
{
    private const string FakeFingerprint = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;
    private readonly string _agentDir = Path.Combine(Path.GetTempPath(), "devicehaven-agent-tests", Guid.NewGuid().ToString("N"));

    public LostTests() => _admin = _factory.CreateAdminClient();

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
        try { Directory.Delete(_agentDir, recursive: true); } catch (IOException) { }
    }

    private sealed class FakeLost : ILostDevice
    {
        public string? Message { get; private set; }
        public bool BitLocker { get; private set; }
        public int Wipes { get; private set; }
        public void Enter(string message) => Message = message;
        public void Leave() => Message = null;
        public (bool Ok, string Result) BitLockerLock() { BitLocker = true; return (true, "Locked with BitLocker"); }
        public (bool Ok, string Result) StartWipe() { Wipes++; return (true, "Resetting"); }
    }

    private async Task<(AgentWorker Worker, FakeLost Lost, Guid DeviceId)> EnrolAsync(bool? allowScripts = null)
    {
        var code = await _factory.CreateCodeAsync();
        var store = new AgentStore(_agentDir);
        store.SaveConfig(new AgentConfig { ServerUrl = "https://devicehaven.test:8443", Fingerprint = FakeFingerprint, EnrollmentCode = code, AllowScripts = allowScripts });
        var lost = new FakeLost();
        var runner = new CommandRunner(store, new UpdatesAndCommandsTests.FakeUpdates(), NullLogger<CommandRunner>.Instance, tools: new ToolsAndCatalogTests.FakeTools(), lost: lost);
        var worker = new AgentWorker(store, new UpdatesAndCommandsTests.Collector(), NullLogger<AgentWorker>.Instance,
            c => new ServerClient(c.ServerUrl!, c.Fingerprint!, _factory.Server.CreateHandler()), null, runner, new UpdatesAndCommandsTests.FakeSystem());
        await worker.RunOnceAsync(CancellationToken.None);
        return (worker, lost, store.ReadState().DeviceId!.Value);
    }

    /// <summary>Check in, run what arrived (lost mode and resets run straight away, in the background), report back.</summary>
    private static async Task CycleAsync(AgentWorker worker)
    {
        await worker.RunOnceAsync(CancellationToken.None);
        await worker.Runner.RunPendingAsync(CancellationToken.None);
        await Task.Delay(300);
        await worker.RunOnceAsync(CancellationToken.None);
    }

    private Store Store => _factory.Services.GetRequiredService<Store>();

    [Fact]
    public async Task Lost_mode_goes_on_and_off_and_waits_for_a_pc_that_is_away()
    {
        var (worker, lost, id) = await EnrolAsync();
        var on = await _admin.PostAsJsonAsync($"/api/admin/devices/{id}/lost", new { message = "Reported lost. Please call 403-555-0100." });
        Assert.Equal(HttpStatusCode.NoContent, on.StatusCode);
        Assert.NotNull(Store.GetDevice(id)!.Device.LostAt);

        _factory.Time.Advance(TimeSpan.FromDays(20));   // turned off for weeks, then back online
        await CycleAsync(worker);
        Assert.Equal("Reported lost. Please call 403-555-0100.", lost.Message);
        Assert.False(lost.BitLocker);
        Assert.Contains(Store.ListCommands(id), c => c.Kind == CommandKinds.LostOn && c.Status == "done");

        Assert.Equal(HttpStatusCode.NoContent, (await _admin.DeleteAsync($"/api/admin/devices/{id}/lost")).StatusCode);
        await CycleAsync(worker);
        Assert.Null(lost.Message);
        Assert.Null(Store.GetDevice(id)!.Device.LostAt);
        var audit = await _admin.GetStringAsync("/api/admin/audit");
        Assert.Contains("device.lost_on", audit, StringComparison.Ordinal);
        Assert.Contains("device.lost_off", audit, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BitLocker_lock_needs_a_recovery_key_on_the_server()
    {
        var (_, _, id) = await EnrolAsync();
        var response = await _admin.PostAsJsonAsync($"/api/admin/devices/{id}/lost", new { message = "Lost", bitLockerLock = true });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("recovery key", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Null(Store.GetDevice(id)!.Device.LostAt);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync($"/api/admin/devices/{id}/lost", new { message = "" })).StatusCode);
    }

    [Fact]
    public async Task A_reset_needs_the_pc_name_typed_and_only_goes_once()
    {
        var (worker, lost, id) = await EnrolAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync($"/api/admin/devices/{id}/wipe", new { confirm = "yes" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _factory.CreateAdminClient("viewer").PostAsJsonAsync($"/api/admin/devices/{id}/wipe", new { confirm = "OFFICE-PC-01" })).StatusCode);
        var hostname = Store.GetDevice(id)!.Device.Hostname;
        var first = await _admin.PostAsJsonAsync($"/api/admin/devices/{id}/wipe", new { confirm = hostname.ToLowerInvariant() });
        Assert.True(first.StatusCode == HttpStatusCode.NoContent, await first.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.PostAsJsonAsync($"/api/admin/devices/{id}/wipe", new { confirm = hostname })).StatusCode);

        await CycleAsync(worker);
        Assert.Equal(1, lost.Wipes);
        Assert.NotNull(Store.GetDevice(id)!.Device.WipeRequestedAt);
        Assert.Contains("device.wipe_requested", await _admin.GetStringAsync("/api/admin/audit"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pc_installed_without_remote_scripts_refuses_to_reset()
    {
        var (worker, lost, id) = await EnrolAsync(allowScripts: false);
        await CycleAsync(worker);   // reports that scripts are off
        var hostname = Store.GetDevice(id)!.Device.Hostname;
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.PostAsJsonAsync($"/api/admin/devices/{id}/wipe", new { confirm = hostname })).StatusCode);

        // Even if the server were fooled, the PC itself says no.
        Store.CreateCommand(id, CommandKinds.Wipe, null, "tests");
        await CycleAsync(worker);
        Assert.Equal(0, lost.Wipes);
        Assert.Contains(Store.ListCommands(id), c => c.Kind == CommandKinds.Wipe && c.Status == "failed");
    }
}
