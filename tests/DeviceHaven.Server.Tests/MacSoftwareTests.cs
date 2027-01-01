using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DeviceHaven.Agent.Mac;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Software;
using DeviceHaven.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace DeviceHaven.Server.Tests;

/// <summary>What the Mac agent reads about apps and macOS updates.</summary>
public sealed class LinuxAgentMacSoftwareTests
{
    internal const string Casks = """
        [
          {"token":"example-writer","name":["Example Writer"],"desc":"Text editor for notes","homepage":"https://www.example.com/writer","url":"https://dl.example.com/w.dmg","version":"2.5.1,1234","sha256":"no_check",
           "depends_on":{"macos":{">=":["12"]}},"deprecated":false,"disabled":false,
           "artifacts":[{"uninstall":[{"quit":"com.example.writer"}]},{"app":["Example Writer.app"],"target":"/Applications/Example Writer.app"},{"zap":[{"trash":["~/Library/Example"]}]}],"variations":{}},
          {"token":"example-vpn","name":["Example VPN"],"desc":"VPN client","homepage":"https://example.org","url":"https://dl.example.org/v.pkg","version":"8.0","sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
           "depends_on":{},"deprecated":false,"disabled":false,
           "artifacts":[{"uninstall":[{"launchctl":"org.example.vpn.helper","pkgutil":"org.example.vpn","delete":["/Applications/Example VPN.app","/Library","/System/Library/x","~/Documents"]}]},{"pkg":["v.pkg"]}],"variations":{}},
          {"token":"example-old","name":["Old"],"desc":"","homepage":"","url":"https://dl.example.org/o.zip","version":"1.0","sha256":"no_check","deprecated":true,"disabled":false,"artifacts":[{"app":["Old.app"]}],"variations":{}},
          {"token":"example-http","name":["Plain"],"desc":"","homepage":"","url":"http://dl.example.org/o.zip","version":"1.0","sha256":"no_check","deprecated":false,"disabled":false,"artifacts":[{"app":["Plain.app"]}],"variations":{}},
          "nonsense"
        ]
        """;

    private static async Task<List<MacApp>> ReadAsync(string json = Casks) => await MacApps.ReadAsync(new MemoryStream(Encoding.UTF8.GetBytes(json)), 26, CancellationToken.None);

    [Fact]
    public async Task Reads_the_list_and_leaves_out_what_it_cant_install()
    {
        var apps = await ReadAsync();
        Assert.Equal(["cask.example-writer", "cask.example-vpn"], apps.Select(a => a.Id));
        Assert.Equal(("Example Writer", null, "Example Writer.app"), (apps[0].Detect, apps[0].Sha256, apps[0].Apps.Single().Name));
        Assert.Equal("v.pkg", apps[1].Pkg);
        Assert.Equal(["org.example.vpn.helper"], apps[1].Remove!.Services);
        // Whole folders, macOS's own files and people's files are never on the list of things to delete.
        Assert.All(apps[1].Remove!.Files, f => Assert.Equal("/Applications/Example VPN.app", f));
        Assert.Equal("Example VPN", apps[1].Detect);
        // It survives being kept on disk.
        var kept = JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(apps, MacAppsJson.Default.ListMacApp), MacAppsJson.Default.ListMacApp)!;
        Assert.Equal(apps[1].Remove!.Receipts, kept[1].Remove!.Receipts);
    }

    [Theory]
    [InlineData("2.5.1,1234", "2.5.1", "1234", false)]
    [InlineData("2.5.1,1234", "2.5.0", "1200", true)]
    [InlineData("2.5.1", "2.5.1", "99", false)]
    [InlineData("2.5.1", "2.6", "1", false)]       // updated itself past the list
    [InlineData("2.10", "2.9", null, true)]
    [InlineData("8.0", null, null, false)]         // no version to compare: left alone
    public void Knows_when_theres_a_newer_version(string listed, string? installed, string? build, bool newer) =>
        Assert.Equal(newer, MacApps.IsNewer(listed, installed, build));

    [Theory]
    [InlineData("/Library", false)]
    [InlineData("/Applications", false)]
    [InlineData("/Applications/", false)]
    [InlineData("/System/Library/CoreServices", false)]
    [InlineData("/Users/sam/Documents", false)]
    [InlineData("/Library/../System", false)]
    [InlineData("/Library/Application Support", false)]
    [InlineData("/Library/Application Support/*", false)]
    [InlineData("/Applications/Example.app", true)]
    [InlineData("/Library/Application Support/Example", true)]
    public void Only_an_apps_own_files_can_be_deleted(string path, bool ok) => Assert.Equal(ok, MacApps.IsRemovable(path));

    [Fact]
    public void Reads_softwareupdate()
    {
        var list = MacSoftwareUpdate.Parse("""
            Software Update Tool

            Finding available software
            Software Update found the following new or updated software:
            * Label: Safari26.2-26.2
            	Title: Safari, Version: 26.2, Size: 172521KiB, Recommended: YES, 
            * Label: macOS Tahoe 26.2-25C56
            	Title: macOS Tahoe 26.2, Version: 26.2, Size: 3100000KiB, Recommended: YES, Action: restart, 
            * Label: macOS Golden Gate 27.1-26B80
            	Title: macOS Golden Gate 27.1, Version: 27.1, Size: 9100000KiB, Recommended: YES, Action: restart, 
            * Label: --all
            	Title: Trick, Version: 1, Size: 1KiB, Recommended: YES, 
            """, "26.1");
        Assert.Equal(["Safari26.2-26.2", "macOS Tahoe 26.2-25C56", "macOS Golden Gate 27.1-26B80"], list.Select(u => u.Label));
        Assert.Equal([(false, false), (true, false), (true, true)], list.Select(u => (u.Restart, u.Upgrade)));
        Assert.Equal(172521L * 1024, list[0].SizeBytes);
        Assert.Empty(MacSoftwareUpdate.Parse("Software Update Tool\n\nFinding available software\nNo new software available.\n", "26.1"));
    }

    [Fact]
    public void Knows_which_app_is_open()
    {
        const string ps = """
              501 /Applications/Example Writer.app/Contents/MacOS/Example Writer
              502 /Applications/Example Writer.app/Contents/Frameworks/Helper.app/Contents/MacOS/Helper
              503 /Applications/Example Writer 2.app/Contents/MacOS/Example Writer 2
                1 /sbin/launchd
            """;
        Assert.Equal([501], MacSoftware.RunningFrom(ps, "/Applications/Example Writer.app"));
        Assert.Empty(MacSoftware.RunningFrom(ps, "/Applications/Other.app"));
    }

    [Fact]
    public void Reads_an_apps_facts()
    {
        var facts = MacSoftware.ParsePlist("""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0"><dict><key>CFBundleShortVersionString</key><string>2.5.1</string><key>LSUIElement</key><true/><key>Nested</key><dict><key>CFBundleVersion</key><string>no</string></dict><key>CFBundleVersion</key><string>1234</string></dict></plist>
            """);
        Assert.Equal(("2.5.1", "1234"), (facts["CFBundleShortVersionString"], facts["CFBundleVersion"]));
        Assert.Empty(MacSoftware.ParsePlist("not a list"));
    }

    [Fact]
    public void Knows_a_download_by_its_contents_and_never_looks_outside_it()
    {
        var dir = Directory.CreateTempSubdirectory("dh-mac").FullName;
        try
        {
            string Make(string name, byte[] content) { var p = Path.Combine(dir, name); File.WriteAllBytes(p, content); return p; }
            Assert.Equal("pkg", MacSoftware.Kind(Make("a", "xar!0000"u8.ToArray())));
            Assert.Equal("zip", MacSoftware.Kind(Make("b", "PK\u0003\u0004zz"u8.ToArray())));
            Assert.Equal("tar", MacSoftware.Kind(Make("c", [0x1f, 0x8b, 8, 0, 0, 0])));
            Assert.Equal("dmg", MacSoftware.Kind(Make("d", [.. new byte[2048], .. "koly"u8, .. new byte[508]])));
            Assert.Equal("other", MacSoftware.Kind(Make("e", "<html>"u8.ToArray())));

            Directory.CreateDirectory(Path.Combine(dir, "Example 2.5", "Example.app"));
            Assert.Equal(Path.Combine(dir, "Example 2.5", "Example.app"), MacSoftware.FindIn(dir, "Example.app"));
            Assert.Throws<InvalidOperationException>(() => MacSoftware.FindIn(dir, "../x"));
            Assert.Throws<InvalidOperationException>(() => MacSoftware.FindIn(dir, "Missing.app"));
            if (!OperatingSystem.IsWindows())
            {
                Directory.CreateSymbolicLink(Path.Combine(dir, "Linked.app"), "/usr");
                Assert.Throws<InvalidOperationException>(() => MacSoftware.FindIn(dir, "Linked.app"));
            }
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void The_update_notice_cant_run_what_an_update_is_called()
    {
        var args = MacNotices.UpdateCommand(501, "sam", "\" & (do shell script \"id\") & \"").ArgumentList;
        var words = args.IndexOf("--");
        Assert.Contains("do shell script \"id\"", args[^1], StringComparison.Ordinal);
        Assert.Equal(args.Count - 3, words);
        Assert.DoesNotContain(args.Take(words), a => a.Contains("\"id\"", StringComparison.Ordinal));
    }
}

/// <summary>macOS updates and Mac apps on the server: rings, waiting for the person, the library, and keeping Mac and Windows apps apart.</summary>
public sealed class LinuxAgentMacServerTests : IDisposable
{
    private const string Safari = "Safari26.2-26.2";
    private const string System262 = "macOS Tahoe 26.2-25C56";
    private const string Next = "macOS Golden Gate 27.1-26B80";
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;

    public LinuxAgentMacServerTests() => _admin = _factory.CreateAdminClient();

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
    }

    private Store Store => _factory.Services.GetRequiredService<Store>();

    private async Task<Guid> EnrollAsync(string host, string platform = AgentPlatforms.MacOS)
    {
        var code = await _factory.CreateCodeAsync();
        using var client = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var response = await client.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, host, platform == AgentPlatforms.MacOS ? "macOS 26.1" : "Windows 11 Pro", "26.1", "0.13.0"));
        return (await response.Content.ReadFromJsonAsync<EnrollResponse>())!.DeviceId;
    }

    private void Report(Guid device, params MacUpdate[] updates) =>
        Store.SaveUpdateReport(device, new UpdateReport([], [], _factory.Time.GetUtcNow(), false, Mac: updates), Guid.NewGuid().ToString());

    private IReadOnlyList<UpdateHistoryRow> History(Guid device) => Store.UpdateHistory(30, null, null, null, device, true).Rows;

    private static readonly MacUpdate[] All =
    [
        new(Safari, "Safari", "26.2", 172_000_000, false, false),
        new(System262, "macOS Tahoe 26.2", "26.2", 3_000_000_000, true, false),
        new(Next, "macOS Golden Gate 27.1", "27.1", 9_000_000_000, true, true),
    ];

    private void SetRing(Func<RingSettings, RingSettings> change)
    {
        var ring = Store.ListRingsRaw().Single(r => r.IsDefault);
        Assert.Null(Store.SaveRing(ring.Id, new RingSave(ring.Name, ring.Description, change(ring.Settings), ring.Assigned), "tim"));
    }

    private List<(Guid Id, List<string> Keys)> Installs(Guid device) => Store.ListCommands(device).Where(c => c.Kind == CommandKinds.InstallMacUpdates && c.Status is "pending" or "sent")
        .Select(c => (c.Id, JsonSerializer.Deserialize(Store.GetCommand(c.Id)!.Payload!, ProtocolJson.Default.InstallUpdatesPayload)!.Keys.ToList())).ToList();

    [Fact]
    public async Task A_ring_starts_what_it_says_and_never_a_new_macOS()
    {
        var mac = await EnrollAsync("STUDIO");
        Report(mac, All);
        Store.AutoApprove(mac);
        Assert.Empty(Installs(mac));

        SetRing(s => s with { MacQuietAuto = true, MacSystemAuto = true, MacSystemDelayDays = 7, MacAutomatic = true });
        Store.AutoApprove(mac);
        Assert.Equal([Safari], Assert.Single(Installs(mac)).Keys);
        Assert.True(Store.GetAgentSettingsFor(mac).MacAutomaticUpdates);

        _factory.Time.Advance(TimeSpan.FromDays(8));
        Store.AutoApprove(mac);
        Assert.Equal([Safari, System262], Installs(mac).SelectMany(i => i.Keys).Order());
        SetRing(s => s with { Paused = true });
        Assert.False(Store.GetAgentSettingsFor(mac).MacAutomaticUpdates);
    }

    [Fact]
    public async Task An_update_only_the_person_can_start_is_asked_for_daily_until_its_in()
    {
        var mac = await EnrollAsync("STUDIO");
        Report(mac, All[..2]);
        Assert.Equal(1, Store.Approve([new ApprovalItem(UpdateKinds.MacOS, System262, [mac])], "tim"));
        void Ask() => Store.RecordResults(mac, [new CommandResult(Installs(mac).Single().Id, true, "0 of 1", _factory.Time.GetUtcNow(), [new ItemResult(System262, false, "Downloaded. Somebody has to start it.", Waiting: true)])]);
        Ask();
        var row = Store.GetDeviceUpdates(mac).Updates.Single(u => u.Key == System262);
        Assert.Equal(("approved", "Downloaded. Somebody has to start it.", true), (row.ApprovalStatus, row.ApprovalMessage, row.MayRestart));
        Assert.Equal(0, Store.RetryOpenApps(mac));

        _factory.Time.Advance(TimeSpan.FromHours(23));
        Assert.Equal(1, Store.RetryOpenApps(mac));
        Ask();

        // Installed at the Mac: it's gone from the list, and the history says so.
        Report(mac, All[..1]);
        Store.AutoApprove(mac);
        Assert.Empty(History(mac));   // gone from the list, but the Mac still has the old version
        Now(mac, "26.2");
        Store.AutoApprove(mac);
        var done = Assert.Single(History(mac));
        Assert.Equal((System262, true, "tim"), (done.Key, done.Ok, done.ApprovedBy));
        Store.AutoApprove(mac);
        Assert.Single(History(mac));
    }

    [Fact]
    public async Task An_update_replaced_by_a_newer_one_isnt_called_installed()
    {
        var mac = await EnrollAsync("STUDIO");
        Report(mac, All[1]);
        Store.Approve([new ApprovalItem(UpdateKinds.MacOS, System262, [mac])], "tim");
        Store.RecordResults(mac, [new CommandResult(Installs(mac).Single().Id, true, "", _factory.Time.GetUtcNow(), [new ItemResult(System262, false, "Asked", Waiting: true)])]);
        Report(mac, new MacUpdate("macOS Tahoe 26.3-25D10", "macOS Tahoe 26.3", "26.3", 1, true, false));
        Store.AutoApprove(mac);
        Assert.Empty(History(mac));
    }

    /// <summary>The Mac says which macOS it has now.</summary>
    private void Now(Guid mac, string version) => Store.RecordCheckIn(mac, "0.13.0", null, new InventorySnapshot("STUDIO", "macOS " + version, version, null, null, null, null, null, 8, 1, null, [], [], _factory.Time.GetUtcNow())
        with { Platform = AgentPlatforms.MacOS }, Guid.NewGuid().ToString());

    [Fact]
    public async Task A_check_that_failed_doesnt_empty_the_list()
    {
        var mac = await EnrollAsync("STUDIO");
        void Send(UpdateReport r) => Store.SaveUpdateReport(mac, r, Guid.NewGuid().ToString());
        List<string> Waiting() => Store.GetDeviceUpdates(mac).Updates.Select(u => u.Key).Order(StringComparer.Ordinal).ToList();
        var at = _factory.Time.GetUtcNow();
        var app = new AppUpdate("cask.slack", "Slack", "1", "2", "homebrew");
        Send(new UpdateReport([app], [], at, false, Mac: All[..1]));
        Store.Approve([new ApprovalItem(UpdateKinds.App, "cask.slack", [mac])], "tim");
        Send(new UpdateReport([], [], at, false, "App updates: no internet", null, Mac: All[..1]));
        Assert.Equal([Safari, "cask.slack"], Waiting());
        Send(new UpdateReport([app], [], at, false, null, "macOS updates: no internet", Mac: []));
        Assert.Equal([Safari, "cask.slack"], Waiting());
        Assert.Equal("approved", Store.GetDeviceUpdates(mac).Updates.Single(u => u.Kind == UpdateKinds.App).ApprovalStatus);
        Send(new UpdateReport([], [], at, false, Mac: []));
        Assert.Empty(Waiting());
    }

    private async Task SeedLibraryAsync()
    {
        var folder = Path.Combine(_factory.DataDirectory, "library");
        Directory.CreateDirectory(folder);
        var apps = await MacApps.ReadAsync(new MemoryStream(Encoding.UTF8.GetBytes(LinuxAgentMacSoftwareTests.Casks)), 0, CancellationToken.None);
        var file = Path.Combine(folder, "mac-apps.json");
        await File.WriteAllBytesAsync(file, JsonSerializer.SerializeToUtf8Bytes(apps, MacAppsJson.Default.ListMacApp));
        File.SetLastWriteTimeUtc(file, _factory.Time.GetUtcNow().UtcDateTime);
    }

    [Fact]
    public async Task Mac_apps_come_from_the_library_and_only_go_to_macs()
    {
        await SeedLibraryAsync();
        var mac = await EnrollAsync("STUDIO");
        var pc = await EnrollAsync("PC-1", AgentPlatforms.Windows);

        var page = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/library/browse?platform=macos&take=10");
        Assert.Equal(2, page.GetProperty("total").GetInt32());
        Assert.Equal("example.com", page.GetProperty("apps").EnumerateArray().Single(a => a.GetProperty("id").GetString() == "cask.example-writer").GetProperty("publisher").GetString());
        var details = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/library/app?id=cask.example-writer");
        Assert.Equal(JsonValueKind.Null, details.GetProperty("package").ValueKind);

        Assert.Equal(HttpStatusCode.NotFound, (await _admin.PostAsJsonAsync("/api/admin/catalog", new { id = "cask.made-up", name = "Made up" })).StatusCode);
        (await _admin.PostAsJsonAsync("/api/admin/catalog", new { id = "cask.example-writer", name = "Writer", selfService = true })).EnsureSuccessStatusCode();
        (await _admin.PostAsJsonAsync("/api/admin/catalog", new { id = "Zoom.Zoom", name = "Zoom" })).EnsureSuccessStatusCode();
        var app = Store.GetCatalogApp("cask.example-writer")!;
        Assert.Equal(("Example Writer", AgentPlatforms.MacOS), (app.Detect, app.Platform));
        Assert.Empty(Store.ListAppAssignments(Store.CatalogKey(app.Id)));   // nobody could pick it on a Mac

        // Sent to everything: each app only reaches its own kind.
        (await _admin.PostAsJsonAsync("/api/admin/catalog/jobs", new { appIds = new[] { "cask.example-writer", "Zoom.Zoom" }, deviceIds = new[] { mac, pc }, uninstall = false })).EnsureSuccessStatusCode();
        string Payload(Guid d) => Store.GetCommand(Assert.Single(Store.ListCommands(d), c => c.Kind == CommandKinds.InstallApps).Id)!.Payload!;
        Assert.Contains("cask.example-writer", Payload(mac), StringComparison.Ordinal);
        Assert.DoesNotContain("Zoom.Zoom", Payload(mac), StringComparison.Ordinal);
        Assert.DoesNotContain("cask.", Payload(pc), StringComparison.Ordinal);
        var onlyPc = await _admin.PostAsJsonAsync("/api/admin/catalog/jobs", new { appIds = new[] { "cask.example-writer" }, deviceIds = new[] { pc }, uninstall = false });
        Assert.Contains("macs_only", await onlyPc.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // Imaging installs Windows, so it only offers Windows apps.
        Assert.DoesNotContain("cask.", await _admin.GetStringAsync("/api/admin/imaging"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_required_mac_app_installs_on_macs_and_is_found_by_its_exact_name()
    {
        await SeedLibraryAsync();
        var mac = await EnrollAsync("STUDIO");
        var pc = await EnrollAsync("PC-1", AgentPlatforms.Windows);
        (await _admin.PostAsJsonAsync("/api/admin/catalog", new { id = "cask.example-writer", name = "Writer" })).EnsureSuccessStatusCode();
        var key = Store.CatalogKey("cask.example-writer");
        // Available: in the DeviceHaven app on Macs, with the Mac list's own facts, and nowhere on a PC.
        Assert.Null(Store.SetAppAssignments(key, [new AppAssignmentInput(AppIntents.Available, AppTargetKinds.Every, null, null)], "tim"));
        var offered = Assert.Single(Store.PortalAppsFor(mac, _ => ("Office and productivity", "2.5.1")));
        Assert.Equal(("cask.example-writer", "Writer", "available", "2.5.1"), (offered.Id, offered.Name, offered.Intent, offered.Version));
        Assert.Empty(Store.PortalAppsFor(pc));
        Store.HandleSelfService(mac, "STUDIO", [new SelfServiceRequest(Guid.NewGuid(), "cask.example-writer", "sam", _factory.Time.GetUtcNow()), new SelfServiceRequest(Guid.NewGuid(), "cask.other", "sam", _factory.Time.GetUtcNow())]);
        Assert.Equal("installing", Assert.Single(Store.PortalAppsFor(mac)).Status);
        Assert.Contains(Store.ReadAudit(50), a => a.Action == "selfservice.refused" && a.Detail == "cask.other");
        Assert.Null(Store.SetAppAssignments(key, [new AppAssignmentInput(AppIntents.Required, AppTargetKinds.Every, null, null)], "tim"));

        void Has(Guid device, params string[] apps) => Store.RecordCheckIn(device, "0.13.0", null, new InventorySnapshot("X", device == pc ? "Windows 11 Pro" : "macOS 26.1", "26.1", null, null, null, null, null, 8, 1, null, [],
            apps.Select(a => new InstalledApp(a, "2.5.1", null)).ToList(), _factory.Time.GetUtcNow()) with { Platform = device == pc ? AgentPlatforms.Windows : AgentPlatforms.MacOS }, Guid.NewGuid().ToString());
        Has(mac, "Example Writer Helper");
        Has(pc, "Something");
        Store.EnforceAppAssignments(mac);
        Store.EnforceAppAssignments(pc);
        Assert.Single(Store.ListCommands(mac), c => c.Kind == CommandKinds.InstallApps);
        Assert.DoesNotContain(Store.ListCommands(pc), c => c.Kind == CommandKinds.InstallApps);

        var second = await EnrollAsync("MINI");
        Has(second, "Example Writer");
        Store.EnforceAppAssignments(second);
        Assert.DoesNotContain(Store.ListCommands(second), c => c.Kind == CommandKinds.InstallApps);
        var status = Store.GetCatalogAppStatus("cask.example-writer", _ => "2.5.1")!.Value;
        Assert.Equal(AppStatuses.Installed, status.Devices.Single(d => d.DeviceId == second).Status);
        Assert.DoesNotContain(status.Devices, d => d.DeviceId == pc);
    }
}
