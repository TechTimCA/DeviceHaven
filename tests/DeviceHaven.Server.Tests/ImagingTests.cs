using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using DeviceHaven.Server.Data;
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

    private string MakeIso(bool windows = true)
    {
        var builder = new DiscUtils.Iso9660.CDBuilder { UseJoliet = true, VolumeIdentifier = "CCCOMA_X64FRE" };
        builder.AddFile(@"setup.exe", Encoding.ASCII.GetBytes("MZ fake setup"));
        builder.AddFile(@"boot\bcd", Encoding.ASCII.GetBytes("fake bcd"));
        builder.AddFile(@"efi\boot\bootx64.efi", Encoding.ASCII.GetBytes("fake efi"));
        builder.AddFile(@"sources\boot.wim", Encoding.ASCII.GetBytes("fake boot wim"));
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

    private static object Settings(long groupId = 1, IReadOnlyList<string>? remove = null, string? computerName = null) => new
    {
        removeApps = remove ?? new[] { "Clipchamp.Clipchamp", "Microsoft.BingNews" },
        tweaks = new[] { "no-suggested-apps", "taskbar-left" },
        customRegistry = new[] { new { hive = "SOFTWARE", path = @"Mason\Lab", name = "Owner", type = "SZ", value = "Tim" } },
        disableFeatures = Array.Empty<string>(),
        driverIds = Array.Empty<Guid>(),
        setup = new { eraseDisk = true, adminName = "Tim", computerName, timeZone = "Mountain Standard Time", locale = "en-US", enroll = true, groupId, enrollDays = 30 },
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
        Assert.Contains(payload.Registry, v => v is { Hive: "SOFTWARE", Path: @"Mason\Lab", Name: "Owner", Value: "Tim" });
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
        var install = xml.Descendants(u + "RunSynchronousCommand").Single().Element(u + "Path")!.Value;
        Assert.Contains(Unattend.AgentPathInImage, install, StringComparison.Ordinal);
        var code = System.Text.RegularExpressions.Regex.Match(install, "ENROLLCODE=\"([^\"]+)\"").Groups[1].Value;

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
        Assert.Contains("SERVERURL=\"https://a:8443 https://b:8444\"", wipe, StringComparison.Ordinal);
        XDocument.Parse(wipe);
    }

    [Fact]
    public void Dism_output_is_read_into_apps()
    {
        var text = "Deployment Image Servicing and Management tool\r\n\r\nDisplayName : Clipchamp.Clipchamp\r\nVersion : 3.1.1\r\nPackageName : Clipchamp.Clipchamp_3.1.1_neutral_~_yxz26nhyzhsrt\r\n\r\nDisplayName : Microsoft.BingNews\r\nPackageName : Microsoft.BingNews_4.1_x64__8wekyb3d8bbwe\r\n\r\nThe operation completed successfully.\r\n";
        var blocks = DeviceHaven.Agent.ImageBuilder.Blocks(text).Where(b => b.ContainsKey("PackageName")).ToList();
        Assert.Equal(2, blocks.Count);
        Assert.Equal("Clipchamp.Clipchamp_3.1.1_neutral_~_yxz26nhyzhsrt", blocks[0]["PackageName"]);
    }
}
