using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeviceHaven.Agent;
using DeviceHaven.Agent.Inventory;
using DeviceHaven.Agent.Updates;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Imaging;
using DeviceHaven.Server.Policies;
using DeviceHaven.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeviceHaven.Server.Tests;

/// <summary>Device policies: the settings list, policies and priorities, each PC's own values, and the agent putting them on.</summary>
public sealed class DevicePolicyTests : IDisposable
{
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;
    private readonly string _agentDir = Path.Combine(Path.GetTempPath(), "devicehaven-agent-tests", Guid.NewGuid().ToString("N"));
    private const string FakeFingerprint = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string Sys = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
    private const string Desktop = @"SOFTWARE\Policies\Microsoft\Windows\Control Panel\Desktop";
    private const string Au = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU";

    public DevicePolicyTests() => _admin = _factory.CreateAdminClient();

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
        try { Directory.Delete(_agentDir, recursive: true); } catch (IOException) { }
    }

    // ---------- A pretend Windows ----------

    private sealed class FakeRegistry(string name, Dictionary<string, (string Type, string Data)> values) : IPolicyRegistry
    {
        public string Name => name;
        public Dictionary<string, (string Type, string Data)> Values => values;
        public (string Type, string Data)? Read(string key, string valueName) => values.TryGetValue($"{key}|{valueName}", out var v) ? v : null;
        public void Write(PolicyValue v) => values[$"{v.Key}|{v.Name}"] = (v.Type, v.Data);
        public void Delete(string key, string valueName) => values.Remove($"{key}|{valueName}");
        public void Dispose() { }
    }

    private sealed class FakeHost : IPolicyHost
    {
        public Dictionary<string, (string Type, string Data)> Machine { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, (string Type, string Data)> User { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool SomeoneSignedIn { get; set; } = true;
        public List<PolEntry> MachinePol { get; } = [];
        public List<PolEntry> UserPol { get; } = [];
        public int Refreshes { get; private set; }

        public IPolicyRegistry OpenMachine() => new FakeRegistry("computer", Machine);
        public IReadOnlyList<IPolicyRegistry> OpenUsers() => SomeoneSignedIn ? [new FakeRegistry("S-1-5-21-1", User)] : [];

        // As LocalGpo does: keep everyone else's entries, replace ours.
        public bool UpdateGroupPolicy(bool machine, IReadOnlyList<PolEntry> ours, ISet<string> previouslyOurs)
        {
            var file = machine ? MachinePol : UserPol;
            var wanted = ours.Select(e => e.Id).ToHashSet();
            var merged = file.Where(e => !previouslyOurs.Contains(e.Id) && !wanted.Contains(e.Id)).Concat(ours).ToList();
            var changed = PolFile.Write(merged).AsSpan().SequenceEqual(PolFile.Write(file)) is false;
            file.Clear();
            file.AddRange(merged);
            return changed;
        }

        public void RefreshGroupPolicy() => Refreshes++;
    }

    /// <summary>The real policy engine on a pretend registry; everything else about the PC is faked.</summary>
    private sealed class PolicySecurity(AgentStore store, FakeHost host) : IPcSecurity
    {
        private readonly DevicePolicyEngine _engine = new(store, host, NullLogger.Instance);
        public int Applies { get; private set; }
        public PolicyPayload? GroupSettings { get; private set; }
        public IReadOnlyList<RecoveryKey> ReadRecoveryKeys() => [];
        public PolicyReport ApplyPolicy(PolicyPayload policy) { GroupSettings = policy; return new(policy.Hash, policy.Values.Count, 0, null, DateTimeOffset.UtcNow); }
        public DevicePolicyReport? ApplyDevicePolicy(DevicePolicyPayload policy) { Applies++; return _engine.Apply(policy); }
        public string? SetAdminPassword(string account, string password) => null;
    }

    private sealed class FixedCollector(InventorySnapshot snapshot) : IInventoryCollector
    {
        public InventorySnapshot Collect() => snapshot;
    }

    private PolicySecurity? _security;

    private async Task<(AgentWorker Worker, AgentStore Store, FakeHost Host, Guid DeviceId)> CreateAgentAsync(string dir)
    {
        var code = await _factory.CreateCodeAsync();
        var store = new AgentStore(dir);
        store.SaveConfig(new AgentConfig { ServerUrl = "https://devicehaven.test:8443", Fingerprint = FakeFingerprint, EnrollmentCode = code });
        var host = new FakeHost();
        var security = _security = new PolicySecurity(store, host);
        ServerClient Client(AgentConfig c) => new(c.ServerUrl!, c.Fingerprint!, _factory.Server.CreateHandler());
        var runner = new CommandRunner(store, new UpdateService(NullLogger<UpdateService>.Instance), NullLogger<CommandRunner>.Instance,
            security: security, server: () => Client(store.LoadConfig()));
        var inventory = ServerSecurityTests.SampleInventory() with { Hostname = "PC-" + Path.GetFileName(dir)[..6] };
        var worker = new AgentWorker(store, new FixedCollector(inventory), NullLogger<AgentWorker>.Instance,
            Client, runner: runner, security: security);
        await worker.RunOnceAsync(CancellationToken.None);
        return (worker, store, host, store.LoadState().DeviceId!.Value);
    }

    private Task<(AgentWorker Worker, AgentStore Store, FakeHost Host, Guid DeviceId)> CreateAgentAsync() => CreateAgentAsync(_agentDir);

    /// <summary>Check in until the PC has the policy and the server has the PC's report.</summary>
    private static async Task SyncAsync(AgentWorker worker)
    {
        for (var i = 0; i < 3; i++) await worker.RunOnceAsync(CancellationToken.None);
    }

    private async Task<long> CreatePolicyAsync(string name, object settings, object[]? targets = null)
    {
        var response = await _admin.PostAsJsonAsync("/api/admin/policies", new { name, settings, targets = targets ?? [new { kind = "all" }] });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
    }

    private async Task<JsonElement> PcPolicyAsync(Guid id) => await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/devices/{id}/policy");

    private static JsonElement Setting(JsonElement pc, string id) => pc.GetProperty("settings").EnumerateArray().Single(s => s.GetProperty("id").GetString() == id);

    // ---------- The settings list ----------

    [Fact]
    public void Every_setting_and_choice_makes_valid_windows_policy_values()
    {
        Assert.Equal(PolicySettings.All.Count, PolicySettings.All.Select(s => s.Id).Distinct().Count());
        foreach (var s in PolicySettings.All)
        {
            Assert.Contains(PolicySettings.Areas, a => a.Id == s.Area);
            Assert.Equal(s.Default, PolicySettings.Normalize(s.Id, s.Default));
            var values = s.Kind == "choice" ? s.Options!.Select(o => o.Value) : [s.Default];
            if (s.Kind == "number") values = [s.Min.ToString(), s.Max.ToString(), s.Default];
            foreach (var v in values)
            {
                var made = s.Values(PolicySettings.Normalize(s.Id, v)!);
                Assert.NotEmpty(made);
                Assert.True(made.Count <= PolicyValueRules.MaxValuesPerSetting);
                Assert.All(made, x => Assert.True(PolicyValueRules.IsValid(x), $"{s.Id}={v}: {x.Key}\\{x.Name}"));
            }
        }
        foreach (var t in PolicyTemplates.All)
            foreach (var (id, value) in t.Settings)
                Assert.True(PolicySettings.Normalize(id, value) == value, $"Template {t.Id}: {id}={value}");
    }

    [Theory]
    [InlineData("lock-after", "0")]
    [InlineData("lock-after", "600")]
    [InlineData("lock-after", "ten")]
    [InlineData("active-hours", "6-1")]     // 19 hours
    [InlineData("active-hours", "8-8")]
    [InlineData("active-hours", "8-25")]
    [InlineData("screen-saver", "evil.scr")]
    [InlineData("stay-on-version", "Windows 12")]
    [InlineData("no-such-setting", "1")]
    [InlineData("edge-homepage", "javascript:alert(1)")]
    [InlineData("edge-homepage", "https://a b.example")]
    [InlineData("chrome-search", "altavista")]
    [InlineData("settings-pages", "windowsupdate")]
    [InlineData("settings-pages", "hide:windows update")]
    [InlineData("signin-title", "")]
    [InlineData("signin-text", "two\nlines")]
    public void Values_windows_wont_take_are_refused(string id, string value) => Assert.NotNull(PolicySettings.Problem(id, value));

    [Fact]
    public void Windows_values_land_where_gpedit_puts_them()
    {
        Assert.Equal([new PolicyValue(false, Sys, "InactivityTimeoutSecs", "DWORD", "900")], PolicySettings.Find("lock-after")!.Values("15"));
        Assert.Equal([new PolicyValue(false, @"SOFTWARE\Policies\Microsoft\Power\PowerSettings\29F6C1DB-86DA-48C5-9FDB-F2B67B1F44DA", "DCSettingIndex", "DWORD", "600")],
            PolicySettings.Find("sleep-battery")!.Values("10"));
        Assert.Contains(new PolicyValue(true, Desktop, "ScreenSaveTimeOut", "SZ", "300"), PolicySettings.Find("screen-saver-after")!.Values("5"));
        Assert.Contains(new PolicyValue(false, @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate", "ActiveHoursEnd", "DWORD", "2"),
            PolicySettings.Find("active-hours")!.Values("8-2"));   // across midnight
        Assert.Equal([new PolicyValue(false, @"SOFTWARE\Policies\Microsoft\Edge", "ForceYouTubeRestrict", "DWORD", "2")], PolicySettings.Find("edge-youtube")!.Values("2"));
        Assert.Contains(new PolicyValue(false, @"SOFTWARE\Policies\Google\Chrome\RestoreOnStartupURLs", "1", "SZ", "https://example.com/Home"),
            PolicySettings.Find("chrome-homepage")!.Values("https://example.com/Home"));
        Assert.Equal([new PolicyValue(true, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "DisableTaskMgr", "DWORD", "1")],
            PolicySettings.Find("block-task-manager")!.Values("on"));
        Assert.Equal([new PolicyValue(false, @"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services", "fDenyTSConnections", "DWORD", "1")],
            PolicySettings.Find("remote-desktop")!.Values("off"));
    }

    [Fact]
    public void Text_keeps_its_case_except_where_windows_wants_capitals()
    {
        Assert.Equal("https://Example.com/Start", PolicySettings.Normalize("edge-homepage", " https://Example.com/Start "));
        Assert.Equal("Welcome to the Smith PC", PolicySettings.Normalize("signin-title", "Welcome to the Smith PC"));
        Assert.Equal("24H2", PolicySettings.Normalize("stay-on-version", "24h2"));
        Assert.Null(PolicySettings.Normalize("signin-title", new string('x', 81)));
        Assert.Equal("signin-title: up to 80 characters.".Replace("signin-title", PolicySettings.Find("signin-title")!.Title),
            PolicySettings.Problem("signin-title", new string('x', 81)));
    }

    [Fact]
    public void Old_group_settings_moved_to_policies_are_covered_by_a_policy_setting()
    {
        // Every value a moved item wrote under a policy key is one some policy setting can write, so nothing is lost by moving.
        var covered = PolicySettings.All
            .SelectMany(s => (s.Kind == "choice" ? s.Options!.Select(o => o.Value) : [s.Default]).SelectMany(v => s.Values(PolicySettings.Normalize(s.Id, v)!)))
            .Select(v => v.Id).ToHashSet();
        foreach (var id in PolicyCatalog.MovedToPolicies)
        {
            var item = PolicyCatalog.Find(id);
            Assert.True(item is not null, $"{id} isn't an old group setting");
            foreach (var v in item!.Values.Where(PolicyCatalog.IsPolicyPath))
                Assert.True(covered.Contains(PolicyCatalog.DevicePolicyId(v)), $"{id}: {v.Path}\\{v.Name} has no policy setting");
        }
    }

    // ---------- Policies on PCs ----------

    [Fact]
    public async Task A_policy_reaches_the_pc_is_written_to_group_policy_and_reported_setting_by_setting()
    {
        var (worker, _, host, id) = await CreateAgentAsync();
        await CreatePolicyAsync("Office", new Dictionary<string, string>
        {
            ["lock-after"] = "10", ["screen-saver"] = "scrnsave.scr", ["sleep-plugged"] = "30", ["updates-auto"] = "install", ["active-hours"] = "8-18",
        });
        await SyncAsync(worker);

        // In the registry now, and in local Group Policy so Windows treats it as policy.
        Assert.Equal(("DWORD", "600"), host.Machine[$@"{Sys}|InactivityTimeoutSecs"]);
        Assert.Equal(("SZ", "scrnsave.scr"), host.User[$@"{Desktop}|SCRNSAVE.EXE"]);
        Assert.Equal(("DWORD", "4"), host.Machine[$@"{Au}|AUOptions"]);
        Assert.Contains(host.MachinePol, e => e.ValueName == "InactivityTimeoutSecs");
        Assert.Contains(host.UserPol, e => e.ValueName == "ScreenSaveActive");
        Assert.True(host.Refreshes > 0);

        var pc = await PcPolicyAsync(id);
        Assert.Equal("applied", pc.GetProperty("status").GetString());
        Assert.Equal(5, pc.GetProperty("settings").GetArrayLength());
        Assert.All(pc.GetProperty("settings").EnumerateArray(), s =>
        {
            Assert.Equal("applied", s.GetProperty("state").GetString());
            Assert.Equal("Office", s.GetProperty("source").GetString());
        });

        var list = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/policies");
        var counts = list[0].GetProperty("counts");
        Assert.Equal(1, counts.GetProperty("total").GetInt32());
        Assert.Equal(1, counts.GetProperty("applied").GetInt32());
    }

    [Fact]
    public async Task Changed_on_the_pc_is_put_back_and_reported()
    {
        var (worker, store, host, id) = await CreateAgentAsync();
        await CreatePolicyAsync("Office", new Dictionary<string, string> { ["lock-after"] = "10", ["sleep-plugged"] = "30" });
        await SyncAsync(worker);

        // Someone sets it to never lock; the next check (15 minutes on) puts it back.
        host.Machine[$@"{Sys}|InactivityTimeoutSecs"] = ("DWORD", "0");
        store.Update(s => s.DevicePolicyResult = s.DevicePolicyResult! with { At = DateTimeOffset.UtcNow.AddMinutes(-20) });
        await SyncAsync(worker);

        Assert.Equal(("DWORD", "600"), host.Machine[$@"{Sys}|InactivityTimeoutSecs"]);
        var corrections = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/policies/corrections");
        var c = Assert.Single(corrections.EnumerateArray());
        Assert.Equal("Lock after no use", c.GetProperty("setting").GetString());
        Assert.Equal(id, c.GetProperty("deviceId").GetGuid());
        Assert.Single((await PcPolicyAsync(id)).GetProperty("corrections").EnumerateArray());
    }

    [Fact]
    public async Task Removing_a_policy_takes_only_its_own_values_off()
    {
        var (worker, _, host, _) = await CreateAgentAsync();
        // Someone else's local policy, and a value the PC had anyway.
        host.MachinePol.Add(new PolEntry(@"SOFTWARE\Policies\Other", "Keep", PolEntry.RegDword, BitConverter.GetBytes(1u)));
        host.Machine[@"SOFTWARE\Policies\Other|Keep"] = ("DWORD", "1");

        var policy = await CreatePolicyAsync("Office", new Dictionary<string, string> { ["lock-after"] = "10", ["screen-saver"] = "off" });
        await SyncAsync(worker);
        Assert.True(host.Machine.ContainsKey($@"{Sys}|InactivityTimeoutSecs"));

        Assert.Equal(HttpStatusCode.NoContent, (await _admin.DeleteAsync($"/api/admin/policies/{policy}")).StatusCode);
        await SyncAsync(worker);

        Assert.False(host.Machine.ContainsKey($@"{Sys}|InactivityTimeoutSecs"));
        Assert.False(host.User.ContainsKey($@"{Desktop}|ScreenSaveActive"));
        Assert.Equal(("DWORD", "1"), host.Machine[@"SOFTWARE\Policies\Other|Keep"]);
        Assert.Equal("Keep", Assert.Single(host.MachinePol).ValueName);
        Assert.Empty(host.UserPol);
    }

    [Fact]
    public async Task The_higher_policy_wins_setting_by_setting_and_reordering_flips_it()
    {
        var (worker, _, host, id) = await CreateAgentAsync();
        var office = await CreatePolicyAsync("Office", new Dictionary<string, string> { ["lock-after"] = "10" });
        var strict = await CreatePolicyAsync("Strict", new Dictionary<string, string> { ["lock-after"] = "2", ["sleep-plugged"] = "15" });
        await SyncAsync(worker);

        // Office was made first, so it's first: its lock time wins; Strict still adds what Office doesn't set.
        Assert.Equal(("DWORD", "600"), host.Machine[$@"{Sys}|InactivityTimeoutSecs"]);
        Assert.Equal("Strict", Setting(await PcPolicyAsync(id), "sleep-plugged").GetProperty("source").GetString());

        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PutAsJsonAsync("/api/admin/policies/order", new { ids = new[] { strict, office } })).StatusCode);
        await SyncAsync(worker);
        Assert.Equal(("DWORD", "120"), host.Machine[$@"{Sys}|InactivityTimeoutSecs"]);
        Assert.Equal("Strict", Setting(await PcPolicyAsync(id), "lock-after").GetProperty("source").GetString());
    }

    [Fact]
    public async Task New_areas_reach_the_pc_user_and_computer_alike()
    {
        var (worker, _, host, id) = await CreateAgentAsync();
        await CreatePolicyAsync("Kids", new Dictionary<string, string>
        {
            ["edge-homepage"] = "https://Example.com/Kids", ["edge-youtube"] = "2", ["block-task-manager"] = "on", ["remote-desktop"] = "off",
        });
        await SyncAsync(worker);

        Assert.Equal(("SZ", "https://Example.com/Kids"), host.Machine[@"SOFTWARE\Policies\Microsoft\Edge|HomepageLocation"]);
        Assert.Equal(("DWORD", "2"), host.Machine[@"SOFTWARE\Policies\Microsoft\Edge|ForceYouTubeRestrict"]);
        Assert.Equal(("DWORD", "1"), host.Machine[@"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services|fDenyTSConnections"]);
        Assert.Contains(host.UserPol, e => e.ValueName == "DisableTaskMgr");
        Assert.Equal("applied", (await PcPolicyAsync(id)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Every_pc_is_listed_with_its_policy_status_problems_first()
    {
        var (worker, _, _, id) = await CreateAgentAsync();
        await CreatePolicyAsync("Office", new Dictionary<string, string> { ["lock-after"] = "10" });
        var waiting = Assert.Single((await _admin.GetFromJsonAsync<JsonElement>("/api/admin/policies/devices")).EnumerateArray());
        Assert.Equal("pending", waiting.GetProperty("status").GetString());

        await SyncAsync(worker);
        await _admin.PutAsJsonAsync($"/api/admin/devices/{id}/policy/sleep-plugged", new { value = "20" });
        var pc = Assert.Single((await _admin.GetFromJsonAsync<JsonElement>("/api/admin/policies/devices")).EnumerateArray());
        Assert.Equal(id, pc.GetProperty("id").GetGuid());
        Assert.Equal(2, pc.GetProperty("settings").GetInt32());
        Assert.Equal(1, pc.GetProperty("ownValues").GetInt32());
        Assert.Equal("Office", Assert.Single(pc.GetProperty("policies").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task History_shows_who_changed_what_from_and_to()
    {
        var (_, _, _, id) = await CreateAgentAsync();
        var office = await CreatePolicyAsync("Office", new Dictionary<string, string> { ["lock-after"] = "10", ["copilot"] = "on" });
        Assert.Equal(HttpStatusCode.OK, (await _admin.PutAsJsonAsync($"/api/admin/policies/{office}",
            new { name = "Office PCs", settings = new Dictionary<string, string> { ["lock-after"] = "15", ["edge-youtube"] = "2" }, targets = new[] { new { kind = "all" } } })).StatusCode);
        await _admin.PutAsJsonAsync($"/api/admin/devices/{id}/policy/lock-after", new { value = "30" });
        await _admin.PutAsJsonAsync($"/api/admin/devices/{id}/policy/lock-after", new { value = "45" });

        var history = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/policies/history")).EnumerateArray().ToList();
        Assert.All(history, h => Assert.StartsWith("policy.", h.GetProperty("action").GetString()));
        var changes = history.Select(h => (Action: h.GetProperty("action").GetString(), Lines: h.GetProperty("changes").EnumerateArray().Select(l => l.GetString()).ToList())).ToList();
        Assert.Equal("policy.pc_value_set", changes[0].Action);
        Assert.Equal(["Lock after no use: 30 minutes → 45 minutes"], changes[0].Lines);
        var changed = changes.Single(c => c.Action == "policy.changed").Lines;
        Assert.Contains("Name: Office → Office PCs", changed);
        Assert.Contains("Lock after no use: 10 minutes → 15 minutes", changed);
        Assert.Contains("Copilot in Windows: Off → Not configured", changed);
        Assert.Contains("YouTube Restricted Mode: Not configured → Strict", changed);
        Assert.DoesNotContain(changed, l => l!.StartsWith("For:"));
        var created = changes.Single(c => c.Action == "policy.created").Lines;
        Assert.Equal(["Lock after no use: 10 minutes", "Copilot in Windows: Off", "Linked to: Every PC"], created);

        // Saving with nothing changed adds nothing.
        var count = history.Count;
        await _admin.PutAsJsonAsync($"/api/admin/policies/{office}",
            new { name = "Office PCs", settings = new Dictionary<string, string> { ["lock-after"] = "15", ["edge-youtube"] = "2" }, targets = new[] { new { kind = "all" } } });
        Assert.Equal(count, (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/policies/history")).GetArrayLength());
    }

    [Fact]
    public async Task A_pc_can_have_its_own_value_or_leave_a_setting_unmanaged()
    {
        var (worker, _, host, id) = await CreateAgentAsync();
        await CreatePolicyAsync("Office", new Dictionary<string, string> { ["lock-after"] = "10", ["sleep-plugged"] = "30" });
        await SyncAsync(worker);

        var own = await _admin.PutAsJsonAsync($"/api/admin/devices/{id}/policy/lock-after", new { value = "45" });
        Assert.Equal(HttpStatusCode.NoContent, own.StatusCode);
        var unmanaged = await _admin.PutAsJsonAsync($"/api/admin/devices/{id}/policy/sleep-plugged", new { notManaged = true });
        Assert.Equal(HttpStatusCode.NoContent, unmanaged.StatusCode);
        await SyncAsync(worker);

        Assert.Equal(("DWORD", "2700"), host.Machine[$@"{Sys}|InactivityTimeoutSecs"]);
        Assert.False(host.Machine.ContainsKey(@"SOFTWARE\Policies\Microsoft\Power\PowerSettings\29F6C1DB-86DA-48C5-9FDB-F2B67B1F44DA|ACSettingIndex"));
        var pc = await PcPolicyAsync(id);
        Assert.True(Setting(pc, "lock-after").GetProperty("fromPc").GetBoolean());
        Assert.Equal(2, pc.GetProperty("overrides").GetArrayLength());

        // Back to the policy.
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.DeleteAsync($"/api/admin/devices/{id}/policy/lock-after")).StatusCode);
        await SyncAsync(worker);
        Assert.Equal(("DWORD", "600"), host.Machine[$@"{Sys}|InactivityTimeoutSecs"]);

        var bad = await _admin.PutAsJsonAsync($"/api/admin/devices/{id}/policy/lock-after", new { value = "9000" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [Fact]
    public async Task Policies_reach_only_their_groups()
    {
        var (worker, _, host, id) = await CreateAgentAsync();
        var created = await _admin.PostAsJsonAsync("/api/admin/groups", new { name = "Kids" });
        var kids = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
        await CreatePolicyAsync("Kids", new Dictionary<string, string> { ["lock-after"] = "5" }, [new { kind = "group", id = kids.ToString() }]);
        await SyncAsync(worker);
        Assert.False(host.Machine.ContainsKey($@"{Sys}|InactivityTimeoutSecs"));
        Assert.Equal("none", (await PcPolicyAsync(id)).GetProperty("status").GetString());

        Assert.True((await _admin.PutAsJsonAsync($"/api/admin/devices/{id}/group", new { groupId = kids })).IsSuccessStatusCode);
        await SyncAsync(worker);
        Assert.Equal(("DWORD", "300"), host.Machine[$@"{Sys}|InactivityTimeoutSecs"]);
    }

    [Fact]
    public async Task Excluded_pcs_never_get_a_policy_and_one_pc_can_be_a_target()
    {
        var (worker, _, host, id) = await CreateAgentAsync();
        var everyone = await CreatePolicyAsync("Everyone but this PC", new Dictionary<string, string> { ["lock-after"] = "5" },
            [new { kind = "all" }, new { kind = "device", id = id.ToString(), exclude = true }]);
        await SyncAsync(worker);
        Assert.False(host.Machine.ContainsKey($@"{Sys}|InactivityTimeoutSecs"));

        var list = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/policies");
        var targets = list.EnumerateArray().Single(p => p.GetProperty("id").GetInt64() == everyone).GetProperty("targets");
        Assert.Contains(targets.EnumerateArray(), t => t.GetProperty("exclude").GetBoolean());

        await CreatePolicyAsync("Just this PC", new Dictionary<string, string> { ["lock-after"] = "7" }, [new { kind = "device", id = id.ToString() }]);
        await SyncAsync(worker);
        Assert.Equal(("DWORD", "420"), host.Machine[$@"{Sys}|InactivityTimeoutSecs"]);

        // Including and excluding the same PC makes no sense: refused.
        var both = await _admin.PostAsJsonAsync("/api/admin/policies", new
        {
            name = "Both", settings = new Dictionary<string, string>(),
            targets = new object[] { new { kind = "device", id = id.ToString() }, new { kind = "device", id = id.ToString(), exclude = true } },
        });
        Assert.Equal(HttpStatusCode.BadRequest, both.StatusCode);
        var allExcluded = await _admin.PostAsJsonAsync("/api/admin/policies", new { name = "No one", targets = new[] { new { kind = "all", exclude = true } } });
        Assert.Equal(HttpStatusCode.BadRequest, allExcluded.StatusCode);
    }

    [Fact]
    public async Task Own_registry_settings_reach_the_pc_and_a_catalog_setting_wins_the_same_value()
    {
        var (worker, _, host, id) = await CreateAgentAsync();
        var response = await _admin.PostAsJsonAsync("/api/admin/policies", new
        {
            name = "Custom",
            targets = new[] { new { kind = "all" } },
            settings = new Dictionary<string, string> { ["lock-after"] = "10" },
            custom = new object[]
            {
                new { title = "Kiosk banner", user = false, key = @"HKLM\SOFTWARE\Policies\Contoso\Kiosk", name = "Banner", type = "REG_SZ", data = "Welcome" },
                new { title = "Same as lock", user = false, key = Sys, name = "InactivityTimeoutSecs", type = "DWORD", data = "60" },
            },
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        await SyncAsync(worker);

        Assert.Equal(("SZ", "Welcome"), host.Machine[@"SOFTWARE\Policies\Contoso\Kiosk|Banner"]);
        Assert.Equal(("DWORD", "600"), host.Machine[$@"{Sys}|InactivityTimeoutSecs"]);
        var settings = (await PcPolicyAsync(id)).GetProperty("settings").EnumerateArray().ToList();
        Assert.Contains(settings, s => s.GetProperty("id").GetString()!.StartsWith("reg-") && s.GetProperty("state").GetString() == "applied");
        Assert.Contains(settings, s => s.GetProperty("id").GetString()!.StartsWith("reg-") && s.GetProperty("state").GetString() == "skipped");

        // Only values under the policy keys, as with everything else.
        var outside = await _admin.PostAsJsonAsync("/api/admin/policies", new
        {
            name = "Outside",
            custom = new[] { new { title = "Run", user = false, key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", name = "X", type = "SZ", data = "x.exe" } },
        });
        Assert.Equal(HttpStatusCode.BadRequest, outside.StatusCode);
    }

    [Fact]
    public async Task Policies_setting_the_same_thing_differently_are_reported_as_conflicts()
    {
        var (worker, _, _, _) = await CreateAgentAsync();
        var a = await CreatePolicyAsync("A", new Dictionary<string, string> { ["lock-after"] = "5", ["hide-last-user"] = "on" });
        var b = await CreatePolicyAsync("B", new Dictionary<string, string> { ["lock-after"] = "15", ["hide-last-user"] = "on" });
        await SyncAsync(worker);

        var conflicts = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/policies/conflicts");
        var only = Assert.Single(conflicts.EnumerateArray());
        Assert.Equal("lock-after", only.GetProperty("settingId").GetString());
        Assert.Equal(1, only.GetProperty("pcs").GetInt32());
        Assert.Equal(2, only.GetProperty("policies").GetArrayLength());
        Assert.Contains(only.GetProperty("winnerId").GetInt64(), new[] { a, b });

        var one = await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/policies/{a}");
        Assert.Equal(1, one.GetProperty("conflicts").GetArrayLength());
    }

    [Fact]
    public async Task The_editor_can_see_what_a_setting_writes_before_saving()
    {
        var r = await _admin.PostAsJsonAsync("/api/admin/policy-settings/preview", new { id = "lock-after", value = "10" });
        var body = await r.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(body.GetProperty("values").EnumerateArray(), v => v.GetRawText().Contains("InactivityTimeoutSecs") && v.GetRawText().Contains("600"));

        var bad = await (await _admin.PostAsJsonAsync("/api/admin/policy-settings/preview", new { id = "lock-after", value = "0" })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("1 to 599", bad.GetProperty("problem").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.PostAsJsonAsync("/api/admin/policy-settings/preview", new { id = "nope", value = "1" })).StatusCode);

        var catalog = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/policy-settings");
        foreach (var s in catalog.GetProperty("settings").EnumerateArray())
        {
            Assert.False(string.IsNullOrWhiteSpace(s.GetProperty("category").GetString()), s.GetProperty("id").GetString());
            Assert.False(string.IsNullOrWhiteSpace(s.GetProperty("appliesTo").GetString()));
        }
    }

    [Fact]
    public async Task Automatic_updates_stay_off_where_devicehaven_installs_windows_updates()
    {
        var (worker, _, host, id) = await CreateAgentAsync();
        await CreatePolicyAsync("Office", new Dictionary<string, string> { ["updates-auto"] = "install", ["delay-quality"] = "3" });
        Assert.True((await _admin.PostAsync("/api/admin/updates/control", null)).IsSuccessStatusCode);
        await SyncAsync(worker);

        Assert.False(host.Machine.ContainsKey($@"{Au}|AUOptions"));
        var pc = await PcPolicyAsync(id);
        Assert.Equal("skipped", Setting(pc, "updates-auto").GetProperty("state").GetString());
        Assert.Equal("applied", Setting(pc, "delay-quality").GetProperty("state").GetString());
    }

    [Fact]
    public async Task A_policy_wins_over_the_same_value_in_the_older_group_settings()
    {
        var (worker, _, host, _) = await CreateAgentAsync();
        var group = await _admin.PutAsJsonAsync("/api/admin/groups/1", new { name = "Everyone", policy = new { settings = new[] { "lock-idle=5", "hide-last-user" } } });
        Assert.True(group.IsSuccessStatusCode);
        await SyncAsync(worker);
        Assert.Contains(_security!.GroupSettings!.Values, v => v.Name == "InactivityTimeoutSecs");

        var policy = await CreatePolicyAsync("Office", new Dictionary<string, string> { ["lock-after"] = "10" });
        await SyncAsync(worker);
        Assert.DoesNotContain(_security.GroupSettings!.Values, v => v.Name == "InactivityTimeoutSecs");
        Assert.Contains(_security.GroupSettings.Values, v => v.Name == "DontDisplayLastUserName");
        Assert.Equal(("DWORD", "600"), host.Machine[$@"{Sys}|InactivityTimeoutSecs"]);

        // The policy goes: the group's own value comes back.
        await _admin.DeleteAsync($"/api/admin/policies/{policy}");
        await SyncAsync(worker);
        Assert.Contains(_security.GroupSettings!.Values, v => v.Name == "InactivityTimeoutSecs" && v.Value == "300");
    }

    [Fact]
    public async Task Bad_policies_are_refused_in_words()
    {
        async Task<string> Refused(object body, HttpStatusCode code = HttpStatusCode.BadRequest)
        {
            var r = await _admin.PostAsJsonAsync("/api/admin/policies", body);
            Assert.Equal(code, r.StatusCode);
            return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString()!;
        }

        Assert.Contains("18 hours", await Refused(new { name = "A", settings = new Dictionary<string, string> { ["active-hours"] = "6-1" } }));
        Assert.Contains("1 to 599", await Refused(new { name = "A", settings = new Dictionary<string, string> { ["lock-after"] = "0" } }));
        Assert.Contains("name", await Refused(new { name = " ", settings = new Dictionary<string, string>() }));
        Assert.Contains("doesn't exist", await Refused(new { name = "A", targets = new[] { new { kind = "group", id = "999" } } }));
        await CreatePolicyAsync("Office", new Dictionary<string, string>());
        Assert.Contains("already", await Refused(new { name = "office" }, HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task Only_admins_change_policies()
    {
        using var tech = _factory.CreateAdminClient("technician");
        var r = await tech.PostAsJsonAsync("/api/admin/policies", new { name = "Mine", settings = new Dictionary<string, string>() });
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await tech.GetAsync("/api/admin/policies")).StatusCode);
    }

    // ---------- The agent's own checks ----------

    [Fact]
    public void The_agent_refuses_values_outside_windows_policy_keys()
    {
        var store = new AgentStore(_agentDir);
        var host = new FakeHost();
        var engine = new DevicePolicyEngine(store, host, NullLogger.Instance);
        var report = engine.Apply(new DevicePolicyPayload("h1",
        [
            new("evil", "Evil", [new PolicyValue(false, @"SYSTEM\CurrentControlSet\Services\WinDefend", "Start", "DWORD", "4")]),
            new("lock-after", "Lock", [new PolicyValue(false, Sys, "InactivityTimeoutSecs", "DWORD", "600")]),
        ]));
        Assert.Equal(PolicyStates.Failed, report.Results[0].State);
        Assert.Equal(DevicePolicyEngine.RefusedText, report.Results[0].Detail);
        Assert.Equal(PolicyStates.Applied, report.Results[1].State);
        Assert.Single(host.Machine);
    }

    [Fact]
    public void User_settings_with_nobody_signed_in_wait_for_sign_in()
    {
        var store = new AgentStore(_agentDir);
        var host = new FakeHost { SomeoneSignedIn = false };
        var report = new DevicePolicyEngine(store, host, NullLogger.Instance).Apply(new DevicePolicyPayload("h1",
            [new("screen-saver", "Screen saver", [new PolicyValue(true, Desktop, "ScreenSaveActive", "SZ", "0")])]));
        Assert.Equal(PolicyStates.Applied, report.Results[0].State);
        Assert.Equal(DevicePolicyEngine.AtSignInText, report.Results[0].Detail);
        Assert.Single(host.UserPol);
    }

    [Fact]
    public void A_value_windows_wont_keep_is_a_failure()
    {
        var store = new AgentStore(_agentDir);
        var host = new StubbornHost();
        var report = new DevicePolicyEngine(store, host, NullLogger.Instance).Apply(new DevicePolicyPayload("h1",
            [new("lock-after", "Lock", [new PolicyValue(false, Sys, "InactivityTimeoutSecs", "DWORD", "600")])]));
        Assert.Equal(PolicyStates.Failed, report.Results[0].State);
        Assert.Contains("didn't keep", report.Results[0].Detail);
    }

    private sealed class StubbornHost : IPolicyHost
    {
        private sealed class Stubborn : IPolicyRegistry
        {
            public string Name => "computer";
            public (string Type, string Data)? Read(string key, string name) => ("DWORD", "0");
            public void Write(PolicyValue value) { }
            public void Delete(string key, string name) { }
            public void Dispose() { }
        }
        public IPolicyRegistry OpenMachine() => new Stubborn();
        public IReadOnlyList<IPolicyRegistry> OpenUsers() => [];
        public bool UpdateGroupPolicy(bool machine, IReadOnlyList<PolEntry> ours, ISet<string> previouslyOurs) => false;
        public void RefreshGroupPolicy() { }
    }

    // ---------- Group Policy: GPOs linked to places in the tree ----------

    private async Task<long> GroupAsync(string name, long? parent = null, bool block = false)
    {
        var created = await _admin.PostAsJsonAsync("/api/admin/groups", new { name });
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
        if (parent is not null || block)
            Assert.Equal(HttpStatusCode.NoContent, (await _admin.PutAsJsonAsync($"/api/admin/gp/groups/{id}/placement", new { parentId = parent, blockInheritance = block })).StatusCode);
        return id;
    }

    private async Task<long> GpoAsync(string name, object settings, object[] links, object[]? targets = null, string? status = null)
    {
        var response = await _admin.PostAsJsonAsync("/api/admin/policies", new { name, settings, links, targets = targets ?? [], status });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
    }

    private static object Link(string kind, long? id = null, bool enforced = false, bool enabled = true) =>
        new { kind, id = id?.ToString(), enforced, enabled };

    private async Task<string?> WinnerAsync(Guid pc, string setting)
    {
        var s = (await PcPolicyAsync(pc)).GetProperty("settings").EnumerateArray().FirstOrDefault(x => x.GetProperty("id").GetString() == setting);
        return s.ValueKind == JsonValueKind.Undefined ? null : $"{s.GetProperty("source").GetString()}={s.GetProperty("value").GetString()}";
    }

    private async Task MoveAsync(Guid pc, long group) =>
        Assert.True((await _admin.PutAsJsonAsync($"/api/admin/devices/{pc}/group", new { groupId = group })).IsSuccessStatusCode);

    [Fact]
    public async Task Gpos_linked_nearer_the_pc_win_and_nested_groups_inherit()
    {
        var (worker, _, host, pc) = await CreateAgentAsync();
        var office = await GroupAsync("Office");
        var sales = await GroupAsync("Sales", office);
        await GpoAsync("Domain", new Dictionary<string, string> { ["lock-after"] = "5", ["copilot"] = "on" }, [Link("root")]);
        await GpoAsync("Office", new Dictionary<string, string> { ["lock-after"] = "10" }, [Link("group", office)]);
        await GpoAsync("Sales", new Dictionary<string, string> { ["lock-after"] = "15" }, [Link("group", sales)]);

        Assert.Equal("Domain=5", await WinnerAsync(pc, "lock-after"));
        await MoveAsync(pc, office);
        Assert.Equal("Office=10", await WinnerAsync(pc, "lock-after"));
        await MoveAsync(pc, sales);
        Assert.Equal("Sales=15", await WinnerAsync(pc, "lock-after"));
        Assert.Equal("Domain=on", await WinnerAsync(pc, "copilot"));   // inherited from the top
        var order = (await PcPolicyAsync(pc)).GetProperty("policies").EnumerateArray().Select(p => p.GetProperty("name").GetString()).ToList();
        Assert.Equal(["Sales", "Office", "Domain"], order);

        await SyncAsync(worker);
        Assert.Equal(("DWORD", "900"), host.Machine[$@"{Sys}|InactivityTimeoutSecs"]);
    }

    [Fact]
    public async Task Link_order_decides_between_gpos_linked_to_the_same_place()
    {
        var (_, _, _, pc) = await CreateAgentAsync();
        var sales = await GroupAsync("Sales");
        await MoveAsync(pc, sales);
        var a = await GpoAsync("A", new Dictionary<string, string> { ["lock-after"] = "5" }, [Link("group", sales)]);
        var b = await GpoAsync("B", new Dictionary<string, string> { ["lock-after"] = "15" }, [Link("group", sales)]);
        Assert.Equal("A=5", await WinnerAsync(pc, "lock-after"));   // linked first: link order 1

        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PutAsJsonAsync("/api/admin/gp/links/order", new { kind = "group", id = sales.ToString(), ids = new[] { b, a } })).StatusCode);
        Assert.Equal("B=15", await WinnerAsync(pc, "lock-after"));
        var tree = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/gp/tree");
        var links = tree.GetProperty("groups").EnumerateArray().Single(g => g.GetProperty("id").GetInt64() == sales).GetProperty("links");
        Assert.Equal(["B", "A"], links.EnumerateArray().Select(l => l.GetProperty("name").GetString()));
        Assert.Equal([1, 2], links.EnumerateArray().Select(l => l.GetProperty("order").GetInt32()));
        var history = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/policies/history");
        Assert.Contains(history.EnumerateArray(), h => h.GetProperty("action").GetString() == "policy.link_order");
    }

    [Fact]
    public async Task Blocking_inheritance_stops_gpos_from_above_except_enforced_ones()
    {
        var (_, _, _, pc) = await CreateAgentAsync();
        var office = await GroupAsync("Office");
        var lab = await GroupAsync("Lab", office, block: true);
        await MoveAsync(pc, lab);
        await GpoAsync("Domain", new Dictionary<string, string> { ["copilot"] = "on" }, [Link("root")]);
        var security = await GpoAsync("Security", new Dictionary<string, string> { ["lock-after"] = "5" }, [Link("group", office, enforced: true)]);
        await GpoAsync("Lab", new Dictionary<string, string> { ["lock-after"] = "30" }, [Link("group", lab)]);

        Assert.Null(await WinnerAsync(pc, "copilot"));                   // blocked
        Assert.Equal("Security=5", await WinnerAsync(pc, "lock-after"));  // enforced wins over the nearer link

        var inherit = await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/gp/groups/{lab}/inheritance");
        Assert.Equal(["Security", "Lab"], inherit.GetProperty("policies").EnumerateArray().Select(p => p.GetProperty("name").GetString()));
        Assert.Equal("Domain", Assert.Single(inherit.GetProperty("blocked").EnumerateArray()).GetProperty("name").GetString());

        // A link switched off doesn't apply; a group can't go inside itself.
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PostAsJsonAsync($"/api/admin/policies/{security}/links", Link("group", office, enforced: true, enabled: false))).StatusCode);
        Assert.Equal("Lab=30", await WinnerAsync(pc, "lock-after"));
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PutAsJsonAsync($"/api/admin/gp/groups/{office}/placement", new { parentId = lab, blockInheritance = false })).StatusCode);
    }

    [Fact]
    public async Task Applies_to_and_excluded_filter_the_pcs_where_a_gpo_is_linked()
    {
        var (_, _, _, pc) = await CreateAgentAsync();
        var kids = await GroupAsync("Kids");
        var gpo = await GpoAsync("Kids only", new Dictionary<string, string> { ["lock-after"] = "5" }, [Link("root")], [new { kind = "group", id = kids.ToString() }]);
        Assert.Null(await WinnerAsync(pc, "lock-after"));
        await MoveAsync(pc, kids);
        Assert.Equal("Kids only=5", await WinnerAsync(pc, "lock-after"));

        Assert.Equal(HttpStatusCode.OK, (await _admin.PutAsJsonAsync($"/api/admin/policies/{gpo}", new
        {
            name = "Kids only", settings = new Dictionary<string, string> { ["lock-after"] = "5" }, links = new[] { Link("root") },
            targets = new object[] { new { kind = "group", id = kids.ToString() }, new { kind = "device", id = pc.ToString(), exclude = true } },
        })).StatusCode);
        Assert.Null(await WinnerAsync(pc, "lock-after"));
        var one = await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/policies/{gpo}");
        Assert.Equal("Every PC", one.GetProperty("linkedTo").GetString());
        Assert.Equal("Kids", one.GetProperty("appliesTo").GetString());

        // Linked nowhere: reaches nothing, whatever it applies to.
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.DeleteAsync($"/api/admin/policies/{gpo}/links?kind=root")).StatusCode);
        Assert.Equal(0, (await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/policies/{gpo}")).GetProperty("links").GetArrayLength());
    }

    [Fact]
    public async Task Gpo_status_can_switch_off_the_computer_or_user_half()
    {
        var (_, _, _, pc) = await CreateAgentAsync();
        var settings = new Dictionary<string, string> { ["lock-after"] = "5", ["lock-screen-notifications"] = "on" };
        var gpo = await GpoAsync("Both", settings, [Link("root")], status: "computer-disabled");
        Assert.Null(await WinnerAsync(pc, "lock-after"));
        Assert.Equal("Both=on", await WinnerAsync(pc, "lock-screen-notifications"));

        async Task Status(string status) => Assert.Equal(HttpStatusCode.OK, (await _admin.PutAsJsonAsync($"/api/admin/policies/{gpo}",
            new { name = "Both", settings, links = new[] { Link("root") }, targets = Array.Empty<object>(), status })).StatusCode);
        await Status("user-disabled");
        Assert.Equal("Both=5", await WinnerAsync(pc, "lock-after"));
        Assert.Null(await WinnerAsync(pc, "lock-screen-notifications"));
        await Status("disabled");
        Assert.Equal(0, (await PcPolicyAsync(pc)).GetProperty("policies").GetArrayLength());
        await Status("enabled");
        Assert.Equal(2, (await PcPolicyAsync(pc)).GetProperty("settings").GetArrayLength());

        var bad = await _admin.PostAsJsonAsync("/api/admin/policies", new { name = "Bad", settings, links = new[] { Link("group", 999) } });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [Fact]
    public async Task Smart_group_links_come_after_the_pcs_own_groups()
    {
        var (_, _, _, pc) = await CreateAgentAsync();
        var smart = await _admin.PostAsJsonAsync("/api/admin/smart-groups", new { name = "All Windows", match = "all", rules = new[] { new { field = "hostname", op = "starts-with", value = "PC-" } } });
        Assert.True(smart.IsSuccessStatusCode, await smart.Content.ReadAsStringAsync());
        var smartId = (await smart.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
        await GpoAsync("Domain", new Dictionary<string, string> { ["lock-after"] = "5" }, [Link("root")]);
        await GpoAsync("Windows", new Dictionary<string, string> { ["lock-after"] = "10" }, [Link("smart", smartId)]);
        await GpoAsync("Everyone group", new Dictionary<string, string> { ["lock-after"] = "15" }, [Link("group", 1)]);
        var order = (await PcPolicyAsync(pc)).GetProperty("policies").EnumerateArray().Select(p => p.GetProperty("name").GetString()).ToList();
        Assert.Equal(["Everyone group", "Windows", "Domain"], order);
    }

    [Fact]
    public async Task Policies_from_before_gpos_keep_reaching_the_same_pcs()
    {
        var folder = Path.Combine(Path.GetTempPath(), "devicehaven-gpo-migration", Guid.NewGuid().ToString("N"));
        try
        {
            long kids, strict, office;
            using (var first = new TestServerFactory(folder, keepData: true))
            {
                using var admin = first.CreateAdminClient();
                var created = await admin.PostAsJsonAsync("/api/admin/groups", new { name = "Kids" });
                kids = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
                async Task<long> Old(string name, object[] targets) =>
                    (await (await admin.PostAsJsonAsync("/api/admin/policies", new { name, settings = new Dictionary<string, string> { ["lock-after"] = "5" }, targets }))
                        .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
                office = await Old("Office", [new { kind = "all" }]);
                strict = await Old("Strict", [new { kind = "group", id = kids.ToString() }]);
                await Old("Nowhere", []);
            }
            // Make it look like a database from before links: no links, no status, targets as they were.
            using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(folder, "devicehaven.db")};Pooling=False"))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = $$"""
                    DELETE FROM policy_links;
                    ALTER TABLE device_policies DROP COLUMN status;
                    UPDATE device_policies SET targets = '[{"kind":"all","id":null,"exclude":false}]', priority = 2 WHERE id = {{office}};
                    UPDATE device_policies SET priority = 1 WHERE id = {{strict}};
                    """;
                cmd.ExecuteNonQuery();
            }
            using var second = new TestServerFactory(folder, keepData: true);
            using var admin2 = second.CreateAdminClient();
            var list = (await admin2.GetFromJsonAsync<JsonElement>("/api/admin/policies")).EnumerateArray().ToDictionary(p => p.GetProperty("name").GetString()!);
            Assert.Equal("Every PC", list["Office"].GetProperty("linkedTo").GetString());
            Assert.Equal(0, list["Office"].GetProperty("targets").GetArrayLength());   // "all" is just the link now
            Assert.Equal("Kids", list["Strict"].GetProperty("appliesTo").GetString());
            Assert.Equal(0, list["Nowhere"].GetProperty("links").GetArrayLength());
            var tree = await admin2.GetFromJsonAsync<JsonElement>("/api/admin/gp/tree");
            Assert.Equal(["Strict", "Office"], tree.GetProperty("root").GetProperty("links").EnumerateArray().Select(l => l.GetProperty("name").GetString()));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
        }
    }

    // ---------- The GPO editor: Disabled, comments, review, History ----------

    [Fact]
    public async Task A_setting_with_one_state_can_be_disabled_and_writes_the_opposite()
    {
        var (worker, _, host, _) = await CreateAgentAsync();
        const string Copilot = @"SOFTWARE\Policies\Microsoft\Windows\WindowsCopilot";
        await GpoAsync("No Copilot", new Dictionary<string, string> { ["copilot"] = "on" }, [Link("root")]);
        await SyncAsync(worker);
        Assert.Equal(("DWORD", "1"), host.Machine[$@"{Copilot}|TurnOffWindowsCopilot"]);

        var id = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/policies"))[0].GetProperty("id").GetInt64();
        Assert.Equal(HttpStatusCode.OK, (await _admin.PutAsJsonAsync($"/api/admin/policies/{id}", new
        {
            name = "No Copilot", settings = new Dictionary<string, string> { ["copilot"] = "~disabled" }, links = new[] { Link("root") }, targets = Array.Empty<object>(),
        })).StatusCode);
        await SyncAsync(worker);
        Assert.Equal(("DWORD", "0"), host.Machine[$@"{Copilot}|TurnOffWindowsCopilot"]);
        Assert.Equal(("DWORD", "0"), host.User[$@"{Copilot}|TurnOffWindowsCopilot"]);

        // Only settings with one on/off state have one; the catalog says which.
        var bad = await _admin.PostAsJsonAsync("/api/admin/policies", new { name = "Bad", settings = new Dictionary<string, string> { ["defender"] = "~disabled" }, links = new[] { Link("root") } });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var catalog = (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/policy-settings")).GetProperty("settings").EnumerateArray().ToList();
        Assert.True(catalog.Single(x => x.GetProperty("id").GetString() == "copilot").GetProperty("canDisable").GetBoolean());
        Assert.False(catalog.Single(x => x.GetProperty("id").GetString() == "defender").GetProperty("canDisable").GetBoolean());
        Assert.False(catalog.Single(x => x.GetProperty("id").GetString() == "lock-after").GetProperty("canDisable").GetBoolean());
    }

    [Fact]
    public async Task Settings_keep_comments_and_the_review_shows_old_and_new_and_who_wins()
    {
        var (_, _, _, pc) = await CreateAgentAsync();
        await GpoAsync("Security", new Dictionary<string, string> { ["lock-after"] = "5" }, [Link("root", enforced: true)]);
        var mine = await GpoAsync("Office", new Dictionary<string, string> { ["lock-after"] = "10" }, [Link("group", 1)]);

        var body = new
        {
            name = "Office", settings = new Dictionary<string, string> { ["lock-after"] = "20", ["copilot"] = "on" }, links = new[] { Link("group", 1) },
            targets = Array.Empty<object>(), comments = new Dictionary<string, string> { ["lock-after"] = "Ticket 4821", ["camera"] = "not in this GPO" },
        };
        var review = await (await _admin.PostAsJsonAsync($"/api/admin/policies/{mine}/preview", body)).Content.ReadFromJsonAsync<JsonElement>();
        var changes = review.GetProperty("changes").EnumerateArray().Select(c => $"{c.GetProperty("label").GetString()}: {c.GetProperty("before").GetString()} → {c.GetProperty("after").GetString()}").ToList();
        Assert.Contains("Lock after no use: 10 minutes → 20 minutes", changes);
        Assert.Contains("Copilot in Windows: Not configured → Off", changes);
        Assert.Contains("Comment on Lock after no use: none → Ticket 4821", changes);
        Assert.Equal(1, review.GetProperty("reach").GetProperty("pcs").GetInt32());
        var kept = Assert.Single(review.GetProperty("overridden").EnumerateArray());
        Assert.Equal("Security", kept.GetProperty("winner").GetString());
        Assert.True(kept.GetProperty("enforced").GetBoolean());
        Assert.Equal("5 minutes", kept.GetProperty("value").GetString());
        Assert.Equal("Security=5", await WinnerAsync(pc, "lock-after"));   // nothing saved yet
        Assert.Equal("10", (await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/policies/{mine}")).GetProperty("settings").GetProperty("lock-after").GetString());

        Assert.Equal(HttpStatusCode.OK, (await _admin.PutAsJsonAsync($"/api/admin/policies/{mine}", body)).StatusCode);
        var saved = await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/policies/{mine}");
        var comments = saved.GetProperty("comments");
        Assert.Equal("Ticket 4821", comments.GetProperty("lock-after").GetString());
        Assert.False(comments.TryGetProperty("camera", out _));   // only on settings the GPO has

        var problem = await (await _admin.PostAsJsonAsync("/api/admin/policies/preview", new { name = "", settings = new { } })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(string.IsNullOrEmpty(problem.GetProperty("problem").GetString()));
    }

    [Fact]
    public async Task History_keeps_every_version_with_its_reason_and_an_old_one_can_be_restored()
    {
        var (_, _, _, pc) = await CreateAgentAsync();
        var sales = await GroupAsync("Sales");
        var id = await GpoAsync("Office", new Dictionary<string, string> { ["lock-after"] = "10" }, [Link("root")]);
        async Task Put(string minutes, string reason) => Assert.Equal(HttpStatusCode.OK, (await _admin.PutAsJsonAsync($"/api/admin/policies/{id}", new
        {
            name = "Office", settings = new Dictionary<string, string> { ["lock-after"] = minutes }, links = new[] { Link("root") }, targets = Array.Empty<object>(), reason, apply = "next",
        })).StatusCode);
        await Put("15", "Ticket 1: people kept getting locked out");
        await Put("30", "Ticket 2");
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.PostAsJsonAsync($"/api/admin/policies/{id}/links", Link("group", sales))).StatusCode);

        var versions = (await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/policies/{id}/versions")).EnumerateArray().ToList();
        Assert.Equal([4, 3, 2, 1], versions.Select(v => v.GetProperty("version").GetInt32()));
        Assert.Equal("Linked to Sales (not enforced, link on)", Assert.Single(versions[0].GetProperty("changes").EnumerateArray()).GetString());
        Assert.Equal("Ticket 2", versions[1].GetProperty("reason").GetString());
        Assert.Contains("Lock after no use: 15 minutes → 30 minutes", versions[1].GetProperty("changes").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("Created", versions[3].GetProperty("changes")[0].GetString());

        // Back to version 2: 15 minutes and only the one link; saved as version 5.
        var restore = await _admin.PostAsJsonAsync($"/api/admin/policies/{id}/versions/2/restore", new { reason = "Ticket 2 was wrong" });
        Assert.Equal(HttpStatusCode.OK, restore.StatusCode);
        Assert.Equal("Office=15", await WinnerAsync(pc, "lock-after"));
        var latest = (await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/policies/{id}/versions"))[0];
        Assert.Equal(5, latest.GetProperty("version").GetInt32());
        Assert.Equal("Ticket 2 was wrong", latest.GetProperty("reason").GetString());
        var lines = latest.GetProperty("changes").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Equal("Restored version 2", lines[0]);
        Assert.Contains("Lock after no use: 30 minutes → 15 minutes", lines);
        Assert.Contains(lines, l => l!.StartsWith("Linked to: Every PC, Sales → Every PC", StringComparison.Ordinal));
        var audit = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/policies/history");
        Assert.Contains(audit.EnumerateArray(), h => h.GetProperty("changes").EnumerateArray().Any(l => l.GetString() == "Reason: Ticket 2 was wrong"));
    }

    // ---------- Group Policy results on a PC (like gpresult), and Refresh policy now ----------

    [Fact]
    public async Task Results_show_each_gpo_the_pc_gets_and_why_it_doesnt_get_the_others()
    {
        var (_, _, _, pc) = await CreateAgentAsync();
        var office = await GroupAsync("Office");
        var lab = await GroupAsync("Lab", office, block: true);
        var warehouse = await GroupAsync("Warehouse");
        await MoveAsync(pc, lab);
        await GpoAsync("Domain", new Dictionary<string, string> { ["lock-after"] = "5" }, [Link("root")]);
        await GpoAsync("Baseline", new Dictionary<string, string> { ["copilot"] = "on" }, [Link("root", enforced: true)]);
        await GpoAsync("Lab A", new Dictionary<string, string> { ["lock-after"] = "15" }, [Link("group", lab)]);
        await GpoAsync("Lab B", new Dictionary<string, string> { ["lock-after"] = "20" }, [Link("group", lab)]);
        await GpoAsync("Stores", new Dictionary<string, string> { ["lock-after"] = "1" }, [Link("group", warehouse)]);
        await GpoAsync("Draft", new Dictionary<string, string> { ["lock-after"] = "2" }, []);
        await GpoAsync("Paused link", new Dictionary<string, string> { ["lock-after"] = "3" }, [Link("group", lab, enabled: false)]);
        await GpoAsync("Off", new Dictionary<string, string> { ["lock-after"] = "4" }, [Link("group", lab)], status: "disabled");
        await GpoAsync("Not here", new Dictionary<string, string> { ["lock-after"] = "6" }, [Link("group", lab)], [new { kind = "device", id = pc.ToString(), exclude = true }]);
        await GpoAsync("Warehouse only", new Dictionary<string, string> { ["lock-after"] = "7" }, [Link("group", lab)], [new { kind = "group", id = warehouse.ToString(), exclude = false }]);

        var r = await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/devices/{pc}/gp-results");
        Assert.Equal(["Every PC", "Office", "Lab"], r.GetProperty("path").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["Lab"], r.GetProperty("blocks").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["Baseline", "Lab A", "Lab B"], r.GetProperty("applied").EnumerateArray().Select(x => x.GetProperty("name").GetString()));
        var denied = r.GetProperty("denied").EnumerateArray().ToDictionary(x => x.GetProperty("name").GetString()!, x => x.GetProperty("reason").GetString()!);
        Assert.StartsWith("Blocked: Lab blocks inheritance", denied["Domain"], StringComparison.Ordinal);
        Assert.Equal("Not linked where this PC is (it's linked to Warehouse).", denied["Stores"]);
        Assert.Equal("Not linked anywhere.", denied["Draft"]);
        Assert.Equal("The link at Lab is switched off.", denied["Paused link"]);
        Assert.Equal("Its GPO status is All settings disabled.", denied["Off"]);
        Assert.Equal("Excluded: this PC is excluded.", denied["Not here"]);
        Assert.Equal("Filtered out: it applies only to the group Warehouse.", denied["Warehouse only"]);

        var lockAfter = r.GetProperty("settings").EnumerateArray().Single(s => s.GetProperty("id").GetString() == "lock-after");
        Assert.Equal("Lab A", lockAfter.GetProperty("winner").GetString());
        Assert.Equal("Lab, link order 1", lockAfter.GetProperty("through").GetString());
        var also = Assert.Single(lockAfter.GetProperty("also").EnumerateArray());
        Assert.Equal("Lab B", also.GetProperty("name").GetString());
        Assert.Equal("20 minutes", also.GetProperty("value").GetString());
    }

    [Fact]
    public async Task Refresh_policy_now_makes_the_pc_apply_its_gpos_again_and_report_back()
    {
        var (worker, _, _, pc) = await CreateAgentAsync();
        await GpoAsync("Domain", new Dictionary<string, string> { ["lock-after"] = "5" }, [Link("root")]);
        await SyncAsync(worker);
        async Task<JsonElement> RefreshAsync() => (await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/devices/{pc}/gp-results")).GetProperty("refresh");
        Assert.Equal(JsonValueKind.Null, (await RefreshAsync()).ValueKind);

        Assert.Equal(HttpStatusCode.OK, (await _admin.PostAsync($"/api/admin/devices/{pc}/policy/refresh", null)).StatusCode);
        var asked = await RefreshAsync();
        Assert.Equal(JsonValueKind.Null, asked.GetProperty("sentAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, asked.GetProperty("doneAt").ValueKind);

        await worker.RunOnceAsync(CancellationToken.None);   // picks it up (the policy comes again although the PC has it)
        Assert.NotEqual(JsonValueKind.Null, (await RefreshAsync()).GetProperty("sentAt").ValueKind);
        await worker.RunOnceAsync(CancellationToken.None);   // and reports back
        Assert.NotEqual(JsonValueKind.Null, (await RefreshAsync()).GetProperty("doneAt").ValueKind);

        // A whole place at once: the groups inside a group too.
        var office = await GroupAsync("Office");
        var sales = await GroupAsync("Sales", office);
        await MoveAsync(pc, sales);
        var many = await (await _admin.PostAsJsonAsync("/api/admin/gp/refresh", new { kind = "group", id = office.ToString() })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, many.GetProperty("devices").GetInt32());
        Assert.Equal(JsonValueKind.Null, (await RefreshAsync()).GetProperty("sentAt").ValueKind);
        var history = await _admin.GetFromJsonAsync<JsonElement>("/api/admin/policies/history");
        Assert.Contains(history.EnumerateArray(), h => h.GetProperty("action").GetString() == "policy.refresh");
    }
}
