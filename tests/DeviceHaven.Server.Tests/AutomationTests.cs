using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace DeviceHaven.Server.Tests;

public sealed class AutomationTests : IDisposable
{
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;
    private readonly HttpClient _client;

    public AutomationTests()
    {
        _admin = _factory.CreateAdminClient();
        _client = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
    }

    public void Dispose()
    {
        _admin.Dispose();
        _client.Dispose();
        _factory.Dispose();
    }

    private Store Store => _factory.Services.GetRequiredService<Store>();
    private AutomationEngine Engine => _factory.Services.GetRequiredService<AutomationEngine>();

    private async Task<Guid> EnrollAsync(string host)
    {
        var code = await _factory.CreateCodeAsync();
        var response = await _client.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(code, host, "Windows 11 Pro", "10.0.26300", "0.11.0"));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<EnrollResponse>())!.DeviceId;
    }

    private async Task<long> CreateAsync(object rule)
    {
        var response = await _admin.PostAsJsonAsync("/api/admin/automations", rule);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
    }

    private List<CommandInfo> Commands(Guid id) => Store.ListCommands(id).Where(c => c.CreatedBy.StartsWith("automation:", StringComparison.Ordinal)).ToList();

    [Fact]
    public async Task New_pcs_get_a_welcome_and_a_ready_made_script_and_a_group_move_chains_once()
    {
        var testGroup = (await (await _admin.PostAsJsonAsync("/api/admin/groups", new { name = "New PCs" })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
        await CreateAsync(new
        {
            name = "Welcome new PCs", enabled = true, trigger = new { kind = "enrolled" }, cooldownMinutes = 0,
            actions = new object[]
            {
                new { kind = "message", title = "Welcome", text = "This PC is now looked after by IT." },
                new { kind = "library", target = "clean-temp" },
                new { kind = "group", target = testGroup.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            },
        });
        await CreateAsync(new
        {
            name = "Scan PCs moved to New PCs", enabled = true, trigger = new { kind = "joined", groupId = testGroup },
            actions = new object[] { new { kind = "defender", target = "quick" } },
        });

        var id = await EnrollAsync("NEW-PC-01");
        var commands = Commands(id);
        Assert.Contains(commands, c => c.Kind == CommandKinds.Notify && c.Payload!.Contains("looked after by IT", StringComparison.Ordinal));
        Assert.Contains(commands, c => c.Kind == CommandKinds.RunScript && c.Payload!.Contains("Clear temporary files", StringComparison.Ordinal));
        Assert.Contains(commands, c => c.Kind == CommandKinds.Defender && c.CreatedBy == "automation: Scan PCs moved to New PCs");
        Assert.Equal(testGroup, Store.GetDevice(id)!.Device.GroupId);

        var page = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/automations");
        Assert.Equal(2, page.GetProperty("runs").GetArrayLength());
        Assert.All(page.GetProperty("rules").EnumerateArray(), r => Assert.Equal(1, r.GetProperty("runs").GetInt32()));
        Assert.Contains("automation.ran", await _admin.GetStringAsync("/api/admin/audit"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_problem_acts_once_when_it_starts_and_again_only_after_it_clears()
    {
        var id = await EnrollAsync("OFFICE-PC-02");
        await CreateAsync(new
        {
            name = "Offline PCs", enabled = true, trigger = new { kind = "problem", problemKind = ProblemKinds.Offline }, cooldownMinutes = 0,
            actions = new object[] { new { kind = "notify", text = "Check on it" } },
        });
        var settings = Store.GetAlertSettings();   // offline alerts can be off: automations watch their own problems

        Engine.CheckProblems(settings);
        Assert.Empty(Store.ListAutomationRuns());
        _factory.Time.Advance(TimeSpan.FromHours(settings.OfflineHours + 1));
        Engine.CheckProblems(settings);
        Engine.CheckProblems(settings);
        var run = Assert.Single(Store.ListAutomationRuns());
        Assert.Equal(id, run.DeviceId);
        Assert.Contains("offline", run.Reason, StringComparison.OrdinalIgnoreCase);

        Store.RecordCheckIn(id, "0.11.0", "10.0.0.2", null, null);   // back online: the problem clears...
        Engine.CheckProblems(settings);
        _factory.Time.Advance(TimeSpan.FromHours(settings.OfflineHours + 1));
        Engine.CheckProblems(settings);   // ...and starts again
        Assert.Equal(2, Store.ListAutomationRuns().Count);
    }

    [Fact]
    public async Task Cooldown_groups_and_pausing_are_respected_and_try_it_now_ignores_them()
    {
        var id = await EnrollAsync("OFFICE-PC-03");
        var other = (await (await _admin.PostAsJsonAsync("/api/admin/groups", new { name = "Lab" })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
        var rule = await CreateAsync(new
        {
            name = "Lab PCs only", enabled = true, trigger = new { kind = "joined" }, groupIds = new[] { other }, cooldownMinutes = 1440,
            actions = new object[] { new { kind = "restart", minutes = 60, text = "Finishing set-up" } },
        });

        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PutAsJsonAsync($"/api/admin/devices/{id}/group", new { groupId = other })).StatusCode);
        Assert.Single(Commands(id));
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PutAsJsonAsync($"/api/admin/devices/{id}/group", new { groupId = 1 })).StatusCode);   // not in Lab: no run
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PutAsJsonAsync($"/api/admin/devices/{id}/group", new { groupId = other })).StatusCode);   // in cooldown
        Assert.Single(Commands(id));

        var run = await (await _admin.PostAsJsonAsync($"/api/admin/automations/{rule}/run", new { deviceId = id })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(run.GetProperty("ok").GetBoolean());
        Assert.Equal(2, Commands(id).Count);

        var paused = new { name = "Lab PCs only", enabled = false, trigger = new { kind = "joined" }, actions = new object[] { new { kind = "restart", minutes = 60 } } };
        Assert.Equal(HttpStatusCode.OK, (await _admin.PutAsJsonAsync($"/api/admin/automations/{rule}", paused)).StatusCode);
        _factory.Time.Advance(TimeSpan.FromDays(2));
        await _admin.PutAsJsonAsync($"/api/admin/devices/{id}/group", new { groupId = 1 });
        Assert.Equal(2, Commands(id).Count);
    }

    [Theory]
    [InlineData("""{"name":"x","enabled":true,"trigger":{"kind":"enrolled"},"actions":[]}""", "at least one")]
    [InlineData("""{"name":"x","enabled":true,"trigger":{"kind":"problem"},"actions":[{"kind":"notify"}]}""", "which problem")]
    [InlineData("""{"name":"x","enabled":true,"trigger":{"kind":"enrolled"},"actions":[{"kind":"message"}]}""", "Write the message")]
    [InlineData("""{"name":"x","enabled":true,"trigger":{"kind":"enrolled"},"actions":[{"kind":"script","target":"999"}]}""", "Choose what to run")]
    [InlineData("""{"name":"x","enabled":true,"trigger":{"kind":"enrolled"},"actions":[{"kind":"restart","minutes":1}]}""", "between 5 minutes")]
    [InlineData("""{"name":"","enabled":true,"trigger":{"kind":"enrolled"},"actions":[{"kind":"notify"}]}""", "name")]
    public async Task Rules_that_cant_work_are_refused_with_a_reason(string json, string expected)
    {
        var response = await _admin.PostAsync("/api/admin/automations", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(expected, await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }
}
