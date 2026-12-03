using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Imaging;
using DeviceHaven.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace DeviceHaven.Server.Tests;

/// <summary>Smart groups (PCs chosen by rules), security baselines and settings drift.</summary>
public sealed class SmartGroupTests : IDisposable
{
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;

    public SmartGroupTests() => _admin = _factory.CreateAdminClient();

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
    }

    private Store Store => _factory.Services.GetRequiredService<Store>();

    private async Task<Guid> EnrollAsync(string host, Func<InventorySnapshot, InventorySnapshot>? change = null)
    {
        var code = await _factory.CreateCodeAsync();
        using var client = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var response = await client.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, host, "Windows 11 Pro", "10.0.26200", "0.13.0"));
        var id = (await response.Content.ReadFromJsonAsync<EnrollResponse>())!.DeviceId;
        var inventory = ServerSecurityTests.SampleInventory() with { Hostname = host };
        if (change is not null) inventory = change(inventory);
        Store.RecordCheckIn(id, "0.13.0", "10.0.0.5", inventory, InventoryHash.Compute(inventory));
        return id;
    }

    private static InventorySnapshot At(InventorySnapshot i, string ip) => i with
    {
        Networks = [new NetworkAdapter("Ethernet", "A4:BB:6D:12:34:56", [ip], [], "10.0.0.1", "Ethernet", 1000)],
    };

    private async Task<JsonElement> SaveAsync(object body, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await _admin.PostAsJsonAsync("/api/admin/smart-groups", body);
        Assert.True(response.StatusCode == expected, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task Rules_pick_pcs_by_model_build_ip_range_tag_and_software()
    {
        var old = await EnrollAsync("OLD-DELL", i => At(i with { Model = "OptiPlex 7020", OsBuild = "24H2 (26100.4946)" }, "10.0.20.15"));
        var lenovo = await EnrollAsync("LENOVO-1", i => At(i with { Manufacturer = "LENOVO", Model = "ThinkPad T14", OsBuild = "25H2 (26200.7171)",
            Apps = [new InstalledApp("Zoom Workplace", "6.2.0", "Zoom")] }, "10.0.30.8"));
        var newDell = await EnrollAsync("NEW-DELL", i => At(i with { Model = "OptiPlex 7020", OsBuild = "25H2 (26200.7171)" }, "10.0.20.99"));
        await _admin.PutAsJsonAsync($"/api/admin/devices/{lenovo}/asset", new DeviceAsset(Tags: ["Finance"]));

        async Task<HashSet<Guid>> Members(long id) =>
            (await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/smart-groups/{id}/devices"))!
                .EnumerateArray().Select(d => d.GetProperty("id").GetGuid()).ToHashSet();

        var oldBuilds = await SaveAsync(new { name = "Behind on Windows", match = "all", rules = new[] { new { field = "build", op = "below", value = "26200" } } });
        Assert.Equal([old], await Members(oldBuilds.GetProperty("id").GetInt64()));

        var floor2 = await SaveAsync(new
        {
            name = "Second floor Dells", match = "all",
            rules = new[] { new { field = "ip", op = "in-range", value = "10.0.20.0/24" }, new { field = "manufacturer", op = "contains", value = "dell" } },
        });
        Assert.Equal([old, newDell], await Members(floor2.GetProperty("id").GetInt64()));

        var any = await SaveAsync(new
        {
            name = "Finance or Zoom", match = "any",
            rules = new[] { new { field = "tag", op = "has", value = "finance" }, new { field = "app", op = "installed", value = "zoom" } },
        });
        Assert.Equal([lenovo], await Members(any.GetProperty("id").GetInt64()));

        var list = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/smart-groups");
        Assert.Equal(2, list.EnumerateArray().Single(g => g.GetProperty("name").GetString() == "Second floor Dells").GetProperty("devices").GetInt32());

        // Preview shows who would match before saving.
        var preview = await (await _admin.PostAsJsonAsync("/api/admin/smart-groups/preview",
            new { match = "all", rules = new[] { new { field = "model", op = "is", value = "optiplex 7020" } } })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, preview.GetProperty("count").GetInt32());

        // Bad rules and duplicate names are refused; technicians can't change smart groups.
        await SaveAsync(new { name = "Bad", match = "all", rules = new[] { new { field = "ip", op = "in-range", value = "10.0.20" } } }, HttpStatusCode.BadRequest);
        await SaveAsync(new { name = "Bad", match = "all", rules = new[] { new { field = "colour", op = "is", value = "red" } } }, HttpStatusCode.BadRequest);
        await SaveAsync(new { name = "behind on windows", match = "all", rules = new[] { new { field = "build", op = "below", value = "1" } } }, HttpStatusCode.Conflict);
        using var tech = _factory.CreateAdminClient(Security.Roles.Technician);
        Assert.Equal(HttpStatusCode.Forbidden, (await tech.PostAsJsonAsync("/api/admin/smart-groups",
            new { name = "Mine", match = "all", rules = new[] { new { field = "model", op = "is", value = "x" } } })).StatusCode);
    }

    [Fact]
    public async Task Configurations_aimed_at_a_smart_group_follow_its_members()
    {
        var a = await EnrollAsync("SG-A", i => i with { OsBuild = "24H2 (26100.4946)" });
        var b = await EnrollAsync("SG-B", i => i with { OsBuild = "25H2 (26200.7171)" });
        var smart = (await SaveAsync(new { name = "Old Windows", match = "all", rules = new[] { new { field = "build", op = "below", value = "26200" } } }))
            .GetProperty("id").GetInt64();

        var created = await _admin.PostAsJsonAsync("/api/admin/configurations", new
        {
            name = "Old Windows printers", type = "printers", settings = new { printers = new[] { new { name = "Office", address = "10.0.0.40" } } },
            targets = new[] { new { kind = "smart", id = smart.ToString() } },
        });
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        Assert.Single(Store.GetDeviceGroup(a).Policy.Printers!);
        Assert.Empty(Store.GetDeviceGroup(b).Policy.Printers ?? []);

        // PC-A updates Windows and leaves the smart group, so the configuration comes off.
        var updated = ServerSecurityTests.SampleInventory() with { Hostname = "SG-A", OsBuild = "25H2 (26200.7171)" };
        Store.RecordCheckIn(a, "0.13.0", "10.0.0.5", updated, InventoryHash.Compute(updated));
        _factory.Time.Advance(TimeSpan.FromMinutes(2));
        Assert.Empty(Store.GetDeviceGroup(a).Policy.Printers ?? []);

        // A smart group a configuration uses can't be deleted.
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.DeleteAsync($"/api/admin/smart-groups/{smart}")).StatusCode);
    }

    [Fact]
    public async Task Baselines_measure_pcs_and_deploy_as_a_configuration()
    {
        var a = await EnrollAsync("BASE-A");
        var b = await EnrollAsync("BASE-B");
        var lab = (await (await _admin.PostAsJsonAsync("/api/admin/groups", new { name = "Lab" })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
        await _admin.PutAsJsonAsync($"/api/admin/devices/{b}/group", new { groupId = lab });

        var baselines = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/baselines");
        var microsoft = baselines.EnumerateArray().Single(x => x.GetProperty("id").GetString() == "microsoft-win11");
        var total = microsoft.GetProperty("checks").GetArrayLength();
        Assert.True(total >= 25);
        Assert.Equal(0, microsoft.GetProperty("summary").GetProperty("meeting").GetInt32());

        // Every baseline setting must exist in the catalog with a valid value.
        foreach (var check in Baselines.All.SelectMany(x => x.Checks))
            Assert.NotNull(PolicyCatalog.Normalize(check.Entry));

        // Deploy to the Lab group only.
        var deployed = await _admin.PostAsJsonAsync("/api/admin/baselines/microsoft-win11/configuration",
            new { targets = new[] { new { kind = "group", id = lab.ToString() } } });
        Assert.True(deployed.IsSuccessStatusCode, await deployed.Content.ReadAsStringAsync());
        var config = Store.GetConfiguration((await deployed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64())!;
        Assert.Equal("Microsoft security baseline", config.Name);
        Assert.Equal(ConfigurationTypes.Policies, config.Type);

        var detail = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/baselines/microsoft-win11");
        var pcs = detail.GetProperty("devices").EnumerateArray().ToDictionary(d => d.GetProperty("id").GetGuid());
        Assert.Equal(total, pcs[b].GetProperty("met").GetInt32());
        Assert.Equal("pending", pcs[b].GetProperty("status").GetString());   // not applied yet
        Assert.Equal(0, pcs[a].GetProperty("met").GetInt32());

        // PC-B applies it: now it meets the baseline.
        var wanted = Store.ListDeviceSecurity(b).Single().WantedPolicyHash!;
        Store.SavePolicyResult(b, new PolicyReport(wanted, 40, 0, null, _factory.Time.GetUtcNow(), true));
        detail = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/baselines/microsoft-win11");
        Assert.Equal(1, detail.GetProperty("summary").GetProperty("meeting").GetInt32());

        // A stricter lock time still counts; a looser one doesn't.
        var lockCheck = Baselines.Get("microsoft-win11")!.Checks.Single(c => c.Setting == "lock-idle");
        Assert.True(lockCheck.Passes(new Dictionary<string, string?> { ["lock-idle"] = "10" }));
        Assert.False(lockCheck.Passes(new Dictionary<string, string?> { ["lock-idle"] = "30" }));

        // A second deploy gets its own name. Viewers can look but not deploy.
        var again = await _admin.PostAsJsonAsync("/api/admin/baselines/microsoft-win11/configuration", new { targets = Array.Empty<object>() });
        Assert.Equal("Microsoft security baseline (2)", (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString());
        using var viewer = _factory.CreateAdminClient(Security.Roles.Viewer);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/admin/baselines/microsoft-win11/configuration", new { })).StatusCode);
    }

    [Fact]
    public async Task Drift_reported_by_pcs_is_kept_named_and_not_repeated_every_check()
    {
        var pc = await EnrollAsync("DRIFT-PC");
        var report = new PolicyReport("h", 10, 0, null, _factory.Time.GetUtcNow(), true,
            Corrected: [@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System|EnableLUA", @"SOFTWARE\Custom\Thing|Value"]);
        Store.SavePolicyResult(pc, report);
        Store.SavePolicyResult(pc, report);   // the same values again within the hour: logged once

        var drift = await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/drift?device={pc}");
        Assert.Equal(2, drift.GetArrayLength());
        var uac = drift.EnumerateArray().Single(d => d.GetProperty("setting").ValueKind == JsonValueKind.String);
        Assert.Equal("uac-on", uac.GetProperty("setting").GetString());
        Assert.Equal("User Account Control on", uac.GetProperty("title").GetString());

        _factory.Time.Advance(TimeSpan.FromHours(2));
        Store.SavePolicyResult(pc, report);
        Assert.Equal(4, (await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/drift?device={pc}")).GetArrayLength());

        // The stored result doesn't keep the list (it's in the drift log).
        Assert.Null(Store.ListDeviceSecurity(pc).Single().Policy!.Corrected);
    }
}
