using System.Text.Json;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Data;

/// <summary>
/// One of an app's assignments: who (Kind every, group, smart or device, with its Id), their name, how many PCs it
/// covers before the who-wins rules, and for Available, the category on the PC's Apps page.
/// </summary>
public sealed record AppTarget(string Kind, string? Id, string Name, int Pcs = 0, string? Category = null);

/// <summary>How many PCs have an app, failed it, are still getting it, or had it removed.</summary>
public sealed record AppCounts(int Installed, int Failed, int Pending, int Removed);

/// <summary>
/// One app you manage, whichever way it installs. A catalog app (from the app library) is "Always latest":
/// PCs install the newest version with winget. A package is "an approved version": your server keeps the
/// installer and PCs get exactly that version.
/// </summary>
public sealed record ManagedApp(
    string Key,
    string Kind,
    string Name,
    string? Publisher,
    string KeepsCurrent,
    string? Version,
    string? WingetId,
    Guid? PackageId,
    IReadOnlyList<AppTarget> Required,
    IReadOnlyList<AppTarget> Available,
    AppCounts Counts,
    DateTimeOffset AddedAt,
    string AddedBy,
    IReadOnlyList<AppTarget>? Uninstall = null,
    IReadOnlyList<AppTarget>? Excluded = null,
    string Platform = AgentPlatforms.Windows);

/// <summary>Where an app stands on one PC, in words.</summary>
public sealed record AppDeviceStatus(
    Guid DeviceId,
    string Hostname,
    string? User,
    string Status,
    string? Version,
    string? Detail,
    DateTimeOffset? At,
    string? By,
    bool Online);

public static class AppKinds
{
    public const string Catalog = "catalog";
    public const string Package = "package";
}

public static class AppStatuses
{
    public const string Installed = "installed";
    public const string Failed = "failed";
    public const string Pending = "pending";
    public const string Working = "working";
    public const string Removed = "removed";
    public const string RemoveFailed = "remove-failed";
}

public sealed partial class Store
{
    private sealed record PcFacts(Guid Id, string Hostname, long GroupId, DateTimeOffset? LastSeen, string? User, IReadOnlyList<InstalledApp> Programs, string Platform);

    internal sealed record Sent(Guid DeviceId, string Action, string Version, string CommandStatus, string? ItemStatus, string? Message,
        DateTimeOffset At, DateTimeOffset? CompletedAt, string By);

    /// <summary>Every app you manage: catalog apps and packages, in one list.</summary>
    public IReadOnlyList<ManagedApp> ListApps(Func<string, string?>? newestVersion = null)
    {
        var pcs = AppPcs();
        var tree = GroupTree();
        var resolver = AppResolver();
        var list = new List<ManagedApp>();
        foreach (var a in ListCatalog())
            list.Add(CatalogApp(a, pcs, newestVersion, tree, resolver));
        foreach (var p in ListPackages())
            list.Add(PackageApp(p, pcs, tree, resolver));
        return list.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public (ManagedApp App, IReadOnlyList<AppDeviceStatus> Devices)? GetCatalogAppStatus(string id, Func<string, string?>? newestVersion = null)
    {
        if (GetCatalogApp(id) is not { } entry) return null;
        var pcs = AppPcs();
        var tree = GroupTree();
        var resolver = AppResolver();
        return (CatalogApp(entry, pcs, newestVersion, tree, resolver), CatalogDevices(entry, pcs, resolver));
    }

    public (ManagedApp App, IReadOnlyList<AppDeviceStatus> Devices)? GetPackageAppStatus(Guid id)
    {
        if (GetPackage(id) is not { } package) return null;
        var pcs = AppPcs();
        var tree = GroupTree();
        var resolver = AppResolver();
        return (PackageApp(package, pcs, tree, resolver), PackageDevices(package, pcs, resolver));
    }

    private ManagedApp CatalogApp(CatalogEntry a, IReadOnlyList<PcFacts> pcs, Func<string, string?>? newestVersion, GroupTree tree, AppResolver resolver)
    {
        pcs = pcs.Where(p => p.Platform == a.Platform).ToList();
        var devices = CatalogDevices(a, pcs, resolver);
        var t = Targets(CatalogKey(a.Id), pcs, tree, resolver);
        return new ManagedApp(CatalogKey(a.Id), AppKinds.Catalog, a.Name, a.Publisher, "latest", newestVersion?.Invoke(a.Id), a.Id, null,
            t[AppIntents.Required], t[AppIntents.Available], Count(devices), a.AddedAt, a.AddedBy, t[AppIntents.Uninstall], t[AppIntents.Excluded], a.Platform);
    }

    private ManagedApp PackageApp(SoftwarePackage p, IReadOnlyList<PcFacts> pcs, GroupTree tree, AppResolver resolver)
    {
        pcs = pcs.Where(x => x.Platform == AgentPlatforms.Windows).ToList();
        var devices = PackageDevices(p, pcs, resolver);
        var t = Targets(PackageKey(p.Id), pcs, tree, resolver);
        return new ManagedApp(PackageKey(p.Id), AppKinds.Package, p.Name, null, "approved", p.Version, null, p.Id,
            t[AppIntents.Required], t[AppIntents.Available], Count(devices), p.AddedAt, p.AddedBy, t[AppIntents.Uninstall], t[AppIntents.Excluded]);
    }

    /// <summary>An app's assignments by intent, with names and how many PCs each covers (counting only PCs the viewer can see).</summary>
    private Dictionary<string, List<AppTarget>> Targets(string appKey, IReadOnlyList<PcFacts> pcs, GroupTree tree, AppResolver resolver)
    {
        var visible = pcs.Where(p => InScope(p.Id)).Select(p => (p.Id, p.GroupId)).ToList();
        var byIntent = AppIntents.All.ToDictionary(i => i, _ => new List<AppTarget>());
        foreach (var row in resolver.RowsFor(appKey))
            if (byIntent.TryGetValue(row.Intent, out var list))
                list.Add(new AppTarget(row.Kind, row.Kind == AppTargetKinds.Every ? null : row.Target, AssignmentTargetName(row.Kind, row.Target, tree),
                    resolver.Covers(row, visible), row.Category));
        foreach (var list in byIntent.Values)
            list.Sort((x, y) => (x.Kind == AppTargetKinds.Every ? 0 : 1).CompareTo(y.Kind == AppTargetKinds.Every ? 0 : 1) is var k and not 0 ? k
                : StringComparer.OrdinalIgnoreCase.Compare(x.Name, y.Name));
        return byIntent;
    }

    private static AppCounts Count(IReadOnlyList<AppDeviceStatus> devices) => new(
        devices.Count(d => d.Status == AppStatuses.Installed),
        devices.Count(d => d.Status is AppStatuses.Failed or AppStatuses.RemoveFailed),
        devices.Count(d => d.Status is AppStatuses.Pending or AppStatuses.Working),
        devices.Count(d => d.Status == AppStatuses.Removed));

    private IReadOnlyList<AppDeviceStatus> CatalogDevices(CatalogEntry app, IReadOnlyList<PcFacts> pcs, AppResolver resolver)
    {
        var sent = new Dictionary<Guid, Sent>();
        using (var c = Db.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                SELECT x.device_id, x.action, c.status, x.status, COALESCE(x.message, c.result), x.at, c.completed_at, c.created_by
                FROM app_deployments x JOIN commands c ON c.id = x.command_id
                WHERE x.app_id = $a
                """;
            cmd.Parameters.AddWithValue("$a", app.Id);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                sent[Guid.Parse(r.GetString(0))] = new Sent(Guid.Parse(r.GetString(0)), r.GetString(1), "", r.GetString(2),
                    r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), ParseDate(r, 5)!.Value, ParseDate(r, 6), r.GetString(7));
        }
        return Statuses(pcs.Where(p => p.Platform == app.Platform).ToList(), sent, app.ProgramName, pc => resolver.For(CatalogKey(app.Id), pc.Id, pc.GroupId));
    }

    private IReadOnlyList<AppDeviceStatus> PackageDevices(SoftwarePackage package, IReadOnlyList<PcFacts> pcs, AppResolver resolver)
    {
        var sent = new Dictionary<Guid, Sent>();
        using (var c = Db.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                SELECT x.device_id, x.action, x.version, c.status, c.result, x.at, c.completed_at, c.created_by
                FROM package_deployments x JOIN commands c ON c.id = x.command_id
                WHERE x.package_id = $p
                """;
            cmd.Parameters.AddWithValue("$p", package.Id.ToString());
            using var r = cmd.ExecuteReader();
            while (r.Read())
                sent[Guid.Parse(r.GetString(0))] = new Sent(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetString(3), null,
                    r.IsDBNull(4) ? null : r.GetString(4), ParseDate(r, 5)!.Value, ParseDate(r, 6), r.GetString(7));
        }
        return Statuses(pcs.Where(p => p.Platform == AgentPlatforms.Windows).ToList(), sent, package.DetectName ?? package.Name, pc => resolver.For(PackageKey(package.Id), pc.Id, pc.GroupId));
    }

    private static IReadOnlyList<AppDeviceStatus> Statuses(IReadOnlyList<PcFacts> pcs, IReadOnlyDictionary<Guid, Sent> sent, string programName,
        Func<PcFacts, EffectiveApp?>? assigned)
    {
        var now = DateTimeOffset.UtcNow;
        var list = new List<AppDeviceStatus>();
        foreach (var pc in pcs)
        {
            if (!InScope(pc.Id)) continue;
            var online = pc.LastSeen is { } seen && now - seen < TimeSpan.FromMinutes(10);
            var found = FindProgram(pc.Programs, programName, pc.Platform);
            if (sent.TryGetValue(pc.Id, out var s))
            {
                var install = s.Action == "install";
                var (status, detail) = (s.CommandStatus, s.ItemStatus) switch
                {
                    ("pending", _) => (AppStatuses.Pending, online ? "Sent; the PC picks it up within a minute." : "The PC is offline. It gets this when it next connects."),
                    ("sent", _) => (AppStatuses.Working, install ? "Installing now." : "Removing now."),
                    (_, "done") or ("done", null) => (install ? AppStatuses.Installed : AppStatuses.Removed, s.Message),
                    _ => (install ? AppStatuses.Failed : AppStatuses.RemoveFailed, Explain(s.Message, s.CommandStatus)),
                };
                // A failed install of something that is there anyway (an older or newer copy) still counts as installed.
                if (status == AppStatuses.Failed && found is not null)
                    (status, detail) = (AppStatuses.Installed, $"The last install reported a problem, but {found.Name} {found.Version} is on the PC. ({Explain(s.Message, s.CommandStatus)})");
                var version = status == AppStatuses.Installed ? found?.Version ?? (s.Version.Length > 0 ? s.Version : null) : found?.Version;
                list.Add(new AppDeviceStatus(pc.Id, pc.Hostname, pc.User, status, version, detail, s.CompletedAt ?? s.At, s.By, online));
            }
            else if (found is not null)
            {
                // Set to Uninstall: it's removed at the PC's next check-in.
                if (assigned?.Invoke(pc) is { Intent: AppIntents.Uninstall } u)
                    list.Add(new AppDeviceStatus(pc.Id, pc.Hostname, pc.User, AppStatuses.Pending, found.Version,
                        $"Set to Uninstall for {u.From}; it's removed at the PC's next check-in.", null, null, online));
                else
                    list.Add(new AppDeviceStatus(pc.Id, pc.Hostname, pc.User, AppStatuses.Installed, found.Version,
                        "Found in the PC's installed programs.", null, null, online));
            }
            else if (assigned?.Invoke(pc) is { Intent: AppIntents.Required } r)
            {
                list.Add(new AppDeviceStatus(pc.Id, pc.Hostname, pc.User, AppStatuses.Pending, null,
                    online ? $"Required for {r.From}; it's sent at the PC's next check-in." : $"Required for {r.From}. The PC is offline; it gets this when it next connects.",
                    null, null, online));
            }
        }
        return list.OrderBy(d => d.Status switch { AppStatuses.Failed or AppStatuses.RemoveFailed => 0, AppStatuses.Working => 1, AppStatuses.Pending => 2, _ => 3 })
            .ThenBy(d => d.Hostname, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string Explain(string? message, string commandStatus) =>
        !string.IsNullOrWhiteSpace(message) ? message
        : commandStatus switch { "expired" => "The PC didn't pick it up in time.", "cancelled" => "Cancelled before it ran.", _ => "It failed without saying why." };

    /// <summary>
    /// The program as it shows in the PC's installed programs, matched by name: "Zoom Workplace (64-bit)"
    /// matches "Zoom Workplace". Exact names win over longer ones.
    /// </summary>
    internal static InstalledApp? FindProgram(IReadOnlyList<InstalledApp> programs, string name, string platform = AgentPlatforms.Windows)
    {
        // A Mac app has one name, its file's: "Slack" isn't "Slack Helper".
        if (platform == AgentPlatforms.MacOS) return programs.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length < 3) return null;
        var n = name.Trim();
        return programs.FirstOrDefault(p => p.Name.Equals(n, StringComparison.OrdinalIgnoreCase))
            ?? programs.Where(p => p.Name.StartsWith(n, StringComparison.OrdinalIgnoreCase) || p.Name.Contains(" " + n, StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p.Name.Length).FirstOrDefault();
    }

    private const string PlatformSql = "COALESCE(platform, CASE WHEN os_name LIKE 'mac%' THEN 'macos' ELSE 'windows' END)";
    /// <summary>The computers apps are installed on from the console.</summary>
    private const string TakesApps = PlatformSql + " IN ('windows', 'macos')";

    /// <summary>Each enrolled Windows PC and Mac with what's installed on it, read once per request.</summary>
    private IReadOnlyList<PcFacts> AppPcs()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, hostname, COALESCE(group_id, 1), last_seen, inventory_json, " + PlatformSql + " FROM devices WHERE revoked = 0 AND " + TakesApps;
        using var r = cmd.ExecuteReader();
        var list = new List<PcFacts>();
        while (r.Read())
        {
            InventorySnapshot? inventory = null;
            if (!r.IsDBNull(4))
            {
                try { inventory = JsonSerializer.Deserialize(r.GetString(4), ProtocolJson.Default.InventorySnapshot); }
                catch (JsonException) { }
            }
            list.Add(new PcFacts(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetInt64(2), ParseDate(r, 3), inventory?.LoggedOnUser, inventory?.Apps ?? [], r.GetString(5)));
        }
        return list;
    }

    /// <summary>Sends a failed install again to the PCs given (or every PC where it failed). Returns how many PCs got it.</summary>
    public int RetryCatalogApp(CatalogEntry app, IReadOnlyCollection<Guid>? deviceIds, string actor)
    {
        var failed = CatalogDevices(app, AppPcs(), AppResolver()).Where(d => d.Status == AppStatuses.Failed && (deviceIds is null || deviceIds.Contains(d.DeviceId)))
            .Select(d => d.DeviceId).ToList();
        return failed.Count == 0 ? 0 : QueueAppJob(CommandKinds.InstallApps, [app], failed, actor);
    }

    public int RetryPackage(SoftwarePackage package, IReadOnlyCollection<Guid>? deviceIds, string actor)
    {
        var failed = PackageDevices(package, AppPcs(), AppResolver()).Where(d => d.Status == AppStatuses.Failed && (deviceIds is null || deviceIds.Contains(d.DeviceId)))
            .Select(d => d.DeviceId).ToList();
        return failed.Count == 0 ? 0 : QueuePackageJob(package, install: true, failed, actor);
    }
}
