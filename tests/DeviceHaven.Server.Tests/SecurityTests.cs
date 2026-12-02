using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeviceHaven.Agent;
using DeviceHaven.Agent.Inventory;
using DeviceHaven.Agent.Updates;
using Microsoft.Extensions.DependencyInjection;
using DeviceHaven.Server.Imaging;
using DeviceHaven.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeviceHaven.Server.Tests;

/// <summary>BitLocker key backup, managed admin passwords, group settings and the security score.</summary>
public sealed class SecurityTests : IDisposable
{
    private readonly TestServerFactory _factory = new();
    private readonly HttpClient _admin;
    private readonly string _agentDir = Path.Combine(Path.GetTempPath(), "devicehaven-agent-tests", Guid.NewGuid().ToString("N"));
    private const string FakeFingerprint = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string KeyId = "{6A1B2C3D-0000-4E5F-8A9B-0C1D2E3F4A5B}";
    private const string Password = "111111-222222-333333-444444-555555-666666-777777-888888";

    public SecurityTests() => _admin = _factory.CreateAdminClient();

    public void Dispose()
    {
        _admin.Dispose();
        _factory.Dispose();
        try { Directory.Delete(_agentDir, recursive: true); } catch (IOException) { }
    }

    private sealed class FixedCollector(InventorySnapshot snapshot) : IInventoryCollector
    {
        public InventorySnapshot Collect() => snapshot;
    }

    /// <summary>Stands in for BitLocker, the registry and local accounts.</summary>
    private sealed class FakeSecurity : IPcSecurity
    {
        public List<RecoveryKey> Keys { get; } = [new("C:", KeyId, Password)];
        public int KeyReads { get; private set; }
        public List<PolicyPayload> Applied { get; } = [];
        public Dictionary<string, string> Accounts { get; } = [];
        public string? FailWith { get; set; }

        public IReadOnlyList<RecoveryKey> ReadRecoveryKeys() { KeyReads++; return Keys.ToList(); }

        public PolicyReport ApplyPolicy(PolicyPayload policy)
        {
            Applied.Add(policy);
            return new PolicyReport(policy.Hash, policy.Values.Count, 0, null, DateTimeOffset.UtcNow);
        }

        public string? SetAdminPassword(string account, string password)
        {
            if (FailWith is not null) return FailWith;
            Accounts[account] = password;
            return null;
        }
    }

    private async Task<(AgentWorker Worker, AgentStore Store, FakeSecurity Security, Guid DeviceId)> CreateAgentAsync()
    {
        var code = await _factory.CreateCodeAsync();
        var store = new AgentStore(_agentDir);
        store.SaveConfig(new AgentConfig { ServerUrl = "https://devicehaven.test:8443", Fingerprint = FakeFingerprint, EnrollmentCode = code });
        var security = new FakeSecurity();
        ServerClient Client(AgentConfig c) => new(c.ServerUrl!, c.Fingerprint!, _factory.Server.CreateHandler());
        var runner = new CommandRunner(store, new UpdateService(NullLogger<UpdateService>.Instance), NullLogger<CommandRunner>.Instance,
            security: security, server: () => Client(store.LoadConfig()));
        var worker = new AgentWorker(store, new FixedCollector(ServerSecurityTests.SampleInventory()), NullLogger<AgentWorker>.Instance,
            Client, runner: runner, security: security);
        await worker.RunOnceAsync(CancellationToken.None);
        return (worker, store, security, store.LoadState().DeviceId!.Value);
    }

    private async Task<JsonElement> GetAsync(string url) => await _admin.GetFromJsonAsync<JsonElement>(url);

    private async Task SetGroupPolicyAsync(object policy)
    {
        var response = await _admin.PutAsJsonAsync("/api/admin/groups/1", new { name = "Everyone", policy });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task Recovery_keys_are_saved_encrypted_found_by_id_and_shown_to_admins()
    {
        var (worker, _, security, id) = await CreateAgentAsync();

        var pc = await GetAsync($"/api/admin/devices/{id}/security");
        var key = Assert.Single(pc.GetProperty("recoveryKeys").EnumerateArray());
        Assert.Equal(KeyId, key.GetProperty("protectorId").GetString());
        Assert.DoesNotContain(Password, pc.GetRawText());

        // Not stored in plain text.
        foreach (var file in Directory.GetFiles(_factory.DataDirectory, "devicehaven.db*"))
        {
            // The server has it open (Windows locks it), so read it the way SQLite shares it.
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy);
            Assert.DoesNotContain("111111-222222", System.Text.Encoding.ASCII.GetString(copy.ToArray()));
        }

        // Found from the first characters the recovery screen shows.
        var found = await GetAsync("/api/admin/recovery-keys?id=6A1B2C3D");
        Assert.Equal(id, Assert.Single(found.EnumerateArray()).GetProperty("deviceId").GetGuid());

        var shown = await (await _admin.PostAsync($"/api/admin/devices/{id}/recovery-keys/{Uri.EscapeDataString(KeyId)}/reveal", null)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(Password, shown.GetProperty("password").GetString());
        var audit = await _admin.GetStringAsync("/api/admin/audit");
        Assert.Contains("bitlocker.key_viewed", audit);

        // Unchanged keys aren't read and sent again every check-in.
        var reads = security.KeyReads;
        await worker.RunOnceAsync(CancellationToken.None);
        Assert.Equal(reads, security.KeyReads);

        // A new key replaces the old one; the old one is kept, marked removed.
        security.Keys[0] = new("C:", "{7A1B2C3D-0000-4E5F-8A9B-0C1D2E3F4A5B}", "999999-222222-333333-444444-555555-666666-777777-888888");
        var state = new AgentStore(_agentDir);
        state.Update(s => s.ForceInventory = true);
        await worker.RunOnceAsync(CancellationToken.None);
        pc = await GetAsync($"/api/admin/devices/{id}/security");
        var keys = pc.GetProperty("recoveryKeys").EnumerateArray().ToList();
        Assert.Equal(2, keys.Count);
        Assert.Single(keys, k => k.GetProperty("removedAt").ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public async Task Server_asks_again_for_keys_it_does_not_have()
    {
        var (worker, store, security, id) = await CreateAgentAsync();
        // As after restoring an older backup: the server's copy is out of date.
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_factory.DataDirectory, "devicehaven.db")}"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "DELETE FROM recovery_keys; UPDATE devices SET escrow_hash = NULL";
            cmd.ExecuteNonQuery();
        }
        await worker.RunOnceAsync(CancellationToken.None);   // server asks
        await worker.RunOnceAsync(CancellationToken.None);   // agent sends
        var pc = await GetAsync($"/api/admin/devices/{id}/security");
        Assert.Single(pc.GetProperty("recoveryKeys").EnumerateArray());
    }

    [Fact]
    public async Task Admin_password_reaches_the_server_before_the_account_and_rotates_after_being_viewed()
    {
        var (worker, _, security, id) = await CreateAgentAsync();
        await SetGroupPolicyAsync(new { adminPassword = new { enabled = true, account = "HelpDesk", length = 18, rotateDays = 30, afterRevealHours = 4 } });

        var scheduler = _factory.Services.GetRequiredService<Scheduler>();
        var escrow = _factory.Services.GetRequiredService<DeviceHaven.Server.Security.EscrowService>();
        Assert.Equal(1, escrow.QueueDueRotations());
        Assert.Equal(0, escrow.QueueDueRotations());          // only one at a time

        await worker.RunOnceAsync(CancellationToken.None);   // gets the command
        await worker.Runner.RunPendingAsync(CancellationToken.None);
        for (var i = 0; i < 100 && !security.Accounts.ContainsKey("HelpDesk"); i++) await Task.Delay(100);   // slow build machines
        var password = Assert.Contains("HelpDesk", (IDictionary<string, string>)security.Accounts);
        Assert.Equal(18, password.Length);

        var shown = await (await _admin.PostAsync($"/api/admin/devices/{id}/admin-password/reveal", null)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(password, shown.GetProperty("password").GetString());
        Assert.Equal("HelpDesk", shown.GetProperty("account").GetString());
        Assert.Equal(4, shown.GetProperty("changesInHours").GetInt32());

        // Nothing due yet; after the waiting time, a new one is queued.
        Assert.Equal(0, escrow.QueueDueRotations());
        _factory.Time.Advance(TimeSpan.FromHours(5));
        escrow.QueueDueRotations();   // (the background scheduler may have got there first)
        var pc = await GetAsync($"/api/admin/devices/{id}/security");
        Assert.Equal("requested", pc.GetProperty("adminPassword").GetProperty("history")[0].GetProperty("state").GetString());
        _ = scheduler;
    }

    [Fact]
    public async Task A_password_the_PC_could_not_set_is_never_shown()
    {
        var (worker, _, security, id) = await CreateAgentAsync();
        await SetGroupPolicyAsync(new { adminPassword = new { enabled = true } });
        security.FailWith = "Couldn't set the password (error 2245).";
        var rotate = await _admin.PostAsync($"/api/admin/devices/{id}/admin-password/rotate", null);
        Assert.Equal(HttpStatusCode.NoContent, rotate.StatusCode);

        await worker.RunOnceAsync(CancellationToken.None);
        await worker.Runner.RunPendingAsync(CancellationToken.None);

        // The PC reports the failure in the background: wait for it rather than for a fixed time.
        string? state = null;
        for (var i = 0; i < 50 && state != "failed"; i++)
        {
            await Task.Delay(100);
            var pc = await GetAsync($"/api/admin/devices/{id}/security");
            state = pc.GetProperty("adminPassword").GetProperty("history")[0].GetProperty("state").GetString();
        }
        Assert.Equal("failed", state);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.PostAsync($"/api/admin/devices/{id}/admin-password/reveal", null)).StatusCode);
    }

    [Fact]
    public async Task A_PC_can_only_hand_in_a_password_the_server_asked_for()
    {
        var (_, store, _, _) = await CreateAgentAsync();
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/agent/admin-password")
        {
            Content = JsonContent.Create(new AdminPasswordEscrow(Guid.NewGuid(), "DHAdmin", "Abcdefgh-123456789"), ProtocolJson.Default.AdminPasswordEscrow),
        };
        message.Headers.Authorization = new("Bearer", store.LoadToken());
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.SendAsync(message)).StatusCode);
    }

    [Fact]
    public async Task Group_settings_reach_the_PC_once_and_report_back()
    {
        var (worker, _, security, id) = await CreateAgentAsync();
        Assert.Single(security.Applied);   // the empty set, so anything set earlier is undone
        Assert.Empty(security.Applied[0].Values);

        await SetGroupPolicyAsync(new
        {
            settings = new[] { "firewall-on", "smb1-off", "made-up" },
            registry = new[] { new { hive = "SOFTWARE", path = @"Contoso\App", name = "Mode", type = "DWORD", value = "2" } },
        });
        await worker.RunOnceAsync(CancellationToken.None);
        var applied = security.Applied[^1];
        Assert.Equal(8, applied.Values.Count);   // firewall on + block inbound for 3 profiles, SMB1, custom
        Assert.Contains(applied.Values, v => v.Name == "SMB1" && v.Hive == "SYSTEM");

        await worker.RunOnceAsync(CancellationToken.None);   // sends the result
        var count = security.Applied.Count;
        await worker.RunOnceAsync(CancellationToken.None);
        Assert.Equal(count, security.Applied.Count);         // not re-sent or re-applied straight away

        var pc = await GetAsync($"/api/admin/devices/{id}/security");
        Assert.Equal("applied", pc.GetProperty("policy").GetProperty("state").GetString());
    }

    [Fact]
    public async Task Security_score_counts_what_the_PC_reported()
    {
        var (_, _, _, id) = await CreateAgentAsync();
        var fleet = await GetAsync("/api/admin/security");
        var device = Assert.Single(fleet.GetProperty("devices").EnumerateArray());
        var score = device.GetProperty("score");
        Assert.True(score.ValueKind == JsonValueKind.Null || score.GetInt32() is >= 0 and <= 100);
        Assert.Contains(fleet.GetProperty("checks").EnumerateArray(), c => c.GetProperty("id").GetString() == "bitlocker");
        _ = id;
    }

    [Fact]
    public void Score_ignores_what_the_PC_could_not_tell()
    {
        var strong = SecurityRules.Score(new SecurityRules.Facts(
            ServerSecurityTests.SampleInventory() with
            {
                Disks = [new DiskInfo("C:\\", 100, 50, true)],
                DefenderRealTimeOn = true,
                Security = new SecurityInfo(SecureBoot: true, Tpm: true, FirewallDomain: true, FirewallPrivate: true, FirewallPublic: true,
                    UacOn: true, Smb1On: false, GuestEnabled: false, LocalAdmins: ["PC\\Tim"], DefenderSignatureAgeDays: 0),
            }, RecoveryKeySaved: true, AdminPasswordManaged: true, PendingSecurityUpdateDays: 0));
        Assert.Equal(100, strong.Score);

        var weak = SecurityRules.Score(new SecurityRules.Facts(
            ServerSecurityTests.SampleInventory() with
            {
                Disks = [new DiskInfo("C:\\", 100, 50, false)],
                DefenderRealTimeOn = false,
                Security = new SecurityInfo(FirewallPublic: false),
            }, RecoveryKeySaved: false, AdminPasswordManaged: false, PendingSecurityUpdateDays: 30));
        Assert.True(weak.Score < 20, $"score {weak.Score}");
        Assert.Null(SecurityRules.Score(new SecurityRules.Facts(null, false, false, null)).Score);   // nothing reported yet
        Assert.Null(weak.Checks.Single(c => c.Id == "recovery-key").Passed);   // no BitLocker, so no key to save
    }

    [Fact]
    public void Manage_bde_output_is_read_in_any_language()
    {
        const string output = """
            BitLocker-Laufwerkverschlüsselung: Konfigurationstool, Version 10.0.26100
            Volume "C:" [Windows]
            Alle Schlüsselschutzvorrichtungen

                Numerisches Kennwort:
                  ID: {6A1B2C3D-0000-4E5F-8A9B-0C1D2E3F4A5B}
                  Kennwort:
                    111111-222222-333333-444444-555555-666666-777777-888888
            """;
        var (id, password) = Assert.Single(RecoveryKeys.ParseManageBde(output));
        Assert.Equal(KeyId, id);
        Assert.Equal(Password, password);
    }

    [Fact]
    public void Generated_admin_passwords_are_strong_and_readable()
    {
        for (var i = 0; i < 200; i++)
        {
            var p = AdminPasswords.Generate(20);
            Assert.Equal(20, p.Length);
            Assert.Contains(p, char.IsUpper);
            Assert.Contains(p, char.IsLower);
            Assert.Contains(p, char.IsDigit);
            Assert.DoesNotContain(p, c => "0O1lI".Contains(c));
        }
        Assert.True(AdminPasswords.IsAccountName("DHAdmin"));
        Assert.False(AdminPasswords.IsAccountName("bad/name"));
        Assert.False(AdminPasswords.IsAccountName("averyveryverylongaccountname"));
    }

    [Fact]
    public void Every_policy_setting_makes_valid_registry_values()
    {
        Assert.Equal(PolicyCatalog.Items.Count, PolicyCatalog.Items.Select(i => i.Id).Distinct().Count());
        foreach (var setting in PolicyCatalog.Items)
        {
            var entry = setting.Param is not { } p ? setting.Id
                : $"{setting.Id}={(p.Default.Length > 0 ? p.Default : p.Placeholder)}";
            var normal = PolicyCatalog.Normalize(entry);
            Assert.True(normal is not null, $"{entry} isn't accepted");
            var resolved = PolicyCatalog.Resolve(new Data.UpdatePolicy(Settings: [normal!]));
            Assert.NotEmpty(resolved.Values);
            Assert.All(resolved.Values, v =>
            {
                Assert.True(ImageRules.IsValid(v), $"{setting.Id}: {v.Hive}\\{v.Path}\\{v.Name} = {v.Value}");
                Assert.DoesNotContain("{value}", v.Value);
                Assert.DoesNotContain("{v0}", v.Value);
            });
        }
        Assert.True(PolicyCatalog.Items.Count >= 80);
        Assert.True(PolicyCatalog.Items.Count(i => i.Locked) >= 70);   // nearly all are real Windows policies
    }

    [Fact]
    public void Setting_values_are_checked_and_filled_in()
    {
        Assert.Equal("lock-idle=15", PolicyCatalog.Normalize("lock-idle"));                    // default
        Assert.Null(PolicyCatalog.Normalize("lock-idle=999"));                                   // out of range
        Assert.Null(PolicyCatalog.Normalize("edge-homepage=not a url"));
        Assert.Null(PolicyCatalog.Normalize("made-up"));
        var resolved = PolicyCatalog.Resolve(new Data.UpdatePolicy(Settings: ["lock-idle=10", "wu-active-hours=7|23", "edge-homepage=https://masonlab.dev"]));
        Assert.Contains(resolved.Values, v => v.Name == "InactivityTimeoutSecs" && v.Value == "600");
        Assert.Contains(resolved.Values, v => v.Name == "ActiveHoursStart" && v.Value == "7");
        Assert.Contains(resolved.Values, v => v.Name == "ActiveHoursEnd" && v.Value == "23");
        Assert.Contains(resolved.Values, v => v.Path.EndsWith("RestoreOnStartupURLs") && v.Value == "https://masonlab.dev");
        Assert.True(PolicyCatalog.Find("lock-idle")!.Locked);
        Assert.False(PolicyCatalog.Find("taskbar-left")!.Locked);
    }

    [Fact]
    public void Registry_pol_files_match_the_gpedit_format()
    {
        // One DWORD entry, byte for byte as gpedit.msc writes it.
        var entry = PolEntry.From(@"Software\Policies\Test", new RegistryValue("SOFTWARE", "x", "Val", "DWORD", "7"));
        var bytes = PolFile.Write([entry]);
        var expected = new List<byte> { 0x50, 0x52, 0x65, 0x67, 1, 0, 0, 0 };
        void Text(string t) => expected.AddRange(System.Text.Encoding.Unicode.GetBytes(t));
        Text("["); Text(@"Software\Policies\Test" + "\0"); Text(";"); Text("Val\0"); Text(";");
        expected.AddRange(BitConverter.GetBytes(4u)); Text(";"); expected.AddRange(BitConverter.GetBytes(4u)); Text(";");
        expected.AddRange(BitConverter.GetBytes(7u)); Text("]");
        Assert.Equal(expected.ToArray(), bytes);

        var back = Assert.Single(PolFile.Read(bytes));
        Assert.Equal(entry.Key, back.Key);
        Assert.Equal(entry.Data, back.Data);
    }

    [Fact]
    public void Local_group_policy_keeps_other_settings_and_bumps_the_version()
    {
        var root = Path.Combine(_agentDir, "GroupPolicy");
        Directory.CreateDirectory(Path.Combine(root, "Machine"));
        var theirs = new PolEntry(@"Software\Policies\Theirs", "Keep", PolEntry.RegDword, BitConverter.GetBytes(1u));
        File.WriteAllBytes(Path.Combine(root, "Machine", "Registry.pol"), PolFile.Write([theirs]));
        File.WriteAllText(Path.Combine(root, "gpt.ini"), "[General]\r\ngPCMachineExtensionNames=[{827D319E-6EAC-11D2-A4EA-00C04F79F83A}{803E14A0-B4FB-11D0-A0D0-00A0C90F574B}]\r\nVersion=3\r\n");
#pragma warning disable CA1416
        var gpo = new LocalGpo(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, root);
        var ours = new PolEntry(@"SOFTWARE\Policies\Microsoft\Windows\System", "EnableActivityFeed", PolEntry.RegDword, BitConverter.GetBytes(0u));
        Assert.True(gpo.Update(true, [ours], new HashSet<string>()));
        Assert.False(gpo.Update(true, [ours], new HashSet<string> { ours.Id }));   // nothing changed
        var entries = PolFile.Read(File.ReadAllBytes(gpo.MachinePol));
        Assert.Equal(2, entries.Count);
        var ini = File.ReadAllText(Path.Combine(root, "gpt.ini"));
        Assert.Contains("Version=4", ini);
        Assert.Contains("{35378EAC-683F-11D2-A89A-00C04FBBCFA2}{D02B1F72-3407-48AE-BA88-E8213C6761F1}", ini);
        Assert.Contains("{827D319E-6EAC-11D2-A4EA-00C04F79F83A}", ini);   // their extension kept

        // Taking ours out leaves theirs.
        Assert.True(gpo.Update(true, [], new HashSet<string> { ours.Id }));
        Assert.Equal("Keep", Assert.Single(PolFile.Read(File.ReadAllBytes(gpo.MachinePol))).ValueName);
        Assert.True(gpo.Update(false, [new PolEntry(@"Software\Policies\U", "A", PolEntry.RegDword, BitConverter.GetBytes(1u))], new HashSet<string>()));
        Assert.Contains($"Version={(1 << 16) | 5}", File.ReadAllText(Path.Combine(root, "gpt.ini")));
#pragma warning restore CA1416
    }
}
