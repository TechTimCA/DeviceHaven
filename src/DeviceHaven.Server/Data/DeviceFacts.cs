using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using DeviceHaven.Server.Vulnerabilities;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Data;

/// <summary>
/// The extra columns the device list can show: hardware, signed-in user, system disk, protection
/// and update counts. One row per PC, so the console can sort and filter thousands of them at once.
/// </summary>
public sealed record DeviceFacts(
    Guid Id,
    string? OsBuild,
    string? Manufacturer,
    string? Model,
    string? Serial,
    string? Cpu,
    double? MemoryGb,
    double? DiskFreeGb,
    int? DiskFreePercent,
    string? LoggedOnUser,
    bool? BitLocker,
    bool? Defender,
    bool? Tpm,
    bool? SecureBoot,
    int WindowsUpdates,
    int SecurityUpdates,
    int AppUpdates,
    int FailedUpdates,
    bool RebootPending,
    DateTimeOffset? UpdatesAt,
    DateTimeOffset? InventoryAt,
    int? Vulnerabilities = null,
    int? ExploitedVulnerabilities = null);

/// <summary>A saved device list (or other list) view: its filters, columns and sort, kept as the console sent them.</summary>
public sealed record SavedView(long Id, string Page, string Name, string Owner, bool Shared, JsonElement State, DateTimeOffset UpdatedAt);

public sealed record SavedViewRequest(string? Name, bool Shared, JsonElement State);

public sealed partial class Store
{
    private sealed record InventoryFacts(string? OsBuild, string? Manufacturer, string? Model, string? Serial, string? Cpu,
        double? MemoryGb, double? DiskFreeGb, int? DiskFreePercent, string? LoggedOnUser, bool? BitLocker, bool? Defender,
        bool? Tpm, bool? SecureBoot, IReadOnlyList<(string Product, string Version)> Apps, IReadOnlyList<string>? AppNames = null);

    /// <summary>Facts read from each PC's inventory, kept until its inventory changes so a big list doesn't re-read every snapshot.</summary>
    private readonly ConcurrentDictionary<Guid, (string Hash, InventoryFacts Facts)> _factsCache = new();

    private sealed record FactRow(Guid Id, string? Hash, DateTimeOffset? InventoryAt, DateTimeOffset? UpdatesAt, bool Reboot);

    /// <summary>Reads each PC's inventory facts into the cache, parsing only inventories that changed.</summary>
    private List<FactRow> RefreshFactsCache()
    {
        var rows = new List<FactRow>();
        using var c = Db.Open();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT id, inventory_hash, inventory_at, updates_at, COALESCE(reboot_pending, 0) FROM devices WHERE revoked = 0";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                rows.Add(new FactRow(Guid.Parse(r.GetString(0)), r.IsDBNull(1) ? null : r.GetString(1), ParseDate(r, 2), ParseDate(r, 3), r.GetInt64(4) != 0));
        }
        foreach (var row in rows)
        {
            if (row.Hash is null || (_factsCache.TryGetValue(row.Id, out var cached) && cached.Hash == row.Hash)) continue;
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT inventory_json FROM devices WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", row.Id.ToString());
            if (cmd.ExecuteScalar() is not string json) continue;
            InventorySnapshot? inventory;
            try { inventory = JsonSerializer.Deserialize(json, ProtocolJson.Default.InventorySnapshot); }
            catch (JsonException) { continue; }
            if (inventory is not null) _factsCache[row.Id] = (row.Hash, FactsOf(inventory));
        }
        return rows;
    }

    public IReadOnlyList<DeviceFacts> ListDeviceFacts()
    {
        var rows = RefreshFactsCache();
        var counts = new Dictionary<Guid, (int Windows, int Security, int Apps, int Failed)>();
        using (var c = Db.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT u.device_id, SUM(u.kind = 'windows' AND COALESCE(u.categories, '') NOT LIKE '%Driver%'), SUM({IsSecurityUpdate}),
                       SUM(u.kind IN ('app', 'linux', 'macos')), SUM(a.status = 'failed')
                FROM device_updates u
                LEFT JOIN update_approvals a ON a.device_id = u.device_id AND a.kind = u.kind AND a.key = u.key
                GROUP BY u.device_id
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
                counts[Guid.Parse(r.GetString(0))] = (r.GetInt32(1), r.IsDBNull(2) ? 0 : r.GetInt32(2), r.GetInt32(3), r.IsDBNull(4) ? 0 : r.GetInt32(4));
        }

        var empty = new InventoryFacts(null, null, null, null, null, null, null, null, null, null, null, null, null, []);
        return rows.Where(row => InScope(row.Id)).Select(row =>
        {
            var f = row.Hash is not null && _factsCache.TryGetValue(row.Id, out var cached) ? cached.Facts : empty;
            var n = counts.GetValueOrDefault(row.Id);
            var vulns = row.Hash is null ? null : VulnCounts(row.Id);
            return new DeviceFacts(row.Id, f.OsBuild, f.Manufacturer, f.Model, f.Serial, f.Cpu, f.MemoryGb, f.DiskFreeGb, f.DiskFreePercent,
                f.LoggedOnUser, f.BitLocker, f.Defender, f.Tpm, f.SecureBoot, n.Windows, n.Security, n.Apps, n.Failed, row.Reboot,
                row.UpdatesAt, row.InventoryAt, vulns?.Total, vulns?.Exploited);
        }).ToList();
    }

    private static InventoryFacts FactsOf(InventorySnapshot inventory)
    {
        var disk = HealthRules.SystemDisk(inventory);
        return new InventoryFacts(
            inventory.OsBuild,
            Blank(inventory.Manufacturer),
            Blank(inventory.Model),
            Blank(inventory.SerialNumber),
            Blank(inventory.CpuName),
            inventory.TotalMemoryBytes > 0 ? Math.Round(inventory.TotalMemoryBytes / 1_073_741_824.0, 1) : null,
            disk is { SizeBytes: > 0 } ? Math.Round(disk.FreeBytes / 1_073_741_824.0, 1) : null,
            disk is { SizeBytes: > 0 } ? (int)Math.Round(100.0 * disk.FreeBytes / disk.SizeBytes) : null,
            Blank(inventory.LoggedOnUser),
            disk?.BitLockerOn,
            inventory.DefenderRealTimeOn,
            inventory.Security?.Tpm,
            inventory.Security?.SecureBoot,
            // The list of affected versions is for the Windows builds, and the fixes come from winget.
            (inventory.Mac is null ? inventory.Apps : [])
                .Select(a => (Product: VulnCatalog.ForApp(a.Name)?.Key, Version: a.Version?.Trim()))
                .Where(a => a.Product is not null && !string.IsNullOrEmpty(a.Version))
                .Select(a => (a.Product!, a.Version!))
                .Distinct()
                .ToList(),
            inventory.Apps.Select(a => a.Name.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList());

        static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }

    // ---------- Saved views ----------

    public const int MaxViewStateBytes = 16 * 1024;

    public IReadOnlyList<SavedView> ListViews(string page, string user)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT id, page, name, owner, shared, state, updated_at FROM saved_views
            WHERE page = $page AND (shared = 1 OR owner = $user COLLATE NOCASE)
            ORDER BY name COLLATE NOCASE
            """;
        cmd.Parameters.AddWithValue("$page", page);
        cmd.Parameters.AddWithValue("$user", user);
        using var r = cmd.ExecuteReader();
        var list = new List<SavedView>();
        while (r.Read())
        {
            using var doc = JsonDocument.Parse(r.GetString(5));
            list.Add(new SavedView(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4) != 0,
                doc.RootElement.Clone(), DateTimeOffset.Parse(r.GetString(6), CultureInfo.InvariantCulture)));
        }
        return list;
    }

    public SavedView? GetView(long id)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, page, name, owner, shared, state, updated_at FROM saved_views WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        using var doc = JsonDocument.Parse(r.GetString(5));
        return new SavedView(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4) != 0,
            doc.RootElement.Clone(), DateTimeOffset.Parse(r.GetString(6), CultureInfo.InvariantCulture));
    }

    /// <summary>Saves a view. A view with the same name by the same person is replaced, so "save" twice updates it.</summary>
    public long SaveView(string page, string name, string owner, bool shared, string stateJson)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO saved_views (page, name, owner, shared, state, updated_at) VALUES ($page, $name, $owner, $shared, $state, $now)
            ON CONFLICT(page, owner, name) DO UPDATE SET name = excluded.name, shared = excluded.shared, state = excluded.state, updated_at = excluded.updated_at
            RETURNING id
            """;
        cmd.Parameters.AddWithValue("$page", page);
        cmd.Parameters.AddWithValue("$name", name);
        cmd.Parameters.AddWithValue("$owner", owner);
        cmd.Parameters.AddWithValue("$shared", shared ? 1 : 0);
        cmd.Parameters.AddWithValue("$state", stateJson);
        cmd.Parameters.AddWithValue("$now", Time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        return (long)cmd.ExecuteScalar()!;
    }

    public bool DeleteView(long id)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM saved_views WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteNonQuery() > 0;
    }
}
