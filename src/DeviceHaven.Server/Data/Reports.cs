using System.Globalization;
using System.Text.Json;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Data;

/// <summary>A report as a plain table, so the console can show, sort, export and print any of them the same way.</summary>
public sealed record Report(string Name, string Title, string Description, DateTimeOffset GeneratedAt,
    IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<string>> Rows, IReadOnlyList<string> Summary);

public sealed partial class Store
{
    public static readonly IReadOnlyList<(string Name, string Title)> ReportNames =
    [
        ("updates", "Patch status"),
        ("health", "Health"),
        ("hardware", "Hardware"),
        ("software", "Installed software"),
        ("assets", "Assets"),
    ];

    private sealed record ReportDevice(
        Guid Id, string Hostname, string Group, DateTimeOffset? LastSeen, InventorySnapshot? Inventory,
        DateTimeOffset? UpdatesAt, bool RebootPending, string? UpdatesError);

    private List<ReportDevice> ReportDevices()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT d.id, d.hostname, COALESCE(g.name, 'Everyone'), d.last_seen, d.inventory_json, d.updates_at, COALESCE(d.reboot_pending, 0), d.updates_error
            FROM devices d LEFT JOIN device_groups g ON g.id = COALESCE(d.group_id, 1)
            WHERE d.revoked = 0 ORDER BY d.hostname COLLATE NOCASE
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<ReportDevice>();
        while (r.Read())
        {
            list.Add(new ReportDevice(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), ParseDate(r, 3),
                r.IsDBNull(4) ? null : JsonSerializer.Deserialize(r.GetString(4), ProtocolJson.Default.InventorySnapshot),
                ParseDate(r, 5), r.GetInt64(6) != 0, r.IsDBNull(7) ? null : r.GetString(7)));
        }
        return list;
    }

    public Report? BuildReport(string name) => name switch
    {
        "updates" => UpdatesReport(),
        "health" => HealthReport(),
        "hardware" => HardwareReport(),
        "software" => SoftwareReport(),
        "assets" => AssetsReport(),
        _ => null,
    };

    private static string When(DateTimeOffset? at) => at?.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "Never";
    private static string Gb(long bytes) => (bytes / 1_073_741_824.0).ToString("0.#", CultureInfo.InvariantCulture) + " GB";
    private static string YesNo(bool? value, string yes = "Yes", string no = "No") => value is null ? "Unknown" : value.Value ? yes : no;

    private Report UpdatesReport()
    {
        var counts = new Dictionary<Guid, (int Windows, int Security, int Apps, int Approved, int Failed)>();
        using (var c = Db.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                SELECT u.device_id,
                       SUM(u.kind = 'windows'), SUM(u.kind = 'windows' AND u.severity IS NOT NULL), SUM(u.kind = 'app'),
                       SUM(a.status = 'approved'), SUM(a.status = 'failed')
                FROM device_updates u
                LEFT JOIN update_approvals a ON a.device_id = u.device_id AND a.kind = u.kind AND a.key = u.key
                GROUP BY u.device_id
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                counts[Guid.Parse(r.GetString(0))] = (r.GetInt32(1), r.IsDBNull(2) ? 0 : r.GetInt32(2), r.GetInt32(3),
                    r.IsDBNull(4) ? 0 : r.GetInt32(4), r.IsDBNull(5) ? 0 : r.GetInt32(5));
            }
        }

        var devices = ReportDevices();
        var rows = devices.Select(d =>
        {
            var n = counts.GetValueOrDefault(d.Id);
            var status = d.UpdatesAt is null ? "Not scanned"
                : n.Failed > 0 ? "Update failed"
                : n.Security > 0 ? "Security updates missing"
                : n.Windows + n.Apps > 0 ? "Updates waiting"
                : d.RebootPending ? "Restart needed" : "Up to date";
            return (IReadOnlyList<string>)
            [
                d.Hostname, d.Group, d.Inventory?.OsBuild ?? "–", status,
                n.Windows.ToString(CultureInfo.InvariantCulture), n.Security.ToString(CultureInfo.InvariantCulture),
                n.Apps.ToString(CultureInfo.InvariantCulture), n.Approved.ToString(CultureInfo.InvariantCulture),
                n.Failed.ToString(CultureInfo.InvariantCulture), d.RebootPending ? "Yes" : "No",
                When(d.UpdatesAt), When(d.LastSeen),
            ];
        }).ToList();

        var upToDate = rows.Count(r => r[3] == "Up to date");
        var missingSecurity = rows.Count(r => r[5] != "0");
        return new Report("updates", "Patch status", "Updates waiting on each PC, and whether security updates are missing.",
            Time.GetUtcNow(),
            ["PC", "Group", "Windows build", "Status", "Windows updates", "Security", "App updates", "Approved", "Failed", "Restart needed", "Last scan", "Last seen"],
            rows,
            [
                $"{upToDate} of {rows.Count} PCs up to date ({(rows.Count == 0 ? 100 : 100 * upToDate / rows.Count)}%)",
                $"{missingSecurity} missing security updates",
                $"{rows.Count(r => r[9] == "Yes")} waiting for a restart",
            ]);
    }

    private Report HealthReport()
    {
        var rows = ReportDevices().Select(d =>
        {
            var inv = d.Inventory;
            var system = inv is null ? null : HealthRules.SystemDisk(inv);
            var drives = inv?.Drives ?? [];
            var batteries = inv?.Batteries ?? [];
            var problems = inv is null ? Array.Empty<HealthRules.Problem>() : HealthRules.Find(inv);
            return (IReadOnlyList<string>)
            [
                d.Hostname, d.Group,
                system is { SizeBytes: > 0 } s ? $"{Gb(s.FreeBytes)} ({100 * s.FreeBytes / s.SizeBytes}%)" : "–",
                YesNo(system?.BitLockerOn, "On", "Off"),
                YesNo(inv?.DefenderRealTimeOn, "On", "Off or another product"),
                drives.Count == 0 ? "Unknown" : string.Join("; ", drives.Select(x =>
                    $"{x.Name}: {x.Health}{(x.WearPercent is { } w ? $", {w}% worn" : "")}{(x.ReadErrors > 0 ? $", {x.ReadErrors} read errors" : "")}")),
                batteries.Count == 0 ? "No battery" : string.Join("; ", batteries.Select(b =>
                    b.HealthPercent is { } h ? $"{h}%{(b.CycleCount is { } cy ? $" ({cy} cycles)" : "")}" : "Unknown")),
                problems.Count == 0 ? "None" : string.Join("; ", problems.Select(p => p.Title)),
                When(d.LastSeen),
            ];
        }).ToList();

        return new Report("health", "Health", "Disk space, encryption, virus protection, drive health and battery wear.",
            Time.GetUtcNow(),
            ["PC", "Group", "System drive free", "BitLocker", "Defender", "Drives", "Battery health", "Problems", "Last seen"],
            rows,
            [
                $"{rows.Count(r => r[7] == "None")} of {rows.Count} PCs with no problems",
                $"{rows.Count(r => r[3] == "Off")} without BitLocker",
                $"{rows.Count(r => r[5].Contains("Warning", StringComparison.Ordinal) || r[5].Contains("Unhealthy", StringComparison.Ordinal) || r[5].Contains("read errors", StringComparison.Ordinal))} with drive warnings",
            ]);
    }

    private Report HardwareReport()
    {
        var rows = ReportDevices().Select(d =>
        {
            var inv = d.Inventory;
            return (IReadOnlyList<string>)
            [
                d.Hostname, d.Group, inv?.Manufacturer ?? "–", inv?.Model ?? "–", inv?.SerialNumber ?? "–",
                inv?.CpuName ?? "–", inv is null ? "–" : Gb(inv.TotalMemoryBytes),
                inv is null ? "–" : Gb(inv.Disks.Sum(x => x.SizeBytes)),
                inv is null ? "–" : $"{inv.OsName} {inv.OsBuild}".Trim(),
                inv?.PrimaryIpv4 ?? "–",
                inv?.Networks?.FirstOrDefault(n => n.Gateway is not null)?.MacAddress ?? "–",
                inv?.LoggedOnUser ?? "–",
            ];
        }).ToList();

        return new Report("hardware", "Hardware", "Make, model, serial number and specs of every PC.", Time.GetUtcNow(),
            ["PC", "Group", "Manufacturer", "Model", "Serial number", "Processor", "Memory", "Storage", "Windows", "IP address", "MAC address", "Signed-in user"],
            rows,
            [$"{rows.Count} PCs", $"{rows.Select(r => r[3]).Where(m => m != "–").Distinct().Count()} different models"]);
    }

    private Report SoftwareReport()
    {
        var devices = ReportDevices();
        var apps = devices
            .SelectMany(d => (d.Inventory?.Apps ?? []).Select(a => (d.Hostname, App: a)))
            .GroupBy(x => (x.App.Name, x.App.Version ?? ""))
            .Select(g => (IReadOnlyList<string>)
            [
                g.Key.Name, g.Key.Item2.Length > 0 ? g.Key.Item2 : "–", g.First().App.Publisher ?? "–",
                g.Select(x => x.Hostname).Distinct().Count().ToString(CultureInfo.InvariantCulture),
                string.Join(", ", g.Select(x => x.Hostname).Distinct().Order(StringComparer.OrdinalIgnoreCase)),
            ])
            .OrderBy(r => r[0], StringComparer.OrdinalIgnoreCase).ThenBy(r => r[1], StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new Report("software", "Installed software", "Every program installed on your PCs, by version.", Time.GetUtcNow(),
            ["Program", "Version", "Publisher", "PCs", "Installed on"],
            apps,
            [$"{apps.Select(a => a[0]).Distinct().Count()} programs", $"{apps.Count} program versions across {devices.Count} PCs"]);
    }
}
