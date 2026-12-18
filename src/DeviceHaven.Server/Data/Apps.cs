using System.Text.Json;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Data;

/// <summary>Who an app is assigned to: a group, or every PC.</summary>
public sealed record AppTarget(string Kind, long? Id, string Name);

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
    string AddedBy);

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
    private sealed record PcFacts(Guid Id, string Hostname, long GroupId, DateTimeOffset? LastSeen, string? User, IReadOnlyList<InstalledApp> Programs);

    private sealed record Sent(Guid DeviceId, string Action, string Version, string CommandStatus, string? ItemStatus, string? Message,
        DateTimeOffset At, DateTimeOffset? CompletedAt, string By);

    /// <summary>Every app you manage: catalog apps and packages, in one list.</summary>
    public IReadOnlyList<ManagedApp> ListApps(Func<string, string?>? newestVersion = null)
    {
        var pcs = AppPcs();
        var tree = GroupTree();
        var list = new List<ManagedApp>();
        foreach (var a in ListCatalog())
            list.Add(CatalogApp(a, pcs, newestVersion));
        foreach (var p in ListPackages())
            list.Add(PackageApp(p, pcs, tree));
        return list.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public (ManagedApp App, IReadOnlyList<AppDeviceStatus> Devices)? GetCatalogAppStatus(string id, Func<string, string?>? newestVersion = null)
    {
        if (GetCatalogApp(id) is not { } entry) return null;
        var pcs = AppPcs();
        return (CatalogApp(entry, pcs, newestVersion), CatalogDevices(entry, pcs));
    }

    public (ManagedApp App, IReadOnlyList<AppDeviceStatus> Devices)? GetPackageAppStatus(Guid id)
    {
        if (GetPackage(id) is not { } package) return null;
        var pcs = AppPcs();
        var tree = GroupTree();
        return (PackageApp(package, pcs, tree), PackageDevices(package, pcs, tree));
    }

    private ManagedApp CatalogApp(CatalogEntry a, IReadOnlyList<PcFacts> pcs, Func<string, string?>? newestVersion)
    {
        var devices = CatalogDevices(a, pcs);
        return new ManagedApp($"{AppKinds.Catalog}/{a.Id}", AppKinds.Catalog, a.Name, a.Publisher, "latest", newestVersion?.Invoke(a.Id), a.Id, null,
            [], a.SelfService ? [new AppTarget("every", null, "Every PC")] : [], Count(devices), a.AddedAt, a.AddedBy);
    }

    private ManagedApp PackageApp(SoftwarePackage p, IReadOnlyList<PcFacts> pcs, GroupTree tree)
    {
        var devices = PackageDevices(p, pcs, tree);
        var required = p.GroupIds.Select(g => new AppTarget("group", g, tree.Get(g)?.Name ?? "(deleted group)")).ToList();
        return new ManagedApp($"{AppKinds.Package}/{p.Id}", AppKinds.Package, p.Name, null, "approved", p.Version, null, p.Id,
            required, [], Count(devices), p.AddedAt, p.AddedBy);
    }

    private static AppCounts Count(IReadOnlyList<AppDeviceStatus> devices) => new(
        devices.Count(d => d.Status == AppStatuses.Installed),
        devices.Count(d => d.Status is AppStatuses.Failed or AppStatuses.RemoveFailed),
        devices.Count(d => d.Status is AppStatuses.Pending or AppStatuses.Working),
        devices.Count(d => d.Status == AppStatuses.Removed));

    private IReadOnlyList<AppDeviceStatus> CatalogDevices(CatalogEntry app, IReadOnlyList<PcFacts> pcs)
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
        return Statuses(pcs, sent, app.Name, null);
    }

    private IReadOnlyList<AppDeviceStatus> PackageDevices(SoftwarePackage package, IReadOnlyList<PcFacts> pcs, GroupTree tree)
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
        // PCs in an assigned group get it at their next check-in, even before anything was sent.
        var assigned = package.GroupIds.ToHashSet();
        bool Assigned(PcFacts pc) => assigned.Contains(pc.GroupId);
        return Statuses(pcs, sent, package.DetectName ?? package.Name, Assigned);
    }

    private static IReadOnlyList<AppDeviceStatus> Statuses(IReadOnlyList<PcFacts> pcs, IReadOnlyDictionary<Guid, Sent> sent, string programName,
        Func<PcFacts, bool>? assigned)
    {
        var now = DateTimeOffset.UtcNow;
        var list = new List<AppDeviceStatus>();
        foreach (var pc in pcs)
        {
            if (!InScope(pc.Id)) continue;
            var online = pc.LastSeen is { } seen && now - seen < TimeSpan.FromMinutes(10);
            var found = FindProgram(pc.Programs, programName);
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
                list.Add(new AppDeviceStatus(pc.Id, pc.Hostname, pc.User, AppStatuses.Installed, found.Version,
                    "Found in the PC's installed programs.", null, null, online));
            }
            else if (assigned?.Invoke(pc) == true)
            {
                list.Add(new AppDeviceStatus(pc.Id, pc.Hostname, pc.User, AppStatuses.Pending, null,
                    online ? "Assigned to its group; it's sent at the PC's next check-in." : "Assigned to its group. The PC is offline; it gets this when it next connects.",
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
    internal static InstalledApp? FindProgram(IReadOnlyList<InstalledApp> programs, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length < 3) return null;
        var n = name.Trim();
        return programs.FirstOrDefault(p => p.Name.Equals(n, StringComparison.OrdinalIgnoreCase))
            ?? programs.Where(p => p.Name.StartsWith(n, StringComparison.OrdinalIgnoreCase) || p.Name.Contains(" " + n, StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p.Name.Length).FirstOrDefault();
    }

    /// <summary>Each enrolled PC with what's installed on it, read once per request.</summary>
    private IReadOnlyList<PcFacts> AppPcs()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, hostname, COALESCE(group_id, 1), last_seen, inventory_json FROM devices WHERE revoked = 0";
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
            list.Add(new PcFacts(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetInt64(2), ParseDate(r, 3), inventory?.LoggedOnUser, inventory?.Apps ?? []));
        }
        return list;
    }

    /// <summary>Sends a failed install again to the PCs given (or every PC where it failed). Returns how many PCs got it.</summary>
    public int RetryCatalogApp(CatalogEntry app, IReadOnlyCollection<Guid>? deviceIds, string actor)
    {
        var failed = CatalogDevices(app, AppPcs()).Where(d => d.Status == AppStatuses.Failed && (deviceIds is null || deviceIds.Contains(d.DeviceId)))
            .Select(d => d.DeviceId).ToList();
        return failed.Count == 0 ? 0 : QueueAppJob(CommandKinds.InstallApps, [app], failed, actor);
    }

    public int RetryPackage(SoftwarePackage package, IReadOnlyCollection<Guid>? deviceIds, string actor)
    {
        var failed = PackageDevices(package, AppPcs(), GroupTree()).Where(d => d.Status == AppStatuses.Failed && (deviceIds is null || deviceIds.Contains(d.DeviceId)))
            .Select(d => d.DeviceId).ToList();
        return failed.Count == 0 ? 0 : QueuePackageJob(package, install: true, failed, actor);
    }
}
