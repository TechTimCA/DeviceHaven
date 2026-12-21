using System.Net;
using System.Net.Http.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace DeviceHaven.Server.Tests;

/// <summary>The Diagnostics tab: is this PC healthy, and if not, why.</summary>
public sealed class DiagnosticsTests : IDisposable
{
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;

    public DiagnosticsTests() => _admin = _factory.CreateAdminClient();

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
    }

    private Store Store => _factory.Services.GetRequiredService<Store>();

    private async Task<EnrollResponse> EnrolAsync() =>
        (await (await _admin.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(await _factory.CreateCodeAsync(), "PC-1", "Windows 11 Pro", "10.0.26200", "0.13.0")))
            .Content.ReadFromJsonAsync(ProtocolJson.Default.EnrollResponse))!;

    private async Task CheckInAsync(EnrollResponse pc, TimeSpan clock = default, InventorySnapshot? inventory = null, IReadOnlyList<CommandResult>? results = null)
    {
        using var m = new HttpRequestMessage(HttpMethod.Post, "/api/agent/checkin")
        {
            Content = JsonContent.Create(new CheckInRequest("0.13.0", _factory.Time.GetUtcNow() + clock, null, inventory, results), ProtocolJson.Default.CheckInRequest),
        };
        m.Headers.Authorization = new("Bearer", pc.DeviceToken);
        Assert.Equal(HttpStatusCode.OK, (await _admin.SendAsync(m)).StatusCode);
    }

    private async Task<DiagnosticReport> ReportAsync(Guid id) => (await _admin.GetFromJsonAsync<DiagnosticReport>($"/api/admin/devices/{id}/diagnostics"))!;

    private static DiagnosticCheck Check(DiagnosticReport r, string id) => r.Checks.Single(c => c.Id == id);

    private static InventorySnapshot Inventory(long freeGb) => new("PC-1", "Windows 11 Pro", "10.0.26200", null, null, null, null, null, 8, 16L << 30, null,
        [new DiskInfo("C:", 200L << 30, freeGb << 30, null)], [], DateTimeOffset.UnixEpoch);

    [Fact]
    public async Task Says_how_the_pc_is_from_check_ins_clock_and_disk()
    {
        var pc = await EnrolAsync();
        Assert.Equal(DiagnosticStates.Unknown, Check(await ReportAsync(pc.DeviceId), "clock").State);   // enrolled, not checked in yet

        await CheckInAsync(pc, inventory: Inventory(100));
        var r = await ReportAsync(pc.DeviceId);
        foreach (var id in new[] { "contact", "clock", "agent", "jobs", "policy", "disk", "inventory" }) Assert.Equal((id, DiagnosticStates.Ok), (id, Check(r, id).State));

        await CheckInAsync(pc, TimeSpan.FromMinutes(-20), Inventory(6));
        r = await ReportAsync(pc.DeviceId);
        Assert.Equal(DiagnosticStates.Problem, r.State);
        Assert.Contains("20 minutes behind", Check(r, "clock").Detail);
        Assert.Equal(DiagnosticStates.Problem, Check(r, "disk").State);
        Assert.Contains("6 GB free (3%)", Check(r, "disk").Detail);
        await CheckInAsync(pc, TimeSpan.FromMinutes(2));
        Assert.Equal(DiagnosticStates.Warning, Check(await ReportAsync(pc.DeviceId), "clock").State);

        _factory.Time.Advance(TimeSpan.FromHours(5));
        Assert.Equal(DiagnosticStates.Warning, Check(await ReportAsync(pc.DeviceId), "contact").State);
        _factory.Time.Advance(TimeSpan.FromDays(9));
        r = await ReportAsync(pc.DeviceId);
        Assert.Equal(DiagnosticStates.Problem, Check(r, "contact").State);
        Assert.Contains("9 days", Check(r, "contact").Detail);
    }

    [Fact]
    public async Task Lists_failed_jobs_and_jobs_that_never_finish()
    {
        var pc = await EnrolAsync();
        await CheckInAsync(pc);
        var sent = await _admin.PostAsJsonAsync($"/api/admin/devices/{pc.DeviceId}/commands", new { kind = CommandKinds.ScanInventory });
        Assert.True(sent.IsSuccessStatusCode);
        Assert.Contains("1 job waiting", Check(await ReportAsync(pc.DeviceId), "jobs").Detail);

        await CheckInAsync(pc);   // takes the job
        _factory.Time.Advance(TimeSpan.FromHours(2));
        await CheckInAsync(pc);
        Assert.Contains("1 job not finished", Check(await ReportAsync(pc.DeviceId), "jobs").Detail);

        var job = Store.ListCommands(pc.DeviceId).Single();
        await CheckInAsync(pc, results: [new CommandResult(job.Id, false, "The scan broke", _factory.Time.GetUtcNow())]);
        var r = await ReportAsync(pc.DeviceId);
        Assert.Contains("The scan broke", Check(r, "jobs").Detail);
        Assert.Equal("The scan broke", Assert.Single(r.FailedJobs).Message);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.GetAsync($"/api/admin/devices/{Guid.NewGuid()}/diagnostics")).StatusCode);
    }
}
