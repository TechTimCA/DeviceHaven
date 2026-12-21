using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace DeviceHaven.Server.Tests;

/// <summary>Staged rollouts: a few devices first, then more, and a stop when it fails.</summary>
public sealed class RolloutTests : IDisposable
{
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;
    private sealed record Pc(Guid Id, string Token, string Name)
    {
        public string Agent { get; set; } = "0.13.0";
        public string Held { get; set; } = "";
    }

    public RolloutTests()
    {
        Directory.CreateDirectory(_factory.AgentPackageFolder);
        File.WriteAllBytes(Path.Combine(_factory.AgentPackageFolder, "DeviceHaven-Agent.msi"), [1, 2, 3]);
        File.WriteAllText(Path.Combine(_factory.AgentPackageFolder, "version.txt"), "9.9.9\n");
        _admin = _factory.CreateAdminClient();
    }

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
    }

    private Store Store => _factory.Services.GetRequiredService<Store>();
    private Task TickAsync() => _factory.Services.GetRequiredService<RolloutMonitor>().RunOnceAsync(CancellationToken.None);

    private async Task<List<Pc>> EnrolAsync(int count)
    {
        var list = new List<Pc>();
        for (var i = 1; i <= count; i++)
        {
            var e = (await (await _admin.PostAsJsonAsync("/api/agent/enroll", new EnrollRequest(await _factory.CreateCodeAsync(), $"PC-{i}", "Windows 11 Pro", "10.0.26200", "0.13.0")))
                .Content.ReadFromJsonAsync(ProtocolJson.Default.EnrollResponse))!;
            list.Add(new Pc(e.DeviceId, e.DeviceToken, $"PC-{i}"));
            await CheckInAsync(list[^1]);
        }
        return list;
    }

    private async Task<CheckInResponse> CheckInAsync(Pc pc, DevicePolicyReport? report = null, IReadOnlyList<CommandResult>? results = null)
    {
        using var m = new HttpRequestMessage(HttpMethod.Post, "/api/agent/checkin")
        {
            Content = JsonContent.Create(new CheckInRequest(pc.Agent, _factory.Time.GetUtcNow(), null, null, results, EscrowHash: "none",
                DevicePolicyHash: pc.Held, DevicePolicyResult: report), ProtocolJson.Default.CheckInRequest),
        };
        m.Headers.Authorization = new("Bearer", pc.Token);
        var r = await _admin.SendAsync(m);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return (await r.Content.ReadFromJsonAsync(ProtocolJson.Default.CheckInResponse))!;
    }

    private async Task SettingsAsync(Pc first, bool agent = false, bool apps = false, bool policies = false) =>
        Assert.Equal(HttpStatusCode.OK, (await _admin.PutAsJsonAsync("/api/admin/rollouts/settings", new
        {
            agent, apps, policies, test = new[] { new { kind = "device", id = first.Id.ToString() } }, secondPercent = 25, waitHours = 24, maxFailPercent = 10,
        })).StatusCode);

    private Rollout Only() => Assert.Single(Store.ListRollouts());
    private Task<HttpResponseMessage> PostAsync(string path) => _admin.PostAsync($"/api/admin/rollouts/{Only().Id}/{path}", null);

    [Fact]
    public async Task An_agent_update_goes_stage_by_stage_once_it_has_worked_for_a_day()
    {
        var pcs = await EnrolAsync(6);
        await SettingsAsync(pcs[0], agent: true);
        foreach (var pc in pcs.Skip(1)) Assert.Null((await CheckInAsync(pc)).AgentUpdate);
        Assert.Equal("9.9.9", (await CheckInAsync(pcs[0])).AgentUpdate!.Version);
        await TickAsync();
        Assert.Equal((RolloutStates.Running, 1), (Only().State, Only().Stage));

        // It worked, but not for long enough; then it has, but the PC hasn't been heard from since; then it has.
        pcs[0].Agent = "9.9.9";
        await CheckInAsync(pcs[0]);
        await TickAsync();
        _factory.Time.Advance(TimeSpan.FromHours(23));
        await CheckInAsync(pcs[0]);
        await TickAsync();
        Assert.Equal(1, Only().Stage);
        _factory.Time.Advance(TimeSpan.FromHours(2));
        await TickAsync();
        Assert.Equal(1, Only().Stage);
        await CheckInAsync(pcs[0]);
        await TickAsync();
        Assert.Equal(2, Only().Stage);

        // A quarter of the other five, rounded up: two.
        var offered = new List<Pc>();
        foreach (var pc in pcs.Skip(1)) if ((await CheckInAsync(pc)).AgentUpdate is not null) offered.Add(pc);
        Assert.Equal(2, offered.Count);
        foreach (var pc in offered) { pc.Agent = "9.9.9"; await CheckInAsync(pc); }
        await TickAsync();
        _factory.Time.Advance(TimeSpan.FromHours(25));
        foreach (var pc in offered) await CheckInAsync(pc);
        await TickAsync();
        Assert.Equal(3, Only().Stage);
        foreach (var pc in pcs.Where(p => p.Agent != "9.9.9"))
        {
            Assert.NotNull((await CheckInAsync(pc)).AgentUpdate);
            pc.Agent = "9.9.9";
            await CheckInAsync(pc);
        }
        await TickAsync();
        Assert.Equal(RolloutStates.Done, Only().State);
        Assert.Empty(_factory.Alerts.Sent);
    }

    [Fact]
    public async Task A_failing_agent_update_pauses_itself_sends_an_alert_and_waits_for_someone()
    {
        await _admin.PostAsJsonAsync("/api/admin/alerts/destinations", new { name = "Hook", kind = "webhook", config = new { url = "https://example.com/hook" } });
        var pcs = await EnrolAsync(5);
        await SettingsAsync(pcs[0], agent: true);
        Assert.NotNull((await CheckInAsync(pcs[0])).AgentUpdate);
        _factory.Time.Advance(TimeSpan.FromHours(3));
        await CheckInAsync(pcs[0]);   // still on the old version
        await TickAsync();
        await TickAsync();
        Assert.Equal(RolloutStates.Paused, Only().State);
        Assert.Contains("1 of the 1 device", Only().Reason);
        Assert.Contains("paused itself", Assert.Single(_factory.Alerts.Sent).Alert.Title);   // once, not every minute
        foreach (var pc in pcs) Assert.Null((await CheckInAsync(pc)).AgentUpdate);

        // Update agent on one PC still works. Continuing ignores the failure so far; everyone gets it when told to.
        await _admin.PostAsync($"/api/admin/devices/{pcs[3].Id}/update-agent", null);
        Assert.NotNull((await CheckInAsync(pcs[3])).AgentUpdate);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync("resume")).StatusCode);
        await TickAsync();
        Assert.Equal((RolloutStates.Running, 1), (Only().State, Only().Stage));
        Assert.Null((await CheckInAsync(pcs[1])).AgentUpdate);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("everyone")).StatusCode);
        foreach (var pc in pcs) Assert.NotNull((await CheckInAsync(pc)).AgentUpdate);
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync("next")).StatusCode);
    }

    [Fact]
    public async Task A_pc_that_goes_silent_after_the_update_counts_as_failed_but_not_over_a_weekend()
    {
        var pcs = await EnrolAsync(3);
        await SettingsAsync(pcs[0], agent: true);
        await CheckInAsync(pcs[0]);
        _factory.Time.Advance(TimeSpan.FromDays(2.5));
        await TickAsync();
        Assert.Equal((RolloutStates.Running, 1), (Only().State, Only().Stage));
        _factory.Time.Advance(TimeSpan.FromDays(1));
        await TickAsync();
        Assert.Equal(RolloutStates.Paused, Only().State);
        Assert.Contains("Not heard from", Assert.Single(Store.RolloutDevices(Only().Id), d => d.Result == "failed").Message);
    }

    // ---------- Policies ----------

    private static object Gpo(int minutes, string name = "Lock") => new
    {
        name, settings = new Dictionary<string, string> { ["screen-off-plugged"] = minutes.ToString(System.Globalization.CultureInfo.InvariantCulture) },
        targets = Array.Empty<object>(), links = new[] { new { kind = "root", enforced = false, enabled = true } },
    };

    /// <summary>Checks in and puts on what the server sends, as the agent does. Returns the value it now has.</summary>
    private async Task<string?> ApplyAsync(Pc pc, bool works = true)
    {
        if ((await CheckInAsync(pc)).DevicePolicy is { } p)
        {
            pc.Held = p.Hash;
            _held[pc.Id] = p;
            await CheckInAsync(pc, new DevicePolicyReport(p.Hash, p.Settings.Select(s => new PolicySettingResult(s.Id, works ? PolicyStates.Applied : PolicyStates.Failed)).ToList(), _factory.Time.GetUtcNow()));
        }
        return _held.GetValueOrDefault(pc.Id) is { } held ? string.Join(',', held.Settings.SelectMany(s => s.Values).Select(v => v.Data)) : null;
    }
    private readonly Dictionary<Guid, DevicePolicyPayload> _held = [];

    private async Task<long> SaveGpoAsync(object gpo, long? id = null)
    {
        var r = id is null ? await _admin.PostAsJsonAsync("/api/admin/policies", gpo) : await _admin.PutAsJsonAsync($"/api/admin/policies/{id}", gpo);
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
    }

    [Fact]
    public async Task A_changed_gpo_stays_as_it_was_on_pcs_whose_turn_hasnt_come()
    {
        var pcs = await EnrolAsync(3);
        var id = await SaveGpoAsync(Gpo(10));   // staged rollouts are off: everyone gets it
        var old = await ApplyAsync(pcs[0]);
        foreach (var pc in pcs) Assert.Equal(old, await ApplyAsync(pc));
        Assert.Empty(Store.ListRollouts());

        await SettingsAsync(pcs[0], policies: true);
        await SaveGpoAsync(Gpo(5), id);
        var changed = await ApplyAsync(pcs[0]);
        Assert.NotEqual(old, changed);
        Assert.Equal(old, await ApplyAsync(pcs[1]));

        // A new name or the same settings again don't start another; a second change keeps the first PC first and "as it was" as it was.
        await SaveGpoAsync(Gpo(5, "Lock screens"), id);
        Only();
        await SaveGpoAsync(Gpo(3), id);
        Assert.Equal([RolloutStates.Running, RolloutStates.Replaced], Store.ListRollouts().Select(r => r.State));
        var third = await ApplyAsync(pcs[0]);
        Assert.DoesNotContain(third, new[] { old, changed });
        Assert.Equal(old, await ApplyAsync(pcs[1]));

        // It works for a day: with three PCs everyone else is next.
        await TickAsync();
        _factory.Time.Advance(TimeSpan.FromHours(25));
        await CheckInAsync(pcs[0]);
        await TickAsync();
        Assert.Equal(third, await ApplyAsync(pcs[1]));
        Assert.Equal(third, await ApplyAsync(pcs[2]));
        await TickAsync();
        Assert.Equal(RolloutStates.Done, Store.ListRollouts()[0].State);
    }

    [Fact]
    public async Task A_failing_gpo_pauses_and_undoing_it_reaches_every_pc_at_once()
    {
        var pcs = await EnrolAsync(3);
        var id = await SaveGpoAsync(Gpo(10));
        foreach (var pc in pcs) await ApplyAsync(pc);
        var old = await ApplyAsync(pcs[0]);
        await SettingsAsync(pcs[0], policies: true);
        await SaveGpoAsync(Gpo(5), id);
        await ApplyAsync(pcs[0], works: false);
        await TickAsync();
        Assert.Equal(RolloutStates.Paused, Only().State);
        Assert.Contains("1 setting failed", Assert.Single(Store.RolloutDevices(Only().Id), d => d.Result == "failed").Message);
        Assert.Equal(old, await ApplyAsync(pcs[1]));

        Assert.True((await _admin.PostAsJsonAsync($"/api/admin/policies/{id}/versions/1/restore", new { reason = "Didn't work" })).IsSuccessStatusCode);
        Assert.Equal(RolloutStates.Replaced, Only().State);
        foreach (var pc in pcs) Assert.Equal(old, await ApplyAsync(pc));
    }

    [Fact]
    public async Task Linking_a_gpo_is_staged_and_unlinking_it_is_not()
    {
        var pcs = await EnrolAsync(3);
        await SettingsAsync(pcs[0], policies: true);
        var id = await SaveGpoAsync(new { name = "Lock", settings = new Dictionary<string, string> { ["screen-off-plugged"] = "10" }, targets = Array.Empty<object>(), links = Array.Empty<object>() });
        Assert.Empty(Store.ListRollouts());
        var put = await _admin.PostAsJsonAsync($"/api/admin/policies/{id}/links", new { kind = "root", enforced = false, enabled = true });
        Assert.True(put.IsSuccessStatusCode, put.StatusCode.ToString());
        Assert.False(string.IsNullOrEmpty(await ApplyAsync(pcs[0])));
        Assert.True(string.IsNullOrEmpty(await ApplyAsync(pcs[1])));
        Assert.True(Store.RemovePolicyLink(id, "root", null));
        Assert.True(string.IsNullOrEmpty(await ApplyAsync(pcs[0])));
        Assert.True(string.IsNullOrEmpty(await ApplyAsync(pcs[1])));
    }

    // ---------- Apps ----------

    [Fact]
    public async Task A_required_app_goes_to_the_first_pc_and_stops_there_when_it_fails()
    {
        var pcs = await EnrolAsync(4);
        await SettingsAsync(pcs[0], apps: true);
        Assert.True((await _admin.PostAsJsonAsync("/api/admin/catalog", new { id = "Zoom.Zoom", name = "Zoom Workplace", publisher = "Zoom" })).IsSuccessStatusCode);
        var put = await _admin.PutAsJsonAsync("/api/admin/apps/catalog/Zoom.Zoom/assignments", new { assignments = new[] { new { kind = "every", intent = "required" } } });
        Assert.True(put.IsSuccessStatusCode, await put.Content.ReadAsStringAsync());

        foreach (var pc in pcs.Skip(1)) Assert.Empty((await CheckInAsync(pc)).Commands ?? []);
        var job = Assert.Single((await CheckInAsync(pcs[0])).Commands!);
        Assert.Equal(CommandKinds.InstallApps, job.Kind);
        await CheckInAsync(pcs[0], results: [new CommandResult(job.Id, false, "Installer hash does not match", _factory.Time.GetUtcNow())]);
        await TickAsync();
        Assert.Equal(RolloutStates.Paused, Only().State);
        Assert.NotNull(Assert.Single(Store.RolloutDevices(Only().Id), d => d.Result == "failed").Message);
        foreach (var pc in pcs.Skip(1)) Assert.Empty((await CheckInAsync(pc)).Commands ?? []);

        Assert.Equal(HttpStatusCode.OK, (await PostAsync("everyone")).StatusCode);
        foreach (var pc in pcs.Skip(1)) Assert.Single((await CheckInAsync(pc)).Commands!);
    }

    [Fact]
    public async Task Nothing_changes_until_its_switched_on_and_settings_are_checked()
    {
        var pcs = await EnrolAsync(2);
        foreach (var pc in pcs) Assert.NotNull((await CheckInAsync(pc)).AgentUpdate);
        Assert.Empty(Store.ListRollouts());
        var bad = await _admin.PutAsJsonAsync("/api/admin/rollouts/settings", new { apps = true, policies = true, test = new[] { new { kind = "device", id = Guid.NewGuid().ToString() } }, secondPercent = 25, waitHours = 24, maxFailPercent = 10 });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.False(Store.GetRolloutSettings().Apps);
        await SettingsAsync(pcs[0], agent: true);
        Assert.Equal("staged", Store.GetAgentUpdateMode());
        await SettingsAsync(pcs[0]);
        Assert.Equal("auto", Store.GetAgentUpdateMode());
    }
}
