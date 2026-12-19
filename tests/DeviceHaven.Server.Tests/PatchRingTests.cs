using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace DeviceHaven.Server.Tests;

/// <summary>Update rings (a ring waits for another), install deadlines, the compliance report, and maker driver updates.</summary>
public sealed class PatchRingTests : IDisposable
{
    private const string Cumulative = "11111111-2222-3333-4444-555555555555";
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;

    public PatchRingTests() => _admin = _factory.CreateAdminClient();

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

    private long Group(string name) => Store.CreateGroup(name)!.Value;

    private long DefaultRing => Store.ListRingsRaw().Single(r => r.IsDefault).Id;

    /// <summary>Sets a ring's settings (and, if given, what it's assigned to).</summary>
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

    private static RingTarget ToGroup(long id) => new(RingTargetKinds.Group, id.ToString(), false);

    private void Report(Guid device, params WindowsUpdate[] updates) =>
        Store.SaveUpdateReport(device, new UpdateReport([], updates, _factory.Time.GetUtcNow(), false), Guid.NewGuid().ToString());

    private static WindowsUpdate Cu => new(Cumulative, "2026-12 Cumulative Update for Windows 11 Version 24H2 (KB5050001)", "KB5050001", "Critical", ["Security Updates"], 600_000_000, true);

    /// <summary>The install command the PC got for an approved update, finished the way the PC says.</summary>
    private void Finish(Guid device, bool success)
    {
        var command = Store.ListCommands(device).First(c => c.Kind == CommandKinds.InstallWindowsUpdates && c.Status is "pending" or "sent");
        Store.RecordResults(device, [new CommandResult(command.Id, success, success ? "Installed" : "Failed", _factory.Time.GetUtcNow(),
            [new ItemResult(Cumulative, success, success ? null : "0x80070002")])]);
    }

    private string? Approval(Guid device) =>
        Store.ListUpdateGroups().SelectMany(g => g.Devices.Select(d => (g.Key, d))).Where(x => x.Key == Cumulative && x.d.Id == device)
            .Select(x => x.d.ApprovalStatus).FirstOrDefault();

    [Fact]
    public async Task The_broad_ring_waits_until_the_pilot_ring_installs_the_update()
    {
        var pilotGroup = Group("Pilot");
        var pilot = Ring("Pilot", new RingSettings(Quality: QualityModes.All), ToGroup(pilotGroup));
        SetRing(DefaultRing, new RingSettings(Quality: QualityModes.All, GateRingId: pilot, GatePercent: 100));
        var testPc = await EnrollAsync("PILOT-1");
        var officePc = await EnrollAsync("OFFICE-1");
        Store.SetDeviceGroup(testPc, pilotGroup);
        Report(testPc, Cu);
        Report(officePc, Cu);

        // The pilot PC lists it but hasn't tried yet: the office waits.
        Assert.Equal(0, Store.AutoApprove(officePc));
        var rollout = Assert.Single(Store.WithRollout(Store.ListUpdateGroups()).Single(u => u.Key == Cumulative).Rollout!);
        Assert.False(rollout.Released);
        Assert.Equal(("Everyone", "Pilot", 1), (rollout.Ring, rollout.After, rollout.Waiting));

        // It failed on the pilot: still waiting.
        Assert.Equal(1, Store.AutoApprove(testPc));
        Finish(testPc, success: false);
        Assert.Equal(0, Store.AutoApprove(officePc));

        // Tried again and installed: now the office gets it.
        Store.Approve([new ApprovalItem(UpdateKinds.Windows, Cumulative, [testPc])], "tim");
        Finish(testPc, success: true);
        Report(testPc);                                   // the next scan no longer lists it
        Assert.Equal(1, Store.AutoApprove(officePc));
        Assert.Equal("approved", Approval(officePc));
        Assert.True(Store.WithRollout(Store.ListUpdateGroups()).Single(u => u.Key == Cumulative).Rollout![0].Released);
    }

    [Fact]
    public async Task Preview_updates_never_install_on_their_own()
    {
        SetRing(DefaultRing, new RingSettings(Quality: QualityModes.All));
        var pc = await EnrollAsync("OFFICE-1");
        var preview = new WindowsUpdate("99999999-2222-3333-4444-555555555555",
            "2026-12 Cumulative Update Preview for Windows 11 Version 24H2 (KB5050002)", "KB5050002", null, ["Updates"], 600_000_000, true);
        Report(pc, Cu, preview);
        Assert.Equal(1, Store.AutoApprove(pc));
        Assert.Equal("approved", Approval(pc));
        Assert.True(DeviceHaven.Server.Data.Store.IsPreview(preview.Title));
        Assert.False(DeviceHaven.Server.Data.Store.IsPreview(Cu.Title));
    }

    [Fact]
    public async Task A_ring_s_restart_rules_reach_its_pcs_and_others_get_the_defaults()
    {
        var strictGroup = Group("Strict");
        Ring("Strict", new RingSettings(Restarts: new RestartRules(WhenNobodySignedIn: false, ForceAtDeadline: true, ReminderHours: 40), RestartDeadlineHours: 500),
            ToGroup(strictGroup));
        var strict = await EnrollAsync("LAB-1");
        var office = await EnrollAsync("OFFICE-1");
        Store.SetDeviceGroup(strict, strictGroup);

        var s = Store.GetAgentSettingsFor(strict);
        Assert.Equal((false, true, 12, 168), (s.Restarts!.WhenNobodySignedIn, s.Restarts.ForceAtDeadline, s.Restarts.ReminderHours, s.RestartDeadlineHours));
        var o = Store.GetAgentSettingsFor(office);
        Assert.Equal(RestartRules.Default, o.Restarts);
        Assert.Equal(Store.GetAgentSettings().RestartDeadlineHours, o.RestartDeadlineHours);
    }

    [Fact]
    public async Task An_update_no_pilot_pc_needs_doesnt_hold_anyone_up()
    {
        var pilotGroup = Group("Pilot");
        var pilot = Ring("Pilot", new RingSettings(Quality: QualityModes.All), ToGroup(pilotGroup));
        SetRing(DefaultRing, new RingSettings(Quality: QualityModes.All, GateRingId: pilot));
        var testPc = await EnrollAsync("PILOT-1");
        var officePc = await EnrollAsync("OFFICE-1");
        Store.SetDeviceGroup(testPc, pilotGroup);
        Report(testPc);
        Report(officePc, Cu);
        Assert.Equal(1, Store.AutoApprove(officePc));
    }

    [Fact]
    public async Task A_ring_can_only_wait_for_a_ring_above_it()
    {
        var pilot = Ring("Pilot", new RingSettings(Quality: QualityModes.All));
        var everyone = DefaultRing;
        var put = await _admin.PutAsJsonAsync($"/api/admin/update-rings/{everyone}",
            new { name = "Everyone", settings = new { quality = "all", gateRingId = pilot, gatePercent = 90, qualityDeadlineDays = 3 } });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        var saved = Store.GetRing(everyone)!.Settings;
        Assert.Equal((pilot, 90, 3), (saved.GateRingId, saved.GatePercent, saved.QualityDeadlineDays));

        var below = await _admin.PutAsJsonAsync($"/api/admin/update-rings/{pilot}", new { name = "Pilot", settings = new { quality = "all", gateRingId = everyone } });
        Assert.Equal(HttpStatusCode.BadRequest, below.StatusCode);
        Assert.Contains("above it", await below.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var self = await _admin.PutAsJsonAsync($"/api/admin/update-rings/{pilot}", new { name = "Pilot", settings = new { quality = "all", gateRingId = pilot } });
        Assert.Equal(HttpStatusCode.BadRequest, self.StatusCode);

        // Everyone waits for Pilot, so it can't move above it.
        var move = await _admin.PostAsJsonAsync($"/api/admin/update-rings/{everyone}/move", new { direction = "up" });
        Assert.Equal(HttpStatusCode.BadRequest, move.StatusCode);
    }

    [Fact]
    public async Task Installs_past_their_deadline_go_ahead_outside_the_maintenance_window()
    {
        // A window that's never open now: one hour on a day that isn't today.
        var today = (int)_factory.Time.GetLocalNow().DayOfWeek;
        var window = new MaintenanceWindow([(today + 3) % 7], 3, 4);
        SetRing(DefaultRing, new RingSettings(Window: window, QualityDeadlineDays: 2));
        var pc = await EnrollAsync("LATE-1");
        Report(pc, Cu);
        Store.Approve([new ApprovalItem(UpdateKinds.Windows, Cumulative, [pc])], "tim");

        Assert.DoesNotContain(Store.TakePendingCommands(pc), c => c.Kind == CommandKinds.InstallWindowsUpdates);
        _factory.Time.Advance(TimeSpan.FromDays(2.1));
        Assert.Contains(Store.TakePendingCommands(pc), c => c.Kind == CommandKinds.InstallWindowsUpdates);
    }

    [Fact]
    public async Task Compliance_report_counts_overdue_stale_and_failed_pcs_per_group()
    {
        var good = await EnrollAsync("GOOD-1");
        var late = await EnrollAsync("LATE-1");
        Report(good);
        Report(late, Cu);
        _factory.Time.Advance(TimeSpan.FromDays(15));
        Report(good);
        Report(late, Cu);

        var report = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/reports/compliance");
        var row = Assert.Single(report.GetProperty("rows").EnumerateArray()).EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Equal(["Everyone", "2", "1", "50%", "1", "0", "0", "0"], row);
        Assert.Contains("50% of PCs are compliant", report.GetProperty("summary")[0].GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Maker_tools_get_the_right_command_line_and_exit_codes()
    {
        Assert.Equal(DriverTools.Maker.Dell, DriverTools.MakerOf("Dell Inc."));
        Assert.Equal(DriverTools.Maker.Hp, DriverTools.MakerOf("HP"));
        Assert.Equal(DriverTools.Maker.Hp, DriverTools.MakerOf("Hewlett-Packard"));
        Assert.Equal(DriverTools.Maker.Lenovo, DriverTools.MakerOf("LENOVO"));
        Assert.Equal(DriverTools.Maker.Other, DriverTools.MakerOf("Micro-Star International Co., Ltd."));

        var dell = DriverTools.Arguments(DriverTools.Maker.Dell, new DriverUpdatePayload(Firmware: false), @"C:\Work");
        Assert.Contains("-updateType=bios,driver", dell);
        Assert.Contains("-reboot=disable", dell);
        Assert.Contains("/Category:BIOS,Drivers,Firmware", DriverTools.Arguments(DriverTools.Maker.Hp, new DriverUpdatePayload(), @"C:\Work"));

        Assert.True(DriverTools.Explain(DriverTools.Maker.Dell, 500).NothingToDo);
        Assert.True(DriverTools.Explain(DriverTools.Maker.Dell, 1).RestartNeeded);
        Assert.True(DriverTools.Explain(DriverTools.Maker.Hp, 256).NothingToDo);
        Assert.True(DriverTools.Explain(DriverTools.Maker.Hp, 3010) is { Success: true, RestartNeeded: true });
        Assert.False(DriverTools.Explain(DriverTools.Maker.Hp, 4096).Success);
        Assert.Contains("exit code 42", DriverTools.Explain(DriverTools.Maker.Lenovo, 42).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Driver_updates_can_be_sent_and_scheduled()
    {
        var pc = await EnrollAsync("DELL-1");
        var sent = await _admin.PostAsJsonAsync("/api/admin/commands/broadcast", new { kind = CommandKinds.VendorUpdates, deviceIds = new[] { pc } });
        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
        var command = Assert.Single(Store.ListCommands(pc), c => c.Kind == CommandKinds.VendorUpdates);
        Assert.Equal(new DriverUpdatePayload(), JsonSerializer.Deserialize(command.Payload!, ProtocolJson.Default.DriverUpdatePayload));
        Assert.Contains(ScheduleKinds.Drivers, ScheduleKinds.All);
    }
}
