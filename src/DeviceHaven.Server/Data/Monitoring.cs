using System.Globalization;
using System.Text.Json;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Data;

/// <summary>One point on a performance chart (a minute, a few minutes or an hour).</summary>
public sealed record PerfPoint(DateTimeOffset At, double Cpu, double CpuMax, double Memory, double MemoryMax, double DiskFree, long NetIn, long NetOut);

/// <summary>A PC's Defender report and when it arrived.</summary>
public sealed record DeviceDefender(Guid Id, string Hostname, string Group, DateTimeOffset? LastSeen, DefenderReport? Report, DateTimeOffset? ReportAt);

public sealed partial class Store
{
    public static readonly TimeSpan MinuteRetention = TimeSpan.FromDays(3);
    public static readonly TimeSpan HourRetention = TimeSpan.FromDays(90);
    private DateTimeOffset _lastPerfPrune;

    // ---------- Performance ----------

    /// <summary>Saves the minutes a PC sent (ignoring repeats and anything odd), and adds them to the hourly figures.</summary>
    public int SavePerf(Guid deviceId, IReadOnlyList<PerfSample> samples)
    {
        var now = Time.GetUtcNow();
        var saved = 0;
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        foreach (var s in samples.Take(2000))
        {
            if (s.At > now.AddMinutes(10) || now - s.At > MinuteRetention) continue;
            var minute = s.At.ToUnixTimeSeconds() / 60 * 60;
            double Pct(double v) => double.IsFinite(v) ? Math.Clamp(Math.Round(v, 1), 0, 100) : 0;
            long Rate(long v) => Math.Clamp(v, 0, 100_000_000_000);
            using var insert = c.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = """
                INSERT OR IGNORE INTO perf_minute (device_id, at, cpu, cpu_max, mem, disk_free, net_in, net_out)
                VALUES ($d, $at, $cpu, $cpuMax, $mem, $disk, $in, $out)
                """;
            insert.Parameters.AddWithValue("$d", deviceId.ToString());
            insert.Parameters.AddWithValue("$at", minute);
            insert.Parameters.AddWithValue("$cpu", Pct(s.Cpu));
            insert.Parameters.AddWithValue("$cpuMax", Pct(Math.Max(s.Cpu, s.CpuMax)));
            insert.Parameters.AddWithValue("$mem", Pct(s.Memory));
            insert.Parameters.AddWithValue("$disk", Pct(s.DiskFree));
            insert.Parameters.AddWithValue("$in", Rate(s.NetIn));
            insert.Parameters.AddWithValue("$out", Rate(s.NetOut));
            if (insert.ExecuteNonQuery() == 0) continue;
            saved++;

            using var hour = c.CreateCommand();
            hour.Transaction = tx;
            hour.CommandText = """
                INSERT INTO perf_hour (device_id, at, n, cpu_sum, cpu_max, mem_sum, mem_max, disk_free, net_in_sum, net_out_sum)
                VALUES ($d, $h, 1, $cpu, $cpuMax, $mem, $mem, $disk, $in, $out)
                ON CONFLICT(device_id, at) DO UPDATE SET
                    n = n + 1, cpu_sum = cpu_sum + $cpu, cpu_max = MAX(cpu_max, $cpuMax), mem_sum = mem_sum + $mem,
                    mem_max = MAX(mem_max, $mem), disk_free = MIN(disk_free, $disk), net_in_sum = net_in_sum + $in, net_out_sum = net_out_sum + $out
                """;
            hour.Parameters.AddWithValue("$d", deviceId.ToString());
            hour.Parameters.AddWithValue("$h", minute / 3600 * 3600);
            hour.Parameters.AddWithValue("$cpu", Pct(s.Cpu));
            hour.Parameters.AddWithValue("$cpuMax", Pct(Math.Max(s.Cpu, s.CpuMax)));
            hour.Parameters.AddWithValue("$mem", Pct(s.Memory));
            hour.Parameters.AddWithValue("$disk", Pct(s.DiskFree));
            hour.Parameters.AddWithValue("$in", Rate(s.NetIn));
            hour.Parameters.AddWithValue("$out", Rate(s.NetOut));
            hour.ExecuteNonQuery();
        }
        tx.Commit();

        if (now - _lastPerfPrune > TimeSpan.FromHours(1))
        {
            _lastPerfPrune = now;
            Execute("DELETE FROM perf_minute WHERE at < $t", ("$t", (now - MinuteRetention).ToUnixTimeSeconds()));
            Execute("DELETE FROM perf_hour WHERE at < $t", ("$t", (now - HourRetention).ToUnixTimeSeconds()));
        }
        return saved;
    }

    /// <summary>Points for a chart: the last hour by the minute, a day in 5-minute steps, a week or a month by the hour.</summary>
    public IReadOnlyList<PerfPoint> GetPerf(Guid deviceId, string range)
    {
        var now = Time.GetUtcNow();
        var (span, step, hourly) = range switch
        {
            "1h" => (TimeSpan.FromHours(1), 60, false),
            "7d" => (TimeSpan.FromDays(7), 3600, true),
            "30d" => (TimeSpan.FromDays(30), 3600 * 3, true),
            _ => (TimeSpan.FromHours(24), 300, false),
        };
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = hourly
            ? """
              SELECT at / $step * $step AS b, SUM(cpu_sum) / SUM(n), MAX(cpu_max), SUM(mem_sum) / SUM(n), MAX(mem_max), MIN(disk_free),
                     SUM(net_in_sum) / SUM(n), SUM(net_out_sum) / SUM(n)
              FROM perf_hour WHERE device_id = $d AND at >= $since GROUP BY b ORDER BY b
              """
            : """
              SELECT at / $step * $step AS b, AVG(cpu), MAX(cpu_max), AVG(mem), MAX(mem), MIN(disk_free), AVG(net_in), AVG(net_out)
              FROM perf_minute WHERE device_id = $d AND at >= $since GROUP BY b ORDER BY b
              """;
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        cmd.Parameters.AddWithValue("$since", (now - span).ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$step", step);
        using var r = cmd.ExecuteReader();
        var list = new List<PerfPoint>();
        while (r.Read())
        {
            list.Add(new PerfPoint(DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(0)), Math.Round(r.GetDouble(1), 1), r.GetDouble(2),
                Math.Round(r.GetDouble(3), 1), r.GetDouble(4), r.GetDouble(5), (long)r.GetDouble(6), (long)r.GetDouble(7)));
        }
        return list;
    }

    /// <summary>Each PC's average CPU and memory over the last few minutes, and how many minutes that covers.</summary>
    private Dictionary<Guid, (double Cpu, double Memory, int Minutes)> RecentPerf(int minutes)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT device_id, AVG(cpu), AVG(mem), COUNT(*) FROM perf_minute WHERE at >= $since GROUP BY device_id";
        cmd.Parameters.AddWithValue("$since", (Time.GetUtcNow() - TimeSpan.FromMinutes(minutes)).ToUnixTimeSeconds());
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<Guid, (double, double, int)>();
        while (r.Read()) map[Guid.Parse(r.GetString(0))] = (r.GetDouble(1), r.GetDouble(2), r.GetInt32(3));
        return map;
    }

    // ---------- Defender ----------

    public void SaveDefender(Guid deviceId, DefenderReport report, string? hash) =>
        Execute("UPDATE devices SET defender_json = $j, defender_hash = $h, defender_at = $now WHERE id = $id",
            ("$id", deviceId.ToString()), ("$j", JsonSerializer.Serialize(report, ProtocolJson.Default.DefenderReport)),
            ("$h", (object?)hash ?? DBNull.Value), ("$now", Now));

    public string? GetDefenderHash(Guid deviceId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT defender_hash FROM devices WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", deviceId.ToString());
        return cmd.ExecuteScalar() as string;
    }

    public IReadOnlyList<DeviceDefender> ListDefender()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT d.id, d.hostname, COALESCE(g.name, 'Everyone'), d.last_seen, d.defender_json, d.defender_at
            FROM devices d LEFT JOIN device_groups g ON g.id = COALESCE(d.group_id, 1)
            WHERE d.revoked = 0 ORDER BY d.hostname COLLATE NOCASE
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<DeviceDefender>();
        while (r.Read())
        {
            list.Add(new DeviceDefender(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), ParseDate(r, 3),
                r.IsDBNull(4) ? null : JsonSerializer.Deserialize(r.GetString(4), ProtocolJson.Default.DefenderReport), ParseDate(r, 5)));
        }
        return list.Where(x => InScope(x.Id)).ToList();
    }

    /// <summary>Problems from performance and Defender, for the alert check.</summary>
    private IEnumerable<FoundProblem> MonitoringProblems(AlertSettings settings, IReadOnlyCollection<string> kinds)
    {
        var now = Time.GetUtcNow();
        if (kinds.Contains(ProblemKinds.CpuHigh) || kinds.Contains(ProblemKinds.MemoryHigh))
        {
            var hosts = ListDevices().Where(d => !d.Revoked).ToDictionary(d => d.Id, d => d.Hostname);
            foreach (var (kind, minutes, limit, pick, what) in new[]
            {
                (ProblemKinds.CpuHigh, settings.CpuMinutes, settings.CpuPercent, (Func<(double Cpu, double Memory, int Minutes), double>)(p => p.Cpu), "CPU"),
                (ProblemKinds.MemoryHigh, settings.MemoryMinutes, settings.MemoryPercent, p => p.Memory, "Memory"),
            })
            {
                if (!kinds.Contains(kind)) continue;
                foreach (var (id, p) in RecentPerf(minutes))
                {
                    if (!hosts.TryGetValue(id, out var host) || p.Minutes < minutes * 0.8 || pick(p) < limit) continue;
                    yield return new FoundProblem(id, host, kind, kind, $"{what} busy",
                        $"{what} has averaged {Math.Round(pick(p)):0}% for the last {minutes} minutes.");
                }
            }
        }

        if (!kinds.Contains(ProblemKinds.ThreatFound) && !kinds.Contains(ProblemKinds.DefenderOutdated)) yield break;
        foreach (var d in ListDefender())
        {
            if (d.Report is not { } r) continue;
            if (kinds.Contains(ProblemKinds.ThreatFound))
            {
                foreach (var t in r.Detections.Where(t => t.Active && now - t.DetectedAt < TimeSpan.FromDays(30)))
                {
                    yield return new FoundProblem(d.Id, d.Hostname, $"threat:{t.Id}", ProblemKinds.ThreatFound, "Threat found",
                        $"{t.Threat} ({t.Severity.ToLowerInvariant()}): {t.Status.ToLowerInvariant()}{(t.Resource is { } res ? $", {res}" : "")}");
                }
            }
            if (kinds.Contains(ProblemKinds.DefenderOutdated) && r.Antivirus == true && r.SignatureUpdated is { } updated
                && now - updated > TimeSpan.FromDays(settings.DefenderDays))
            {
                yield return new FoundProblem(d.Id, d.Hostname, "defender_outdated", ProblemKinds.DefenderOutdated, "Virus definitions out of date",
                    $"Defender's definitions are {Math.Floor((now - updated).TotalDays):0} days old.");
            }
        }
    }
}
