using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Security;
using DeviceHaven.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace DeviceHaven.Server.Tests;

/// <summary>Drive and battery health, problem detection, and alerts to Discord, Teams, webhooks and email.</summary>
public sealed class AlertsTests : IDisposable
{
    private const string DiscordUrl = "https://discord.com/api/webhooks/123456/SECRET-TOKEN-abc";
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;

    public AlertsTests() => _admin = _factory.CreateAdminClient();

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
    }

    private AlertMonitor Monitor => _factory.Services.GetRequiredService<AlertMonitor>();
    private List<(string Kind, AlertMessage Alert)> Sent => _factory.Alerts.Sent;

    private static InventorySnapshot Inventory(long freeBytes = 300_000_000_000, bool? defender = true,
        PhysicalDrive? drive = null, BatteryInfo? battery = null) =>
        ServerSecurityTests.SampleInventory() with
        {
            Disks = [new DiskInfo(@"C:\", 512_000_000_000, freeBytes, true)],
            DefenderRealTimeOn = defender,
            Drives = [drive ?? new PhysicalDrive("Samsung SSD 980 1TB", "SSD", "NVMe", 1_000_000_000_000, "Healthy", 3, 0)],
            Batteries = battery is null ? [] : [battery],
        };

    private async Task<string> EnrollAsync(string host = "OFFICE-PC-01")
    {
        var code = await _factory.CreateCodeAsync();
        var response = await _admin.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, host, "Windows 11 Pro", "10.0.26300", "0.3.0"));
        return (await response.Content.ReadFromJsonAsync(ProtocolJson.Default.EnrollResponse))!.DeviceToken;
    }

    private async Task CheckInAsync(string token, InventorySnapshot inventory)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/agent/checkin")
        {
            Content = JsonContent.Create(new CheckInRequest("0.3.0", DateTimeOffset.UtcNow, InventoryHash.Compute(inventory), inventory), ProtocolJson.Default.CheckInRequest),
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        (await _admin.SendAsync(message)).EnsureSuccessStatusCode();
    }

    private async Task<long> AddDiscordAsync()
    {
        var response = await _admin.PostAsJsonAsync("/api/admin/alerts/destinations",
            new { name = "Home Discord", kind = "discord", config = new { url = DiscordUrl } });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<Dictionary<string, long>>())!["id"];
    }

    [Fact]
    public void Health_rules_spot_failing_drives_and_worn_batteries()
    {
        var problems = HealthRules.Find(Inventory(
            drive: new PhysicalDrive("WD Blue 2TB", "HDD", "SATA", 2_000_000_000_000, "Healthy", null, 12),
            battery: new BatteryInfo("DELL 0WRT", 54_000, 29_000, 610)));

        var drive = Assert.Single(problems, p => p.Kind == ProblemKinds.DriveProblem);
        Assert.Contains("12 read errors", drive.Message, StringComparison.Ordinal);
        var battery = Assert.Single(problems, p => p.Kind == ProblemKinds.BatteryWorn);
        Assert.Equal("DELL 0WRT holds 54% of its original charge after 610 charge cycles.", battery.Message);
        Assert.False(battery.ForUser);                       // nothing the person at the PC can do about it

        Assert.Empty(HealthRules.Find(Inventory(battery: new BatteryInfo("New battery", 54_000, 52_000, 20))));
        Assert.Single(HealthRules.Find(Inventory(drive: new PhysicalDrive("Old SSD", "SSD", "SATA", 1, "Healthy", 95, 0))));
    }

    [Fact]
    public async Task A_problem_alerts_once_then_says_when_its_fixed()
    {
        await AddDiscordAsync();
        var token = await EnrollAsync();
        await CheckInAsync(token, Inventory(freeBytes: 4_000_000_000));

        await Monitor.RunOnceAsync(CancellationToken.None);
        await Monitor.RunOnceAsync(CancellationToken.None);      // a minute later: no repeat

        var (kind, alert) = Assert.Single(Sent);
        Assert.Equal("discord", kind);
        Assert.Equal(("problem", ProblemKinds.LowDisk, "OFFICE-PC-01: Disk almost full"), (alert.Event, alert.Kind, alert.Subject));

        _factory.Time.Advance(TimeSpan.FromHours(3));
        await CheckInAsync(token, Inventory());                   // disk cleaned up
        await Monitor.RunOnceAsync(CancellationToken.None);

        Assert.Equal(2, Sent.Count);
        Assert.Equal("resolved", Sent[1].Alert.Event);
        Assert.StartsWith("Fixed after 3 hours.", Sent[1].Alert.Message, StringComparison.Ordinal);
        var alerts = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/alerts");
        Assert.Equal(0, alerts.GetProperty("active").GetArrayLength());
        Assert.Equal(2, alerts.GetProperty("history").GetArrayLength());
    }

    [Fact]
    public async Task Switched_off_kinds_and_paused_destinations_stay_quiet()
    {
        var id = await AddDiscordAsync();
        var token = await EnrollAsync();
        await _admin.PutAsJsonAsync("/api/admin/alerts/settings", new { kinds = new[] { "drive_problem" } });
        await CheckInAsync(token, Inventory(defender: false));
        await Monitor.RunOnceAsync(CancellationToken.None);
        Assert.Empty(Sent);                                        // Defender alerts are off

        await _admin.PutAsJsonAsync($"/api/admin/alerts/destinations/{id}", new { enabled = false });
        await CheckInAsync(token, Inventory(drive: new PhysicalDrive("Old SSD", "SSD", "SATA", 1, "Unhealthy", null, null)));
        await Monitor.RunOnceAsync(CancellationToken.None);
        Assert.Empty(Sent);                                        // destination paused

        var history = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/alerts")).GetProperty("history");
        Assert.Equal("No destinations set up", history[0].GetProperty("delivery").GetString());
    }

    [Fact]
    public async Task Offline_pcs_and_overdue_restarts_wait_for_their_thresholds()
    {
        await AddDiscordAsync();
        await _admin.PutAsJsonAsync("/api/admin/alerts/settings",
            new { kinds = new[] { "offline", "restart_overdue" }, offlineHours = 6, restartOverdueHours = 48 });
        var token = await EnrollAsync();
        await CheckInAsync(token, Inventory());
        var store = _factory.Services.GetRequiredService<Store>();
        using (var c = store.Db.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "UPDATE devices SET reboot_pending = 1";
            cmd.ExecuteNonQuery();
        }

        await Monitor.RunOnceAsync(CancellationToken.None);
        Assert.Empty(Sent);

        _factory.Time.Advance(TimeSpan.FromHours(7));
        await Monitor.RunOnceAsync(CancellationToken.None);
        Assert.Equal([ProblemKinds.Offline], Sent.Select(s => s.Alert.Kind));

        _factory.Time.Advance(TimeSpan.FromHours(42));
        await Monitor.RunOnceAsync(CancellationToken.None);
        Assert.Equal([ProblemKinds.Offline, ProblemKinds.RestartOverdue], Sent.Select(s => s.Alert.Kind));
    }

    [Fact]
    public async Task Webhook_secrets_are_encrypted_and_never_shown()
    {
        await AddDiscordAsync();
        var page = await _admin.GetStringAsync("/api/admin/alerts");
        Assert.DoesNotContain("SECRET-TOKEN", page, StringComparison.Ordinal);
        Assert.Contains("https://discord.com/…", page, StringComparison.Ordinal);

        var text = new System.Text.StringBuilder();
        foreach (var file in Directory.GetFiles(_factory.DataDirectory, "devicehaven.db*"))
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            text.Append(await reader.ReadToEndAsync());
        }
        Assert.DoesNotContain("SECRET-TOKEN", text.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("discord", "https://evil.example/api/webhooks/1/x")]
    [InlineData("discord", "http://discord.com/api/webhooks/1/x")]
    [InlineData("teams", "http://contoso.webhook.office.com/x")]
    [InlineData("webhook", "file:///c:/windows/win.ini")]
    [InlineData("pager", "https://example.com")]
    public async Task Bad_destinations_are_refused(string kind, string url)
    {
        var response = await _admin.PostAsJsonAsync("/api/admin/alerts/destinations", new { name = "x", kind, config = new { url } });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Email_and_home_assistant_destinations_are_checked_and_testable()
    {
        var email = await _admin.PostAsJsonAsync("/api/admin/alerts/destinations", new
        {
            name = "Email", kind = "email",
            config = new { smtpHost = "smtp.gmail.com", smtpPort = 587, smtpUser = "tim@example.com", smtpPassword = "app-password", from = "tim@example.com", to = "tim@example.com, it@example.com" },
        });
        Assert.Equal(HttpStatusCode.OK, email.StatusCode);
        var badEmail = await _admin.PostAsJsonAsync("/api/admin/alerts/destinations", new
        {
            name = "Email", kind = "email", config = new { smtpHost = "smtp.gmail.com", from = "tim@example.com", to = "not an address" },
        });
        Assert.Equal(HttpStatusCode.BadRequest, badEmail.StatusCode);

        var ha = await _admin.PostAsJsonAsync("/api/admin/alerts/destinations", new
        {
            name = "Home Assistant", kind = "webhook", config = new { url = "http://homeassistant.local:8123/api/webhook/devicehaven-abc" },
        });
        var id = (await ha.Content.ReadFromJsonAsync<Dictionary<string, long>>())!["id"];

        var test = await _admin.PostAsJsonAsync($"/api/admin/alerts/destinations/{id}/test", new { });
        var result = await test.Content.ReadFromJsonAsync<Dictionary<string, string>>();
        Assert.Equal("Home Assistant: sent", result!["result"]);
        var (kind, alert) = Assert.Single(Sent);
        Assert.Equal(("webhook", "test"), (kind, alert.Event));
        Assert.Contains("tim@example.com, it@example.com via smtp.gmail.com", await _admin.GetStringAsync("/api/admin/alerts"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Viewers_can_read_alerts_but_not_change_or_test_them()
    {
        var id = await AddDiscordAsync();
        using var viewer = _factory.CreateAdminClient(Roles.Viewer);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/admin/alerts")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync($"/api/admin/alerts/destinations/{id}/test", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync("/api/admin/alerts/settings", new { kinds = Array.Empty<string>() })).StatusCode);
        Assert.Empty(Sent);
    }

    [Fact]
    public async Task Reports_show_patch_status_health_hardware_and_software()
    {
        var token = await EnrollAsync();
        await CheckInAsync(token, Inventory(freeBytes: 4_000_000_000, battery: new BatteryInfo("DELL 0WRT", 54_000, 29_000, 610)));

        var health = await _admin.GetFromJsonAsync<Report>("/api/admin/reports/health");
        var row = Assert.Single(health!.Rows);
        Assert.Equal("OFFICE-PC-01", row[0]);
        Assert.Equal("Disk almost full; Battery is worn", row[7]);
        Assert.Equal("54% (610 cycles)", row[6]);

        var updates = await _admin.GetFromJsonAsync<Report>("/api/admin/reports/updates");
        Assert.Equal("Not scanned", updates!.Rows.Single()[3]);
        var software = await _admin.GetFromJsonAsync<Report>("/api/admin/reports/software");
        Assert.Contains(software!.Rows, r => r[0] == "7-Zip" && r[3] == "1");
        var hardware = await _admin.GetFromJsonAsync<Report>("/api/admin/reports/hardware");
        Assert.Equal("ABC1234", hardware!.Rows.Single()[4]);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.GetAsync("/api/admin/reports/passwords")).StatusCode);
    }
}
