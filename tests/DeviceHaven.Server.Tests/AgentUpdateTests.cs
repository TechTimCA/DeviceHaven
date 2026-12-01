using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using DeviceHaven.Agent;
using DeviceHaven.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeviceHaven.Server.Tests;

/// <summary>Agents updating themselves from the installer the server carries.</summary>
public sealed class AgentUpdateTests : IDisposable
{
    private const string FakeFingerprint = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;
    private readonly string _agentDir = Path.Combine(Path.GetTempPath(), "devicehaven-agent-tests", Guid.NewGuid().ToString("N"));
    private readonly byte[] _package = RandomNumberGenerator.GetBytes(200_000);

    public AgentUpdateTests()
    {
        Directory.CreateDirectory(_factory.AgentPackageFolder);
        File.WriteAllBytes(Path.Combine(_factory.AgentPackageFolder, "DeviceHaven-Agent.msi"), _package);
        File.WriteAllText(Path.Combine(_factory.AgentPackageFolder, "version.txt"), "9.9.9\n");
        _admin = _factory.CreateAdminClient();
    }

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
        try { Directory.Delete(_agentDir, recursive: true); } catch (IOException) { }
    }

    private sealed class FakeInstaller : IAgentInstaller
    {
        public List<string> Started { get; } = [];
        public void Start(string msiPath, string logPath) => Started.Add(msiPath);
    }

    private sealed record Agent(AgentWorker Worker, AgentStore Store, FakeInstaller Installer, Guid DeviceId);

    /// <summary>Enrols with updates on manual, so nothing starts until a test says so.</summary>
    private async Task<Agent> EnrolledAgentAsync()
    {
        await _admin.PutAsJsonAsync("/api/admin/agent-updates", new { mode = "manual" });
        var code = await _factory.CreateCodeAsync();
        var store = new AgentStore(_agentDir);
        store.SaveConfig(new AgentConfig { ServerUrl = "https://devicehaven.test:8443", Fingerprint = FakeFingerprint, EnrollmentCode = code });
        var installer = new FakeInstaller();
        var worker = new AgentWorker(store, new UpdatesAndCommandsTests.Collector(), NullLogger<AgentWorker>.Instance,
            c => new ServerClient(c.ServerUrl!, c.Fingerprint!, _factory.Server.CreateHandler()), null, null,
            new UpdatesAndCommandsTests.FakeSystem(), new SelfUpdater(store, installer, NullLogger.Instance));
        await worker.RunOnceAsync(CancellationToken.None);
        return new Agent(worker, store, installer, store.ReadState().DeviceId!.Value);
    }

    [Fact]
    public async Task Pcs_update_themselves_from_the_server_and_check_the_package()
    {
        var agent = await EnrolledAgentAsync();
        await _admin.PutAsJsonAsync("/api/admin/agent-updates", new { mode = "auto" });
        await agent.Worker.RunOnceAsync(CancellationToken.None);
        Assert.True(await agent.Worker.LastSelfUpdate!);

        var installed = Assert.Single(agent.Installer.Started);
        Assert.Equal(_package, await File.ReadAllBytesAsync(installed));            // exactly what the server carries
        Assert.True(agent.Store.ReadState().AgentUpdating);                        // the tray closes itself
#pragma warning disable CA1416
        var tray = new TrayPipeServer(agent.Store, new UpdatesAndCommandsTests.FakeSystem(), NullLogger<TrayPipeServer>.Instance);
        Assert.True(tray.Handle(new TrayRequest(TrayActions.Status)).Status!.Updating);
#pragma warning restore CA1416

        var status = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/agent-updates");
        Assert.Equal(("auto", "9.9.9", 1), (status.GetProperty("mode").GetString(), status.GetProperty("available").GetProperty("version").GetString(), status.GetProperty("outdated").GetInt32()));
    }

    [Fact]
    public async Task Manual_mode_waits_for_update_now()
    {
        var agent = await EnrolledAgentAsync();
        await agent.Worker.RunOnceAsync(CancellationToken.None);
        Assert.Null(agent.Worker.LastSelfUpdate);

        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PostAsync($"/api/admin/devices/{agent.DeviceId}/update-agent", null)).StatusCode);
        await agent.Worker.RunOnceAsync(CancellationToken.None);
        Assert.True(await agent.Worker.LastSelfUpdate!);
        Assert.Single(agent.Installer.Started);
    }

    [Fact]
    public async Task A_package_that_doesnt_match_its_fingerprint_is_never_installed()
    {
        var agent = await EnrolledAgentAsync();
        var installer = new FakeInstaller();
        var updater = new SelfUpdater(agent.Store, installer, NullLogger.Instance);
        using var client = new ServerClient("https://devicehaven.test:8443", FakeFingerprint, _factory.Server.CreateHandler());
        var token = agent.Store.LoadToken()!;

        var wrongHash = new AgentUpdateOffer("9.9.9", new string('0', 64), _package.Length);
        Assert.False(await updater.TryUpdateAsync(wrongHash, client, token, CancellationToken.None));
        var wrongSize = new AgentUpdateOffer("9.9.9", Convert.ToHexString(SHA256.HashData(_package)), _package.Length - 1);
        Assert.False(await updater.TryUpdateAsync(wrongSize, client, token, CancellationToken.None));
        var older = new AgentUpdateOffer("0.0.1", Convert.ToHexString(SHA256.HashData(_package)), _package.Length);
        Assert.False(await updater.TryUpdateAsync(older, client, token, CancellationToken.None));
        Assert.Empty(installer.Started);
        Assert.Empty(Directory.GetFiles(Path.Combine(_agentDir, "updates"), "*.msi"));
    }

    [Fact]
    public async Task A_version_that_keeps_failing_is_left_alone_for_a_day()
    {
        var agent = await EnrolledAgentAsync();
        agent.Store.Update(s => { s.AgentUpdateVersion = "9.9.9"; s.AgentUpdateAttempts = 3; s.AgentUpdateAt = DateTimeOffset.UtcNow.AddHours(-2); });
        await _admin.PutAsJsonAsync("/api/admin/agent-updates", new { mode = "auto" });
        await agent.Worker.RunOnceAsync(CancellationToken.None);
        Assert.False(await agent.Worker.LastSelfUpdate!);
        Assert.Empty(agent.Installer.Started);
    }

    [Fact]
    public async Task The_installer_download_needs_a_device_token()
    {
        using var anonymous = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/agent/update/9.9.9")).StatusCode);
        var agent = await EnrolledAgentAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/agent/update/1.0.0");
        request.Headers.Authorization = new("Bearer", agent.Store.LoadToken());
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.SendAsync(request)).StatusCode);
    }
}
