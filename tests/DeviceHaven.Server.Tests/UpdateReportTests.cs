using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace DeviceHaven.Server.Tests;

/// <summary>Updates, Monitor: PCs behind and why (with fixes), Restarts, and Update history.</summary>
public sealed class UpdateReportTests : IDisposable
{
    private const string Cumulative = "11111111-2222-3333-4444-555555555555";
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public UpdateReportTests() => _admin = _factory.CreateAdminClient();

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
    }

    private Store Store => _factory.Services.GetRequiredService<Store>();

    private async Task<EnrollResponse> EnrollAsync(string host)
    {
        var code = await _factory.CreateCodeAsync();
        using var client = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var response = await client.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, host, "Windows 11 Pro", "10.0.26100", "0.13.0"));
        return (await response.Content.ReadFromJsonAsync<EnrollResponse>())!;
    }

    private async Task CheckInAsync(EnrollResponse pc, RestartPlan? restart)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/agent/checkin")
        {
            Content = JsonContent.Create(new CheckInRequest("0.13.0", _factory.Time.GetUtcNow(), null, null, Restart: restart), ProtocolJson.Default.CheckInRequest),
        };
        message.Headers.Authorization = new("Bearer", pc.DeviceToken);
        (await _admin.SendAsync(message)).EnsureSuccessStatusCode();
    }

    private static WindowsUpdate Cu => new(Cumulative, "2026-12 Cumulative Update for Windows 11 (KB5050001)", "KB5050001", "Critical", ["Security Updates"], 600_000_000, true);

    private void Report(Guid device, bool restart, params WindowsUpdate[] updates) =>
        Store.SaveUpdateReport(device, new UpdateReport([], updates, _factory.Time.GetUtcNow(), restart), Guid.NewGuid().ToString());

    /// <summary>Approves the update and answers the install the way an agent would.</summary>
    private void Install(Guid device, bool ok, string message, bool noItems = false)
    {
        Store.Approve([new ApprovalItem(UpdateKinds.Windows, Cumulative, [device])], "tim");
        var install = Store.TakePendingCommands(device).Single(c => c.Kind == CommandKinds.InstallWindowsUpdates);
        Store.RecordResults(device, [new CommandResult(install.Id, ok, message, _factory.Time.GetUtcNow(), noItems ? null : [new ItemResult(Cumulative, ok, message)])]);
    }

    private async Task<BehindPc> BehindAsync() => Assert.Single((await _admin.GetFromJsonAsync<UpdatesOverview>("/api/admin/updates/overview", Web))!.Behind);

    [Fact]
    public async Task A_full_disk_is_said_in_words_and_the_fix_cleans_up_then_tries_again()
    {
        var pc = (await EnrollAsync("PC-1")).DeviceId;
        Report(pc, false, Cu);
        Install(pc, false, "Failed (0x80070070)");

        var behind = await BehindAsync();
        Assert.Equal("Not enough disk space", behind.Why);
        Assert.Contains("0x80070070", behind.Detail);
        Assert.Equal(UpdateFixes.Disk, behind.Fix);
        Assert.Equal([Cu.Title], behind.Missing);

        (await _admin.PostAsJsonAsync("/api/admin/updates/fix", new { deviceIds = new[] { pc }, fix = "disk" })).EnsureSuccessStatusCode();
        var jobs = Store.TakePendingCommands(pc).Select(c => c.Kind).ToList();
        Assert.Equal([CommandKinds.RunScript, CommandKinds.InstallWindowsUpdates], jobs);   // room first, then the update
    }

    [Theory]
    [InlineData("Failed (0x80070002)", "Windows Update is broken", UpdateFixes.Repair)]
    [InlineData("Failed (0x80072EE2)", "Windows Update didn't answer", UpdateFixes.Retry)]
    [InlineData("Failed (0x8badf00d)", "Install failed", UpdateFixes.Retry)]
    [InlineData("Failed", "Install failed", UpdateFixes.Retry)]
    public void Error_codes_become_plain_words(string message, string why, string fix)
    {
        var meaning = UpdateErrors.Explain(message);
        Assert.Equal(why, meaning.Why);
        Assert.Equal(fix, meaning.Fix);
    }

    [Fact]
    public async Task A_job_that_failed_before_any_update_counts_as_failed()
    {
        var pc = (await EnrollAsync("PC-1")).DeviceId;
        Report(pc, false, Cu);
        Install(pc, false, "Windows Update stopped (0x8024001F)", noItems: true);

        var behind = await BehindAsync();
        Assert.Equal("failed", behind.Reason);
        Assert.Equal("No internet connection", behind.Why);
    }

    [Fact]
    public async Task Restarts_show_the_time_the_person_picked_and_who_is_overdue()
    {
        var now = _factory.Time.GetUtcNow();
        var planned = await EnrollAsync("PLANNED");
        var late = await EnrollAsync("LATE");
        Report(planned.DeviceId, false, Cu);
        Install(planned.DeviceId, true, "Installed");
        Report(planned.DeviceId, true);
        await CheckInAsync(planned, new RestartPlan(now, now.AddDays(2), now.AddHours(5), "Updates"));
        await CheckInAsync(late, new RestartPlan(now.AddDays(-3), now.AddHours(-1)));

        var rows = await _admin.GetFromJsonAsync<List<RestartRow>>("/api/admin/updates/restarts", Web);
        Assert.Equal(["LATE", "PLANNED"], rows!.Select(r => r.Hostname));
        Assert.True(rows![0].Overdue);
        Assert.Equal(now.AddHours(5), rows[1].Planned);
        Assert.Equal([Cu.Title], rows[1].Installed);

        (await _admin.PostAsJsonAsync("/api/admin/updates/fix", new { deviceIds = new[] { late.DeviceId }, fix = "remind" })).EnsureSuccessStatusCode();
        Assert.Contains(Store.ListCommands(late.DeviceId), c => c.Kind == CommandKinds.Notify);

        await CheckInAsync(late, null);   // it restarted
        rows = await _admin.GetFromJsonAsync<List<RestartRow>>("/api/admin/updates/restarts", Web);
        Assert.Equal("PLANNED", Assert.Single(rows!).Hostname);
    }

    [Fact]
    public async Task History_lists_each_install_with_its_result_and_who_approved_it()
    {
        var good = (await EnrollAsync("GOOD")).DeviceId;
        var bad = (await EnrollAsync("BAD")).DeviceId;
        Report(good, false, Cu);
        Report(bad, false, Cu);
        Install(good, true, "Installed");
        Install(bad, false, "Failed (0x80070002)");

        var all = await _admin.GetFromJsonAsync<UpdateHistoryView>("/api/admin/updates/history", Web);
        Assert.Equal((2, 1, 1), (all!.Total, all.Installed, all.Failed));
        Assert.All(all.Rows, r => Assert.Equal("tim", r.ApprovedBy));

        var failed = await _admin.GetFromJsonAsync<UpdateHistoryView>("/api/admin/updates/history?status=failed&q=kb5050001", Web);
        var row = Assert.Single(failed!.Rows);
        Assert.Equal("BAD", row.Hostname);
        Assert.StartsWith("Windows Update is broken", row.Why);

        _factory.Time.Advance(TimeSpan.FromDays(10));
        Assert.Empty((await _admin.GetFromJsonAsync<UpdateHistoryView>("/api/admin/updates/history?days=7", Web))!.Rows);
    }

    [Fact]
    public async Task Unknown_fixes_and_pcs_are_refused()
    {
        var pc = (await EnrollAsync("PC-1")).DeviceId;
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync("/api/admin/updates/fix", new { deviceIds = new[] { pc }, fix = "format" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.PostAsJsonAsync("/api/admin/updates/fix", new { deviceIds = new[] { Guid.NewGuid() }, fix = "disk" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.PostAsJsonAsync("/api/admin/updates/fix", new { deviceIds = new[] { pc }, fix = "retry" })).StatusCode);
    }
}
