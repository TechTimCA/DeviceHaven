using System.Text.Json;
using System.Text.RegularExpressions;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Data;

/// <summary>A PC that starts from the network and is already enrolled: its entry, name, group and when it was last seen.</summary>
public sealed record KnownPc(Guid DeviceId, string Hostname, string? DisplayName, long? GroupId, string? GroupName, DateTimeOffset? LastSeen);

public sealed partial class Store
{
    /// <summary>
    /// The enrolled (not removed) PC with this serial number, or else with one of these network addresses.
    /// Placeholder serials ("To be filled by O.E.M.") are shared by many PCs, so those match by network address only.
    /// </summary>
    public KnownPc? FindKnownPc(string? serial, IEnumerable<string> macs)
    {
        var s = RealSerial(serial);
        var m = macs.Select(CleanMac).OfType<string>().ToHashSet();
        if (s is null && m.Count == 0) return null;
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT d.id, d.hostname, d.display_name, d.group_id, d.last_seen, d.inventory_json, g.name
            FROM devices d LEFT JOIN device_groups g ON g.id = d.group_id
            WHERE d.revoked = 0 AND d.inventory_json IS NOT NULL
            ORDER BY d.last_seen DESC
            """;
        using var r = cmd.ExecuteReader();
        KnownPc? byMac = null;
        while (r.Read())
        {
            InventorySnapshot? inventory;
            try { inventory = JsonSerializer.Deserialize(r.GetString(5), ProtocolJson.Default.InventorySnapshot); }
            catch (JsonException) { continue; }
            if (inventory is null) continue;
            var bySerial = s is not null && RealSerial(inventory.SerialNumber) == s;
            if (!bySerial && (byMac is not null || !(inventory.Networks ?? []).Any(n => CleanMac(n.MacAddress) is { } mac && m.Contains(mac)))) continue;
            var pc = new KnownPc(Guid.Parse(r.GetString(0)), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2),
                r.IsDBNull(3) ? null : r.GetInt64(3), r.IsDBNull(6) ? null : r.GetString(6), ParseDate(r, 4));
            if (bySerial) return pc;
            byMac = pc;
        }
        return byMac;
    }

    /// <summary>A serial number that belongs to one PC, cleaned; null for none or a maker's placeholder.</summary>
    public static string? RealSerial(string? serial) => CleanSerial(serial) is { } s && !PlaceholderSerial().IsMatch(s) ? s : null;

    [GeneratedRegex("OEM|DEFAULT|TOBEFILLED|SERIALNUMBER|^0+$|^NONE$")]
    private static partial Regex PlaceholderSerial();
}
