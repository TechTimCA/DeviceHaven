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

/// <summary>
/// A filter on who gets a GPO, among the PCs its links reach: a group (and the groups inside it), a smart group or one PC.
/// Included ones ("Applies to"): only PCs matching one of them get it; none means every PC the links reach.
/// Exclude: never these PCs, whatever else says. (Kind "all" is how older saves said "every PC".)
/// </summary>
public sealed record PolicyTarget(string Kind, string? Id = null, bool Exclude = false);

public static class PolicyLinkKinds
{
    public const string Root = "root";     // every PC: the top of the tree
    public const string Group = "group";
    public const string Smart = "smart";
}

/// <summary>
/// A GPO linked to the top of the tree (every PC), a group (its PCs and the groups inside it) or a smart group.
/// Order: the link order among the GPOs linked to the same place (1 wins). Enforced: wins over everything not
/// enforced and goes through groups that block inheritance. Enabled false: the link is kept but does nothing.
/// </summary>
public sealed record PolicyLink(string Kind, string? Id = null, bool Enforced = false, bool Enabled = true, int Order = 0)
{
    public string Key => $"{Kind}:{Id ?? ""}";
}

/// <summary>A GPO's status, as in Group Policy Management: its user or computer half (or all of it) can be switched off.</summary>
public static class GpoStatus
{
    public const string Enabled = "enabled";
    public const string ComputerDisabled = "computer-disabled";
    public const string UserDisabled = "user-disabled";
    public const string Disabled = "disabled";
    public static readonly string[] All = [Enabled, UserDisabled, ComputerDisabled, Disabled];
}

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
    IReadOnlyList<PolicyTarget> Targets, DateTimeOffset UpdatedAt, string UpdatedBy, IReadOnlyList<PolicyCustomSetting>? Custom = null,
    IReadOnlyList<PolicyLink>? Links = null, string Status = GpoStatus.Enabled, IReadOnlyDictionary<string, string>? Comments = null)
{
    public IReadOnlyList<PolicyLink> Linked => Links ?? [];
    public IReadOnlyDictionary<string, string> Notes => Comments ?? new Dictionary<string, string>();
}

/// <summary>
/// A GPO to save. Links null: an older save, where Targets says who it's for ("all", groups, smart groups and PCs);
/// it's then linked to the top of the tree with those as its Applies to, which reaches exactly the same PCs.
/// Comments: a note on a setting (by setting id), as in the Group Policy editor. Reason goes in the GPO's
/// History; Apply "next" leaves PCs to pick the change up at their next check-in instead of now.
/// </summary>
public sealed record DevicePolicySave(string? Name, string? Description, Dictionary<string, string?>? Settings, List<PolicyTarget>? Targets,
    List<PolicyCustomSetting>? Custom = null, List<PolicyLink>? Links = null, string? Status = null,
    Dictionary<string, string?>? Comments = null, string? Reason = null, string? Apply = null);

/// <summary>A GPO as it was after one change: who, when, why, what changed, and everything in it (to restore it).</summary>
public sealed record PolicyVersion(long PolicyId, int Version, DateTimeOffset At, string Actor, string? Reason, IReadOnlyList<string> Changes, DevicePolicySave Snapshot);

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
[JsonSerializable(typeof(DevicePolicySave))]
[JsonSerializable(typeof(List<string>))]
internal sealed partial class DevicePolicyJson : JsonSerializerContext;

/// <summary>A GPO a PC gets, the link it comes through, and where that link is ("Finance", "Every PC").</summary>
public sealed record RankedPolicy(DevicePolicy Policy, PolicyLink Link, string Where);

/// <summary>A Refresh policy now for one PC: asked when and by whom, when the PC picked it up and when it reported back (null: not yet).</summary>
public sealed record PolicyRefresh(DateTimeOffset RequestedAt, string RequestedBy, DateTimeOffset? SentAt, DateTimeOffset? DoneAt);

public sealed partial class Store
{
    public const int MaxPolicyTargets = 50;
    public const int MaxPolicyNameLength = 64;
    public const int MaxPolicyDescriptionLength = 500;
    public const int MaxPolicyCustomSettings = 100;
    public const int MaxPolicyCommentLength = 1000;
    public const int MaxPolicyReasonLength = 500;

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
        var status = string.IsNullOrEmpty(s.Status) ? GpoStatus.Enabled : s.Status;
        if (!GpoStatus.All.Contains(status)) return (null, "GPO status must be enabled, user-disabled, computer-disabled or disabled.");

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

        List<PolicyLink> links;
        if (s.Links is null)
        {
            // An older save: linked to every PC, applying only to what it included (nothing included: no link, so no PCs).
            links = targets.Any(t => !t.Exclude) ? [new PolicyLink(PolicyLinkKinds.Root)] : [];
            if (targets.Any(t => t.Kind == PolicyTargetKinds.All)) targets = [.. targets.Where(t => t.Exclude)];
        }
        else
        {
            targets = [.. targets.Where(t => t.Kind != PolicyTargetKinds.All)];   // "Applies to" every PC is the same as none
            links = [];
            foreach (var l in s.Links)
            {
                var link = l.Kind switch
                {
                    PolicyLinkKinds.Root => new PolicyLink(PolicyLinkKinds.Root, null, l.Enforced, l.Enabled),
                    PolicyLinkKinds.Group when long.TryParse(l.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var g) && groups.Contains(g) =>
                        new PolicyLink(PolicyLinkKinds.Group, g.ToString(CultureInfo.InvariantCulture), l.Enforced, l.Enabled),
                    PolicyLinkKinds.Smart when long.TryParse(l.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var g) && smart.Contains(g) =>
                        new PolicyLink(PolicyLinkKinds.Smart, g.ToString(CultureInfo.InvariantCulture), l.Enforced, l.Enabled),
                    _ => null,
                };
                if (link is null) return (null, "One of the groups this GPO is linked to doesn't exist any more. Reload and try again.");
                if (links.Any(x => x.Key == link.Key)) return (null, "The GPO is linked to the same group twice.");
                links.Add(link);
            }
            if (links.Count > MaxPolicyTargets) return (null, $"A GPO can be linked to up to {MaxPolicyTargets} groups.");
        }
        // Comments only on settings the GPO has.
        var ids = settings.Keys.Concat(custom.Select(c => c.SettingId)).ToHashSet(StringComparer.Ordinal);
        var comments = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (id, text) in s.Comments ?? [])
        {
            if (string.IsNullOrWhiteSpace(text) || !ids.Contains(id)) continue;
            if (text.Trim().Length > MaxPolicyCommentLength) return (null, $"A comment can be up to {MaxPolicyCommentLength} characters.");
            comments[id] = text.Trim();
        }
        var reason = string.IsNullOrWhiteSpace(s.Reason) ? null : s.Reason.Trim();
        if (reason is { Length: > MaxPolicyReasonLength }) return (null, $"The reason can be up to {MaxPolicyReasonLength} characters.");
        var apply = s.Apply is null or "now" ? "now" : s.Apply == "next" ? "next" : null;
        if (apply is null) return (null, "Apply must be now or next.");
        return (new DevicePolicySave(name, description, settings, targets, custom, links, status, comments, reason, apply), null);
    }

    public IReadOnlyList<DevicePolicy> ListDevicePolicies()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, name, description, priority, settings, targets, updated_at, updated_by, custom, status, comments FROM device_policies ORDER BY priority, id";
        var links = ListPolicyLinks(c);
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
                r.IsDBNull(8) ? [] : (JsonSerializer.Deserialize(r.GetString(8), DevicePolicyJson.Default.ListPolicyCustomSetting) ?? []).Where(c => PolicyValueRules.IsValid(c.Value)).ToList(),
                links.GetValueOrDefault(r.GetInt64(0)) ?? [],
                r.IsDBNull(9) || !GpoStatus.All.Contains(r.GetString(9)) ? GpoStatus.Enabled : r.GetString(9),
                r.IsDBNull(10) ? null : JsonSerializer.Deserialize(r.GetString(10), DevicePolicyJson.Default.DictionaryStringString)));
        }
        return list;
    }

    private static Dictionary<long, List<PolicyLink>> ListPolicyLinks(Microsoft.Data.Sqlite.SqliteConnection c)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT policy_id, kind, target, enforced, enabled, link_order FROM policy_links ORDER BY policy_id, kind = 'root' DESC, kind, target";
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<long, List<PolicyLink>>();
        while (r.Read())
        {
            var link = new PolicyLink(r.GetString(1), r.GetString(2).Length == 0 ? null : r.GetString(2), r.GetInt64(3) != 0, r.GetInt64(4) != 0, r.GetInt32(5));
            if (!map.TryGetValue(r.GetInt64(0), out var list)) map[r.GetInt64(0)] = list = [];
            list.Add(link);
        }
        return map;
    }

    /// <summary>
    /// Saves a GPO's links: links it already had keep their place in their group's link order; new ones go last there.
    /// </summary>
    private static void SavePolicyLinks(Microsoft.Data.Sqlite.SqliteConnection c, Microsoft.Data.Sqlite.SqliteTransaction tx, long policyId, IReadOnlyList<PolicyLink> links)
    {
        using (var drop = c.CreateCommand())
        {
            drop.Transaction = tx;
            var keep = links.Select((l, i) => (l, i)).ToList();
            drop.CommandText = "DELETE FROM policy_links WHERE policy_id = $p" + (keep.Count == 0 ? "" :
                " AND (kind || ':' || target) NOT IN (" + string.Join(", ", keep.Select(x => $"$k{x.i}")) + ")");
            drop.Parameters.AddWithValue("$p", policyId);
            foreach (var (l, i) in keep) drop.Parameters.AddWithValue($"$k{i}", $"{l.Kind}:{l.Id ?? ""}");
            drop.ExecuteNonQuery();
        }
        foreach (var l in links)
        {
            using var up = c.CreateCommand();
            up.Transaction = tx;
            up.CommandText = """
                INSERT INTO policy_links (policy_id, kind, target, enforced, enabled, link_order)
                VALUES ($p, $k, $t, $e, $on, (SELECT COALESCE(MAX(link_order), 0) + 1 FROM policy_links WHERE kind = $k AND target = $t))
                ON CONFLICT (policy_id, kind, target) DO UPDATE SET enforced = excluded.enforced, enabled = excluded.enabled
                """;
            up.Parameters.AddWithValue("$p", policyId);
            up.Parameters.AddWithValue("$k", l.Kind);
            up.Parameters.AddWithValue("$t", l.Id ?? "");
            up.Parameters.AddWithValue("$e", l.Enforced ? 1 : 0);
            up.Parameters.AddWithValue("$on", l.Enabled ? 1 : 0);
            up.ExecuteNonQuery();
        }
        RenumberLinks(c, tx);
    }

    /// <summary>Link orders 1, 2, 3 in each place, keeping their order.</summary>
    private static void RenumberLinks(Microsoft.Data.Sqlite.SqliteConnection c, Microsoft.Data.Sqlite.SqliteTransaction? tx)
    {
        var rows = new List<(long Policy, string Kind, string Target)>();
        using (var read = c.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT policy_id, kind, target FROM policy_links ORDER BY kind, target, link_order, policy_id";
            using var r = read.ExecuteReader();
            while (r.Read()) rows.Add((r.GetInt64(0), r.GetString(1), r.GetString(2)));
        }
        foreach (var place in rows.GroupBy(x => (x.Kind, x.Target)))
        {
            var n = 0;
            foreach (var row in place)
            {
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE policy_links SET link_order = $o WHERE policy_id = $p AND kind = $k AND target = $t";
                cmd.Parameters.AddWithValue("$o", ++n);
                cmd.Parameters.AddWithValue("$p", row.Policy);
                cmd.Parameters.AddWithValue("$k", row.Kind);
                cmd.Parameters.AddWithValue("$t", row.Target);
                cmd.ExecuteNonQuery();
            }
        }
    }

    /// <summary>Puts the GPOs linked to one place in this order (first = link order 1). Ones not listed keep their order after these.</summary>
    public bool OrderPolicyLinks(string kind, string? target, IReadOnlyList<long> first)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        var current = new List<long>();
        using (var read = c.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT policy_id FROM policy_links WHERE kind = $k AND target = $t ORDER BY link_order, policy_id";
            read.Parameters.AddWithValue("$k", kind);
            read.Parameters.AddWithValue("$t", target ?? "");
            using var r = read.ExecuteReader();
            while (r.Read()) current.Add(r.GetInt64(0));
        }
        if (current.Count == 0) return false;
        var order = first.Where(current.Contains).Distinct().Concat(current).Distinct().ToList();
        for (var i = 0; i < order.Count; i++)
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE policy_links SET link_order = $o WHERE kind = $k AND target = $t AND policy_id = $p";
            cmd.Parameters.AddWithValue("$o", i + 1);
            cmd.Parameters.AddWithValue("$k", kind);
            cmd.Parameters.AddWithValue("$t", target ?? "");
            cmd.Parameters.AddWithValue("$p", order[i]);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return true;
    }

    /// <summary>Links a GPO to a place, or changes the link's Enforced and Enabled. False when the GPO doesn't exist.</summary>
    public bool SetPolicyLink(long policyId, PolicyLink link)
    {
        if (GetDevicePolicy(policyId) is not { } p) return false;
        var links = p.Linked.Where(l => l.Key != link.Key).Append(link).ToList();
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        SavePolicyLinks(c, tx, policyId, links);
        tx.Commit();
        if (!link.Enabled) DropLinkFromRollout(policyId, link.Key);
        return true;
    }

    public bool RemovePolicyLink(long policyId, string kind, string? target)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM policy_links WHERE policy_id = $p AND kind = $k AND target = $t";
        cmd.Parameters.AddWithValue("$p", policyId);
        cmd.Parameters.AddWithValue("$k", kind);
        cmd.Parameters.AddWithValue("$t", target ?? "");
        if (cmd.ExecuteNonQuery() == 0) return false;
        RenumberLinks(c, null);
        DropLinkFromRollout(policyId, new PolicyLink(kind, target).Key);
        return true;
    }

    public DevicePolicy? GetDevicePolicy(long id) => ListDevicePolicies().FirstOrDefault(p => p.Id == id);

    /// <summary>Everything in a GPO, as a save: what History keeps, and what restoring a version saves again.</summary>
    public static DevicePolicySave SaveOf(DevicePolicy p) => new(p.Name, p.Description,
        p.Settings.ToDictionary(kv => kv.Key, kv => (string?)kv.Value, StringComparer.Ordinal), [.. p.Targets], [.. p.Custom ?? []],
        [.. p.Linked.Select(l => l with { Order = 0 })], p.Status, p.Notes.ToDictionary(kv => kv.Key, kv => (string?)kv.Value, StringComparer.Ordinal));

    /// <summary>
    /// Keeps a GPO as it is now in its History, with who changed it, why and what changed. The first time (a GPO
    /// from before History), it first keeps how it was before this change, so that can be restored too.
    /// </summary>
    public void AddPolicyVersion(long policyId, string actor, string? reason, IReadOnlyList<string> changes, DevicePolicy? before = null)
    {
        if (GetDevicePolicy(policyId) is not { } now) return;
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        int last;
        using (var max = c.CreateCommand())
        {
            max.Transaction = tx;
            max.CommandText = "SELECT COALESCE(MAX(version), 0) FROM policy_versions WHERE policy_id = $p";
            max.Parameters.AddWithValue("$p", policyId);
            last = Convert.ToInt32(max.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        void Insert(int version, DateTimeOffset at, string by, string? why, IReadOnlyList<string> lines, DevicePolicy p)
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO policy_versions (policy_id, version, at, actor, reason, changes, snapshot) VALUES ($p, $v, $at, $by, $r, $c, $s)";
            cmd.Parameters.AddWithValue("$p", policyId);
            cmd.Parameters.AddWithValue("$v", version);
            cmd.Parameters.AddWithValue("$at", at.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$by", by);
            cmd.Parameters.AddWithValue("$r", (object?)why ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$c", JsonSerializer.Serialize(lines.ToList(), DevicePolicyJson.Default.ListString));
            cmd.Parameters.AddWithValue("$s", JsonSerializer.Serialize(SaveOf(p), DevicePolicyJson.Default.DevicePolicySave));
            cmd.ExecuteNonQuery();
        }
        if (last == 0 && before is not null)
            Insert(++last, before.UpdatedAt, before.UpdatedBy, null, ["How it was before History was kept"], before);
        Insert(last + 1, Time.GetUtcNow(), actor, reason, changes, now);
        tx.Commit();
    }

    /// <summary>A GPO's History, newest first.</summary>
    public IReadOnlyList<PolicyVersion> ListPolicyVersions(long policyId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT version, at, actor, reason, changes, snapshot FROM policy_versions WHERE policy_id = $p ORDER BY version DESC";
        cmd.Parameters.AddWithValue("$p", policyId);
        using var r = cmd.ExecuteReader();
        var list = new List<PolicyVersion>();
        while (r.Read())
            list.Add(new PolicyVersion(policyId, r.GetInt32(0), DateTimeOffset.Parse(r.GetString(1), CultureInfo.InvariantCulture), r.GetString(2),
                r.IsDBNull(3) ? null : r.GetString(3), JsonSerializer.Deserialize(r.GetString(4), DevicePolicyJson.Default.ListString) ?? [],
                JsonSerializer.Deserialize(r.GetString(5), DevicePolicyJson.Default.DevicePolicySave)!));
        return list;
    }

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
              INSERT INTO device_policies (name, description, priority, settings, targets, created_at, updated_at, updated_by, custom, status, comments)
              VALUES ($n, $d, (SELECT COALESCE(MAX(priority), 0) + 1 FROM device_policies), $s, $t, $at, $at, $by, $c, $st, $cm)
              RETURNING id
              """
            : "UPDATE device_policies SET name = $n, description = $d, settings = $s, targets = $t, custom = $c, status = $st, comments = $cm, updated_at = $at, updated_by = $by WHERE id = $id RETURNING id";
        cmd.Parameters.AddWithValue("$n", s.Name);
        cmd.Parameters.AddWithValue("$d", (object?)s.Description ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$s", JsonSerializer.Serialize(settings, DevicePolicyJson.Default.DictionaryStringString));
        cmd.Parameters.AddWithValue("$t", JsonSerializer.Serialize(s.Targets ?? [], DevicePolicyJson.Default.ListPolicyTarget));
        cmd.Parameters.AddWithValue("$at", Time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$by", actor);
        cmd.Parameters.AddWithValue("$c", JsonSerializer.Serialize(s.Custom ?? [], DevicePolicyJson.Default.ListPolicyCustomSetting));
        cmd.Parameters.AddWithValue("$st", s.Status ?? GpoStatus.Enabled);
        var comments = (s.Comments ?? []).Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value!, StringComparer.Ordinal);
        cmd.Parameters.AddWithValue("$cm", JsonSerializer.Serialize(comments, DevicePolicyJson.Default.DictionaryStringString));
        cmd.Parameters.AddWithValue("$id", id ?? -1);
        var saved = cmd.ExecuteScalar();
        if (saved is not null) SavePolicyLinks(c, tx, Convert.ToInt64(saved, CultureInfo.InvariantCulture), s.Links ?? []);
        tx.Commit();
        return saved is null ? null : Convert.ToInt64(saved, CultureInfo.InvariantCulture);
    }

    public bool DeleteDevicePolicy(long id)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM policy_links WHERE policy_id = $id; DELETE FROM policy_versions WHERE policy_id = $id; DELETE FROM device_policies WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        if (cmd.ExecuteNonQuery() == 0) return false;
        if (LiveRollout(RolloutKinds.Policy, id.ToString(CultureInfo.InvariantCulture)) is { } live) EndRollout(live.Id, RolloutStates.Replaced, "The GPO was deleted.");
        RenumberPolicies(c, null);
        return true;
    }

    /// <summary>
    /// Puts the policies in this order (first = highest priority), and the link order everywhere they're linked
    /// together the same way. Policies not listed keep their order after these.
    /// </summary>
    public void OrderDevicePolicies(IReadOnlyList<long> first)
    {
        using (var c = Db.Open()) RenumberPolicies(c, first);
        var order = ListDevicePolicies().Select(p => p.Id).ToList();
        foreach (var place in ListDevicePolicies().SelectMany(p => p.Linked).Select(l => (l.Kind, l.Id)).Distinct())
            OrderPolicyLinks(place.Kind, place.Id, order);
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

    /// <summary>
    /// Whether a PC passes a GPO's filters: it matches one of its Applies to (or there are none) and none of its
    /// exclusions. A group matches the PCs in it and in the groups inside it. (Links decide the rest: see PoliciesFor.)
    /// </summary>
    public static bool PolicyFiltersPass(DevicePolicy policy, Guid deviceId, IReadOnlyList<long> groupPath, IReadOnlySet<long> smartGroups)
    {
        bool Matches(PolicyTarget t) => t.Kind switch
        {
            PolicyTargetKinds.All => true,
            PolicyTargetKinds.Group => long.TryParse(t.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var g) && groupPath.Contains(g),
            PolicyTargetKinds.Smart => long.TryParse(t.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var s) && smartGroups.Contains(s),
            PolicyTargetKinds.Device => Guid.TryParse(t.Id, out var d) && d == deviceId,
            _ => false,
        };
        var include = policy.Targets.Where(t => !t.Exclude).ToList();
        return (include.Count == 0 || include.Any(Matches)) && !policy.Targets.Any(t => t.Exclude && Matches(t));
    }

    /// <summary>Whether a GPO reaches a PC at all.</summary>
    public bool PolicyReaches(DevicePolicy policy, Guid deviceId, long groupId, IReadOnlySet<long> smartGroups, GroupTree? tree = null) =>
        PoliciesFor(deviceId, groupId, smartGroups, [policy], tree).Count > 0;

    /// <summary>
    /// The GPOs a PC gets, winner first, each with the link it comes through, as Group Policy orders them:
    /// enforced links first (the top of the tree first), then the PC's own group, the groups it sits in (nearest
    /// first), its smart groups (in the list's order), and last the GPOs linked to every PC. In one place, link
    /// order 1 wins. A group that blocks inheritance stops the GPOs linked above it, except enforced ones.
    /// Disabled links and GPOs, and GPOs whose filters leave the PC out, aren't there.
    /// </summary>
    public IReadOnlyList<RankedPolicy> PoliciesFor(Guid deviceId, long groupId, IReadOnlySet<long> smartGroups, IReadOnlyList<DevicePolicy> policies, GroupTree? tree = null)
    {
        tree ??= GroupTree();
        var path = tree.PathTo(groupId);
        return RankLinks(path, smartGroups, policies, tree).Where(x => PolicyFiltersPass(x.Policy, deviceId, path, smartGroups)).ToList();
    }

    /// <summary>
    /// The GPOs a PC doesn't get, each with why, as gpresult lists them under "denied": not linked where the PC is,
    /// the link switched off, the GPO's status, blocked by Block inheritance, not in its Applies to, or Excluded.
    /// </summary>
    public IReadOnlyList<(DevicePolicy Policy, string Reason)> DeniedPolicies(Guid deviceId, long groupId, IReadOnlySet<long> smartGroups,
        IReadOnlyList<DevicePolicy> policies, GroupTree? tree = null)
    {
        tree ??= GroupTree();
        var path = tree.PathTo(groupId);
        var got = PoliciesFor(deviceId, groupId, smartGroups, policies, tree).Select(r => r.Policy.Id).ToHashSet();
        long Id(string? s) => long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
        bool Here(PolicyLink l) => l.Kind switch
        {
            PolicyLinkKinds.Root => true,
            PolicyLinkKinds.Group => path.Contains(Id(l.Id)),
            PolicyLinkKinds.Smart => smartGroups.Contains(Id(l.Id)),
            _ => false,
        };
        string Place(PolicyLink l) => l.Kind switch
        {
            PolicyLinkKinds.Root => "Every PC",
            PolicyLinkKinds.Group => tree.Get(Id(l.Id))?.Name ?? "(deleted group)",
            _ => tree.SmartName(Id(l.Id)),
        };
        string Target(PolicyTarget t) => t.Kind switch
        {
            PolicyTargetKinds.Device => "this PC",
            PolicyTargetKinds.Group => $"the group {tree.Get(Id(t.Id))?.Name ?? "(deleted group)"}",
            PolicyTargetKinds.Smart => $"the smart group {tree.SmartName(Id(t.Id))}",
            _ => "every PC",
        };
        bool Matches(PolicyTarget t) => PolicyFiltersPass(new DevicePolicy(0, "", null, 0, new Dictionary<string, string>(), [t with { Exclude = false }], default, ""),
            deviceId, path, smartGroups);
        var denied = new List<(DevicePolicy, string)>();
        foreach (var p in policies.Where(p => !got.Contains(p.Id)).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
        {
            var here = p.Linked.Where(Here).ToList();
            string reason;
            if (p.Linked.Count == 0) reason = "Not linked anywhere.";
            else if (here.Count == 0) reason = $"Not linked where this PC is (it's linked to {string.Join(", ", p.Linked.Select(Place).Distinct())}).";
            else if (here.All(l => !l.Enabled)) reason = $"The link at {string.Join(", ", here.Select(Place))} is switched off.";
            else if (p.Status == GpoStatus.Disabled) reason = "Its GPO status is All settings disabled.";
            else if (RankLinks(path, smartGroups, [p], tree).Count == 0)
            {
                var blocker = path.Select(tree.Get).LastOrDefault(g => g is { BlockInheritance: true });
                reason = $"Blocked: {blocker?.Name ?? "a group above it"} blocks inheritance, and the link isn't Enforced.";
            }
            else if (p.Targets.FirstOrDefault(t => t.Exclude && Matches(t)) is { } ex) reason = $"Excluded: {Target(ex)} is excluded.";
            else reason = $"Filtered out: it applies only to {string.Join(", ", p.Targets.Where(t => !t.Exclude).Select(Target))}.";
            denied.Add((p, reason));
        }
        return denied;
    }

    // ---------- Refresh policy now ----------

    /// <summary>Asks these PCs to apply their GPOs again at their next check-in, and check every setting (like gpupdate /force).</summary>
    public void RequestPolicyRefresh(IEnumerable<Guid> deviceIds, string actor)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        foreach (var id in deviceIds)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                INSERT INTO policy_refresh (device_id, requested_at, requested_by, sent_at) VALUES ($d, $at, $by, NULL)
                ON CONFLICT (device_id) DO UPDATE SET requested_at = excluded.requested_at, requested_by = excluded.requested_by, sent_at = NULL, done_at = NULL
                """;
            cmd.Parameters.AddWithValue("$d", id.ToString());
            cmd.Parameters.AddWithValue("$at", Time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$by", actor);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>At a check-in: whether a refresh is waiting for this PC (then it's marked sent).</summary>
    public bool TakePolicyRefresh(Guid deviceId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE policy_refresh SET sent_at = $at WHERE device_id = $d AND sent_at IS NULL";
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        cmd.Parameters.AddWithValue("$at", Time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>A PC's report arrived: a refresh it picked up at an earlier check-in is done.</summary>
    public void CompletePolicyRefresh(Guid deviceId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE policy_refresh SET done_at = $at WHERE device_id = $d AND sent_at IS NOT NULL AND done_at IS NULL";
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        cmd.Parameters.AddWithValue("$at", Time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        cmd.ExecuteNonQuery();
    }

    /// <summary>The last refresh asked for a PC: when, by whom, when the PC picked it up, and when it reported back.</summary>
    public PolicyRefresh? GetPolicyRefresh(Guid deviceId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT requested_at, requested_by, sent_at, done_at FROM policy_refresh WHERE device_id = $d";
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new PolicyRefresh(DateTimeOffset.Parse(r.GetString(0), CultureInfo.InvariantCulture), r.GetString(1),
            r.IsDBNull(2) ? null : DateTimeOffset.Parse(r.GetString(2), CultureInfo.InvariantCulture),
            r.IsDBNull(3) ? null : DateTimeOffset.Parse(r.GetString(3), CultureInfo.InvariantCulture));
    }

    /// <summary>The GPOs linked along a group path and to these smart groups, winner first, before filters.</summary>
    public static IReadOnlyList<RankedPolicy> RankLinks(IReadOnlyList<long> path, IReadOnlySet<long> smartGroups, IReadOnlyList<DevicePolicy> policies, GroupTree tree)
    {
        var blockedAbove = -1;   // links at path index < this (and the top) are blocked, unless enforced
        for (var i = 0; i < path.Count; i++)
            if (tree.Get(path[i]) is { BlockInheritance: true }) blockedAbove = i;
        var smartOrder = tree.SmartOrder;
        var pathList = path as List<long> ?? path.ToList();
        var found = new List<(RankedPolicy Item, int Band, int Place, int Order)>();
        foreach (var p in policies.Where(p => p.Status != GpoStatus.Disabled))
            foreach (var l in p.Linked.Where(l => l.Enabled))
            {
                int depth;   // 0 the top, 1.. the path, -1 a smart group
                if (l.Kind == PolicyLinkKinds.Root) depth = 0;
                else if (l.Kind == PolicyLinkKinds.Group && long.TryParse(l.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var g) && pathList.IndexOf(g) is var at and >= 0) depth = at + 1;
                else if (l.Kind == PolicyLinkKinds.Smart && long.TryParse(l.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var sg) && smartGroups.Contains(sg)) depth = -1;
                else continue;
                if (!l.Enforced && depth >= 0 && depth - 1 < blockedAbove) continue;
                var where = depth switch
                {
                    0 => "Every PC",
                    -1 => tree.SmartName(long.Parse(l.Id!, CultureInfo.InvariantCulture)),
                    _ => tree.Get(path[depth - 1])?.Name ?? "",
                };
                // Bands: enforced (top first, then down the path, then smart groups), then the rest (own group first, up the path, smart groups, the top).
                var place = l.Enforced
                    ? depth >= 0 ? depth : path.Count + 1 + smartOrder.GetValueOrDefault(long.Parse(l.Id!, CultureInfo.InvariantCulture))
                    : depth > 0 ? path.Count - depth : depth == -1 ? path.Count + smartOrder.GetValueOrDefault(long.Parse(l.Id!, CultureInfo.InvariantCulture)) : int.MaxValue;
                found.Add((new RankedPolicy(p, l, where), l.Enforced ? 0 : 1, place, l.Order));
            }
        var seen = new HashSet<long>();
        return found.OrderBy(x => x.Band).ThenBy(x => x.Place).ThenBy(x => x.Order).ThenBy(x => x.Item.Policy.Id)
            .Where(x => seen.Add(x.Item.Policy.Id)).Select(x => x.Item).ToList();
    }

    /// <summary>
    /// The settings one PC gets, setting by setting: from the highest-priority policy that sets it, then the PC's
    /// own values over those. And the payload the agent puts on the PC. A GPO change that's rolling out in stages
    /// counts only once it was this PC's turn (staged false: as if it had reached everyone).
    /// </summary>
    public (IReadOnlyList<EffectiveSetting> Settings, DevicePolicyPayload Payload) ResolveDevicePolicy(Guid deviceId, IReadOnlyList<DevicePolicy>? policies = null, GroupTree? tree = null, bool staged = true)
    {
        policies ??= ListDevicePolicies();
        if (staged) policies = StagedFor(deviceId, policies);
        var (groupId, _, groupPolicy) = GetDeviceGroup(deviceId);
        var smart = SmartGroupsOf(deviceId);
        var chosen = new Dictionary<string, EffectiveSetting>(StringComparer.Ordinal);
        var custom = new Dictionary<string, (PolicyCustomSetting Setting, DevicePolicy Policy)>(StringComparer.Ordinal);
        foreach (var policy in PoliciesFor(deviceId, groupId, smart, policies, tree).Select(x => x.Policy))
        {
            // A GPO with its computer or user half switched off sends only the other half.
            bool On(bool user) => policy.Status switch
            {
                GpoStatus.ComputerDisabled => user,
                GpoStatus.UserDisabled => !user,
                _ => true,
            };
            foreach (var (id, value) in policy.Settings)
                if (On(PolicySettings.IsUserSetting(id, value)))
                    chosen.TryAdd(id, new EffectiveSetting(id, value, policy.Id, policy.Name, false));
            foreach (var c in (policy.Custom ?? []).Where(c => On(c.User)))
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
            if (def.Id == "stay-on-version" && RingFor(deviceId).Ring is { Settings.WindowsVersion: { } ringVersion } versionRing)
            {
                settings.Add(e with { Skipped = $"Overruled by the {versionRing.Name} update ring, which keeps this PC on Windows 11 {ringVersion}." });
                continue;
            }
            settings.Add(e);
            payload.Add(new PolicySettingPayload(def.Id, def.Title, def.ValuesFor(e.Value).Where(PolicyValueRules.IsValid).ToList()));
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
        var version = RingFor(deviceId).Ring?.Settings.WindowsVersion;
        if (!takesDevicePolicies) return Imaging.PolicyCatalog.WithVersion(payload, version);
        var taken = ResolveDevicePolicy(deviceId, policies).Payload.Settings.SelectMany(s => s.Values).Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
        // The update ring's Windows version, unless a GPO's own registry settings already say one.
        return Imaging.PolicyCatalog.WithVersion(Imaging.PolicyCatalog.Without(payload, taken), Imaging.PolicyCatalog.SetsVersion(taken) ? null : version);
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
