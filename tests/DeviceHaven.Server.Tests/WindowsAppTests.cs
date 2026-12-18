using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using DeviceHaven.Agent;
using DeviceHaven.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeviceHaven.Server.Tests;

/// <summary>The DeviceHaven app on PCs: branding and shortcuts set in the console, the logo, and what the app window is given.</summary>
public sealed class WindowsAppTests : IDisposable
{
    private const string FakeFingerprint = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;
    private readonly string _agentDir = Path.Combine(Path.GetTempPath(), "devicehaven-agent-tests", Guid.NewGuid().ToString("N"));

    public WindowsAppTests() => _admin = _factory.CreateAdminClient();

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
        try { Directory.Delete(_agentDir, recursive: true); } catch (IOException) { }
    }

    /// <summary>The start of a PNG: enough for every check here, which only reads the header.</summary>
    internal static byte[] Png(int width, int height, int padding = 100)
    {
        var png = new byte[8 + 25 + 12 + padding];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(png, 0);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(8), 13);
        "IHDR"u8.CopyTo(png.AsSpan(12));
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), width);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20), height);
        png[24] = 8; png[25] = 6;
        RandomNumberGenerator.Fill(png.AsSpan(45));
        return png;
    }

    private static ByteArrayContent PngBody(byte[] data)
    {
        var body = new ByteArrayContent(data);
        body.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        return body;
    }

    private async Task<(AgentWorker Worker, AgentStore Store)> EnrolledAgentAsync()
    {
        var code = await _factory.CreateCodeAsync();
        var store = new AgentStore(_agentDir);
        store.SaveConfig(new AgentConfig { ServerUrl = "https://devicehaven.test:8443", Fingerprint = FakeFingerprint, EnrollmentCode = code });
        var worker = new AgentWorker(store, new UpdatesAndCommandsTests.Collector(), NullLogger<AgentWorker>.Instance,
            c => new ServerClient(c.ServerUrl!, c.Fingerprint!, _factory.Server.CreateHandler()), null, null, new UpdatesAndCommandsTests.FakeSystem());
        await worker.RunOnceAsync(CancellationToken.None);
        return (worker, store);
    }

    [Fact]
    public async Task Branding_is_cleaned_up_and_reaches_the_pc_at_check_in()
    {
        var settings = (await _admin.GetFromJsonAsync<AgentSettings>("/api/admin/settings/agent"))!;
        Assert.Equal("DeviceHaven", (settings.App ?? WindowsAppSettings.Default).DisplayName);

        var wanted = new WindowsAppSettings(
            Name: "  Contoso IT\u0007 ", Accent: "#c239b3", Welcome: new string('w', 400), DesktopIcon: true,
            LogoSha256: new string('a', 64),                          // only an upload sets this
            SupportPhone: "+1 555 0100", SupportEmail: "not an email", SupportWeb: "javascript:alert(1)", SupportHours: "Mon–Fri 8–6");
        var response = await _admin.PutAsJsonAsync("/api/admin/settings/agent", settings with { App = wanted });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var saved = (await response.Content.ReadFromJsonAsync<AgentSettings>())!.App!;
        Assert.Equal("Contoso IT", saved.Name);
        Assert.Equal("#C239B3", saved.Accent);
        Assert.Equal(160, saved.Welcome!.Length);
        Assert.True(saved.DesktopIcon);
        Assert.Null(saved.LogoSha256);
        Assert.Equal("+1 555 0100", saved.SupportPhone);
        Assert.Null(saved.SupportEmail);
        Assert.Null(saved.SupportWeb);

        // A bad colour is dropped, not stored.
        var bad = await _admin.PutAsJsonAsync("/api/admin/settings/agent", settings with { App = wanted with { Accent = "red; background:url(x)" } });
        Assert.Null((await bad.Content.ReadFromJsonAsync<AgentSettings>())!.App!.Accent);

        var (_, store) = await EnrolledAgentAsync();
        var onPc = store.ReadState().Settings!.App!;
        Assert.Equal("Contoso IT", onPc.DisplayName);
        Assert.True(onPc.DesktopIcon);
    }

    [Fact]
    public async Task The_logo_must_be_a_small_square_png_and_pcs_fetch_it_with_their_token()
    {
        // Not a PNG, too small, too wide, too big.
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PutAsync("/api/admin/settings/app-logo", PngBody("GIF89a not a png at all, sorry"u8.ToArray()))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PutAsync("/api/admin/settings/app-logo", PngBody(Png(32, 32)))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PutAsync("/api/admin/settings/app-logo", PngBody(Png(600, 200)))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PutAsync("/api/admin/settings/app-logo", PngBody(Png(256, 256, 300_000)))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.GetAsync("/api/admin/settings/app-logo")).StatusCode);

        var logo = Png(256, 256);
        var put = await _admin.PutAsync("/api/admin/settings/app-logo", PngBody(logo));
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        var hash = Convert.ToHexStringLower(SHA256.HashData(logo));
        Assert.Equal(hash, (await put.Content.ReadFromJsonAsync<AgentSettings>())!.App!.LogoSha256);
        Assert.Equal(logo, await _admin.GetByteArrayAsync("/api/admin/settings/app-logo"));

        // Saving the other settings keeps the logo.
        var settings = (await _admin.GetFromJsonAsync<AgentSettings>("/api/admin/settings/agent"))!;
        var again = await _admin.PutAsJsonAsync("/api/admin/settings/agent", settings with { App = settings.App! with { Name = "Contoso IT", LogoSha256 = null } });
        Assert.Equal(hash, (await again.Content.ReadFromJsonAsync<AgentSettings>())!.App!.LogoSha256);

        // A PC gets the fingerprint at check-in and downloads the logo with its own token; nobody else can.
        var (_, store) = await EnrolledAgentAsync();
        Assert.Equal(hash, store.ReadState().Settings!.App!.LogoSha256);
        using var anonymous = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/agent/app-logo")).StatusCode);
        using var device = _factory.CreateClient();
        device.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", store.LoadToken());
        Assert.Equal(logo, await device.GetByteArrayAsync("/api/agent/app-logo"));

        // Taking it away clears the fingerprint.
        var removed = await _admin.DeleteAsync("/api/admin/settings/app-logo");
        Assert.Null((await removed.Content.ReadFromJsonAsync<AgentSettings>())!.App!.LogoSha256);
        Assert.Equal(HttpStatusCode.NotFound, (await device.GetAsync("/api/agent/app-logo")).StatusCode);
    }

    [Fact]
    public async Task Only_full_admins_change_the_app_branding()
    {
        using var technician = _factory.CreateAdminClient("technician");
        Assert.Equal(HttpStatusCode.Forbidden, (await technician.PutAsync("/api/admin/settings/app-logo", PngBody(Png(256, 256)))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await technician.DeleteAsync("/api/admin/settings/app-logo")).StatusCode);
    }

    [Fact]
    public async Task The_app_window_gets_this_pcs_details_from_the_last_inventory()
    {
        await EnrolledAgentAsync();
        Assert.NotNull(InventoryCache.Latest);   // kept from the check-in

        var sample = ServerSecurityTests.SampleInventory();
        var device = InventoryCache.ForPortal(sample);
        Assert.Equal(sample.Model, device.Model);
        Assert.Equal(sample.SerialNumber, device.SerialNumber);
        Assert.Equal(sample.Disks.Count, device.Disks.Count);
    }

    [Fact]
    public void Desktop_icon_names_and_logo_icons_are_safe_files()
    {
        Assert.Equal("Contoso IT Apps and help", AppBranding.FileName("Contoso IT: Apps/and help?"));
        Assert.Equal("DeviceHaven", AppBranding.FileName("..."));
        Assert.Equal("DeviceHaven", AppBranding.FileName("<>|"));

        var png = Png(256, 128);
        Assert.Equal((256, 128), AppBranding.PngSize(png));
        Assert.Null(AppBranding.PngSize("not a png"u8.ToArray()));

        var ico = AppBranding.PngIcon(png, 256, 128);
        Assert.Equal(new byte[] { 0, 0, 1, 0, 1, 0 }, ico[..6]);       // an icon with one picture
        Assert.Equal(0, ico[6]);                                       // 256 is written as 0
        Assert.Equal(128, ico[7]);
        Assert.Equal(png.Length, BitConverter.ToInt32(ico, 14));
        Assert.Equal(22, BitConverter.ToInt32(ico, 18));
        Assert.Equal(png, ico[22..]);
    }
}
