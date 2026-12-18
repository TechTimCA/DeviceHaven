using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Diagnostics;
using DeviceHaven.Agent;
using DeviceHaven.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeviceHaven.Server.Tests;

/// <summary>Your own MSI/EXE packages: upload, checks, sending to PCs, group assignment and downloads.</summary>
public sealed class PackageTests : IDisposable
{
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;

    public PackageTests() => _admin = _factory.CreateAdminClient();

    private readonly string _agentDir = Path.Combine(Path.GetTempPath(), "devicehaven-agent-tests", Guid.NewGuid().ToString("N"));
    private const string FakeFingerprint = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
        try { Directory.Delete(_agentDir, recursive: true); } catch (IOException) { }
    }

    private static readonly byte[] MsiHead = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    private static byte[] FakeMsi(int size = 5000, byte fill = 7)
    {
        var bytes = new byte[size];
        Array.Fill(bytes, fill);
        MsiHead.CopyTo(bytes, 0);
        return bytes;
    }

    private async Task<HttpResponseMessage> UploadAsync(byte[] file, string query)
    {
        var content = new ByteArrayContent(file);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return await _admin.PostAsync($"/api/admin/packages?{query}", content);
    }

    private async Task<JsonElement> UploadOkAsync(byte[] file, string query)
    {
        var response = await UploadAsync(file, query);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private sealed record Pc(Guid DeviceId, string Token);

    private async Task<Pc> EnrollAsync(string host)
    {
        var code = await _factory.CreateCodeAsync();
        var enrolled = await (await _admin.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, host, "Windows 11 Pro", "10.0.26200", "0.7.0")))
            .Content.ReadFromJsonAsync(ProtocolJson.Default.EnrollResponse);
        return new Pc(enrolled!.DeviceId, enrolled.DeviceToken);
    }

    private async Task<CheckInResponse> CheckInAsync(Pc pc, IReadOnlyList<CommandResult>? results = null)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/agent/checkin")
        {
            Content = JsonContent.Create(new CheckInRequest("0.7.0", DateTimeOffset.UtcNow, null, null, Results: results), ProtocolJson.Default.CheckInRequest),
        };
        message.Headers.Authorization = new("Bearer", pc.Token);
        return (await (await _admin.SendAsync(message)).Content.ReadFromJsonAsync(ProtocolJson.Default.CheckInResponse))!;
    }

    private async Task<HttpResponseMessage> DownloadAsync(Pc pc, Guid packageId)
    {
        using var message = new HttpRequestMessage(HttpMethod.Get, $"/api/agent/packages/{packageId}/file");
        message.Headers.Authorization = new("Bearer", pc.Token);
        return await _admin.SendAsync(message);
    }

    [Fact]
    public async Task An_msi_is_stored_with_its_fingerprint_and_only_pcs_it_was_sent_to_can_download_it()
    {
        var file = FakeMsi();
        var package = await UploadOkAsync(file, "fileName=Printer%20Driver.msi&name=Printer%20driver&version=2.1&detectName=Contoso%20Printer");
        var id = package.GetProperty("id").GetGuid();
        Assert.Equal("msi", package.GetProperty("kind").GetString());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(file)), package.GetProperty("sha256").GetString());
        Assert.Equal(file.Length, package.GetProperty("sizeBytes").GetInt64());

        var mom = await EnrollAsync("MOM-PC");
        var other = await EnrollAsync("OTHER-PC");
        Assert.Equal(HttpStatusCode.NotFound, (await DownloadAsync(mom, id)).StatusCode);   // not sent yet

        var sent = await _admin.PostAsJsonAsync($"/api/admin/packages/{id}/jobs", new { deviceIds = new[] { mom.DeviceId } });
        Assert.Equal(1, (await sent.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("devices").GetInt32());

        var job = Assert.Single((await CheckInAsync(mom)).Commands, c => c.Kind == CommandKinds.InstallPackage);
        var payload = JsonSerializer.Deserialize(job.PayloadJson!, ProtocolJson.Default.PackagePayload)!;
        Assert.Equal(("Printer driver", "2.1", "Printer Driver.msi", "Contoso Printer"), (payload.Name, payload.Version, payload.FileName, payload.DetectName));
        Assert.Equal(package.GetProperty("sha256").GetString(), payload.Sha256);

        var download = await DownloadAsync(mom, id);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal(file, await download.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await DownloadAsync(other, id)).StatusCode);

        await CheckInAsync(mom, [new CommandResult(job.Id, true, "Installed", DateTimeOffset.UtcNow)]);
        var detail = await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/packages/{id}");
        var row = Assert.Single(detail.GetProperty("devices").EnumerateArray());
        Assert.Equal(("MOM-PC", "done", "Installed"), (row.GetProperty("hostname").GetString(), row.GetProperty("status").GetString(), row.GetProperty("message").GetString()));
        Assert.Equal(1, detail.GetProperty("package").GetProperty("installed").GetInt32());

        var audit = await _admin.GetStringAsync("/api/admin/audit");
        Assert.Contains("package.added", audit, StringComparison.Ordinal);
        Assert.Contains("package.install_sent", audit, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Files_that_arent_real_installers_or_exes_without_silent_switches_are_refused()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await UploadAsync(FakeMsi(), "fileName=setup.zip")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await UploadAsync("not an msi"u8.ToArray(), "fileName=setup.msi")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await UploadAsync([], "fileName=setup.msi")).StatusCode);

        var exe = new byte[300];
        exe[0] = (byte)'M';
        exe[1] = (byte)'Z';
        var noSwitches = await UploadAsync(exe, "fileName=setup.exe");
        Assert.Equal(HttpStatusCode.BadRequest, noSwitches.StatusCode);
        Assert.Contains("silent", await noSwitches.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.BadRequest, (await UploadAsync(exe, "fileName=setup.exe&installArgs=%2FS%0Ashutdown")).StatusCode);

        var ok = await UploadOkAsync(exe, "fileName=setup.exe&installArgs=%2FS");
        Assert.Equal("exe", ok.GetProperty("kind").GetString());
        Assert.Equal("setup", ok.GetProperty("name").GetString());   // named after the file when no name is given
        Assert.Single((await _admin.GetFromJsonAsync<JsonElement>("/api/admin/packages")).GetProperty("packages").EnumerateArray());
    }

    [Fact]
    public async Task Pcs_in_an_assigned_group_get_the_package_once_and_again_for_a_new_version()
    {
        var package = await UploadOkAsync(FakeMsi(), "fileName=app.msi&version=1.0&groups=1");
        var id = package.GetProperty("id").GetGuid();
        var pc = await EnrollAsync("DAD-PC");

        var first = Assert.Single((await CheckInAsync(pc)).Commands, c => c.Kind == CommandKinds.InstallPackage);
        Assert.DoesNotContain((await CheckInAsync(pc)).Commands, c => c.Kind == CommandKinds.InstallPackage);   // not sent twice
        await CheckInAsync(pc, [new CommandResult(first.Id, true, "Installed", DateTimeOffset.UtcNow)]);
        var app = Assert.Single((await _admin.GetFromJsonAsync<JsonElement>("/api/admin/apps")).GetProperty("apps").EnumerateArray());
        Assert.Equal("approved", app.GetProperty("keepsCurrent").GetString());
        Assert.Equal("1.0", app.GetProperty("version").GetString());
        Assert.Equal(1, app.GetProperty("counts").GetProperty("installed").GetInt32());
        Assert.Equal("Everyone", Assert.Single(app.GetProperty("required").EnumerateArray()).GetProperty("name").GetString());

        var newer = new ByteArrayContent(FakeMsi(6000, 9));
        var replaced = await _admin.PostAsync($"/api/admin/packages/{id}/file?fileName=app-1.1.msi&version=1.1", newer);
        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        var second = Assert.Single((await CheckInAsync(pc)).Commands, c => c.Kind == CommandKinds.InstallPackage);
        Assert.Equal("1.1", JsonSerializer.Deserialize(second.PayloadJson!, ProtocolJson.Default.PackagePayload)!.Version);

        // Removing it by hand sticks: the group assignment doesn't put it back.
        await _admin.PostAsJsonAsync($"/api/admin/packages/{id}/jobs", new { deviceIds = new[] { pc.DeviceId }, uninstall = true });
        Assert.Single((await CheckInAsync(pc)).Commands, c => c.Kind == CommandKinds.UninstallPackage);
        Assert.DoesNotContain((await CheckInAsync(pc)).Commands, c => c.Kind == CommandKinds.InstallPackage);

        // Unassigning and deleting leaves nothing behind.
        await _admin.PutAsJsonAsync($"/api/admin/packages/{id}", new { groupIds = Array.Empty<long>() });
        Assert.Empty((await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/packages/{id}")).GetProperty("package").GetProperty("groupIds").EnumerateArray());
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.DeleteAsync($"/api/admin/packages/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await DownloadAsync(pc, id)).StatusCode);
    }

    [Fact]
    public async Task Read_only_people_cant_upload_or_send_packages()
    {
        using var viewer = _factory.CreateAdminClient(Security.Roles.Viewer);
        var content = new ByteArrayContent(FakeMsi());
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync("/api/admin/packages?fileName=x.msi", content)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/admin/packages")).StatusCode);
    }

    // ---------- The agent's side ----------

    private sealed class FakePrograms : IInstalledPrograms
    {
        public InstalledProgram? Installed { get; set; }
        public InstalledProgram? Find(string name) => Installed is { } p && p.Name.Contains(name, StringComparison.OrdinalIgnoreCase) ? p : null;
    }

    private sealed class FakeRunner
    {
        public List<(string File, string Args, byte[]? Bytes)> Runs { get; } = [];
        public int ExitCode { get; set; }
        public Task<int> Run(ProcessStartInfo start, TimeSpan limit, CancellationToken ct)
        {
            var path = start.Arguments.Split('"').Skip(1).FirstOrDefault(a => a.EndsWith(".msi", StringComparison.Ordinal) || a.EndsWith(".exe", StringComparison.Ordinal));
            var file = path ?? start.FileName;
            Runs.Add((start.FileName, start.Arguments, File.Exists(file) ? File.ReadAllBytes(file) : null));
            return Task.FromResult(ExitCode);
        }
    }

    private async Task<(AgentStore Store, PackagePayload Payload)> SentToAgentAsync(byte[] file, string query, bool allowScripts = true)
    {
        var id = (await UploadOkAsync(file, query)).GetProperty("id").GetGuid();
        var code = await _factory.CreateCodeAsync();
        var store = new AgentStore(_agentDir);
        store.SaveConfig(new AgentConfig { ServerUrl = "https://devicehaven.test:8443", Fingerprint = FakeFingerprint, EnrollmentCode = code, AllowScripts = allowScripts });
        var worker = new AgentWorker(store, new UpdatesAndCommandsTests.Collector(), NullLogger<AgentWorker>.Instance,
            c => new ServerClient(c.ServerUrl!, c.Fingerprint!, _factory.Server.CreateHandler()), null, null, new UpdatesAndCommandsTests.FakeSystem());
        await worker.RunOnceAsync(CancellationToken.None);
        var pc = new Pc(store.ReadState().DeviceId!.Value, store.LoadToken()!);
        await _admin.PostAsJsonAsync($"/api/admin/packages/{id}/jobs", new { deviceIds = new[] { pc.DeviceId } });
        var job = Assert.Single((await CheckInAsync(pc)).Commands, c => c.Kind == CommandKinds.InstallPackage);
        return (store, JsonSerializer.Deserialize(job.PayloadJson!, ProtocolJson.Default.PackagePayload)!);
    }

    private PackageInstaller Installer(AgentStore store, FakePrograms programs, FakeRunner runner) =>
        new(store, programs, () => new ServerClient("https://devicehaven.test:8443", FakeFingerprint, _factory.Server.CreateHandler()), NullLogger.Instance, runner.Run);

    [Fact]
    public async Task The_agent_runs_exactly_the_uploaded_msi_quietly_and_tidies_up()
    {
        var file = FakeMsi(70_000);
        var (store, payload) = await SentToAgentAsync(file, "fileName=Printer.msi&detectName=Contoso%20Printer");
        var runner = new FakeRunner { ExitCode = 3010 };
        var outcome = await Installer(store, new FakePrograms(), runner).InstallAsync(payload, CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.True(outcome.RestartNeeded);
        var run = Assert.Single(runner.Runs);
        Assert.EndsWith("msiexec.exe", run.File, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("/i \"", run.Args, StringComparison.Ordinal);
        Assert.Contains("/qn /norestart", run.Args, StringComparison.Ordinal);
        Assert.Equal(file, run.Bytes);                                               // exactly what was uploaded
        Assert.False(Directory.Exists(Path.Combine(store.DataDirectory, "packages", payload.PackageId.ToString("N"))));   // nothing left behind
    }

    [Fact]
    public async Task A_file_that_doesnt_match_or_a_locked_pc_never_runs_anything()
    {
        var (store, payload) = await SentToAgentAsync(FakeMsi(), "fileName=a.msi");
        var runner = new FakeRunner();
        var tampered = await Installer(store, new FakePrograms(), runner).InstallAsync(payload with { Sha256 = new string('0', 64) }, CancellationToken.None);
        Assert.False(tampered.Success);
        Assert.Contains("fingerprint", tampered.Message, StringComparison.Ordinal);

        var config = store.LoadConfig();
        config.AllowScripts = false;
        store.SaveConfig(config);
        var locked = await Installer(store, new FakePrograms(), runner).InstallAsync(payload, CancellationToken.None);
        Assert.False(locked.Success);
        Assert.Contains("ALLOWSCRIPTS=0", locked.Message, StringComparison.Ordinal);
        Assert.Empty(runner.Runs);
    }

    [Fact]
    public async Task Installed_programs_are_skipped_and_removed_with_their_own_uninstaller()
    {
        var (store, payload) = await SentToAgentAsync(FakeMsi(), "fileName=app.msi&version=2.0&detectName=Contoso%20App");
        var programs = new FakePrograms { Installed = new InstalledProgram("Contoso App", "2.0.1", "{11111111-2222-3333-4444-555555555555}", true, null, null) };
        var runner = new FakeRunner();
        var installer = Installer(store, programs, runner);

        var skipped = await installer.InstallAsync(payload, CancellationToken.None);
        Assert.Equal((true, "Already installed (Contoso App 2.0.1)"), (skipped.Success, skipped.Message));

        var removed = await installer.UninstallAsync(payload, CancellationToken.None);
        Assert.Equal("Removed", removed.Message);
        Assert.Equal("/x {11111111-2222-3333-4444-555555555555} /qn /norestart", Assert.Single(runner.Runs).Args);

        programs.Installed = new InstalledProgram("Contoso App", "2.0", "ContosoApp", false, "\"C:\\Program Files\\Contoso\\uninst.exe\" /x", null);
        await installer.UninstallAsync(payload with { UninstallArgs = "/S" }, CancellationToken.None);
        Assert.Equal(("C:\\Program Files\\Contoso\\uninst.exe", "/x /S"), (runner.Runs[1].File, runner.Runs[1].Args));
    }

    [Theory]
    [InlineData("\"C:\\Program Files\\App\\uninstall.exe\" --mode silent", "C:\\Program Files\\App\\uninstall.exe", "--mode silent")]
    [InlineData("C:\\Program Files\\App\\unins000.exe /SILENT", "C:\\Program Files\\App\\unins000.exe", "/SILENT")]
    [InlineData("MsiExec.exe /X{ABC}", "MsiExec.exe", "/X{ABC}")]
    public void Uninstall_commands_are_split_into_program_and_switches(string command, string file, string args) =>
        Assert.Equal((file, args), PackageInstaller.SplitCommand(command));

    [Theory]
    [InlineData("2.0.1", "2.0", true)]
    [InlineData("1.9", "2.0", false)]
    [InlineData("24.08", "24.08", true)]
    [InlineData("v2-beta", "v2-beta", true)]
    [InlineData(null, "1.0", false)]
    public void Version_checks(string? installed, string wanted, bool expected) =>
        Assert.Equal(expected, PackageInstaller.SameOrNewer(installed, wanted));
}
