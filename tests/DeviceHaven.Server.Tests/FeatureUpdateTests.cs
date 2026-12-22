using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace DeviceHaven.Server.Tests;

/// <summary>New Windows versions: the one each ring keeps its PCs on, who can move, and moving them.</summary>
public sealed class FeatureUpdateTests : IDisposable
{
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public FeatureUpdateTests() => _admin = _factory.CreateAdminClient();

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
    }

    private Store Store => _factory.Services.GetRequiredService<Store>();

    private static WindowsUpdate To(string version) => new($"88888888-2222-3333-4444-0000000{version.ToLowerInvariant().Replace('h', 'a')}0", $"Windows 11, version {version}", null, null, ["Upgrades"], 4_000_000_000, true);

    private async Task<Guid> PcAsync(string host, string build = "24H2 (26100.4946)", double freeGb = 100, string os = "Windows 11 Pro")
    {
        var code = await _factory.CreateCodeAsync();
        using var client = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var response = await client.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, host, os, "10.0.26100", "0.13.0"));
        var id = (await response.Content.ReadFromJsonAsync<EnrollResponse>())!.DeviceId;
        var sample = ServerSecurityTests.SampleInventory();
        var inventory = sample with
        {
            Hostname = host, OsName = os, OsBuild = build,
            Disks = [new DiskInfo("C:", 500L << 30, (long)(freeGb * (1L << 30)), null)],
        };
        Store.RecordCheckIn(id, "0.13.0", "192.168.1.9", inventory, InventoryHash.Compute(inventory), _factory.Time.GetUtcNow());
        return id;
    }

    private void Ring(RingSettings settings)
    {
        var ring = Store.ListRingsRaw().Single(r => r.IsDefault);
        Assert.Null(Store.SaveRing(ring.Id, new RingSave(ring.Name, null, settings, ring.Assigned), "tim"));
    }

    private void Report(Guid pc, IReadOnlyList<VersionHold>? holds, params WindowsUpdate[] updates) =>
        Store.SaveUpdateReport(pc, new UpdateReport([], updates, _factory.Time.GetUtcNow(), false, Holds: holds), Guid.NewGuid().ToString());

    private string[] Approved(Guid pc) => Store.GetDeviceUpdates(pc).Updates.Where(u => u.ApprovalStatus == "approved").Select(u => u.Title).ToArray();

    private async Task<FeatureUpdatesView> ViewAsync() => (await _admin.GetFromJsonAsync<FeatureUpdatesView>("/api/admin/updates/features", Web))!;

    [Fact]
    public async Task A_ring_only_installs_the_version_picked_for_it()
    {
        var pc = await PcAsync("PC-1");
        Report(pc, null, To("25H2"), To("26H2"));
        Ring(new RingSettings(QualityModes.All));
        Store.AutoApprove(pc);
        Assert.Empty(Approved(pc));

        Ring(new RingSettings(WindowsVersion: "25h2"));
        Store.AutoApprove(pc);
        Assert.Equal(["Windows 11, version 25H2"], Approved(pc));
        Assert.Equal("installing", (await ViewAsync()).Pcs.Single().State);
    }

    [Fact]
    public async Task The_pc_is_told_the_version_unless_a_gpo_registry_value_already_says_one()
    {
        var pc = await PcAsync("PC-1");
        PolicyPayload Settings() => Store.GroupSettingsFor(pc, Store.GetDeviceGroup(pc).Policy, takesDevicePolicies: true);
        var before = Settings();
        Assert.DoesNotContain(before.Values, v => v.Name == "TargetReleaseVersionInfo");
        Ring(new RingSettings(WindowsVersion: "25H2"));
        var after = Settings();
        Assert.NotEqual(before.Hash, after.Hash);
        Assert.Equal("25H2", after.Values.Single(v => v.Name == "TargetReleaseVersionInfo").Value);
        Assert.Equal("Windows 11", after.Values.Single(v => v.Name == "ProductVersion").Value);
        Ring(new RingSettings(WindowsVersion: "not a version"));
        Assert.Equal(before.Hash, Settings().Hash);
    }

    [Fact]
    public async Task Each_pc_says_whether_it_can_move_and_why_not()
    {
        var offered = await PcAsync("A-READY");
        var full = await PcAsync("B-FULL", freeGb: 6);
        var held = await PcAsync("C-HELD");
        await PcAsync("D-THERE", "25H2 (26200.7000)");
        var waiting = await PcAsync("E-WAITING", "22H2 (19045.6000)", os: "Windows 10 Enterprise");
        Ring(new RingSettings(WindowsVersion: "25H2"));
        Report(offered, null, To("25H2"));
        Report(full, null, To("25H2"));
        Report(held, [new VersionHold("GE25H2", "56318982")]);
        Report(waiting, [new VersionHold("GE24H2", "1")]);   // a hold on another version doesn't matter

        var view = await ViewAsync();
        var by = view.Pcs.ToDictionary(p => p.Hostname);
        Assert.Equal(("ready", "disk", "held", "there", "waiting"), (by["A-READY"].State, by["B-FULL"].State, by["C-HELD"].State, by["D-THERE"].State, by["E-WAITING"].State));
        Assert.Equal("disk", by["B-FULL"].Fix);
        Assert.Contains("56318982", by["C-HELD"].Detail);
        Assert.Equal((5, 1), (view.Rings.Single().Pcs, view.Rings.Single().There));
        var win11 = view.Versions.Single(v => v.Name == "Windows 11 24H2");
        Assert.Equal((3, "ended"), (win11.Pcs, win11.State));   // Home and Pro ended in October 2026
        Assert.Equal("ok", view.Versions.Single(v => v.Name == "Windows 11 25H2").State);
        Assert.Equal(["26H2", "25H2", "24H2"], view.Choices);

        // Upgrade now takes only PCs that are offered it.
        var response = await _admin.PostAsJsonAsync("/api/admin/updates/features/upgrade", new { deviceIds = new[] { offered, held } });
        response.EnsureSuccessStatusCode();
        Assert.Equal(["Windows 11, version 25H2"], Approved(offered));
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.PostAsJsonAsync("/api/admin/updates/features/upgrade", new { deviceIds = new[] { held } })).StatusCode);

        // They have their own page, so they aren't on Quality updates.
        Assert.Empty((await _admin.GetFromJsonAsync<QualityUpdatesView>("/api/admin/updates/quality", Web))!.Updates);
    }
}
