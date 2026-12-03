using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace DeviceHaven.Server.Tests;

/// <summary>Patch rings (a group waits for another), install deadlines, the compliance report, and maker driver updates.</summary>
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

    private long Group(string name, UpdatePolicy policy)
    {
        var id = Store.CreateGroup(name)!.Value;
        Store.UpdateGroup(id, name, policy.Normalize());
        return id;
    }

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
    public async Task The_broad_group_waits_until_the_pilot_group_installs_the_update()
    {
        var pilot = Group("Pilot", new UpdatePolicy(WindowsAuto: AutoModes.All));
        Store.UpdateGroup(1, "Everyone", new UpdatePolicy(WindowsAuto: AutoModes.All, RolloutAfter: pilot, RolloutPercent: 100).Normalize());
        var testPc = await EnrollAsync("PILOT-1");
        var officePc = await EnrollAsync("OFFICE-1");
        Store.SetDeviceGroup(testPc, pilot);
        Report(testPc, Cu);
        Report(officePc, Cu);

        // The pilot PC lists it but hasn't tried yet: the office waits.
        Assert.Equal(0, Store.AutoApprove(officePc));
        var rollout = Assert.Single(Store.WithRollout(Store.ListUpdateGroups()).Single(u => u.Key == Cumulative).Rollout!);
        Assert.False(rollout.Released);
        Assert.Equal(("Everyone", "Pilot", 1), (rollout.Group, rollout.After, rollout.Waiting));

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
    public async Task An_update_no_pilot_pc_needs_doesnt_hold_anyone_up()
    {
        var pilot = Group("Pilot", new UpdatePolicy(WindowsAuto: AutoModes.All));
        Store.UpdateGroup(1, "Everyone", new UpdatePolicy(WindowsAuto: AutoModes.All, RolloutAfter: pilot).Normalize());
        var testPc = await EnrollAsync("PILOT-1");
        var officePc = await EnrollAsync("OFFICE-1");
        Store.SetDeviceGroup(testPc, pilot);
        Report(testPc);
        Report(officePc, Cu);
        Assert.Equal(1, Store.AutoApprove(officePc));
    }

    [Fact]
    public async Task Rings_must_point_at_another_group_without_going_in_a_circle()
    {
        var pilot = Group("Pilot", new UpdatePolicy(WindowsAuto: AutoModes.All));
        var put = await _admin.PutAsJsonAsync("/api/admin/groups/1", new { name = "Everyone", policy = new { windowsAuto = "all", rolloutAfter = pilot, rolloutPercent = 90, deadlineDays = 3 } });
        Assert.Equal(HttpStatusCode.NoContent, put.StatusCode);
        var everyone = Store.ListGroups().Single(g => g.Id == 1).Policy;
        Assert.Equal((pilot, 90, 3), (everyone.RolloutAfter, everyone.RolloutPercent, everyone.DeadlineDays));

        var circle = await _admin.PutAsJsonAsync($"/api/admin/groups/{pilot}", new { name = "Pilot", policy = new { windowsAuto = "all", rolloutAfter = 1 } });
        Assert.Equal(HttpStatusCode.BadRequest, circle.StatusCode);
        Assert.Contains("circle", await circle.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var self = await _admin.PutAsJsonAsync($"/api/admin/groups/{pilot}", new { name = "Pilot", policy = new { windowsAuto = "all", rolloutAfter = pilot } });
        Assert.Equal(HttpStatusCode.BadRequest, self.StatusCode);
    }

    [Fact]
    public async Task Installs_past_their_deadline_go_ahead_outside_the_maintenance_window()
    {
        // A window that's never open now: one hour on a day that isn't today.
        var today = (int)_factory.Time.GetLocalNow().DayOfWeek;
        var window = new MaintenanceWindow([(today + 3) % 7], 3, 4);
        Store.UpdateGroup(1, "Everyone", new UpdatePolicy(Window: window, DeadlineDays: 2).Normalize());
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
