using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace DeviceHaven.Server.Tests;

/// <summary>Quality updates ring by ring: pausing, pushing, approving for a ring, rolling back, and the overview.</summary>
public sealed class QualityUpdateTests : IDisposable
{
    private const string Cumulative = "11111111-2222-3333-4444-555555555555";
    private const string Defender = "77777777-2222-3333-4444-555555555555";
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;

    public QualityUpdateTests() => _admin = _factory.CreateAdminClient();

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private Store Store => _factory.Services.GetRequiredService<Store>();

    private async Task<Guid> EnrollAsync(string host)
    {
        var code = await _factory.CreateCodeAsync();
        using var client = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var response = await client.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, host, "Windows 11 Pro", "10.0.26100", "0.13.0"));
        return (await response.Content.ReadFromJsonAsync<EnrollResponse>())!.DeviceId;
    }

    private long DefaultRing => Store.ListRingsRaw().Single(r => r.IsDefault).Id;

    private void SetRing(long id, RingSettings settings, params RingTarget[] assigned)
    {
        var ring = Store.ListRingsRaw().Single(r => r.Id == id);
        Assert.Null(Store.SaveRing(id, new RingSave(ring.Name, ring.Description, settings, assigned.Length == 0 ? ring.Assigned : assigned), "tim"));
    }

    private long Ring(string name, RingSettings settings, params RingTarget[] assigned)
    {
        var (id, error) = Store.CreateRing(name, null, "tim");
        Assert.Null(error);
        SetRing(id!.Value, settings, assigned);
        return id.Value;
    }

    private void Report(Guid device, params WindowsUpdate[] updates) =>
        Store.SaveUpdateReport(device, new UpdateReport([], updates, _factory.Time.GetUtcNow(), false), Guid.NewGuid().ToString());

    private static WindowsUpdate Cu => new(Cumulative, "2026-12 Cumulative Update for Windows 11 Version 24H2 (KB5050001)", "KB5050001", "Critical", ["Security Updates"], 600_000_000, true);
    private static WindowsUpdate Definitions => new(Defender, "Security Intelligence Update for Microsoft Defender Antivirus - KB2267602", "KB2267602", null, ["Definition Updates"], 100_000_000, true);

    private bool HasInstall(Guid device) =>
        Store.ListCommands(device).Any(c => c.Kind == CommandKinds.InstallWindowsUpdates && c.Status is "pending" or "sent");

    [Fact]
    public async Task The_list_shows_each_update_ring_by_ring_and_leaves_out_definitions()
    {
        var pc = await EnrollAsync("PC-1");
        Report(pc, Cu, Definitions);

        var view = await _admin.GetFromJsonAsync<QualityUpdatesView>("/api/admin/updates/quality", Web);
        var update = Assert.Single(view!.Updates);
        Assert.Equal(Cumulative, update.Key);
        Assert.Equal("KB5050001", update.Kb);
        Assert.Equal(UpdateClasses.Security, update.Classification);
        Assert.Equal(1, update.Waiting);
        var ring = Assert.Single(update.Rings);
        Assert.Equal(DefaultRing, ring.RingId);
        Assert.Equal("approve", ring.State);
    }

    [Fact]
    public async Task The_title_is_kept_after_every_pc_installs_it()
    {
        var pc = await EnrollAsync("PC-1");
        Report(pc, Cu);
        Report(pc);

        Assert.Equal(Cu.Title, Store.UpdateTitle(Cumulative));
    }

    [Fact]
    public async Task A_paused_update_is_not_auto_approved_until_it_starts_again()
    {
        SetRing(DefaultRing, new RingSettings(Quality: QualityModes.All));
        var pc = await EnrollAsync("PC-1");
        Report(pc, Cu);

        var response = await _admin.PostAsJsonAsync("/api/admin/updates/quality/pause", new { key = Cumulative, paused = true });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(0, Store.AutoApprove(pc));
        var update = Store.ListQualityUpdates().Updates.Single();
        Assert.NotNull(update.Paused);
        Assert.Equal("paused", update.Rings.Single().State);

        await _admin.PostAsJsonAsync("/api/admin/updates/quality/pause", new { key = Cumulative, paused = false });
        Assert.Equal(1, Store.AutoApprove(pc));
    }

    [Fact]
    public async Task Pushing_installs_now_skipping_waits_and_the_maintenance_window()
    {
        var today = (int)_factory.Time.GetLocalNow().DayOfWeek;
        SetRing(DefaultRing, new RingSettings(Quality: QualityModes.All, QualityDelayDays: 7, Window: new MaintenanceWindow([(today + 3) % 7], 3, 4)));
        var pc = await EnrollAsync("PC-1");
        Report(pc, Cu);
        Store.Decline([new ApprovalItem(UpdateKinds.Windows, Cumulative, null)], "tim", true);
        Assert.Equal(0, Store.AutoApprove(pc));

        var response = await _admin.PostAsJsonAsync("/api/admin/updates/quality/push", new { key = Cumulative });
        response.EnsureSuccessStatusCode();
        Assert.Equal(1, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("installs").GetInt32());
        Assert.Contains(Store.TakePendingCommands(pc), c => c.Kind == CommandKinds.InstallWindowsUpdates);
        var update = Store.ListQualityUpdates().Updates.Single();
        Assert.NotNull(update.Pushed);
        Assert.Null(update.DeclinedAt);
    }

    [Fact]
    public async Task Approving_for_one_ring_only_reaches_that_rings_pcs()
    {
        var pilotGroup = Store.CreateGroup("Pilot")!.Value;
        var pilot = Ring("Pilot", new RingSettings(), new RingTarget(RingTargetKinds.Group, pilotGroup.ToString(), false));
        var testPc = await EnrollAsync("PILOT-1");
        var officePc = await EnrollAsync("OFFICE-1");
        Store.SetDeviceGroup(testPc, pilotGroup);
        Report(testPc, Cu);
        Report(officePc, Cu);

        var response = await _admin.PostAsJsonAsync("/api/admin/updates/quality/approve", new { key = Cumulative, ringIds = new[] { pilot } });
        Assert.Equal(1, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("installs").GetInt32());
        Assert.True(HasInstall(testPc));
        Assert.False(HasInstall(officePc));
    }

    [Fact]
    public async Task Rolling_back_sends_a_removal_script_and_declines_the_update()
    {
        var pc = await EnrollAsync("PC-1");
        Report(pc, Cu);
        Store.Approve([new ApprovalItem(UpdateKinds.Windows, Cumulative, [pc])], "tim");
        var command = Store.ListCommands(pc).First(c => c.Kind == CommandKinds.InstallWindowsUpdates);
        Store.RecordResults(pc, [new CommandResult(command.Id, true, "Installed", _factory.Time.GetUtcNow(), [new ItemResult(Cumulative, true, null)])]);
        Report(pc);

        var response = await _admin.PostAsJsonAsync("/api/admin/updates/quality/rollback", new { key = Cumulative });
        response.EnsureSuccessStatusCode();
        Assert.Equal(1, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sent").GetInt32());
        var script = Store.ListCommands(pc).Single(c => c.Kind == CommandKinds.RunScript);
        Assert.Contains("5050001", script.Payload);
        var update = Store.ListQualityUpdates().Updates.Single();
        Assert.NotNull(update.DeclinedAt);
        Assert.NotNull(update.RolledBack);
    }

    [Fact]
    public async Task An_update_with_no_kb_cannot_be_rolled_back()
    {
        var pc = await EnrollAsync("PC-1");
        Report(pc, Cu with { Kb = null, Title = "Some driver" });

        var response = await _admin.PostAsJsonAsync("/api/admin/updates/quality/rollback", new { key = Cumulative });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task The_overview_counts_pcs_by_why_they_are_behind()
    {
        var waiting = await EnrollAsync("WAITING-1");
        var done = await EnrollAsync("DONE-1");
        await EnrollAsync("NEW-1");
        Report(waiting, Cu);
        Report(done);

        var overview = await _admin.GetFromJsonAsync<UpdatesOverview>("/api/admin/updates/overview", Web);
        Assert.Equal(3, overview!.Pcs);
        Assert.Equal(1, overview.UpToDate);
        Assert.Equal(1, overview.Approval);
        Assert.Equal(1, overview.NotScanned);
        Assert.Contains(overview.Behind, b => b.Id == waiting && b.Reason == "approval");
        Assert.NotNull(overview.Highlight);
        Assert.Equal(DayOfWeek.Tuesday, overview.NextPatchTuesday.DayOfWeek);
    }

    [Fact]
    public void Patch_tuesday_is_the_second_tuesday()
    {
        Assert.Equal(new DateTimeOffset(2026, 12, 8, 18, 0, 0, TimeSpan.Zero), Store.PatchTuesday(2026, 12));
        Assert.Equal(new DateTimeOffset(2027, 1, 12, 18, 0, 0, TimeSpan.Zero), Store.PatchTuesday(2027, 1));
    }

    [Fact]
    public async Task Technicians_can_approve_and_check_but_not_push_pause_or_roll_back()
    {
        using var tech = _factory.CreateAdminClient("technician");
        var pc = await EnrollAsync("PC-1");
        Report(pc, Cu);

        Assert.Equal(HttpStatusCode.OK, (await tech.PostAsJsonAsync("/api/admin/updates/scan", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await tech.PostAsJsonAsync("/api/admin/updates/quality/approve", new { key = Cumulative })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await tech.PostAsJsonAsync("/api/admin/updates/quality/push", new { key = Cumulative })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await tech.PostAsJsonAsync("/api/admin/updates/quality/pause", new { key = Cumulative, paused = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await tech.PostAsJsonAsync("/api/admin/updates/quality/rollback", new { key = Cumulative })).StatusCode);
        Assert.Contains(Store.ListCommands(pc), c => c.Kind == CommandKinds.ScanUpdates);
    }
}
