using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeviceHaven.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace DeviceHaven.Server.Tests;

/// <summary>Performance history, CPU and memory alerts, and the Defender centre.</summary>
public sealed class MonitoringTests : IDisposable
{
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;

    public MonitoringTests() => _admin = _factory.CreateAdminClient();

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
    }

    private AlertMonitor Monitor => _factory.Services.GetRequiredService<AlertMonitor>();

    private sealed record Pc(Guid DeviceId, string Token);

    private async Task<Pc> EnrollAsync(string host = "MOM-PC")
    {
        var code = await _factory.CreateCodeAsync();
        var enrolled = await (await _admin.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, host, "Windows 11 Home", "10.0.26200", "0.11.0")))
            .Content.ReadFromJsonAsync(ProtocolJson.Default.EnrollResponse);
        return new Pc(enrolled!.DeviceId, enrolled.DeviceToken);
    }

    private async Task<CheckInResponse> CheckInAsync(Pc pc, IReadOnlyList<PerfSample>? perf = null, string? defenderHash = null, DefenderReport? defender = null)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/agent/checkin")
        {
            Content = JsonContent.Create(new CheckInRequest("0.11.0", DateTimeOffset.UtcNow, null, null, Perf: perf, DefenderHash: defenderHash, Defender: defender),
                ProtocolJson.Default.CheckInRequest),
        };
        message.Headers.Authorization = new("Bearer", pc.Token);
        var response = await _admin.SendAsync(message);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync(ProtocolJson.Default.CheckInResponse))!;
    }

    private List<PerfSample> Minutes(int count, double cpu, double memory)
    {
        var now = _factory.Time.GetUtcNow();
        var start = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, TimeSpan.Zero).AddMinutes(-count + 1);
        return Enumerable.Range(0, count).Select(i => new PerfSample(start.AddMinutes(i), cpu, cpu + 5, memory, 42.5, 1500 + i, 300)).ToList();
    }

    [Fact]
    public async Task Minutes_are_kept_once_and_charted_by_range()
    {
        var pc = await EnrollAsync();
        var samples = Minutes(30, 20, 50);
        await CheckInAsync(pc, samples);
        await CheckInAsync(pc, samples.TakeLast(5).ToList());   // sent again after a lost reply: not counted twice

        var hour = await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/devices/{pc.DeviceId}/performance?range=1h");
        var points = hour.GetProperty("points").EnumerateArray().ToList();
        Assert.Equal(30, points.Count);
        Assert.Equal(20, points[0].GetProperty("cpu").GetDouble());
        Assert.Equal(25, points[0].GetProperty("cpuMax").GetDouble());
        Assert.Equal(42.5, hour.GetProperty("latest").GetProperty("diskFree").GetDouble());

        var month = await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/devices/{pc.DeviceId}/performance?range=30d");
        var hourly = month.GetProperty("points").EnumerateArray().ToList();
        Assert.InRange(hourly.Count, 1, 2);
        Assert.Equal(20, Math.Round(hourly[0].GetProperty("cpu").GetDouble()));
    }

    [Fact]
    public async Task Busy_cpu_and_memory_raise_alerts_only_when_switched_on()
    {
        var pc = await EnrollAsync();
        await CheckInAsync(pc, Minutes(20, 97, 95));
        await Monitor.RunOnceAsync(CancellationToken.None);
        var alerts = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/alerts");
        Assert.DoesNotContain(alerts.GetProperty("active").EnumerateArray(), a => a.GetProperty("kind").GetString() == "cpu_high");

        await _admin.PutAsJsonAsync("/api/admin/alerts/settings", new { kinds = new[] { "cpu_high", "memory_high" }, cpuPercent = 90, cpuMinutes = 15, memoryPercent = 99, memoryMinutes = 15 });
        await Monitor.RunOnceAsync(CancellationToken.None);
        alerts = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/alerts");
        var kinds = alerts.GetProperty("active").EnumerateArray().Select(a => a.GetProperty("kind").GetString()).ToList();
        Assert.Contains("cpu_high", kinds);
        Assert.DoesNotContain("memory_high", kinds);   // 95% is under the 99% limit
    }

    private static DefenderReport Report(bool active, int age = 0) => new(true, true, true, "Normal", "1.421.1.0", DateTimeOffset.UtcNow.AddDays(-age), age,
        DateTimeOffset.UtcNow.AddHours(-3), null, "1.1.24090.11",
        [new DefenderDetection("{D1}", "Virus:DOS/EICAR_Test_File", "Severe", "Virus", active ? "Quarantine failed" : "Quarantined", active,
            DateTimeOffset.UtcNow.AddHours(-1), @"file:_C:\Users\Mom\Downloads\eicar.com", @"C:\Windows\explorer.exe", @"MOM-PC\Mom")]);

    [Fact]
    public async Task Defender_reports_threats_and_takes_actions()
    {
        var pc = await EnrollAsync();
        // The PC says it has a report the server hasn't seen: the server asks for it.
        Assert.True((await CheckInAsync(pc, defenderHash: "abc")).DefenderRequested);
        var report = Report(active: true);
        Assert.False((await CheckInAsync(pc, defenderHash: DefenderHash.Compute(report), defender: report)).DefenderRequested);
        Assert.False((await CheckInAsync(pc, defenderHash: DefenderHash.Compute(report))).DefenderRequested);

        var centre = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/defender");
        Assert.Equal(1, centre.GetProperty("activeThreats").GetInt32());
        var detection = Assert.Single(Assert.Single(centre.GetProperty("devices").EnumerateArray()).GetProperty("report").GetProperty("detections").EnumerateArray());
        Assert.Equal("Virus:DOS/EICAR_Test_File", detection.GetProperty("threat").GetString());

        await Monitor.RunOnceAsync(CancellationToken.None);
        var alerts = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/alerts");
        Assert.Contains(alerts.GetProperty("active").EnumerateArray(), a => a.GetProperty("kind").GetString() == "threat_found");

        var sent = await _admin.PostAsJsonAsync("/api/admin/defender/actions", new { action = "quick", deviceIds = new[] { pc.DeviceId } });
        Assert.Equal(1, (await sent.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("devices").GetInt32());
        var job = Assert.Single((await CheckInAsync(pc)).Commands, c => c.Kind == CommandKinds.Defender);
        Assert.Equal("quick", JsonSerializer.Deserialize(job.PayloadJson!, ProtocolJson.Default.DefenderPayload)!.Action);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync("/api/admin/defender/actions", new { action = "format-c" })).StatusCode);

        // Fixed: the alert clears.
        var clean = Report(active: false);
        await CheckInAsync(pc, defenderHash: DefenderHash.Compute(clean), defender: clean);
        await Monitor.RunOnceAsync(CancellationToken.None);
        alerts = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/alerts");
        Assert.DoesNotContain(alerts.GetProperty("active").EnumerateArray(), a => a.GetProperty("kind").GetString() == "threat_found");
    }

    [Fact]
    public void On_windows_the_agent_reads_cpu_memory_and_defender()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (cpu, memory, netIn) = DeviceHaven.Agent.WindowsMonitor.Probe();
        Assert.InRange(cpu, 0, 100);
        Assert.InRange(memory, 1u, 100u);
        Assert.True(netIn >= 0);
        var monitor = new DeviceHaven.Agent.WindowsMonitor(Microsoft.Extensions.Logging.Abstractions.NullLogger<DeviceHaven.Agent.WindowsMonitor>.Instance);
        var report = monitor.ReadDefender();
        Assert.NotNull(report);
        // GitHub's Windows runners have Defender; if one doesn't, the report says why instead of failing.
        Assert.True(report.Error is not null || report.SignatureVersion is not null, report.Error);
    }
}
