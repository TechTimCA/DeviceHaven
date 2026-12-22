using System.Text.Json;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Data;

public static class DestinationKinds
{
    public const string Discord = "discord";
    public const string Teams = "teams";
    public const string Webhook = "webhook";   // Home Assistant, ntfy, n8n, anything that takes JSON
    public const string Email = "email";
    public static readonly IReadOnlyList<string> All = [Discord, Teams, Webhook, Email];
}

/// <summary>
/// Where an alert goes. Webhook URLs and SMTP passwords are secrets, so the
/// whole config is encrypted at rest and never sent back to the browser.
/// </summary>
public sealed record DestinationConfig(
    string? Url = null,
    string? SmtpHost = null,
    int SmtpPort = 587,
    bool SmtpStartTls = true,
    string? SmtpUser = null,
    string? SmtpPassword = null,
    string? From = null,
    string? To = null);

public sealed record AlertDestination(
    long Id, string Name, string Kind, bool Enabled, string Target,
    DateTimeOffset CreatedAt, DateTimeOffset? LastSentAt, string? LastResult);

/// <summary>Which problems raise alerts, and when.</summary>
public sealed record AlertSettings(
    IReadOnlyList<string>? Kinds = null,
    int OfflineHours = 24,
    int RestartOverdueHours = 48,
    bool NotifyResolved = true,
    int CpuPercent = 90,
    int CpuMinutes = 15,
    int MemoryPercent = 90,
    int MemoryMinutes = 15,
    int DefenderDays = 3)
{
    public static IReadOnlyList<string> DefaultKinds { get; } =
    [
        ProblemKinds.LowDisk, ProblemKinds.DefenderOff, ProblemKinds.DriveProblem,
        ProblemKinds.BatteryWorn, ProblemKinds.UpdateFailed, ProblemKinds.RestartOverdue,
        ProblemKinds.ThreatFound, ProblemKinds.DefenderOutdated, ProblemKinds.ServiceFailed,
    ];

    public AlertSettings Normalize() => this with
    {
        Kinds = (Kinds ?? DefaultKinds).Where(k => ProblemKinds.All.Contains(k)).Distinct().ToList(),
        OfflineHours = Math.Clamp(OfflineHours, 1, 24 * 14),
        RestartOverdueHours = Math.Clamp(RestartOverdueHours, 1, 24 * 14),
        CpuPercent = Math.Clamp(CpuPercent is 0 ? 90 : CpuPercent, 50, 100),
        CpuMinutes = Math.Clamp(CpuMinutes is 0 ? 15 : CpuMinutes, 5, 240),
        MemoryPercent = Math.Clamp(MemoryPercent is 0 ? 90 : MemoryPercent, 50, 100),
        MemoryMinutes = Math.Clamp(MemoryMinutes is 0 ? 15 : MemoryMinutes, 5, 240),
        DefenderDays = Math.Clamp(DefenderDays is 0 ? 3 : DefenderDays, 1, 30),
    };
}

public sealed record ActiveProblem(
    Guid DeviceId, string Hostname, string Key, string Kind, string Title, string Message,
    DateTimeOffset Since, DateTimeOffset? AlertedAt);

public sealed record AlertHistoryEntry(
    long Id, DateTimeOffset At, Guid DeviceId, string Hostname, string Kind, string Title, string Message,
    bool Resolved, string? Delivery);

/// <summary>A problem found on a PC right now (before it's compared with what's already known).</summary>
public sealed record FoundProblem(Guid DeviceId, string Hostname, string Key, string Kind, string Title, string Message);

public sealed partial class Store
{
    private const string AlertSettingsKey = "alerts";

    // ---------- Settings ----------

    public AlertSettings GetAlertSettings()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT value FROM settings WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", AlertSettingsKey);
        var json = cmd.ExecuteScalar() as string;
        return ((json is null ? null : JsonSerializer.Deserialize<AlertSettings>(json, WebJson)) ?? new AlertSettings()).Normalize();
    }

    public AlertSettings SaveAlertSettings(AlertSettings settings)
    {
        var normalized = settings.Normalize();
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO settings (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
        cmd.Parameters.AddWithValue("$k", AlertSettingsKey);
        cmd.Parameters.AddWithValue("$v", JsonSerializer.Serialize(normalized, WebJson));
        cmd.ExecuteNonQuery();
        return normalized;
    }

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    // ---------- Destinations (config is encrypted by the caller) ----------

    public IReadOnlyList<(AlertDestination Info, string ProtectedConfig)> ListDestinations()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, name, kind, enabled, target, created_at, last_sent_at, last_result, config FROM alert_destinations ORDER BY id";
        using var r = cmd.ExecuteReader();
        var list = new List<(AlertDestination, string)>();
        while (r.Read())
        {
            list.Add((new AlertDestination(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt64(3) != 0, r.GetString(4),
                ParseDate(r, 5)!.Value, ParseDate(r, 6), r.IsDBNull(7) ? null : r.GetString(7)), r.GetString(8)));
        }
        return list;
    }

    public long AddDestination(string name, string kind, string target, string protectedConfig)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO alert_destinations (name, kind, enabled, target, config, created_at)
            VALUES ($n, $k, 1, $t, $c, $now) RETURNING id
            """;
        cmd.Parameters.AddWithValue("$n", name);
        cmd.Parameters.AddWithValue("$k", kind);
        cmd.Parameters.AddWithValue("$t", target);
        cmd.Parameters.AddWithValue("$c", protectedConfig);
        cmd.Parameters.AddWithValue("$now", Now);
        return (long)cmd.ExecuteScalar()!;
    }

    public bool SetDestinationEnabled(long id, bool enabled) =>
        Execute("UPDATE alert_destinations SET enabled = $v WHERE id = $id", ("$id", id), ("$v", enabled ? 1 : 0)) == 1;

    public bool DeleteDestination(long id) =>
        Execute("DELETE FROM alert_destinations WHERE id = $id", ("$id", id)) == 1;

    public void RecordDelivery(long id, string result) =>
        Execute("UPDATE alert_destinations SET last_sent_at = $now, last_result = $r WHERE id = $id",
            ("$id", id), ("$r", Clip(result, 300)!), ("$now", Now));

    private int Execute(string sql, params (string Name, object Value)[] args)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        return cmd.ExecuteNonQuery();
    }

    // ---------- Finding problems ----------

    /// <summary>Every problem on every active PC right now, for the kinds that are switched on.</summary>
    public IReadOnlyList<FoundProblem> FindProblems(AlertSettings settings)
    {
        var kinds = settings.Kinds ?? AlertSettings.DefaultKinds;
        var now = Time.GetUtcNow();
        var found = new List<FoundProblem>();
        using var c = Db.Open();

        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT id, hostname, last_seen, inventory_json, reboot_pending FROM devices WHERE revoked = 0";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var id = Guid.Parse(r.GetString(0));
                var host = r.GetString(1);
                var lastSeen = ParseDate(r, 2);

                if (kinds.Contains(ProblemKinds.Offline) && lastSeen is { } seen && now - seen > TimeSpan.FromHours(settings.OfflineHours))
                {
                    found.Add(new FoundProblem(id, host, "offline", ProblemKinds.Offline, "PC is offline",
                        $"Hasn't checked in since {seen.ToLocalTime():MMM d, h:mm tt}."));
                }

                if (!r.IsDBNull(3) && JsonSerializer.Deserialize(r.GetString(3), ProtocolJson.Default.InventorySnapshot) is { } inventory)
                {
                    found.AddRange(HealthRules.Find(inventory)
                        .Where(p => kinds.Contains(p.Kind))
                        .Select(p => new FoundProblem(id, host, p.Key, p.Kind, p.Title, p.Message)));
                }

                if (kinds.Contains(ProblemKinds.RestartOverdue) && !r.IsDBNull(4) && r.GetInt64(4) != 0)
                {
                    found.Add(new FoundProblem(id, host, "restart", ProblemKinds.RestartOverdue, "Restart overdue",
                        "It has been waiting for a restart to finish installing updates."));
                }
            }
        }

        found.AddRange(MonitoringProblems(settings, kinds));

        if (kinds.Contains(ProblemKinds.UpdateFailed))
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                SELECT a.device_id, d.hostname, a.kind, a.key, COALESCE(u.title, a.key), COALESCE(a.message, '')
                FROM update_approvals a
                JOIN devices d ON d.id = a.device_id AND d.revoked = 0
                LEFT JOIN device_updates u ON u.device_id = a.device_id AND u.kind = a.kind AND u.key = a.key
                WHERE a.status = 'failed'
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var detail = r.GetString(5);
                found.Add(new FoundProblem(Guid.Parse(r.GetString(0)), r.GetString(1), $"update:{r.GetString(2)}:{r.GetString(3)}",
                    ProblemKinds.UpdateFailed, "Update failed",
                    $"{r.GetString(4)} didn't install{(detail.Length > 0 ? $": {detail}" : ".")}"));
            }
        }
        return found;
    }

    // ---------- Known problems and history ----------

    public IReadOnlyList<ActiveProblem> ListActiveProblems()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT s.device_id, COALESCE(d.hostname, '?'), s.key, s.kind, s.title, s.message, s.since, s.alerted_at
            FROM alert_state s LEFT JOIN devices d ON d.id = s.device_id
            ORDER BY s.since DESC
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<ActiveProblem>();
        while (r.Read())
        {
            list.Add(new ActiveProblem(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetString(3),
                r.GetString(4), r.GetString(5), ParseDate(r, 6)!.Value, ParseDate(r, 7)));
        }
        return list.Where(x => InScope(x.DeviceId)).ToList();
    }

    public void AddActiveProblem(FoundProblem p) =>
        Execute("""
            INSERT OR IGNORE INTO alert_state (device_id, key, kind, title, message, since)
            VALUES ($d, $k, $kind, $t, $m, $now)
            """, ("$d", p.DeviceId.ToString()), ("$k", p.Key), ("$kind", p.Kind), ("$t", p.Title),
            ("$m", Clip(p.Message, 500)!), ("$now", Now));

    public void UpdateActiveProblem(FoundProblem p) =>
        Execute("UPDATE alert_state SET message = $m WHERE device_id = $d AND key = $k",
            ("$d", p.DeviceId.ToString()), ("$k", p.Key), ("$m", Clip(p.Message, 500)!));

    public void MarkAlerted(Guid deviceId, string key) =>
        Execute("UPDATE alert_state SET alerted_at = $now WHERE device_id = $d AND key = $k",
            ("$d", deviceId.ToString()), ("$k", key), ("$now", Now));

    public void RemoveActiveProblem(Guid deviceId, string key) =>
        Execute("DELETE FROM alert_state WHERE device_id = $d AND key = $k", ("$d", deviceId.ToString()), ("$k", key));

    public void AddAlertHistory(Guid deviceId, string hostname, string kind, string title, string message, bool resolved, string delivery)
    {
        Execute("""
            INSERT INTO alert_history (at, device_id, hostname, kind, title, message, resolved, delivery)
            VALUES ($now, $d, $h, $k, $t, $m, $r, $del)
            """, ("$now", Now), ("$d", deviceId.ToString()), ("$h", hostname), ("$k", kind), ("$t", title),
            ("$m", Clip(message, 500)!), ("$r", resolved ? 1 : 0), ("$del", Clip(delivery, 300)!));
        // Keep the newest 1,000.
        Execute("DELETE FROM alert_history WHERE id NOT IN (SELECT id FROM alert_history ORDER BY id DESC LIMIT 1000)");
    }

    public IReadOnlyList<AlertHistoryEntry> ListAlertHistory(int limit = 100)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, at, device_id, hostname, kind, title, message, resolved, delivery FROM alert_history ORDER BY id DESC LIMIT $l";
        cmd.Parameters.AddWithValue("$l", Math.Clamp(limit, 1, 1000));
        using var r = cmd.ExecuteReader();
        var list = new List<AlertHistoryEntry>();
        while (r.Read())
        {
            list.Add(new AlertHistoryEntry(r.GetInt64(0), ParseDate(r, 1)!.Value, Guid.Parse(r.GetString(2)), r.GetString(3),
                r.GetString(4), r.GetString(5), r.GetString(6), r.GetInt64(7) != 0, r.IsDBNull(8) ? null : r.GetString(8)));
        }
        return list;
    }

    internal static string FormatAge(TimeSpan age) => age.TotalHours >= 48
        ? $"{(int)age.TotalDays} days"
        : age.TotalHours >= 1 ? $"{(int)age.TotalHours} hours" : $"{Math.Max(1, (int)age.TotalMinutes)} minutes";
}
