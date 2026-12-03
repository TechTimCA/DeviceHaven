using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace DeviceHaven.Server.Data;

public static class ScheduleKinds
{
    public const string Script = "script";
    public const string InstallPackage = "package.install";
    public const string UninstallPackage = "package.uninstall";
    public const string Restart = "restart";
    public const string Wake = "wake";
    public const string ScanUpdates = "updates.scan";
    public const string Shutdown = "shutdown";            // after a warning, whoever is signed in
    public const string ShutdownIdle = "shutdown.idle";   // only PCs nobody is signed in to
    public const string Drivers = "drivers";              // driver, BIOS and firmware updates with the maker's tool

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
        { Script, InstallPackage, UninstallPackage, Restart, Wake, ScanUpdates, Shutdown, ShutdownIdle, Drivers };
}

/// <summary>
/// When a job runs, in the server's time zone. Once (on a date), daily, on chosen
/// days of the week, or on one day of the month.
/// </summary>
public sealed record ScheduleWhen(
    string Repeat,                     // once, daily, weekly, monthly
    string Time,                       // "HH:mm"
    string? Date = null,               // "yyyy-MM-dd", for once
    IReadOnlyList<int>? Days = null,   // 0 = Sunday … 6 = Saturday, for weekly
    int? DayOfMonth = null)            // 1–28, for monthly
{
    public string? Problem()
    {
        if (!TimeOnly.TryParseExact(Time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) return "Pick a time.";
        return Repeat switch
        {
            "once" when !DateOnly.TryParseExact(Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) => "Pick a date.",
            "once" or "daily" => null,
            "weekly" when Days is not { Count: > 0 } || Days.Any(d => d is < 0 or > 6) => "Pick at least one day of the week.",
            "weekly" => null,
            "monthly" when DayOfMonth is not (>= 1 and <= 28) => "Pick a day of the month from 1 to 28.",
            "monthly" => null,
            _ => "Choose how often it runs.",
        };
    }

    /// <summary>The first time it runs strictly after <paramref name="after"/> (local time), or null if never again.</summary>
    public DateTime? NextAfter(DateTime after)
    {
        var at = TimeOnly.ParseExact(Time, "HH:mm", CultureInfo.InvariantCulture);
        if (Repeat == "once")
        {
            var once = DateOnly.ParseExact(Date!, "yyyy-MM-dd", CultureInfo.InvariantCulture).ToDateTime(at);
            return once > after ? once : null;
        }
        for (var day = DateOnly.FromDateTime(after); day <= DateOnly.FromDateTime(after).AddDays(62); day = day.AddDays(1))
        {
            var candidate = day.ToDateTime(at);
            if (candidate <= after) continue;
            var matches = Repeat switch
            {
                "daily" => true,
                "weekly" => Days!.Contains((int)day.DayOfWeek),
                "monthly" => day.Day == DayOfMonth,
                _ => false,
            };
            if (matches) return candidate;
        }
        return null;
    }

    public string Describe()
    {
        var days = new[] { "Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat" };
        return Repeat switch
        {
            "once" => $"Once, {Date} at {Time}",
            "daily" => $"Every day at {Time}",
            "weekly" => $"{string.Join(", ", Days!.Order().Select(d => days[d]))} at {Time}",
            "monthly" => $"Day {DayOfMonth} of each month at {Time}",
            _ => Repeat,
        };
    }
}

/// <summary>Which PCs a job goes to: every PC, or chosen groups and PCs.</summary>
public sealed record ScheduleTargets(bool AllPcs, IReadOnlyList<long>? GroupIds, IReadOnlyList<Guid>? DeviceIds)
{
    public bool IsEmpty => !AllPcs && (GroupIds?.Count ?? 0) == 0 && (DeviceIds?.Count ?? 0) == 0;
}

public sealed record ScheduledJob(
    long Id,
    string Name,
    bool Enabled,
    string Kind,
    string? ItemId,          // script id or package id
    int? RestartMinutes,
    string? Message,
    ScheduleTargets Targets,
    ScheduleWhen When,
    bool WakeFirst,
    int CatchUpHours,        // PCs that were off get it when they come back within this many hours (0 = only PCs on at the time)
    DateTimeOffset? LastRunAt,
    string? LastResult,
    DateTimeOffset? NextRunAt,
    DateTimeOffset CreatedAt,
    string CreatedBy);

public sealed record ScheduleSave(
    string Name, bool Enabled, string Kind, string? ItemId, int? RestartMinutes, string? Message,
    ScheduleTargets Targets, ScheduleWhen When, bool WakeFirst, int CatchUpHours);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ScheduleWhen))]
[JsonSerializable(typeof(ScheduleTargets))]
internal sealed partial class ScheduleJson : JsonSerializerContext;

public sealed partial class Store
{
    // ---------- Scheduled jobs ----------

    private const string ScheduleColumns =
        "id, name, enabled, kind, item_id, restart_minutes, message, targets, schedule, wake_first, catch_up_hours, last_run_at, last_result, created_at, created_by, woke_for";

    public IReadOnlyList<ScheduledJob> ListSchedules()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {ScheduleColumns} FROM scheduled_jobs ORDER BY name COLLATE NOCASE";
        using var r = cmd.ExecuteReader();
        var list = new List<ScheduledJob>();
        while (r.Read()) list.Add(ReadSchedule(r));
        return list;
    }

    public ScheduledJob? GetSchedule(long id) => ListSchedules().FirstOrDefault(s => s.Id == id);

    private ScheduledJob ReadSchedule(SqliteDataReader r)
    {
        var when = JsonSerializer.Deserialize(r.GetString(8), ScheduleJson.Default.ScheduleWhen)!;
        var created = ParseDate(r, 13)!.Value;
        var last = ParseDate(r, 11);
        var enabled = r.GetInt64(2) != 0;
        return new ScheduledJob(r.GetInt64(0), r.GetString(1), enabled, r.GetString(3),
            r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetInt32(5), r.IsDBNull(6) ? null : r.GetString(6),
            JsonSerializer.Deserialize(r.GetString(7), ScheduleJson.Default.ScheduleTargets)!, when,
            r.GetInt64(9) != 0, r.GetInt32(10), last, r.IsDBNull(12) ? null : r.GetString(12),
            enabled ? NextRun(when, last ?? created) : null, created, r.GetString(14));
    }

    /// <summary>The next run after <paramref name="after"/>, worked out in the server's time zone.</summary>
    public DateTimeOffset? NextRun(ScheduleWhen when, DateTimeOffset after)
    {
        var zone = Time.LocalTimeZone;
        var local = TimeZoneInfo.ConvertTime(after, zone).DateTime;
        if (when.NextAfter(local) is not { } next) return null;
        // A time skipped by a clock change (spring forward) runs an hour later.
        if (zone.IsInvalidTime(next)) next = next.AddHours(1);
        return new DateTimeOffset(next, zone.GetUtcOffset(next));
    }

    public long SaveSchedule(long? id, ScheduleSave s, string actor)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = id is null
            ? """
              INSERT INTO scheduled_jobs (name, enabled, kind, item_id, restart_minutes, message, targets, schedule, wake_first, catch_up_hours, created_at, created_by)
              VALUES ($name, $enabled, $kind, $item, $restart, $message, $targets, $schedule, $wake, $catchup, $now, $by)
              RETURNING id
              """
            : """
              UPDATE scheduled_jobs SET name = $name, enabled = $enabled, kind = $kind, item_id = $item, restart_minutes = $restart,
                  message = $message, targets = $targets, schedule = $schedule, wake_first = $wake, catch_up_hours = $catchup,
                  -- a new time counts from now, so changing it never fires a run that was "missed"
                  last_run_at = CASE WHEN schedule <> $schedule OR enabled = 0 THEN $now ELSE last_run_at END
              WHERE id = $id
              RETURNING id
              """;
        cmd.Parameters.AddWithValue("$id", (object?)id ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$name", Clip(s.Name, 100));
        cmd.Parameters.AddWithValue("$enabled", s.Enabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$kind", s.Kind);
        cmd.Parameters.AddWithValue("$item", (object?)s.ItemId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$restart", (object?)s.RestartMinutes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$message", s.Message is null ? DBNull.Value : Clip(s.Message, 500));
        cmd.Parameters.AddWithValue("$targets", JsonSerializer.Serialize(s.Targets, ScheduleJson.Default.ScheduleTargets));
        cmd.Parameters.AddWithValue("$schedule", JsonSerializer.Serialize(s.When, ScheduleJson.Default.ScheduleWhen));
        cmd.Parameters.AddWithValue("$wake", s.WakeFirst ? 1 : 0);
        cmd.Parameters.AddWithValue("$catchup", Math.Clamp(s.CatchUpHours, 0, 168));
        cmd.Parameters.AddWithValue("$now", Now);
        cmd.Parameters.AddWithValue("$by", Clip(actor, 128));
        return cmd.ExecuteScalar() is long saved ? saved : 0;
    }

    public bool DeleteSchedule(long id) => Execute("DELETE FROM scheduled_jobs WHERE id = $id", ("$id", id)) == 1;

    /// <summary>Records a run (or a skipped one). A one-time job switches itself off.</summary>
    public void MarkScheduleRun(long id, DateTimeOffset runFor, string result, bool once) =>
        Execute("UPDATE scheduled_jobs SET last_run_at = $at, last_result = $r, enabled = CASE WHEN $once = 1 THEN 0 ELSE enabled END WHERE id = $id",
            ("$id", id), ("$at", runFor.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)), ("$r", Clip(result, 500)), ("$once", once ? 1 : 0));

    /// <summary>True the first time it's called for a given run, so PCs are woken once per run.</summary>
    public bool ClaimWake(long id, DateTimeOffset runFor)
    {
        var key = runFor.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        return Execute("UPDATE scheduled_jobs SET woke_for = $k WHERE id = $id AND (woke_for IS NULL OR woke_for <> $k)", ("$id", id), ("$k", key)) == 1;
    }

    /// <summary>The PCs a job goes to right now (groups are looked up at run time, so new PCs are included).</summary>
    public IReadOnlyList<DeviceSummary> ScheduleTargetsNow(ScheduleTargets targets)
    {
        var active = ListDevices().Where(d => !d.Revoked).ToList();
        if (targets.AllPcs) return active;
        var groups = targets.GroupIds?.ToHashSet() ?? [];
        var devices = targets.DeviceIds?.ToHashSet() ?? [];
        return active.Where(d => groups.Contains(d.GroupId) || devices.Contains(d.Id)).ToList();
    }
}
