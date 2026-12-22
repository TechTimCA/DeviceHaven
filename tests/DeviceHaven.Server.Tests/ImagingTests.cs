using DeviceHaven.Server.Vulnerabilities;
using Microsoft.Extensions.DependencyInjection;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using DeviceHaven.Server.Data;
using System.Net.Sockets;
using DeviceHaven.Server.Imaging;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Tests;

/// <summary>Imaging: Windows ISOs, images, builds on a PC, and USB media.</summary>
public sealed class ImagingTests : IDisposable
{
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "devicehaven-imaging-tests", Guid.NewGuid().ToString("N"));

    public ImagingTests()
    {
        Directory.CreateDirectory(_temp);
        Directory.CreateDirectory(_factory.AgentPackageFolder);
        File.WriteAllBytes(Path.Combine(_factory.AgentPackageFolder, "DeviceHaven-Agent.msi"), RandomNumberGenerator.GetBytes(5000));
        File.WriteAllText(Path.Combine(_factory.AgentPackageFolder, "version.txt"), "0.9.0");
        _admin = _factory.CreateAdminClient();
    }

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
        try { Directory.Delete(_temp, recursive: true); } catch (IOException) { }
    }

    private const string EditionsXml = """
        <WIM><TOTALBYTES>4000</TOTALBYTES>
          <IMAGE INDEX="1"><DISPLAYNAME>Windows 11 Home</DISPLAYNAME><NAME>Windows 11 Home</NAME><TOTALBYTES>17000000000</TOTALBYTES>
            <WINDOWS><ARCH>9</ARCH><EDITIONID>Core</EDITIONID><LANGUAGES><LANGUAGE>en-US</LANGUAGE></LANGUAGES>
              <VERSION><MAJOR>10</MAJOR><MINOR>0</MINOR><BUILD>28000</BUILD><SPBUILD>1</SPBUILD></VERSION></WINDOWS></IMAGE>
          <IMAGE INDEX="2"><DISPLAYNAME>Windows 11 Pro</DISPLAYNAME><NAME>Windows 11 Pro</NAME>
            <WINDOWS><ARCH>9</ARCH><EDITIONID>Professional</EDITIONID><LANGUAGES><LANGUAGE>en-US</LANGUAGE></LANGUAGES>
              <VERSION><MAJOR>10</MAJOR><MINOR>0</MINOR><BUILD>28000</BUILD><SPBUILD>1</SPBUILD></VERSION></WINDOWS></IMAGE>
        </WIM>
        """;

    /// <summary>A WIM's header and XML description: all the server ever reads of one.</summary>
    private static byte[] FakeWim()
    {
        var xml = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(EditionsXml)).ToArray();
        var wim = new byte[208 + 1000 + xml.Length];
        "MSWIM\0\0\0"u8.CopyTo(wim);
        BitConverter.GetBytes(208u).CopyTo(wim, 8);
        BitConverter.GetBytes((ulong)xml.Length).CopyTo(wim, 72);
        BitConverter.GetBytes(208L + 1000).CopyTo(wim, 80);
        RandomNumberGenerator.Fill(wim.AsSpan(208, 1000));
        xml.CopyTo(wim, 208 + 1000);
        return wim;
    }

    private static readonly byte[] BootWim = FakeWim();

    private string MakeIso(bool windows = true)
    {
        var builder = new DiscUtils.Iso9660.CDBuilder { UseJoliet = true, VolumeIdentifier = "CCCOMA_X64FRE" };
        builder.AddFile(@"setup.exe", Encoding.ASCII.GetBytes("MZ fake setup"));
        builder.AddFile(@"boot\bcd", Encoding.ASCII.GetBytes("fake bcd"));
        builder.AddFile(@"efi\boot\bootx64.efi", Encoding.ASCII.GetBytes("fake efi"));
        builder.AddFile(@"sources\boot.wim", BootWim);
        builder.AddFile(@"efi\microsoft\boot\bcd", Encoding.ASCII.GetBytes("fake uefi bcd"));
        builder.AddFile(@"boot\boot.sdi", Encoding.ASCII.GetBytes("fake sdi"));
        builder.AddFile(@"efi\microsoft\boot\winsipolicy.p7b", Encoding.ASCII.GetBytes("fake policy"));
        builder.AddFile(@"sources\sxs\microsoft-windows-netfx3-ondemand-package.cab", Encoding.ASCII.GetBytes("fake netfx3"));
        if (windows) builder.AddFile(@"sources\install.wim", FakeWim());
        var path = Path.Combine(_temp, $"{Guid.NewGuid():N}.iso");
        builder.Build(path);
        return path;
    }

    private async Task<HttpResponseMessage> UploadAsync(string url, byte[] body)
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return await _admin.PostAsync(url, content);
    }

    private async Task<JsonElement> SourceAsync()
    {
        var r = await UploadAsync("/api/admin/imaging/sources?fileName=Win11_26H2_English_x64.iso", await File.ReadAllBytesAsync(MakeIso()));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return await r.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static object Settings(long groupId = 1, IReadOnlyList<string>? remove = null, string? computerName = null,
        string? wifiSsid = null, string wifiSecurity = "wpa2", IReadOnlyList<Guid>? updateIds = null, bool latestUpdate = false) => new
    {
        removeApps = remove ?? new[] { "Clipchamp.Clipchamp", "Microsoft.BingNews" },
        tweaks = new[] { "no-suggested-apps", "taskbar-left" },
        customRegistry = new[] { new { hive = "SOFTWARE", path = @"Example\Lab", name = "Owner", type = "SZ", value = "Tim" } },
        disableFeatures = Array.Empty<string>(),
        driverIds = Array.Empty<Guid>(),
        updateIds = updateIds ?? Array.Empty<Guid>(),
        latestUpdate,
        setup = new { eraseDisk = true, adminName = "Tim", computerName, timeZone = "Mountain Standard Time", locale = "en-US", enroll = true, groupId, enrollDays = 30,
            wifiSsid, wifiSecurity, wifiHidden = false },
    };

    private sealed record Pc(Guid DeviceId, string Token);

    private async Task<Pc> EnrollAsync(string host = "BUILDER")
    {
        var code = await _factory.CreateCodeAsync();
        var enrolled = await (await _admin.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, host, "Microsoft Windows 11 Pro", "10.0.26200", "0.9.0")))
            .Content.ReadFromJsonAsync(ProtocolJson.Default.EnrollResponse);
        return new Pc(enrolled!.DeviceId, enrolled.DeviceToken);
    }

    private async Task<(AgentCommand Job, ImageBuildPayload Payload)> TakeBuildAsync(Pc pc)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/agent/checkin")
        {
            Content = JsonContent.Create(new CheckInRequest("0.9.0", DateTimeOffset.UtcNow, null, null), ProtocolJson.Default.CheckInRequest),
        };
        message.Headers.Authorization = new("Bearer", pc.Token);
        var response = await (await _admin.SendAsync(message)).Content.ReadFromJsonAsync(ProtocolJson.Default.CheckInResponse);
        var job = Assert.Single(response!.Commands, c => c.Kind == CommandKinds.BuildImage);
        return (job, JsonSerializer.Deserialize(job.PayloadJson!, ProtocolJson.Default.ImageBuildPayload)!);
    }

    private HttpRequestMessage AsBuilder(HttpMethod method, string url, Pc pc, string? token, HttpContent? content = null)
    {
        var m = new HttpRequestMessage(method, url) { Content = content };
        m.Headers.Authorization = new("Bearer", pc.Token);
        if (token is not null) m.Headers.Add("X-Build-Token", token);
        return m;
    }

    [Fact]
    public async Task A_windows_iso_lists_its_editions_and_other_isos_are_refused()
    {
        var source = await SourceAsync();
        var editions = source.GetProperty("editions").EnumerateArray().ToList();
        Assert.Equal(2, editions.Count);
        Assert.Equal(("Windows 11 Pro", "Professional", "28000.1", "x64"),
            (editions[1].GetProperty("name").GetString(), editions[1].GetProperty("editionId").GetString(), editions[1].GetProperty("build").GetString(), editions[1].GetProperty("arch").GetString()));
        Assert.Equal(@"sources\install.wim", source.GetProperty("installPath").GetString());

        var notWindows = await UploadAsync("/api/admin/imaging/sources?fileName=linux.iso", await File.ReadAllBytesAsync(MakeIso(windows: false)));
        Assert.Equal(HttpStatusCode.BadRequest, notWindows.StatusCode);
        Assert.Contains("isn't Windows installation media", (await notWindows.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, (await UploadAsync("/api/admin/imaging/sources?fileName=setup.exe", [1, 2, 3])).StatusCode);
    }

    [Fact]
    public async Task Images_refuse_settings_that_would_break_windows_or_setup()
    {
        var sourceId = (await SourceAsync()).GetProperty("id").GetGuid();
        async Task<string> Refused(object body)
        {
            var r = await _admin.PostAsJsonAsync("/api/admin/imaging/images", body);
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString()!;
        }
        Assert.Contains("password", await Refused(new { name = "Home PCs", sourceId, editionIndex = 2, settings = Settings() }), StringComparison.Ordinal);
        Assert.Contains("can't be removed", await Refused(new { name = "x", sourceId, editionIndex = 2, settings = Settings(remove: ["Microsoft.DesktopAppInstaller"]), adminPassword = "a long password" }), StringComparison.Ordinal);
        Assert.Contains("computer name", await Refused(new { name = "x", sourceId, editionIndex = 2, settings = Settings(computerName: "THIS-NAME-IS-WAY-TOO-LONG"), adminPassword = "a long password" }), StringComparison.Ordinal);
        Assert.Contains("edition", await Refused(new { name = "x", sourceId, editionIndex = 9, settings = Settings(), adminPassword = "a long password" }), StringComparison.Ordinal);
        Assert.Contains("group", await Refused(new { name = "x", sourceId, editionIndex = 2, settings = Settings(groupId: 77), adminPassword = "a long password" }), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pc_builds_the_image_and_the_usb_files_install_it_and_enrol_into_the_group()
    {
        var sourceId = (await SourceAsync()).GetProperty("id").GetGuid();
        var group = await (await _admin.PostAsJsonAsync("/api/admin/groups", new { name = "Parents" })).Content.ReadFromJsonAsync<JsonElement>();
        var groupId = group.GetProperty("id").GetInt64();
        var created = await _admin.PostAsJsonAsync("/api/admin/imaging/images",
            new { name = "Mom and Dad", sourceId, editionIndex = 2, settings = Settings(groupId, computerName: "MOM-PC"), adminPassword = "Correct horse 9" });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var imageId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var pc = await EnrollAsync();
        var build = await _admin.PostAsJsonAsync($"/api/admin/imaging/images/{imageId}/build", new { deviceId = pc.DeviceId });
        Assert.Equal(HttpStatusCode.OK, build.StatusCode);
        var (_, payload) = await TakeBuildAsync(pc);
        Assert.Equal((2, "install.wim", false), (payload.EditionIndex, payload.SourceFile, payload.InspectOnly));
        Assert.Contains("Clipchamp.Clipchamp", payload.RemoveApps);
        Assert.Contains(payload.Registry, v => v is { Hive: "DEFAULTUSER", Name: "TaskbarAl", Value: "0" });
        Assert.Contains(payload.Registry, v => v is { Hive: "SOFTWARE", Path: @"Example\Lab", Name: "Owner", Value: "Tim" });
        Assert.Equal("0.9.0", payload.Agent!.Version);

        // The builder's downloads need its one-time token.
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.SendAsync(AsBuilder(HttpMethod.Get, $"/api/agent/imaging/{imageId}/source", pc, "wrong"))).StatusCode);
        var source = await (await _admin.SendAsync(AsBuilder(HttpMethod.Get, $"/api/agent/imaging/{imageId}/source", pc, payload.Token))).Content.ReadAsByteArrayAsync();
        Assert.Equal(payload.SourceSha256, Convert.ToHexStringLower(SHA256.HashData(source)));
        Assert.Equal(payload.SourceSize, source.Length);
        var msi = await _admin.SendAsync(AsBuilder(HttpMethod.Get, $"/api/agent/imaging/{imageId}/agent", pc, payload.Token));
        Assert.Equal(HttpStatusCode.OK, msi.StatusCode);

        await _admin.SendAsync(AsBuilder(HttpMethod.Post, $"/api/agent/imaging/{imageId}/progress", pc, payload.Token,
            JsonContent.Create(new ImageProgress("Removing apps", 40, "Removed: Clipchamp"), ProtocolJson.Default.ImageProgress)));
        Assert.Equal("Removing apps", (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging")).GetProperty("images")[0].GetProperty("step").GetString());

        var built = RandomNumberGenerator.GetBytes(30_000);
        var uploaded = await _admin.SendAsync(AsBuilder(HttpMethod.Put, $"/api/agent/imaging/{imageId}/output/install.wim", pc, payload.Token, new ByteArrayContent(built)));
        var file = await uploaded.Content.ReadFromJsonAsync(ProtocolJson.Default.ImageOutputFile);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.SendAsync(AsBuilder(HttpMethod.Put, $"/api/agent/imaging/{imageId}/output/..%2Fevil.exe", pc, payload.Token, new ByteArrayContent(built)))).StatusCode);
        await _admin.SendAsync(AsBuilder(HttpMethod.Post, $"/api/agent/imaging/{imageId}/done", pc, payload.Token,
            JsonContent.Create(new ImageBuildDone(true, "Built", [file!]), ProtocolJson.Default.ImageBuildDone)));

        var image = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging")).GetProperty("images")[0];
        Assert.Equal(("ready", 1), (image.GetProperty("status").GetString(), image.GetProperty("builtVersion").GetInt32()));
        // The token stops working once the build is done.
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.SendAsync(AsBuilder(HttpMethod.Get, $"/api/agent/imaging/{imageId}/source", pc, payload.Token))).StatusCode);

        // USB files: the ISO's own files, the built image in place of Microsoft's, and the answer file.
        var zipBytes = await _admin.GetByteArrayAsync($"/api/admin/imaging/images/{imageId}/usb");
        using var zip = new ZipArchive(new MemoryStream(zipBytes));
        var names = zip.Entries.Select(e => e.FullName).ToList();
        Assert.Contains("setup.exe", names, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("efi/boot/bootx64.efi", names, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("sources/boot.wim", names, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("boot.wim", names);     // the network boot image stays on the server
        Assert.Contains("boot/bcd", names, StringComparer.OrdinalIgnoreCase);
        Assert.Single(names, n => n.EndsWith("install.wim", StringComparison.OrdinalIgnoreCase));
        using (var wim = new MemoryStream())
        {
            await zip.GetEntry("sources/install.wim")!.Open().CopyToAsync(wim);
            Assert.Equal(built, wim.ToArray());
        }
        string answer;
        using (var reader = new StreamReader(zip.GetEntry("autounattend.xml")!.Open())) answer = await reader.ReadToEndAsync();
        var xml = XDocument.Parse(answer);
        XNamespace u = "urn:schemas-microsoft-com:unattend";
        Assert.Equal("MOM-PC", xml.Descendants(u + "ComputerName").Single().Value);
        Assert.Equal("VK7JG-NPHTM-C97JM-9MPGT-3V66T", xml.Descendants(u + "ProductKey").Single().Element(u + "Key")!.Value);   // Pro's generic key
        Assert.Equal(Convert.ToBase64String(Encoding.Unicode.GetBytes("Correct horse 9Password")), xml.Descendants(u + "Password").Single().Element(u + "Value")!.Value);
        var commands = xml.Descendants(u + "RunSynchronousCommand").Select(c => c.Element(u + "Path")!.Value).ToList();
        Assert.Contains($"msiexec.exe /i \"{Unattend.AgentPathInImage}\" /qn /norestart", commands);
        var code = commands.Select(c => System.Text.RegularExpressions.Regex.Match(c, "/v EnrollmentCode /t REG_SZ /d \"([^\"]+)\"")).Single(m => m.Success).Groups[1].Value;

        // A PC installed from it enrols with that code, straight into the image's group.
        var newPc = await (await _admin.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, "MOM-PC", "Windows 11 Pro", "10.0.28000", "0.9.0")))
            .Content.ReadFromJsonAsync(ProtocolJson.Default.EnrollResponse);
        var device = await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/devices/{newPc!.DeviceId}");
        Assert.Equal(groupId, device.GetProperty("device").GetProperty("groupId").GetInt64());
        Assert.Contains("imaging.usb_downloaded", await _admin.GetStringAsync("/api/admin/audit"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_file_that_doesnt_arrive_intact_fails_the_build()
    {
        var sourceId = (await SourceAsync()).GetProperty("id").GetGuid();
        var imageId = (await (await _admin.PostAsJsonAsync("/api/admin/imaging/images",
            new { name = "x", sourceId, editionIndex = 1, settings = Settings(), adminPassword = "a long password" })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var pc = await EnrollAsync();
        await _admin.PostAsJsonAsync($"/api/admin/imaging/images/{imageId}/build", new { deviceId = pc.DeviceId });
        var (_, payload) = await TakeBuildAsync(pc);
        var uploaded = await (await _admin.SendAsync(AsBuilder(HttpMethod.Put, $"/api/agent/imaging/{imageId}/output/install.wim", pc, payload.Token, new ByteArrayContent(new byte[100]))))
            .Content.ReadFromJsonAsync(ProtocolJson.Default.ImageOutputFile);
        await _admin.SendAsync(AsBuilder(HttpMethod.Post, $"/api/agent/imaging/{imageId}/done", pc, payload.Token,
            JsonContent.Create(new ImageBuildDone(true, "Built", [uploaded! with { Sha256 = new string('a', 64) }]), ProtocolJson.Default.ImageBuildDone)));
        var image = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging")).GetProperty("images")[0];
        Assert.Equal("failed", image.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.GetAsync($"/api/admin/imaging/images/{imageId}/usb")).StatusCode);
    }

    [Fact]
    public async Task Pcs_installed_with_allowscripts_0_cant_build()
    {
        var sourceId = (await SourceAsync()).GetProperty("id").GetGuid();
        var imageId = (await (await _admin.PostAsJsonAsync("/api/admin/imaging/images",
            new { name = "x", sourceId, editionIndex = 1, settings = Settings(), adminPassword = "a long password" })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var pc = await EnrollAsync();
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/agent/checkin")
        {
            Content = JsonContent.Create(new CheckInRequest("0.9.0", DateTimeOffset.UtcNow, null, null, Capabilities: new AgentCapabilities(false, false, true)), ProtocolJson.Default.CheckInRequest),
        };
        message.Headers.Authorization = new("Bearer", pc.Token);
        await _admin.SendAsync(message);
        var r = await _admin.PostAsJsonAsync($"/api/admin/imaging/images/{imageId}/build", new { deviceId = pc.DeviceId });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains("ALLOWSCRIPTS=0", await r.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_image_can_use_its_own_answer_file_without_an_admin_password()
    {
        var sourceId = (await SourceAsync()).GetProperty("id").GetGuid();
        const string own = """<unattend xmlns="urn:schemas-microsoft-com:unattend"><settings pass="oobeSystem"/></unattend>""";
        object Image(string? answerFile) => new
        {
            name = "Own file", sourceId, editionIndex = 2,
            settings = new
            {
                removeApps = Array.Empty<string>(), tweaks = new[] { "remote-desktop" }, customRegistry = Array.Empty<object>(), disableFeatures = Array.Empty<string>(),
                driverIds = Array.Empty<Guid>(),
                setup = new { adminName = "Admin", computerName = "LAP-{serial}", timeZone = "Canada Central Standard Time", locale = "en-CA", enroll = true, groupId = 1,
                    enrollDays = 30, answerFile, answerFileName = "mine.xml", homeLocation = 39 },
            },
        };
        // The generated file needs an admin password; your own file doesn't, but it must be an answer file.
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync("/api/admin/imaging/images", Image(null))).StatusCode);
        var bad = await _admin.PostAsJsonAsync("/api/admin/imaging/images", Image("<html/>"));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("isn't a Windows answer file", (await bad.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString(), StringComparison.Ordinal);
        var created = await _admin.PostAsJsonAsync("/api/admin/imaging/images", Image(own));
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var xml = await _admin.GetStringAsync($"/api/admin/imaging/images/{id}/autounattend.xml");
        Assert.Contains("<ComputerName>*</ComputerName>", xml, StringComparison.Ordinal);
        Assert.Contains("/qn /norestart", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("DeviceRegion", xml, StringComparison.Ordinal);   // the image's own OOBE choices aren't mixed in

        var check = await (await _admin.PostAsJsonAsync("/api/admin/imaging/answer-file/check",
            new { xml = own, sourceId, editionIndex = 2, setup = new { computerName = "LAP-{serial}", enroll = true, groupId = 1 } })).Content.ReadFromJsonAsync<JsonElement>();
        var texts = check.GetProperty("findings").EnumerateArray().Select(f => f.GetProperty("text").GetString()).ToList();
        Assert.Contains(texts, t => t!.Contains("LAP-{serial}", StringComparison.Ordinal));
        Assert.Contains(texts, t => t!.Contains("into the group Everyone", StringComparison.Ordinal));
    }

    [Fact]
    public void The_answer_file_only_wipes_a_drive_when_asked()
    {
        var keep = Unattend.Write(new ImageSetup(EraseDisk: false), "Core", "x64", null, null);
        Assert.DoesNotContain("WillWipeDisk", keep, StringComparison.Ordinal);
        Assert.DoesNotContain("InstallTo", keep, StringComparison.Ordinal);
        Assert.DoesNotContain("RunSynchronous", keep, StringComparison.Ordinal);
        Assert.Contains("YTMG3-N6DKC-DKB77-7M9GH-8HVX7", keep, StringComparison.Ordinal);   // Home's generic key
        var wipe = Unattend.Write(new ImageSetup(), "Professional", "ARM64", "pw", new EnrollInfo("https://a:8443 https://b:8444", "AB", "CODE"));
        Assert.Contains("<WillWipeDisk>true</WillWipeDisk>", wipe, StringComparison.Ordinal);
        Assert.Contains("processorArchitecture=\"arm64\"", wipe, StringComparison.Ordinal);
        Assert.Contains("/v ServerUrl /t REG_SZ /d \"https://a:8443 https://b:8444\" /f", wipe, StringComparison.Ordinal);
        XDocument.Parse(wipe);
    }

    [Fact]
    public void Every_command_in_the_answer_file_fits_windows_limit()
    {
        // A home and an internet address, a long host name, a full certificate fingerprint and enrolment code:
        // one msiexec line with all of them was too long, and Windows said the answer file was invalid.
        var enroll = new EnrollInfo("https://192.168.6.225:8443 https://devicehaven.a-rather-long-family-domain.example.com:8444",
            new string('A', 64), "ABCD-EFGH-JKLM-NPQR");
        var xml = XDocument.Parse(Unattend.Write(new ImageSetup(), "Professional", "x64", "pw", enroll));
        XNamespace u = "urn:schemas-microsoft-com:unattend";
        var commands = xml.Descendants(u + "RunSynchronousCommand").ToList();
        Assert.Equal(["1", "2", "3", "4", "5"], commands.Select(c => c.Element(u + "Order")!.Value));
        Assert.All(commands, c => Assert.InRange(c.Element(u + "Path")!.Value.Length, 1, Unattend.MaxCommandLength));
        var paths = commands.Select(c => c.Element(u + "Path")!.Value).ToList();
        Assert.Contains(@"reg.exe add ""HKLM\SOFTWARE\DeviceHaven\Agent\Pending"" /v ServerUrl /t REG_SZ /d ""https://192.168.6.225:8443 https://devicehaven.a-rather-long-family-domain.example.com:8444"" /f", paths);
        Assert.Contains(@"reg.exe add ""HKLM\SOFTWARE\DeviceHaven\Agent\Pending"" /v Fingerprint /t REG_SZ /d """ + new string('A', 64) + @""" /f", paths);
        Assert.Contains(@"reg.exe add ""HKLM\SOFTWARE\DeviceHaven\Agent\Pending"" /v EnrollmentCode /t REG_SZ /d ""ABCD-EFGH-JKLM-NPQR"" /f", paths);
        Assert.Contains(@"reg.exe add ""HKLM\SOFTWARE\DeviceHaven\Agent"" /v Configured /t REG_DWORD /d 1 /f", paths);
        Assert.Equal($"msiexec.exe /i \"{Unattend.AgentPathInImage}\" /qn /norestart", paths[^1]);   // the settings are in place first
        Assert.DoesNotContain("ENROLLCODE=", xml.ToString(), StringComparison.Ordinal);

        // Addresses that can't fit are left out (the agent learns them at its first check-in), never the whole file.
        var fitted = Unattend.AgentCommands(new EnrollInfo($"https://home:8443 https://{new string('h', 200)}.example.com:8444", "AB", "CODE"));
        Assert.Contains(fitted, c => c.Path.Contains("/d \"https://home:8443\" /f", StringComparison.Ordinal));
        Assert.All(fitted, c => Assert.InRange(c.Path.Length, 1, Unattend.MaxCommandLength));
    }

    [Fact]
    public async Task Wifi_needs_its_password_kept_out_of_sight_and_a_new_network_needs_a_new_one()
    {
        var sourceId = (await SourceAsync()).GetProperty("id").GetGuid();
        object Image(string? ssid, string? password, string security = "wpa2") =>
            new { name = "Laptops", sourceId, editionIndex = 2, settings = Settings(wifiSsid: ssid, wifiSecurity: security), adminPassword = "a long password", wifiPassword = password };

        var none = await _admin.PostAsJsonAsync("/api/admin/imaging/images", Image("HomeLab", null));
        Assert.Equal(HttpStatusCode.BadRequest, none.StatusCode);
        Assert.Contains("Wi-Fi password", await none.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync("/api/admin/imaging/images", Image("HomeLab", "short"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync("/api/admin/imaging/images", Image(" HomeLab", "Wifi secret 1"))).StatusCode);

        var created = await _admin.PostAsJsonAsync("/api/admin/imaging/images", Image("HomeLab", "Wifi secret 1"));
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.DoesNotContain("Wifi secret 1", await _admin.GetStringAsync("/api/admin/imaging"), StringComparison.Ordinal);

        // Same network: an empty password keeps the saved one. Another network needs its own.
        Assert.Equal(HttpStatusCode.OK, (await _admin.PutAsJsonAsync($"/api/admin/imaging/images/{id}", Image("HomeLab", null))).StatusCode);
        var store = _factory.Services.GetRequiredService<Store>();
        var image = store.GetImage(id)!;
        var dp = _factory.Services.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>();
        Assert.Contains("Wifi secret 1", Endpoints.ImagingEndpoints.WifiProfile(image, store, dp), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PutAsJsonAsync($"/api/admin/imaging/images/{id}", Image("Neighbours", null))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _admin.PutAsJsonAsync($"/api/admin/imaging/images/{id}", Image("Cafe", null, "open"))).StatusCode);
        var open = Endpoints.ImagingEndpoints.WifiProfile(store.GetImage(id)!, store, dp)!;
        Assert.Contains("<name>Cafe</name>", open, StringComparison.Ordinal);
        Assert.DoesNotContain("Wifi secret 1", open, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await _admin.PutAsJsonAsync($"/api/admin/imaging/images/{id}", Image(null, null))).StatusCode);
        Assert.Null(Endpoints.ImagingEndpoints.WifiProfile(store.GetImage(id)!, store, dp));
    }

    [Fact]
    public async Task A_new_build_makes_a_usb_drive_that_starts_the_devicehaven_installer()
    {
        var (imageId, _, bootWim, _) = await BuiltWithNetworkBootAsync();
        var image = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging");
        Assert.Equal(ImageFeatures.Current, image.GetProperty("images")[0].GetProperty("builtFeatures").GetInt32());
        var sourceId = image.GetProperty("images")[0].GetProperty("sourceId").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await _admin.PutAsJsonAsync($"/api/admin/imaging/images/{imageId}",
            new { name = "Network PCs", sourceId, editionIndex = 2, settings = Settings(wifiSsid: "HomeLab"), wifiPassword = "Wifi secret 1" })).StatusCode);

        using var zip = new ZipArchive(new MemoryStream(await _admin.GetByteArrayAsync($"/api/admin/imaging/images/{imageId}/usb")));
        var names = zip.Entries.Select(e => e.FullName).ToList();
        Assert.DoesNotContain("autounattend.xml", names, StringComparer.OrdinalIgnoreCase);   // Windows Setup never runs, so it can't erase disk 0
        Assert.Contains("efi/boot/bootx64.efi", names, StringComparer.OrdinalIgnoreCase);
        Assert.Single(names, n => n.Equals("sources/boot.wim", StringComparison.OrdinalIgnoreCase));
        using (var pe = new MemoryStream())
        {
            await zip.GetEntry("sources/boot.wim")!.Open().CopyToAsync(pe);
            Assert.Equal(bootWim, pe.ToArray());                                 // the built Windows PE, with the installer in it
        }
        UsbPlan plan;
        using (var json = zip.GetEntry("DeviceHaven/usb.json")!.Open()) plan = (await JsonSerializer.DeserializeAsync(json, ProtocolJson.Default.UsbPlan))!;
        Assert.Equal("Network PCs", plan.ImageName);
        Assert.Contains("/v EnrollmentCode /t REG_SZ", plan.AnswerFile, StringComparison.Ordinal);
        Assert.DoesNotContain("WillWipeDisk", plan.AnswerFile, StringComparison.Ordinal);
        Assert.Contains("<name>HomeLab</name>", plan.WifiProfile, StringComparison.Ordinal);
        Assert.Contains("Wifi secret 1", plan.WifiProfile, StringComparison.Ordinal);
        Assert.Contains("DeviceHaven installer", await _admin.GetStringAsync("/api/admin/audit"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Older_builds_use_windows_setup_which_asks_for_the_disk_and_still_gets_the_wifi()
    {
        var sourceId = (await SourceAsync()).GetProperty("id").GetGuid();
        var imageId = (await (await _admin.PostAsJsonAsync("/api/admin/imaging/images",
            new { name = "Old", sourceId, editionIndex = 2, settings = Settings(wifiSsid: "HomeLab"), adminPassword = "a long password", wifiPassword = "Wifi secret 1" }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var pc = await EnrollAsync();
        await _admin.PostAsJsonAsync($"/api/admin/imaging/images/{imageId}/build", new { deviceId = pc.DeviceId });
        var (_, payload) = await TakeBuildAsync(pc);
        var file = await (await _admin.SendAsync(AsBuilder(HttpMethod.Put, $"/api/agent/imaging/{imageId}/output/install.wim", pc, payload.Token,
            new ByteArrayContent(RandomNumberGenerator.GetBytes(1000))))).Content.ReadFromJsonAsync(ProtocolJson.Default.ImageOutputFile);
        await _admin.SendAsync(AsBuilder(HttpMethod.Post, $"/api/agent/imaging/{imageId}/done", pc, payload.Token,
            JsonContent.Create(new ImageBuildDone(true, "Built", [file!]), ProtocolJson.Default.ImageBuildDone)));

        using var zip = new ZipArchive(new MemoryStream(await _admin.GetByteArrayAsync($"/api/admin/imaging/images/{imageId}/usb")));
        Assert.Null(zip.GetEntry("DeviceHaven/usb.json"));
        string answer;
        using (var reader = new StreamReader(zip.GetEntry("autounattend.xml")!.Open())) answer = await reader.ReadToEndAsync();
        Assert.DoesNotContain("WillWipeDisk", answer, StringComparison.Ordinal);    // setup asks which disk
        Assert.DoesNotContain("InstallTo", answer, StringComparison.Ordinal);
        using var wifi = new StreamReader(zip.GetEntry("sources/$OEM$/$$/Setup/DeviceHaven/wifi.xml")!.Open());
        Assert.Contains("<name>HomeLab</name>", await wifi.ReadToEndAsync(), StringComparison.Ordinal);
        Assert.DoesNotContain("WillWipeDisk", await _admin.GetStringAsync($"/api/admin/imaging/images/{imageId}/autounattend.xml"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Update_files_go_into_the_build_and_the_newest_update_is_named_for_the_builder()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await UploadAsync("/api/admin/imaging/updates?fileName=setup.exe", [1, 2, 3])).StatusCode);
        var msu = RandomNumberGenerator.GetBytes(4000);
        var uploaded = await UploadAsync("/api/admin/imaging/updates?fileName=windows11.0-kb5043080-x64_6a2f9e1c.msu", msu);
        Assert.Equal(HttpStatusCode.OK, uploaded.StatusCode);
        var update = await uploaded.Content.ReadFromJsonAsync<JsonElement>();
        var updateId = update.GetProperty("id").GetGuid();
        Assert.Equal("KB5043080", update.GetProperty("name").GetString());

        // Microsoft's monthly security data says which update is newest for the ISO's build (28000).
        var store = _factory.Services.GetRequiredService<Store>();
        store.ReplaceWindowsFixes("2026-Nov", DateTimeOffset.UtcNow, [new CveRecord("CVE-2026-1", "x", 8, "High", false, null), new CveRecord("CVE-2026-2", "y", 8, "High", false, null)],
            [new WindowsFix("CVE-2026-1", 28000, 1200, "KB5070001", "Windows 11"), new WindowsFix("CVE-2026-2", 28000, 1350, "KB5070002", "Windows 11")]);

        var sourceId = (await SourceAsync()).GetProperty("id").GetGuid();
        var overview = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging");
        Assert.Equal("KB5070002", overview.GetProperty("latestUpdates").GetProperty("28000.1").GetString());
        var imageId = (await (await _admin.PostAsJsonAsync("/api/admin/imaging/images",
            new { name = "Up to date", sourceId, editionIndex = 2, settings = Settings(updateIds: [updateId], latestUpdate: true), adminPassword = "a long password" }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync("/api/admin/imaging/images",
            new { name = "Gone", sourceId, editionIndex = 2, settings = Settings(updateIds: [Guid.NewGuid()]), adminPassword = "a long password" })).StatusCode);

        var pc = await EnrollAsync();
        await _admin.PostAsJsonAsync($"/api/admin/imaging/images/{imageId}/build", new { deviceId = pc.DeviceId });
        var (_, payload) = await TakeBuildAsync(pc);
        var sent = Assert.Single(payload.Updates!);
        Assert.Equal((updateId, "windows11.0-kb5043080-x64_6a2f9e1c.msu"), (sent.Id, sent.FileName));
        Assert.Equal(new ImageLatestUpdate("KB5070002", 28000, "x64"), payload.LatestUpdate);
        var got = await (await _admin.SendAsync(AsBuilder(HttpMethod.Get, $"/api/agent/imaging/{imageId}/updates/{updateId}", pc, payload.Token))).Content.ReadAsByteArrayAsync();
        Assert.Equal(msu, got);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.SendAsync(AsBuilder(HttpMethod.Get, $"/api/agent/imaging/{imageId}/updates/{updateId}", pc, "wrong"))).StatusCode);

        var inUse = await _admin.DeleteAsync($"/api/admin/imaging/updates/{updateId}");
        Assert.Equal(HttpStatusCode.Conflict, inUse.StatusCode);
        Assert.Contains("Up to date", await inUse.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_builder_picks_the_right_catalog_update_and_checks_its_files()
    {
        var wanted = new ImageLatestUpdate("KB5070002", 26100, "x64");
        string[] titles =
        [
            "2026-11 Cumulative Update for Windows 11 Version 24H2 for arm64-based Systems (KB5070002)",
            "2026-11 Cumulative Update for Microsoft server operating system version 24H2 for x64-based Systems (KB5070002)",
            "2026-11 Dynamic Cumulative Update for Windows 11 Version 24H2 for x64-based Systems (KB5070002)",
            "2026-11 Cumulative Update for Windows 11 Version 25H2 for x64-based Systems (KB5070002)",
            "2026-11 Cumulative Update for Windows 11 Version 24H2 for x64-based Systems (KB5070002)",
        ];
        Assert.Equal(titles[4], DeviceHaven.Agent.UpdateCatalog.Pick(titles, wanted));
        Assert.Equal(titles[0], DeviceHaven.Agent.UpdateCatalog.Pick(titles, wanted with { Arch = "ARM64" }));
        Assert.Null(DeviceHaven.Agent.UpdateCatalog.Pick(titles[1..3], wanted));

        var dialog = """
            downloadInformation[0].files[0].url = 'https://catalog.sf.dl.delivery.mp.microsoft.com/filestreamingservice/files/a/public/windows11.0-kb5043080-x64_953449672073f8fb99badb4cc6d5d7849b9c83e8.msu';
            downloadInformation[0].files[1].url = 'https://catalog.sf.dl.delivery.mp.microsoft.com/filestreamingservice/files/b/public/windows11.0-kb5070002-x64_0123456789abcdef0123456789abcdef01234567.msu';
            downloadInformation[0].files[2].url = 'http://evil.example/kb1.msu';
            downloadInformation[0].files[3].url = 'https://evil.example/windows11.0-kb5070002-x64.msu';
            """;
        var urls = DeviceHaven.Agent.UpdateCatalog.FileUrls(dialog);
        Assert.Equal(2, urls.Count);
        Assert.Equal(["a-kb5043080.msu", "b-kb5070002.msu"], DeviceHaven.Agent.UpdateCatalog.InstallOrder(["b-kb5070002.msu", "a-kb5043080.msu"]));

        var content = "update"u8.ToArray();
#pragma warning disable CA5350
        var sha1 = Convert.ToHexStringLower(SHA1.HashData(content));
#pragma warning restore CA5350
        Assert.True(DeviceHaven.Agent.UpdateCatalog.MatchesName($"windows11.0-kb1-x64_{sha1}.msu", new MemoryStream(content)));
        Assert.False(DeviceHaven.Agent.UpdateCatalog.MatchesName($"windows11.0-kb1-x64_{new string('0', 40)}.msu", new MemoryStream(content)));
        Assert.True(DeviceHaven.Agent.UpdateCatalog.MatchesName("my-update.msu", new MemoryStream(content)));
    }

    [Fact]
    public async Task Pins_default_apps_files_features_and_accounts_go_into_the_build_and_answer_file()
    {
        var picture = await UploadAsync("/api/admin/imaging/files?fileName=Home%20Lab.png", [0x89, 0x50, 0x4E, 0x47, 1, 2, 3]);
        var pictureId = (await picture.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var configZip = new MemoryStream();
        using (var z = new ZipArchive(configZip, ZipArchiveMode.Create, leaveOpen: true))
            using (var w = new StreamWriter(z.CreateEntry("Config/app.ini").Open())) w.Write("[app]");
        var zipId = (await (await UploadAsync("/api/admin/imaging/files?fileName=config.zip", configZip.ToArray())).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var sourceId = (await SourceAsync()).GetProperty("id").GetGuid();

        object Image(object? look = null, object? files = null, string? name = "FAM-{serial}", object? accounts = null, object? passwords = null) => new
        {
            name = "Family", sourceId, editionIndex = 2, adminPassword = "a long password", accountPasswords = passwords,
            settings = new
            {
                removeApps = Array.Empty<string>(), tweaks = Array.Empty<string>(), customRegistry = Array.Empty<object>(), disableFeatures = Array.Empty<string>(),
                driverIds = Array.Empty<Guid>(), enableFeatures = new[] { "NetFx3" }, files, look,
                setup = new { adminName = "Tim", computerName = name, timeZone = "Mountain Standard Time", locale = "en-US", enroll = true, groupId = 1, enrollDays = 30,
                    keyboards = new[] { "1009:00011009" }, accounts },
            },
        };
        var look = new
        {
            startPins = new[] { "edge", "calculator", @"%ALLUSERSPROFILE%\Microsoft\Windows\Start Menu\Programs\Contoso.lnk" },
            taskbarPins = new[] { "explorer", "outlook", "chrome" },
            browser = "chrome", pdfApp = "acrobat",
            defaultAppsXml = "<DefaultAssociations><Association Identifier=\".pdf\" ProgId=\"MSEdgePDF\" ApplicationName=\"Microsoft Edge\" /></DefaultAssociations>",
            wallpaperFileId = pictureId, supportName = "HomeLab IT", supportUrl = "https://example.com",
        };
        var files = new[] { new { fileId = zipId, folder = @"ProgramData\HomeLab" } };
        var kids = new[] { new { name = "Kids", admin = false } };

        // What's refused.
        foreach (var (bad, why) in new (object Body, string Why)[]
        {
            (Image(look: new { startPins = new[] { "not a pin" } }), "isn't a pin"),
            (Image(look: new { browser = "netscape" }), "web browser"),
            (Image(look: new { defaultAppsXml = "<nope" }), "valid XML"),
            (Image(look: new { wallpaperFileId = zipId }), "wallpaper"),
            (Image(files: new[] { new { fileId = zipId, folder = @"Windows\System32\drivers" } }), "isn't a folder"),
            (Image(files: new[] { new { fileId = zipId, folder = @"..\evil" } }), "isn't a folder"),
            (Image(name: "{serial}{serial}-TOO-LONG-NAME"), "Leave room"),
            (Image(name: "FAM-{model}"), "isn't something"),
            (Image(accounts: kids), "Give Kids a password"),
            (Image(accounts: new[] { new { name = "Tim", admin = false } }, passwords: new { Tim = "long enough 1" }), "can't be an account name"),
        })
        {
            var r = await _admin.PostAsJsonAsync("/api/admin/imaging/images", bad);
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Contains(why, (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString(), StringComparison.Ordinal);
        }

        var created = await _admin.PostAsJsonAsync("/api/admin/imaging/images", Image(look, files, accounts: kids, passwords: new { Kids = "Kids password 1" }));
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var imageId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.DoesNotContain("Kids password 1", await _admin.GetStringAsync("/api/admin/imaging"), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.DeleteAsync($"/api/admin/imaging/files/{pictureId}")).StatusCode);

        var pc = await EnrollAsync();
        await _admin.PostAsJsonAsync($"/api/admin/imaging/images/{imageId}/build", new { deviceId = pc.DeviceId });
        var (_, payload) = await TakeBuildAsync(pc);
        Assert.Equal(["NetFx3"], payload.EnableFeatures);
        var sxs = await (await _admin.SendAsync(AsBuilder(HttpMethod.Get, $"/api/agent/imaging/{imageId}/sxs", pc, payload.Token))).Content.ReadAsByteArrayAsync();
        Assert.Equal(payload.Sxs!.Sha256, Convert.ToHexStringLower(SHA256.HashData(sxs)));
        using (var sxsZip = new ZipArchive(new MemoryStream(sxs))) Assert.Equal("microsoft-windows-netfx3-ondemand-package.cab", Assert.Single(sxsZip.Entries).FullName);

        Assert.Equal(2, payload.Files!.Count);
        Assert.Contains(payload.Files, f => f is { FileName: "config.zip", Folder: @"ProgramData\HomeLab", Unzip: true });
        Assert.Contains(payload.Files, f => f is { FileName: "Home Lab.png", Folder: @"Windows\Web\Wallpaper\DeviceHaven", Unzip: false });
        var got = await (await _admin.SendAsync(AsBuilder(HttpMethod.Get, $"/api/agent/imaging/{imageId}/files/{zipId}", pc, payload.Token))).Content.ReadAsByteArrayAsync();
        Assert.Equal(configZip.ToArray(), got);

        using (var start = JsonDocument.Parse(payload.StartLayoutJson!))
        {
            var pins = start.RootElement.GetProperty("pinnedList").EnumerateArray().ToList();
            Assert.Equal(3, pins.Count);
            Assert.Equal(@"%ALLUSERSPROFILE%\Microsoft\Windows\Start Menu\Programs\Microsoft Edge.lnk", pins[0].GetProperty("desktopAppLink").GetString());
            Assert.Equal("Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", pins[1].GetProperty("packagedAppId").GetString());
        }
        var taskbar = XDocument.Parse(payload.TaskbarLayoutXml!);
        XNamespace tb = "http://schemas.microsoft.com/Start/2014/TaskbarLayout";
        var taskbarPins = taskbar.Descendants(tb + "TaskbarPinList").Single().Elements().ToList();
        Assert.Equal("Microsoft.Windows.Explorer", (string?)taskbarPins[0].Attribute("DesktopApplicationID"));
        Assert.Equal("Microsoft.OutlookForWindows_8wekyb3d8bbwe!Microsoft.OutlookforWindows", (string?)taskbarPins[1].Attribute("AppUserModelID"));
        Assert.EndsWith("Google Chrome.lnk", (string?)taskbarPins[2].Attribute("DesktopApplicationLinkPath"), StringComparison.Ordinal);
        Assert.Contains(payload.Registry, v => v is { Name: "LayoutXMLPath", Value: @"C:\Windows\OEM\TaskbarLayoutModification.xml" });
        Assert.Contains(payload.Registry, v => v is { Path: @"Microsoft\Windows\CurrentVersion\OEMInformation", Name: "Manufacturer", Value: "HomeLab IT" });
        var apps = XDocument.Parse(payload.DefaultAppsXml!).Root!.Elements().ToDictionary(e => (string)e.Attribute("Identifier")!, e => (string)e.Attribute("ProgId")!);
        Assert.Equal(("ChromeHTML", "MSEdgePDF"), (apps["https"], apps[".pdf"]));   // your own list wins over the PDF choice

        // The answer file: other accounts, keyboards, the wallpaper, and "*" until the PC fills in its name.
        var answer = await _admin.GetStringAsync($"/api/admin/imaging/images/{imageId}/autounattend.xml");
        Assert.Contains("<ComputerName>*</ComputerName>", answer, StringComparison.Ordinal);
        Assert.Contains("<InputLocale>en-US;1009:00011009</InputLocale>", answer, StringComparison.Ordinal);
        Assert.Contains("<Name>Kids</Name>", answer, StringComparison.Ordinal);
        Assert.Contains(@"<DesktopBackground>%WINDIR%\Web\Wallpaper\DeviceHaven\Home Lab.png</DesktopBackground>", answer, StringComparison.Ordinal);
        XDocument.Parse(answer);
    }

    [Fact]
    public void Pc_name_patterns_fill_in_the_serial_and_fit_windows_rules()
    {
        Assert.Null(ComputerNames.Check("FAM-{serial}"));
        Assert.Null(ComputerNames.Check("{rand}"));
        Assert.NotNull(ComputerNames.Check("FAM {serial}"));
        Assert.NotNull(ComputerNames.Check("FAM-{serial"));
        Assert.Equal("FAM-PF3ABC12", ComputerNames.Resolve("FAM-{serial}", "pf3abc12", []));
        Assert.Equal("FAM-6789ABCDEFG", ComputerNames.Resolve("FAM-{serial}", "VMware-56 4d 12 34 56 789abcdefg", []));   // the end of a long serial, 15 characters
        Assert.Equal("LAB-AABBCC", ComputerNames.Resolve("LAB-{mac}", null, ["00-11-22-AA-BB-CC"]));
        var noSerial = ComputerNames.Resolve("FAM-{serial}", "To be filled by O.E.M.", []);
        Assert.Matches("^FAM-[A-Z2-9]{6}$", noSerial);
        Assert.StartsWith("PC-", ComputerNames.Resolve("{serial}", "1234567", []), StringComparison.Ordinal);
        Assert.Equal("<ComputerName>FAM-1</ComputerName>", ComputerNames.Apply("<ComputerName>*</ComputerName>", "FAM-1"));

        Assert.True(ImageRules.IsImageFolder(@"ProgramData\Contoso"));
        Assert.True(ImageRules.IsImageFolder(@"Windows\Web\Wallpaper\Contoso"));
        Assert.False(ImageRules.IsImageFolder(@"C:\ProgramData"));
        Assert.False(ImageRules.IsImageFolder(@"ProgramData\..\Windows"));
        Assert.False(ImageRules.IsImageFolder(@"windows\system32\drivers"));
        Assert.False(ImageRules.IsImageFolder(""));
    }

    [Fact]
    public async Task A_prestaged_pc_installs_from_the_network_by_itself_with_its_name_group_and_model_drivers()
    {
        var (imageId, _, _, _) = await BuiltWithNetworkBootAsync();
        var group = (await (await _admin.PostAsJsonAsync("/api/admin/groups", new { name = "Laptops" })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
        // A driver pack for one model, and one for another.
        var dell = (await (await UploadAsync("/api/admin/imaging/drivers?fileName=latitude.zip", ZipOf("dell.inf"))).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var hp = (await (await UploadAsync("/api/admin/imaging/drivers?fileName=elitebook.zip", ZipOf("hp.inf"))).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await _admin.PutAsJsonAsync($"/api/admin/imaging/drivers/{dell}", new { name = "Latitude", models = new[] { "Latitude 5440" } })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _admin.PutAsJsonAsync($"/api/admin/imaging/drivers/{hp}", new { name = "EliteBook", models = new[] { "EliteBook 840" } })).StatusCode);
        var image = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging")).GetProperty("images")[0];
        await _admin.PutAsJsonAsync($"/api/admin/imaging/images/{imageId}", new
        {
            name = "Network PCs", sourceId = image.GetProperty("sourceId").GetGuid(), editionIndex = 2,
            settings = new
            {
                removeApps = Array.Empty<string>(), tweaks = Array.Empty<string>(), customRegistry = Array.Empty<object>(), disableFeatures = Array.Empty<string>(),
                driverIds = Array.Empty<Guid>(), modelDrivers = true,
                setup = new { adminName = "Tim", computerName = "FAM-{serial}", timeZone = "Mountain Standard Time", locale = "en-US", enroll = true, groupId = 1, enrollDays = 30 },
            },
        });

        // Pre-staged by serial: refused twice, and refused without a serial or address.
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync("/api/admin/imaging/prestaged", new { name = "X" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _admin.PostAsJsonAsync("/api/admin/imaging/prestaged", new { serial = "pf-3abc 12", name = "fam-dad", groupId = group, imageId })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.PostAsJsonAsync("/api/admin/imaging/prestaged", new { serial = "PF3ABC12" })).StatusCode);

        await _admin.PutAsJsonAsync("/api/admin/imaging/network", new { enabled = true, bootImageId = imageId });
        var hello = await (await _admin.PostAsJsonAsync("/api/boot/hello", new BootHello("Dell Inc.", "Latitude 5440 2-in-1", "PF3ABC12", ["A4-BB-6D-12-34-56"],
            [new BootDisk(0, "NVMe SSD", 512_000_000_000), new BootDisk(1, "USB stick", 0) with { SizeBytes = 8_000_000_000 }])))
            .Content.ReadFromJsonAsync(ProtocolJson.Default.BootHelloResponse);
        using var ask = new HttpRequestMessage(HttpMethod.Get, $"/api/boot/{hello!.SessionId}");
        ask.Headers.Add("X-Boot-Token", hello.Token);
        var plan = await (await _admin.SendAsync(ask)).Content.ReadFromJsonAsync(ProtocolJson.Default.BootPlan);
        Assert.Equal((BootStatus.Approved, 0), (plan!.Status, plan.DiskNumber));          // approved by itself: one disk big enough for Windows
        Assert.Contains("<ComputerName>FAM-DAD</ComputerName>", plan.AnswerFile, StringComparison.Ordinal);
        var pack = Assert.Single(plan.Drivers!);
        Assert.Equal(dell, pack.Id);
        using var get = new HttpRequestMessage(HttpMethod.Get, $"/api/boot/{hello.SessionId}/drivers/{dell}");
        get.Headers.Add("X-Boot-Token", hello.Token);
        Assert.Equal(pack.Sha256, Convert.ToHexStringLower(SHA256.HashData(await (await _admin.SendAsync(get)).Content.ReadAsByteArrayAsync())));
        using var other = new HttpRequestMessage(HttpMethod.Get, $"/api/boot/{hello.SessionId}/drivers/{hp}");
        other.Headers.Add("X-Boot-Token", hello.Token);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.SendAsync(other)).StatusCode);

        // Its install shows each stage the installer reports.
        foreach (var (step, pct) in new[] { ("Preparing the disk", 2), ("Downloading the image (40%)", 27), ("Downloading the image (45%)", 30), ("Installing Windows", 65), ("Adding drivers: Latitude", 88), ("Restarting into Windows", 100) })
        {
            using var report = new HttpRequestMessage(HttpMethod.Post, $"/api/boot/{hello.SessionId}/progress") { Content = JsonContent.Create(new BootProgress(step, pct), ProtocolJson.Default.BootProgress) };
            report.Headers.Add("X-Boot-Token", hello.Token);
            Assert.True((await _admin.SendAsync(report)).IsSuccessStatusCode);
        }
        var install = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging/installs")).EnumerateArray().Single();
        Assert.Equal(("network", "installing", 5), (install.GetProperty("how").GetString(), install.GetProperty("status").GetString(), install.GetProperty("stage").GetInt32()));
        Assert.Equal(("Latitude 5440 2-in-1", "PF3ABC12", "512 GB NVMe SSD"), (install.GetProperty("model").GetString(), install.GetProperty("serial").GetString(), install.GetProperty("disk").GetString()));

        // It enrols into the pre-staged group, with the image's steps (none here) and marked as installed.
        var code = System.Text.RegularExpressions.Regex.Match(plan.AnswerFile!, "/v EnrollmentCode /t REG_SZ /d \"([^\"]+)\"").Groups[1].Value;
        var pc = await (await _admin.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, "FAM-DAD", "Windows 11 Pro", "10.0.28000", "0.9.0")))
            .Content.ReadFromJsonAsync(ProtocolJson.Default.EnrollResponse);
        Assert.Equal(group, (await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/devices/{pc!.DeviceId}")).GetProperty("device").GetProperty("groupId").GetInt64());
        // The same install carries on: the enrolment joins it, and with no steps it's done.
        install = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging/installs")).EnumerateArray().Single();
        Assert.Equal(("done", pc.DeviceId), (install.GetProperty("status").GetString(), install.GetProperty("deviceId").GetGuid()));
        Assert.Equal(["Started from the network", "Windows PE started", "Pre-staged: installing without asking", "Preparing the disk", "Copying the image", "Adding drivers", "Windows setup", "Enrolled"],
            install.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("title").GetString()!).ToArray());
        Assert.All(install.GetProperty("events").EnumerateArray(), e => Assert.Equal("done", e.GetProperty("state").GetString()));

        // The USB drive carries the model packs and the pre-staged names.
        using var zip = new ZipArchive(new MemoryStream(await _admin.GetByteArrayAsync($"/api/admin/imaging/images/{imageId}/usb")));
        UsbPlan usb;
        using (var json = zip.GetEntry("DeviceHaven/usb.json")!.Open()) usb = (await JsonSerializer.DeserializeAsync(json, ProtocolJson.Default.UsbPlan))!;
        Assert.Equal("FAM-DAD", usb.Names!["PF3ABC12"]);
        Assert.Equal(2, usb.Drivers!.Count);
        Assert.NotNull(zip.GetEntry($"DeviceHaven/drivers/{dell:N}.zip"));
        Assert.True(ImageRules.ModelMatches("Latitude 5440 2-in-1", usb.Drivers.Single(d => d.Name == "Latitude").Models));
        Assert.False(ImageRules.ModelMatches("Latitude 5440", usb.Drivers.Single(d => d.Name == "EliteBook").Models));
    }

    [Fact]
    public async Task A_list_of_prestaged_pcs_is_checked_imported_and_followed_until_each_replaces_its_old_pc()
    {
        var (imageId, _, _, _) = await BuiltWithNetworkBootAsync();
        await _admin.PutAsJsonAsync("/api/admin/imaging/network", new { enabled = true, bootImageId = imageId });
        var imageName = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging")).GetProperty("images")[0].GetProperty("name").GetString();
        var office = (await (await _admin.PostAsJsonAsync("/api/admin/groups", new { name = "Office" })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
        var old = await EnrollAsync("OLD-DESK");

        // A spreadsheet's rows, with a heading, quotes and some mistakes.
        var list = $"""
            Serial,Name,Group,Image,Note,Replaces
            8HX2Q35,lap-0043,Office,{imageName},Order 4471,
            8HX2Q36,LAP-0044,office,,,
            A4:BB:6D:12:9F:01,FRONT-04,Nope,,,
            8HX2Q35,LAP-0045,,,,
            MXL4432KJ,DESK-0120,,,"Replacing the old desk, finally",old-desk
            PF3XK21B,bad name!,,,,
            PF3XK21C,,,,,NOT-A-PC
            """;
        async Task<JsonElement> Import(object body) => await (await _admin.PostAsJsonAsync("/api/admin/imaging/prestaged/import", body)).Content.ReadFromJsonAsync<JsonElement>();
        var check = await Import(new { text = list, preview = true });
        Assert.Equal((3, 4, 0), (check.GetProperty("good").GetInt32(), check.GetProperty("bad").GetInt32(), check.GetProperty("added").GetInt32()));
        var rows = check.GetProperty("rows").EnumerateArray().ToList();
        Assert.Equal(7, rows.Count);
        Assert.Equal(2, rows[0].GetProperty("line").GetInt32());   // lines as the file numbers them, after the heading
        Assert.Equal(("LAP-0043", "Office", imageName), (rows[0].GetProperty("name").GetString(), rows[0].GetProperty("group").GetString(), rows[0].GetProperty("image").GetString()));
        Assert.Contains("no group called Nope", rows[2].GetProperty("problem").GetString(), StringComparison.Ordinal);
        Assert.Contains("Listed twice (line 2", rows[3].GetProperty("problem").GetString(), StringComparison.Ordinal);
        Assert.Contains("isn't a PC name", rows[5].GetProperty("problem").GetString(), StringComparison.Ordinal);
        Assert.Contains("no enrolled PC called NOT-A-PC", rows[6].GetProperty("problem").GetString(), StringComparison.Ordinal);
        Assert.Empty((await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging/prestaged")).EnumerateArray());   // checking adds nothing

        // All or nothing, unless you say to leave out the rows with problems.
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync("/api/admin/imaging/prestaged/import", new { text = list, preview = false })).StatusCode);
        using (var viewer = _factory.CreateAdminClient(Security.Roles.Viewer))
            Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/admin/imaging/prestaged/import", new { text = list, preview = false, skipBad = true })).StatusCode);
        Assert.Equal(3, (await Import(new { text = list, preview = false, skipBad = true })).GetProperty("added").GetInt32());
        // Without a heading: serial or address, name. Rows with no group take the one chosen for the list.
        var plain = await Import(new { text = "C0-3E-BA-00-00-09\tKIOSK-1\n8HX2Q36\tAGAIN", preview = false, skipBad = true, groupId = office });
        Assert.Equal((1, 1), (plain.GetProperty("added").GetInt32(), plain.GetProperty("bad").GetInt32()));
        Assert.Contains("Already pre-staged as LAP-0044", plain.GetProperty("rows")[1].GetProperty("problem").GetString(), StringComparison.Ordinal);

        // An order lists a network address in its serial column: taken as the address.
        Assert.Equal(1, (await Import(new { text = "Serial,Name\n3C:52:82:4A:11:02,FRONT-04", preview = false })).GetProperty("added").GetInt32());
        var staged = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging/prestaged")).EnumerateArray().ToList();
        Assert.Equal(5, staged.Count);
        Assert.Equal(("3C52824A1102", JsonValueKind.Null), (staged.Single(p => p.GetProperty("name").GetString() == "FRONT-04").GetProperty("mac").GetString(),
            staged.Single(p => p.GetProperty("name").GetString() == "FRONT-04").GetProperty("serial").ValueKind));
        var lap = staged.Single(p => p.GetProperty("name").GetString() == "LAP-0043");
        Assert.Equal((office, imageId, "Order 4471"), (lap.GetProperty("groupId").GetInt64(), lap.GetProperty("imageId").GetGuid(), lap.GetProperty("note").GetString()));
        var desk = staged.Single(p => p.GetProperty("name").GetString() == "DESK-0120");
        Assert.Equal((old.DeviceId, "OLD-DESK", "Replacing the old desk, finally"), (desk.GetProperty("replaces").GetGuid(), desk.GetProperty("replacesName").GetString(), desk.GetProperty("note").GetString()));
        Assert.Equal("C03EBA000009", staged.Single(p => p.GetProperty("name").GetString() == "KIOSK-1").GetProperty("mac").GetString());
        Assert.All(staged, p => Assert.Equal("waiting", p.GetProperty("status").GetProperty("state").GetString()));

        // Live status: the laptop starts from the network and installs by itself.
        async Task<BootHelloResponse> Hello(string serial) =>
            (await (await _admin.PostAsJsonAsync("/api/boot/hello", new BootHello("Dell Inc.", "Latitude 7450", serial, ["11-22-33-44-55-66"], [new BootDisk(0, "NVMe", 512_000_000_000)])))
                .Content.ReadFromJsonAsync(ProtocolJson.Default.BootHelloResponse))!;
        async Task Report(BootHelloResponse h, string step, int pct)
        {
            using var m = new HttpRequestMessage(HttpMethod.Post, $"/api/boot/{h.SessionId}/progress") { Content = JsonContent.Create(new BootProgress(step, pct), ProtocolJson.Default.BootProgress) };
            m.Headers.Add("X-Boot-Token", h.Token);
            (await _admin.SendAsync(m)).EnsureSuccessStatusCode();
        }
        async Task<JsonElement> StatusOf(string name) => (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging/prestaged")).EnumerateArray()
            .Single(p => p.GetProperty("name").GetString() == name).GetProperty("status");
        var laptop = await Hello("8HX2Q35");
        await Report(laptop, "Downloading the image (40%)", 27);
        var st = await StatusOf("LAP-0043");
        Assert.Equal(("installing", "Copying the image"), (st.GetProperty("state").GetString(), st.GetProperty("detail").GetString()));
        Assert.Equal(JsonValueKind.String, st.GetProperty("installId").ValueKind);

        // The desk PC has no image, so it waits for you at network start.
        var newDesk = await Hello("MXL4432KJ");
        Assert.Equal("approval", (await StatusOf("DESK-0120")).GetProperty("state").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PostAsJsonAsync($"/api/admin/imaging/network/{newDesk.SessionId}/approve", new { imageId, diskNumber = 0 })).StatusCode);
        using var planRequest = new HttpRequestMessage(HttpMethod.Get, $"/api/boot/{newDesk.SessionId}");
        planRequest.Headers.Add("X-Boot-Token", newDesk.Token);
        var plan = (await (await _admin.SendAsync(planRequest)).Content.ReadFromJsonAsync(ProtocolJson.Default.BootPlan))!;
        Assert.Contains("<ComputerName>DESK-0120</ComputerName>", plan.AnswerFile, StringComparison.Ordinal);
        await Report(newDesk, "Restarting into Windows", 100);

        // It enrols and reports its serial: it takes the old desk's place (the old one is removed), and its entry shows what it became.
        var code = System.Text.RegularExpressions.Regex.Match(plan.AnswerFile!, "/v EnrollmentCode /t REG_SZ /d \"([^\"]+)\"").Groups[1].Value;
        var pc = (await (await _admin.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, "DESK-0120", "Windows 11 Pro", "10.0.28000", "0.9.0")))
            .Content.ReadFromJsonAsync(ProtocolJson.Default.EnrollResponse))!;
        var inventory = ServerSecurityTests.SampleInventory() with { Hostname = "DESK-0120", SerialNumber = "MXL4432KJ" };
        using (var m = new HttpRequestMessage(HttpMethod.Post, "/api/agent/checkin")
        {
            Content = JsonContent.Create(new CheckInRequest("0.9.0", DateTimeOffset.UtcNow, "h", inventory), ProtocolJson.Default.CheckInRequest),
        })
        {
            m.Headers.Authorization = new("Bearer", pc.DeviceToken);
            (await _admin.SendAsync(m)).EnsureSuccessStatusCode();
        }
        Assert.True((await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/devices/{old.DeviceId}")).GetProperty("device").GetProperty("revoked").GetBoolean());
        st = await StatusOf("DESK-0120");
        Assert.Equal(("installed", pc.DeviceId, "DESK-0120"), (st.GetProperty("state").GetString(), st.GetProperty("deviceId").GetGuid(), st.GetProperty("deviceName").GetString()));

        // Replacing a PC that isn't enrolled is refused.
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync("/api/admin/imaging/prestaged", new { serial = "ZZZ999", replaces = old.DeviceId })).StatusCode);
    }

    private static byte[] ZipOf(string file)
    {
        var buffer = new MemoryStream();
        using (var z = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            using (var w = new StreamWriter(z.CreateEntry($"drivers/{file}").Open())) w.Write("[Version]");
        return buffer.ToArray();
    }

    [Fact]
    public async Task A_new_pc_works_through_the_images_steps_in_order_and_can_be_retried_or_skipped()
    {
        var sourceId = (await SourceAsync()).GetProperty("id").GetGuid();
        var library = ScriptLibrary.Items[0];
        object Body(object steps, object? domain = null, string? domainPassword = null) => new
        {
            name = "Steps", sourceId, editionIndex = 2, adminPassword = "a long password", domainPassword,
            settings = new
            {
                removeApps = Array.Empty<string>(), tweaks = Array.Empty<string>(), customRegistry = Array.Empty<object>(), disableFeatures = Array.Empty<string>(),
                driverIds = Array.Empty<Guid>(), afterSteps = steps,
                setup = new { adminName = "Tim", timeZone = "Mountain Standard Time", locale = "en-US", enroll = true, groupId = 1, enrollDays = 30, domain },
            },
        };
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync("/api/admin/imaging/images", Body(new[] { new { kind = "package", @ref = Guid.NewGuid().ToString() } }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync("/api/admin/imaging/images", Body(new[] { new { kind = "capability", @ref = "bad name!" } }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync("/api/admin/imaging/images",
            Body(Array.Empty<object>(), new { name = "corp.example.com", username = "joiner" }))).StatusCode);   // no password
        var steps = new object[]
        {
            new { kind = "library", @ref = library.Id },
            new { kind = "capability", @ref = "OpenSSH.Server~~~~0.0.1.0", continueOnError = true },
            new { kind = "restart" },
        };
        var created = await _admin.PostAsJsonAsync("/api/admin/imaging/images",
            Body(steps, new { name = "corp.example.com", username = "joiner", organizationalUnit = "OU=PCs,DC=corp,DC=example,DC=com" }, "Join secret 1"));
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var imageId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var store = _factory.Services.GetRequiredService<Store>();
        var dp = _factory.Services.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>();

        // The answer file joins the domain; its code is tied to the image, so a PC enrolling with it starts the steps.
        var answer = Endpoints.ImagingEndpoints.AnswerFile(store.GetImage(imageId)!, store.GetSource(sourceId)!, store, dp,
            _factory.Services.GetRequiredService<Security.CertificateProvider>(), _factory.Services.GetRequiredService<ServerAddresses>()).Xml;
        Assert.Contains("<JoinDomain>corp.example.com</JoinDomain>", answer, StringComparison.Ordinal);
        Assert.Contains("<MachineObjectOU>OU=PCs,DC=corp,DC=example,DC=com</MachineObjectOU>", answer, StringComparison.Ordinal);
        Assert.Contains("<Password>Join secret 1</Password>", answer, StringComparison.Ordinal);
        Assert.DoesNotContain("Join secret 1", await _admin.GetStringAsync($"/api/admin/imaging/images/{imageId}/autounattend.xml"), StringComparison.Ordinal);
        var code = System.Text.RegularExpressions.Regex.Match(answer, "/v EnrollmentCode /t REG_SZ /d \"([^\"]+)\"").Groups[1].Value;
        var pc = await (await _admin.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, "NEW-PC", "Windows 11 Pro", "10.0.28000", "0.9.0")))
            .Content.ReadFromJsonAsync(ProtocolJson.Default.EnrollResponse);
        var token = pc!.DeviceToken;

        async Task<IReadOnlyList<AgentCommand>> CheckIn(params CommandResult[] results)
        {
            using var m = new HttpRequestMessage(HttpMethod.Post, "/api/agent/checkin")
            {
                Content = JsonContent.Create(new CheckInRequest("0.9.0", DateTimeOffset.UtcNow, null, null) { Results = results }, ProtocolJson.Default.CheckInRequest),
            };
            m.Headers.Authorization = new("Bearer", token);
            return (await (await _admin.SendAsync(m)).Content.ReadFromJsonAsync(ProtocolJson.Default.CheckInResponse))!.Commands;
        }
        async Task<JsonElement> Run() => (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging/setup-runs")).EnumerateArray().Single();

        // 1. The ready-made script; nothing else until it's done.
        var first = Assert.Single(await CheckIn(), c => c.Kind == CommandKinds.RunScript);
        Assert.Contains(library.Title, first.PayloadJson, StringComparison.Ordinal);
        Assert.DoesNotContain(await CheckIn(), c => c.Kind == CommandKinds.RunScript);
        // It fails: the run stops there. Trying again sends it again.
        var none = await CheckIn(new CommandResult(first.Id, false, "Access denied", DateTimeOffset.UtcNow));
        Assert.Empty(none);
        Assert.Equal(("failed", 0), ((await Run()).GetProperty("status").GetString(), (await Run()).GetProperty("current").GetInt32()));
        // It's one install, from a USB drive (no network start came before it), stopped on its first step with what the PC said.
        var install = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging/installs")).EnumerateArray().Single();
        var installId = install.GetProperty("id").GetGuid();
        Assert.Equal(("usb", "failed", 7), (install.GetProperty("how").GetString(), install.GetProperty("status").GetString(), install.GetProperty("stage").GetInt32()));
        Assert.Equal(["Installed from a USB drive", "Enrolled", "Apps and steps: stopped on step 1 of 3"],
            install.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("title").GetString()!).ToArray());
        var detail = await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/imaging/installs/{installId}");
        Assert.Equal("Access denied", detail.GetProperty("run").GetProperty("steps")[0].GetProperty("output").GetString());
        Assert.Equal("NEW-PC", detail.GetProperty("device").GetProperty("hostname").GetString());
        Assert.Contains("Access denied", await _admin.GetStringAsync($"/api/admin/imaging/installs/{installId}/steps/0/output"), StringComparison.Ordinal);
        // Try again from the install.
        Assert.Equal(HttpStatusCode.OK, (await _admin.PostAsync($"/api/admin/imaging/installs/{installId}/retry", null)).StatusCode);
        Assert.Equal("installing", (await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/imaging/installs/{installId}")).GetProperty("install").GetProperty("status").GetString());
        var again = Assert.Single(await CheckIn(), c => c.Kind == CommandKinds.RunScript);
        // 2. Done: the capability step, which may fail and carry on.
        var capability = Assert.Single(await CheckIn(new CommandResult(again.Id, true, "Cleaned", DateTimeOffset.UtcNow)), c => c.Kind == CommandKinds.RunScript);
        Assert.Contains("Add-WindowsCapability", capability.PayloadJson, StringComparison.Ordinal);
        // 3. It fails, and the restart follows.
        Assert.Single(await CheckIn(new CommandResult(capability.Id, false, "No Windows Update", DateTimeOffset.UtcNow)), c => c.Kind == CommandKinds.RequestRestart);
        var run = await Run();
        Assert.Equal(["done", "failed", "running"], run.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("status").GetString()!).ToArray());
        // Skipping the restart finishes the setup.
        Assert.Equal(HttpStatusCode.OK, (await _admin.PostAsync($"/api/admin/imaging/installs/{installId}/skip", null)).StatusCode);
        Assert.Equal("done", (await Run()).GetProperty("status").GetString());
        Assert.Contains("imaging.setup_done", await _admin.GetStringAsync("/api/admin/audit"), StringComparison.Ordinal);
        install = (await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/imaging/installs/{installId}")).GetProperty("install");
        Assert.Equal(("done", "Done, 1 step skipped"), (install.GetProperty("status").GetString(), install.GetProperty("detail").GetString()));
        Assert.NotEqual(JsonValueKind.Null, install.GetProperty("finishedAt").ValueKind);

        // Windows setup's logs, read from the PC at its next check-in.
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.GetAsync($"/api/admin/imaging/installs/{installId}/setup-logs")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _admin.PostAsync($"/api/admin/imaging/installs/{installId}/setup-logs", null)).StatusCode);
        var read = Assert.Single(await CheckIn(), c => c.Kind == CommandKinds.RunScript);
        Assert.Contains("setuperr.log", read.PayloadJson, StringComparison.Ordinal);
        await CheckIn(new CommandResult(read.Id, true, "exit 0", DateTimeOffset.UtcNow, Output: "===== setuperr.log =====\nError 0x80070005"));
        Assert.Contains("Error 0x80070005", await _admin.GetStringAsync($"/api/admin/imaging/installs/{installId}/setup-logs"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Earlier_builds_are_kept_and_an_image_can_go_back_to_one()
    {
        var sourceId = (await SourceAsync()).GetProperty("id").GetGuid();
        var imageId = (await (await _admin.PostAsJsonAsync("/api/admin/imaging/images",
            new { name = "Versions", sourceId, editionIndex = 2, settings = Settings(), adminPassword = "a long password" })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var pc = await EnrollAsync();
        async Task<byte[]> Build()
        {
            await _admin.PostAsJsonAsync($"/api/admin/imaging/images/{imageId}/build", new { deviceId = pc.DeviceId });
            var (_, payload) = await TakeBuildAsync(pc);
            var wim = RandomNumberGenerator.GetBytes(2000);
            var file = await (await _admin.SendAsync(AsBuilder(HttpMethod.Put, $"/api/agent/imaging/{imageId}/output/install.wim", pc, payload.Token, new ByteArrayContent(wim))))
                .Content.ReadFromJsonAsync(ProtocolJson.Default.ImageOutputFile);
            await _admin.SendAsync(AsBuilder(HttpMethod.Post, $"/api/agent/imaging/{imageId}/done", pc, payload.Token,
                JsonContent.Create(new ImageBuildDone(true, "Built", [file!]), ProtocolJson.Default.ImageBuildDone)));
            return wim;
        }
        async Task<byte[]> UsbWim()
        {
            using var zip = new ZipArchive(new MemoryStream(await _admin.GetByteArrayAsync($"/api/admin/imaging/images/{imageId}/usb")));
            using var wim = new MemoryStream();
            await zip.GetEntry("sources/install.wim")!.Open().CopyToAsync(wim);
            return wim.ToArray();
        }
        var first = await Build();
        Assert.Empty(await _admin.GetFromJsonAsync<JsonElement[]>($"/api/admin/imaging/images/{imageId}/versions") ?? []);
        var second = await Build();
        var third = await Build();
        // One earlier build is kept (the default): the second. The first is gone.
        var versions = await _admin.GetFromJsonAsync<JsonElement[]>($"/api/admin/imaging/images/{imageId}/versions");
        Assert.Equal(2, Assert.Single(versions!).GetProperty("version").GetInt32());
        Assert.Equal(third, await UsbWim());

        Assert.Equal(HttpStatusCode.OK, (await _admin.PostAsync($"/api/admin/imaging/images/{imageId}/versions/2/use", null)).StatusCode);
        Assert.Equal(second, await UsbWim());
        var image = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging")).GetProperty("images")[0];
        Assert.Equal((2, 3), (image.GetProperty("activeVersion").GetInt32(), image.GetProperty("builtVersion").GetInt32()));
        // The newest is now the earlier one, so it can be switched back.
        Assert.Equal(3, Assert.Single((await _admin.GetFromJsonAsync<JsonElement[]>($"/api/admin/imaging/images/{imageId}/versions"))!).GetProperty("version").GetInt32());
        Assert.Equal(HttpStatusCode.OK, (await _admin.PostAsync($"/api/admin/imaging/images/{imageId}/versions/3/use", null)).StatusCode);
        Assert.Equal(third, await UsbWim());
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.PostAsync($"/api/admin/imaging/images/{imageId}/versions/1/use", null)).StatusCode);
    }

    [Fact]
    public async Task Images_rebuild_once_a_month_after_patch_tuesday()
    {
        Assert.Equal(new DateOnly(2026, 11, 10), ImageRebuilder.PatchTuesday(2026, 11));
        Assert.Equal(new DateOnly(2026, 12, 8), ImageRebuilder.PatchTuesday(2026, 12));
        Assert.Equal(new DateOnly(2027, 2, 9), ImageRebuilder.PatchTuesday(2027, 2));

        var sourceId = (await SourceAsync()).GetProperty("id").GetGuid();
        var pc = await EnrollAsync();
        object Body(object? rebuild) => new
        {
            name = "Monthly", sourceId, editionIndex = 2, adminPassword = "a long password",
            settings = new
            {
                removeApps = Array.Empty<string>(), tweaks = Array.Empty<string>(), customRegistry = Array.Empty<object>(), disableFeatures = Array.Empty<string>(),
                driverIds = Array.Empty<Guid>(), rebuild,
                setup = new { adminName = "Tim", timeZone = "Mountain Standard Time", locale = "en-US", enroll = true, groupId = 1, enrollDays = 30 },
            },
        };
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync("/api/admin/imaging/images", Body(new { builderId = Guid.NewGuid() }))).StatusCode);
        var imageId = (await (await _admin.PostAsJsonAsync("/api/admin/imaging/images", Body(new { builderId = pc.DeviceId, daysAfterPatchTuesday = 2 })))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var rebuilder = _factory.Services.GetRequiredService<ImageRebuilder>();
        var store = _factory.Services.GetRequiredService<Store>();

        // 25 November: November's was due on the 12th and it has never been built, so it builds now.
        rebuilder.RunDue();
        Assert.Equal("building", store.GetImage(imageId)!.Status);
        var (_, payload) = await TakeBuildAsync(pc);
        await _admin.SendAsync(AsBuilder(HttpMethod.Post, $"/api/agent/imaging/{imageId}/done", pc, payload.Token,
            JsonContent.Create(new ImageBuildDone(false, "No space", []), ProtocolJson.Default.ImageBuildDone)));
        // It failed: not tried again this month.
        rebuilder.RunDue();
        Assert.NotEqual("building", store.GetImage(imageId)!.Status);
        // December's is due on the 10th.
        _factory.Time.SetUtcNow(new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.Zero));
        rebuilder.RunDue();
        Assert.NotEqual("building", store.GetImage(imageId)!.Status);
        _factory.Time.SetUtcNow(new DateTimeOffset(2026, 12, 10, 11, 0, 0, TimeSpan.Zero));
        rebuilder.RunDue();
        Assert.Equal("building", store.GetImage(imageId)!.Status);
    }

    [Fact]
    public async Task A_reference_pc_is_prepared_then_captured_over_the_network_into_a_windows_source()
    {
        var (imageId, _, _, _) = await BuiltWithNetworkBootAsync();
        var isoId = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging")).GetProperty("images")[0].GetProperty("sourceId").GetGuid();
        var pc = await EnrollAsync("REFERENCE");
        using (var m = new HttpRequestMessage(HttpMethod.Post, "/api/agent/checkin")
        {
            Content = JsonContent.Create(new CheckInRequest("0.9.0", DateTimeOffset.UtcNow, "x", ServerSecurityTests.SampleInventory()), ProtocolJson.Default.CheckInRequest),
        })
        {
            m.Headers.Authorization = new("Bearer", pc.Token);
            (await _admin.SendAsync(m)).EnsureSuccessStatusCode();
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync($"/api/admin/devices/{pc.DeviceId}/capture", new { sourceId = isoId, confirm = "wrong" })).StatusCode);
        var started = await _admin.PostAsJsonAsync($"/api/admin/devices/{pc.DeviceId}/capture", new { sourceId = isoId, confirm = "office-pc-01" });
        Assert.True(started.IsSuccessStatusCode, await started.Content.ReadAsStringAsync());
        var (job, _) = (await TakeCommandsAsync(pc)) is var cmds ? (cmds.Single(c => c.Kind == CommandKinds.RunScript), 0) : default;
        Assert.Contains("sysprep.exe", job.PayloadJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("/generalize", job.PayloadJson, StringComparison.Ordinal);

        // It starts from the network: it's told to capture, not install.
        await _admin.PutAsJsonAsync("/api/admin/imaging/network", new { enabled = true, bootImageId = imageId });
        var hello = await (await _admin.PostAsJsonAsync("/api/boot/hello", new BootHello("Dell Inc.", "OptiPlex 7020", "ABC1234", ["A4-BB-6D-12-34-56"], [new BootDisk(0, "SSD", 512_000_000_000)])))
            .Content.ReadFromJsonAsync(ProtocolJson.Default.BootHelloResponse);
        HttpRequestMessage AsPc(HttpMethod method, string url, HttpContent? content = null)
        {
            var r = new HttpRequestMessage(method, url) { Content = content };
            r.Headers.Add("X-Boot-Token", hello!.Token);
            return r;
        }
        var plan = await (await _admin.SendAsync(AsPc(HttpMethod.Get, $"/api/boot/{hello!.SessionId}"))).Content.ReadFromJsonAsync(ProtocolJson.Default.BootPlan);
        Assert.Equal(BootStatus.Capture, plan!.Status);
        Assert.Null(plan.AnswerFile);

        // The capture arrives in pieces; a wrong offset is told where to carry on.
        var wim = FakeWim();
        var half = wim.Length / 2;
        Assert.Equal(HttpStatusCode.OK, (await _admin.SendAsync(AsPc(HttpMethod.Put, $"/api/boot/{hello.SessionId}/capture?offset=0", new ByteArrayContent(wim[..half])))).StatusCode);
        var wrong = await _admin.SendAsync(AsPc(HttpMethod.Put, $"/api/boot/{hello.SessionId}/capture?offset=0", new ByteArrayContent(wim[half..])));
        Assert.Equal(HttpStatusCode.Conflict, wrong.StatusCode);
        Assert.Equal(half, (await wrong.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("received").GetInt64());
        Assert.Equal(HttpStatusCode.OK, (await _admin.SendAsync(AsPc(HttpMethod.Put, $"/api/boot/{hello.SessionId}/capture?offset={half}", new ByteArrayContent(wim[half..])))).StatusCode);
        var finished = await _admin.SendAsync(AsPc(HttpMethod.Post, $"/api/boot/{hello.SessionId}/capture/done",
            JsonContent.Create(new CaptureDone(wim.Length, Convert.ToHexStringLower(SHA256.HashData(wim))), ProtocolJson.Default.CaptureDone)));
        Assert.Equal(HttpStatusCode.NoContent, finished.StatusCode);

        // A new Windows source: its editions read from the capture; images built from it get the captured file.
        var overview = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging");
        var captured = overview.GetProperty("sources").EnumerateArray().Single(x => x.GetProperty("name").GetString()!.StartsWith("Captured: OFFICE-PC-01", StringComparison.Ordinal));
        Assert.Equal("done", overview.GetProperty("captures")[0].GetProperty("status").GetString());
        var capturedId = captured.GetProperty("id").GetGuid();
        var image = (await (await _admin.PostAsJsonAsync("/api/admin/imaging/images",
            new { name = "From the reference PC", sourceId = capturedId, editionIndex = 2, settings = Settings(), adminPassword = "a long password" }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var builder = await EnrollAsync("BUILDER2");
        await _admin.PostAsJsonAsync($"/api/admin/imaging/images/{image}/build", new { deviceId = builder.DeviceId });
        var (_, payload) = await TakeBuildAsync(builder);
        Assert.Equal("install.wim", payload.SourceFile);
        var source = await (await _admin.SendAsync(AsBuilder(HttpMethod.Get, $"/api/agent/imaging/{image}/source", builder, payload.Token))).Content.ReadAsByteArrayAsync();
        Assert.Equal(wim, source);
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.DeleteAsync($"/api/admin/imaging/sources/{isoId}")).StatusCode);   // the capture uses its boot files
    }

    [Fact]
    public async Task Steps_with_conditions_run_only_on_the_pcs_they_are_for_and_first_sign_in_commands_are_set_up_first()
    {
        var sourceId = (await SourceAsync()).GetProperty("id").GetGuid();
        var library = ScriptLibrary.Items[0];
        object Body(object steps, object signIn) => new
        {
            name = "Phases", sourceId, editionIndex = 2, adminPassword = "a long password",
            settings = new
            {
                removeApps = Array.Empty<string>(), tweaks = Array.Empty<string>(), customRegistry = Array.Empty<object>(), disableFeatures = Array.Empty<string>(),
                driverIds = Array.Empty<Guid>(), afterSteps = steps, firstSignIn = signIn,
                setup = new { adminName = "Tim", timeZone = "Mountain Standard Time", locale = "en-US", enroll = true, groupId = 1, enrollDays = 30 },
            },
        };
        var none = Array.Empty<object>();
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync("/api/admin/imaging/images", Body(new[] { new { kind = "restart", when = new { kind = "tuesdays" } } }, none))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync("/api/admin/imaging/images", Body(new[] { new { kind = "restart", when = new { kind = "name", value = "bad name!" } } }, none))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync("/api/admin/imaging/images", Body(new[] { new { kind = "restart", when = new { kind = "model", value = " , " } } }, none))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync("/api/admin/imaging/images", Body(none, new[] { new { name = "Empty", command = " " } }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync("/api/admin/imaging/images", Body(new[] { new { kind = "signin" } }, none))).StatusCode);

        var steps = new object[]
        {
            new { kind = "library", @ref = library.Id, when = new { kind = "laptop" } },
            new { kind = "bitlocker", when = new { kind = "tpm" } },
            new { kind = "capability", @ref = "OpenSSH.Server~~~~0.0.1.0", when = new { kind = "model", value = "Latitude, optiplex" } },
            new { kind = "restart", when = new { kind = "name", value = "NEW-" } },
        };
        var signIn = new object[]
        {
            new { name = "Map the shared drives", command = @"net use S: \\files\shared" },
            new { name = "Laptop power plan", command = "powercfg /setactive SCHEME_BALANCED", when = new { kind = "laptop" } },
        };
        var created = await _admin.PostAsJsonAsync("/api/admin/imaging/images", Body(steps, signIn));
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var imageId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var store = _factory.Services.GetRequiredService<Store>();
        var dp = _factory.Services.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>();
        var answer = Endpoints.ImagingEndpoints.AnswerFile(store.GetImage(imageId)!, store.GetSource(sourceId)!, store, dp,
            _factory.Services.GetRequiredService<Security.CertificateProvider>(), _factory.Services.GetRequiredService<ServerAddresses>()).Xml;
        var code = System.Text.RegularExpressions.Regex.Match(answer, "/v EnrollmentCode /t REG_SZ /d \"([^\"]+)\"").Groups[1].Value;

        async Task<(string Token, Func<InventorySnapshot?, CommandResult[], Task<IReadOnlyList<AgentCommand>>> CheckIn)> Enrol(string host)
        {
            var pc = await (await _admin.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, host, "Windows 11 Pro", "10.0.28000", "0.9.0")))
                .Content.ReadFromJsonAsync(ProtocolJson.Default.EnrollResponse);
            return (pc!.DeviceToken, async (inventory, results) =>
            {
                using var m = new HttpRequestMessage(HttpMethod.Post, "/api/agent/checkin")
                {
                    Content = JsonContent.Create(new CheckInRequest("0.9.0", DateTimeOffset.UtcNow, inventory is null ? null : "h1", inventory) { Results = results }, ProtocolJson.Default.CheckInRequest),
                };
                m.Headers.Authorization = new("Bearer", pc.DeviceToken);
                return (await (await _admin.SendAsync(m)).Content.ReadFromJsonAsync(ProtocolJson.Default.CheckInResponse))!.Commands;
            });
        }
        static string Script(AgentCommand c) => JsonSerializer.Deserialize(c.PayloadJson!, ProtocolJson.Default.ScriptPayload)!.Body;
        static string FromB64(string script) => Encoding.UTF8.GetString(Convert.FromBase64String(
            System.Text.RegularExpressions.Regex.Match(script, @"FromBase64String\('([^']+)'\)").Groups[1].Value));

        // A desktop OptiPlex with no TPM reported, named NEW-PC.
        var (_, desk) = await Enrol("NEW-PC");
        var setUp = Assert.Single(await desk(ServerSecurityTests.SampleInventory() with { Hostname = "NEW-PC" }, []), c => c.Kind == CommandKinds.RunScript);
        var outer = Script(setUp);
        Assert.Contains(@"Active Setup\Installed Components\DeviceHaven-FirstSignIn", outer, StringComparison.Ordinal);
        Assert.Contains("StubPath", outer, StringComparison.Ordinal);
        Assert.DoesNotContain("param(", outer, StringComparison.OrdinalIgnoreCase);
        var perUser = FromB64(outer);
        Assert.Contains("Run-Command 'Map the shared drives'", perUser, StringComparison.Ordinal);
        Assert.DoesNotContain("Laptop power plan", perUser, StringComparison.Ordinal);   // laptops only
        var mapped = System.Text.RegularExpressions.Regex.Match(perUser, "Run-Command 'Map the shared drives' '([^']+)'").Groups[1].Value;
        Assert.Equal(@"net use S: \\files\shared", Encoding.UTF8.GetString(Convert.FromBase64String(mapped)));

        // Laptop-only and TPM-only steps are skipped; the model matches, so its step runs; then the name matches, so it restarts.
        var next = Assert.Single(await desk(null, [new CommandResult(setUp.Id, true, "ok", DateTimeOffset.UtcNow)]), c => c.Kind == CommandKinds.RunScript);
        Assert.Contains("OpenSSH.Server", Script(next), StringComparison.Ordinal);
        var restart = Assert.Single(await desk(null, [new CommandResult(next.Id, true, "ok", DateTimeOffset.UtcNow)]));
        Assert.Equal(CommandKinds.RequestRestart, restart.Kind);
        var run = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging/setup-runs")).EnumerateArray().Single();
        var states = run.GetProperty("steps").EnumerateArray().Select(x => (x.GetProperty("status").GetString(), x.GetProperty("message").GetString())).ToList();
        Assert.Equal("done", states[0].Item1);
        Assert.Equal(("skipped", "Not for this PC: Laptops only."), states[1]);
        Assert.Equal(("skipped", "Not for this PC: Has a TPM."), states[2]);
        Assert.Equal(("done", "running"), (states[3].Item1, states[4].Item1));
        Assert.Equal("NEW-", run.GetProperty("steps")[4].GetProperty("when").GetProperty("value").GetString());

        // A PC that hasn't said what it is: a step with a condition waits for its inventory, then gives up and is skipped.
        var (_, quiet) = await Enrol("OTHER-PC");
        var setUp2 = Assert.Single(await quiet(null, []), c => c.Kind == CommandKinds.RunScript);   // first sign-in has a step for every PC
        Assert.Empty(await quiet(null, [new CommandResult(setUp2.Id, true, "ok", DateTimeOffset.UtcNow)]));
        _factory.Time.Advance(TimeSpan.FromMinutes(31));
        Assert.Empty(await quiet(null, []));   // library, BitLocker and the capability skipped; the name doesn't match either
        var quietRun = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging/setup-runs")).EnumerateArray().Single(r => r.GetProperty("hostname").GetString() == "OTHER-PC");
        Assert.Equal("done", quietRun.GetProperty("status").GetString());
        Assert.StartsWith("Skipped: the PC hadn't said what it is", quietRun.GetProperty("steps")[1].GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reinstalling_keeping_files_sends_the_agent_back_with_a_new_code_and_keeps_the_pc_makers_reset_steps()
    {
        var pc = await EnrollAsync("FAMILY-PC");
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync($"/api/admin/devices/{pc.DeviceId}/refresh", new { confirm = "nope" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PostAsJsonAsync($"/api/admin/devices/{pc.DeviceId}/refresh", new { confirm = "family-pc" })).StatusCode);
        var job = Assert.Single(await TakeCommandsAsync(pc), c => c.Kind == CommandKinds.Refresh);
        var payload = JsonSerializer.Deserialize(job.PayloadJson!, ProtocolJson.Default.RefreshPayload)!;
        Assert.Equal("0.9.0", payload.AgentVersion);
        // The code enrols the reinstalled PC again, once.
        Assert.Equal(HttpStatusCode.OK, (await _admin.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(payload.EnrollCode, "FAMILY-PC", "Windows 11", "10.0.26200", "0.9.0"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _admin.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(payload.EnrollCode, "OTHER", "Windows 11", "10.0.26200", "0.9.0"))).StatusCode);

        // The PC maker's own reset steps stay; DeviceHaven's is added once.
        var config = Path.Combine(_temp, "ResetConfig.xml");
        await File.WriteAllTextAsync(config, "<Reset><Run Phase=\"FactoryReset_AfterImageApply\"><Path>Dell\\restore.cmd</Path><Duration>5</Duration></Run></Reset>");
        DeviceHaven.Agent.WindowsLostDevice.AddResetStep(config);
        DeviceHaven.Agent.WindowsLostDevice.AddResetStep(config);
        var runs = XDocument.Load(config).Root!.Elements("Run").ToList();
        Assert.Equal(2, runs.Count);
        Assert.Equal(("BasicReset_AfterImageApply", @"DeviceHaven\after-reset.cmd"), ((string)runs[1].Attribute("Phase")!, (string)runs[1].Element("Path")!));
    }

    [Fact]
    public async Task Picked_options_need_no_typing_and_become_files_defaults_and_steps()
    {
        var sourceId = (await SourceAsync()).GetProperty("id").GetGuid();
        object Body(object look, object steps, string[]? tweaks = null) => new
        {
            name = "Picked", sourceId, editionIndex = 2, adminPassword = "a long password",
            settings = new
            {
                removeApps = Array.Empty<string>(), tweaks = tweaks ?? Array.Empty<string>(), customRegistry = Array.Empty<object>(),
                disableFeatures = new[] { "WorkFolders-Client" }, enableFeatures = new[] { "Containers-DisposableClientVM" },
                driverIds = Array.Empty<Guid>(), look, afterSteps = steps,
                setup = new { adminName = "Tim", timeZone = "Mountain Standard Time", locale = "en-US", enroll = true, groupId = 1, enrollDays = 30 },
            },
        };
        async Task<string> Refused(object body)
        {
            var r = await _admin.PostAsJsonAsync("/api/admin/imaging/images", body);
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString()!;
        }
        Assert.Contains("Choose the app", await Refused(Body(new { }, new[] { new { kind = "app", @ref = (string?)null } })), StringComparison.Ordinal);
        Assert.Contains("isn't a winget app ID", await Refused(Body(new { }, new[] { new { kind = "app", @ref = (string?)"not an id!" } })), StringComparison.Ordinal);
        Assert.Contains("https://", await Refused(Body(new { desktopLinks = new[] { new { name = "Help", url = "ftp://x" } } }, Array.Empty<object>())), StringComparison.Ordinal);
        Assert.Contains("shortcut name", await Refused(Body(new { desktopLinks = new[] { new { name = "a/b", url = "https://x.com" } } }, Array.Empty<object>())), StringComparison.Ordinal);

        // Any winget app, even one not in the catalog; BitLocker; VLC for media; a website shortcut; new settings.
        var created = await _admin.PostAsJsonAsync("/api/admin/imaging/images", Body(
            new { mediaApp = "vlc", desktopLinks = new[] { new { name = "Family help", url = "https://help.example.com" } } },
            new object[] { new { kind = "app", @ref = "VideoLAN.VLC" }, new { kind = "bitlocker" } },
            ["end-task", "edge-no-first-run", "lan-update-sharing"]));
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var imageId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var overview = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging");
        Assert.Contains(overview.GetProperty("featuresOn").EnumerateArray(), f => f.GetProperty("name").GetString() == "Containers-DisposableClientVM");
        Assert.Contains(overview.GetProperty("stepChoices").GetProperty("apps").EnumerateArray(), a => a.GetProperty("id").GetString() == "Google.Chrome");

        var pc = await EnrollAsync();
        await _admin.PostAsJsonAsync($"/api/admin/imaging/images/{imageId}/build", new { deviceId = pc.DeviceId });
        var (_, payload) = await TakeBuildAsync(pc);
        var link = Assert.Single(payload.TextFiles!);
        Assert.Equal((@"Users\Public\Desktop\Family help.url", "[InternetShortcut]\r\nURL=https://help.example.com\r\n"), (link.Path, link.Content));
        Assert.Contains("ProgId=\"VLC.mp4\"", payload.DefaultAppsXml, StringComparison.Ordinal);
        Assert.Contains(payload.Registry, v => v is { Name: "TaskbarEndTask", Value: "1" });
        Assert.Contains(payload.Registry, v => v is { Name: "HideFirstRunExperience", Value: "1" });
        Assert.Contains(payload.Registry, v => v is { Name: "DODownloadMode", Value: "1" });

        // The steps: the app installs by its winget ID, then BitLocker turns on.
        var store = _factory.Services.GetRequiredService<Store>();
        var dp = _factory.Services.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>();
        var answer = Endpoints.ImagingEndpoints.AnswerFile(store.GetImage(imageId)!, store.GetSource(sourceId)!, store, dp,
            _factory.Services.GetRequiredService<Security.CertificateProvider>(), _factory.Services.GetRequiredService<ServerAddresses>()).Xml;
        var code = System.Text.RegularExpressions.Regex.Match(answer, "/v EnrollmentCode /t REG_SZ /d \"([^\"]+)\"").Groups[1].Value;
        var newPc = await (await _admin.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, "NEW-PC", "Windows 11 Pro", "10.0.28000", "0.9.0")))
            .Content.ReadFromJsonAsync(ProtocolJson.Default.EnrollResponse);
        var asPc = new Pc(newPc!.DeviceId, newPc.DeviceToken);
        var install = Assert.Single(await TakeCommandsAsync(asPc), c => c.Kind == CommandKinds.InstallApps);
        Assert.Contains("VideoLAN.VLC", install.PayloadJson, StringComparison.Ordinal);
        using (var m = new HttpRequestMessage(HttpMethod.Post, "/api/agent/checkin")
        {
            Content = JsonContent.Create(new CheckInRequest("0.9.0", DateTimeOffset.UtcNow, null, null) { Results = [new CommandResult(install.Id, true, "ok", DateTimeOffset.UtcNow)] },
                ProtocolJson.Default.CheckInRequest),
        })
        {
            m.Headers.Authorization = new("Bearer", asPc.Token);
            var next = (await (await _admin.SendAsync(m)).Content.ReadFromJsonAsync(ProtocolJson.Default.CheckInResponse))!.Commands;
            Assert.Contains("Enable-BitLocker", Assert.Single(next, c => c.Kind == CommandKinds.RunScript).PayloadJson, StringComparison.Ordinal);
        }
        var run = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging/setup-runs")).EnumerateArray().Single();
        Assert.Equal(["Install VLC media player", "Turn on BitLocker"], run.GetProperty("steps").EnumerateArray().Select(x => x.GetProperty("title").GetString()!).ToArray());

        // The image's page counts the PCs it installed, by build.
        var usage = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging")).GetProperty("usage").EnumerateArray()
            .Single(u => u.GetProperty("imageId").GetGuid() == imageId);
        Assert.Equal(1, usage.GetProperty("pcs").GetInt32());
        Assert.Equal(store.GetImage(imageId)!.BuiltVersion, usage.GetProperty("version").GetInt32());
    }

    private async Task<IReadOnlyList<AgentCommand>> TakeCommandsAsync(Pc pc)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/agent/checkin")
        {
            Content = JsonContent.Create(new CheckInRequest("0.9.0", DateTimeOffset.UtcNow, null, null), ProtocolJson.Default.CheckInRequest),
        };
        message.Headers.Authorization = new("Bearer", pc.Token);
        return (await (await _admin.SendAsync(message)).Content.ReadFromJsonAsync(ProtocolJson.Default.CheckInResponse))!.Commands;
    }

    [Fact]
    public async Task An_image_pushed_to_a_pc_starts_it_from_the_network_and_installs_without_waiting()
    {
        var (imageId, _, _, _) = await BuiltWithNetworkBootAsync();
        var pc = await EnrollAsync("OLD-PC");
        // The PC reports its serial number and network address.
        using (var m = new HttpRequestMessage(HttpMethod.Post, "/api/agent/checkin")
        {
            Content = JsonContent.Create(new CheckInRequest("0.9.0", DateTimeOffset.UtcNow, "h", ServerSecurityTests.SampleInventory()), ProtocolJson.Default.CheckInRequest),
        })
        {
            m.Headers.Authorization = new("Bearer", pc.Token);
            (await _admin.SendAsync(m)).EnsureSuccessStatusCode();
        }
        var body = new { imageId, confirm = "office-pc-01", warningMinutes = 5 };
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.PostAsJsonAsync($"/api/admin/devices/{pc.DeviceId}/reimage", body)).StatusCode);   // network installs are off
        await _admin.PutAsJsonAsync("/api/admin/imaging/network", new { enabled = true, bootImageId = imageId });
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync($"/api/admin/devices/{pc.DeviceId}/reimage", body with { confirm = "nope" })).StatusCode);
        using (var viewer = _factory.CreateAdminClient(Security.Roles.Viewer))
            Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync($"/api/admin/devices/{pc.DeviceId}/reimage", body)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PostAsJsonAsync($"/api/admin/devices/{pc.DeviceId}/reimage", body)).StatusCode);

        var job = Assert.Single(await TakeCommandsAsync(pc), c => c.Kind == CommandKinds.Reimage);
        Assert.Equal(5, JsonSerializer.Deserialize(job.PayloadJson!, ProtocolJson.Default.ReimagePayload)!.WarningMinutes);

        // Started from the network, it's recognised and approved straight away, keeping its name.
        var hello = await (await _admin.PostAsJsonAsync("/api/boot/hello", new BootHello("Dell Inc.", "OptiPlex 7020", "ABC1234", ["A4-BB-6D-12-34-56"], [new BootDisk(0, "SSD", 512_000_000_000)])))
            .Content.ReadFromJsonAsync(ProtocolJson.Default.BootHelloResponse);
        using var plan = new HttpRequestMessage(HttpMethod.Get, $"/api/boot/{hello!.SessionId}");
        plan.Headers.Add("X-Boot-Token", hello.Token);
        var p = await (await _admin.SendAsync(plan)).Content.ReadFromJsonAsync(ProtocolJson.Default.BootPlan);
        Assert.Equal(BootStatus.Approved, p!.Status);
        Assert.Contains("<ComputerName>OFFICE-PC-01</ComputerName>", p.AnswerFile, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_reinstall_can_change_the_name_and_group_wait_for_the_next_network_start_and_tell_the_person()
    {
        var (imageId, _, _, _) = await BuiltWithNetworkBootAsync();
        var sales = (await (await _admin.PostAsJsonAsync("/api/admin/groups", new { name = "Sales" })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
        var pc = await EnrollAsync("OLD-PC");
        using (var m = new HttpRequestMessage(HttpMethod.Post, "/api/agent/checkin")
        {
            Content = JsonContent.Create(new CheckInRequest("0.9.0", DateTimeOffset.UtcNow, "h", ServerSecurityTests.SampleInventory()), ProtocolJson.Default.CheckInRequest),
        })
        {
            m.Headers.Authorization = new("Bearer", pc.Token);
            (await _admin.SendAsync(m)).EnsureSuccessStatusCode();
        }
        var url = $"/api/admin/devices/{pc.DeviceId}/reimage";
        var store = _factory.Services.GetRequiredService<Store>();

        // Checked before anything is saved: a name Windows can't use, a group that doesn't exist, an unknown "when", a long message.
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync(url, new { imageId, confirm = "OFFICE-PC-01", when = "next", name = "bad name!" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync(url, new { imageId, confirm = "OFFICE-PC-01", when = "next", name = "12345" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync(url, new { imageId, confirm = "OFFICE-PC-01", when = "next", groupId = 999 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync(url, new { imageId, confirm = "OFFICE-PC-01", when = "tomorrow" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync(url, new { imageId, confirm = "OFFICE-PC-01", message = new string('x', 501) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync(url, new { imageId, confirm = "LAP-0017", when = "next" })).StatusCode);
        Assert.Empty(store.ListPrestaged());

        // "At its next network start" works with network installs still off: no command goes to the PC, only a one-off
        // entry with the new name and group, which replaces this PC when it enrols again.
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PostAsJsonAsync(url, new { imageId, confirm = "office-pc-01", when = "next", name = "sales-lap-07", groupId = sales })).StatusCode);
        Assert.DoesNotContain(await TakeCommandsAsync(pc), c => c.Kind == CommandKinds.Reimage);
        var entry = Assert.Single(store.ListPrestaged());
        Assert.Equal(pc.DeviceId, entry.Replaces);
        Assert.Equal("SALES-LAP-07", entry.Name);
        Assert.Equal(sales, entry.GroupId);
        Assert.Equal(imageId, entry.ImageId);
        Assert.Contains(store.ReadAudit(50), a => a.Action == "device.reimage_next_start" && a.Detail!.Contains("renamed SALES-LAP-07, moving to Sales", StringComparison.Ordinal));

        // When someone starts it from the network, it installs straight away with its new name.
        await _admin.PutAsJsonAsync("/api/admin/imaging/network", new { enabled = true, bootImageId = imageId });
        var hello = await (await _admin.PostAsJsonAsync("/api/boot/hello", new BootHello("Dell Inc.", "OptiPlex 7020", "ABC1234", ["A4-BB-6D-12-34-56"], [new BootDisk(0, "SSD", 512_000_000_000)])))
            .Content.ReadFromJsonAsync(ProtocolJson.Default.BootHelloResponse);
        using (var plan = new HttpRequestMessage(HttpMethod.Get, $"/api/boot/{hello!.SessionId}"))
        {
            plan.Headers.Add("X-Boot-Token", hello.Token);
            var p = await (await _admin.SendAsync(plan)).Content.ReadFromJsonAsync(ProtocolJson.Default.BootPlan);
            Assert.Equal(BootStatus.Approved, p!.Status);
            Assert.Contains("<ComputerName>SALES-LAP-07</ComputerName>", p.AnswerFile, StringComparison.Ordinal);
        }

        // "Now" with a message: the restart warning shows it, and the entry is replaced (one per PC), keeping the name.
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PostAsJsonAsync(url,
            new { imageId, confirm = "OFFICE-PC-01", when = "now", warningMinutes = 15, message = "  IT is reinstalling Windows on this PC. Save your work to OneDrive.  " })).StatusCode);
        var job = Assert.Single(await TakeCommandsAsync(pc), c => c.Kind == CommandKinds.Reimage);
        var payload = JsonSerializer.Deserialize(job.PayloadJson!, ProtocolJson.Default.ReimagePayload)!;
        Assert.Equal(15, payload.WarningMinutes);
        Assert.Equal("IT is reinstalling Windows on this PC. Save your work to OneDrive.", payload.Message);
        entry = Assert.Single(store.ListPrestaged());
        Assert.Equal("OFFICE-PC-01", entry.Name);
        Assert.Equal(store.GetDevice(pc.DeviceId)!.Device.GroupId, entry.GroupId);
    }

    [Fact]
    public async Task Network_boot_rules_decide_what_happens_to_each_kind_of_pc()
    {
        var (imageId, _, _, _) = await BuiltWithNetworkBootAsync();
        await _admin.PutAsJsonAsync("/api/admin/imaging/network", new { enabled = true, bootImageId = imageId });
        var rules = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging/network")).GetProperty("rules");
        // Safe defaults: pre-staged PCs install, every other PC waits for you, and nothing gives up for an hour.
        Assert.True(rules.GetProperty("prestagedInstall").GetBoolean());
        Assert.Equal("offer", rules.GetProperty("knownPcs").GetString());
        Assert.Equal("wait", rules.GetProperty("otherPcs").GetString());
        Assert.True(rules.GetProperty("afterInstallToDisk").GetBoolean());
        Assert.Equal(60, rules.GetProperty("waitMinutes").GetInt32());

        object Rules(bool prestaged = false, string known = "disk", string other = "wait", Guid? image = null, int wait = 30) =>
            new { prestagedInstall = prestaged, knownPcs = known, otherPcs = other, defaultImageId = image, afterInstallToDisk = true, waitMinutes = wait };
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PutAsJsonAsync("/api/admin/imaging/network/rules", Rules(known: "maybe"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PutAsJsonAsync("/api/admin/imaging/network/rules", Rules(wait: 2))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PutAsJsonAsync("/api/admin/imaging/network/rules", Rules(other: "default"))).StatusCode);   // no default image
        using (var viewer = _factory.CreateAdminClient(Security.Roles.Viewer))
            Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync("/api/admin/imaging/network/rules", Rules(image: imageId))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _admin.PutAsJsonAsync("/api/admin/imaging/network/rules", Rules(image: imageId))).StatusCode);
        // Turning network boot off and on again keeps the rules.
        await _admin.PutAsJsonAsync("/api/admin/imaging/network", new { enabled = false });
        await _admin.PutAsJsonAsync("/api/admin/imaging/network", new { enabled = true, bootImageId = imageId });
        var status = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging/network");
        Assert.Equal(30, status.GetProperty("rules").GetProperty("waitMinutes").GetInt32());
        var port = status.GetProperty("port").GetInt32();

        async Task<BootHelloResponse> Hello(string serial, string mac, int disks = 1) =>
            (await (await _admin.PostAsJsonAsync("/api/boot/hello", new BootHello("Dell Inc.", "OptiPlex 7020", serial, [mac],
                [.. Enumerable.Range(0, disks).Select(n => new BootDisk(n, "SSD", 512_000_000_000))])))
                .Content.ReadFromJsonAsync(ProtocolJson.Default.BootHelloResponse))!;
        async Task<BootPlan> Plan(BootHelloResponse h)
        {
            using var m = new HttpRequestMessage(HttpMethod.Get, $"/api/boot/{h.SessionId}");
            m.Headers.Add("X-Boot-Token", h.Token);
            return (await (await _admin.SendAsync(m)).Content.ReadFromJsonAsync(ProtocolJson.Default.BootPlan))!;
        }
        async Task<JsonElement> Listed(BootHelloResponse h) =>
            (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging/network")).GetProperty("sessions").EnumerateArray()
                .Single(x => x.GetProperty("id").GetGuid() == h.SessionId);
        async Task<string> Script() => Encoding.ASCII.GetString((await TftpClient.GetAsync(port, "autoexec.ipxe"))!);

        // A PC DeviceHaven already knows (by its serial), with known PCs set to start from their disk: sent back to it,
        // and for a while that address gets the start-from-disk script instead of the installer.
        var pc = await EnrollAsync("OLD-PC");
        using (var m = new HttpRequestMessage(HttpMethod.Post, "/api/agent/checkin")
        {
            Content = JsonContent.Create(new CheckInRequest("0.9.0", DateTimeOffset.UtcNow, "h", ServerSecurityTests.SampleInventory()), ProtocolJson.Default.CheckInRequest),
        })
        {
            m.Headers.Authorization = new("Bearer", pc.Token);
            (await _admin.SendAsync(m)).EnsureSuccessStatusCode();
        }
        var known = await Hello("ABC1234", "11-22-33-44-55-66");
        var sent = await Plan(known);
        Assert.Equal(BootStatus.Rejected, sent.Status);
        Assert.Contains("Starting it from its own disk", sent.Message, StringComparison.Ordinal);
        Assert.Equal(NetworkBoot.LocalDiskScript, await Script());
        var install = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging/installs")).EnumerateArray().First();
        Assert.Equal("cancelled", install.GetProperty("status").GetString());
        _factory.Time.Advance(NetworkBoot.AfterTurnedAway + TimeSpan.FromMinutes(1));
        Assert.Contains("wimboot", await Script(), StringComparison.Ordinal);

        // With known PCs offered a reinstall (by its network address this time): it waits, shown with its name and group,
        // and installing it keeps them unless you change them. The new install takes the old entry's place when it enrols.
        Assert.Equal(HttpStatusCode.OK, (await _admin.PutAsJsonAsync("/api/admin/imaging/network/rules", Rules(known: "offer", image: imageId))).StatusCode);
        known = await Hello("To be filled by O.E.M.", "A4-BB-6D-12-34-56");
        Assert.Equal(BootStatus.Waiting, (await Plan(known)).Status);
        var listed = await Listed(known);
        Assert.Equal(pc.DeviceId, listed.GetProperty("known").GetProperty("deviceId").GetGuid());
        Assert.Equal("OFFICE-PC-01", listed.GetProperty("suggestedName").GetString());
        Assert.Equal(imageId, listed.GetProperty("suggestedImageId").GetGuid());
        Assert.True(listed.TryGetProperty("givesUpAt", out var givesUp) && givesUp.ValueKind == JsonValueKind.String);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync($"/api/admin/imaging/network/{known.SessionId}/approve", new { imageId, diskNumber = 0, name = "bad name!" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.PostAsJsonAsync($"/api/admin/imaging/network/{known.SessionId}/approve", new { imageId, diskNumber = 0, groupId = 999 })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PostAsJsonAsync($"/api/admin/imaging/network/{known.SessionId}/approve", new { imageId, diskNumber = 0, name = "front-desk" })).StatusCode);
        var approved = await Plan(known);
        Assert.Equal(BootStatus.Approved, approved.Status);
        Assert.Contains("<ComputerName>FRONT-DESK</ComputerName>", approved.AnswerFile, StringComparison.Ordinal);
        var store = _factory.Services.GetRequiredService<Store>();
        Assert.Contains(store.ListPrestaged(), x => x.Replaces == pc.DeviceId && x.Mac == "A4BB6D123456" && x.Name == "FRONT-DESK" && x.ImageId is null);

        // Any other PC waits with its code, and gives up after the rules' minutes, starting from its own disk.
        var stranger = await Hello("NEW0001", "C0-3E-BA-00-00-01");
        Assert.Equal(BootStatus.Waiting, (await Plan(stranger)).Status);
        Assert.Equal(JsonValueKind.Null, (await Listed(stranger)).GetProperty("known").ValueKind);
        _factory.Time.Advance(TimeSpan.FromMinutes(31));
        var gaveUp = await Plan(stranger);
        Assert.Equal(BootStatus.Rejected, gaveUp.Status);
        Assert.Contains("Nobody approved this PC in 30 minutes", gaveUp.Message, StringComparison.Ordinal);
        Assert.Equal(NetworkBoot.LocalDiskScript, await Script());
        _factory.Time.Advance(NetworkBoot.AfterTurnedAway + TimeSpan.FromMinutes(1));

        // Turned away by hand ("Not this PC"): the same, back to its own disk.
        var other = await Hello("NEW0002", "C0-3E-BA-00-00-02");
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PostAsync($"/api/admin/imaging/network/{other.SessionId}/reject", null)).StatusCode);
        Assert.Equal(BootStatus.Rejected, (await Plan(other)).Status);
        Assert.Equal(NetworkBoot.LocalDiskScript, await Script());
        _factory.Time.Advance(NetworkBoot.AfterTurnedAway + TimeSpan.FromMinutes(1));

        // On a network where every PC is yours: the default image, without asking, when there's only one disk.
        Assert.Equal(HttpStatusCode.OK, (await _admin.PutAsJsonAsync("/api/admin/imaging/network/rules", Rules(other: "default", image: imageId, wait: 0))).StatusCode);
        var trusted = await Hello("NEW0003", "C0-3E-BA-00-00-03");
        Assert.Equal(BootStatus.Approved, (await Plan(trusted)).Status);
        var twoDisks = await Hello("NEW0004", "C0-3E-BA-00-00-04", disks: 2);
        Assert.Equal(BootStatus.Waiting, (await Plan(twoDisks)).Status);
        _factory.Time.Advance(TimeSpan.FromHours(3));
        Assert.Equal(BootStatus.Waiting, (await Plan(twoDisks)).Status);   // 0: waits until you answer
        var log = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging/installs")).EnumerateArray()
            .First(x => x.GetProperty("serial").GetString() == "NEW0003");
        Assert.Null(log.GetProperty("approvedBy").GetString());

        // Pre-staged PCs wait like any other when the rules say so.
        Assert.Equal(HttpStatusCode.OK, (await _admin.PostAsJsonAsync("/api/admin/imaging/prestaged", new { serial = "PRE0001", name = "lab-01", imageId })).StatusCode);
        var prestaged = await Hello("PRE0001", "C0-3E-BA-00-00-05");
        Assert.Equal(BootStatus.Waiting, (await Plan(prestaged)).Status);
        Assert.Equal("LAB-01", (await Listed(prestaged)).GetProperty("suggestedName").GetString());
    }

    [Fact]
    public void The_network_entry_is_found_in_the_pcs_start_up_list()
    {
        const string output = "Firmware Boot Manager\r\n---------------------\r\nidentifier              {fwbootmgr}\r\ndisplayorder            {bootmgr}\r\n\r\n" +
            "Windows Boot Manager\r\n--------------------\r\nidentifier              {bootmgr}\r\ndescription             Windows Boot Manager\r\n\r\n" +
            "Firmware Application (101fffff)\r\n-------------------------------\r\nidentifier              {0c8b1c4a-1111-11ef-9c2b-806e6f6e6963}\r\ndescription             UEFI: PXE IPv6 Intel(R) Ethernet\r\n\r\n" +
            "Firmware Application (101fffff)\r\n-------------------------------\r\nidentifier              {0c8b1c4b-1111-11ef-9c2b-806e6f6e6963}\r\ndescription             UEFI: PXE IPv4 Intel(R) Ethernet\r\n\r\n" +
            "Firmware Application (101fffff)\r\n-------------------------------\r\nidentifier              {0c8b1c4c-1111-11ef-9c2b-806e6f6e6963}\r\ndescription             UEFI: Samsung SSD 980\r\n";
        var entries = FirmwareBoot.Parse(output);
        Assert.Equal(4, entries.Count);
        Assert.Equal("{0c8b1c4b-1111-11ef-9c2b-806e6f6e6963}", FirmwareBoot.NetworkEntry(entries)!.Id);
        Assert.Null(FirmwareBoot.NetworkEntry([new FirmwareBoot.Entry("{a}", "Windows Boot Manager"), new FirmwareBoot.Entry("{b}", "UEFI: USB Drive")]));
    }

    [Fact]
    public void Dism_output_is_read_into_apps()
    {
        var text = "Deployment Image Servicing and Management tool\r\n\r\nDisplayName : Clipchamp.Clipchamp\r\nVersion : 3.1.1\r\nPackageName : Clipchamp.Clipchamp_3.1.1_neutral_~_yxz26nhyzhsrt\r\n\r\nDisplayName : Microsoft.BingNews\r\nPackageName : Microsoft.BingNews_4.1_x64__8wekyb3d8bbwe\r\n\r\nThe operation completed successfully.\r\n";
        var blocks = DeviceHaven.Agent.ImageBuilder.Blocks(text).Where(b => b.ContainsKey("PackageName")).ToList();
        Assert.Equal(2, blocks.Count);
        Assert.Equal("Clipchamp.Clipchamp_3.1.1_neutral_~_yxz26nhyzhsrt", blocks[0]["PackageName"]);
    }

    // ---------- Network installs ----------

    private async Task<(Guid ImageId, byte[] Install, byte[] Boot, byte[] Bcd)> BuiltWithNetworkBootAsync()
    {
        // The server carries the network install program and the PXE boot configuration.
        Directory.CreateDirectory(_factory.BootHelperFolder);
        await File.WriteAllBytesAsync(Path.Combine(_factory.BootHelperFolder, "DeviceHaven.Boot.exe"), Encoding.ASCII.GetBytes("MZ boot helper"));
        var bcd = RandomNumberGenerator.GetBytes(3_000);
        await File.WriteAllBytesAsync(Path.Combine(_factory.BootHelperFolder, "pxe.bcd"), bcd);
        // And the iPXE start: the signed shim, iPXE and wimboot.
        Directory.CreateDirectory(Path.Combine(_factory.BootHelperFolder, "ipxe"));
        await File.WriteAllTextAsync(Path.Combine(_factory.BootHelperFolder, "ipxe", "shimx64.efi"), "signed shim");
        await File.WriteAllTextAsync(Path.Combine(_factory.BootHelperFolder, "ipxe", "snponly.efi"), "ipxe");
        await File.WriteAllTextAsync(Path.Combine(_factory.BootHelperFolder, "ipxe", "wimboot"), "wimboot");
        // Windows PE is made on the server from the ISO; here the "tool" packs the staged folder into a list.
        var pe = _factory.Services.GetRequiredService<WindowsPe>();
        byte[] bootWim = [];
        pe.MakeForTests = async (stage, result, ct) =>
        {
            var listing = string.Join("\n", Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories)
                .Select(f => $"{Path.GetRelativePath(stage, f).Replace('\\', '/')}={File.ReadAllText(f)}").Order(StringComparer.Ordinal));
            bootWim = Encoding.UTF8.GetBytes(listing);
            await File.WriteAllBytesAsync(result, bootWim, ct);
        };
        // Windows PE's own boot manager, as wimlib or DISM take it out (Windows' mixed case).
        pe.BootFilesForTests = dir =>
        {
            Directory.CreateDirectory(Path.Combine(dir, "EFI", "en-US"));
            Directory.CreateDirectory(Path.Combine(dir, "Fonts"));
            File.WriteAllText(Path.Combine(dir, "EFI", "bootmgfw.efi"), "pe bootmgr");
            File.WriteAllText(Path.Combine(dir, "EFI", "en-US", "bootmgfw.efi.mui"), "pe mui");
            File.WriteAllText(Path.Combine(dir, "Fonts", "wgl4_boot.ttf"), "pe font");
        };
        var sourceId = (await SourceAsync()).GetProperty("id").GetGuid();
        await pe.PrepareAllAsync(CancellationToken.None);
        Assert.Equal(new PeStatus(PeStatus.Ready), pe.Status(sourceId));

        var imageId = (await (await _admin.PostAsJsonAsync("/api/admin/imaging/images",
            new { name = "Network PCs", sourceId, editionIndex = 2, settings = Settings(), adminPassword = "a long password" })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var pc = await EnrollAsync();
        await _admin.PostAsJsonAsync($"/api/admin/imaging/images/{imageId}/build", new { deviceId = pc.DeviceId });
        var (_, payload) = await TakeBuildAsync(pc);
        Assert.Null(payload.Boot);   // builds no longer make Windows PE

        var install = RandomNumberGenerator.GetBytes(40_000);
        var uploaded = await (await _admin.SendAsync(AsBuilder(HttpMethod.Put, $"/api/agent/imaging/{imageId}/output/install.wim", pc, payload.Token, new ByteArrayContent(install))))
            .Content.ReadFromJsonAsync(ProtocolJson.Default.ImageOutputFile);
        await _admin.SendAsync(AsBuilder(HttpMethod.Post, $"/api/agent/imaging/{imageId}/done", pc, payload.Token,
            JsonContent.Create(new ImageBuildDone(true, "Built", [uploaded!]), ProtocolJson.Default.ImageBuildDone)));
        return (imageId, install, bootWim, bcd);
    }

    [Fact]
    public async Task The_usb_boot_stick_holds_windows_pe_only_and_no_secrets()
    {
        var (_, _, bootWim, _) = await BuiltWithNetworkBootAsync();
        var r = await _admin.GetAsync("/api/admin/imaging/boot-stick");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        using var zip = new ZipArchive(await r.Content.ReadAsStreamAsync());
        var names = zip.Entries.Select(e => e.FullName).ToList();
        // What starts the PC: the ISO's boot manager, settings and ramdisk file, and the server's Windows PE.
        foreach (var f in new[] { "efi/boot/bootx64.efi", "efi/microsoft/boot/bcd", "boot/boot.sdi", "sources/boot.wim", "DeviceHaven/boot-stick.txt", "DeviceHaven-README.txt" })
            Assert.Contains(f, names, StringComparer.OrdinalIgnoreCase);
        using (var pe = new MemoryStream())
        {
            await zip.GetEntry("sources/boot.wim")!.Open().CopyToAsync(pe);
            Assert.Equal(bootWim, pe.ToArray());
        }
        // No Windows image, Windows Setup, answer file, plan or passwords.
        Assert.DoesNotContain(names, n => n.Contains("install", StringComparison.OrdinalIgnoreCase) || n.Contains("autounattend", StringComparison.OrdinalIgnoreCase)
            || n.Contains("usb.json", StringComparison.OrdinalIgnoreCase) || n.Equals("setup.exe", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(["sources/boot.wim"], names.Where(n => n.StartsWith("sources/", StringComparison.OrdinalIgnoreCase)).ToArray());
        using var readme = new StreamReader(zip.GetEntry("DeviceHaven-README.txt")!.Open());
        Assert.Contains("devicehaven.test:8443", await readme.ReadToEndAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_console_shows_how_far_a_network_start_got()
    {
        var (imageId, _, _, _) = await BuiltWithNetworkBootAsync();
        await _admin.PutAsJsonAsync("/api/admin/imaging/network", new { enabled = true, bootImageId = imageId });
        var port = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging/network")).GetProperty("port").GetInt32();

        // What the Dell laptop did: the boot manager (size check, then the file), the boot settings, policy files, fonts.
        await TftpClient.GetAsync(port, "bootmgfw.efi", blockSize: 1468, window: 4);
        await TftpClient.GetAsync(port, @"\Boot\BCD", blockSize: 1456);
        await TftpClient.GetAsync(port, @"\EFI\Microsoft\Boot\SiPolicy.p7b");
        await TftpClient.GetAsync(port, @"\EFI\Microsoft\Boot\SiPolicy.p7b");
        async Task<JsonElement> Latest() => (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging/network")).GetProperty("attempts")[0];

        var a = await Latest();
        // The server notes a file as received just after the client has its last block.
        for (var i = 0; i < 100 && a.GetProperty("files").EnumerateArray().Any(f => f.GetProperty("outcome").GetString() == "sending"); i++)
        {
            await Task.Delay(50);
            a = await Latest();
        }
        Assert.Equal("127.0.0.1", a.GetProperty("ip").GetString());
        Assert.Equal("working", a.GetProperty("state").GetString());
        var files = a.GetProperty("files").EnumerateArray().Select(f => $"{f.GetProperty("name").GetString()}: {f.GetProperty("outcome").GetString()}").ToList();
        Assert.Equal(["bootmgfw.efi: received", @"\Boot\BCD: received", @"\EFI\Microsoft\Boot\SiPolicy.p7b: not on the server"], files);

        // Quiet after the boot settings: stopped before Windows PE, the blue screen.
        _factory.Time.Advance(TimeSpan.FromMinutes(1));
        a = await Latest();
        Assert.Equal("stopped", a.GetProperty("state").GetString());
        Assert.Contains("before loading Windows PE", a.GetProperty("stage").GetString(), StringComparison.Ordinal);
        Assert.Contains("0xc0000225", a.GetProperty("advice").GetString(), StringComparison.Ordinal);

        // The next start is a new line; this one gets all the way to the DeviceHaven installer.
        await TftpClient.GetAsync(port, "bootmgfw.efi");
        await TftpClient.GetAsync(port, @"\Boot\BCD");
        await TftpClient.GetAsync(port, @"\boot\boot.sdi");
        await TftpClient.GetAsync(port, @"\sources\boot.wim", blockSize: 16384, window: 8);
        Assert.Equal("working", (await Latest()).GetProperty("state").GetString());
        await _admin.PostAsJsonAsync("/api/boot/hello", new BootHello("Dell Inc.", "Latitude", "XYZ", ["A4-BB-6D-12-34-57"], [new BootDisk(0, "SSD", 256_000_000_000)]));
        var all = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging/network")).GetProperty("attempts");
        Assert.Equal(2, all.GetArrayLength());
        Assert.Equal("ok", all[0].GetProperty("state").GetString());
        Assert.Equal("stopped", all[1].GetProperty("state").GetString());
    }

    [Fact]
    public async Task Network_boot_serves_windows_pe_and_a_pc_gets_the_image_only_once_approved()
    {
        var (imageId, install, bootWim, bcd) = await BuiltWithNetworkBootAsync();
        var on = await _admin.PutAsJsonAsync("/api/admin/imaging/network", new { enabled = true, bootImageId = imageId });
        Assert.Equal(HttpStatusCode.OK, on.StatusCode);
        var status = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging/network");
        Assert.True(status.GetProperty("running").GetBoolean());
        Assert.Equal("ready", status.GetProperty("bootSources")[0].GetProperty("status").GetProperty("state").GetString());
        Assert.False(string.IsNullOrEmpty(status.GetProperty("bootSources")[0].GetProperty("name").GetString()));
        // Windows PE holds the installer, its server addresses, and starts it instead of Windows Setup.
        var peText = Encoding.UTF8.GetString(bootWim);
        Assert.Contains("Windows/System32/DeviceHaven/DeviceHaven.Boot.exe=MZ boot helper", peText, StringComparison.Ordinal);
        Assert.Contains("devicehaven.test:8443", peText, StringComparison.Ordinal);
        Assert.Contains("Windows/System32/winpeshl.ini=", peText, StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, status.GetProperty("bootProblem").ValueKind);
        var port = status.GetProperty("port").GetInt32();

        // TFTP: Windows PE's own boot manager and its files (not the ISO's USB/DVD one), the network boot
        // configuration, the ISO's ramdisk file and Windows PE. Never the install image.
        Assert.Equal("pe bootmgr"u8.ToArray(), await TftpClient.GetAsync(port, "bootmgfw.efi"));
        Assert.Equal("pe bootmgr"u8.ToArray(), await TftpClient.GetAsync(port, "efi/boot/bootx64.efi"));
        Assert.Equal("pe mui"u8.ToArray(), await TftpClient.GetAsync(port, @"\EFI\Microsoft\Boot\en-US\bootmgfw.efi.mui"));
        Assert.Equal("pe font"u8.ToArray(), await TftpClient.GetAsync(port, @"\EFI\Microsoft\Boot\Fonts\wgl4_boot.ttf"));
        Assert.Null(await TftpClient.GetAsync(port, @"\EFI\Microsoft\Boot\..\..\..\stamp"));
        Assert.Equal(bcd, await TftpClient.GetAsync(port, @"\Boot\BCD", blockSize: 1456, window: 4));
        Assert.Equal(bootWim, await TftpClient.GetAsync(port, "sources/boot.wim", blockSize: 16384, window: 8));
        Assert.Equal("fake sdi"u8.ToArray(), await TftpClient.GetAsync(port, "boot/boot.sdi"));
        Assert.Null(await TftpClient.GetAsync(port, "sources/install.wim"));
        Assert.Null(await TftpClient.GetAsync(port, @"\EFI\Microsoft\Boot\WinSiPolicy.p7b"));
        Assert.Null(await TftpClient.GetAsync(port, "../../etc/passwd"));

        // The PC says hello and waits; nothing is handed over until the code is approved.
        var hello = await (await _admin.PostAsJsonAsync("/api/boot/hello", new BootHello("Dell Inc.", "OptiPlex 7090", "ABC123", ["A4-BB-6D-12-34-56"], [new BootDisk(0, "Samsung SSD", 512_000_000_000)])))
            .Content.ReadFromJsonAsync(ProtocolJson.Default.BootHelloResponse);
        HttpRequestMessage AsPc(HttpMethod m, string url, HttpContent? c = null)
        {
            var r = new HttpRequestMessage(m, url) { Content = c };
            r.Headers.Add("X-Boot-Token", hello!.Token);
            return r;
        }
        var waiting = await (await _admin.SendAsync(AsPc(HttpMethod.Get, $"/api/boot/{hello!.SessionId}"))).Content.ReadFromJsonAsync(ProtocolJson.Default.BootPlan);
        Assert.Equal((BootStatus.Waiting, null), (waiting!.Status, waiting.AnswerFile));
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.SendAsync(AsPc(HttpMethod.Get, $"/api/boot/{hello.SessionId}/image"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.GetAsync($"/api/boot/{hello.SessionId}")).StatusCode);   // the token is needed

        var listed = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging/network")).GetProperty("sessions")[0];
        Assert.Equal((hello.Code, "OptiPlex 7090"), (listed.GetProperty("code").GetString(), listed.GetProperty("hello").GetProperty("model").GetString()));
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.PostAsJsonAsync($"/api/admin/imaging/network/{hello.SessionId}/approve", new { imageId, diskNumber = 3 })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PostAsJsonAsync($"/api/admin/imaging/network/{hello.SessionId}/approve", new { imageId, diskNumber = 0 })).StatusCode);

        var plan = await (await _admin.SendAsync(AsPc(HttpMethod.Get, $"/api/boot/{hello.SessionId}"))).Content.ReadFromJsonAsync(ProtocolJson.Default.BootPlan);
        Assert.Equal((BootStatus.Approved, "Network PCs", 0, (long)install.Length), (plan!.Status, plan.ImageName, plan.DiskNumber, plan.WimSize));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(install)), plan.WimSha256);
        Assert.Contains("/v EnrollmentCode /t REG_SZ", plan.AnswerFile, StringComparison.Ordinal);
        Assert.Equal(install, await (await _admin.SendAsync(AsPc(HttpMethod.Get, $"/api/boot/{hello.SessionId}/image"))).Content.ReadAsByteArrayAsync());
        await _admin.SendAsync(AsPc(HttpMethod.Post, $"/api/boot/{hello.SessionId}/progress", JsonContent.Create(new BootProgress("Restarting into Windows", 100), ProtocolJson.Default.BootProgress)));
        var audit = await _admin.GetStringAsync("/api/admin/audit");
        Assert.Contains("imaging.network_approved", audit, StringComparison.Ordinal);
        Assert.Contains("imaging.network_installed", audit, StringComparison.Ordinal);

        await _admin.PutAsJsonAsync("/api/admin/imaging/network", new { enabled = false });
        Assert.False((await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging/network")).GetProperty("running").GetBoolean());
    }

    [Fact]
    public async Task Network_boot_starts_pcs_with_ipxe_and_sends_windows_pe_over_http()
    {
        var (imageId, _, bootWim, _) = await BuiltWithNetworkBootAsync();
        await _admin.PutAsJsonAsync("/api/admin/imaging/network", new { enabled = true, bootImageId = imageId });
        var status = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging/network");
        Assert.Equal(NetworkBoot.ShimName, status.GetProperty("routerFile").GetString());
        var port = status.GetProperty("port").GetInt32();
        var httpPort = status.GetProperty("httpPort").GetInt32();
        Assert.True(httpPort > 0);

        // TFTP: the shim Microsoft signed, then iPXE by the shim's own name, then iPXE's script.
        Assert.Equal("signed shim"u8.ToArray(), await TftpClient.GetAsync(port, "devicehaven-shimx64.efi"));
        Assert.Equal("ipxe"u8.ToArray(), await TftpClient.GetAsync(port, "devicehaven.efi"));
        var script = Encoding.ASCII.GetString((await TftpClient.GetAsync(port, "autoexec.ipxe"))!);
        Assert.StartsWith("#!ipxe\n", script, StringComparison.Ordinal);
        Assert.Contains($"kernel http://${{dh}}:{httpPort}/wimboot || goto failed", script, StringComparison.Ordinal);
        Assert.Contains($"initrd -n boot.wim http://${{dh}}:{httpPort}/boot.wim", script, StringComparison.Ordinal);
        Assert.Contains("set dh 127.0.0.1", script, StringComparison.Ordinal);   // the address this PC reached the server at
        Assert.Contains("isset ${next-server} && set dh ${next-server}", script, StringComparison.Ordinal);
        Assert.Contains("exit 1", script, StringComparison.Ordinal);            // a failure goes on, not round again

        // HTTP: wimboot, the ISO's UEFI boot settings and ramdisk file, and Windows PE. Nothing else.
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{httpPort}/") };
        Assert.Equal("wimboot", await http.GetStringAsync("wimboot"));
        Assert.Equal("fake uefi bcd", await http.GetStringAsync("BCD"));
        Assert.Equal("fake sdi", await http.GetStringAsync("boot.sdi"));
        Assert.Equal(bootWim, await http.GetByteArrayAsync("boot.wim"));
        using (var head = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, "boot.wim")))
            Assert.Equal(bootWim.Length, head.Content.Headers.ContentLength);
        foreach (var other in new[] { "install.wim", "sources/install.wim", "../stamp", "boot/bcd", "shimx64.efi", "%2e%2e/%2e%2e/etc/passwd" })
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(other)).StatusCode);
        using (var post = await http.PostAsync("boot.wim", new StringContent("x")))
            Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);

        // The console follows it through, step by step.
        var attempt = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging/network")).GetProperty("attempts")[0];
        Assert.Equal("working", attempt.GetProperty("state").GetString());
        Assert.Equal("Starting Windows PE…", attempt.GetProperty("stage").GetString());
        var names = attempt.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("name").GetString()).ToList();
        Assert.Contains("devicehaven-shimx64.efi", names);
        Assert.Contains("boot.wim", names);

        // Once Windows is installed, the same PC starting from the network again is sent to its own disk,
        // not back into the installer (some firmware keeps the network first in the start order).
        var hello = await (await _admin.PostAsJsonAsync("/api/boot/hello", new BootHello("Dell Inc.", "Latitude 5501", "BNK0001", ["C0-3E-BA-00-00-01"], [new BootDisk(0, "NVMe", 512_000_000_000)])))
            .Content.ReadFromJsonAsync(ProtocolJson.Default.BootHelloResponse);
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PostAsJsonAsync($"/api/admin/imaging/network/{hello!.SessionId}/approve", new { imageId, diskNumber = 0 })).StatusCode);
        Assert.Contains("wimboot", Encoding.ASCII.GetString((await TftpClient.GetAsync(port, "autoexec.ipxe"))!), StringComparison.Ordinal);   // not finished yet
        using (var done = new HttpRequestMessage(HttpMethod.Post, $"/api/boot/{hello.SessionId}/progress") { Content = JsonContent.Create(new BootProgress("Restarting into Windows", 100), ProtocolJson.Default.BootProgress) })
        {
            done.Headers.Add("X-Boot-Token", hello.Token);
            await _admin.SendAsync(done);
        }
        var again = Encoding.ASCII.GetString((await TftpClient.GetAsync(port, "autoexec.ipxe"))!);
        Assert.Equal(NetworkBoot.LocalDiskScript, again);
        Assert.DoesNotContain("wimboot", again, StringComparison.Ordinal);
        _factory.Time.Advance(NetworkBoot.AfterInstall + TimeSpan.FromMinutes(1));
        Assert.Contains("wimboot", Encoding.ASCII.GetString((await TftpClient.GetAsync(port, "autoexec.ipxe"))!), StringComparison.Ordinal);   // later it can be installed again

        // Off means off: neither port answers.
        await _admin.PutAsJsonAsync("/api/admin/imaging/network", new { enabled = false });
        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetStringAsync("wimboot"));
    }

    [Fact]
    public void The_ipxe_script_has_no_room_for_mistakes()
    {
        var script = NetworkBoot.IpxeScript("192.0.2.5", 8080);
        Assert.Equal("#!ipxe", script.Split('\n')[0]);
        Assert.DoesNotContain("\r", script, StringComparison.Ordinal);
        // Every step that can fail says where to go.
        foreach (var line in script.Split('\n').Where(l => l.StartsWith("kernel", StringComparison.Ordinal) || l.StartsWith("initrd", StringComparison.Ordinal)))
            Assert.EndsWith("|| goto failed", line, StringComparison.Ordinal);
        Assert.Contains(":failed", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Network_installs_only_answer_your_own_networks()
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/boot/hello")
        {
            Content = JsonContent.Create(new BootHello(null, null, null, [], []), ProtocolJson.Default.BootHello),
        };
        message.Headers.Add(TestServerFactory.RemoteIpHeader, "203.0.113.9");
        Assert.Equal(HttpStatusCode.Forbidden, (await _admin.SendAsync(message)).StatusCode);
        using var onAgentPort = new HttpRequestMessage(HttpMethod.Post, "/api/boot/hello")
        {
            Content = JsonContent.Create(new BootHello(null, null, null, [], []), ProtocolJson.Default.BootHello),
        };
        onAgentPort.Headers.Add(TestServerFactory.LocalPortHeader, "8444");
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.SendAsync(onAgentPort)).StatusCode);
    }

    // ---------- Drivers by model ----------

    private static string Hex(char c) => new(c, 64);

    private static string DellCatalog(string version, string date, string path, char sha) => $$"""
        <DriverPackManifest xmlns="openmanage/cm/dm" baseLocation="downloads.dell.com" version="2026.12.02">
          <DriverPackage format="exe" size="1511892320" dateTime="{{date}}" dellVersion="{{version}}" path="{{path}}" releaseID="7GMJT">
            <SupportedOperatingSystems><OperatingSystem osCode="Windows11" osArch="x64" /></SupportedOperatingSystems>
            <SupportedSystems><Brand key="1" prefix="LAT"><Model systemID="0CC1" name="Latitude 7450" /><Model systemID="0CC2" name="Latitude 7450" /></Brand></SupportedSystems>
            <Cryptography><Hash algorithm="MD5">00</Hash><Hash algorithm="SHA256">{{Hex(sha)}}</Hash></Cryptography>
          </DriverPackage>
          <DriverPackage format="cab" size="900" dateTime="2021-01-01T00:00:00" dellVersion="A01" path="old/7450-win10.CAB">
            <SupportedOperatingSystems><OperatingSystem osCode="Windows10" osArch="x64" /></SupportedOperatingSystems>
            <SupportedSystems><Brand key="1" prefix="LAT"><Model systemID="0CC1" name="Latitude 7450" /></Brand></SupportedSystems>
            <Cryptography><Hash algorithm="SHA256">{{Hex('9')}}</Hash></Cryptography>
          </DriverPackage>
        </DriverPackManifest>
        """;

    private const string HpCatalog = """
        <NewDataSet><HPClientDriverPackCatalog>
          <SoftPaqList><SoftPaq><Id>sp150001</Id><Name>HP Elite Mini 800 G9 Windows 11 Driver Pack</Name><Version>1.00 A 1</Version>
            <DateReleased>10/15/2026 12:00:00 AM</DateReleased><Url>https://ftp.hp.com/pub/softpaq/sp150001-150500/sp150001.exe</Url><Size>1200000000</Size>
            <SHA256>BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB</SHA256></SoftPaq></SoftPaqList>
          <ProductOSDriverPackList><ProductOSDriverPack><Architecture>64-bit</Architecture><SystemId>8a0d</SystemId>
            <SystemName>HP Elite Mini 800 G9 Desktop PC</SystemName><OSName>Windows 11 64-bit, 24H2</OSName><SoftPaqId>sp150001</SoftPaqId></ProductOSDriverPack></ProductOSDriverPackList>
        </HPClientDriverPackCatalog></NewDataSet>
        """;

    private const string LenovoCatalog = """
        <ModelList><Model name="ThinkPad T14 Gen 5"><Types><Type>21ML</Type><Type>21MM</Type></Types>
          <SCCM os="win10" version="22H2" date="2025-03-01" crc="CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC">https://download.lenovo.com/pccbbs/mobiles/tp_t14_gen5_w10.exe</SCCM>
          <SCCM os="win11" version="24H2" date="2026-09-30" crc="DDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDD">https://download.lenovo.com/pccbbs/mobiles/tp_t14_gen5_w11_24h2.exe</SCCM>
        </Model></ModelList>
        """;

    [Fact]
    public async Task Driver_packs_are_listed_by_the_models_pcs_have_fetched_from_the_maker_by_a_pc_and_replaced_when_newer()
    {
        var catalogs = _factory.Services.GetRequiredService<DriverCatalogs>();
        Directory.CreateDirectory(catalogs.Folder);
        File.WriteAllText(catalogs.PathOf("Dell"), DellCatalog("A11", "2026-11-06T00:05:09", "FOLDER1/1/Latitude-7450-7GMJT_Win11_1.0_A11.exe", 'a'));
        File.WriteAllText(catalogs.PathOf("HP"), HpCatalog);
        File.WriteAllText(catalogs.PathOf("Lenovo"), LenovoCatalog);

        async Task<Pc> Pc(string host, string maker, string model)
        {
            var pc = await EnrollAsync(host);
            using var m = new HttpRequestMessage(HttpMethod.Post, "/api/agent/checkin")
            {
                Content = JsonContent.Create(new CheckInRequest("0.9.0", DateTimeOffset.UtcNow, Guid.NewGuid().ToString("N"),
                    ServerSecurityTests.SampleInventory() with { Hostname = host, Manufacturer = maker, Model = model }), ProtocolJson.Default.CheckInRequest),
            };
            m.Headers.Authorization = new("Bearer", pc.Token);
            Assert.Equal(HttpStatusCode.OK, (await _admin.SendAsync(m)).StatusCode);
            return pc;
        }
        var fetcher = await Pc("FETCHER", "Dell Inc.", "Latitude 7450");
        await Pc("LAT-2", "Dell Inc.", "Latitude 7450");
        await Pc("MINI-1", "HP", "HP Elite Mini 800 G9 Desktop PC");
        await Pc("T14-1", "LENOVO", "21MLS0A100");
        await Pc("SURFACE-1", "Microsoft Corporation", "Surface Laptop 6");
        await Pc("VM-1", "VMware, Inc.", "VMware20,1");

        async Task<JsonElement> Models() => await _admin.GetFromJsonAsync<JsonElement>("/api/admin/imaging/drivers/models");
        JsonElement Row(JsonElement view, string model) => view.GetProperty("models").EnumerateArray().Single(r => r.GetProperty("model").GetString() == model);
        var view = await Models();
        Assert.Equal(5, view.GetProperty("models").GetArrayLength());
        var dell = Row(view, "Latitude 7450");
        Assert.Equal(2, dell.GetProperty("pcs").GetInt32());
        Assert.Equal("available", dell.GetProperty("status").GetString());
        Assert.Equal("A11", dell.GetProperty("available").GetProperty("version").GetString());   // Windows 11 before the older Windows 10 pack
        Assert.Equal("https://downloads.dell.com/FOLDER1/1/Latitude-7450-7GMJT_Win11_1.0_A11.exe", dell.GetProperty("available").GetProperty("url").GetString());
        Assert.Equal("available", Row(view, "HP Elite Mini 800 G9 Desktop PC").GetProperty("status").GetString());
        var lenovo = Row(view, "21MLS0A100");
        Assert.Equal("available", lenovo.GetProperty("status").GetString());
        Assert.Equal("ThinkPad T14 Gen 5", lenovo.GetProperty("available").GetProperty("model").GetString());
        Assert.Equal("Windows 11", lenovo.GetProperty("available").GetProperty("os").GetString());
        Assert.Equal("none", Row(view, "Surface Laptop 6").GetProperty("status").GetString());
        Assert.Equal("virtual", Row(view, "VMware20,1").GetProperty("status").GetString());

        // A pack you upload yourself, for the Surface.
        Assert.Equal(HttpStatusCode.OK, (await UploadAsync("/api/admin/imaging/drivers?fileName=surface.zip&models=Surface%20Laptop%206", ZipOf("surface.inf"))).StatusCode);
        Assert.Equal("own", Row(await Models(), "Surface Laptop 6").GetProperty("status").GetString());

        // A viewer can look, not fetch.
        using (var viewer = _factory.CreateAdminClient(DeviceHaven.Server.Security.Roles.Viewer))
        {
            Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/admin/imaging/drivers/models")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/admin/imaging/drivers/fetch", new { deviceId = fetcher.DeviceId })).StatusCode);
        }

        // One PC fetches the Dell pack: a script with the maker's URL, the catalog's SHA-256 and a token for this job only.
        var started = await _admin.PostAsJsonAsync("/api/admin/imaging/drivers/fetch", new { deviceId = fetcher.DeviceId, models = new[] { "Dell Inc.|Latitude 7450" } });
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        var job = Assert.Single((await started.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray());
        var jobId = job.GetProperty("id").GetGuid();
        Assert.Equal("sent", job.GetProperty("step").GetString());
        var script = JsonSerializer.Deserialize(Assert.Single(await TakeCommandsAsync(fetcher), c => c.Kind == CommandKinds.RunScript).PayloadJson!, ProtocolJson.Default.ScriptPayload)!;
        Assert.Equal(3600, script.TimeoutSeconds);
        Assert.Contains("Latitude-7450-7GMJT_Win11_1.0_A11.exe", script.Body);
        Assert.Contains($"$sha = '{Hex('A')}'", script.Body);
        Assert.Contains($"$job = '{jobId}'", script.Body);
        Assert.Contains("/s /e=", script.Body);
        Assert.DoesNotContain("param(", script.Body, StringComparison.OrdinalIgnoreCase);
        var token = System.Text.RegularExpressions.Regex.Match(script.Body, @"\$token = '([0-9A-F]{64})'").Groups[1].Value;
        Assert.Equal(64, token.Length);

        async Task<HttpResponseMessage> Send(HttpMethod method, string path, HttpContent content, string withToken)
        {
            using var m = new HttpRequestMessage(method, $"/api/agent/imaging/driver-jobs/{jobId}/{path}") { Content = content };
            m.Headers.Add("X-Job-Token", withToken);
            return await _admin.SendAsync(m);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, "progress", JsonContent.Create(new { step = "downloading", percent = 40 }), Hex('0'))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Post, "progress", JsonContent.Create(new { step = "downloading", message = "Downloading from Dell", percent = 40 }), token)).StatusCode);
        var running = (await Models()).GetProperty("jobs").EnumerateArray().Single();
        Assert.Equal("downloading", running.GetProperty("step").GetString());
        Assert.Equal(40, running.GetProperty("percent").GetInt32());

        // A ZIP with no drivers isn't kept... (a fresh job, since that ends the job)
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Put, "pack", new ByteArrayContent(ZipOf("readme.txt")), token)).StatusCode);
        Assert.Equal("failed", (await Models()).GetProperty("jobs").EnumerateArray().Single().GetProperty("step").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, "progress", JsonContent.Create(new { step = "zipping" }), token)).StatusCode);

        // ...the real one is, for the model, with where it came from.
        started = await _admin.PostAsJsonAsync("/api/admin/imaging/drivers/fetch", new { deviceId = fetcher.DeviceId, models = new[] { "Dell Inc.|Latitude 7450" } });
        jobId = (await started.Content.ReadFromJsonAsync<JsonElement>())[0].GetProperty("id").GetGuid();
        script = JsonSerializer.Deserialize(Assert.Single(await TakeCommandsAsync(fetcher), c => c.Kind == CommandKinds.RunScript).PayloadJson!, ProtocolJson.Default.ScriptPayload)!;
        token = System.Text.RegularExpressions.Regex.Match(script.Body, @"\$token = '([0-9A-F]{64})'").Groups[1].Value;
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Put, "pack", new ByteArrayContent(ZipOf("e1d.inf")), token)).StatusCode);
        view = await Models();
        dell = Row(view, "Latitude 7450");
        Assert.Equal("current", dell.GetProperty("status").GetString());
        var store = _factory.Services.GetRequiredService<Store>();
        var pack = store.ListDriverPacks().Single(d => d.Source is not null);
        Assert.Equal(pack.Id, Assert.Single(dell.GetProperty("packIds").EnumerateArray()).GetGuid());
        Assert.Equal(("Dell", "A11", "Windows 11"), (pack.Source!.Vendor, pack.Source.Version, pack.Source.Os));
        Assert.Equal(["Latitude 7450"], pack.Models);
        Assert.Equal("done", view.GetProperty("jobs").EnumerateArray().First(j => j.GetProperty("id").GetGuid() == jobId).GetProperty("step").GetString());
        Assert.True(ImageRules.ModelMatches("Latitude 7450", pack.Models));   // so PCs of that model get it as they install
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Put, "pack", new ByteArrayContent(ZipOf("again.inf")), token)).StatusCode);

        // Dell puts out a newer pack: it shows, and fetching it replaces the old one.
        File.WriteAllText(catalogs.PathOf("Dell"), DellCatalog("A12", "2026-12-10T00:00:00", "FOLDER2/1/Latitude-7450-ABCDE_Win11_1.0_A12.exe", 'e'));
        File.SetLastWriteTimeUtc(catalogs.PathOf("Dell"), DateTime.UtcNow.AddSeconds(5));
        view = await Models();
        Assert.Equal("newer", Row(view, "Latitude 7450").GetProperty("status").GetString());
        started = await _admin.PostAsJsonAsync("/api/admin/imaging/drivers/fetch", new { deviceId = fetcher.DeviceId });   // every model that needs one
        var jobs = (await started.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToList();
        Assert.Equal(["Dell", "HP", "Lenovo"], jobs.Select(j => j.GetProperty("vendor").GetString()).Order());
        var scripts = (await TakeCommandsAsync(fetcher)).Where(c => c.Kind == CommandKinds.RunScript)
            .Select(c => JsonSerializer.Deserialize(c.PayloadJson!, ProtocolJson.Default.ScriptPayload)!.Body).ToList();
        Assert.Contains(scripts, b => b.Contains("/VERYSILENT", StringComparison.Ordinal) && b.Contains("tp_t14_gen5_w11_24h2.exe", StringComparison.Ordinal));
        Assert.Contains(scripts, b => b.Contains("/s /e /f", StringComparison.Ordinal) && b.Contains("sp150001.exe", StringComparison.Ordinal));
        var dellScript = scripts.Single(b => b.Contains("_A12.exe", StringComparison.Ordinal));
        jobId = jobs.Single(j => j.GetProperty("vendor").GetString() == "Dell").GetProperty("id").GetGuid();
        token = System.Text.RegularExpressions.Regex.Match(dellScript, @"\$token = '([0-9A-F]{64})'").Groups[1].Value;
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Put, "pack", new ByteArrayContent(ZipOf("e1d2.inf")), token)).StatusCode);
        var dellPacks = store.ListDriverPacks().Where(d => d.Source?.Vendor == "Dell").ToList();
        Assert.Equal("A12", Assert.Single(dellPacks).Source!.Version);
        Assert.False(File.Exists(_factory.Services.GetRequiredService<ImagingFiles>().DriverPath(pack.Id)));
        Assert.Equal("current", Row(await Models(), "Latitude 7450").GetProperty("status").GetString());

        // A PC that can't get one says why.
        jobId = jobs.Single(j => j.GetProperty("vendor").GetString() == "HP").GetProperty("id").GetGuid();
        token = System.Text.RegularExpressions.Regex.Match(scripts.Single(b => b.Contains("sp150001", StringComparison.Ordinal)), @"\$token = '([0-9A-F]{64})'").Groups[1].Value;
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Post, "progress", JsonContent.Create(new { step = "failed", message = "Only 4 GB free on C:" }), token)).StatusCode);
        var failed = (await Models()).GetProperty("jobs").EnumerateArray().Single(j => j.GetProperty("id").GetGuid() == jobId);
        Assert.Equal(("failed", "Only 4 GB free on C:"), (failed.GetProperty("step").GetString(), failed.GetProperty("message").GetString()));

        // Nothing left to fetch on a PC that isn't Windows, or with nothing chosen.
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync("/api/admin/imaging/drivers/fetch", new { deviceId = Guid.NewGuid(), models = new[] { "LENOVO|21MLS0A100" } })).StatusCode);
    }

    [Fact]
    public void A_cabinet_file_is_read_whether_stored_or_compressed_across_blocks()
    {
        var text = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 4000).Select(i => $"<Model name=\"Latitude {i % 97}\" />\n")));
        foreach (var compressed in new[] { false, true })
        {
            var blocks = new List<(byte[] Data, int Plain)>();
            for (var at = 0; at < text.Length; at += 32768)
            {
                var chunk = text.AsSpan(at, Math.Min(32768, text.Length - at)).ToArray();
                if (!compressed) { blocks.Add((chunk, chunk.Length)); continue; }
                var packed = new MemoryStream();
                packed.Write("CK"u8);
                using (var deflate = new DeflateStream(packed, CompressionLevel.Optimal, leaveOpen: true)) deflate.Write(chunk);
                blocks.Add((packed.ToArray(), chunk.Length));
            }
            var name = "Catalog.xml"u8.ToArray();
            var filesAt = 36 + 8;
            var dataAt = filesAt + 16 + name.Length + 1;
            var cab = new MemoryStream();
            var w = new BinaryWriter(cab);
            w.Write("MSCF"u8); w.Write(0u); w.Write(0u); w.Write(0u); w.Write((uint)filesAt); w.Write(0u);
            w.Write((byte)3); w.Write((byte)1); w.Write((ushort)1); w.Write((ushort)1); w.Write((ushort)0); w.Write((ushort)0); w.Write((ushort)0);
            w.Write((uint)dataAt); w.Write((ushort)blocks.Count); w.Write((ushort)(compressed ? 1 : 0));
            w.Write((uint)text.Length); w.Write(0u); w.Write((ushort)0); w.Write((ushort)0); w.Write((ushort)0); w.Write((ushort)0x20); w.Write(name); w.Write((byte)0);
            foreach (var (data, plain) in blocks) { w.Write(0u); w.Write((ushort)data.Length); w.Write((ushort)plain); w.Write(data); }
            w.Flush();
            Assert.Equal(text, Cab.Extract(cab.ToArray(), "catalog.XML"));
            Assert.Equal(text, Cab.Extract(cab.ToArray()));
            Assert.Throws<InvalidDataException>(() => Cab.Extract(cab.ToArray(), "other.xml"));
        }
        Assert.Throws<InvalidDataException>(() => Cab.Extract("PK\u0003\u0004 not a cab"u8.ToArray()));
    }
}

/// <summary>Just enough of a TFTP client to fetch a file the way a PC's firmware and Windows' boot manager do.</summary>
internal static class TftpClient
{
    public static async Task<byte[]?> GetAsync(int port, string name, int blockSize = 0, int window = 0, bool dropOnce = false)
    {
        using var udp = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var request = new List<byte> { 0, 1 };
        void Add(string s) { request.AddRange(Encoding.ASCII.GetBytes(s)); request.Add(0); }
        Add(name);
        Add("octet");
        if (blockSize > 0) { Add("blksize"); Add(blockSize.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
        if (window > 0) { Add("windowsize"); Add(window.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
        Add("tsize");
        Add("0");
        await udp.SendAsync(request.ToArray(), new IPEndPoint(IPAddress.Loopback, port));

        var data = new MemoryStream();
        var bs = 512;
        var w = 1;
        ushort expect = 1;
        var inWindow = 0;
        var dropped = !dropOnce;
        while (true)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var r = await udp.ReceiveAsync(timeout.Token);
            var op = (r.Buffer[0] << 8) | r.Buffer[1];
            void Ack(ushort n) => udp.Send([0, 4, (byte)(n >> 8), (byte)n], r.RemoteEndPoint);
            if (op == 5) return null;
            if (op == 6)
            {
                var fields = Encoding.ASCII.GetString(r.Buffer, 2, r.Buffer.Length - 2).Split('\0');
                for (var i = 0; i + 1 < fields.Length; i += 2)
                {
                    if (fields[i] == "blksize") bs = int.Parse(fields[i + 1], System.Globalization.CultureInfo.InvariantCulture);
                    if (fields[i] == "windowsize") w = int.Parse(fields[i + 1], System.Globalization.CultureInfo.InvariantCulture);
                }
                Ack(0);
                continue;
            }
            if (op != 3) continue;
            var block = (ushort)((r.Buffer[2] << 8) | r.Buffer[3]);
            if (block != expect)
            {
                Ack((ushort)(expect - 1));   // a gap: ask for everything after the last good block
                inWindow = 0;
                continue;
            }
            if (!dropped && block == 3) { dropped = true; continue; }   // lose one packet on purpose
            data.Write(r.Buffer, 4, r.Buffer.Length - 4);
            var last = r.Buffer.Length - 4 < bs;
            expect++;
            if (++inWindow == w || last) { Ack(block); inWindow = 0; }
            if (last) return data.ToArray();
        }
    }
}

public sealed class TftpServerTests
{
    private static async Task<(TftpServer Server, Dictionary<string, byte[]> Files)> StartAsync()
    {
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var server = new TftpServer((name, _) => files.TryGetValue(name, out var b) ? new MemoryStream(b) : null, _ => true,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance) { Timeout = TimeSpan.FromMilliseconds(300) };
        server.Start(new IPEndPoint(IPAddress.Loopback, 0));
        await Task.Yield();
        return (server, files);
    }

    [Theory]
    [InlineData(0, 0, 1500)]          // plain RFC 1350: 512-byte blocks, one at a time
    [InlineData(0, 0, 1024)]          // an exact multiple ends with an empty block
    [InlineData(1456, 4, 100_000)]    // Windows' boot manager defaults
    [InlineData(16384, 8, 300_000)]   // the tuned boot configuration
    [InlineData(8, 16, 600_000)]      // more than 65,535 blocks: block numbers roll over
    public async Task Files_arrive_whole(int blockSize, int window, int size)
    {
        var (server, files) = await StartAsync();
        await using var _ = server;
        files["sources/boot.wim"] = RandomNumberGenerator.GetBytes(size);
        Assert.Equal(files["sources/boot.wim"], await TftpClient.GetAsync(server.Port, "sources/boot.wim", blockSize, window));
    }

    [Fact]
    public async Task A_lost_packet_is_sent_again()
    {
        var (server, files) = await StartAsync();
        await using var _ = server;
        files["bcd"] = RandomNumberGenerator.GetBytes(20_000);
        Assert.Equal(files["bcd"], await TftpClient.GetAsync(server.Port, "bcd", 1024, 4, dropOnce: true));
    }

    [Fact]
    public async Task Unknown_files_get_an_error()
    {
        var (server, _) = await StartAsync();
        await using var __ = server;
        Assert.Null(await TftpClient.GetAsync(server.Port, "nope"));
    }
}
