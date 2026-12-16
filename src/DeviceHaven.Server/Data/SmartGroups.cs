using System.Globalization;
using System.Net;
using System.Text.Json;
using DeviceHaven.Server.Vulnerabilities;

namespace DeviceHaven.Server.Data;

/// <summary>One condition: a field of the PC, how to compare, and what with.</summary>
public sealed record SmartRule(string Field, string Op, string? Value);

/// <summary>
/// A group of PCs chosen by rules (model, Windows build, tag, IP range, installed software...). PCs come and go
/// as they change. Smart groups sit beside the normal groups: a PC is in one normal group and any number of
/// smart groups. Configurations can be deployed to them.
/// </summary>
public sealed record SmartGroup(long Id, string Name, string Match, IReadOnlyList<SmartRule> Rules, DateTimeOffset UpdatedAt, string UpdatedBy);

public sealed record SmartGroupSave(string? Name, string? Match, IReadOnlyList<SmartRule>? Rules);

public sealed record SmartField(string Key, string Label, string Kind, IReadOnlyList<string> Ops);

public static class SmartFields
{
    public const string All = "all";
    public const string Any = "any";

    private static readonly string[] TextOps = ["is", "is-not", "contains", "not-contains", "starts-with"];
    private static readonly string[] VersionOps = ["is", "below", "at-least"];
    private static readonly string[] NumberOps = ["below", "above"];
    private static readonly string[] BoolOps = ["is"];

    public static readonly IReadOnlyList<SmartField> Fields =
    [
        new("hostname", "PC name", "text", TextOps),
        new("group", "Group", "text", TextOps),
        new("tag", "Tag", "text", ["has", "has-not"]),
        new("manufacturer", "Manufacturer", "text", TextOps),
        new("model", "Model", "text", TextOps),
        new("os", "Windows edition", "text", TextOps),
        new("build", "Windows build", "version", VersionOps),
        new("agent", "Agent version", "version", VersionOps),
        new("ip", "IP address", "ip", ["in-range", "starts-with"]),
        new("app", "Installed app", "app", ["installed", "not-installed"]),
        new("user", "Signed-in user", "text", TextOps),
        new("assigned", "Assigned to", "text", TextOps),
        new("location", "Location", "text", TextOps),
        new("memory", "Memory (GB)", "number", NumberOps),
        new("disk", "System disk free (%)", "number", NumberOps),
        new("bitlocker", "BitLocker on", "bool", BoolOps),
        new("defender", "Defender real-time protection on", "bool", BoolOps),
        new("tpm", "TPM present", "bool", BoolOps),
        new("exploited", "Actively exploited vulnerabilities", "number", NumberOps),
        new("offline-days", "Days since last seen", "number", NumberOps),
    ];

    private static readonly Dictionary<string, SmartField> ByKey = Fields.ToDictionary(f => f.Key);

    public static string? Problem(SmartGroupSave s)
    {
        if (string.IsNullOrWhiteSpace(s.Name) || s.Name.Trim().Length > 64) return "Give the smart group a name of up to 64 characters.";
        if (s.Match is not (All or Any)) return "Choose whether PCs must match all rules or any of them.";
        if (s.Rules is not { Count: > 0 and <= 20 }) return "Add between 1 and 20 rules.";
        foreach (var r in s.Rules)
        {
            if (!ByKey.TryGetValue(r.Field ?? "", out var f)) return "One of the rules uses a field DeviceHaven doesn't know.";
            if (!f.Ops.Contains(r.Op)) return $"\"{f.Label}\" can't be compared that way.";
            var v = r.Value?.Trim() ?? "";
            switch (f.Kind)
            {
                case "number" when !double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out _):
                    return $"\"{f.Label}\" needs a number.";
                case "version" when VulnCatalog.Compare(v, "0") is null:
                    return $"\"{f.Label}\" needs a version number, like 26100 or 26100.4946.";
                case "bool" when v is not ("yes" or "no"):
                    return $"\"{f.Label}\" is yes or no.";
                case "ip" when r.Op == "in-range" && Range(v) is null:
                    return "IP ranges look like 10.0.20.0/24.";
                case "text" or "app" or "ip" when v.Length is 0 or > 200:
                    return $"\"{f.Label}\" needs something to compare with (up to 200 characters).";
            }
        }
        return null;
    }

    internal static (byte[] Network, int Bits)? Range(string cidr)
    {
        var slash = cidr.IndexOf('/');
        if (slash < 0 || !IPAddress.TryParse(cidr[..slash], out var ip) || !int.TryParse(cidr[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var bits)) return null;
        var bytes = ip.GetAddressBytes();
        return bits >= 0 && bits <= bytes.Length * 8 ? (bytes, bits) : null;
    }

    internal static bool InRange(string? address, (byte[] Network, int Bits) range)
    {
        if (address is null || !IPAddress.TryParse(address, out var ip)) return false;
        var a = ip.GetAddressBytes();
        if (a.Length != range.Network.Length) return false;
        for (var i = 0; i < range.Bits; i++)
        {
            var mask = (byte)(0x80 >> (i % 8));
            if ((a[i / 8] & mask) != (range.Network[i / 8] & mask)) return false;
        }
        return true;
    }
}

public sealed partial class Store
{
    public IReadOnlyList<SmartGroup> ListSmartGroups()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, name, match, rules, updated_at, updated_by FROM smart_groups ORDER BY name COLLATE NOCASE";
        using var r = cmd.ExecuteReader();
        var list = new List<SmartGroup>();
        while (r.Read())
            list.Add(new SmartGroup(r.GetInt64(0), r.GetString(1), r.GetString(2), JsonSerializer.Deserialize<List<SmartRule>>(r.GetString(3)) ?? [],
                ParseDate(r, 4)!.Value, r.GetString(5)));
        return list;
    }

    /// <summary>Creates (id null) or changes a smart group. Null when the name is taken.</summary>
    public long? SaveSmartGroup(long? id, SmartGroupSave s, string actor)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = id is null
            ? "INSERT INTO smart_groups (name, match, rules, updated_at, updated_by) VALUES ($n, $m, $r, $now, $by) ON CONFLICT(name) DO NOTHING RETURNING id"
            : "UPDATE smart_groups SET name = $n, match = $m, rules = $r, updated_at = $now, updated_by = $by WHERE id = $id AND NOT EXISTS (SELECT 1 FROM smart_groups WHERE name = $n AND id <> $id) RETURNING id";
        cmd.Parameters.AddWithValue("$n", s.Name!.Trim());
        cmd.Parameters.AddWithValue("$m", s.Match);
        cmd.Parameters.AddWithValue("$r", JsonSerializer.Serialize(s.Rules!.Select(x => x with { Value = x.Value?.Trim() })));
        cmd.Parameters.AddWithValue("$now", Now);
        cmd.Parameters.AddWithValue("$by", actor);
        if (id is { } existing) cmd.Parameters.AddWithValue("$id", existing);
        var result = cmd.ExecuteScalar() is long saved ? saved : (long?)null;
        SmartGroupsChanged();
        return result;
    }

    public bool DeleteSmartGroup(long id)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM policy_links WHERE kind = 'smart' AND target = CAST($id AS TEXT); DELETE FROM smart_groups WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        var gone = cmd.ExecuteNonQuery() > 0;
        SmartGroupsChanged();
        return gone;
    }

    /// <summary>What a smart group rule looks at, for one PC.</summary>
    private sealed record SmartSubject(DeviceSummary Device, InventoryFacts? Facts, DeviceAsset? Asset, int? Exploited, DateTimeOffset Now);

    private static bool Matches(SmartGroup g, SmartSubject s) =>
        g.Match == SmartFields.Any ? g.Rules.Any(r => Matches(r, s)) : g.Rules.All(r => Matches(r, s));

    private static bool Matches(SmartRule rule, SmartSubject s)
    {
        var v = rule.Value?.Trim() ?? "";
        var f = s.Facts;
        bool Text(string? actual) => rule.Op switch
        {
            "is" => string.Equals(actual?.Trim(), v, StringComparison.OrdinalIgnoreCase),
            "is-not" => !string.Equals(actual?.Trim(), v, StringComparison.OrdinalIgnoreCase),
            "contains" => actual?.Contains(v, StringComparison.OrdinalIgnoreCase) == true,
            "not-contains" => actual?.Contains(v, StringComparison.OrdinalIgnoreCase) != true,
            "starts-with" => actual?.StartsWith(v, StringComparison.OrdinalIgnoreCase) == true,
            _ => false,
        };
        bool Version(string? actual) => VulnCatalog.Compare(actual, v) is { } cmp && rule.Op switch
        {
            "is" => cmp == 0,
            "below" => cmp < 0,
            "at-least" => cmp >= 0,
            _ => false,
        };
        bool Number(double? actual) => actual is { } n && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) && rule.Op switch
        {
            "below" => n < x,
            "above" => n > x,
            _ => false,
        };
        bool Bool(bool? actual) => actual is { } b && b == (v == "yes");

        return rule.Field switch
        {
            "hostname" => Text(s.Device.Hostname),
            "group" => Text(s.Device.GroupName ?? "Everyone"),
            "tag" => (s.Asset?.Tags ?? []).Any(t => string.Equals(t, v, StringComparison.OrdinalIgnoreCase)) == (rule.Op == "has"),
            "manufacturer" => Text(f?.Manufacturer),
            "model" => Text(f?.Model),
            "os" => Text(s.Device.OsName),
            "build" => Version(VulnCatalog.WindowsBuild(f?.OsBuild) is { } b ? $"{b.Build}.{b.Revision}" : s.Device.OsVersion.Split('.') is [_, _, var build, ..] ? build : s.Device.OsVersion),
            "agent" => Version(s.Device.AgentVersion),
            "ip" => rule.Op == "in-range"
                ? SmartFields.Range(v) is { } range && SmartFields.InRange(s.Device.PrimaryIp ?? s.Device.LastIp, range)
                : (s.Device.PrimaryIp ?? s.Device.LastIp)?.StartsWith(v, StringComparison.Ordinal) == true,
            "app" => (f?.AppNames ?? []).Any(a => a.Contains(v, StringComparison.OrdinalIgnoreCase)) == (rule.Op == "installed"),
            "user" => Text(f?.LoggedOnUser),
            "assigned" => Text(s.Asset?.AssignedTo),
            "location" => Text(s.Asset?.Location),
            "memory" => Number(f?.MemoryGb),
            "disk" => Number(f?.DiskFreePercent),
            "bitlocker" => Bool(f?.BitLocker),
            "defender" => Bool(f?.Defender),
            "tpm" => Bool(f?.Tpm),
            "exploited" => Number(s.Exploited),
            "offline-days" => Number(s.Device.LastSeen is { } seen ? (s.Now - seen).TotalDays : null),
            _ => false,
        };
    }

    private List<SmartSubject> SmartSubjects(bool needExploited)
    {
        RefreshFactsCache();
        var assets = AssetsById();
        var index = needExploited ? Index() : null;
        var now = Time.GetUtcNow();
        return ListDevices().Where(d => !d.Revoked).Select(d =>
        {
            var facts = _factsCache.TryGetValue(d.Id, out var cached) ? cached.Facts : null;
            int? exploited = facts is null || index is not { HasData: true } ? null
                : FindingsFor(index, facts).Where(x => index.Cves.GetValueOrDefault(x.Cve)?.Exploited == true).Select(x => x.Cve).Distinct().Count();
            return new SmartSubject(d, facts, assets.GetValueOrDefault(d.Id), exploited, now);
        }).ToList();
    }

    private Dictionary<Guid, DeviceAsset> AssetsById()
    {
        var all = new Dictionary<Guid, DeviceAsset>();
        foreach (var a in ListAssets()) all[a.DeviceId] = a.Asset;
        return all;
    }

    private static bool NeedsExploited(IEnumerable<SmartGroup> groups) => groups.Any(g => g.Rules.Any(r => r.Field == "exploited"));

    /// <summary>The PCs that match rules being edited (before they're saved), within what the viewer can see.</summary>
    public IReadOnlyList<DeviceSummary> PreviewSmartGroup(string match, IReadOnlyList<SmartRule> rules)
    {
        var group = new SmartGroup(0, "", match, rules, Time.GetUtcNow(), "");
        return SmartSubjects(NeedsExploited([group])).Where(s => Matches(group, s)).Select(s => s.Device).ToList();
    }

    // Who is in which smart group, for every PC. Worked out for everyone (never one person's limited view)
    // and kept for a minute, because every PC's settings check reads it.
    private (DateTimeOffset At, Dictionary<long, HashSet<Guid>> Members)? _smartCache;
    private readonly Lock _smartLock = new();

    public void SmartGroupsChanged()
    {
        lock (_smartLock) _smartCache = null;
    }

    private Dictionary<long, HashSet<Guid>> SmartMembership()
    {
        lock (_smartLock)
        {
            var now = Time.GetUtcNow();
            if (_smartCache is { } cached && now - cached.At < TimeSpan.FromMinutes(1)) return cached.Members;
            var saved = CurrentScope.Value;
            CurrentScope.Value = null;
            try
            {
                var groups = ListSmartGroups();
                var members = groups.ToDictionary(g => g.Id, _ => new HashSet<Guid>());
                if (groups.Count > 0)
                    foreach (var subject in SmartSubjects(NeedsExploited(groups)))
                        foreach (var g in groups.Where(g => Matches(g, subject)))
                            members[g.Id].Add(subject.Device.Id);
                _smartCache = (now, members);
                return members;
            }
            finally
            {
                CurrentScope.Value = saved;
            }
        }
    }

    /// <summary>The PCs in a smart group right now, within what the viewer can see.</summary>
    public IReadOnlyList<DeviceSummary> SmartMembers(long id)
    {
        var members = SmartMembership().GetValueOrDefault(id) ?? [];
        return ListDevices().Where(d => members.Contains(d.Id)).ToList();
    }

    /// <summary>Member counts for every smart group (what the viewer can see).</summary>
    public Dictionary<long, int> SmartCounts() =>
        SmartMembership().ToDictionary(x => x.Key, x => x.Value.Count(InScope));

    /// <summary>The smart groups one PC is in (for its configurations).</summary>
    public IReadOnlySet<long> SmartGroupsOf(Guid deviceId) =>
        SmartMembership().Where(x => x.Value.Contains(deviceId)).Select(x => x.Key).ToHashSet();
}
