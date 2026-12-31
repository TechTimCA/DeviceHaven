using System.Text.Json;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Data;

/// <summary>How an app is assigned (like Intune).</summary>
public static class AppIntents
{
    /// <summary>Installs by itself, and again if someone removes it.</summary>
    public const string Required = "required";
    /// <summary>Shows in the DeviceHaven app on the PC; people install it when they want.</summary>
    public const string Available = "available";
    /// <summary>Removed, and kept off.</summary>
    public const string Uninstall = "uninstall";
    /// <summary>Never gets any of the above.</summary>
    public const string Excluded = "excluded";
    /// <summary>Required and Uninstall met at the same level on one PC (through two smart groups, say): nothing is done.</summary>
    public const string Conflict = "conflict";

    public static readonly IReadOnlyList<string> All = [Required, Available, Uninstall, Excluded];
}

/// <summary>Who an assignment is for.</summary>
public static class AppTargetKinds
{
    public const string Every = "every";
    public const string Group = "group";
    public const string Smart = "smart";
    public const string Device = "device";

    public static readonly IReadOnlyList<string> All = [Every, Group, Smart, Device];
}

/// <summary>One assignment as stored. Target is "" for every PC, a group or smart group id, or a PC's id.</summary>
public sealed record AppAssignmentRow(string AppKey, string Kind, string Target, string Intent, string? Category, DateTimeOffset At, string By);

/// <summary>An assignment as the console sends it.</summary>
public sealed record AppAssignmentInput(string? Intent, string? Kind, string? Target, string? Category);

/// <summary>What one PC gets from one app, and which assignment decided it.</summary>
public sealed record EffectiveApp(string AppKey, string Intent, string From, string? Category);

/// <summary>
/// Works out what each PC gets from the assignments. When two meet on one PC: Excluded wins; then a PC beats its
/// group, its group (and its smart groups) beat the groups above it, and those beat Every PC; at the same level
/// Required beats Uninstall and Available, and Uninstall beats Available, except that Required and Uninstall at
/// the same level is a conflict and nothing is done.
/// </summary>
public sealed class AppResolver
{
    private readonly GroupTree _tree;
    private readonly IReadOnlyDictionary<long, HashSet<Guid>> _smart;
    private readonly ILookup<string, AppAssignmentRow> _byApp;

    public AppResolver(GroupTree tree, IReadOnlyDictionary<long, HashSet<Guid>> smartMembers, IEnumerable<AppAssignmentRow> rows)
    {
        _tree = tree;
        _smart = smartMembers;
        _byApp = rows.ToLookup(r => r.AppKey, StringComparer.OrdinalIgnoreCase);
    }

    public IEnumerable<string> Apps => _byApp.Select(g => g.Key);

    public IEnumerable<AppAssignmentRow> RowsFor(string appKey) => _byApp[appKey];

    /// <summary>What every assigned app does on this PC (excluded and unassigned apps are left out).</summary>
    public IReadOnlyList<EffectiveApp> For(Guid deviceId, long groupId) =>
        _byApp.Select(g => For(g.Key, deviceId, groupId)).OfType<EffectiveApp>().ToList();

    public EffectiveApp? For(string appKey, Guid deviceId, long groupId)
    {
        var path = _tree.PathTo(groupId).ToList();   // top level first, the PC's own group last
        var matches = new List<(int Level, AppAssignmentRow Row, string From)>();
        foreach (var row in _byApp[appKey])
        {
            switch (row.Kind)
            {
                case AppTargetKinds.Device when Guid.TryParse(row.Target, out var d) && d == deviceId:
                    matches.Add((0, row, "this PC"));
                    break;
                case AppTargetKinds.Group when long.TryParse(row.Target, out var g) && path.Contains(g):
                    var name = _tree.Get(g)?.Name ?? "a group";
                    matches.Add((path.Count - path.IndexOf(g), row, g == groupId ? $"the {name} group" : $"the {name} group (above this PC's group)"));
                    break;
                case AppTargetKinds.Smart when long.TryParse(row.Target, out var s) && _smart.TryGetValue(s, out var members) && members.Contains(deviceId):
                    matches.Add((1, row, $"the {_tree.SmartName(s)} smart group"));
                    break;
                case AppTargetKinds.Every:
                    matches.Add((int.MaxValue, row, "Every PC"));
                    break;
            }
        }
        if (matches.Count == 0) return null;
        if (matches.FirstOrDefault(m => m.Row.Intent == AppIntents.Excluded) is { Row: not null } excluded)
            return new EffectiveApp(appKey, AppIntents.Excluded, excluded.From, null);
        var level = matches.Min(m => m.Level);
        var here = matches.Where(m => m.Level == level).ToList();
        (int, AppAssignmentRow, string)? Pick(string intent) => here.FirstOrDefault(m => m.Row.Intent == intent) is { Row: not null } m ? m : null;
        var required = Pick(AppIntents.Required);
        var uninstall = Pick(AppIntents.Uninstall);
        if (required is { } r && uninstall is { } u)
            return new EffectiveApp(appKey, AppIntents.Conflict, $"{r.Item3} and {u.Item3}", null);
        if ((required ?? uninstall ?? Pick(AppIntents.Available)) is not { } win) return null;
        // Available apps take the portal category from whichever Available assignment names one.
        var category = here.Where(m => m.Row.Intent == AppIntents.Available).Select(m => m.Row.Category).FirstOrDefault(c => c is not null)
            ?? matches.Where(m => m.Row.Intent == AppIntents.Available).Select(m => m.Row.Category).FirstOrDefault(c => c is not null);
        return new EffectiveApp(appKey, win.Item2.Intent, win.Item3, category);
    }

    /// <summary>The PCs an assignment covers (before the who-wins rules), for "Includes" in the console.</summary>
    public int Covers(AppAssignmentRow row, IReadOnlyCollection<(Guid Id, long GroupId)> pcs) => row.Kind switch
    {
        AppTargetKinds.Every => pcs.Count,
        AppTargetKinds.Device => pcs.Count(p => p.Id.ToString().Equals(row.Target, StringComparison.OrdinalIgnoreCase)),
        AppTargetKinds.Smart => long.TryParse(row.Target, out var s) && _smart.TryGetValue(s, out var m) ? pcs.Count(p => m.Contains(p.Id)) : 0,
        AppTargetKinds.Group => long.TryParse(row.Target, out var g) ? pcs.Count(p => _tree.IsWithin(p.GroupId, g)) : 0,
        _ => 0,
    };
}

public sealed partial class Store
{
    public static string CatalogKey(string wingetId) => $"{AppKinds.Catalog}/{wingetId}";
    public static string PackageKey(Guid id) => $"{AppKinds.Package}/{id}";

    /// <summary>The id a package has in the DeviceHaven app on the PC (a valid winget-style id, so older agents pass it on).</summary>
    public static string PortalPackageId(Guid id) => $"DeviceHaven.Package.{id:N}";

    public static Guid? PackageFromPortalId(string id) =>
        id.StartsWith("DeviceHaven.Package.", StringComparison.OrdinalIgnoreCase) && Guid.TryParseExact(id["DeviceHaven.Package.".Length..], "N", out var g) ? g : null;

    public IReadOnlyList<AppAssignmentRow> ListAppAssignments(string? appKey = null)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT app_key, kind, target, intent, category, added_at, added_by FROM app_assignments"
            + (appKey is null ? "" : " WHERE app_key = $k") + " ORDER BY app_key, added_at";
        if (appKey is not null) cmd.Parameters.AddWithValue("$k", appKey);
        using var r = cmd.ExecuteReader();
        var list = new List<AppAssignmentRow>();
        while (r.Read())
            list.Add(new AppAssignmentRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4),
                ParseDate(r, 5)!.Value, r.GetString(6)));
        return list;
    }

    public AppResolver AppResolver() => new(GroupTree(), SmartMembership(), ListAppAssignments());

    /// <summary>What every assigned app does on one PC.</summary>
    public IReadOnlyList<EffectiveApp> EffectiveAppsFor(Guid deviceId) => AppResolver().For(deviceId, DeviceGroupId(deviceId));

    private long DeviceGroupId(Guid deviceId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(group_id, 1) FROM devices WHERE id = $d";
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        return cmd.ExecuteScalar() is long g ? g : DefaultGroupId;
    }

    /// <summary>A target's name for the console and the audit log.</summary>
    internal string AssignmentTargetName(string kind, string target, GroupTree tree) => kind switch
    {
        AppTargetKinds.Every => "Every PC",
        AppTargetKinds.Group => long.TryParse(target, out var g) ? tree.Get(g)?.Name ?? "(deleted group)" : "(deleted group)",
        AppTargetKinds.Smart => long.TryParse(target, out var s) ? tree.SmartName(s) : "(deleted smart group)",
        AppTargetKinds.Device => Guid.TryParse(target, out var d) ? DeviceHostname(d) ?? "(removed PC)" : "(removed PC)",
        _ => target,
    };

    private string? DeviceHostname(Guid id)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT hostname FROM devices WHERE id = $d AND revoked = 0";
        cmd.Parameters.AddWithValue("$d", id.ToString());
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>
    /// Replaces an app's assignments. The error says what's wrong. Technicians limited to some groups can only
    /// assign to those groups and their PCs; assignments they can't see are kept as they are.
    /// </summary>
    public string? SetAppAssignments(string appKey, IReadOnlyList<AppAssignmentInput> wanted, string actor, string? defaultCategory = null)
    {
        if (wanted.Count > 200) return "An app can have up to 200 assignments.";
        var tree = GroupTree();
        var smart = ListSmartGroups().Select(g => g.Id).ToHashSet();
        var scope = Scope;
        var clean = new List<(string Kind, string Target, string Intent, string? Category)>();
        foreach (var a in wanted)
        {
            var intent = a.Intent?.Trim().ToLowerInvariant() ?? "";
            var kind = a.Kind?.Trim().ToLowerInvariant() ?? "";
            if (!AppIntents.All.Contains(intent)) return "Pick Required, Available, Uninstall or Excluded for each assignment.";
            if (intent == AppIntents.Available && MacApps.IsId(SplitAppKey(appKey).Id)) return "Macs don't have the DeviceHaven app yet, so nobody could pick it there. Use Required, or install it from here.";
            if (!AppTargetKinds.All.Contains(kind)) return "Pick a group, smart group, PC or Every PC for each assignment.";
            var target = (a.Target ?? "").Trim();
            switch (kind)
            {
                case AppTargetKinds.Every:
                    target = "";
                    if (scope is not null) return "Only full admins can assign apps to every PC.";
                    break;
                case AppTargetKinds.Group:
                    if (!long.TryParse(target, out var g) || tree.Get(g) is null) return "One of the groups no longer exists.";
                    if (!GroupInScope(g)) return "You can only assign apps to your own groups and their PCs.";
                    target = g.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    break;
                case AppTargetKinds.Smart:
                    if (!long.TryParse(target, out var s) || !smart.Contains(s)) return "One of the smart groups no longer exists.";
                    if (scope is not null) return "Only full admins can assign apps to smart groups.";
                    target = s.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    break;
                case AppTargetKinds.Device:
                    if (!Guid.TryParse(target, out var d) || DeviceHostname(d) is null) return "One of the PCs is no longer enrolled.";
                    if (!InScope(d)) return "You can only assign apps to your own groups and their PCs.";
                    target = d.ToString();
                    break;
            }
            if (clean.Any(x => x.Kind == kind && x.Target.Equals(target, StringComparison.OrdinalIgnoreCase)))
                return $"{AssignmentTargetName(kind, target, tree)} is listed twice. Each group, smart group or PC can have one assignment per app.";
            var category = intent == AppIntents.Available ? Clip(a.Category?.Trim() is { Length: > 0 } cat ? cat : defaultCategory, 40) : null;
            clean.Add((kind, target, intent, category));
        }

        var existing = ListAppAssignments(appKey);
        bool Visible(string kind, string target) => scope is null
            || (kind == AppTargetKinds.Group && long.TryParse(target, out var g) && GroupInScope(g))
            || (kind == AppTargetKinds.Device && Guid.TryParse(target, out var d) && InScope(d));
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        foreach (var old in existing.Where(o => Visible(o.Kind, o.Target)))
        {
            using var del = c.CreateCommand();
            del.Transaction = tx;
            del.CommandText = "DELETE FROM app_assignments WHERE app_key = $k AND kind = $kind AND target = $t";
            del.Parameters.AddWithValue("$k", appKey);
            del.Parameters.AddWithValue("$kind", old.Kind);
            del.Parameters.AddWithValue("$t", old.Target);
            del.ExecuteNonQuery();
        }
        foreach (var a in clean)
        {
            var before = existing.FirstOrDefault(o => o.Kind == a.Kind && o.Target.Equals(a.Target, StringComparison.OrdinalIgnoreCase) && o.Intent == a.Intent);
            using var add = c.CreateCommand();
            add.Transaction = tx;
            add.CommandText = """
                INSERT INTO app_assignments (app_key, kind, target, intent, category, added_at, added_by) VALUES ($k, $kind, $t, $i, $cat, $at, $by)
                ON CONFLICT (app_key, kind, target) DO UPDATE SET intent = $i, category = $cat
                """;
            add.Parameters.AddWithValue("$k", appKey);
            add.Parameters.AddWithValue("$kind", a.Kind);
            add.Parameters.AddWithValue("$t", a.Target);
            add.Parameters.AddWithValue("$i", a.Intent);
            add.Parameters.AddWithValue("$cat", (object?)a.Category ?? DBNull.Value);
            add.Parameters.AddWithValue("$at", before?.At.ToString("O", System.Globalization.CultureInfo.InvariantCulture) ?? Now);
            add.Parameters.AddWithValue("$by", before?.By ?? actor);
            add.ExecuteNonQuery();
        }
        tx.Commit();
        return null;
    }

    /// <summary>Puts one assignment in place (or changes its intent), keeping the app's others. For the older self-service switch and package groups.</summary>
    internal void PutAppAssignment(string appKey, string kind, string target, string intent, string actor) =>
        Execute("""
            INSERT INTO app_assignments (app_key, kind, target, intent, added_at, added_by) VALUES ($k, $kind, $t, $i, $now, $by)
            ON CONFLICT (app_key, kind, target) DO UPDATE SET intent = $i
            """, ("$k", appKey), ("$kind", kind), ("$t", target), ("$i", intent), ("$now", Now), ("$by", actor));

    internal void RemoveAppAssignments(string appKey) => Execute("DELETE FROM app_assignments WHERE app_key = $k", ("$k", appKey));

    // ---------- On each PC ----------

    private sealed record PcApps(Guid Id, string Hostname, long GroupId, DateTimeOffset? InventoryAt, IReadOnlyList<InstalledApp>? Programs, string Platform);

    private PcApps? AppPc(Guid deviceId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, hostname, COALESCE(group_id, 1), inventory_at, inventory_json, " + PlatformSql + " FROM devices WHERE id = $d AND revoked = 0 AND " + TakesApps;
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        InventorySnapshot? inventory = null;
        if (!r.IsDBNull(4))
        {
            try { inventory = JsonSerializer.Deserialize(r.GetString(4), ProtocolJson.Default.InventorySnapshot); }
            catch (JsonException) { }
        }
        return new PcApps(deviceId, r.GetString(1), r.GetInt64(2), ParseDate(r, 3), inventory?.Apps, r.GetString(5));
    }

    /// <summary>The last install or removal sent to one PC for each catalog app (by winget id) and package (by id).</summary>
    private (Dictionary<string, Sent> Catalog, Dictionary<Guid, Sent> Packages) SentTo(Guid deviceId)
    {
        var catalog = new Dictionary<string, Sent>(StringComparer.OrdinalIgnoreCase);
        var packages = new Dictionary<Guid, Sent>();
        using var c = Db.Open();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                SELECT x.app_id, x.action, c.status, x.status, COALESCE(x.message, c.result), x.at, c.completed_at, c.created_by
                FROM app_deployments x JOIN commands c ON c.id = x.command_id WHERE x.device_id = $d
                """;
            cmd.Parameters.AddWithValue("$d", deviceId.ToString());
            using var r = cmd.ExecuteReader();
            while (r.Read())
                catalog[r.GetString(0)] = new Sent(deviceId, r.GetString(1), "", r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                    r.IsDBNull(4) ? null : r.GetString(4), ParseDate(r, 5)!.Value, ParseDate(r, 6), r.GetString(7));
        }
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                SELECT x.package_id, x.action, x.version, c.status, c.result, x.at, c.completed_at, c.created_by
                FROM package_deployments x JOIN commands c ON c.id = x.command_id WHERE x.device_id = $d
                """;
            cmd.Parameters.AddWithValue("$d", deviceId.ToString());
            using var r = cmd.ExecuteReader();
            while (r.Read())
                packages[Guid.Parse(r.GetString(0))] = new Sent(deviceId, r.GetString(1), r.GetString(2), r.GetString(3), null,
                    r.IsDBNull(4) ? null : r.GetString(4), ParseDate(r, 5)!.Value, ParseDate(r, 6), r.GetString(7));
        }
        return (catalog, packages);
    }

    /// <summary>How long before a failed Required install or Uninstall is tried again by itself.</summary>
    public static readonly TimeSpan AssignmentRetryAfter = TimeSpan.FromHours(12);

    /// <summary>How long before an app someone removed (or put back) is installed (or removed) again.</summary>
    public static readonly TimeSpan AssignmentRepairAfter = TimeSpan.FromHours(24);

    /// <summary>
    /// What the assignment needs sent to the PC now: "install", "uninstall" or null (nothing). Required installs it
    /// when it was never sent, was removed by an assignment, failed a while ago, or (for a package) is an older
    /// version; and again when the PC's programs show it gone a day after it was installed. Uninstall is the reverse.
    /// </summary>
    internal static string? AssignmentAction(string intent, Sent? sent, bool found, bool versionChanged, DateTimeOffset? inventoryAt, DateTimeOffset now)
    {
        var busy = sent is { CommandStatus: "pending" or "sent" };
        var worked = sent is not null && !busy && (sent.ItemStatus == "done" || (sent.ItemStatus is null && sent.CommandStatus == "done"));
        // Has the PC reported its programs since this finished (so "found" reflects it)?
        bool Reported() => sent is not null && inventoryAt is { } inv && inv > (sent.CompletedAt ?? sent.At).AddMinutes(5);
        var stale = sent is not null && now - sent.At > AssignmentRetryAfter;
        var old = sent is not null && now - sent.At > AssignmentRepairAfter;
        if (intent == AppIntents.Required)
        {
            if (sent is null) return found && !versionChanged ? null : "install";
            if (sent.Action == "uninstall") return "install";
            if (busy) return null;
            if (versionChanged) return "install";
            if (!worked) return found ? null : stale ? "install" : null;
            return !found && Reported() && old ? "install" : null;
        }
        if (intent == AppIntents.Uninstall)
        {
            if (sent is null) return found ? "uninstall" : null;
            if (sent.Action == "install") return busy || worked || found ? "uninstall" : null;
            if (busy) return null;
            if (!worked) return found && stale ? "uninstall" : null;
            return found && Reported() && old ? "uninstall" : null;
        }
        return null;
    }

    /// <summary>
    /// Sends what this PC's Required and Uninstall assignments call for. Called at every check-in, so PCs that join
    /// a group, new versions and removed apps are picked up without anyone clicking anything.
    /// </summary>
    public void EnforceAppAssignments(Guid deviceId)
    {
        if (AppPc(deviceId) is not { } pc) return;
        var effective = AppResolver().For(deviceId, pc.GroupId).Where(e => e.Intent is AppIntents.Required or AppIntents.Uninstall).ToList();
        if (effective.Count == 0) return;
        var (sentApps, sentPackages) = SentTo(deviceId);
        var catalog = CatalogById();
        var now = Time.GetUtcNow();
        var programs = pc.Programs ?? [];
        var known = pc.Programs is not null;
        var rollouts = LiveRollouts(RolloutKinds.App);
        var install = new List<CatalogEntry>();
        var remove = new List<CatalogEntry>();
        foreach (var e in effective)
        {
            var (kind, id) = SplitAppKey(e.AppKey);
            if (PlatformOf(kind, id) != pc.Platform) continue;   // a Mac app on a Windows PC, or the other way around
            if (kind == AppKinds.Catalog && catalog.TryGetValue(id, out var app))
            {
                var found = known && FindProgram(programs, app.ProgramName, pc.Platform) is not null;
                // Without a program list yet, don't remove anything; install what was never sent.
                if (!known && e.Intent == AppIntents.Uninstall) continue;
                switch (AssignmentAction(e.Intent, sentApps.GetValueOrDefault(app.Id), found, false, pc.InventoryAt, now))
                {
                    case "install" when AppHeld(rollouts, e.AppKey, deviceId, !sentApps.ContainsKey(app.Id)): break;   // not its turn in the rollout yet
                    case "install": install.Add(app); break;
                    case "uninstall": remove.Add(app); break;
                }
            }
            else if (kind == AppKinds.Package && Guid.TryParse(id, out var pid) && GetPackage(pid) is { } package)
            {
                var sent = sentPackages.GetValueOrDefault(pid);
                var found = known && FindProgram(programs, package.DetectName ?? package.Name) is not null;
                if (!known && e.Intent == AppIntents.Uninstall) continue;
                var versionChanged = sent is { Action: "install" } && sent.Version != package.Version;
                if (sent is null && e.Intent == AppIntents.Required) versionChanged = true;   // as before: send the approved version once
                switch (AssignmentAction(e.Intent, sent, found, versionChanged, pc.InventoryAt, now))
                {
                    case "install" when AppHeld(rollouts, e.AppKey, deviceId, versionChanged): break;
                    case "install": QueuePackageJob(package, install: true, [deviceId], "app assignment"); break;
                    case "uninstall": QueuePackageJob(package, install: false, [deviceId], "app assignment"); break;
                }
            }
        }
        if (install.Count > 0) QueueAppJob(CommandKinds.InstallApps, install, [deviceId], "app assignment");
        if (remove.Count > 0) QueueAppJob(CommandKinds.UninstallApps, remove, [deviceId], "app assignment");
    }

    private Dictionary<string, CatalogEntry> CatalogById() =>
        ListCatalog().GroupBy(a => a.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    /// <summary>The computers an app is for: your own installers and winget apps are for Windows.</summary>
    internal static string PlatformOf(string kind, string id) => kind == AppKinds.Catalog ? MacApps.PlatformOf(id) : AgentPlatforms.Windows;

    internal static (string Kind, string Id) SplitAppKey(string key)
    {
        var slash = key.IndexOf('/', StringComparison.Ordinal);
        return slash < 0 ? ("", key) : (key[..slash], key[(slash + 1)..]);
    }

    /// <summary>
    /// The apps for the Apps page of the DeviceHaven app on this PC: what's Available to it, and what's Required,
    /// with where each stands there. <paramref name="library"/> gives a catalog app's category and version.
    /// </summary>
    public IReadOnlyList<PortalApp> PortalAppsFor(Guid deviceId, Func<string, (string? Category, string? Version)>? library = null)
    {
        if (AppPc(deviceId) is not { } pc) return [];
        var effective = AppResolver().For(deviceId, pc.GroupId).Where(e => e.Intent is AppIntents.Required or AppIntents.Available).ToList();
        if (effective.Count == 0) return [];
        var (sentApps, sentPackages) = SentTo(deviceId);
        var catalog = CatalogById();
        var facts = new PcFacts(pc.Id, pc.Hostname, pc.GroupId, null, null, pc.Programs ?? [], pc.Platform);
        var list = new List<PortalApp>();
        foreach (var e in effective)
        {
            var (kind, id) = SplitAppKey(e.AppKey);
            if (PlatformOf(kind, id) != pc.Platform) continue;
            if (kind == AppKinds.Catalog && catalog.TryGetValue(id, out var app))
            {
                var status = PortalStatus(facts, sentApps.GetValueOrDefault(app.Id), app.ProgramName);
                var (category, version) = library?.Invoke(app.Id) ?? (null, null);
                list.Add(new PortalApp(app.Id, app.Name, app.Publisher, e.Category ?? category, version, e.Intent, status.Status, status.Detail, status.Version));
            }
            else if (kind == AppKinds.Package && Guid.TryParse(id, out var pid) && GetPackage(pid) is { } package)
            {
                var status = PortalStatus(facts, sentPackages.GetValueOrDefault(pid), package.DetectName ?? package.Name);
                list.Add(new PortalApp(PortalPackageId(pid), package.Name, null, e.Category, package.Version, e.Intent, status.Status, status.Detail, status.Version));
            }
        }
        return list.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).Take(300).ToList();
    }

    private static (string? Status, string? Detail, string? Version) PortalStatus(PcFacts pc, Sent? sent, string programName)
    {
        var sentTo = new Dictionary<Guid, Sent>();
        if (sent is not null) sentTo[pc.Id] = sent;
        var saved = CurrentScope.Value;
        CurrentScope.Value = null;
        try
        {
            if (Statuses([pc], sentTo, programName, null) is not [var s, ..]) return (null, null, null);
            return s.Status switch
            {
                AppStatuses.Installed => ("installed", null, s.Version),
                AppStatuses.Pending or AppStatuses.Working => sent?.Action == "uninstall" ? (null, null, null) : ("installing", null, null),
                AppStatuses.Failed => ("failed", s.Detail, null),
                _ => (null, null, null),
            };
        }
        finally { CurrentScope.Value = saved; }
    }

    /// <summary>What people on this PC may install themselves (for the older tray menu, and to check requests).</summary>
    public IReadOnlyList<CatalogApp> SelfServiceAppsFor(Guid deviceId)
    {
        var list = new List<CatalogApp>();
        if (AppPc(deviceId)?.Platform is not { } platform) return list;
        var catalog = CatalogById();
        foreach (var e in EffectiveAppsFor(deviceId).Where(e => e.Intent == AppIntents.Available))
        {
            var (kind, id) = SplitAppKey(e.AppKey);
            if (PlatformOf(kind, id) != platform) continue;
            if (kind == AppKinds.Catalog && catalog.TryGetValue(id, out var app)) list.Add(new CatalogApp(app.Id, app.Name));
            else if (kind == AppKinds.Package && Guid.TryParse(id, out var pid) && GetPackage(pid) is { } package) list.Add(new CatalogApp(PortalPackageId(pid), package.Name));
        }
        return list.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).Take(100).ToList();
    }
}
