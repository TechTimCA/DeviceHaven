using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeviceHaven.Shared;
using Microsoft.Data.Sqlite;

namespace DeviceHaven.Server.Data;

public static class AutoModes
{
    public const string Off = "off";
    public const string Security = "security";  // Windows: security, critical and Defender definition updates
    public const string Listed = "listed";      // Apps: only the apps on the group's list
    public const string All = "all";
}

/// <summary>
/// How a group's PCs get updates. Rings come from <see cref="WindowsDelayDays"/>
/// and <see cref="AppDelayDays"/>: a "Test" group with 0 days gets an update as
/// soon as it appears, "Everyone" with 3 days gets it three days later, once
/// the test PCs have had it.
/// </summary>
public sealed record UpdatePolicy(
    string WindowsAuto = AutoModes.Off,
    int WindowsDelayDays = 0,
    bool SkipDrivers = true,
    string AppsAuto = AutoModes.Off,
    IReadOnlyList<string>? AppAllowList = null,
    int AppDelayDays = 0,
    MaintenanceWindow? Window = null,
    bool RemoteUnattended = false,
    bool RemoteAtSignIn = false,
    AdminPasswordPolicy? AdminPassword = null,
    IReadOnlyList<string>? Settings = null,
    IReadOnlyList<RegistryValue>? Registry = null,
    IReadOnlyList<PrinterSetting>? Printers = null,
    IReadOnlyList<WifiNetwork>? Wifi = null,
    IReadOnlyList<CertificateSetting>? Certificates = null,
    IReadOnlyList<string>? BlockedApps = null,
    bool WindowsManaged = false,
    BrowserPolicy? Browser = null,
    AdminRightsPolicy? AdminRights = null,
    string? Stamp = null,   // configurations and their revisions, when the settings are a PC's (never stored)
    long? RolloutAfter = null,   // patch ring: updates wait until they've installed on this group's PCs
    int RolloutPercent = 80,     // ...on at least this share of the PCs there that tried them
    int? DeadlineDays = null)    // approved installs this many days old go ahead outside the maintenance window
{
    public static UpdatePolicy Default { get; } = new();

    public UpdatePolicy Normalize() => this with
    {
        WindowsAuto = WindowsAuto is AutoModes.Security or AutoModes.All ? WindowsAuto : AutoModes.Off,
        AppsAuto = AppsAuto is AutoModes.Listed or AutoModes.All ? AppsAuto : AutoModes.Off,
        WindowsDelayDays = Math.Clamp(WindowsDelayDays, 0, 60),
        RolloutAfter = RolloutAfter is > 0 ? RolloutAfter : null,
        RolloutPercent = Math.Clamp(RolloutPercent == 0 ? 80 : RolloutPercent, 50, 100),
        DeadlineDays = DeadlineDays is > 0 ? Math.Clamp(DeadlineDays.Value, 1, 60) : null,
        AppDelayDays = Math.Clamp(AppDelayDays, 0, 60),
        AppAllowList = (AppAllowList ?? []).Select(a => a.Trim()).Where(a => a.Length is > 0 and <= 128)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(200).ToList(),
        AdminPassword = AdminPassword is { Enabled: true } a ? a.Normalize() : null,
        Settings = (Settings ?? []).Select(Imaging.PolicyCatalog.Normalize).OfType<string>()
            .DistinctBy(e => e.Split('=')[0], StringComparer.Ordinal).ToList(),
        Registry = (Registry ?? []).Where(ImageRules.IsValid).Take(100).ToList(),
        Printers = (Printers ?? [])
            .Select(p => p with { Name = p.Name?.Trim() ?? "", Address = p.Address?.Trim() ?? "", Driver = DeployRules.IsShared(p.Address?.Trim() ?? "") ? null : string.IsNullOrWhiteSpace(p.Driver) ? DeployRules.DefaultDriver : p.Driver.Trim() })
            .Where(p => DeployRules.IsPrinterName(p.Name) && DeployRules.IsPrinterAddress(p.Address) && (p.Driver is null || DeployRules.IsDriverName(p.Driver)))
            .DistinctBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Take(DeployRules.MaxPrinters).ToList(),
        Wifi = (Wifi ?? [])
            .Select(w => w with { Security = DeployRules.Security.All.Contains(w.Security) ? w.Security : DeployRules.Security.Wpa2 })
            .Where(w => DeployRules.IsSsid(w.Ssid))
            .DistinctBy(w => w.Ssid, StringComparer.Ordinal).Take(DeployRules.MaxWifi).ToList(),
        Browser = Browser?.Normalize() is { IsEmpty: false } browser ? browser : null,
        AdminRights = AdminRights is { Enabled: true } rights ? rights.Normalize() : null,
        Stamp = null,
        BlockedApps = (BlockedApps ?? []).Select(AppBlocking.Normalize).Where(a => AppBlocking.IsFileName(a) && !AppBlocking.IsProtected(a))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(AppBlocking.MaxApps).ToList(),
        Certificates = (Certificates ?? []).Select(DeviceHaven.Server.Security.Certificates.Read).OfType<CertificateSetting>()
            .DistinctBy(c => (c.Store, c.Thumbprint)).Take(DeployRules.MaxCertificates).ToList(),
        Window = Window is { Days.Count: > 0 } w
            ? new MaintenanceWindow(w.Days.Where(d => d is >= 0 and <= 6).Distinct().Order().ToList(), Math.Clamp(w.StartHour, 0, 23), Math.Clamp(w.EndHour, 0, 23))
            : null,
    };
}

/// <summary>
/// A Wi-Fi network as the server keeps it. The console sends <see cref="Password"/> only when it
/// changes; the server keeps it encrypted in <see cref="Secret"/> and never sends either back,
/// only <see cref="HasPassword"/>.
/// </summary>
public sealed record WifiNetwork(string Ssid, string Security = DeployRules.Security.Wpa2, bool Hidden = false, bool AutoConnect = true,
    string? Password = null, string? Secret = null, bool HasPassword = false);

/// <summary>
/// A unique, random password on one local admin account per PC, kept (encrypted) on your server and
/// changed every <see cref="RotateDays"/> days, and again <see cref="AfterRevealHours"/> hours after someone looks at it.
/// </summary>
/// <summary>Only these accounts (and DeviceHaven's own admin-password account) may be local administrators.</summary>
public sealed record AdminRightsPolicy(bool Enabled = false, IReadOnlyList<string>? Allowed = null, bool KeepEntraRoles = true)
{
    public AdminRightsPolicy Normalize() => this with
    {
        Allowed = (Allowed ?? []).Select(a => a.Trim()).Where(AdminRules.IsEntry).Distinct(StringComparer.OrdinalIgnoreCase).Take(AdminRules.MaxAllowed).ToList(),
    };
}

public sealed record AdminPasswordPolicy(bool Enabled = false, string Account = AdminPasswords.DefaultAccount, int Length = 20, int RotateDays = 30, int AfterRevealHours = 8)
{
    public AdminPasswordPolicy Normalize() => this with
    {
        Account = AdminPasswords.IsAccountName(Account?.Trim() ?? "") ? Account!.Trim() : AdminPasswords.DefaultAccount,
        Length = Math.Clamp(Length, 14, 64),
        RotateDays = Math.Clamp(RotateDays, 1, 365),
        AfterRevealHours = Math.Clamp(AfterRevealHours, 1, 720),
    };
}

/// <summary>
/// A group of PCs. Each PC is in one group. Groups nest like organisational units: ParentId is the group it sits in
/// (none: the top level), Sort its place among the groups beside it, and BlockInheritance stops GPOs linked above it
/// reaching its PCs (enforced ones still do).
/// </summary>
public sealed record GroupInfo(long Id, string Name, int DeviceCount, UpdatePolicy Policy, bool IsDefault, string? WindowText,
    long? ParentId = null, int Sort = 0, bool BlockInheritance = false);

/// <summary>The groups as a tree, and the smart groups' order, for working out which GPOs reach a PC.</summary>
public sealed class GroupTree
{
    private readonly Dictionary<long, GroupInfo> _groups;
    private readonly Dictionary<long, string> _smartNames;

    public GroupTree(IEnumerable<GroupInfo> groups, IEnumerable<(long Id, string Name)> smart)
    {
        _groups = groups.ToDictionary(g => g.Id);
        var list = smart.ToList();
        _smartNames = list.ToDictionary(x => x.Id, x => x.Name);
        SmartOrder = list.Select((x, i) => (x.Id, i)).ToDictionary(x => x.Id, x => x.i);
    }

    public IReadOnlyDictionary<long, int> SmartOrder { get; }
    public GroupInfo? Get(long id) => _groups.GetValueOrDefault(id);
    public string SmartName(long id) => _smartNames.GetValueOrDefault(id) ?? "(deleted smart group)";
    public IEnumerable<GroupInfo> All => _groups.Values;

    /// <summary>The groups from the top level down to this one (this one last).</summary>
    public IReadOnlyList<long> PathTo(long id)
    {
        var path = new List<long>();
        for (var at = (long?)id; at is { } g && _groups.TryGetValue(g, out var info) && !path.Contains(g); at = info.ParentId) path.Insert(0, g);
        return path;
    }

    /// <summary>The groups beside each other under a parent (null: the top level), in their order.</summary>
    public IReadOnlyList<GroupInfo> Children(long? parent) =>
        _groups.Values.Where(g => g.ParentId == parent).OrderBy(g => g.Sort).ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Whether a group is this one or one inside it.</summary>
    public bool IsWithin(long id, long ancestor) => PathTo(id).Contains(ancestor);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(UpdatePolicy))]
internal sealed partial class GroupJson : JsonSerializerContext;

/// <summary>Device groups, their update policies, and the auto-approval rules.</summary>
public sealed partial class Store
{
    public const long DefaultGroupId = 1;

    public IReadOnlyList<GroupInfo> ListGroups()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT g.id, g.name, g.policy, (SELECT COUNT(*) FROM devices d WHERE COALESCE(d.group_id, 1) = g.id AND d.revoked = 0),
                   g.parent_id, COALESCE(g.sort, 0), COALESCE(g.block_inheritance, 0)
            FROM device_groups g ORDER BY g.id = 1 DESC, g.name COLLATE NOCASE
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<GroupInfo>();
        while (r.Read())
        {
            var policy = ReadPolicy(r.IsDBNull(2) ? null : r.GetString(2));
            list.Add(new GroupInfo(r.GetInt64(0), r.GetString(1), r.GetInt32(3), policy, r.GetInt64(0) == DefaultGroupId, policy.Window?.Describe(),
                r.IsDBNull(4) ? null : r.GetInt64(4), r.GetInt32(5), r.GetInt64(6) != 0));
        }
        return list;
    }

    /// <summary>The groups as a tree, with the smart groups, for working out which GPOs reach PCs.</summary>
    public GroupTree GroupTree() => new(ListGroups(), ListSmartGroups().Select(g => (g.Id, g.Name)));

    /// <summary>
    /// Moves a group inside another (null: the top level, at the end there) and sets whether it blocks inheritance.
    /// The error says why not: the group doesn't exist, or the move would put it inside itself.
    /// </summary>
    public string? PlaceGroup(long id, long? parentId, bool blockInheritance)
    {
        var tree = GroupTree();
        if (tree.Get(id) is not { } group) return "That group doesn't exist any more.";
        if (parentId is { } p)
        {
            if (tree.Get(p) is null) return "The group to move it into doesn't exist any more.";
            if (tree.IsWithin(p, id)) return "A group can't go inside itself or a group inside it.";
            if (tree.PathTo(p).Count >= MaxGroupDepth) return $"Groups can be nested up to {MaxGroupDepth} deep.";
        }
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            UPDATE device_groups SET block_inheritance = $b,
                sort = CASE WHEN parent_id IS $p THEN sort ELSE (SELECT COALESCE(MAX(sort), 0) + 1 FROM device_groups WHERE parent_id IS $p) END,
                parent_id = $p
            WHERE id = $id
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$p", (object?)parentId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$b", blockInheritance ? 1 : 0);
        cmd.ExecuteNonQuery();
        _ = group;
        return null;
    }

    public const int MaxGroupDepth = 8;

    /// <summary>Puts the groups under a parent (null: the top level) in this order. Ones not listed keep their order after these.</summary>
    public void OrderGroups(long? parentId, IReadOnlyList<long> first)
    {
        var current = GroupTree().Children(parentId).Select(g => g.Id).ToList();
        var order = first.Where(current.Contains).Distinct().Concat(current).Distinct().ToList();
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        for (var i = 0; i < order.Count; i++)
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE device_groups SET sort = $s WHERE id = $id";
            cmd.Parameters.AddWithValue("$s", i + 1);
            cmd.Parameters.AddWithValue("$id", order[i]);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public long? CreateGroup(string name)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO device_groups (name, policy, created_at) VALUES ($n, $p, $now) ON CONFLICT(name) DO NOTHING RETURNING id";
        cmd.Parameters.AddWithValue("$n", name.Trim());
        cmd.Parameters.AddWithValue("$p", JsonSerializer.Serialize(UpdatePolicy.Default, GroupJson.Default.UpdatePolicy));
        cmd.Parameters.AddWithValue("$now", Now);
        return cmd.ExecuteScalar() is long id ? id : null;
    }

    public bool UpdateGroup(long id, string name, UpdatePolicy policy)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE device_groups SET name = $n, policy = $p WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$n", name.Trim());
        cmd.Parameters.AddWithValue("$p", JsonSerializer.Serialize(policy.Normalize(), GroupJson.Default.UpdatePolicy));
        try { return cmd.ExecuteNonQuery() == 1; }
        catch (SqliteException e) when (e.SqliteErrorCode == 19) { return false; } // name taken
    }

    /// <summary>Deletes a group; its PCs move to the default group. The default group can't be deleted.</summary>
    public bool DeleteGroup(long id)
    {
        if (id == DefaultGroupId) return false;
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        // Its PCs go to the default group, the groups inside it move up to where it was, and links to it go.
        cmd.CommandText = """
            UPDATE devices SET group_id = 1 WHERE group_id = $id;
            DELETE FROM update_ring_targets WHERE kind = 'group' AND target = CAST($id AS TEXT);
            UPDATE device_groups SET parent_id = (SELECT parent_id FROM device_groups WHERE id = $id) WHERE parent_id = $id;
            DELETE FROM policy_links WHERE kind = 'group' AND target = CAST($id AS TEXT);
            DELETE FROM device_groups WHERE id = $id
            """;
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool SetDeviceGroup(Guid deviceId, long groupId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE devices SET group_id = $g WHERE id = $d AND EXISTS (SELECT 1 FROM device_groups WHERE id = $g)";
        cmd.Parameters.AddWithValue("$g", groupId);
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        return cmd.ExecuteNonQuery() == 1;
    }

    public (long Id, string Name, UpdatePolicy Policy) GetDeviceGroup(Guid deviceId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT g.id, g.name, g.policy FROM devices d
            JOIN device_groups g ON g.id = COALESCE(d.group_id, 1) WHERE d.id = $d
            """;
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return (DefaultGroupId, "Everyone", EffectivePolicy(deviceId, DefaultGroupId, UpdatePolicy.Default));
        var groupId = r.GetInt64(0);
        // The group's own settings, plus every configuration aimed at this PC.
        return (groupId, r.GetString(1), EffectivePolicy(deviceId, groupId, ReadPolicy(r.IsDBNull(2) ? null : r.GetString(2))));
    }

    /// <summary>
    /// The agent settings this PC should use: the global ones plus its update ring's maintenance window, restart
    /// rules and time to restart (the global time to restart when the ring doesn't set one).
    /// </summary>
    public AgentSettings GetAgentSettingsFor(Guid deviceId)
    {
        var global = GetAgentSettings();
        var ring = RingFor(deviceId).Ring?.Settings;
        return global with
        {
            Maintenance = ring?.Window,
            Restarts = ring?.Restarts ?? RestartRules.Default,
            MacAutomaticUpdates = ring is { MacAutomatic: true, Paused: false },
            RestartDeadlineHours = ring?.RestartDeadlineHours ?? global.RestartDeadlineHours,
        };
    }

    private static UpdatePolicy ReadPolicy(string? json) =>
        (json is null ? null : JsonSerializer.Deserialize(json, GroupJson.Default.UpdatePolicy))?.Normalize() ?? UpdatePolicy.Default;

    /// <summary>
    /// Applies the PC's update ring: approves every waiting update the ring installs by itself, once its wait has
    /// passed and the ring it waits for has the update working. Virus definitions are approved as they arrive, in
    /// every ring. Updates you've already decided on (approved, installed, failed or declined) are left alone.
    /// Returns how many were approved.
    /// </summary>
    public int AutoApprove(Guid deviceId)
    {
        RetryOpenApps(deviceId);
        var resolver = RingResolver();
        var ring = resolver.For(deviceId, DeviceGroupId(deviceId)).Ring;
        var settings = ring?.Settings;
        var gate = settings?.GateRingId is { } g && resolver.Get(g) is { } before && before.Id != ring!.Id ? before : null;
        IReadOnlyList<Guid>? gateMembers = null;

        var now = Time.GetUtcNow();
        var items = new List<ApprovalItem>();
        using (var c = Db.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                SELECT u.kind, u.key, u.severity, COALESCE(u.categories, ''), f.first_seen_at, u.available_version,
                       EXISTS (SELECT 1 FROM update_marks m WHERE m.kind = u.kind AND m.key = u.key AND m.mark = 'pushed'), u.title, u.may_restart
                FROM device_updates u
                LEFT JOIN update_first_seen f ON f.kind = u.kind AND f.key = CASE WHEN u.kind IN ('app', 'linux') AND u.available_version IS NOT NULL THEN u.key || '@' || u.available_version ELSE u.key END
                WHERE u.device_id = $d
                  AND NOT EXISTS (SELECT 1 FROM update_approvals a WHERE a.device_id = u.device_id AND a.kind = u.kind AND a.key = u.key)
                  AND NOT EXISTS (SELECT 1 FROM update_declines x WHERE x.kind = u.kind AND x.key = u.key)
                  AND NOT EXISTS (SELECT 1 FROM update_marks m WHERE m.kind = u.kind AND m.key = u.key AND m.mark = 'paused')
                """;
            cmd.Parameters.AddWithValue("$d", deviceId.ToString());
            var rows = new List<(string Kind, string Key, string? Severity, string[] Categories, TimeSpan Age, string? Version, bool Pushed, string Title, bool Restart)>();
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                {
                    var firstSeen = r.IsDBNull(4) ? now : DateTimeOffset.Parse(r.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                    rows.Add((r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2),
                        r.GetString(3).Split('|', StringSplitOptions.RemoveEmptyEntries), now - firstSeen, r.IsDBNull(5) ? null : r.GetString(5), r.GetInt64(6) != 0, r.GetString(7), !r.IsDBNull(8) && r.GetInt64(8) != 0));
                }
            foreach (var (kind, key, severity, categories, age, version, pushed, title, restart) in rows)
            {
                // Pushed to every PC now: no waits, gates or ring rules (a PC that reports it later gets it too).
                if (pushed) { items.Add(new ApprovalItem(kind, key, [deviceId])); continue; }
                var definitions = kind == UpdateKinds.Windows && IsDefinition(categories);
                var allowed = definitions
                    || (settings is not null && kind == UpdateKinds.Windows && RingAllows(settings, severity, categories, age, title))
                    || (settings is not null && kind == UpdateKinds.App && RingAllowsApp(settings, key, age))
                    || (settings is not null && kind == UpdateKinds.Linux && RingAllowsLinux(settings, !string.IsNullOrEmpty(severity), age))
                    || (settings is not null && kind == UpdateKinds.MacOS && RingAllowsMac(settings, restart, categories.Contains(MacUpdateFacts.Upgrade), age));
                // The ring before has to have it working first (virus definitions never wait).
                // A Linux security fix doesn't wait for another ring either: it's a small change to one package.
                var rightAway = settings is not null && ((kind == UpdateKinds.App && AppRule(settings, key)?.Mode == RingAppModes.Now) || (kind == UpdateKinds.Linux && !string.IsNullOrEmpty(severity)));
                if (allowed && !definitions && !rightAway && gate is not null)
                {
                    gateMembers ??= RingMembers(gate.Id, resolver);
                    if (!RolloutState(c, kind, key, version, gateMembers, settings!.GatePercent).Released) allowed = false;
                }
                if (allowed) items.Add(new ApprovalItem(kind, key, [deviceId]));
            }
        }

        if (items.Count == 0) return 0;
        var who = $"auto-approve ({ring?.Name ?? "virus definitions"})";
        var count = Approve(items, who);
        if (count > 0)
            Audit(who, "updates.auto_approved", deviceId.ToString(), string.Join(", ", items.Take(20).Select(i => $"{i.Kind}:{i.Key}")));
        return count;
    }

    /// <summary>How an update is doing in the ring before.</summary>
    public sealed record RolloutGate(bool Released, int Installed, int Failed, int Tried, int Waiting);

    /// <summary>
    /// Has an update gone well enough on the ring before's PCs to move on? Yes once it installed on at least
    /// <paramref name="percent"/>% of the PCs there that tried it (and on at least one). If no PC there needs it,
    /// it doesn't hold anything up. For apps, it's the same version that counts.
    /// </summary>
    internal RolloutGate RolloutState(Microsoft.Data.Sqlite.SqliteConnection c, string kind, string key, string? version, IReadOnlyCollection<Guid> devices, int percent)
    {
        int installed = 0, failed = 0, pending = 0, waiting = 0;
        var ids = JsonSerializer.Serialize(devices.Select(d => d.ToString()).ToList());
        using (var cmd = c.CreateCommand())
        {
            // The latest result per PC there, from the last 90 days.
            cmd.CommandText = """
                SELECT h.status FROM update_history h
                WHERE h.device_id IN (SELECT value FROM json_each($ids))
                  AND h.kind = $k AND h.key = $key AND ($v IS NULL OR h.version IS NULL OR h.version = $v) AND h.at >= $since
                  AND h.rowid = (SELECT MAX(h2.rowid) FROM update_history h2 WHERE h2.device_id = h.device_id AND h2.kind = h.kind AND h2.key = h.key
                              AND ($v IS NULL OR h2.version IS NULL OR h2.version = $v))
                """;
            cmd.Parameters.AddWithValue("$ids", ids);
            cmd.Parameters.AddWithValue("$k", kind);
            cmd.Parameters.AddWithValue("$key", key);
            cmd.Parameters.AddWithValue("$v", (object?)version ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$since", Time.GetUtcNow().AddDays(-90).ToString("O", CultureInfo.InvariantCulture));
            using var r = cmd.ExecuteReader();
            while (r.Read()) { if (r.GetString(0) == "installed") installed++; else failed++; }
        }
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                SELECT SUM(a.status = 'approved'), COUNT(u.device_id)
                FROM device_updates u
                LEFT JOIN update_approvals a ON a.device_id = u.device_id AND a.kind = u.kind AND a.key = u.key
                WHERE u.device_id IN (SELECT value FROM json_each($ids))
                  AND u.kind = $k AND u.key = $key AND ($v IS NULL OR u.available_version IS NULL OR u.available_version = $v)
                """;
            cmd.Parameters.AddWithValue("$ids", ids);
            cmd.Parameters.AddWithValue("$k", kind);
            cmd.Parameters.AddWithValue("$key", key);
            cmd.Parameters.AddWithValue("$v", (object?)version ?? DBNull.Value);
            using var r = cmd.ExecuteReader();
            if (r.Read()) { pending = r.IsDBNull(0) ? 0 : r.GetInt32(0); waiting = r.IsDBNull(1) ? 0 : r.GetInt32(1); }
        }
        var tried = installed + failed + pending;
        var released = tried == 0
            ? waiting == 0                                   // nobody there needs it: don't hold the next ring
            : installed > 0 && installed * 100 >= percent * tried;
        return new RolloutGate(released, installed, failed, tried, waiting);
    }

    /// <summary>For the Updates page: where each update stands for every ring that waits for another.</summary>
    public IReadOnlyList<UpdateGroup> WithRollout(IReadOnlyList<UpdateGroup> updates)
    {
        var resolver = RingResolver();
        var rings = resolver.Rings.Where(r => r.Settings.GateRingId is { } p && p != r.Id && resolver.Get(p) is not null).ToList();
        if (rings.Count == 0) return updates;
        var members = new Dictionary<long, IReadOnlyList<Guid>>();
        var everyPc = RingOfEveryPc(resolver);
        IReadOnlyList<Guid> In(long ring) => members.TryGetValue(ring, out var m) ? m : members[ring] = everyPc.Where(x => x.Value == ring).Select(x => x.Key).ToList();
        using var c = Db.Open();
        return updates.Select(u => u with
        {
            // Only rings with a PC that lists this update.
            Rollout = rings.Where(ring => u.Devices.Any(d => everyPc.GetValueOrDefault(d.Id) == ring.Id)).Select(ring =>
            {
                var before = resolver.Get(ring.Settings.GateRingId!.Value)!;
                var gate = RolloutState(c, u.Kind, u.Key, u.Kind is UpdateKinds.App or UpdateKinds.Linux ? u.AvailableVersion : null, In(before.Id), ring.Settings.GatePercent);
                return new RolloutStatus(ring.Id, ring.Name, before.Id, before.Name, gate.Released, gate.Installed, gate.Failed, gate.Tried, gate.Waiting, ring.Settings.GatePercent);
            }).ToList(),
        }).ToList();
    }

    internal static bool IsDriver(IEnumerable<string> categories) =>
        categories.Any(c => c.Contains("Driver", StringComparison.OrdinalIgnoreCase));

    internal static bool IsSecurity(string? severity, IEnumerable<string> categories) =>
        !string.IsNullOrWhiteSpace(severity)
        || categories.Any(c => c.Contains("Security", StringComparison.OrdinalIgnoreCase)
                            || c.Contains("Critical", StringComparison.OrdinalIgnoreCase)
                            || c.Contains("Definition", StringComparison.OrdinalIgnoreCase));

    /// <summary>Is the maintenance window of the PC's update ring open now? (No window means any time.)</summary>
    public bool InMaintenanceWindow(Guid deviceId) => InMaintenanceWindow(RingFor(deviceId).Ring?.Settings);

    internal bool InMaintenanceWindow(RingSettings? ring) =>
        ring?.Window is not { } window || window.Contains(Time.GetLocalNow().DateTime);
}

/// <summary>How an update is doing in the ring a ring waits for.</summary>
public sealed record RolloutStatus(long RingId, string Ring, long AfterId, string After, bool Released, int Installed, int Failed, int Tried, int Waiting, int Percent);
