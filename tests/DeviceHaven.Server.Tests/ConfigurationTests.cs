using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Imaging;
using DeviceHaven.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace DeviceHaven.Server.Tests;

/// <summary>Configurations: built once, deployed to groups and PCs, with exclusions, priority and per-PC status.</summary>
public sealed class ConfigurationTests : IDisposable
{
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;
    private readonly HttpClient _client;

    public ConfigurationTests()
    {
        _admin = _factory.CreateAdminClient();
        _client = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
    }

    public void Dispose()
    {
        _admin.Dispose();
        _client.Dispose();
        _factory.Dispose();
    }

    private Store Store => _factory.Services.GetRequiredService<Store>();

    private async Task<Guid> EnrollAsync(string host)
    {
        var code = await _factory.CreateCodeAsync();
        var response = await _client.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, host, "Windows 11 Pro", "10.0.26300", "0.12.0"));
        return (await response.Content.ReadFromJsonAsync<EnrollResponse>())!.DeviceId;
    }

    private async Task<long> CreateAsync(object body)
    {
        var response = await _admin.PostAsJsonAsync("/api/admin/configurations", body);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
    }

    private UpdatePolicy Effective(Guid id) => Store.GetDeviceGroup(id).Policy;

    [Fact]
    public async Task Updates_page_lists_pcs_where_windows_installs_updates_itself_and_takes_them_over()
    {
        var a = await EnrollAsync("SELF-A");
        var b = await EnrollAsync("SELF-B");
        var c = await EnrollAsync("SELF-C");
        var lab = (await (await _admin.PostAsJsonAsync("/api/admin/groups", new { name = "Lab" })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
        await _admin.PutAsJsonAsync($"/api/admin/devices/{b}/group", new { groupId = lab });

        async Task<List<string>> SelfInstalling() =>
            (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/updates/control")).GetProperty("selfInstalling")
                .EnumerateArray().Select(d => d.GetProperty("hostname").GetString()!).Order().ToList();

        Assert.Equal(["SELF-A", "SELF-B", "SELF-C"], await SelfInstalling());

        // A Windows Update control already aimed at PC-A only, leaving PC-C out on purpose.
        var control = await CreateAsync(new
        {
            name = "Updates", type = "windows-update", settings = new { },
            targets = new object[] { new { kind = "device", id = a.ToString() }, new { kind = "device", id = c.ToString(), exclude = true } },
        });
        Assert.Equal(["SELF-B"], await SelfInstalling());

        using (var viewer = _factory.CreateAdminClient(Security.Roles.Viewer))
            Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync("/api/admin/updates/control", null)).StatusCode);

        var took = await _admin.PostAsync("/api/admin/updates/control", null);
        Assert.Equal(1, (await took.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("devices").GetInt32());
        Assert.Empty(await SelfInstalling());
        Assert.True(Effective(b).WindowsManaged);
        Assert.False(Effective(c).WindowsManaged);   // still left out, as chosen
        Assert.Single(Store.ListConfigurations(), x => x.Type == ConfigurationTypes.WindowsUpdate);
        Assert.Contains(Store.GetConfiguration(control)!.Targets, t => t.Kind == TargetKinds.Group && t.Id == lab.ToString() && !t.Exclude);
    }

    [Fact]
    public async Task Taking_over_updates_with_no_control_yet_creates_one_for_every_group()
    {
        var a = await EnrollAsync("NEW-A");
        Assert.False(Effective(a).WindowsManaged);
        await _admin.PostAsync("/api/admin/updates/control", null);
        var config = Assert.Single(Store.ListConfigurations(), x => x.Type == ConfigurationTypes.WindowsUpdate);
        Assert.Contains(config.Targets, t => t.Kind == TargetKinds.Group && t.Id == "1");
        Assert.True(Effective(a).WindowsManaged);
    }

    [Fact]
    public async Task The_one_time_updates_question_is_remembered_and_only_devicehaven_takes_over()
    {
        var a = await EnrollAsync("ASK-A");
        Assert.Equal(JsonValueKind.Null, (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/setup/updates-choice")).GetProperty("choice").ValueKind);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PutAsJsonAsync("/api/admin/setup/updates-choice", new { choice = "maybe" })).StatusCode);

        var r = await _admin.PutAsJsonAsync("/api/admin/setup/updates-choice", new { choice = "devicehaven" });
        Assert.Equal(1, (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("devices").GetInt32());
        Assert.True(Effective(a).WindowsManaged);
        Assert.Equal("devicehaven", (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/setup/updates-choice")).GetProperty("choice").GetString());

        using var viewer = _factory.CreateAdminClient(Security.Roles.Viewer);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync("/api/admin/setup/updates-choice", new { choice = "windows" })).StatusCode);
    }

    [Fact]
    public async Task A_new_server_asks_how_it_is_reached_once()
    {
        Assert.False((await _admin.GetFromJsonAsync<JsonElement>("/api/admin/setup/server")).GetProperty("done").GetBoolean());
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PutAsync("/api/admin/setup/server", null)).StatusCode);
        Assert.True((await _admin.GetFromJsonAsync<JsonElement>("/api/admin/setup/server")).GetProperty("done").GetBoolean());
    }

    [Fact]
    public async Task A_pc_can_be_given_a_name_and_go_back_to_its_computer_name()
    {
        var a = await EnrollAsync("DESKTOP-ABC123");
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PutAsJsonAsync($"/api/admin/devices/{a}/name", new { name = "  Dad's laptop " })).StatusCode);
        var d = (await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/devices/{a}")).GetProperty("device");
        Assert.Equal("Dad's laptop", d.GetProperty("displayName").GetString());
        Assert.Equal("DESKTOP-ABC123", d.GetProperty("hostname").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PutAsJsonAsync($"/api/admin/devices/{a}/name", new { name = new string('x', 65) })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.PutAsJsonAsync($"/api/admin/devices/{Guid.NewGuid()}/name", new { name = "x" })).StatusCode);
        using var viewer = _factory.CreateAdminClient(Security.Roles.Viewer);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync($"/api/admin/devices/{a}/name", new { name = "x" })).StatusCode);

        await _admin.PutAsJsonAsync($"/api/admin/devices/{a}/name", new { name = "" });
        d = (await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/devices/{a}")).GetProperty("device");
        Assert.Equal(JsonValueKind.Null, d.GetProperty("displayName").ValueKind);
    }

    [Fact]
    public async Task Choosing_devicehaven_before_any_pc_enrols_still_covers_new_pcs()
    {
        await _admin.PutAsJsonAsync("/api/admin/setup/updates-choice", new { choice = "devicehaven" });
        var a = await EnrollAsync("LATER-A");
        Assert.True(Effective(a).WindowsManaged);
    }

    [Fact]
    public async Task Picked_pcs_can_be_added_to_or_left_out_of_a_configuration()
    {
        var a = await EnrollAsync("PICK-A");
        var b = await EnrollAsync("PICK-B");
        var id = await CreateAsync(new
        {
            name = "Office printer", type = "printers", settings = new { printers = new[] { new { name = "Office", address = "10.0.0.40" } } },
            targets = Array.Empty<object>(),
        });
        Assert.Empty(Effective(a).Printers ?? []);

        var added = await _admin.PostAsJsonAsync($"/api/admin/configurations/{id}/devices", new { deviceIds = new[] { a, b, Guid.NewGuid() } });
        Assert.Equal(2, (await added.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("devices").GetInt32());
        Assert.Single(Effective(a).Printers!);
        Assert.Single(Effective(b).Printers!);

        // Leaving PC-B out replaces its earlier target rather than adding a second one.
        await _admin.PostAsJsonAsync($"/api/admin/configurations/{id}/devices", new { deviceIds = new[] { b }, exclude = true });
        var config = Store.GetConfiguration(id)!;
        Assert.Equal(2, config.Targets.Count);
        Assert.True(config.Targets.Single(t => t.Id == b.ToString()).Exclude);
        Assert.Empty(Effective(b).Printers ?? []);
        Assert.Equal(3, config.Revision);

        Assert.Equal(HttpStatusCode.BadRequest,
            (await _admin.PostAsJsonAsync($"/api/admin/configurations/{id}/devices", new { deviceIds = Array.Empty<Guid>() })).StatusCode);
        using var viewer = _factory.CreateAdminClient(Security.Roles.Viewer);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await viewer.PostAsJsonAsync($"/api/admin/configurations/{id}/devices", new { deviceIds = new[] { a } })).StatusCode);
    }

    [Fact]
    public async Task Targets_exclusions_pausing_and_priority_decide_what_a_pc_gets()
    {
        var a = await EnrollAsync("PC-A");
        var b = await EnrollAsync("PC-B");
        var lab = (await (await _admin.PostAsJsonAsync("/api/admin/groups", new { name = "Lab" })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
        await _admin.PutAsJsonAsync($"/api/admin/devices/{b}/group", new { groupId = lab });

        // Everyone gets the office printer, except PC-A.
        var printers = await CreateAsync(new
        {
            name = "Office printer", type = "printers", settings = new { printers = new[] { new { name = "Office", address = "10.0.0.40" } } },
            targets = new object[] { new { kind = "group", id = "1" }, new { kind = "group", id = lab.ToString(System.Globalization.CultureInfo.InvariantCulture) }, new { kind = "device", id = a.ToString(), exclude = true } },
        });
        Assert.Empty(Effective(a).Printers ?? []);
        Assert.Equal("Office", Assert.Single(Effective(b).Printers!).Name);

        // Two Windows settings configurations disagree: the higher priority wins.
        await CreateAsync(new { name = "Lock after 15", type = "policies", priority = 10, settings = new { settings = new[] { "lock-idle=15" } }, targets = new[] { new { kind = "device", id = b.ToString() } } });
        await CreateAsync(new { name = "Lock after 5", type = "policies", priority = 90, settings = new { settings = new[] { "lock-idle=5" } }, targets = new[] { new { kind = "device", id = b.ToString() } } });
        Assert.Contains("lock-idle=5", Effective(b).Settings!);
        Assert.DoesNotContain("lock-idle=15", Effective(b).Settings!);

        // A configuration only keeps its own kind of settings.
        var keepOwn = await CreateAsync(new { name = "Sneaky", type = "printers", settings = new { windowsManaged = true, blockedApps = new[] { "steam.exe" } }, targets = new[] { new { kind = "device", id = a.ToString() } } });
        Assert.False(Effective(a).WindowsManaged);
        Assert.Empty(Effective(a).BlockedApps ?? []);

        // Paused: off the PC (and the fingerprint changes so the PC takes it off).
        var before = PolicyCatalog.Resolve(Effective(b)).Hash;
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PostAsync($"/api/admin/configurations/{printers}/pause", null)).StatusCode);
        Assert.Empty(Effective(b).Printers ?? []);
        Assert.NotEqual(before, PolicyCatalog.Resolve(Effective(b)).Hash);

        // Re-apply changes the fingerprint even though nothing else did.
        before = PolicyCatalog.Resolve(Effective(a)).Hash;
        await _admin.PostAsync($"/api/admin/configurations/{keepOwn}/reapply", null);
        Assert.NotEqual(before, PolicyCatalog.Resolve(Effective(a)).Hash);

        var audit = await _admin.GetStringAsync("/api/admin/audit");
        Assert.Contains("configuration.created", audit, StringComparison.Ordinal);
        Assert.Contains("configuration.pause", audit, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Each_pc_shows_pending_applied_or_failed()
    {
        var a = await EnrollAsync("PC-A");
        var id = await CreateAsync(new
        {
            name = "Front desk printer", type = "printers", settings = new { printers = new[] { new { name = "Front desk", address = "10.0.0.41" } } },
            targets = new[] { new { kind = "device", id = a.ToString() } },
        });
        async Task<JsonElement> Status() => (await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/configurations/{id}")).GetProperty("devices")[0];
        Assert.Equal("pending", (await Status()).GetProperty("status").GetString());

        var wanted = PolicyCatalog.Resolve(Effective(a)).Hash;
        Store.SavePolicyResult(a, new PolicyReport(wanted, 3, 0, null, DateTimeOffset.UtcNow, Extras: true));
        Assert.Equal("applied", (await Status()).GetProperty("status").GetString());

        Store.SavePolicyResult(a, new PolicyReport(wanted, 2, 1, ["Printer Front desk: The driver isn't on this PC."], DateTimeOffset.UtcNow, Extras: true));
        var failed = await Status();
        Assert.Equal("failed", failed.GetProperty("status").GetString());
        Assert.Contains("driver", failed.GetProperty("message").GetString(), StringComparison.Ordinal);

        Store.SavePolicyResult(a, new PolicyReport(wanted, 3, 0, null, DateTimeOffset.UtcNow, Extras: false));
        Assert.Equal("old-agent", (await Status()).GetProperty("status").GetString());

        var list = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/configurations");
        Assert.Equal(1, list[0].GetProperty("counts").GetProperty("failed").GetInt32());
        var onPc = await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/devices/{a}/configurations");
        Assert.Equal("Front desk printer", onPc[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task Group_settings_move_to_configurations_and_pcs_get_the_same_values()
    {
        var pc = await EnrollAsync("PC-A");
        Store.UpdateGroup(1, "Everyone", new UpdatePolicy(
            WindowsAuto: AutoModes.Security, WindowsManaged: true,
            Settings: ["lock-idle=10", "usb-read-only"], BlockedApps: ["steam.exe"],
            Printers: [new PrinterSetting("Office", "10.0.0.40", DeployRules.DefaultDriver)],
            Browser: new BrowserPolicy(NoPasswordManager: true)));
        static IEnumerable<string> Values(UpdatePolicy p) => PolicyCatalog.Resolve(p).Values.Select(v => $"{v.Path}|{v.Name}|{v.Value}").Order();
        var before = Values(Effective(pc)).ToList();

        Assert.Equal(5, Store.MoveGroupSettingsToConfigurations(evenIfDone: true));
        var group = Store.ListGroups().Single(g => g.Id == 1).Policy;
        Assert.Equal(AutoModes.Security, group.WindowsAuto);   // update rules stay on the group
        Assert.False(group.WindowsManaged);
        Assert.Empty(group.Printers ?? []);
        Assert.Empty(group.Settings ?? []);
        Assert.Equal(before, Values(Effective(pc)).ToList());
        Assert.Equal("Office", Assert.Single(Effective(pc).Printers!).Name);
        Assert.Contains(Store.ListConfigurations(), c => c.Name == "Everyone: Programs and USB drives" && c.Settings.Settings!.Contains("usb-read-only"));
        Assert.Equal(0, Store.MoveGroupSettingsToConfigurations());   // only once
    }

    [Fact]
    public async Task Configurations_that_cant_work_are_refused()
    {
        var bad = await _admin.PostAsJsonAsync("/api/admin/configurations", new { name = "x", type = "nonsense", targets = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        bad = await _admin.PostAsJsonAsync("/api/admin/configurations", new { name = "x", type = "printers", targets = new[] { new { kind = "group", id = "999" } } });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        bad = await _admin.PostAsJsonAsync("/api/admin/configurations", new { name = "x", type = "wifi", settings = new { wifi = new[] { new { ssid = "Office", security = "wpa2" } } }, targets = Array.Empty<object>() });
        Assert.Contains("password for Office", await bad.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var viewer = _factory.CreateAdminClient("viewer");
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/admin/configurations", new { name = "x", type = "printers", targets = Array.Empty<object>() })).StatusCode);
    }
}
