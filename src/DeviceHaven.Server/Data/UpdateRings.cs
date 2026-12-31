using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Data;

/// <summary>Which monthly Windows updates install without anyone approving each one.</summary>
public static class QualityModes
{
    /// <summary>All quality updates: security, cumulative, .NET and servicing stack.</summary>
    public const string All = "all";
    /// <summary>Only security and critical updates; everything else waits for an approval.</summary>
    public const string Security = "security";
    /// <summary>Nothing installs until someone approves it.</summary>
    public const string Approve = "approve";

    public static readonly IReadOnlyList<string> Values = [All, Security, Approve];
}

/// <summary>Driver, BIOS and firmware updates, from Windows Update and the PC maker's tool.</summary>
public static class DriverModes
{
    public const string Auto = "auto";
    /// <summary>Only the ones someone approves.</summary>
    public const string Off = "off";
    /// <summary>Never: they aren't installed or waiting for anyone.</summary>
    public const string Never = "never";

    public static readonly IReadOnlyList<string> Values = [Auto, Off, Never];
}

/// <summary>What Apple doesn't say outright about a macOS update.</summary>
public static class MacUpdateFacts
{
    /// <summary>The category of a new macOS, as opposed to an update of the one the Mac has.</summary>
    public const string Upgrade = "New macOS";

    /// <summary>Apple fixes security problems in nearly every macOS and Safari update, and in its own data files.</summary>
    public static bool IsSecurity(MacUpdate u) => !u.Upgrade && (u.Title.StartsWith("macOS", StringComparison.Ordinal) || u.Title.StartsWith("Safari", StringComparison.Ordinal)
        || u.Title.Contains("Security", StringComparison.Ordinal) || u.Title.StartsWith("XProtect", StringComparison.Ordinal) || u.Title.StartsWith("Gatekeeper", StringComparison.Ordinal));
}

/// <summary>One app that a ring treats differently.</summary>
public sealed record RingAppRule(string Id, string Mode, int Days = 0, string? Note = null);

public static class RingAppModes
{
    /// <summary>As soon as a PC reports it: no wait, and not after the ring before.</summary>
    public const string Now = "now";
    /// <summary>Only when someone approves it.</summary>
    public const string Approve = "approve";
    /// <summary>After its own number of days.</summary>
    public const string Wait = "wait";

    public static readonly IReadOnlyList<string> All = [Now, Approve, Wait];
}

/// <summary>
/// What an update ring does. <see cref="GateRingId"/> is the ring this one waits for: updates start here once
/// they've installed on <see cref="GatePercent"/>% of the PCs there that tried them.
/// </summary>
public sealed record RingSettings(
    string Quality = QualityModes.Approve,
    int QualityDelayDays = 0,
    int? QualityDeadlineDays = null,
    string Drivers = DriverModes.Off,
    string AppsAuto = AutoModes.Off,
    IReadOnlyList<string>? AppAllowList = null,
    int AppDelayDays = 0,
    MaintenanceWindow? Window = null,
    long? GateRingId = null,
    int GatePercent = 80,
    bool Paused = false,
    RestartRules? Restarts = null,
    int? RestartDeadlineHours = null,
    string Firmware = DriverModes.Off,
    int? DriverDelayDays = null,
    string? WindowsVersion = null,
    string IfAppOpen = OpenAppModes.Wait,
    IReadOnlyList<RingAppRule>? AppExceptions = null,
    bool LinuxSecurityAuto = false,
    int LinuxSecurityDelayDays = 0,
    bool LinuxOtherAuto = false,
    int LinuxOtherDelayDays = 7,
    bool LinuxRestart = false,
    // macOS: updates without a restart, updates that need one (the person at the Mac is asked), and macOS's own switches
    bool MacQuietAuto = false,
    int MacQuietDelayDays = 0,
    bool MacSystemAuto = false,
    int MacSystemDelayDays = 7,
    bool MacAutomatic = false)
{
    /// <summary>How long this kind of update waits after it's first seen. Drivers follow the monthly updates until they get their own wait.</summary>
    public int DelayFor(IEnumerable<string> categories) => Store.IsDriver(categories) ? DriverDelayDays ?? QualityDelayDays : QualityDelayDays;

    public RingSettings Normalize() => this with
    {
        Quality = QualityModes.Values.Contains(Quality) ? Quality : QualityModes.Approve,
        QualityDelayDays = Math.Clamp(QualityDelayDays, 0, 60),
        QualityDeadlineDays = QualityDeadlineDays is > 0 ? Math.Clamp(QualityDeadlineDays.Value, 1, 60) : null,
        Drivers = DriverModes.Values.Contains(Drivers) ? Drivers : DriverModes.Off,
        Firmware = DriverModes.Values.Contains(Firmware) ? Firmware : DriverModes.Off,
        DriverDelayDays = DriverDelayDays is { } wait ? Math.Clamp(wait, 0, 60) : null,
        WindowsVersion = WindowsVersions.IsVersion(WindowsVersion) ? WindowsVersion!.ToUpperInvariant() : null,
        AppsAuto = AppsAuto is AutoModes.Listed or AutoModes.All ? AppsAuto : AutoModes.Off,
        AppAllowList = (AppAllowList ?? []).Select(a => a.Trim()).Where(a => a.Length is > 0 and <= 128)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(200).ToList(),
        AppDelayDays = Math.Clamp(AppDelayDays, 0, 60),
        LinuxSecurityDelayDays = Math.Clamp(LinuxSecurityDelayDays, 0, 60),
        MacQuietDelayDays = Math.Clamp(MacQuietDelayDays, 0, 60),
        MacSystemDelayDays = Math.Clamp(MacSystemDelayDays, 0, 60),
        LinuxOtherDelayDays = Math.Clamp(LinuxOtherDelayDays, 0, 60),
        IfAppOpen = OpenAppModes.All.Contains(IfAppOpen) ? IfAppOpen : OpenAppModes.Wait,
        AppExceptions = (AppExceptions ?? []).Where(x => PackageIds.IsValid(x.Id) && RingAppModes.All.Contains(x.Mode)).DistinctBy(x => x.Id, StringComparer.OrdinalIgnoreCase).Take(200)
            .Select(x => new RingAppRule(x.Id, x.Mode, x.Mode == RingAppModes.Wait ? Math.Clamp(x.Days, 0, 60) : 0, string.IsNullOrWhiteSpace(x.Note) ? null : x.Note.Trim()[..Math.Min(x.Note.Trim().Length, 120)]))
            .ToList() is { Count: > 0 } rules ? rules : null,
        Window = Window is { Days.Count: > 0 } w
            ? new MaintenanceWindow(w.Days.Where(d => d is >= 0 and <= 6).Distinct().Order().ToList(), Math.Clamp(w.StartHour, 0, 23), Math.Clamp(w.EndHour, 0, 23))
            : null,
        GateRingId = GateRingId is > 0 ? GateRingId : null,
        GatePercent = Math.Clamp(GatePercent == 0 ? 80 : GatePercent, 50, 100),
        Restarts = (Restarts ?? RestartRules.Default).Normalize(),
        RestartDeadlineHours = RestartDeadlineHours is > 0 ? Math.Clamp(RestartDeadlineHours.Value, 1, 168) : null,
    };

    /// <summary>A group's update settings from before rings, as ring settings.</summary>
    public static RingSettings FromGroup(UpdatePolicy p) => new RingSettings(
        Quality: p.WindowsAuto switch { AutoModes.All => QualityModes.All, AutoModes.Security => QualityModes.Security, _ => QualityModes.Approve },
        QualityDelayDays: p.WindowsDelayDays,
        QualityDeadlineDays: p.DeadlineDays,
        Drivers: p.SkipDrivers ? DriverModes.Off : DriverModes.Auto,
        AppsAuto: p.AppsAuto,
        AppAllowList: p.AppAllowList,
        AppDelayDays: p.AppDelayDays,
        Window: p.Window,
        GatePercent: p.RolloutPercent).Normalize();
}

/// <summary>Who a ring is for: a group (with the groups inside it), a smart group or one PC, included or excluded.</summary>
public static class RingTargetKinds
{
    public const string Group = "group";
    public const string Smart = "smart";
    public const string Device = "device";

    public static readonly IReadOnlyList<string> All = [Group, Smart, Device];
}

public sealed record RingTarget(string Kind, string Target, bool Excluded, string? Name = null, string? Path = null, int Pcs = 0);

public sealed record UpdateRing(long Id, string Name, string? Description, int Order, bool IsDefault, RingSettings Settings,
    IReadOnlyList<RingTarget> Assigned, int Pcs = 0, DateTimeOffset? UpdatedAt = null, string? UpdatedBy = null);

/// <summary>A ring as the console saves it.</summary>
public sealed record RingSave(string? Name, string? Description, RingSettings? Settings, IReadOnlyList<RingTarget>? Assigned);

/// <summary>The ring a PC is in, and why. No ring: it's excluded from every ring that would include it.</summary>
public sealed record RingMembership(UpdateRing? Ring, string From);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(RingSettings))]
internal sealed partial class RingJson : JsonSerializerContext;

/// <summary>
/// Works out each PC's ring. Excluded wins (that ring is out for the PC); then a PC beats its smart groups and its
/// group, which beat the groups above it; at the same level the ring higher in the list wins. The default ring
/// (Everyone) includes every PC, below everything else.
/// </summary>
public sealed class RingResolver
{
    private readonly GroupTree _tree;
    private readonly IReadOnlyDictionary<long, HashSet<Guid>> _smart;

    public RingResolver(GroupTree tree, IReadOnlyDictionary<long, HashSet<Guid>> smartMembers, IReadOnlyList<UpdateRing> rings)
    {
        _tree = tree;
        _smart = smartMembers;
        Rings = rings.OrderBy(r => r.Order).ThenBy(r => r.Id).ToList();
    }

    public IReadOnlyList<UpdateRing> Rings { get; }

    public UpdateRing? Get(long id) => Rings.FirstOrDefault(r => r.Id == id);

    /// <summary>The ring a PC in this group gets, with nothing aimed at the PC itself (for the Groups page).</summary>
    public RingMembership ForGroup(long groupId) => For(Guid.Empty, groupId);

    public RingMembership For(Guid deviceId, long groupId)
    {
        var path = _tree.PathTo(groupId).ToList();   // top level first, the PC's own group last
        (int Level, string From)? Match(RingTarget t) => t.Kind switch
        {
            RingTargetKinds.Device when deviceId != Guid.Empty && Guid.TryParse(t.Target, out var d) && d == deviceId => (0, "this PC"),
            RingTargetKinds.Smart when deviceId != Guid.Empty && long.TryParse(t.Target, out var s) && _smart.TryGetValue(s, out var m) && m.Contains(deviceId)
                => (1, $"the {_tree.SmartName(s)} smart group"),
            RingTargetKinds.Group when long.TryParse(t.Target, out var g) && path.Contains(g)
                => (path.Count - path.IndexOf(g), g == groupId ? $"the {_tree.Get(g)?.Name} group" : $"the {_tree.Get(g)?.Name} group, above this PC's group"),
            _ => null,
        };

        (UpdateRing Ring, int Level, string From)? best = null;
        var excludedFrom = new List<string>();
        foreach (var ring in Rings)
        {
            if (ring.Assigned.Where(t => t.Excluded).Select(Match).FirstOrDefault(m => m is not null) is { } ex)
            {
                excludedFrom.Add($"{ring.Name} (excludes {ex.From})");
                continue;
            }
            var level = int.MaxValue;
            var from = "";
            foreach (var t in ring.Assigned.Where(t => !t.Excluded))
                if (Match(t) is { } m && m.Level < level) (level, from) = m;
            if (level == int.MaxValue && ring.IsDefault) from = "every PC no other ring covers";
            else if (level == int.MaxValue) continue;
            if (best is null || level < best.Value.Level) best = (ring, level, from);
        }
        if (best is { } b)
            return new RingMembership(b.Ring, b.Ring.IsDefault && b.Level == int.MaxValue ? $"{b.Ring.Name} is for {b.From}" : $"{b.Ring.Name} is assigned to {b.From}");
        return new RingMembership(null, excludedFrom.Count > 0
            ? $"Excluded from {string.Join(", ", excludedFrom)}. Updates wait for you to approve them."
            : "No ring covers this PC. Updates wait for you to approve them.");
    }
}

/// <summary>Update rings: who gets updates when.</summary>
public sealed partial class Store
{
    public const string DefaultRingName = "Everyone";

    private static RingSettings ReadRingSettings(string? json)
    {
        if (json is null) return new RingSettings();
        try { return (JsonSerializer.Deserialize(json, RingJson.Default.RingSettings) ?? new RingSettings()).Normalize(); }
        catch (JsonException) { return new RingSettings(); }
    }

    /// <summary>The rings in order, with what they're assigned to (names filled in) but no PC counts.</summary>
    public IReadOnlyList<UpdateRing> ListRingsRaw()
    {
        EnsureDefaultRing();
        var targets = new List<(long Ring, RingTarget Target)>();
        using var c = Db.Open();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT ring_id, kind, target, excluded FROM update_ring_targets ORDER BY excluded, rowid";
            using var r = cmd.ExecuteReader();
            while (r.Read()) targets.Add((r.GetInt64(0), new RingTarget(r.GetString(1), r.GetString(2), r.GetInt64(3) != 0)));
        }
        var list = new List<UpdateRing>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT id, name, description, sort, is_default, settings, updated_at, updated_by FROM update_rings ORDER BY sort, id";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var id = r.GetInt64(0);
                list.Add(new UpdateRing(id, r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), 0, r.GetInt64(4) != 0,
                    ReadRingSettings(r.IsDBNull(5) ? null : r.GetString(5)), targets.Where(t => t.Ring == id).Select(t => t.Target).ToList(),
                    0, ParseDate(r, 6), r.IsDBNull(7) ? null : r.GetString(7)));
            }
        }
        return list.Select((ring, i) => ring with { Order = i + 1 }).ToList();
    }

    public RingResolver RingResolver() => new(GroupTree(), SmartMembership(), ListRingsRaw());

    /// <summary>The ring each enrolled PC is in (id), and the PCs with none.</summary>
    private Dictionary<Guid, long?> RingOfEveryPc(RingResolver resolver)
    {
        var map = new Dictionary<Guid, long?>();
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, COALESCE(group_id, 1) FROM devices WHERE revoked = 0";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var id = Guid.Parse(r.GetString(0));
            map[id] = resolver.For(id, r.GetInt64(1)).Ring?.Id;
        }
        return map;
    }

    /// <summary>The PCs in a ring right now.</summary>
    public IReadOnlyList<Guid> RingMembers(long ringId, RingResolver? resolver = null) =>
        RingOfEveryPc(resolver ?? RingResolver()).Where(x => x.Value == ringId).Select(x => x.Key).ToList();

    /// <summary>The rings in order, with names, PC counts and how many PCs each assignment covers.</summary>
    public IReadOnlyList<UpdateRing> ListRings()
    {
        var resolver = RingResolver();
        var tree = GroupTree();
        var smart = SmartMembership();
        var pcs = new List<(Guid Id, long Group)>();
        using (var c = Db.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT id, COALESCE(group_id, 1) FROM devices WHERE revoked = 0";
            using var r = cmd.ExecuteReader();
            while (r.Read()) pcs.Add((Guid.Parse(r.GetString(0)), r.GetInt64(1)));
        }
        var ringOf = pcs.ToDictionary(p => p.Id, p => resolver.For(p.Id, p.Group).Ring?.Id);
        int Covers(RingTarget t) => t.Kind switch
        {
            RingTargetKinds.Device => pcs.Count(p => p.Id.ToString().Equals(t.Target, StringComparison.OrdinalIgnoreCase)),
            RingTargetKinds.Smart => long.TryParse(t.Target, out var s) && smart.TryGetValue(s, out var m) ? pcs.Count(p => m.Contains(p.Id)) : 0,
            RingTargetKinds.Group => long.TryParse(t.Target, out var g) ? pcs.Count(p => tree.IsWithin(p.Group, g)) : 0,
            _ => 0,
        };
        return resolver.Rings.Select(ring => ring with
        {
            Pcs = ringOf.Count(x => x.Value == ring.Id),
            Assigned = ring.Assigned.Select(t => t with
            {
                Name = RingTargetName(t.Kind, t.Target, tree),
                Path = t.Kind == RingTargetKinds.Group && long.TryParse(t.Target, out var g)
                    ? string.Join(" › ", tree.PathTo(g).Select(x => tree.Get(x)?.Name)) : null,
                Pcs = Covers(t),
            }).ToList(),
        }).ToList();
    }

    public UpdateRing? GetRing(long id) => ListRings().FirstOrDefault(r => r.Id == id);

    /// <summary>The ring a PC is in, and why.</summary>
    public RingMembership RingFor(Guid deviceId) => RingResolver().For(deviceId, DeviceGroupId(deviceId));

    internal string RingTargetName(string kind, string target, GroupTree tree) => kind switch
    {
        RingTargetKinds.Group => long.TryParse(target, out var g) ? tree.Get(g)?.Name ?? "(deleted group)" : "(deleted group)",
        RingTargetKinds.Smart => long.TryParse(target, out var s) ? tree.SmartName(s) : "(deleted smart group)",
        RingTargetKinds.Device => Guid.TryParse(target, out var d) ? DeviceHostname(d) ?? "(removed PC)" : "(removed PC)",
        _ => target,
    };

    /// <summary>The audit log's name for a ring, so its history can be found after a rename.</summary>
    public static string RingAuditTarget(UpdateRing ring) => $"{ring.Name} (ring {ring.Id})";

    private void EnsureDefaultRing()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO update_rings (name, description, sort, is_default, settings, created_at)
            SELECT $n, 'Every PC that no other ring covers, including new PCs.', 100, 1, $s, $now
            WHERE NOT EXISTS (SELECT 1 FROM update_rings WHERE is_default = 1)
            """;
        cmd.Parameters.AddWithValue("$n", DefaultRingName);
        cmd.Parameters.AddWithValue("$s", JsonSerializer.Serialize(new RingSettings(), RingJson.Default.RingSettings));
        cmd.Parameters.AddWithValue("$now", Now);
        try { cmd.ExecuteNonQuery(); }
        catch (Microsoft.Data.Sqlite.SqliteException e) when (e.SqliteErrorCode == 19)
        {
            // A ring called Everyone that isn't the default already exists: make it the default.
            Execute("UPDATE update_rings SET is_default = 1 WHERE id = (SELECT id FROM update_rings WHERE name = $n COLLATE NOCASE)", ("$n", DefaultRingName));
        }
    }

    private const int MaxRings = 50;

    /// <summary>Makes a ring, just above the default ring. With <paramref name="copyFrom"/>, it starts with that ring's settings.</summary>
    public (long? Id, string? Error) CreateRing(string? name, long? copyFrom, string actor)
    {
        var rings = ListRingsRaw();
        var clean = name?.Trim() ?? "";
        if (clean.Length is 0 or > 64) return (null, "Give the ring a name of up to 64 characters.");
        if (rings.Any(r => r.Name.Equals(clean, StringComparison.OrdinalIgnoreCase))) return (null, "There's already a ring with that name.");
        if (rings.Count >= MaxRings) return (null, $"You can have up to {MaxRings} rings.");
        var source = copyFrom is { } from ? rings.FirstOrDefault(r => r.Id == from) : null;
        if (copyFrom is not null && source is null) return (null, "The ring to copy doesn't exist any more.");
        var settings = (source?.Settings ?? new RingSettings(GateRingId: null)) with { Paused = false };
        if (settings.GateRingId == source?.Id) settings = settings with { GateRingId = null };
        var def = rings.First(r => r.IsDefault);
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        // Everything from the default ring down moves one place, and the new ring takes the default ring's place.
        var defaultSort = ScalarLong(c, tx, "SELECT sort FROM update_rings WHERE id = $id", ("$id", def.Id));
        Exec(c, tx, "UPDATE update_rings SET sort = sort + 1 WHERE sort >= $s", ("$s", defaultSort));
        var id = ScalarLong(c, tx, """
            INSERT INTO update_rings (name, description, sort, is_default, settings, created_at, updated_at, updated_by)
            VALUES ($n, $d, $s, 0, $set, $now, $now, $by) RETURNING id
            """, ("$n", clean), ("$d", source?.Description), ("$s", defaultSort),
            ("$set", JsonSerializer.Serialize(settings.Normalize(), RingJson.Default.RingSettings)), ("$now", Now), ("$by", actor));
        tx.Commit();
        Renumber();
        return (id, null);
    }

    /// <summary>Saves a ring's name, description, settings and assignments. The error says what's wrong.</summary>
    public string? SaveRing(long id, RingSave save, string actor)
    {
        var rings = ListRingsRaw();
        if (rings.FirstOrDefault(r => r.Id == id) is not { } ring) return "That ring doesn't exist any more.";
        var name = save.Name?.Trim() is { Length: > 0 } n ? n : ring.Name;
        if (name.Length > 64) return "Ring names can be up to 64 characters.";
        if (rings.Any(r => r.Id != id && r.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) return "There's already a ring with that name.";
        var description = save.Description?.Trim() is { Length: > 0 } d ? Clip(d, 200) : null;
        var settings = (save.Settings ?? ring.Settings).Normalize();
        if (settings.GateRingId is { } gate)
        {
            if (gate == id) return "A ring can't wait for itself.";
            if (rings.FirstOrDefault(r => r.Id == gate) is not { } before) return "The ring to wait for doesn't exist any more.";
            if (before.Order > ring.Order) return $"A ring can only wait for a ring above it. Move {name} below {before.Name} first.";
        }

        var tree = GroupTree();
        var smart = ListSmartGroups().Select(g => g.Id).ToHashSet();
        var wanted = save.Assigned ?? ring.Assigned;
        if (wanted.Count > 200) return "A ring can be assigned to up to 200 groups, smart groups and PCs.";
        var clean = new List<RingTarget>();
        foreach (var t in wanted)
        {
            var kind = t.Kind?.Trim().ToLowerInvariant() ?? "";
            var target = (t.Target ?? "").Trim();
            switch (kind)
            {
                case RingTargetKinds.Group:
                    if (!long.TryParse(target, out var g) || tree.Get(g) is null) continue;   // deleted since: dropped
                    target = g.ToString(CultureInfo.InvariantCulture);
                    break;
                case RingTargetKinds.Smart:
                    if (!long.TryParse(target, out var s) || !smart.Contains(s)) continue;
                    target = s.ToString(CultureInfo.InvariantCulture);
                    break;
                case RingTargetKinds.Device:
                    if (!Guid.TryParse(target, out var pc) || DeviceHostname(pc) is null) continue;
                    target = pc.ToString();
                    break;
                default:
                    return "Pick a group, smart group or PC for each assignment.";
            }
            if (clean.Any(x => x.Kind == kind && x.Target == target))
                return $"{RingTargetName(kind, target, tree)} is listed twice. Each group, smart group or PC can be in a ring's list once.";
            clean.Add(new RingTarget(kind, target, t.Excluded));
        }

        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        try
        {
            Exec(c, tx, "UPDATE update_rings SET name = $n, description = $d, settings = $s, updated_at = $now, updated_by = $by WHERE id = $id",
                ("$n", name), ("$d", description), ("$s", JsonSerializer.Serialize(settings, RingJson.Default.RingSettings)), ("$now", Now), ("$by", actor), ("$id", id));
        }
        catch (Microsoft.Data.Sqlite.SqliteException e) when (e.SqliteErrorCode == 19) { return "There's already a ring with that name."; }
        Exec(c, tx, "DELETE FROM update_ring_targets WHERE ring_id = $id", ("$id", id));
        foreach (var t in clean)
            Exec(c, tx, "INSERT INTO update_ring_targets (ring_id, kind, target, excluded, added_at, added_by) VALUES ($id, $k, $t, $x, $now, $by)",
                ("$id", id), ("$k", t.Kind), ("$t", t.Target), ("$x", t.Excluded ? 1 : 0), ("$now", Now), ("$by", actor));
        tx.Commit();
        return null;
    }

    /// <summary>Pauses a ring (nothing new is approved by it) or starts it again.</summary>
    public bool PauseRing(long id, bool paused, string actor)
    {
        if (ListRingsRaw().FirstOrDefault(r => r.Id == id) is not { } ring) return false;
        return SaveRing(id, new RingSave(ring.Name, ring.Description, ring.Settings with { Paused = paused }, ring.Assigned), actor) is null;
    }

    /// <summary>Deletes a ring; rings that waited for it wait for whatever it waited for. The default ring stays.</summary>
    public string? DeleteRing(long id)
    {
        var rings = ListRingsRaw();
        if (rings.FirstOrDefault(r => r.Id == id) is not { } ring) return "That ring doesn't exist any more.";
        if (ring.IsDefault) return $"{ring.Name} is the ring for every PC no other ring covers, so it can't be deleted.";
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        foreach (var waiting in rings.Where(r => r.Settings.GateRingId == id))
            Exec(c, tx, "UPDATE update_rings SET settings = $s WHERE id = $id",
                ("$s", JsonSerializer.Serialize(waiting.Settings with { GateRingId = ring.Settings.GateRingId }, RingJson.Default.RingSettings)), ("$id", waiting.Id));
        Exec(c, tx, "DELETE FROM update_ring_targets WHERE ring_id = $id", ("$id", id));
        Exec(c, tx, "DELETE FROM update_rings WHERE id = $id", ("$id", id));
        tx.Commit();
        Renumber();
        return null;
    }

    /// <summary>Moves a ring one place up (-1) or down (+1). A ring can't move above the ring it waits for.</summary>
    public string? MoveRing(long id, int direction)
    {
        var rings = ListRingsRaw().ToList();
        var at = rings.FindIndex(r => r.Id == id);
        if (at < 0) return "That ring doesn't exist any more.";
        var to = at + Math.Sign(direction);
        if (direction == 0 || to < 0 || to >= rings.Count) return null;
        var (upper, lower) = to < at ? (rings[to], rings[at]) : (rings[at], rings[to]);
        if (lower.Settings.GateRingId == upper.Id)
            return $"{lower.Name} waits for {upper.Name}, so it has to stay below it. Change what {lower.Name} waits for first.";
        (rings[at], rings[to]) = (rings[to], rings[at]);
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        for (var i = 0; i < rings.Count; i++)
            Exec(c, tx, "UPDATE update_rings SET sort = $s WHERE id = $id", ("$s", (i + 1) * 10), ("$id", rings[i].Id));
        tx.Commit();
        return null;
    }

    private void Renumber()
    {
        var rings = ListRingsRaw();
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        for (var i = 0; i < rings.Count; i++)
            Exec(c, tx, "UPDATE update_rings SET sort = $s WHERE id = $id", ("$s", (i + 1) * 10), ("$id", rings[i].Id));
        tx.Commit();
    }

    private static void Exec(Microsoft.Data.Sqlite.SqliteConnection c, Microsoft.Data.Sqlite.SqliteTransaction tx, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private static long ScalarLong(Microsoft.Data.Sqlite.SqliteConnection c, Microsoft.Data.Sqlite.SqliteTransaction? tx, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    // ---------- Moving group settings into rings (0.13.144, once) ----------

    /// <summary>
    /// Turns each group's update settings into rings: groups with the same settings share a ring, and the default
    /// group's settings become the default ring (Everyone). Each group is assigned to its ring unless it would get
    /// that ring anyway from the group it sits in, and "wait for group X" becomes "wait for X's ring", so every PC
    /// gets updates exactly as before. Returns how many rings were made besides the default one.
    /// </summary>
    public int MoveGroupUpdatesToRings(bool evenIfDone = false)
    {
        const string key = "update-rings.moved";
        if (!evenIfDone && GetSettingJson(key) is not null) return 0;
        EnsureDefaultRing();
        var groups = ListGroups();
        var tree = GroupTree();
        var byId = groups.ToDictionary(g => g.Id);
        static string Signature(UpdatePolicy p) => string.Join("|",
            p.WindowsAuto, p.WindowsDelayDays, p.SkipDrivers, p.AppsAuto, string.Join(",", (p.AppAllowList ?? []).Order(StringComparer.OrdinalIgnoreCase)),
            p.AppDelayDays, p.Window is { } w ? $"{string.Join(",", w.Days)}:{w.StartHour}-{w.EndHour}" : "", p.RolloutAfter, p.RolloutPercent, p.DeadlineDays);

        var defaultGroup = byId.GetValueOrDefault(DefaultGroupId);
        var defaultSig = defaultGroup is null ? Signature(UpdatePolicy.Default) : Signature(defaultGroup.Policy);
        var sigOf = groups.ToDictionary(g => g.Id, g => Signature(g.Policy));
        var def = ListRingsRaw().First(r => r.IsDefault);
        var ringOfSig = new Dictionary<string, long> { [defaultSig] = def.Id };
        var settingsOf = new Dictionary<long, RingSettings> { [def.Id] = RingSettings.FromGroup(defaultGroup?.Policy ?? UpdatePolicy.Default) };
        var gateGroupOf = new Dictionary<long, long?> { [def.Id] = defaultGroup?.Policy.RolloutAfter };
        var made = 0;
        using (var c = Db.Open())
        using (var tx = c.BeginTransaction())
        {
            foreach (var sig in groups.Select(g => sigOf[g.Id]).Distinct().Where(s => !ringOfSig.ContainsKey(s)))
            {
                var members = groups.Where(g => sigOf[g.Id] == sig).ToList();
                var name = Clip(string.Join(", ", members.Select(g => g.Name)), 64);
                if (name.Equals(DefaultRingName, StringComparison.OrdinalIgnoreCase) || NameTaken(c, tx, name)) name = Clip(name, 58) + " ring";
                var settings = RingSettings.FromGroup(members[0].Policy);
                var id = ScalarLong(c, tx, """
                    INSERT INTO update_rings (name, description, sort, is_default, settings, created_at, updated_at, updated_by)
                    VALUES ($n, $d, 0, 0, $s, $now, $now, 'DeviceHaven upgrade') RETURNING id
                    """, ("$n", name), ("$d", $"Made from the update settings of {(members.Count == 1 ? "the " + members[0].Name + " group" : "these groups")} when update rings arrived."),
                    ("$s", JsonSerializer.Serialize(settings, RingJson.Default.RingSettings)), ("$now", Now));
                ringOfSig[sig] = id;
                settingsOf[id] = settings;
                gateGroupOf[id] = members[0].Policy.RolloutAfter;
                made++;
            }

            // "Wait for group X" becomes "wait for the ring X is in".
            foreach (var (ring, gateGroup) in gateGroupOf)
            {
                var gate = gateGroup is { } g && sigOf.TryGetValue(g, out var gs) && ringOfSig[gs] != ring ? ringOfSig[gs] : (long?)null;
                settingsOf[ring] = settingsOf[ring] with { GateRingId = gate };
            }

            // Order: a ring comes after the ring it waits for; otherwise the shorter wait first, the default ring last among equals.
            var order = new List<long>();
            var left = settingsOf.Keys.ToHashSet();
            while (left.Count > 0)
            {
                var ready = left.Where(r => settingsOf[r].GateRingId is not { } g || !left.Contains(g)).ToList();
                if (ready.Count == 0) ready = left.ToList();   // can't happen (no circles), but never loop forever
                var next = ready.OrderBy(r => settingsOf[r].QualityDelayDays).ThenBy(r => r == def.Id).ThenBy(r => r).First();
                order.Add(next);
                left.Remove(next);
            }
            for (var i = 0; i < order.Count; i++)
                Exec(c, tx, "UPDATE update_rings SET sort = $o, settings = $s WHERE id = $id",
                    ("$o", (i + 1) * 10), ("$s", JsonSerializer.Serialize(settingsOf[order[i]], RingJson.Default.RingSettings)), ("$id", order[i]));

            // Assign each group whose ring differs from the one it would get from the group it sits in.
            void Walk(long? parent, long inherited)
            {
                foreach (var g in tree.Children(parent))
                {
                    var ring = ringOfSig[sigOf[g.Id]];
                    if (ring != inherited)
                        Exec(c, tx, "INSERT OR IGNORE INTO update_ring_targets (ring_id, kind, target, excluded, added_at, added_by) VALUES ($r, 'group', $t, 0, $now, 'DeviceHaven upgrade')",
                            ("$r", ring), ("$t", g.Id.ToString(CultureInfo.InvariantCulture)), ("$now", Now));
                    Walk(g.Id, ring);
                }
            }
            Walk(null, def.Id);
            tx.Commit();
        }
        SetSettingJson(key, JsonSerializer.Serialize(Now));
        if (made > 0 || ListRingsRaw().First(r => r.IsDefault).Settings != new RingSettings())
            Audit("DeviceHaven upgrade", "updates.rings_made", null, $"{made + 1} update ring(s) made from the groups' update settings");
        return made;
    }

    private static bool NameTaken(Microsoft.Data.Sqlite.SqliteConnection c, Microsoft.Data.Sqlite.SqliteTransaction tx, string name) =>
        ScalarLong(c, tx, "SELECT COUNT(*) FROM update_rings WHERE name = $n COLLATE NOCASE", ("$n", name)) > 0;

    // ---------- Approving by ring ----------

    internal static bool IsUpgrade(IEnumerable<string> categories) =>
        categories.Any(c => c.Contains("Upgrade", StringComparison.OrdinalIgnoreCase));

    /// <summary>A new Windows version, by its category or (for the small "enablement" upgrades) its title.</summary>
    internal static bool IsUpgrade(IEnumerable<string> categories, string? title) =>
        IsUpgrade(categories) || title?.StartsWith("Feature update to Windows", StringComparison.OrdinalIgnoreCase) == true;

    internal static bool IsDefinition(IEnumerable<string> categories) =>
        categories.Any(c => c.Contains("Definition", StringComparison.OrdinalIgnoreCase));

    internal static bool IsFirmware(IEnumerable<string> categories) =>
        categories.Any(c => c.Equals(DriverCategories.Bios, StringComparison.OrdinalIgnoreCase) || c.Equals(DriverCategories.Firmware, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether a ring installs a waiting Windows update by itself, before the gate. Virus definitions always do (and
    /// never wait); new Windows versions only when the ring is set to that version; drivers follow the ring's driver setting; the rest its quality setting.
    /// </summary>
    /// <summary>
    /// Whether a ring installs a Windows update by itself. Previews (Microsoft's optional early look at next month's
    /// fixes) never install by themselves in any ring: approve one for a ring to try it.
    /// </summary>
    internal static bool RingAllows(RingSettings ring, string? severity, string[] categories, TimeSpan age, string? title = null)
    {
        if (IsDefinition(categories)) return true;
        if (ring.Paused) return false;
        // A new Windows version goes in only when it's the one picked for the ring.
        if (IsUpgrade(categories, title)) return WindowsVersions.Mentions(title, ring.WindowsVersion);
        if (IsPreview(title)) return false;
        var allowed = IsDriver(categories)
            ? (IsFirmware(categories) ? ring.Firmware : ring.Drivers) == DriverModes.Auto
            : ring.Quality switch
            {
                QualityModes.All => true,
                QualityModes.Security => IsSecurity(severity, categories),
                _ => false,
            };
        return allowed && age >= TimeSpan.FromDays(ring.DelayFor(categories));
    }

    internal static bool IsPreview(string? title) => title?.Contains("Preview", StringComparison.OrdinalIgnoreCase) == true;

    internal static RingAppRule? AppRule(RingSettings ring, string wingetId) =>
        ring.AppExceptions?.FirstOrDefault(x => x.Id.Equals(wingetId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether a ring updates this Linux package by itself.</summary>
    internal static bool RingAllowsLinux(RingSettings ring, bool security, TimeSpan age) => !ring.Paused
        && (security ? ring.LinuxSecurityAuto && age >= TimeSpan.FromDays(ring.LinuxSecurityDelayDays)
            : ring.LinuxOtherAuto && age >= TimeSpan.FromDays(ring.LinuxOtherDelayDays));

    /// <summary>Whether a ring starts this macOS update by itself. A new macOS (26 to 27) never does: someone approves it.</summary>
    internal static bool RingAllowsMac(RingSettings ring, bool restart, bool upgrade, TimeSpan age) => !ring.Paused && !upgrade
        && (restart ? ring.MacSystemAuto && age >= TimeSpan.FromDays(ring.MacSystemDelayDays) : ring.MacQuietAuto && age >= TimeSpan.FromDays(ring.MacQuietDelayDays));

    /// <summary>Whether a ring updates this app by itself. An exception for the app decides over the ring's own choice.</summary>
    internal static bool RingAllowsApp(RingSettings ring, string wingetId, TimeSpan age)
    {
        if (ring.Paused) return false;
        return AppRule(ring, wingetId) switch
        {
            { Mode: RingAppModes.Now } => true,
            { Mode: RingAppModes.Wait } rule => age >= TimeSpan.FromDays(rule.Days),
            { } => false,
            null => ring.AppsAuto switch
            {
                AutoModes.All => true,
                AutoModes.Listed => (ring.AppAllowList ?? []).Contains(wingetId, StringComparer.OrdinalIgnoreCase),
                _ => false,
            } && age >= TimeSpan.FromDays(ring.AppDelayDays),
        };
    }

    /// <summary>The audit log for one ring, newest first.</summary>
    public IReadOnlyList<AuditEntry> RingHistory(long id, int take = 100)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, at, actor, action, target, detail FROM audit_log WHERE target LIKE $t ORDER BY id DESC LIMIT $take";
        cmd.Parameters.AddWithValue("$t", $"% (ring {id.ToString(CultureInfo.InvariantCulture)})");
        cmd.Parameters.AddWithValue("$take", Math.Clamp(take, 1, 500));
        using var r = cmd.ExecuteReader();
        var list = new List<AuditEntry>();
        while (r.Read())
            list.Add(new AuditEntry(r.GetInt64(0), ParseDate(r, 1)!.Value, r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5)));
        return list;
    }
}
