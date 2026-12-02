using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Data;

public static class AutomationTriggers
{
    public const string Problem = "problem";     // a problem (as alerts find them) starts on a PC
    public const string Enrolled = "enrolled";   // a PC joins DeviceHaven
    public const string JoinedGroup = "joined";  // a PC is moved into a group
    public static readonly IReadOnlyList<string> All = [Problem, Enrolled, JoinedGroup];
}

public static class AutomationActions
{
    public const string Script = "script";       // a saved script (Target = its id)
    public const string Library = "library";     // a ready-made script (Target = its id)
    public const string App = "app";             // install a catalog app (Target = winget id)
    public const string Package = "package";     // install one of your packages (Target = its id)
    public const string Message = "message";     // a message on the PC's screen (Text, Title)
    public const string Restart = "restart";     // ask for a restart within Minutes (Text = reason)
    public const string Defender = "defender";   // Defender: Target = quick, full or update
    public const string Group = "group";         // move the PC to a group (Target = group id)
    public const string Notify = "notify";       // send to your alert destinations (Text)
    public static readonly IReadOnlyList<string> All = [Script, Library, App, Package, Message, Restart, Defender, Group, Notify];
}

public sealed record AutomationTrigger(string Kind, string? ProblemKind = null, long? GroupId = null);

public sealed record AutomationAction(string Kind, string? Target = null, string? Text = null, string? Title = null, int? Minutes = null);

/// <summary>When something happens to a PC (in the chosen groups), do these things, at most once per cooldown per PC.</summary>
public sealed record AutomationSpec(
    string Name,
    bool Enabled,
    AutomationTrigger Trigger,
    IReadOnlyList<AutomationAction> Actions,
    IReadOnlyList<long>? GroupIds = null,
    int CooldownMinutes = 60)
{
    public const int MaxActions = 6;
    public static readonly IReadOnlyList<int> Cooldowns = [0, 60, 360, 1440, 10080];
}

public sealed record AutomationRule(long Id, AutomationSpec Spec, DateTimeOffset UpdatedAt, string UpdatedBy, DateTimeOffset? LastRunAt, int Runs);

public sealed record AutomationRun(long Id, long RuleId, string RuleName, Guid DeviceId, string Hostname, DateTimeOffset At, string Reason, string Result, bool Ok);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AutomationSpec))]
internal sealed partial class AutomationJson : JsonSerializerContext;

public sealed partial class Store
{
    public IReadOnlyList<AutomationRule> ListAutomations()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT r.id, r.spec, r.updated_at, r.updated_by,
                   (SELECT MAX(at) FROM automation_runs x WHERE x.rule_id = r.id), (SELECT COUNT(*) FROM automation_runs x WHERE x.rule_id = r.id)
            FROM automation_rules r ORDER BY r.id
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<AutomationRule>();
        while (r.Read())
        {
            if (JsonSerializer.Deserialize(r.GetString(1), AutomationJson.Default.AutomationSpec) is not { } spec) continue;
            list.Add(new AutomationRule(r.GetInt64(0), spec, DateTimeOffset.Parse(r.GetString(2), CultureInfo.InvariantCulture), r.GetString(3),
                r.IsDBNull(4) ? null : DateTimeOffset.Parse(r.GetString(4), CultureInfo.InvariantCulture), r.GetInt32(5)));
        }
        return list;
    }

    public long SaveAutomation(long? id, AutomationSpec spec, string actor)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = id is null
            ? "INSERT INTO automation_rules (spec, updated_at, updated_by) VALUES ($s, $now, $by) RETURNING id"
            : "UPDATE automation_rules SET spec = $s, updated_at = $now, updated_by = $by WHERE id = $id RETURNING id";
        cmd.Parameters.AddWithValue("$s", JsonSerializer.Serialize(spec, AutomationJson.Default.AutomationSpec));
        cmd.Parameters.AddWithValue("$now", Now);
        cmd.Parameters.AddWithValue("$by", actor);
        if (id is not null) cmd.Parameters.AddWithValue("$id", id.Value);
        return cmd.ExecuteScalar() is long saved ? saved : 0;
    }

    public bool DeleteAutomation(long id)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM automation_seen WHERE rule_id = $id; DELETE FROM automation_rules WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteNonQuery() > 0;
    }

    public DateTimeOffset? LastAutomationRun(long ruleId, Guid deviceId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT MAX(at) FROM automation_runs WHERE rule_id = $r AND device_id = $d";
        cmd.Parameters.AddWithValue("$r", ruleId);
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        return cmd.ExecuteScalar() is string at ? DateTimeOffset.Parse(at, CultureInfo.InvariantCulture) : null;
    }

    public void AddAutomationRun(long ruleId, string ruleName, Guid deviceId, string hostname, string reason, string result, bool ok)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO automation_runs (rule_id, rule_name, device_id, hostname, at, reason, result, ok) VALUES ($r, $n, $d, $h, $now, $why, $res, $ok);
            DELETE FROM automation_runs WHERE at < $old;
            """;
        cmd.Parameters.AddWithValue("$r", ruleId);
        cmd.Parameters.AddWithValue("$n", ruleName);
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        cmd.Parameters.AddWithValue("$h", hostname);
        cmd.Parameters.AddWithValue("$now", Now);
        cmd.Parameters.AddWithValue("$why", reason.Length > 300 ? reason[..300] : reason);
        cmd.Parameters.AddWithValue("$res", result.Length > 1000 ? result[..1000] : result);
        cmd.Parameters.AddWithValue("$ok", ok ? 1 : 0);
        cmd.Parameters.AddWithValue("$old", Time.GetUtcNow().AddDays(-90).ToString("O", CultureInfo.InvariantCulture));
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<AutomationRun> ListAutomationRuns(long? ruleId = null, int limit = 200)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT id, rule_id, rule_name, device_id, hostname, at, reason, result, ok FROM automation_runs
            {(ruleId is null ? "" : "WHERE rule_id = $r")} ORDER BY id DESC LIMIT $limit
            """;
        if (ruleId is not null) cmd.Parameters.AddWithValue("$r", ruleId.Value);
        cmd.Parameters.AddWithValue("$limit", limit);
        using var r = cmd.ExecuteReader();
        var list = new List<AutomationRun>();
        while (r.Read())
            list.Add(new AutomationRun(r.GetInt64(0), r.GetInt64(1), r.GetString(2), Guid.Parse(r.GetString(3)), r.GetString(4),
                DateTimeOffset.Parse(r.GetString(5), CultureInfo.InvariantCulture), r.GetString(6), r.GetString(7), r.GetInt64(8) == 1));
        return list;
    }

    /// <summary>Problems a rule has already acted on (rule, PC, problem key), so each start acts once.</summary>
    public HashSet<(long RuleId, Guid DeviceId, string Key)> ListAutomationSeen()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT rule_id, device_id, problem_key FROM automation_seen";
        using var r = cmd.ExecuteReader();
        var set = new HashSet<(long, Guid, string)>();
        while (r.Read()) set.Add((r.GetInt64(0), Guid.Parse(r.GetString(1)), r.GetString(2)));
        return set;
    }

    public void SetAutomationSeen(long ruleId, Guid deviceId, string key, bool seen)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = seen
            ? "INSERT OR IGNORE INTO automation_seen (rule_id, device_id, problem_key) VALUES ($r, $d, $k)"
            : "DELETE FROM automation_seen WHERE rule_id = $r AND device_id = $d AND problem_key = $k";
        cmd.Parameters.AddWithValue("$r", ruleId);
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        cmd.Parameters.AddWithValue("$k", key);
        cmd.ExecuteNonQuery();
    }
}
