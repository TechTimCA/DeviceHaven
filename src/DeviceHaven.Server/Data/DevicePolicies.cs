using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeviceHaven.Server.Policies;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Data;

public static class PolicyTargetKinds
{
    public const string All = "all";
    public const string Group = "group";
    public const string Smart = "smart";
    public const string Device = "device";
}

/// <summary>Who a policy is for: every PC, a group, a smart group or one PC. Exclude: never these PCs, whatever else includes them.</summary>
public sealed record PolicyTarget(string Kind, string? Id = null, bool Exclude = false);

/// <summary>
/// A registry value of your own in a policy, for anything the catalog doesn't have. Like every policy value it must sit
/// under a Windows policy key (SOFTWARE\Policies or ...\CurrentVersion\Policies). User: HKCU for everyone who signs in, else HKLM.
/// </summary>
public sealed record PolicyCustomSetting(string Title, bool User, string Key, string Name, string Type, string Data)
{
    public PolicyValue Value => new(User, Key, Name, Type, Data);

    /// <summary>The id it's reported under: "reg-" and a short fingerprint of where it writes.</summary>
    public string SettingId => "reg-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Value.Id)))[..16].ToLowerInvariant();
}

/// <summary>
/// A named set of Windows settings, kept on the PCs it's for. Settings maps a setting's id to its value;
/// a setting that isn't there is not managed. Priority 1 is the highest: when two policies reach the
/// same PC and set the same thing, the higher one wins, setting by setting.
/// </summary>
public sealed record DevicePolicy(long Id, string Name, string? Description, int Priority, IReadOnlyDictionary<string, string> Settings,
    IReadOnlyList<PolicyTarget> Targets, DateTimeOffset UpdatedAt, string UpdatedBy, IReadOnlyList<PolicyCustomSetting>? Custom = null);

public sealed record DevicePolicySave(string? Name, string? Description, Dictionary<string, string?>? Settings, List<PolicyTarget>? Targets,
    List<PolicyCustomSetting>? Custom = null);

/// <summary>One PC's own value for a setting, over its policies. Value null: not managed on this PC.</summary>
public sealed record PolicyOverride(string SettingId, string? Value, DateTimeOffset SetAt, string SetBy);

/// <summary>
/// A setting as it lands on one PC: its value and where it came from (a policy, or the PC's own value).
/// Skipped says why it isn't sent to the PC.
/// </summary>
public sealed record EffectiveSetting(string Id, string Value, long? PolicyId, string? PolicyName, bool FromPc, string? Skipped = null);

/// <summary>What the PC last said: the policy it holds and how each setting stands.</summary>
public sealed record DevicePolicyState(string HeldHash, DevicePolicyReport? Report, DateTimeOffset At);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(List<PolicyTarget>))]
[JsonSerializable(typeof(List<PolicyCustomSetting>))]
[JsonSerializable(typeof(DevicePolicyReport))]
internal sealed partial class DevicePolicyJson : JsonSerializerContext;

public sealed partial class Store
{
    public const int MaxPolicyTargets = 50;
    public const int MaxPolicyNameLength = 64;
    public const int MaxPolicyDescriptionLength = 500;
    public const int MaxPolicyCustomSettings = 100;

    /// <summary>The policy cleaned up, or what's wrong with it.</summary>
    public (DevicePolicySave? Save, string? Error) NormalizeDevicePolicy(DevicePolicySave s)
    {
        var name = s.Name?.Trim() ?? "";
        if (name.Length is 0 or > MaxPolicyNameLength) return (null, $"Give the policy a name of up to {MaxPolicyNameLength} characters.");
        var description = string.IsNullOrWhiteSpace(s.Description) ? null : s.Description.Trim();
        if (description is { Length: > MaxPolicyDescriptionLength }) return (null, $"The description can be up to {MaxPolicyDescriptionLength} characters.");

        var settings = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (id, value) in s.Settings ?? [])
        {
            if (value is null) continue;   // not managed
            if (PolicySettings.Problem(id, value) is { } problem) return (null, problem);
            settings[id] = PolicySettings.Normalize(id, value);
        }

        var custom = new List<PolicyCustomSetting>();
        foreach (var c in s.Custom ?? [])
        {
            var title = c.Title?.Trim() ?? "";
            var key = (c.Key ?? "").Trim().Trim('\\');
            foreach (var prefix in new[] { @"HKLM\", @"HKCU\", @"HKEY_LOCAL_MACHINE\", @"HKEY_CURRENT_USER\" })
                if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) key = key[prefix.Length..];
            var type = (c.Type ?? "").Trim().ToUpperInvariant().Replace("REG_", "", StringComparison.Ordinal);
            var item = new PolicyCustomSetting(title, c.User, key, (c.Name ?? "").Trim(), type, (c.Data ?? "").Trim());
            if (title.Length is 0 or > 100) return (null, "Give each custom setting a name of up to 100 characters.");
            if (!PolicyValueRules.IsPolicyKey(key))
                return (null, $"{title}: the key must be under SOFTWARE\\Policies or SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Policies, where Windows keeps policies.");
            if (!PolicyValueRules.IsValid(item.Value))
                return (null, $"{title}: check the key, the value name (up to 128 characters), the type (DWORD or SZ) and the data (a whole number from 0 for DWORD, up to 1024 characters for SZ).");
            if (custom.Any(x => x.Value.Id == item.Value.Id)) return (null, $"{title}: another custom setting already writes {key}\\{item.Name}.");
            custom.Add(item);
        }
        if (custom.Count > MaxPolicyCustomSettings) return (null, $"A policy can have up to {MaxPolicyCustomSettings} custom settings.");

        var groups = ListGroups().Select(g => g.Id).ToHashSet();
        var smart = ListSmartGroups().Select(g => g.Id).ToHashSet();
        var pcs = ListDevices().Where(d => !d.Revoked).Select(d => d.Id).ToHashSet();
        var targets = new List<PolicyTarget>();
        foreach (var t in s.Targets ?? [])
        {
            var target = t.Kind switch
            {
                PolicyTargetKinds.All when !t.Exclude => new PolicyTarget(PolicyTargetKinds.All),
                PolicyTargetKinds.Group when long.TryParse(t.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var g) && groups.Contains(g) =>
                    new PolicyTarget(PolicyTargetKinds.Group, g.ToString(CultureInfo.InvariantCulture), t.Exclude),
                PolicyTargetKinds.Smart when long.TryParse(t.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var g) && smart.Contains(g) =>
                    new PolicyTarget(PolicyTargetKinds.Smart, g.ToString(CultureInfo.InvariantCulture), t.Exclude),
                PolicyTargetKinds.Device when Guid.TryParse(t.Id, out var d) && pcs.Contains(d) => new PolicyTarget(PolicyTargetKinds.Device, d.ToString(), t.Exclude),
                _ => null,
            };
            if (target is null) return (null, "One of the groups or PCs this policy is for doesn't exist any more. Reload and try again.");
            if (targets.Any(x => x.Kind == target.Kind && x.Id == target.Id)) return (null, "A group or PC is both included and excluded. Pick one.");
            targets.Add(target);
        }
        if (targets.Count > MaxPolicyTargets) return (null, $"A policy can be for up to {MaxPolicyTargets} groups and PCs.");
        if (targets.Any(t => t.Kind == PolicyTargetKinds.All)) targets = [new PolicyTarget(PolicyTargetKinds.All), .. targets.Where(t => t.Exclude)];
        return (new DevicePolicySave(name, description, settings, targets, custom), null);
    }

    public IReadOnlyList<DevicePolicy> ListDevicePolicies()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, name, description, priority, settings, targets, updated_at, updated_by, custom FROM device_policies ORDER BY priority, id";
        using var r = cmd.ExecuteReader();
        var list = new List<DevicePolicy>();
        while (r.Read())
        {
            var settings = JsonSerializer.Deserialize(r.GetString(4), DevicePolicyJson.Default.DictionaryStringString) ?? [];
            // Settings this server no longer knows, or values it no longer takes, are left out rather than sent.
            var known = settings.Where(kv => PolicySettings.Normalize(kv.Key, kv.Value) is not null)
                .ToDictionary(kv => kv.Key, kv => PolicySettings.Normalize(kv.Key, kv.Value)!, StringComparer.Ordinal);
            list.Add(new DevicePolicy(r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetInt32(3), known,
                JsonSerializer.Deserialize(r.GetString(5), DevicePolicyJson.Default.ListPolicyTarget) ?? [],
                DateTimeOffset.Parse(r.GetString(6), CultureInfo.InvariantCulture), r.GetString(7),
                r.IsDBNull(8) ? [] : (JsonSerializer.Deserialize(r.GetString(8), DevicePolicyJson.Default.ListPolicyCustomSetting) ?? []).Where(c => PolicyValueRules.IsValid(c.Value)).ToList()));
        }
        return list;
    }

    public DevicePolicy? GetDevicePolicy(long id) => ListDevicePolicies().FirstOrDefault(p => p.Id == id);

    /// <summary>Creates (id null, at the lowest priority) or changes a policy that's already normalized. Null when the name is taken.</summary>
    public long? SaveDevicePolicy(long? id, DevicePolicySave s, string actor)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        using (var taken = c.CreateCommand())
        {
            taken.Transaction = tx;
            taken.CommandText = "SELECT COUNT(*) FROM device_policies WHERE name = $n COLLATE NOCASE AND id <> $id";
            taken.Parameters.AddWithValue("$n", s.Name);
            taken.Parameters.AddWithValue("$id", id ?? -1);
            if (Convert.ToInt64(taken.ExecuteScalar(), CultureInfo.InvariantCulture) > 0) return null;
        }

        var settings = (s.Settings ?? []).Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value!, StringComparer.Ordinal);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = id is null
            ? """
              INSERT INTO device_policies (name, description, priority, settings, targets, created_at, updated_at, updated_by, custom)
              VALUES ($n, $d, (SELECT COALESCE(MAX(priority), 0) + 1 FROM device_policies), $s, $t, $at, $at, $by, $c)
              RETURNING id
              """
            : "UPDATE device_policies SET name = $n, description = $d, settings = $s, targets = $t, custom = $c, updated_at = $at, updated_by = $by WHERE id = $id RETURNING id";
        cmd.Parameters.AddWithValue("$n", s.Name);
        cmd.Parameters.AddWithValue("$d", (object?)s.Description ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$s", JsonSerializer.Serialize(settings, DevicePolicyJson.Default.DictionaryStringString));
        cmd.Parameters.AddWithValue("$t", JsonSerializer.Serialize(s.Targets ?? [], DevicePolicyJson.Default.ListPolicyTarget));
        cmd.Parameters.AddWithValue("$at", Time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$by", actor);
        cmd.Parameters.AddWithValue("$c", JsonSerializer.Serialize(s.Custom ?? [], DevicePolicyJson.Default.ListPolicyCustomSetting));
        cmd.Parameters.AddWithValue("$id", id ?? -1);
        var saved = cmd.ExecuteScalar();
        tx.Commit();
        return saved is null ? null : Convert.ToInt64(saved, CultureInfo.InvariantCulture);
    }

    public bool DeleteDevicePolicy(long id)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM device_policies WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        if (cmd.ExecuteNonQuery() == 0) return false;
        RenumberPolicies(c, null);
        return true;
    }

    /// <summary>Puts the policies in this order (first = highest priority). Policies not listed keep their order after these.</summary>
    public void OrderDevicePolicies(IReadOnlyList<long> first)
    {
        using var c = Db.Open();
        RenumberPolicies(c, first);
    }

    private void RenumberPolicies(Microsoft.Data.Sqlite.SqliteConnection c, IReadOnlyList<long>? first)
    {
        var current = ListDevicePolicies().Select(p => p.Id).ToList();
        var order = (first ?? []).Where(current.Contains).Distinct().Concat(current).Distinct().ToList();
        using var tx = c.BeginTransaction();
        for (var i = 0; i < order.Count; i++)
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE device_policies SET priority = $p WHERE id = $id";
            cmd.Parameters.AddWithValue("$p", i + 1);
            cmd.Parameters.AddWithValue("$id", order[i]);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    // ---------- One PC's own values ----------

    public IReadOnlyList<PolicyOverride> GetPolicyOverrides(Guid deviceId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT setting_id, value, set_at, set_by FROM device_policy_overrides WHERE device_id = $d ORDER BY setting_id";
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        using var r = cmd.ExecuteReader();
        var list = new List<PolicyOverride>();
        while (r.Read())
        {
            var value = r.IsDBNull(1) ? null : r.GetString(1);
            if (PolicySettings.Find(r.GetString(0)) is null || (value is not null && PolicySettings.Normalize(r.GetString(0), value) is null)) continue;
            list.Add(new PolicyOverride(r.GetString(0), value, DateTimeOffset.Parse(r.GetString(2), CultureInfo.InvariantCulture), r.GetString(3)));
        }
        return list;
    }

    /// <summary>How many settings each PC has its own value for (or leaves unmanaged).</summary>
    public IReadOnlyDictionary<Guid, int> ListPolicyOverrideCounts()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT device_id, COUNT(*) FROM device_policy_overrides GROUP BY device_id";
        using var r = cmd.ExecuteReader();
        var counts = new Dictionary<Guid, int>();
        while (r.Read())
            if (Guid.TryParse(r.GetString(0), out var id)) counts[id] = r.GetInt32(1);
        return counts;
    }

    /// <summary>Gives one PC its own value for a setting (already normalized), or (null) leaves the setting unmanaged there.</summary>
    public void SetPolicyOverride(Guid deviceId, string settingId, string? value, string actor)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO device_policy_overrides (device_id, setting_id, value, set_at, set_by) VALUES ($d, $s, $v, $at, $by)
            ON CONFLICT (device_id, setting_id) DO UPDATE SET value = excluded.value, set_at = excluded.set_at, set_by = excluded.set_by
            """;
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        cmd.Parameters.AddWithValue("$s", settingId);
        cmd.Parameters.AddWithValue("$v", (object?)value ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$at", Time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$by", actor);
        cmd.ExecuteNonQuery();
    }

    /// <summary>The PC goes back to what its policies say for this setting.</summary>
    public bool RemovePolicyOverride(Guid deviceId, string settingId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM device_policy_overrides WHERE device_id = $d AND setting_id = $s";
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        cmd.Parameters.AddWithValue("$s", settingId);
        return cmd.ExecuteNonQuery() > 0;
    }

    // ---------- What a PC gets ----------

    /// <summary>Whether a policy is for this PC: something includes it and nothing excludes it.</summary>
    public static bool PolicyReaches(DevicePolicy policy, Guid deviceId, long groupId, IReadOnlySet<long> smartGroups)
    {
        bool Matches(PolicyTarget t) => t.Kind switch
        {
            PolicyTargetKinds.All => true,
            PolicyTargetKinds.Group => t.Id == groupId.ToString(CultureInfo.InvariantCulture),
            PolicyTargetKinds.Smart => long.TryParse(t.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var s) && smartGroups.Contains(s),
            PolicyTargetKinds.Device => Guid.TryParse(t.Id, out var d) && d == deviceId,
            _ => false,
        };
        return policy.Targets.Any(t => !t.Exclude && Matches(t)) && !policy.Targets.Any(t => t.Exclude && Matches(t));
    }

    /// <summary>
    /// The settings one PC gets, setting by setting: from the highest-priority policy that sets it, then the PC's
    /// own values over those. And the payload the agent puts on the PC.
    /// </summary>
    public (IReadOnlyList<EffectiveSetting> Settings, DevicePolicyPayload Payload) ResolveDevicePolicy(Guid deviceId, IReadOnlyList<DevicePolicy>? policies = null)
    {
        var (groupId, _, groupPolicy) = GetDeviceGroup(deviceId);
        var smart = SmartGroupsOf(deviceId);
        var chosen = new Dictionary<string, EffectiveSetting>(StringComparer.Ordinal);
        var custom = new Dictionary<string, (PolicyCustomSetting Setting, DevicePolicy Policy)>(StringComparer.Ordinal);
        foreach (var policy in (policies ?? ListDevicePolicies()).OrderBy(p => p.Priority).ThenBy(p => p.Id).Where(p => PolicyReaches(p, deviceId, groupId, smart)))
        {
            foreach (var (id, value) in policy.Settings)
                chosen.TryAdd(id, new EffectiveSetting(id, value, policy.Id, policy.Name, false));
            foreach (var c in policy.Custom ?? [])
                custom.TryAdd(c.SettingId, (c, policy));
        }
        foreach (var o in GetPolicyOverrides(deviceId))
        {
            if (o.Value is null) chosen.Remove(o.SettingId);
            else chosen[o.SettingId] = new EffectiveSetting(o.SettingId, o.Value, null, null, true);
        }

        var settings = new List<EffectiveSetting>();
        var payload = new List<PolicySettingPayload>();
        foreach (var def in PolicySettings.All.Where(d => chosen.ContainsKey(d.Id)))   // catalog order
        {
            var e = chosen[def.Id];
            if (groupPolicy.WindowsManaged && PolicySettings.ConflictWithUpdateControl.Contains(def.Id))
            {
                settings.Add(e with { Skipped = "DeviceHaven installs Windows updates on this PC (Windows Update control), so Windows' own automatic updates stay off." });
                continue;
            }
            settings.Add(e);
            payload.Add(new PolicySettingPayload(def.Id, def.Title, def.Values(e.Value).Where(PolicyValueRules.IsValid).ToList()));
        }
        // Your own registry values, after the catalog's: one a catalog setting already writes is left to that setting.
        var writers = payload.SelectMany(x => x.Values.Select(v => (v.Id, x.Title))).GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First().Title, StringComparer.Ordinal);
        foreach (var (id, (c, policy)) in custom)
        {
            var e = new EffectiveSetting(id, c.Data, policy.Id, policy.Name, false);
            if (writers.TryGetValue(c.Value.Id, out var by))
            {
                settings.Add(e with { Skipped = $"The setting \"{by}\" writes this value on this PC." });
                continue;
            }
            settings.Add(e);
            payload.Add(new PolicySettingPayload(id, c.Title, [c.Value]));
        }
        return (settings, new DevicePolicyPayload(PolicyHash(payload), payload));
    }

    /// <summary>
    /// The group's (older) settings for a PC whose agent takes device policies: without any value a device
    /// policy sets there. PCs with older agents keep the group's settings as they are.
    /// </summary>
    public PolicyPayload GroupSettingsFor(Guid deviceId, UpdatePolicy effective, bool takesDevicePolicies,
        Func<WifiNetwork, string?>? openWifi = null, IReadOnlyList<DevicePolicy>? policies = null)
    {
        var payload = Imaging.PolicyCatalog.Resolve(effective, openWifi);
        if (!takesDevicePolicies) return payload;
        var taken = ResolveDevicePolicy(deviceId, policies).Payload.Settings.SelectMany(s => s.Values).Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
        return Imaging.PolicyCatalog.Without(payload, taken);
    }

    /// <summary>A fingerprint of exactly what the PC should have.</summary>
    public static string PolicyHash(IEnumerable<PolicySettingPayload> settings)
    {
        var text = new StringBuilder();
        foreach (var s in settings)
        {
            text.Append(s.Id).Append('\n');
            foreach (var v in s.Values) text.Append(v.Id).Append('|').Append(v.Type).Append('|').Append(v.Data).Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..32];
    }

    // ---------- What the PC said ----------

    /// <summary>Keeps what the PC holds, and its report when it sent one (a PC sends its report once, when something changed).</summary>
    public void SaveDevicePolicyState(Guid deviceId, string heldHash, DevicePolicyReport? report)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = report is null
            ? """
              INSERT INTO device_policy_state (device_id, held_hash, report, at) VALUES ($d, $h, NULL, $at)
              ON CONFLICT (device_id) DO UPDATE SET held_hash = excluded.held_hash, at = excluded.at
              """
            : """
              INSERT INTO device_policy_state (device_id, held_hash, report, at) VALUES ($d, $h, $r, $at)
              ON CONFLICT (device_id) DO UPDATE SET held_hash = excluded.held_hash, report = excluded.report, at = excluded.at
              """;
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        cmd.Parameters.AddWithValue("$h", heldHash.Length > 64 ? heldHash[..64] : heldHash);
        cmd.Parameters.AddWithValue("$r", report is null ? DBNull.Value : JsonSerializer.Serialize(Trim(report), DevicePolicyJson.Default.DevicePolicyReport));
        cmd.Parameters.AddWithValue("$at", Time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        cmd.ExecuteNonQuery();

        // Settings someone or something changed on the PC, which the agent put back: kept for 90 days.
        foreach (var corrected in report?.Results.Where(x => x.State == PolicyStates.Corrected).Take(PolicyValueRules.MaxSettings) ?? [])
        {
            using var add = c.CreateCommand();
            add.CommandText = "INSERT INTO device_policy_corrections (device_id, setting_id, at) VALUES ($d, $s, $at)";
            add.Parameters.AddWithValue("$d", deviceId.ToString());
            add.Parameters.AddWithValue("$s", corrected.Id.Length > 64 ? corrected.Id[..64] : corrected.Id);
            add.Parameters.AddWithValue("$at", Time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
            add.ExecuteNonQuery();
        }
        if (report is not null)
        {
            using var old = c.CreateCommand();
            old.CommandText = "DELETE FROM device_policy_corrections WHERE at < $before";
            old.Parameters.AddWithValue("$before", Time.GetUtcNow().AddDays(-90).ToString("O", CultureInfo.InvariantCulture));
            old.ExecuteNonQuery();
        }
    }

    /// <summary>Settings put back on PCs in the last <paramref name="days"/> days, newest first.</summary>
    public IReadOnlyList<(Guid DeviceId, string SettingId, DateTimeOffset At)> ListPolicyCorrections(int days = 30, Guid? deviceId = null)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT device_id, setting_id, at FROM device_policy_corrections WHERE at >= $since {(deviceId is null ? "" : "AND device_id = $d")} ORDER BY at DESC LIMIT 500";
        cmd.Parameters.AddWithValue("$since", Time.GetUtcNow().AddDays(-days).ToString("O", CultureInfo.InvariantCulture));
        if (deviceId is { } d) cmd.Parameters.AddWithValue("$d", d.ToString());
        using var r = cmd.ExecuteReader();
        var list = new List<(Guid, string, DateTimeOffset)>();
        while (r.Read()) list.Add((Guid.Parse(r.GetString(0)), r.GetString(1), DateTimeOffset.Parse(r.GetString(2), CultureInfo.InvariantCulture)));
        return list.Where(x => InScope(x.Item1)).ToList();
    }

    private static DevicePolicyReport Trim(DevicePolicyReport r) => r with
    {
        Hash = r.Hash.Length > 64 ? r.Hash[..64] : r.Hash,
        Results = r.Results.Take(PolicyValueRules.MaxSettings)
            .Select(x => new PolicySettingResult(x.Id.Length > 64 ? x.Id[..64] : x.Id, x.State switch
            {
                PolicyStates.Applied or PolicyStates.Corrected or PolicyStates.Failed => x.State,
                _ => PolicyStates.Failed,
            }, x.Detail is { Length: > 500 } d ? d[..500] : x.Detail)).ToList(),
    };

    public IReadOnlyDictionary<Guid, DevicePolicyState> ListDevicePolicyStates()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT device_id, held_hash, report, at FROM device_policy_state";
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<Guid, DevicePolicyState>();
        while (r.Read())
            map[Guid.Parse(r.GetString(0))] = new DevicePolicyState(r.GetString(1),
                r.IsDBNull(2) ? null : JsonSerializer.Deserialize(r.GetString(2), DevicePolicyJson.Default.DevicePolicyReport),
                DateTimeOffset.Parse(r.GetString(3), CultureInfo.InvariantCulture));
        return map;
    }

    public DevicePolicyState? GetDevicePolicyState(Guid deviceId) => ListDevicePolicyStates().GetValueOrDefault(deviceId);
}
