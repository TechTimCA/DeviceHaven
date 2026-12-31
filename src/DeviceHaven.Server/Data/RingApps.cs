using System.Globalization;
using System.Text.Json;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Data;

/// <summary>One app version in a ring. <see cref="State"/>: done, failed, installing, open (waiting for people to close it), scheduled, after (the ring before), approve or paused.</summary>
public sealed record RingAppUpdate(string Id, string Name, string? From, string? Version, int Updated, int Failed, int Open, int Total, string State, DateTimeOffset? Starts, string? Detail);

/// <summary>App updates in a ring, and trying again when somebody had the app open.</summary>
public sealed partial class Store
{
    private static readonly TimeSpan OpenRetry = TimeSpan.FromMinutes(45);

    /// <summary>After this long waiting quietly for an app to be closed, people are asked to close it.</summary>
    public static readonly TimeSpan OpenAskAfter = TimeSpan.FromDays(7);

    /// <summary>Sends app updates again that found the app open, about once an hour until it's closed.</summary>
    internal int RetryOpenApps(Guid deviceId)
    {
        var now = Time.GetUtcNow();
        var due = new List<(string Key, DateTimeOffset Approved)>();
        using var c = Db.Open();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                SELECT a.key, a.approved_at FROM update_approvals a
                JOIN device_updates u ON u.device_id = a.device_id AND u.kind = a.kind AND u.key = a.key
                WHERE a.device_id = $d AND a.kind = 'app' AND a.status = 'approved' AND a.completed_at IS NOT NULL AND a.completed_at <= $due
                  AND NOT EXISTS (SELECT 1 FROM update_marks m WHERE m.kind = a.kind AND m.key = a.key AND m.mark = 'paused')
                  AND NOT EXISTS (SELECT 1 FROM update_declines x WHERE x.kind = a.kind AND x.key = a.key)
                """;
            cmd.Parameters.AddWithValue("$d", deviceId.ToString());
            cmd.Parameters.AddWithValue("$due", (now - OpenRetry).ToString("O", CultureInfo.InvariantCulture));
            using var r = cmd.ExecuteReader();
            while (r.Read()) due.Add((r.GetString(0), ParseDate(r, 1)!.Value));
        }
        var asked = RetryMacUpdates(deviceId, now, c);
        if (due.Count == 0) return asked;
        var mode = RingFor(deviceId).Ring?.Settings.IfAppOpen ?? OpenAppModes.Wait;
        using var tx = c.BeginTransaction();
        foreach (var group in due.GroupBy(x => mode == OpenAppModes.Wait && now - x.Approved > OpenAskAfter ? OpenAppModes.Ask : mode))
        {
            var payload = JsonSerializer.Serialize(new InstallUpdatesPayload(group.Select(x => x.Key).ToList(), group.Key), ProtocolJson.Default.InstallUpdatesPayload);
            var command = CreateCommand(deviceId, CommandKinds.InstallAppUpdates, payload, "DeviceHaven (app was open)", c, tx);
            foreach (var (key, _) in group)
                Exec(c, tx, "UPDATE update_approvals SET command_id = $c, completed_at = NULL WHERE device_id = $d AND kind = 'app' AND key = $k",
                    ("$c", command.ToString()), ("$d", deviceId.ToString()), ("$k", key));
        }
        tx.Commit();
        return due.Count;
    }

    /// <summary>
    /// macOS updates the person at the Mac was asked for, and that macOS no longer lists: installed when the Mac now has
    /// that version. Otherwise it's only forgotten after two weeks, because macOS also lists nothing when it can't reach Apple.
    /// </summary>
    private void FinishMacUpdates(Guid deviceId, DateTimeOffset now, Microsoft.Data.Sqlite.SqliteConnection c)
    {
        var gone = new List<(string Key, string Title, string Version, string By, DateTimeOffset Asked)>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                SELECT a.key, COALESCE(f.title, a.key), d.os_version, a.approved_by, a.completed_at FROM update_approvals a
                JOIN devices d ON d.id = a.device_id LEFT JOIN update_first_seen f ON f.kind = a.kind AND f.key = a.key
                WHERE a.device_id = $d AND a.kind = 'macos' AND a.status = 'approved' AND a.completed_at IS NOT NULL
                  AND NOT EXISTS (SELECT 1 FROM device_updates u WHERE u.device_id = a.device_id AND u.kind = a.kind AND u.key = a.key)
                """;
            cmd.Parameters.AddWithValue("$d", deviceId.ToString());
            using var r = cmd.ExecuteReader();
            while (r.Read()) gone.Add((r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), ParseDate(r, 4)!.Value));
        }
        foreach (var (key, title, has, by, asked) in gone)
        {
            var version = title.Split(' ')[^1];
            var installed = title.StartsWith("macOS ", StringComparison.Ordinal) && char.IsAsciiDigit(version[0]) && VersionOrder.Instance.Compare(has, version) >= 0;
            if (!installed && now - asked < TimeSpan.FromDays(14)) continue;
            using var tx = c.BeginTransaction();
            if (installed)
                Exec(c, tx, "INSERT INTO update_history (device_id, kind, key, version, status, message, at, approved_by) VALUES ($d, 'macos', $k, $v, 'installed', 'Installed at the Mac', $now, $by)",
                    ("$d", deviceId.ToString()), ("$k", key), ("$v", version), ("$now", Now), ("$by", by));
            Exec(c, tx, "DELETE FROM update_approvals WHERE device_id = $d AND kind = 'macos' AND key = $k", ("$d", deviceId.ToString()), ("$k", key));
            tx.Commit();
        }
    }

    /// <summary>macOS updates only the person at the Mac can start: they're asked again every day until it's installed.</summary>
    private int RetryMacUpdates(Guid deviceId, DateTimeOffset now, Microsoft.Data.Sqlite.SqliteConnection c)
    {
        FinishMacUpdates(deviceId, now, c);
        var keys = new List<string>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                SELECT a.key FROM update_approvals a JOIN device_updates u ON u.device_id = a.device_id AND u.kind = a.kind AND u.key = a.key
                WHERE a.device_id = $d AND a.kind = 'macos' AND a.status = 'approved' AND a.completed_at IS NOT NULL AND a.completed_at <= $due
                  AND NOT EXISTS (SELECT 1 FROM update_declines x WHERE x.kind = a.kind AND x.key = a.key)
                """;
            cmd.Parameters.AddWithValue("$d", deviceId.ToString());
            cmd.Parameters.AddWithValue("$due", (now - TimeSpan.FromHours(22)).ToString("O", CultureInfo.InvariantCulture));
            using var r = cmd.ExecuteReader();
            while (r.Read()) keys.Add(r.GetString(0));
        }
        if (keys.Count == 0) return 0;
        using var tx = c.BeginTransaction();
        var command = CreateCommand(deviceId, CommandKinds.InstallMacUpdates, JsonSerializer.Serialize(new InstallUpdatesPayload(keys), ProtocolJson.Default.InstallUpdatesPayload), "DeviceHaven (waiting for the person)", c, tx);
        foreach (var key in keys)
            Exec(c, tx, "UPDATE update_approvals SET command_id = $c, completed_at = NULL WHERE device_id = $d AND kind = 'macos' AND key = $k", ("$c", command.ToString()), ("$d", deviceId.ToString()), ("$k", key));
        tx.Commit();
        return keys.Count;
    }

    /// <summary>App versions waiting or installed in this ring in the last 30 days, newest first.</summary>
    public IReadOnlyList<RingAppUpdate> RingApps(long ringId)
    {
        var resolver = RingResolver();
        if (resolver.Get(ringId) is not { } ring) return [];
        var members = RingMembers(ringId, resolver).Where(InScope).ToList();
        var ids = JsonSerializer.Serialize(members.Select(m => m.ToString()).ToList());
        var gate = ring.Settings.GateRingId is { } g && g != ring.Id ? resolver.Get(g) : null;
        var gateMembers = gate is null ? null : RingMembers(gate.Id, resolver);
        var since = Time.GetUtcNow().AddDays(-30).ToString("O", CultureInfo.InvariantCulture);

        using var c = Db.Open();
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Per app version: PCs still listing it, then the newest result of each PC.
        var pcs = new Dictionary<(string Key, string? Version), Dictionary<string, (string Status, string? Message, string? From)>>();
        var seen = new Dictionary<(string Key, string? Version), DateTimeOffset>();
        Dictionary<string, (string Status, string? Message, string? From)> At(string key, string? version) =>
            pcs.TryGetValue((key, version), out var d) ? d : pcs[(key, version)] = [];
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                SELECT h.key, h.version, h.device_id, h.status, h.message, h.at, (SELECT MAX(title) FROM device_updates t WHERE t.kind = 'app' AND t.key = h.key)
                FROM update_history h WHERE h.kind = 'app' AND h.at >= $since AND h.device_id IN (SELECT value FROM json_each($ids)) ORDER BY h.rowid
                """;
            cmd.Parameters.AddWithValue("$since", since);
            cmd.Parameters.AddWithValue("$ids", ids);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var version = r.IsDBNull(1) ? null : r.GetString(1);
                At(r.GetString(0), version)[r.GetString(2)] = (r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), null);
                seen[(r.GetString(0), version)] = ParseDate(r, 5)!.Value;
                if (!r.IsDBNull(6)) names[r.GetString(0)] = r.GetString(6);
            }
        }
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                SELECT u.key, u.available_version, u.device_id, u.title, u.current_version, a.status, a.message, a.completed_at, f.first_seen_at
                FROM device_updates u
                LEFT JOIN update_approvals a ON a.device_id = u.device_id AND a.kind = u.kind AND a.key = u.key
                LEFT JOIN update_first_seen f ON f.kind = 'app' AND f.key = CASE WHEN u.available_version IS NOT NULL THEN u.key || '@' || u.available_version ELSE u.key END
                WHERE u.kind = 'app' AND u.device_id IN (SELECT value FROM json_each($ids))
                  AND NOT EXISTS (SELECT 1 FROM update_declines x WHERE x.kind = u.kind AND x.key = u.key)
                """;
            cmd.Parameters.AddWithValue("$ids", ids);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var version = r.IsDBNull(1) ? null : r.GetString(1);
                var status = r.IsDBNull(5) ? "waiting" : r.GetString(5);
                if (status == "approved" && !r.IsDBNull(7)) status = "open";
                At(r.GetString(0), version)[r.GetString(2)] = (status, r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(4) ? null : r.GetString(4));
                names[r.GetString(0)] = r.GetString(3);
                if (ParseDate(r, 8) is { } first) seen[(r.GetString(0), version)] = first;
            }
        }

        var list = new List<(RingAppUpdate Row, DateTimeOffset At)>();
        foreach (var ((key, version), on) in pcs)
        {
            int Count(string status) => on.Values.Count(v => v.Status == status);
            var (updated, failed, open, waiting, approved) = (Count("installed"), Count("failed"), Count("open"), Count("waiting"), Count("approved"));
            var first = seen.GetValueOrDefault((key, version));
            string state;
            DateTimeOffset? starts = null;
            string? detail = null;
            if (failed > 0) (state, detail) = ("failed", on.Values.First(v => v.Status == "failed").Message);
            else if (open > 0) state = "open";
            else if (approved > 0) state = "installing";
            else if (waiting == 0) state = "done";
            else if (ring.Settings.Paused) state = "paused";
            else if (!RingAllowsApp(ring.Settings, key, TimeSpan.FromDays(10_000))) state = "approve";
            else
            {
                var rule = AppRule(ring.Settings, key);
                var due = first.AddDays(rule?.Days ?? ring.Settings.AppDelayDays);
                if (rule?.Mode != RingAppModes.Now && gateMembers is not null && !RolloutState(c, UpdateKinds.App, key, version, gateMembers, ring.Settings.GatePercent).Released)
                    (state, detail) = ("after", gate!.Name);
                else (state, starts) = ("scheduled", rule?.Mode == RingAppModes.Now ? null : due);
            }
            var from = string.Join(", ", on.Values.Select(v => v.From).OfType<string>().Distinct().Take(2));
            list.Add((new RingAppUpdate(key, names.GetValueOrDefault(key, key), from.Length == 0 ? null : from, version, updated, failed, open, on.Count, state, starts, detail), first));
        }
        return list.OrderByDescending(x => x.At).ThenBy(x => x.Row.Name, StringComparer.OrdinalIgnoreCase).Take(50).Select(x => x.Row).ToList();
    }
}
