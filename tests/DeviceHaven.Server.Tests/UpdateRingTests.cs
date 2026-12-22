using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Security;
using DeviceHaven.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace DeviceHaven.Server.Tests;

/// <summary>Update rings: which ring each PC is in, moving old group settings into rings, and what a ring approves.</summary>
public sealed class UpdateRingTests : IDisposable
{
    private const string Cumulative = "11111111-2222-3333-4444-555555555555";
    private const string Defender = "77777777-2222-3333-4444-555555555555";
    private const string Upgrade = "88888888-2222-3333-4444-555555555555";
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;

    public UpdateRingTests() => _admin = _factory.CreateAdminClient();

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
    }

    private Store Store => _factory.Services.GetRequiredService<Store>();

    private async Task<Guid> EnrollAsync(string host)
    {
        var code = await _factory.CreateCodeAsync();
        using var client = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var response = await client.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, host, "Windows 11 Pro", "10.0.26100", "0.13.0"));
        return (await response.Content.ReadFromJsonAsync<EnrollResponse>())!.DeviceId;
    }

    private long Group(string name, long? parent = null)
    {
        var id = Store.CreateGroup(name)!.Value;
        if (parent is { } p) Assert.Null(Store.PlaceGroup(id, p, false));
        return id;
    }

    private long DefaultRing => Store.ListRingsRaw().Single(r => r.IsDefault).Id;

    private void SetRing(long id, RingSettings settings, params RingTarget[] assigned)
    {
        var ring = Store.ListRingsRaw().Single(r => r.Id == id);
        Assert.Null(Store.SaveRing(id, new RingSave(ring.Name, ring.Description, settings, assigned.Length == 0 ? ring.Assigned : assigned), "tim"));
    }

    private long Ring(string name, RingSettings? settings = null, params RingTarget[] assigned)
    {
        var (id, error) = Store.CreateRing(name, null, "tim");
        Assert.Null(error);
        SetRing(id!.Value, settings ?? new RingSettings(), assigned);
        return id.Value;
    }

    private static RingTarget ToGroup(long id, bool excluded = false) => new(RingTargetKinds.Group, id.ToString(CultureInfo.InvariantCulture), excluded);
    private static RingTarget ToPc(Guid id, bool excluded = false) => new(RingTargetKinds.Device, id.ToString(), excluded);

    private string? RingOf(Guid pc) => Store.RingFor(pc).Ring?.Name;

    private void Report(Guid device, params WindowsUpdate[] updates) =>
        Store.SaveUpdateReport(device, new UpdateReport([], updates, _factory.Time.GetUtcNow(), false), Guid.NewGuid().ToString());

    private static WindowsUpdate Cu => new(Cumulative, "2026-12 Cumulative Update for Windows 11 Version 24H2 (KB5050001)", "KB5050001", "Critical", ["Security Updates"], 600_000_000, true);
    private static WindowsUpdate Definitions => new(Defender, "Security Intelligence Update for Microsoft Defender Antivirus - KB2267602", "KB2267602", null, ["Definition Updates"], 100_000_000, true);
    private static WindowsUpdate FeatureUpdate => new(Upgrade, "Windows 11, version 25H2", null, null, ["Upgrades"], 4_000_000_000, true);

    private string? Approval(Guid device, string key) =>
        Store.ListUpdateGroups().SelectMany(g => g.Devices.Select(d => (g.Key, d))).Where(x => x.Key == key && x.d.Id == device)
            .Select(x => x.d.ApprovalStatus).FirstOrDefault();

    [Fact]
    public async Task Every_pc_starts_in_the_everyone_ring_and_nothing_installs_by_itself()
    {
        var pc = await EnrollAsync("NEW-1");
        var ring = Assert.Single(Store.ListRings());
        Assert.Equal(("Everyone", true, 1, QualityModes.Approve), (ring.Name, ring.IsDefault, ring.Pcs, ring.Settings.Quality));
        Assert.Equal("Everyone is for every PC no other ring covers", Store.RingFor(pc).From);
        Report(pc, Cu);
        Assert.Equal(0, Store.AutoApprove(pc));
    }

    [Fact]
    public void An_exception_for_an_app_beats_the_rings_own_choice()
    {
        var ring = new RingSettings(AppsAuto: AutoModes.All, AppDelayDays: 3, IfAppOpen: "nonsense",
            AppExceptions: [new("Zoom.Zoom", "now", 9), new("Adobe.Reader", "wait", 7, " prints badly "), new("Acme.Books", "approve"), new("bad id", "now"), new("X.Y", "maybe")]).Normalize();
        Assert.Equal(3, ring.AppExceptions!.Count);
        Assert.Equal(OpenAppModes.Wait, ring.IfAppOpen);
        Assert.Equal("prints badly", ring.AppExceptions[1].Note);
        bool Allows(string id, int days) => Store.RingAllowsApp(ring, id, TimeSpan.FromDays(days));
        Assert.Equal((false, true), (Allows("Google.Chrome", 2), Allows("Google.Chrome", 3)));
        Assert.True(Allows("zoom.zoom", 0));
        Assert.Equal((false, true), (Allows("Adobe.Reader", 6), Allows("Adobe.Reader", 7)));
        Assert.False(Allows("Acme.Books", 100));
        Assert.True(Store.RingAllowsApp(ring with { AppsAuto = AutoModes.Off }, "Zoom.Zoom", TimeSpan.Zero));
        Assert.False(Store.RingAllowsApp(ring with { Paused = true }, "Zoom.Zoom", TimeSpan.Zero));
    }

    [Fact]
    public async Task A_pc_gets_the_closest_ring_and_excluded_wins()
    {
        var office = Group("Office");
        var accounts = Group("Accounts", office);
        var a = await EnrollAsync("ACC-1");
        var b = await EnrollAsync("ACC-2");
        var c = await EnrollAsync("ACC-3");
        foreach (var pc in new[] { a, b, c }) Store.SetDeviceGroup(pc, accounts);

        var broad = Ring("Office ring", null, ToGroup(office));
        Assert.Equal(["Office ring", "Office ring", "Office ring"], new[] { a, b, c }.Select(RingOf));
        Assert.Equal("Office ring is assigned to the Office group, above this PC's group", Store.RingFor(a).From);

        // The PC's own group beats the group above it, even for a ring lower in the list.
        var finance = Ring("Finance", null, ToGroup(accounts));
        Assert.Equal("Finance", RingOf(a));

        // A ring aimed at the PC itself beats its group.
        Ring("Test PCs", null, ToPc(b));
        Assert.Equal(("Test PCs", "Finance"), (RingOf(b), RingOf(a)));

        // Excluded takes that ring out for the PC: it falls back to the next one that covers it.
        SetRing(finance, new RingSettings(), ToGroup(accounts), ToPc(c, excluded: true));
        Assert.Equal("Office ring", RingOf(c));
        Assert.Equal("Finance", RingOf(a));

        // At the same level, the ring higher in the list wins.
        var second = Ring("Second office ring", null, ToGroup(office));
        SetRing(finance, new RingSettings(), ToPc(a));
        Assert.Equal("Office ring", RingOf(c));
        Assert.Null(Store.MoveRing(second, -1));
        Assert.Null(Store.MoveRing(second, -1));
        Assert.Null(Store.MoveRing(second, -1));
        Assert.Equal("Second office ring", RingOf(c));
        GC.KeepAlive(broad);

        // Excluded from the default ring too: no ring, and updates wait for you.
        SetRing(DefaultRing, new RingSettings(), ToPc(c, excluded: true));
        SetRing(second, new RingSettings(), ToGroup(office), ToPc(c, excluded: true));
        SetRing(broad, new RingSettings(), ToGroup(office), ToPc(c, excluded: true));
        Assert.Null(RingOf(c));
        Assert.Contains("wait for you to approve", Store.RingFor(c).From, StringComparison.Ordinal);

        // The PC's Updates tab says which ring and why.
        var state = await _admin.GetFromJsonAsync<DeviceUpdateState>($"/api/admin/devices/{a}/updates");
        Assert.Equal(("Finance", "Finance is assigned to this PC"), (state!.Ring, state.RingWhy));
    }

    [Fact]
    public void Group_settings_move_into_rings_once_and_pcs_keep_what_they_had()
    {
        var pilot = Group("Pilot");
        var lab = Group("Lab");
        var shop = Group("Shop");
        var sales = Group("Sales", shop);       // same as Shop: no assignment of its own
        var kiosks = Group("Kiosks", shop);     // same as Everyone: assigned to Everyone
        var window = new MaintenanceWindow([0, 6], 1, 5);
        var fast = new UpdatePolicy(WindowsAuto: AutoModes.All, SkipDrivers: false);
        Store.UpdateGroup(pilot, "Pilot", fast.Normalize());
        Store.UpdateGroup(lab, "Lab", fast.Normalize());
        var slow = new UpdatePolicy(WindowsAuto: AutoModes.Security, WindowsDelayDays: 7, Window: window, RolloutAfter: pilot, RolloutPercent: 90, DeadlineDays: 4);
        Store.UpdateGroup(shop, "Shop", slow.Normalize());
        Store.UpdateGroup(sales, "Sales", slow.Normalize());
        Store.UpdateGroup(1, "Everyone", new UpdatePolicy(WindowsAuto: AutoModes.Security, WindowsDelayDays: 3).Normalize());
        Store.UpdateGroup(kiosks, "Kiosks", new UpdatePolicy(WindowsAuto: AutoModes.Security, WindowsDelayDays: 3).Normalize());

        Assert.Equal(2, Store.MoveGroupUpdatesToRings(evenIfDone: true));
        var rings = Store.ListRings();
        Assert.Equal(["Lab, Pilot", "Everyone", "Sales, Shop"], rings.Select(r => r.Name));

        var pilotRing = rings[0];
        Assert.Equal((QualityModes.All, DriverModes.Auto, null, null), (pilotRing.Settings.Quality, pilotRing.Settings.Drivers, pilotRing.Settings.GateRingId, pilotRing.Settings.Window));
        Assert.Equal(new[] { pilot, lab }.Order(), pilotRing.Assigned.Select(t => long.Parse(t.Target, CultureInfo.InvariantCulture)).Order());

        var shopRing = rings[2];
        Assert.Equal((QualityModes.Security, 7, 4, pilotRing.Id, 90), (shopRing.Settings.Quality, shopRing.Settings.QualityDelayDays,
            shopRing.Settings.QualityDeadlineDays, shopRing.Settings.GateRingId, shopRing.Settings.GatePercent));
        Assert.Equal(window.Describe(), shopRing.Settings.Window!.Describe());
        Assert.Equal([shop], shopRing.Assigned.Select(t => long.Parse(t.Target, CultureInfo.InvariantCulture)));

        var everyone = rings[1];
        Assert.Equal((QualityModes.Security, 3), (everyone.Settings.Quality, everyone.Settings.QualityDelayDays));
        Assert.Equal([kiosks], everyone.Assigned.Select(t => long.Parse(t.Target, CultureInfo.InvariantCulture)));

        var resolver = Store.RingResolver();
        Assert.Equal(["Lab, Pilot", "Lab, Pilot", "Sales, Shop", "Sales, Shop", "Everyone", "Everyone"],
            new[] { pilot, lab, shop, sales, kiosks, 1L }.Select(g => resolver.ForGroup(g).Ring?.Name));

        // Only once.
        Assert.Equal(0, Store.MoveGroupUpdatesToRings());
        Assert.Equal(3, Store.ListRings().Count);
        Assert.Contains(Store.ReadAudit(50), a => a.Action == "updates.rings_made");
    }

    [Fact]
    public async Task Definitions_always_install_new_windows_versions_never_and_a_paused_ring_approves_nothing_else()
    {
        var pc = await EnrollAsync("PC-1");
        SetRing(DefaultRing, new RingSettings(Quality: QualityModes.All));
        Report(pc, Cu, Definitions, FeatureUpdate);
        Assert.True(Store.PauseRing(DefaultRing, true, "tim"));

        Assert.Equal(1, Store.AutoApprove(pc));
        Assert.Equal(("approved", null, null), (Approval(pc, Defender), Approval(pc, Cumulative), Approval(pc, Upgrade)));

        Assert.True(Store.PauseRing(DefaultRing, false, "tim"));
        Assert.Equal(1, Store.AutoApprove(pc));
        Assert.Equal(("approved", (string?)null), (Approval(pc, Cumulative), Approval(pc, Upgrade)));
    }

    [Fact]
    public async Task Rings_are_made_moved_and_deleted_and_waiting_rings_follow_along()
    {
        var created = await _admin.PostAsJsonAsync("/api/admin/update-rings", new { name = "Test" });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var test = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ring").GetProperty("id").GetInt64();
        var pilot = Ring("Pilot", new RingSettings(Quality: QualityModes.All, GateRingId: test, GatePercent: 50));
        SetRing(DefaultRing, new RingSettings(GateRingId: pilot));
        Assert.Equal(["Test", "Pilot", "Everyone"], Store.ListRingsRaw().Select(r => r.Name));

        // A copy starts with the same settings, unpaused.
        var copy = await _admin.PostAsJsonAsync("/api/admin/update-rings", new { name = "Pilot 2", copyFrom = pilot });
        var copied = (await copy.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ring");
        Assert.Equal("all", copied.GetProperty("settings").GetProperty("quality").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync("/api/admin/update-rings", new { name = "pilot" })).StatusCode);

        // Everyone can't be deleted; deleting Pilot makes Everyone wait for what Pilot waited for.
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.DeleteAsync($"/api/admin/update-rings/{DefaultRing}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.DeleteAsync($"/api/admin/update-rings/{pilot}")).StatusCode);
        Assert.Equal(test, Store.ListRingsRaw().Single(r => r.IsDefault).Settings.GateRingId);

        // A deleted group leaves the rings it was assigned to.
        var lab = Group("Lab");
        SetRing(test, new RingSettings(), ToGroup(lab));
        Assert.True(Store.DeleteGroup(lab));
        Assert.Empty(Store.ListRingsRaw().Single(r => r.Id == test).Assigned);

        var history = await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/update-rings/{test}");
        Assert.Contains(history.GetProperty("history").EnumerateArray(), h => h.GetProperty("action").GetString() == "updates.ring_created");
    }

    [Fact]
    public async Task Only_admins_change_rings()
    {
        using var viewer = _factory.CreateAdminClient(Roles.Viewer);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/admin/update-rings")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/admin/update-rings", new { name = "Sneaky" })).StatusCode);
        using var tech = _factory.CreateAdminClient(Roles.Technician);
        Assert.Equal(HttpStatusCode.Forbidden, (await tech.PutAsJsonAsync($"/api/admin/update-rings/{DefaultRing}", new { settings = new { quality = "all" } })).StatusCode);

        Group("Shop");

        // Groups list which ring they get.
        var list = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/update-rings");
        Assert.Contains(list.GetProperty("groups").EnumerateArray(), g => g.GetProperty("name").GetString() == "Shop" && g.GetProperty("ring").GetString() == "Everyone");
    }
}
