using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace DeviceHaven.Server.Tests;

/// <summary>Scheduled jobs and Wake-on-LAN.</summary>
public sealed class ScheduleTests : IDisposable
{
    private readonly TestServerFactory _factory = new();   // starts Wednesday 25 Nov 2026, 18:00 (UTC is the server's zone in tests)
    private readonly HttpClient _admin;

    public ScheduleTests() => _admin = _factory.CreateAdminClient();

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
    }

    private Scheduler Scheduler => _factory.Services.GetRequiredService<Scheduler>();

    private sealed record Pc(Guid DeviceId, string Token);

    private async Task<Pc> EnrollAsync(string host, bool withInventory = false)
    {
        var code = await _factory.CreateCodeAsync();
        var enrolled = await (await _admin.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, host, "Windows 11 Pro", "10.0.26200", "0.8.0")))
            .Content.ReadFromJsonAsync(ProtocolJson.Default.EnrollResponse);
        var pc = new Pc(enrolled!.DeviceId, enrolled.DeviceToken);
        if (withInventory) await CheckInAsync(pc, ServerSecurityTests.SampleInventory() with { Hostname = host });
        return pc;
    }

    private async Task<CheckInResponse> CheckInAsync(Pc pc, InventorySnapshot? inventory = null, string? fromIp = null)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/agent/checkin")
        {
            Content = JsonContent.Create(new CheckInRequest("0.8.0", _factory.Time.GetUtcNow(), inventory is null ? null : InventoryHash.Compute(inventory), inventory),
                ProtocolJson.Default.CheckInRequest),
        };
        message.Headers.Authorization = new("Bearer", pc.Token);
        if (fromIp is not null) message.Headers.Add(TestServerFactory.RemoteIpHeader, fromIp);
        return (await (await _admin.SendAsync(message)).Content.ReadFromJsonAsync(ProtocolJson.Default.CheckInResponse))!;
    }

    private async Task<long> ScriptAsync()
    {
        var saved = await _admin.PostAsJsonAsync("/api/admin/scripts", new { name = "Clear temp", body = "Remove-Item $env:TEMP\\* -Recurse -Force", timeoutSeconds = 120 });
        return (await saved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
    }

    private async Task<JsonElement> CreateAsync(object schedule)
    {
        var response = await _admin.PostAsJsonAsync("/api/admin/schedules", schedule);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task A_weekly_script_runs_at_its_time_and_then_waits_for_next_week()
    {
        var pc = await EnrollAsync("MOM-PC");
        var script = await ScriptAsync();
        var job = await CreateAsync(new
        {
            name = "Weekly tidy", enabled = true, kind = "script", itemId = script.ToString(System.Globalization.CultureInfo.InvariantCulture),
            targets = new { allPcs = true }, when = new { repeat = "weekly", time = "18:30", days = new[] { 3 } }, catchUpHours = 12,
        });
        Assert.Equal(new DateTimeOffset(2026, 11, 25, 18, 30, 0, TimeSpan.Zero), job.GetProperty("nextRunAt").GetDateTimeOffset());

        await Scheduler.RunDueAsync(CancellationToken.None);
        Assert.DoesNotContain((await CheckInAsync(pc)).Commands, c => c.Kind == CommandKinds.RunScript);   // not yet

        _factory.Time.Advance(TimeSpan.FromMinutes(31));
        await Scheduler.RunDueAsync(CancellationToken.None);
        var sent = Assert.Single((await CheckInAsync(pc)).Commands, c => c.Kind == CommandKinds.RunScript);
        Assert.Equal("Clear temp", JsonSerializer.Deserialize(sent.PayloadJson!, ProtocolJson.Default.ScriptPayload)!.Name);

        var after = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/schedules")).GetProperty("schedules")[0];
        Assert.Equal(new DateTimeOffset(2026, 12, 2, 18, 30, 0, TimeSpan.Zero), after.GetProperty("nextRunAt").GetDateTimeOffset());
        Assert.Contains("1 PC", after.GetProperty("lastResult").GetString(), StringComparison.Ordinal);

        await Scheduler.RunDueAsync(CancellationToken.None);   // doesn't run twice
        Assert.DoesNotContain((await CheckInAsync(pc)).Commands, c => c.Kind == CommandKinds.RunScript);
        Assert.Contains("schedule.ran", await _admin.GetStringAsync("/api/admin/audit"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pcs_that_stay_off_past_the_catch_up_time_are_skipped_not_run_late()
    {
        var late = await EnrollAsync("LATE-PC");
        var onTime = await EnrollAsync("ONTIME-PC");
        await CreateAsync(new
        {
            name = "Restart tonight", enabled = true, kind = "restart", restartMinutes = 30, message = "Nightly restart",
            targets = new { allPcs = true }, when = new { repeat = "once", date = "2026-11-25", time = "19:00" }, catchUpHours = 1,
        });
        _factory.Time.Advance(TimeSpan.FromHours(1));
        await Scheduler.RunDueAsync(CancellationToken.None);
        Assert.Single((await CheckInAsync(onTime)).Commands, c => c.Kind == CommandKinds.RequestRestart);

        _factory.Time.Advance(TimeSpan.FromHours(2));   // LATE-PC only comes back at 21:00
        Assert.DoesNotContain((await CheckInAsync(late)).Commands, c => c.Kind == CommandKinds.RequestRestart);
        var commands = await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/devices/{late.DeviceId}/commands");
        Assert.Contains(commands.EnumerateArray(), c => c.GetProperty("status").GetString() == "expired");

        var job = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/schedules")).GetProperty("schedules")[0];
        Assert.False(job.GetProperty("enabled").GetBoolean());   // a one-time job switches itself off
    }

    [Fact]
    public async Task A_run_missed_while_the_server_was_off_is_skipped()
    {
        var pc = await EnrollAsync("PC");
        await CreateAsync(new { name = "Daily scan", enabled = true, kind = "updates.scan", targets = new { allPcs = true }, when = new { repeat = "daily", time = "18:10" } });
        _factory.Time.Advance(TimeSpan.FromHours(3));
        await Scheduler.RunDueAsync(CancellationToken.None);
        Assert.DoesNotContain((await CheckInAsync(pc)).Commands, c => c.Kind == CommandKinds.ScanUpdates);
        var job = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/schedules")).GetProperty("schedules")[0];
        Assert.StartsWith("Skipped", job.GetProperty("lastResult").GetString(), StringComparison.Ordinal);
        Assert.Equal(new DateTimeOffset(2026, 11, 26, 18, 10, 0, TimeSpan.Zero), job.GetProperty("nextRunAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task Pcs_are_woken_five_minutes_first_by_another_pc_at_the_same_place()
    {
        var sleeping = await EnrollAsync("MOM-PC", withInventory: true);
        var awake = await EnrollAsync("DAD-PC", withInventory: true);
        await CreateAsync(new
        {
            name = "Wake and scan", enabled = true, kind = "updates.scan", wakeFirst = true,
            targets = new { deviceIds = new[] { sleeping.DeviceId } }, when = new { repeat = "daily", time = "18:20" },
        });
        _factory.Time.Advance(TimeSpan.FromMinutes(14));
        await CheckInAsync(awake);                          // DAD-PC is on
        _factory.Time.Advance(TimeSpan.FromMinutes(2));     // 18:16, four minutes before
        await Scheduler.RunDueAsync(CancellationToken.None);
        await Scheduler.RunDueAsync(CancellationToken.None);   // only once per run

        var relay = Assert.Single((await CheckInAsync(awake)).Commands, c => c.Kind == CommandKinds.SendWake);
        var wake = JsonSerializer.Deserialize(relay.PayloadJson!, ProtocolJson.Default.WakePayload)!;
        Assert.Contains("A4-BB-6D-12-34-56", wake.Macs);
        Assert.Contains("192.168.10.255", wake.Broadcasts);
        Assert.Equal("MOM-PC", wake.For);
        Assert.DoesNotContain((await CheckInAsync(sleeping)).Commands, c => c.Kind == CommandKinds.ScanUpdates);   // the job itself waits for 18:20
    }

    [Fact]
    public async Task Wake_now_explains_when_nothing_can_send_it()
    {
        var unknown = await EnrollAsync("NO-INVENTORY");
        var r = await _admin.PostAsync($"/api/admin/devices/{unknown.DeviceId}/wake", null);
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Contains("network card address", await r.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var alone = await EnrollAsync("ALONE", withInventory: true);
        r = await _admin.PostAsync($"/api/admin/devices/{alone.DeviceId}/wake", null);
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Contains("no other PC there is online", await r.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_host_on_a_vpn_is_woken_by_a_pc_on_its_own_network_not_by_the_server()
    {
        // Reaches the server over a VPN (a private address), while its own network is 192.168.10.x.
        var host = await EnrollAsync("PVE2");
        await CheckInAsync(host, ServerSecurityTests.SampleInventory() with { Hostname = "PVE2" }, "10.99.0.2");
        _factory.Time.Advance(TimeSpan.FromMinutes(20));
        var r = await _admin.PostAsync($"/api/admin/devices/{host.DeviceId}/wake", null);
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);   // it used to say "Wake-up sent by the server"

        var laptop = await EnrollAsync("DAD-PC");
        await CheckInAsync(laptop, ServerSecurityTests.SampleInventory() with { Hostname = "DAD-PC" }, "203.0.113.9");
        r = await _admin.PostAsync($"/api/admin/devices/{host.DeviceId}/wake", null);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("by DAD-PC", await r.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Single((await CheckInAsync(laptop, null, "203.0.113.9")).Commands, c => c.Kind == CommandKinds.SendWake);

        // The same addresses behind another internet connection are another place.
        var far = await EnrollAsync("FAR");
        await CheckInAsync(far, ServerSecurityTests.SampleInventory() with { Hostname = "FAR" }, "198.51.100.7");
        _factory.Time.Advance(TimeSpan.FromMinutes(20));
        await CheckInAsync(laptop, null, "203.0.113.9");
        r = await _admin.PostAsync($"/api/admin/devices/{far.DeviceId}/wake", null);
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
    }

    [Fact]
    public async Task Bad_schedules_are_refused_with_a_reason()
    {
        async Task<string> Refused(object body)
        {
            var r = await _admin.PostAsJsonAsync("/api/admin/schedules", body);
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString()!;
        }
        var all = new { allPcs = true };
        Assert.Contains("script", await Refused(new { name = "x", enabled = true, kind = "script", itemId = "999", targets = all, when = new { repeat = "daily", time = "03:00" } }), StringComparison.Ordinal);
        Assert.Contains("PCs", await Refused(new { name = "x", enabled = true, kind = "wake", targets = new { }, when = new { repeat = "daily", time = "03:00" } }), StringComparison.Ordinal);
        Assert.Contains("day of the week", await Refused(new { name = "x", enabled = true, kind = "wake", targets = all, when = new { repeat = "weekly", time = "03:00", days = Array.Empty<int>() } }), StringComparison.Ordinal);
        Assert.Contains("time", await Refused(new { name = "x", enabled = true, kind = "wake", targets = all, when = new { repeat = "daily", time = "25:00" } }), StringComparison.Ordinal);
        Assert.Contains("restart", await Refused(new { name = "x", enabled = true, kind = "restart", restartMinutes = 1, targets = all, when = new { repeat = "daily", time = "03:00" } }), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("monthly", "2026-11-25 18:00", null, 28, "2026-11-28 03:00")]
    [InlineData("monthly", "2026-11-28 04:00", null, 28, "2026-12-28 03:00")]
    [InlineData("weekly", "2026-11-25 18:00", "1,5", null, "2026-11-27 03:00")]   // Wed → Fri
    [InlineData("daily", "2026-11-25 02:59", null, null, "2026-11-25 03:00")]
    public void Next_run_times(string repeat, string after, string? days, int? dayOfMonth, string expected)
    {
        var when = new ScheduleWhen(repeat, "03:00", Days: days?.Split(',').Select(int.Parse).ToList(), DayOfMonth: dayOfMonth);
        var next = when.NextAfter(DateTime.Parse(after, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(DateTime.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), next);
    }

    [Fact]
    public void Magic_packets_and_safe_broadcasts()
    {
        var mac = WakeOnLan.ParseMac("a4:bb:6d:12:34:56")!;
        var packet = WakeOnLan.Packet(mac);
        Assert.Equal(102, packet.Length);
        Assert.All(packet[..6], b => Assert.Equal(0xFF, b));
        Assert.Equal(mac, packet[96..102]);
        Assert.Null(WakeOnLan.ParseMac("00-00-00-00-00-00"));
        Assert.Null(WakeOnLan.ParseMac("not a mac"));

        Assert.True(WakeOnLan.IsAllowedBroadcast("255.255.255.255"));
        Assert.True(WakeOnLan.IsAllowedBroadcast("192.168.1.255"));
        Assert.False(WakeOnLan.IsAllowedBroadcast("8.8.8.255"));      // never aimed at the internet
        Assert.False(WakeOnLan.IsAllowedBroadcast("192.168.1.20"));   // a broadcast address, not a single PC
        Assert.Equal("10.0.5.255", WakeOnLan.SubnetBroadcast("10.0.5.17"));
    }
}
