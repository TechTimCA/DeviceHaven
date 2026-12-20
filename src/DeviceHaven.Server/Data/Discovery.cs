using System.Globalization;
using System.Text.Json;
using DeviceHaven.Server.Discovery;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Data;

/// <summary>
/// Network discovery settings: the networks to scan (empty: the server's own), how often (off, daily, 6h), whether a
/// new unknown device raises an alert, makers to ignore, and the optional UniFi controller.
/// </summary>
public sealed record DiscoverySettings(
    IReadOnlyList<string>? Networks = null,
    string Schedule = "off",
    bool AlertNew = false,
    IReadOnlyList<string>? IgnoredVendors = null,
    UniFiSettings? UniFi = null)
{
    public static readonly IReadOnlyList<string> Schedules = ["off", "daily", "6h"];
    public TimeSpan? Interval => Schedule switch { "daily" => TimeSpan.FromDays(1), "6h" => TimeSpan.FromHours(6), _ => null };
}

/// <summary>The UniFi controller: its address and site, the API key (encrypted), and the certificate it showed when saved.</summary>
public sealed record UniFiSettings(string Url, string? Site, string ProtectedKey, string? Fingerprint, DateTimeOffset? CheckedAt = null, string? Result = null, int? Clients = null);

/// <summary>How the last scan went.</summary>
public sealed record DiscoveryScan(DateTimeOffset At, string By, IReadOnlyList<string> Networks, int Addresses, int Found, int New, int Seconds, string? UniFi, string? Error, string? Note = null);

/// <summary>A device seen on the network, as stored.</summary>
public sealed record DiscoveredRow(long Id, string? Mac, string Ip, string? Hostname, string? Name, string? Vendor, IReadOnlyList<int> Ports,
    string? UniFiName, string? Uplink, string? Network, DateTimeOffset FirstSeen, DateTimeOffset LastSeen, bool Ignored);

/// <summary>A device one scan found.</summary>
public sealed record DiscoveryFound(string Ip, string? Mac, string? Hostname, IReadOnlyList<int> Ports, string? Vendor, string? UniFiName = null, string? Uplink = null);

public sealed partial class Store
{
    private const string DiscoveryKey = "discovery.settings";
    private const string DiscoveryScanKey = "discovery.last_scan";
    private static readonly JsonSerializerOptions DiscoveryJson = new(JsonSerializerDefaults.Web);

    public DiscoverySettings GetDiscoverySettings() =>
        GetSettingJson(DiscoveryKey) is { } json ? JsonSerializer.Deserialize<DiscoverySettings>(json, DiscoveryJson) ?? new() : new();

    public void SaveDiscoverySettings(DiscoverySettings settings) => SetSettingJson(DiscoveryKey, JsonSerializer.Serialize(settings, DiscoveryJson));

    public DiscoveryScan? GetLastDiscoveryScan() =>
        GetSettingJson(DiscoveryScanKey) is { } json ? JsonSerializer.Deserialize<DiscoveryScan>(json, DiscoveryJson) : null;

    public void SaveLastDiscoveryScan(DiscoveryScan scan) => SetSettingJson(DiscoveryScanKey, JsonSerializer.Serialize(scan, DiscoveryJson));

    private const string DiscoveredColumns = "id, mac, ip, hostname, name, vendor, ports, unifi_name, uplink, network, first_seen, last_seen, ignored";

    public IReadOnlyList<DiscoveredRow> ListDiscovered()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {DiscoveredColumns} FROM discovered_devices ORDER BY last_seen DESC, id";
        using var r = cmd.ExecuteReader();
        var list = new List<DiscoveredRow>();
        while (r.Read()) list.Add(ReadDiscovered(r));
        return list;
    }

    public DiscoveredRow? GetDiscovered(long id)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {DiscoveredColumns} FROM discovered_devices WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadDiscovered(r) : null;
    }

    private static DiscoveredRow ReadDiscovered(Microsoft.Data.Sqlite.SqliteDataReader r) => new(
        r.GetInt64(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4),
        r.IsDBNull(5) ? null : r.GetString(5),
        r.GetString(6).Split(',', StringSplitOptions.RemoveEmptyEntries).Select(p => int.Parse(p, CultureInfo.InvariantCulture)).ToList(),
        r.IsDBNull(7) ? null : r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8), r.IsDBNull(9) ? null : r.GetString(9),
        ParseDate(r, 10)!.Value, ParseDate(r, 11)!.Value, r.GetInt64(12) != 0);

    /// <summary>
    /// Adds or updates a found device. The same network card is the same device even at a new address; without a
    /// card, the same address is. Returns its id and whether it's new.
    /// </summary>
    private static string? ClipOrNull(string? value, int max) => string.IsNullOrWhiteSpace(value) ? null : Clip(value.Trim(), max);

    public (long Id, bool New) UpsertDiscovered(DiscoveryFound f, string network)
    {
        var mac = DeviceKinds.Mac(f.Mac);
        var ports = string.Join(',', f.Ports.Distinct().Order());
        var now = Now;
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        long? id = null;
        using (var find = c.CreateCommand())
        {
            find.Transaction = tx;
            find.CommandText = mac is not null
                ? "SELECT id FROM discovered_devices WHERE mac = $m UNION ALL SELECT id FROM discovered_devices WHERE mac IS NULL AND ip = $ip LIMIT 1"
                : "SELECT id FROM discovered_devices WHERE ip = $ip ORDER BY mac IS NOT NULL, last_seen DESC LIMIT 1";
            find.Parameters.AddWithValue("$m", (object?)mac ?? DBNull.Value);
            find.Parameters.AddWithValue("$ip", f.Ip);
            if (find.ExecuteScalar() is long found) id = found;
        }
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        if (id is null)
        {
            cmd.CommandText = """
                INSERT INTO discovered_devices (mac, ip, hostname, vendor, ports, unifi_name, uplink, network, first_seen, last_seen)
                VALUES ($m, $ip, $h, $v, $p, $un, $up, $net, $now, $now) RETURNING id
                """;
        }
        else
        {
            // A card seen without one before: an address-only row becomes this card's.
            cmd.CommandText = """
                UPDATE discovered_devices SET mac = COALESCE($m, mac), ip = $ip, hostname = COALESCE($h, hostname), vendor = COALESCE($v, vendor),
                    ports = $p, unifi_name = COALESCE($un, unifi_name), uplink = COALESCE($up, uplink), network = $net, last_seen = $now
                WHERE id = $id RETURNING id
                """;
            cmd.Parameters.AddWithValue("$id", id.Value);
        }
        cmd.Parameters.AddWithValue("$m", (object?)mac ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ip", f.Ip);
        cmd.Parameters.AddWithValue("$h", (object?)ClipOrNull(f.Hostname, 200) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$v", (object?)ClipOrNull(f.Vendor, 100) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$p", ports);
        cmd.Parameters.AddWithValue("$un", (object?)ClipOrNull(f.UniFiName, 100) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$up", (object?)ClipOrNull(f.Uplink, 100) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$net", Clip(network, 100));
        cmd.Parameters.AddWithValue("$now", now);
        var result = (long)cmd.ExecuteScalar()!;
        tx.Commit();
        return (result, id is null);
    }

    public bool RenameDiscovered(long id, string? name) =>
        Execute("UPDATE discovered_devices SET name = $n WHERE id = $id", ("$id", id), ("$n", (object?)ClipOrNull(name, 100) ?? DBNull.Value)) == 1;

    public bool SetDiscoveredIgnored(long id, bool ignored) =>
        Execute("UPDATE discovered_devices SET ignored = $i WHERE id = $id", ("$id", id), ("$i", ignored ? 1 : 0)) == 1;

    public bool DeleteDiscovered(long id) => Execute("DELETE FROM discovered_devices WHERE id = $id", ("$id", id)) == 1;

    /// <summary>Every enrolled PC's network cards and addresses, from its inventory and what the server last saw.</summary>
    public IReadOnlyList<ManagedAddresses> ManagedNetworkAddresses()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, hostname, display_name, inventory_json, primary_ip, last_ip FROM devices WHERE revoked = 0";
        using var r = cmd.ExecuteReader();
        var list = new List<ManagedAddresses>();
        while (r.Read())
        {
            var macs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ips = new HashSet<string>(StringComparer.Ordinal);
            if (!r.IsDBNull(3))
            {
                try
                {
                    if (JsonSerializer.Deserialize(r.GetString(3), ProtocolJson.Default.InventorySnapshot)?.Networks is { } nets)
                        foreach (var n in nets)
                        {
                            if (DeviceKinds.Mac(n.MacAddress) is { } m) macs.Add(m);
                            foreach (var ip in n.Ipv4 ?? []) ips.Add(ip);
                        }
                }
                catch (JsonException) { }
            }
            foreach (var i in new[] { 4, 5 })
                if (!r.IsDBNull(i) && System.Net.IPAddress.TryParse(r.GetString(i), out var a) && WakeOnLan.IsPrivate(a)) ips.Add(a.ToString());
            list.Add(new ManagedAddresses(Guid.Parse(r.GetString(0)), r.IsDBNull(2) ? r.GetString(1) : r.GetString(2), macs, ips));
        }
        return list;
    }
}
