using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Data;

public static class RolloutKinds
{
    public const string Agent = "agent";     // a new agent version
    public const string App = "app";         // a Required app: newly assigned, or a new package version
    public const string Policy = "policy";   // a changed or new GPO
}

public static class RolloutStates
{
    public const string Running = "running";
    public const string Paused = "paused";
    public const string Done = "done";
    public const string Replaced = "replaced";   // a newer change (or an undo) took over
}

/// <summary>Who gets a change first: a group, smart group or device.</summary>
public sealed record RolloutTarget(string Kind, string Id);

/// <summary>
/// How changes roll out in stages. Test empty: DeviceHaven picks the test devices (a tenth, the ones seen most recently).
/// SecondPercent: how many of the rest go next. WaitHours: how long a stage must have worked before the next starts.
/// MaxFailPercent: the rollout pauses when this share of the devices it was sent to (or more) fail.
/// </summary>
public sealed record RolloutSettings(bool Apps = false, bool Policies = false, IReadOnlyList<RolloutTarget>? Test = null,
    int SecondPercent = 25, int WaitHours = 24, int MaxFailPercent = 10);

public sealed record Rollout(long Id, string Kind, string Subject, string Title, string? Version, string State, int Stage, DateTimeOffset StageStartedAt,
    DateTimeOffset CreatedAt, string CreatedBy, string? Reason, DateTimeOffset? EndedAt, RolloutSettings Rules)
{
    [JsonIgnore] public bool Live => State is RolloutStates.Running or RolloutStates.Paused;
}

/// <summary>One device in a rollout. Result: null (waiting), done or failed. Ignored: a failure someone chose to continue past.</summary>
public sealed record RolloutDevice(Guid DeviceId, int Stage, DateTimeOffset? OfferedAt, string? Result, DateTimeOffset? ResultAt, string? Message, bool Ignored);

/// <summary>What one look at the rollouts did: devices to wake because it's their turn, and rollouts that just paused by themselves.</summary>
public sealed record RolloutTick(IReadOnlyList<Guid> Wake, IReadOnlyList<Rollout> Paused);

public sealed partial class Store
{
    public const int LastRolloutStage = 3;   // 1 test devices, 2 some of the rest, 3 everyone else
    private const string RolloutSettingsKey = "rollouts";
    /// <summary>A device that keeps checking in without taking the change has failed after this long.</summary>
    internal static readonly TimeSpan RolloutTakesUpTo = TimeSpan.FromHours(2);
    /// <summary>A device that went silent after getting the change has failed after this long (it may just be switched off).</summary>
    internal static readonly TimeSpan RolloutSilentFor = TimeSpan.FromDays(3);
    /// <summary>The last stage doesn't wait longer than this for devices that are switched off: they get the change when they're back.</summary>
    internal static readonly TimeSpan RolloutLastStage = TimeSpan.FromDays(14);
    private readonly Lock _rolloutLock = new();
    private static readonly JsonSerializerOptions RolloutJson = new(JsonSerializerDefaults.Web);

    // ---------- Settings ----------

    public RolloutSettings GetRolloutSettings()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT value FROM settings WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", RolloutSettingsKey);
        if (cmd.ExecuteScalar() is not string json) return new();
        try { return JsonSerializer.Deserialize<RolloutSettings>(json, RolloutJson) ?? new(); }
        catch (JsonException) { return new(); }
    }

    /// <summary>Saves them; the error says what's wrong. Rollouts already going keep the rules they started with.</summary>
    public string? SetRolloutSettings(RolloutSettings s)
    {
        if (s.SecondPercent is < 1 or > 100) return "The second stage can be 1 to 100% of the other devices.";
        if (s.WaitHours is < 1 or > 336) return "The wait between stages can be 1 hour to 14 days.";
        if (s.MaxFailPercent is < 1 or > 100) return "Pause at 1 to 100% failures.";
        var test = (s.Test ?? []).Distinct().ToList();
        if (test.Count > 50) return "Pick up to 50 groups and devices for the first stage.";
        var tree = GroupTree();
        var smart = ListSmartGroups().Select(g => g.Id).ToHashSet();
        foreach (var t in test)
        {
            var ok = t.Kind switch
            {
                AppTargetKinds.Group => long.TryParse(t.Id, out var g) && tree.Get(g) is not null,
                AppTargetKinds.Smart => long.TryParse(t.Id, out var sg) && smart.Contains(sg),
                AppTargetKinds.Device => Guid.TryParse(t.Id, out var d) && DeviceHostname(d) is not null,
                _ => false,
            };
            if (!ok) return "One of the groups or devices for the first stage no longer exists.";
        }
        Execute("INSERT INTO settings (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
            ("$k", RolloutSettingsKey), ("$v", JsonSerializer.Serialize(s with { Test = test }, RolloutJson)));
        return null;
    }

    public string RolloutTargetName(RolloutTarget t) => AssignmentTargetName(t.Kind, t.Id, GroupTree());

    // ---------- Reading ----------

    private const string RolloutColumns = "id, kind, subject, title, version, state, stage, stage_started_at, created_at, created_by, reason, ended_at, rules";

    private List<Rollout> ReadRollouts(string where, params (string Name, object Value)[] args)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {RolloutColumns} FROM rollouts {where}";
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        using var r = cmd.ExecuteReader();
        var list = new List<Rollout>();
        while (r.Read())
            list.Add(new Rollout(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetString(5), r.GetInt32(6),
                ParseDate(r, 7)!.Value, ParseDate(r, 8)!.Value, r.GetString(9), r.IsDBNull(10) ? null : r.GetString(10), ParseDate(r, 11),
                JsonSerializer.Deserialize<RolloutSettings>(r.GetString(12), RolloutJson) ?? new()));
        return list;
    }

    /// <summary>Rollouts still going, then the latest finished ones.</summary>
    public IReadOnlyList<Rollout> ListRollouts(int finished = 20)
    {
        var live = LiveRollouts();
        return [.. live, .. ReadRollouts("WHERE state NOT IN ('running', 'paused') ORDER BY id DESC LIMIT $n", ("$n", finished))];
    }

    public Rollout? GetRollout(long id) => ReadRollouts("WHERE id = $id", ("$id", id)).FirstOrDefault();

    private List<Rollout> LiveRollouts(string? kind = null) => kind is null
        ? ReadRollouts("WHERE state IN ('running', 'paused') ORDER BY id DESC")
        : ReadRollouts("WHERE state IN ('running', 'paused') AND kind = $k ORDER BY id DESC", ("$k", kind));

    /// <summary>The rollout going on for one app, GPO or agent version, if any.</summary>
    public Rollout? LiveRollout(string kind, string subject) =>
        LiveRollouts(kind).FirstOrDefault(r => r.Subject.Equals(subject, StringComparison.OrdinalIgnoreCase));

    /// <summary>The rollout's devices that are still enrolled.</summary>
    public IReadOnlyList<RolloutDevice> RolloutDevices(long id, Guid? only = null)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT x.device_id, x.stage, x.offered_at, x.result, x.result_at, x.message, x.ignored
            FROM rollout_devices x JOIN devices d ON d.id = x.device_id WHERE x.rollout_id = $r AND d.revoked = 0
            """ + (only is null ? "" : " AND x.device_id = $d");
        cmd.Parameters.AddWithValue("$r", id);
        if (only is { } o) cmd.Parameters.AddWithValue("$d", o.ToString());
        using var r = cmd.ExecuteReader();
        var list = new List<RolloutDevice>();
        while (r.Read())
            list.Add(new RolloutDevice(Guid.Parse(r.GetString(0)), r.GetInt32(1), ParseDate(r, 2), r.IsDBNull(3) ? null : r.GetString(3), ParseDate(r, 4),
                r.IsDBNull(5) ? null : r.GetString(5), r.GetInt64(6) != 0));
        return list;
    }

    private static bool RolloutTurn(Rollout r, RolloutDevice? d) => r.State == RolloutStates.Running && (d?.Stage ?? LastRolloutStage) <= r.Stage;

    // ---------- Starting ----------

    /// <summary>
    /// Starts one for the devices a change reaches. With fewer than two there's nobody to test it on first, so there's
    /// no rollout. <paramref name="keep"/> is the rollout this one replaces: its devices keep their stage.
    /// </summary>
    private Rollout? StartRollout(string kind, string subject, string title, string? version, IReadOnlyCollection<Guid> reaches, string actor,
        string? baseJson = null, Rollout? keep = null)
    {
        var before = keep is null ? [] : RolloutDevices(keep.Id).ToDictionary(d => d.DeviceId, d => d.Stage);
        if (keep is not null) EndRollout(keep.Id, RolloutStates.Replaced, "A newer change took over.");
        if (reaches.Count < 2) return null;
        var rules = GetRolloutSettings();
        var stages = PickStages(kind, reaches, rules, before);
        var now = Now;
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        long id;
        using (var add = c.CreateCommand())
        {
            add.Transaction = tx;
            add.CommandText = """
                INSERT INTO rollouts (kind, subject, title, version, state, stage, stage_started_at, created_at, created_by, rules, base)
                VALUES ($k, $s, $t, $v, 'running', 1, $now, $now, $by, $rules, $base) RETURNING id
                """;
            add.Parameters.AddWithValue("$k", kind);
            add.Parameters.AddWithValue("$s", subject);
            add.Parameters.AddWithValue("$t", title);
            add.Parameters.AddWithValue("$v", (object?)version ?? DBNull.Value);
            add.Parameters.AddWithValue("$now", now);
            add.Parameters.AddWithValue("$by", actor);
            add.Parameters.AddWithValue("$rules", JsonSerializer.Serialize(rules, RolloutJson));
            add.Parameters.AddWithValue("$base", (object?)baseJson ?? DBNull.Value);
            id = (long)add.ExecuteScalar()!;
        }
        foreach (var (device, stage) in stages)
        {
            using var row = c.CreateCommand();
            row.Transaction = tx;
            row.CommandText = "INSERT INTO rollout_devices (rollout_id, device_id, stage) VALUES ($r, $d, $s)";
            row.Parameters.AddWithValue("$r", id);
            row.Parameters.AddWithValue("$d", device.ToString());
            row.Parameters.AddWithValue("$s", stage);
            row.ExecuteNonQuery();
        }
        tx.Commit();
        Audit(actor, "rollout.started", title, $"{stages.Count(s => s.Value == 1)} of {stages.Count} devices first");
        return GetRollout(id);
    }

    private Dictionary<Guid, int> PickStages(string kind, IReadOnlyCollection<Guid> reaches, RolloutSettings rules, IReadOnlyDictionary<Guid, int> keep)
    {
        var devices = Unscoped(ListDevices).Where(d => !d.Revoked && reaches.Contains(d.Id)).ToList();
        var tree = GroupTree();
        var stages = devices.Where(d => keep.ContainsKey(d.Id)).ToDictionary(d => d.Id, d => keep[d.Id]);
        if (!stages.ContainsValue(1))
        {
            stages.Clear();
            var smart = SmartMembership();
            bool Chosen(DeviceSummary d) => (rules.Test ?? []).Any(t => t.Kind switch
            {
                AppTargetKinds.Device => Guid.TryParse(t.Id, out var id) && id == d.Id,
                AppTargetKinds.Group => long.TryParse(t.Id, out var g) && tree.IsWithin(d.GroupId, g),
                AppTargetKinds.Smart => long.TryParse(t.Id, out var s) && smart.TryGetValue(s, out var m) && m.Contains(d.Id),
                _ => false,
            });
            var first = devices.Where(Chosen).ToList();
            if (first.Count == 0)
            {
                // The ones seen most recently are the likeliest to take it soon and say how it went.
                var recent = devices.OrderByDescending(d => d.LastSeen).ThenBy(d => d.Id).ToList();
                first = recent.Take(Math.Max(1, devices.Count / 10)).ToList();
                // Windows, Linux and Mac agents are different programs: with room for it, test one of each.
                if (kind == RolloutKinds.Agent && devices.Count > 2)
                    first.AddRange(recent.Where(d => first.All(f => f.Platform != d.Platform)).GroupBy(d => d.Platform).Select(g => g.First()).ToList());
            }
            foreach (var d in first) stages[d.Id] = 1;
        }
        // The rest in an order that's the same every time but has nothing to do with names or groups.
        var rest = devices.Where(d => !stages.ContainsKey(d.Id)).OrderBy(d => d.Id).ToList();
        var second = rest.Count < 4 ? 0 : (int)Math.Ceiling(rest.Count * rules.SecondPercent / 100.0);
        for (var i = 0; i < rest.Count; i++) stages[rest[i].Id] = i < second ? 2 : LastRolloutStage;
        return stages;
    }

    /// <summary>Reads everything, not just what the person asking may see.</summary>
    private static T Unscoped<T>(Func<T> read)
    {
        var saved = CurrentScope.Value;
        CurrentScope.Value = null;
        try { return read(); }
        finally { CurrentScope.Value = saved; }
    }

    private void EndRollout(long id, string state, string? reason) =>
        Execute("UPDATE rollouts SET state = $s, reason = $r, ended_at = $now WHERE id = $id",
            ("$id", id), ("$s", state), ("$r", (object?)reason ?? DBNull.Value), ("$now", Now));

    private void MarkOffered(long rollout, Guid device) =>
        Execute("UPDATE rollout_devices SET offered_at = $now WHERE rollout_id = $r AND device_id = $d AND offered_at IS NULL",
            ("$r", rollout), ("$d", device.ToString()), ("$now", Now));

    // ---------- Agent updates ----------

    /// <summary>Whether it's this device's turn for the agent version the server carries. Starts the version's rollout the first time.</summary>
    public bool AgentRolloutTurn(string version, Guid deviceId, IReadOnlyCollection<string> platforms)
    {
        if (AgentRollout(version, platforms) is not { } r || !r.Live) return true;
        if (!RolloutTurn(r, RolloutDevices(r.Id, deviceId).FirstOrDefault())) return false;
        MarkOffered(r.Id, deviceId);
        return true;
    }

    /// <summary>The rollout for an agent version, started now if there isn't one. Null: too few devices for one.</summary>
    public Rollout? AgentRollout(string version, IReadOnlyCollection<string> platforms)
    {
        lock (_rolloutLock)
        {
            if (ReadRollouts("WHERE kind = 'agent' AND subject = $v ORDER BY id DESC LIMIT 1", ("$v", version)).FirstOrDefault() is { } known) return known;
            var older = LiveRollouts(RolloutKinds.Agent).FirstOrDefault();
            var behind = Unscoped(ListDevices).Where(d => !d.Revoked && AgentUpdateOffer.IsNewer(version, d.AgentVersion)
                && platforms.Contains(d.Platform)).Select(d => d.Id).ToList();
            return StartRollout(RolloutKinds.Agent, version, $"Agent {version}", version, behind, "DeviceHaven", keep: older);
        }
    }

    // ---------- Apps ----------

    /// <summary>The devices an app is Required on.</summary>
    internal HashSet<Guid> RequiredOn(string appKey)
    {
        var resolver = AppResolver();
        var (kind, id) = SplitAppKey(appKey);
        var platform = PlatformOf(kind, id);
        return Unscoped(ListDevices).Where(d => !d.Revoked && d.Platform == platform && resolver.For(appKey, d.Id, d.GroupId)?.Intent == AppIntents.Required).Select(d => d.Id).ToHashSet();
    }

    /// <summary>
    /// After an app was assigned to more devices or its package got a new version: starts a rollout for the devices
    /// that need it now, when apps roll out in stages. <paramref name="had"/>: where it was Required before.
    /// </summary>
    public void StageAppChange(string appKey, string name, string? version, IReadOnlySet<Guid> had, bool newVersion, string actor)
    {
        lock (_rolloutLock)
        {
            var live = LiveRollout(RolloutKinds.App, appKey);
            if (!GetRolloutSettings().Apps)
            {
                if (live is not null) EndRollout(live.Id, RolloutStates.Replaced, "Changed again, with staged rollouts for apps off.");
                return;
            }
            var now = RequiredOn(appKey);
            var held = live is null ? [] : RolloutDevices(live.Id).Where(d => d.OfferedAt is null).Select(d => d.DeviceId).ToHashSet();
            var need = now.Where(d => newVersion || !had.Contains(d) || held.Contains(d)).ToHashSet();
            if (!newVersion && live is not null && need.SetEquals(held)) return;   // nothing new for anyone: it goes on
            StartRollout(RolloutKinds.App, appKey, version is null ? name : $"{name} {version}", version, need, actor, keep: live);
        }
    }

    /// <summary>
    /// Whether a rollout holds a Required install back on this device for now. A device that isn't in the rollout
    /// (it joined a group since) waits for the last stage, unless it had the app before and this is a repair.
    /// </summary>
    private bool AppHeld(IReadOnlyList<Rollout> live, string appKey, Guid deviceId, bool first)
    {
        if (live.FirstOrDefault(r => r.Subject.Equals(appKey, StringComparison.OrdinalIgnoreCase)) is not { } r) return false;
        var row = RolloutDevices(r.Id, deviceId).FirstOrDefault();
        if (row is null && !first) return false;
        if (!RolloutTurn(r, row)) return true;
        MarkOffered(r.Id, deviceId);
        return false;
    }

    // ---------- Policies ----------

    private sealed record PolicyHold(long PolicyId, DevicePolicySave? Base);

    private DevicePolicySave? RolloutBase(long rolloutId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT base FROM rollouts WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", rolloutId);
        return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize(json, DevicePolicyJson.Default.DevicePolicySave) : null;
    }

    /// <summary>
    /// After a GPO was saved: when policies roll out in stages, starts a rollout for the devices whose settings it
    /// changes; they keep the GPO as it was (<paramref name="before"/>, null for a new one) until it's their turn.
    /// Undoing a change and switching a GPO off (<paramref name="atOnce"/>) reach every device straight away.
    /// </summary>
    public void StagePolicyChange(long policyId, DevicePolicy? before, string actor, bool atOnce = false)
    {
        lock (_rolloutLock)
        {
            if (GetDevicePolicy(policyId) is not { } after) return;
            var subject = policyId.ToString(CultureInfo.InvariantCulture);
            var live = LiveRollout(RolloutKinds.Policy, subject);
            if (atOnce || after.Status == GpoStatus.Disabled || !GetRolloutSettings().Policies)
            {
                if (live is not null) EndRollout(live.Id, RolloutStates.Replaced, "Changed again, for every device at once.");
                return;
            }
            // While an earlier change is still being tried out, "as it was" is from before that one.
            var trying = live is { Stage: < LastRolloutStage };
            var was = trying ? RolloutBase(live!.Id) : before is null ? null : SaveOf(before);
            var all = ListDevicePolicies();
            var old = WithBase(all, policyId, was);
            var tree = GroupTree();
            var states = ListDevicePolicyStates();
            var reaches = Unscoped(ListDevices).Where(d => !d.Revoked && states.ContainsKey(d.Id)
                && ResolveDevicePolicy(d.Id, all, tree, staged: false).Payload.Hash != ResolveDevicePolicy(d.Id, old, tree, staged: false).Payload.Hash).Select(d => d.Id).ToList();
            StartRollout(RolloutKinds.Policy, subject, after.Name, null, reaches, actor,
                was is null ? null : JsonSerializer.Serialize(was, DevicePolicyJson.Default.DevicePolicySave), live);
        }
    }

    /// <summary>A link that was removed or switched off is gone for devices still on the older version too.</summary>
    private void DropLinkFromRollout(long policyId, string linkKey)
    {
        if (LiveRollout(RolloutKinds.Policy, policyId.ToString(CultureInfo.InvariantCulture)) is not { } live || RolloutBase(live.Id) is not { } was) return;
        Execute("UPDATE rollouts SET base = $b WHERE id = $id", ("$id", live.Id),
            ("$b", JsonSerializer.Serialize(was with { Links = (was.Links ?? []).Where(l => l.Key != linkKey).ToList() }, DevicePolicyJson.Default.DevicePolicySave)));
    }

    /// <summary>The GPOs with one as it was before (or without it, when it's new).</summary>
    private static List<DevicePolicy> WithBase(IReadOnlyList<DevicePolicy> policies, long id, DevicePolicySave? was)
    {
        var list = new List<DevicePolicy>(policies.Count);
        foreach (var p in policies)
        {
            if (p.Id != id) list.Add(p);
            else if (was is not null)
                list.Add(p with
                {
                    Settings = (was.Settings ?? []).Where(kv => kv.Value is not null && Policies.PolicySettings.Normalize(kv.Key, kv.Value) is not null)
                        .ToDictionary(kv => kv.Key, kv => Policies.PolicySettings.Normalize(kv.Key, kv.Value)!, StringComparer.Ordinal),
                    Custom = was.Custom ?? [], Targets = was.Targets ?? [], Status = was.Status ?? GpoStatus.Enabled,
                    Links = (was.Links ?? []).Select(l => l with { Order = p.Linked.FirstOrDefault(x => x.Key == l.Key)?.Order ?? 1000 }).ToList(),
                });
        }
        return list;
    }

    /// <summary>The GPOs as this device has them now: ones being rolled out stay as they were until it's the device's turn.</summary>
    private IReadOnlyList<DevicePolicy> StagedFor(Guid deviceId, IReadOnlyList<DevicePolicy> policies)
    {
        foreach (var r in LiveRollouts(RolloutKinds.Policy))
        {
            var row = RolloutDevices(r.Id, deviceId).FirstOrDefault();
            if (row?.OfferedAt is not null || (row is null && r.Stage >= LastRolloutStage)) continue;
            policies = WithBase(policies, long.Parse(r.Subject, CultureInfo.InvariantCulture), RolloutBase(r.Id));
        }
        return policies;
    }

    /// <summary>At a check-in: gives the device the changed GPOs whose turn it is.</summary>
    public void OfferPolicyRollouts(Guid deviceId)
    {
        foreach (var r in LiveRollouts(RolloutKinds.Policy))
            if (RolloutDevices(r.Id, deviceId).FirstOrDefault() is { OfferedAt: null } row && RolloutTurn(r, row)) MarkOffered(r.Id, deviceId);
    }

    // ---------- How it's going ----------

    /// <summary>How the change went on one device: null while it's too soon to say.</summary>
    private (bool Ok, string? Message)? RolloutOutcome(Rollout r, RolloutDevice d, DeviceSummary pc)
    {
        var now = Time.GetUtcNow();
        var seenSince = d.OfferedAt is { } at && pc.LastSeen > at + RolloutTakesUpTo;
        switch (r.Kind)
        {
            case RolloutKinds.Agent:
                if (!AgentUpdateOffer.IsNewer(r.Subject, pc.AgentVersion)) return (true, null);
                if (seenSince) return (false, $"Still on agent {pc.AgentVersion} after it was sent the update.");
                break;
            case RolloutKinds.App:
                var (kind, id) = SplitAppKey(r.Subject);
                var (catalog, packages) = SentTo(d.DeviceId);
                var sent = kind == AppKinds.Catalog ? catalog.GetValueOrDefault(id) : Guid.TryParse(id, out var pid) ? packages.GetValueOrDefault(pid) : null;
                // It has the app already: nothing will be sent, and nothing needs testing there.
                if (kind == AppKinds.Catalog && sent is null)
                    return GetCatalogApp(id) is { } app && AppPc(d.DeviceId)?.Programs is { } programs && FindProgram(programs, app.ProgramName, app.Platform) is not null ? (true, null) : null;
                if (sent is not { Action: "install" } || (kind == AppKinds.Package && r.Version is { } v && sent.Version != v)) return null;
                if (sent.CommandStatus is "pending" or "sent") return null;   // a job that's never finished fails by itself
                if (sent.ItemStatus == "done" || (sent.ItemStatus is null && sent.CommandStatus == "done")) return (true, null);
                return d.OfferedAt is { } from && sent.At >= from.AddMinutes(-1) ? (false, Explain(sent.Message, sent.CommandStatus)) : null;
            case RolloutKinds.Policy:
                if (d.OfferedAt is null) return null;
                var wanted = ResolveDevicePolicy(d.DeviceId);
                if (GetDevicePolicyState(d.DeviceId) is { Report: { } report } state && state.HeldHash == wanted.Payload.Hash && report.Hash == wanted.Payload.Hash)
                {
                    var mine = wanted.Settings.Where(s => s.PolicyId?.ToString(CultureInfo.InvariantCulture) == r.Subject).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
                    var failed = report.Results.Where(x => x.State == PolicyStates.Failed && mine.Contains(x.Id)).ToList();
                    return failed.Count == 0 ? (true, null)
                        : (false, $"{failed.Count} setting{(failed.Count == 1 ? "" : "s")} failed: {Policies.PolicySettings.Find(failed[0].Id)?.Title ?? "custom value"}{(failed[0].Detail is { } why ? $" ({why})" : "")}");
                }
                if (seenSince) return (false, "It didn't confirm the new settings.");
                break;
        }
        return d.OfferedAt is { } sentAt && now - sentAt > RolloutSilentFor ? (false, "Not heard from since it got this.") : null;
    }

    /// <summary>
    /// Looks at every rollout: notes how devices got on, pauses one with too many failures, and starts the next
    /// stage of one that has worked for long enough. Runs every minute.
    /// </summary>
    public RolloutTick CheckRollouts()
    {
        lock (_rolloutLock)
        {
            var wake = new List<Guid>();
            var paused = new List<Rollout>();
            var live = LiveRollouts();
            if (live.Count == 0) return new(wake, paused);
            var pcs = Unscoped(ListDevices).ToDictionary(d => d.Id);
            foreach (var r in live)
            {
                var rows = RolloutDevices(r.Id).Where(d => pcs.ContainsKey(d.DeviceId)).ToList();
                for (var i = 0; i < rows.Count; i++)
                {
                    var d = rows[i];
                    if (d.Result == "done" || RolloutOutcome(r, d, pcs[d.DeviceId]) is not { } o || (d.OfferedAt is null && !o.Ok)) continue;
                    var result = o.Ok ? "done" : "failed";
                    if (result == d.Result && o.Message == d.Message) continue;
                    var at = Time.GetUtcNow();
                    // Someone may have updated it by hand before its turn: that counts too.
                    rows[i] = d with { Result = result, ResultAt = at, Message = o.Message, OfferedAt = d.OfferedAt ?? at };
                    Execute("""
                        UPDATE rollout_devices SET result = $res, result_at = $now, message = $m, offered_at = COALESCE(offered_at, $now)
                        WHERE rollout_id = $r AND device_id = $d
                        """, ("$r", r.Id), ("$d", d.DeviceId.ToString()), ("$res", result), ("$m", (object?)Clip(o.Message, 300) ?? DBNull.Value), ("$now", Now));
                }
                if (r.State != RolloutStates.Running) continue;

                var given = rows.Where(d => d.OfferedAt is not null).ToList();
                var bad = given.Count(d => d.Result == "failed" && !d.Ignored);
                if (bad > 0 && bad * 100 >= r.Rules.MaxFailPercent * given.Count)
                {
                    var why = $"Failed on {bad} of the {given.Count} device{(given.Count == 1 ? "" : "s")} that got it.";
                    Execute("UPDATE rollouts SET state = 'paused', reason = $r WHERE id = $id", ("$id", r.Id), ("$r", why));
                    Audit("DeviceHaven", "rollout.auto_paused", r.Title, why);
                    paused.Add(r with { State = RolloutStates.Paused, Reason = why });
                    continue;
                }
                if (r.Stage >= LastRolloutStage)
                {
                    if (rows.All(d => d.Result is not null) || (Time.GetUtcNow() - r.StageStartedAt > RolloutLastStage && given.All(d => d.Result is not null)))
                    {
                        EndRollout(r.Id, RolloutStates.Done, null);
                        Audit("DeviceHaven", "rollout.finished", r.Title, $"On {rows.Count(d => d.Result == "done")} of {rows.Count} devices");
                    }
                    continue;
                }
                if (NextStageReady(r, rows, pcs)) wake.AddRange(StartNextStage(r, rows, "DeviceHaven"));
            }
            return new(wake, paused);
        }
    }

    /// <summary>
    /// The next stage starts when everyone who got the change has said how it went, it worked on at least one device
    /// of this stage, the wait has passed, and a device that has it is still checking in after that.
    /// </summary>
    private static bool NextStageReady(Rollout r, IReadOnlyList<RolloutDevice> rows, IReadOnlyDictionary<Guid, DeviceSummary> pcs)
    {
        var stage = rows.Where(d => d.Stage == r.Stage).ToList();
        if (stage.Count == 0) return true;
        if (rows.Any(d => d.OfferedAt is not null && d.Result is null)) return false;
        var worked = stage.Where(d => d.Result == "done").ToList();
        if (worked.Count == 0) return false;
        // Counted from the stage's start for devices that had it already.
        var from = worked.Min(d => d.ResultAt!.Value);
        var until = (from > r.StageStartedAt ? from : r.StageStartedAt).AddHours(r.Rules.WaitHours);
        return worked.Any(d => pcs[d.DeviceId].LastSeen >= until);
    }

    private List<Guid> StartNextStage(Rollout r, IReadOnlyList<RolloutDevice> rows, string actor)
    {
        var next = r.Stage + 1;
        while (next < LastRolloutStage && rows.All(d => d.Stage != next)) next++;   // small fleets have no second stage
        Execute("UPDATE rollouts SET stage = $s, stage_started_at = $now WHERE id = $id", ("$id", r.Id), ("$s", next), ("$now", Now));
        var turn = rows.Where(d => d.Stage > r.Stage && d.Stage <= next && d.OfferedAt is null).Select(d => d.DeviceId).ToList();
        Audit(actor, "rollout.next_stage", r.Title, $"{(next == LastRolloutStage ? "Everyone else" : "Second group")}: {turn.Count} device{(turn.Count == 1 ? "" : "s")}");
        return turn;
    }

    // ---------- What an admin can do ----------

    public bool PauseRollout(long id, string actor)
    {
        lock (_rolloutLock)
        {
            if (GetRollout(id) is not { State: RolloutStates.Running } r) return false;
            Execute("UPDATE rollouts SET state = 'paused', reason = $r WHERE id = $id", ("$id", id), ("$r", $"Paused by {actor}."));
            Audit(actor, "rollout.paused", r.Title, null);
            return true;
        }
    }

    /// <summary>Goes on after a pause. The failures so far no longer count; new ones can pause it again.</summary>
    public bool ResumeRollout(long id, string actor)
    {
        lock (_rolloutLock)
        {
            if (GetRollout(id) is not { State: RolloutStates.Paused } r) return false;
            Execute("UPDATE rollout_devices SET ignored = 1 WHERE rollout_id = $id AND result = 'failed'", ("$id", id));
            Execute("UPDATE rollouts SET state = 'running', reason = NULL WHERE id = $id", ("$id", id));
            Audit(actor, "rollout.resumed", r.Title, null);
            return true;
        }
    }

    /// <summary>Starts the next stage now, or (all) gives it to every device. Returns the devices whose turn it is, or null when it can't.</summary>
    public IReadOnlyList<Guid>? AdvanceRollout(long id, bool all, string actor)
    {
        lock (_rolloutLock)
        {
            if (GetRollout(id) is not { } r || !r.Live || r.Stage >= LastRolloutStage && r.State == RolloutStates.Running) return null;
            if (r.State == RolloutStates.Paused) ResumeRollout(id, actor);
            if (r.Stage >= LastRolloutStage) return RolloutDevices(id).Where(d => d.OfferedAt is null).Select(d => d.DeviceId).ToList();
            var rows = RolloutDevices(id);
            return StartNextStage(all ? r with { Stage = LastRolloutStage - 1 } : r, all ? rows.Select(d => d with { Stage = Math.Max(d.Stage, LastRolloutStage) }).ToList() : rows, actor);
        }
    }
}
