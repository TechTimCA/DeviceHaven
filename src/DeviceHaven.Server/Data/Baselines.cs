using System.Globalization;
using DeviceHaven.Server.Imaging;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Data;

/// <summary>
/// One setting a baseline wants. <see cref="Value"/> is what DeviceHaven sets when you deploy the baseline;
/// <see cref="Accept"/> says which other values still count (a shorter lock time, a stricter prompt).
/// </summary>
public sealed record BaselineCheck(string Setting, string? Value = null, Func<string?, bool>? Accept = null)
{
    public string Entry => Value is null ? Setting : $"{Setting}={Value}";

    public bool Passes(IReadOnlyDictionary<string, string?> chosen) =>
        chosen.TryGetValue(Setting, out var value) && (Accept?.Invoke(value) ?? (Value is null || value == Value));
}

public sealed record Baseline(string Id, string Name, string Source, string Description, IReadOnlyList<BaselineCheck> Checks);

/// <summary>
/// Security baselines measured against the settings DeviceHaven can put on PCs. They are the parts of
/// each published baseline that DeviceHaven manages, not the full documents: use the publishers' own
/// tools (Microsoft's Policy Analyzer, CIS-CAT) for a formal audit.
/// </summary>
public static class Baselines
{
    private static bool AtMost(string? v, int max) => int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0 && n <= max;
    private static Func<string?, bool> OneOf(params string[] values) => v => v is not null && values.Contains(v);

    private static readonly BaselineCheck[] Defender =
    [
        new("defender-on"),
        new("network-protection", "1"),
        new("asr-office-children", "1"),
        new("asr-office-macros", "1"),
        new("asr-email", "1"),
        new("asr-lsass", "1"),
        new("asr-usb", "1"),
        new("asr-obfuscated", "1"),
        new("asr-ransomware", "1"),
    ];

    private static readonly BaselineCheck[] Core =
    [
        new("firewall-on"),
        new("smb1-off"),
        new("smb-signing"),
        new("insecure-guest-off"),
        new("llmnr-off"),
        new("lock-idle", "15", v => AtMost(v, 15)),
        new("uac-on"),
        new("uac-admin-prompt", "2", OneOf("1", "2")),
        new("uac-users-no-elevate"),
        new("wake-password"),
        new("autorun-off"),
        new("printer-drivers-admin"),
        new("rdp-nla"),
        new("remote-assistance-off"),
        new("lsa-protection"),
        new("wdigest-off"),
        new("no-lm-hash"),
        new("powershell-logging"),
    ];

    public static readonly IReadOnlyList<Baseline> All =
    [
        new("microsoft-win11", "Microsoft security baseline", "Microsoft Security Compliance Toolkit, Windows 11 and Microsoft Edge",
            "Microsoft's recommended security settings for Windows 11 and Edge: Defender and its attack surface reduction rules, firewall, file sharing, sign-in and credential protection.",
            [.. Defender, new("defender-cloud-level", "2", OneOf("2", "4", "6")), .. Core, new("edge-smartscreen")]),
        new("cis-win11-l1", "CIS Level 1", "CIS Microsoft Windows 11 Enterprise Benchmark, Level 1",
            "The Center for Internet Security's Level 1 recommendations: the hardening most organisations can turn on without breaking things. Adds sign-in screen, diagnostic data and Microsoft account rules.",
            [.. Defender, .. Core,
             new("require-cad"), new("hide-last-user"), new("no-lock-camera"), new("block-ms-accounts"),
             new("min-telemetry"), new("delivery-optimization", "1", OneOf("0", "1"))]),
    ];

    public static Baseline? Get(string id) => All.FirstOrDefault(b => b.Id == id);

    /// <summary>The catalog settings a policy turns on, and their values.</summary>
    public static Dictionary<string, string?> Chosen(UpdatePolicy policy)
    {
        var chosen = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var entry in policy.Settings ?? [])
        {
            if (PolicyCatalog.Normalize(entry) is not { } normal) continue;
            var eq = normal.IndexOf('=');
            chosen[eq < 0 ? normal : normal[..eq]] = eq < 0 ? null : normal[(eq + 1)..];
        }
        return chosen;
    }

    /// <summary>What a value means, in words (for "Lock after 15 minutes" rather than "15").</summary>
    public static string? ValueText(BaselineCheck check)
    {
        if (check.Value is null || PolicyCatalog.Items.FirstOrDefault(s => s.Id == check.Setting)?.Param is not { } p) return null;
        return p.Kind == "choice" ? p.Choices?.FirstOrDefault(c => c.Value == check.Value)?.Label : $"{check.Value} {p.Label.ToLowerInvariant()}";
    }
}

// ---------- Drift: settings something on the PC changed back, which DeviceHaven then put right ----------

public sealed record DriftEvent(long Id, Guid DeviceId, string Hostname, DateTimeOffset At, string Value, string? Setting, string? Title);

public sealed record BaselineDevice(Guid Id, string Hostname, string Group, DateTimeOffset? LastSeen, int Met, int Total,
    IReadOnlyList<string> Missing, string Status, int Drift, DateTimeOffset? LastDrift);

public sealed record BaselineSummary(int Devices, int Meeting, int Partial, int Average, int Drifted);

public sealed partial class Store
{
    private static readonly Lazy<Dictionary<string, PolicySetting>> SettingByValue = new(() =>
    {
        var map = new Dictionary<string, PolicySetting>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in PolicyCatalog.Items)
            foreach (var v in s.Values)
                map.TryAdd($@"{v.Hive}\{v.Path}|{v.Name}", s);
        return map;
    });

    /// <summary>Records the settings a PC found changed and put back. Kept for 90 days.</summary>
    public void RecordDrift(Guid deviceId, IReadOnlyList<string> values)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        var now = Now;
        foreach (var value in values.Take(50))
        {
            var clipped = value.Length > 400 ? value[..400] : value;
            var setting = SettingByValue.Value.GetValueOrDefault(clipped);
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            // A value something keeps changing back (often another policy fighting DeviceHaven's) is logged once an hour.
            cmd.CommandText = """
                INSERT INTO policy_drift (device_id, at, value_key, setting) SELECT $d, $at, $v, $s
                WHERE NOT EXISTS (SELECT 1 FROM policy_drift WHERE device_id = $d AND value_key = $v AND at >= $hour)
                """;
            cmd.Parameters.AddWithValue("$hour", Time.GetUtcNow().AddHours(-1).ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$d", deviceId.ToString());
            cmd.Parameters.AddWithValue("$at", now);
            cmd.Parameters.AddWithValue("$v", clipped);
            cmd.Parameters.AddWithValue("$s", (object?)setting?.Id ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
        using (var prune = c.CreateCommand())
        {
            prune.Transaction = tx;
            prune.CommandText = "DELETE FROM policy_drift WHERE at < $cut";
            prune.Parameters.AddWithValue("$cut", Time.GetUtcNow().AddDays(-90).ToString("O", CultureInfo.InvariantCulture));
            prune.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>Drift in the last <paramref name="days"/> days, newest first.</summary>
    public IReadOnlyList<DriftEvent> ListDrift(int days = 30, Guid? device = null, int limit = 500)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT p.id, p.device_id, d.hostname, p.at, p.value_key, p.setting FROM policy_drift p
            JOIN devices d ON d.id = p.device_id
            WHERE p.at >= $cut AND ($d IS NULL OR p.device_id = $d) ORDER BY p.at DESC, p.id DESC LIMIT $limit
            """;
        cmd.Parameters.AddWithValue("$cut", Time.GetUtcNow().AddDays(-days).ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$d", (object?)device?.ToString() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$limit", limit);
        using var r = cmd.ExecuteReader();
        var list = new List<DriftEvent>();
        var titles = PolicyCatalog.Items.ToDictionary(s => s.Id, s => s.Title);
        while (r.Read())
        {
            var id = Guid.Parse(r.GetString(1));
            if (!InScope(id)) continue;
            var setting = r.IsDBNull(5) ? null : r.GetString(5);
            list.Add(new DriftEvent(r.GetInt64(0), id, r.GetString(2), ParseDate(r, 3)!.Value, r.GetString(4), setting,
                setting is null ? null : titles.GetValueOrDefault(setting)));
        }
        return list;
    }

    /// <summary>How every PC (that the viewer can see) measures up to a baseline.</summary>
    public IReadOnlyList<BaselineDevice> BaselineDevices(Baseline baseline)
    {
        var drift = ListDrift(30, limit: 100_000)
            .Where(e => e.Setting is not null && baseline.Checks.Any(c => c.Setting == e.Setting))
            .GroupBy(e => e.DeviceId).ToDictionary(g => g.Key, g => (Count: g.Count(), Last: g.Max(e => e.At)));
        var list = new List<BaselineDevice>();
        foreach (var pc in ListDeviceSecurity())
        {
            var chosen = pc.Effective is null ? [] : Baselines.Chosen(pc.Effective);
            var missing = baseline.Checks.Where(c => !c.Passes(chosen)).Select(c => c.Setting).ToList();
            var met = baseline.Checks.Count - missing.Count;
            var status = met == 0 ? "missing"
                : pc.Policy is null || pc.Policy.Hash != pc.WantedPolicyHash ? "pending"
                : pc.Policy.Failed > 0 ? "failed"
                : "applied";
            var d = drift.GetValueOrDefault(pc.Id);
            list.Add(new BaselineDevice(pc.Id, pc.Hostname, pc.Group, pc.LastSeen, met, baseline.Checks.Count, missing, status, d.Count, d.Count > 0 ? d.Last : null));
        }
        return list;
    }

    public static BaselineSummary Summarize(IReadOnlyList<BaselineDevice> devices) => new(
        devices.Count,
        devices.Count(d => d.Met == d.Total && d.Status == "applied"),
        devices.Count(d => d.Met > 0 && (d.Met < d.Total || d.Status != "applied")),
        devices.Count == 0 ? 0 : (int)Math.Round(100.0 * devices.Sum(d => d.Status == "applied" ? d.Met : 0) / devices.Sum(d => d.Total)),
        devices.Count(d => d.Drift > 0));
}
