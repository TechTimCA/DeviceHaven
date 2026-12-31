using System.Globalization;
using System.Text.Json;
using DeviceHaven.Shared;
using Microsoft.Data.Sqlite;

namespace DeviceHaven.Server.Data;

public sealed record CommandInfo(
    Guid Id,
    string Kind,
    string? Payload,
    string Status,
    DateTimeOffset CreatedAt,
    string CreatedBy,
    DateTimeOffset? CompletedAt,
    string? Result,
    string? Output = null,
    Guid? DeviceId = null);

public sealed record DeviceUpdateRow(
    string Kind,
    string Key,
    string Title,
    string? CurrentVersion,
    string? AvailableVersion,
    string? Severity,
    string? Kb,
    long? SizeBytes,
    bool MayRestart,
    string? ApprovalStatus,
    string? ApprovalMessage,
    IReadOnlyList<string>? Categories = null);

public sealed record DeviceUpdateState(
    DateTimeOffset? ScannedAt,
    bool RebootPending,
    string? Error,
    IReadOnlyList<DeviceUpdateRow> Updates,
    bool WindowsManaged = false,
    long? RingId = null,
    string? Ring = null,
    string? RingWhy = null);

/// <summary>One update across every PC that needs it, for the Updates page.</summary>
public sealed record UpdateGroup(
    string Kind,
    string Key,
    string Title,
    string? AvailableVersion,
    string? Severity,
    string? Kb,
    IReadOnlyList<UpdateGroupDevice> Devices,
    DateTimeOffset? DeclinedAt = null,
    string? DeclinedBy = null,
    IReadOnlyList<RolloutStatus>? Rollout = null,
    bool MayRestart = false);

public sealed record UpdateGroupDevice(Guid Id, string Hostname, string? CurrentVersion, string? ApprovalStatus, string? ApprovalMessage);

public sealed record ApprovalItem(string Kind, string Key, IReadOnlyList<Guid>? DeviceIds);

/// <summary>Commands for agents, update reports from them, and approvals.</summary>
public sealed partial class Store
{
    // ---------- Commands ----------

    /// <summary>Raised after a command is saved, so a PC with a live connection can be told to check in now.</summary>
    public event Action<Guid>? CommandQueued;

    private void RaiseQueued(Guid deviceId)
    {
        try { CommandQueued?.Invoke(deviceId); } catch (InvalidOperationException) { }
    }

    /// <summary>A command whose id the caller chose (so it can be recorded before the PC sees it).</summary>
    public Guid CreateCommandWithId(Guid id, Guid deviceId, string kind, string? payload, string createdBy) =>
        CreateCommand(deviceId, kind, payload, createdBy, id: id);

    public Guid CreateCommand(Guid deviceId, string kind, string? payload, string createdBy, SqliteConnection? c = null, SqliteTransaction? tx = null, DateTimeOffset? expiresAt = null, Guid? id = null)
    {
        if (!InScope(deviceId)) throw new UnauthorizedAccessException("That PC isn't in your groups.");
        if (!CommandKinds.All.Contains(kind)) throw new ArgumentException($"Unknown command kind {kind}", nameof(kind));
        var own = c is null;
        c ??= Db.Open();
        try
        {
            var commandId = id ?? Guid.NewGuid();
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO commands (id, device_id, kind, payload, status, created_at, created_by, expires_at)
                VALUES ($id, $d, $k, $p, 'pending', $now, $by, $exp)
                """;
            cmd.Parameters.AddWithValue("$exp", expiresAt is { } e ? e.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) : DBNull.Value);
            cmd.Parameters.AddWithValue("$id", commandId.ToString());
            cmd.Parameters.AddWithValue("$d", deviceId.ToString());
            cmd.Parameters.AddWithValue("$k", kind);
            cmd.Parameters.AddWithValue("$p", (object?)payload ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", Now);
            cmd.Parameters.AddWithValue("$by", Clip(createdBy, 128));
            cmd.ExecuteNonQuery();
            if (tx is null) RaiseQueued(deviceId);
            return commandId;
        }
        finally
        {
            if (own) c.Dispose();
        }
    }

    /// <summary>Install commands carrying an update that was pushed to every PC now: they skip the maintenance window.</summary>
    private const string PushedCommands = """
        SELECT a.command_id FROM update_approvals a JOIN update_marks m ON m.kind = a.kind AND m.key = a.key AND m.mark = 'pushed'
        WHERE a.device_id = $d AND a.status = 'approved'
        """;

    /// <summary>Hands a device its waiting commands and marks them sent.</summary>
    public IReadOnlyList<AgentCommand> TakePendingCommands(Guid deviceId)
    {
        // Update installs wait for the update ring's maintenance window; everything else goes straight away.
        // With a deadline, installs approved that long ago go ahead anyway.
        var ring = RingFor(deviceId).Ring?.Settings;
        var installsAllowed = InMaintenanceWindow(ring);
        var deadline = installsAllowed ? null : ring?.QualityDeadlineDays;
        var cutoff = deadline is { } days ? Time.GetUtcNow().AddDays(-days).ToString("O", CultureInfo.InvariantCulture) : null;
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        using (var expire = c.CreateCommand())
        {
            // Scheduled jobs that waited too long for an offline PC are dropped, not run late.
            expire.Transaction = tx;
            expire.CommandText = """
                UPDATE commands SET status = 'expired', completed_at = $now,
                    result = 'Not run: the PC was offline until after this scheduled job''s catch-up time'
                WHERE device_id = $d AND status = 'pending' AND expires_at IS NOT NULL AND expires_at < $now
                """;
            expire.Parameters.AddWithValue("$d", deviceId.ToString());
            expire.Parameters.AddWithValue("$now", Now);
            expire.ExecuteNonQuery();
        }
        var list = new List<AgentCommand>();
        using (var read = c.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = $"""
                SELECT id, kind, payload FROM commands WHERE device_id = $d AND status = 'pending'
                {(installsAllowed ? "" : $"AND (kind NOT IN ('{CommandKinds.InstallAppUpdates}', '{CommandKinds.InstallWindowsUpdates}', '{CommandKinds.InstallLinuxUpdates}', '{CommandKinds.InstallMacUpdates}') OR created_at <= $cutoff OR id IN ({PushedCommands}))")}
                ORDER BY created_at LIMIT 20
                """;
            read.Parameters.AddWithValue("$d", deviceId.ToString());
            read.Parameters.AddWithValue("$cutoff", (object?)cutoff ?? DBNull.Value);
            using var r = read.ExecuteReader();
            while (r.Read()) list.Add(new AgentCommand(Guid.Parse(r.GetString(0)), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2)));
        }
        foreach (var command in list)
        {
            using var mark = c.CreateCommand();
            mark.Transaction = tx;
            mark.CommandText = "UPDATE commands SET status = 'sent', sent_at = $now WHERE id = $id";
            mark.Parameters.AddWithValue("$id", command.Id.ToString());
            mark.Parameters.AddWithValue("$now", Now);
            mark.ExecuteNonQuery();
        }
        tx.Commit();
        return list;
    }

    /// <summary>Records what the agent reported. Results for other devices' commands are ignored.</summary>
    public void RecordResults(Guid deviceId, IReadOnlyList<CommandResult> results)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        foreach (var result in results.Take(100))
        {
            string? kind;
            using (var update = c.CreateCommand())
            {
                update.Transaction = tx;
                update.CommandText = """
                    UPDATE commands SET status = $s, completed_at = $now, result = $m, output = $o
                    WHERE id = $id AND device_id = $d AND status IN ('pending', 'sent')
                    RETURNING kind
                    """;
                update.Parameters.AddWithValue("$o", (object?)Clip(result.Output, 400_000) ?? DBNull.Value);
                update.Parameters.AddWithValue("$s", result.Success ? "done" : "failed");
                update.Parameters.AddWithValue("$now", Now);
                update.Parameters.AddWithValue("$m", (object?)Clip(result.Message, 2000) ?? DBNull.Value);
                update.Parameters.AddWithValue("$id", result.Id.ToString());
                update.Parameters.AddWithValue("$d", deviceId.ToString());
                kind = update.ExecuteScalar() as string;
            }
            if (kind is CommandKinds.InstallApps or CommandKinds.UninstallApps)
            {
                // Each app in the job reports on its own, so one failure doesn't mark the others failed.
                foreach (var item in result.Items ?? [])
                {
                    using var app = c.CreateCommand();
                    app.Transaction = tx;
                    app.CommandText = "UPDATE app_deployments SET status = $s, message = $m WHERE device_id = $d AND app_id = $k AND command_id = $cid";
                    app.Parameters.AddWithValue("$s", item.Success ? "done" : "failed");
                    app.Parameters.AddWithValue("$m", (object?)Clip(item.Message, 500) ?? DBNull.Value);
                    app.Parameters.AddWithValue("$d", deviceId.ToString());
                    app.Parameters.AddWithValue("$k", item.Key);
                    app.Parameters.AddWithValue("$cid", result.Id.ToString());
                    app.ExecuteNonQuery();
                }
                continue;
            }
            if (kind is not (CommandKinds.InstallAppUpdates or CommandKinds.InstallWindowsUpdates or CommandKinds.InstallLinuxUpdates or CommandKinds.InstallMacUpdates)) continue;

            // A job that stopped before any update (Windows Update couldn't be reached, for example) reports no items:
            // every update in it failed for that reason. Without this they'd look like they're still installing.
            var items = result.Items ?? [];
            if (items.Count == 0 && !result.Success) items = ApprovedIn(c, tx, deviceId, result.Id).Select(k => new ItemResult(k, false, result.Message)).ToList();
            foreach (var item in items)
            {
                if (item.Waiting && (kind is CommandKinds.InstallAppUpdates or CommandKinds.InstallMacUpdates))
                {
                    // Somebody has the app open, or has to start a macOS update: still approved, and sent again later (RetryOpenApps).
                    using var wait = c.CreateCommand();
                    wait.Transaction = tx;
                    wait.CommandText = "UPDATE update_approvals SET message = $m, completed_at = $now WHERE device_id = $d AND key = $k AND command_id = $cid AND status = 'approved'";
                    wait.Parameters.AddWithValue("$m", (object?)Clip(item.Message, 500) ?? DBNull.Value);
                    wait.Parameters.AddWithValue("$now", Now);
                    wait.Parameters.AddWithValue("$d", deviceId.ToString());
                    wait.Parameters.AddWithValue("$k", item.Key);
                    wait.Parameters.AddWithValue("$cid", result.Id.ToString());
                    wait.ExecuteNonQuery();
                    continue;
                }
                // Kept after the approval itself is tidied away, so patch rings can see how an update went.
                using (var history = c.CreateCommand())
                {
                    history.Transaction = tx;
                    history.CommandText = """
                        INSERT INTO update_history (device_id, kind, key, version, status, message, at, approved_by)
                        VALUES ($d, $k, $key, (SELECT available_version FROM device_updates WHERE device_id = $d AND kind = $k AND key = $key), $s, $m, $now,
                            (SELECT approved_by FROM update_approvals WHERE device_id = $d AND kind = $k AND key = $key))
                        """;
                    history.Parameters.AddWithValue("$d", deviceId.ToString());
                    history.Parameters.AddWithValue("$k", kind switch { CommandKinds.InstallAppUpdates => UpdateKinds.App, CommandKinds.InstallLinuxUpdates => UpdateKinds.Linux, CommandKinds.InstallMacUpdates => UpdateKinds.MacOS, _ => UpdateKinds.Windows });
                    history.Parameters.AddWithValue("$key", item.Key);
                    history.Parameters.AddWithValue("$s", item.Success ? "installed" : "failed");
                    history.Parameters.AddWithValue("$m", (object?)Clip(item.Message, 500) ?? DBNull.Value);
                    history.Parameters.AddWithValue("$now", Now);
                    history.ExecuteNonQuery();
                }
                using var approval = c.CreateCommand();
                approval.Transaction = tx;
                approval.CommandText = """
                    UPDATE update_approvals SET status = $s, message = $m, completed_at = $now
                    WHERE device_id = $d AND key = $k AND command_id = $cid
                    """;
                approval.Parameters.AddWithValue("$s", item.Success ? "installed" : "failed");
                approval.Parameters.AddWithValue("$m", (object?)Clip(item.Message, 500) ?? DBNull.Value);
                approval.Parameters.AddWithValue("$now", Now);
                approval.Parameters.AddWithValue("$d", deviceId.ToString());
                approval.Parameters.AddWithValue("$k", item.Key);
                approval.Parameters.AddWithValue("$cid", result.Id.ToString());
                approval.ExecuteNonQuery();
            }
        }
        tx.Commit();
    }

    private static List<string> ApprovedIn(SqliteConnection c, SqliteTransaction tx, Guid deviceId, Guid commandId)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT key FROM update_approvals WHERE device_id = $d AND command_id = $c AND status = 'approved'";
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        cmd.Parameters.AddWithValue("$c", commandId.ToString());
        using var r = cmd.ExecuteReader();
        var keys = new List<string>();
        while (r.Read()) keys.Add(r.GetString(0));
        return keys;
    }

    /// <summary>One command with its full output (script text, process list...).</summary>
    public CommandInfo? GetCommand(Guid id)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT id, kind, payload, status, created_at, created_by, completed_at, result, output, device_id
            FROM commands WHERE id = $id
            """;
        cmd.Parameters.AddWithValue("$id", id.ToString());
        using var r = cmd.ExecuteReader();
        return r.Read()
            ? new CommandInfo(Guid.Parse(r.GetString(0)), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2),
                r.GetString(3), ParseDate(r, 4)!.Value, r.GetString(5), ParseDate(r, 6), r.IsDBNull(7) ? null : r.GetString(7),
                r.IsDBNull(8) ? null : r.GetString(8), Guid.Parse(r.GetString(9)))
            : null;
    }

    public IReadOnlyList<CommandInfo> ListCommands(Guid deviceId, int take = 30)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT id, kind, payload, status, created_at, created_by, completed_at, result
            FROM commands WHERE device_id = $d ORDER BY created_at DESC LIMIT $t
            """;
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        cmd.Parameters.AddWithValue("$t", Math.Clamp(take, 1, 200));
        using var r = cmd.ExecuteReader();
        var list = new List<CommandInfo>();
        while (r.Read())
        {
            list.Add(new CommandInfo(Guid.Parse(r.GetString(0)), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2),
                r.GetString(3), ParseDate(r, 4)!.Value, r.GetString(5), ParseDate(r, 6), r.IsDBNull(7) ? null : r.GetString(7)));
        }
        return list;
    }

    // ---------- Update reports ----------

    public void SaveUpdateReport(Guid deviceId, UpdateReport report, string hash)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        using (var clear = c.CreateCommand())
        {
            clear.Transaction = tx;
            clear.CommandText = "DELETE FROM device_updates WHERE device_id = $d";
            clear.Parameters.AddWithValue("$d", deviceId.ToString());
            clear.ExecuteNonQuery();
        }

        void Insert(string kind, string key, string title, string? current, string? available, string? severity, string? kb, long? size, bool restart, string? categories = null)
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR REPLACE INTO device_updates (device_id, kind, key, title, current_version, available_version, severity, kb, size_bytes, may_restart, categories)
                VALUES ($d, $k, $key, $t, $cur, $av, $sev, $kb, $size, $r, $cat);
                INSERT INTO update_first_seen (kind, key, first_seen_at, title, kb, severity, categories, may_restart)
                    VALUES ($k, $key, $now, $t, $kb, $sev, $cat, $r)
                    ON CONFLICT (kind, key) DO UPDATE SET title = excluded.title, kb = excluded.kb, severity = excluded.severity,
                        categories = excluded.categories, may_restart = excluded.may_restart;
                INSERT OR IGNORE INTO update_first_seen (kind, key, first_seen_at)
                    SELECT $k, $key || '@' || $av, $now WHERE $k IN ('app', 'linux') AND $av IS NOT NULL;
                """;
            cmd.Parameters.AddWithValue("$cat", (object?)Clip(categories, 300) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", Now);
            cmd.Parameters.AddWithValue("$d", deviceId.ToString());
            cmd.Parameters.AddWithValue("$k", kind);
            cmd.Parameters.AddWithValue("$key", Clip(key, 200));
            cmd.Parameters.AddWithValue("$t", Clip(title, 300));
            cmd.Parameters.AddWithValue("$cur", (object?)Clip(current, 64) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$av", (object?)Clip(available, 64) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$sev", (object?)Clip(severity, 32) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$kb", (object?)Clip(kb, 32) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$size", (object?)size ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$r", restart ? 1 : 0);
            cmd.ExecuteNonQuery();
        }

        foreach (var app in report.Apps.Take(500))
            Insert(UpdateKinds.App, app.Id, app.Name, app.CurrentVersion, app.AvailableVersion, null, null, null, false);
        foreach (var wu in report.Windows.Take(500))
            Insert(UpdateKinds.Windows, wu.UpdateId, wu.Title, null, null, wu.Severity, wu.Kb, wu.SizeBytes, wu.MayRequireRestart,
                string.Join('|', wu.Categories ?? []));

        foreach (var package in (report.Packages ?? []).Take(1000))
            Insert(UpdateKinds.Linux, package.Name, package.Name, package.Current, package.Available, package.Security ? "Security" : null, null, null, package.MayRestart, package.Source);

        foreach (var mac in (report.Mac ?? []).Take(100))
            Insert(UpdateKinds.MacOS, mac.Label, mac.Title.Contains(mac.Version, StringComparison.Ordinal) ? mac.Title : $"{mac.Title} {mac.Version}", null, mac.Version,
                MacUpdateFacts.IsSecurity(mac) ? "Security" : null, null, mac.SizeBytes, mac.Restart, mac.Upgrade ? MacUpdateFacts.Upgrade : null);

        // A macOS update somebody at the Mac installed: approved here, and gone from the list macOS gives, with no newer one in its place.
        if (report.Mac is not null && report.WindowsScanError is null)
        {
            using var done = c.CreateCommand();
            done.Transaction = tx;
            done.CommandText = """
                INSERT INTO update_history (device_id, kind, key, version, status, message, at, approved_by)
                SELECT a.device_id, a.kind, a.key, NULL, 'installed', 'Installed at the Mac', $now, a.approved_by FROM update_approvals a
                WHERE a.device_id = $d AND a.kind = 'macos' AND a.status = 'approved' AND a.completed_at IS NOT NULL
                  AND NOT EXISTS (SELECT 1 FROM device_updates u WHERE u.device_id = a.device_id AND u.kind = a.kind AND u.key = a.key)
                  AND NOT EXISTS (SELECT 1 FROM device_updates u WHERE u.device_id = a.device_id AND u.kind = 'macos' AND u.may_restart <> 0 AND COALESCE(u.categories, '') <> 'New macOS')
                """;
            done.Parameters.AddWithValue("$d", deviceId.ToString());
            done.Parameters.AddWithValue("$now", Now);
            done.ExecuteNonQuery();
        }

        // Approvals for updates that are no longer waiting are finished: drop them.
        using (var tidy = c.CreateCommand())
        {
            tidy.Transaction = tx;
            tidy.CommandText = """
                DELETE FROM update_approvals WHERE device_id = $d AND NOT EXISTS (
                    SELECT 1 FROM device_updates u WHERE u.device_id = update_approvals.device_id
                    AND u.kind = update_approvals.kind AND u.key = update_approvals.key)
                """;
            tidy.Parameters.AddWithValue("$d", deviceId.ToString());
            tidy.ExecuteNonQuery();
        }

        using (var meta = c.CreateCommand())
        {
            meta.Transaction = tx;
            meta.CommandText = """
                UPDATE devices SET updates_hash = $h, updates_at = $at, reboot_pending = $rb, updates_error = $err, version_holds = $holds WHERE id = $d
                """;
            meta.Parameters.AddWithValue("$h", hash);
            meta.Parameters.AddWithValue("$holds", report.Holds is { Count: > 0 } holds
                ? string.Join('|', holds.Take(20).Select(h => $"{Clip(h.Version, 20)}={Clip(h.Id, 100)}".Replace("|", "", StringComparison.Ordinal))) : DBNull.Value);
            meta.Parameters.AddWithValue("$at", report.ScannedAt.ToString("O", CultureInfo.InvariantCulture));
            meta.Parameters.AddWithValue("$rb", report.RebootPending ? 1 : 0);
            var error = string.Join(" ", new[] { report.AppScanError, report.WindowsScanError }.Where(e => !string.IsNullOrWhiteSpace(e)));
            meta.Parameters.AddWithValue("$err", error.Length == 0 ? DBNull.Value : Clip(error, 500));
            meta.Parameters.AddWithValue("$d", deviceId.ToString());
            meta.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public DeviceUpdateState GetDeviceUpdates(Guid deviceId)
    {
        using var c = Db.Open();
        DateTimeOffset? scanned = null;
        var reboot = false;
        string? error = null;
        using (var meta = c.CreateCommand())
        {
            meta.CommandText = "SELECT updates_at, reboot_pending, updates_error FROM devices WHERE id = $d";
            meta.Parameters.AddWithValue("$d", deviceId.ToString());
            using var r = meta.ExecuteReader();
            if (r.Read())
            {
                scanned = ParseDate(r, 0);
                reboot = !r.IsDBNull(1) && r.GetInt64(1) != 0;
                error = r.IsDBNull(2) ? null : r.GetString(2);
            }
        }

        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT u.kind, u.key, u.title, u.current_version, u.available_version, u.severity, u.kb, u.size_bytes, u.may_restart,
                   COALESCE(a.status, CASE WHEN x.key IS NOT NULL THEN 'declined' END), a.message, u.categories
            FROM device_updates u
            LEFT JOIN update_approvals a ON a.device_id = u.device_id AND a.kind = u.kind AND a.key = u.key
            LEFT JOIN update_declines x ON x.kind = u.kind AND x.key = u.key
            WHERE u.device_id = $d ORDER BY u.kind, u.title COLLATE NOCASE
            """;
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        using var rows = cmd.ExecuteReader();
        var list = new List<DeviceUpdateRow>();
        while (rows.Read())
        {
            list.Add(new DeviceUpdateRow(rows.GetString(0), rows.GetString(1), rows.GetString(2),
                rows.IsDBNull(3) ? null : rows.GetString(3), rows.IsDBNull(4) ? null : rows.GetString(4),
                rows.IsDBNull(5) ? null : rows.GetString(5), rows.IsDBNull(6) ? null : rows.GetString(6),
                rows.IsDBNull(7) ? null : rows.GetInt64(7), rows.GetInt64(8) != 0,
                rows.IsDBNull(9) ? null : rows.GetString(9), rows.IsDBNull(10) ? null : rows.GetString(10),
                rows.IsDBNull(11) ? null : rows.GetString(11).Split('|', StringSplitOptions.RemoveEmptyEntries)));
        }
        var membership = RingFor(deviceId);
        return new DeviceUpdateState(scanned, reboot, error, list, GetDeviceGroup(deviceId).Policy.WindowsManaged,
            membership.Ring?.Id, membership.Ring?.Name, membership.From);
    }

    /// <summary>Every waiting update, grouped across the PCs that need it.</summary>
    public IReadOnlyList<UpdateGroup> ListUpdateGroups()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT u.kind, u.key, u.title, u.available_version, u.severity, u.kb, d.id, d.hostname, u.current_version, a.status, a.message,
                   x.declined_at, x.declined_by, u.may_restart
            FROM device_updates u
            JOIN devices d ON d.id = u.device_id AND d.revoked = 0
            LEFT JOIN update_approvals a ON a.device_id = u.device_id AND a.kind = u.kind AND a.key = u.key
            LEFT JOIN update_declines x ON x.kind = u.kind AND x.key = u.key
            ORDER BY u.kind, u.title COLLATE NOCASE, d.hostname COLLATE NOCASE
            """;
        using var r = cmd.ExecuteReader();
        var groups = new Dictionary<(string, string), (UpdateGroup Group, List<UpdateGroupDevice> Devices)>();
        var order = new List<(string, string)>();
        while (r.Read())
        {
            var key = (r.GetString(0), r.GetString(1));
            if (!groups.TryGetValue(key, out var entry))
            {
                var devices = new List<UpdateGroupDevice>();
                entry = (new UpdateGroup(key.Item1, key.Item2, r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                    r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), devices,
                    ParseDate(r, 11), r.IsDBNull(12) ? null : r.GetString(12), MayRestart: r.GetInt64(13) != 0), devices);
                groups[key] = entry;
                order.Add(key);
            }
            entry.Devices.Add(new UpdateGroupDevice(Guid.Parse(r.GetString(6)), r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8),
                r.IsDBNull(9) ? null : r.GetString(9), r.IsDBNull(10) ? null : r.GetString(10)));
        }
        return order.Select(k => groups[k].Group)
            .Select(g => Scope is null ? g : g with { Devices = g.Devices.Where(d => InScope(d.Id)).ToList() })
            .Where(g => g.Devices.Count > 0)
            .ToList();
    }

    /// <summary>
    /// Approves updates: one install command per PC and kind, covering every
    /// approved update for that PC. Only updates the PC actually reported are
    /// approved, so nothing can be pushed that the PC didn't list.
    /// </summary>
    /// <summary>
    /// Declines updates everywhere: they stop showing as waiting and no rule approves them. PCs that were
    /// already sent the install keep it. Approving one by hand later takes the decline away.
    /// </summary>
    public int Decline(IReadOnlyList<ApprovalItem> items, string actor, bool declined = true)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        var count = 0;
        foreach (var item in items.Where(i => i.Kind is UpdateKinds.Windows or UpdateKinds.App or UpdateKinds.Linux or UpdateKinds.MacOS && !string.IsNullOrWhiteSpace(i.Key)).DistinctBy(i => (i.Kind, i.Key)))
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = declined
                ? "INSERT OR IGNORE INTO update_declines (kind, key, declined_at, declined_by) VALUES ($k, $key, $now, $by)"
                : "DELETE FROM update_declines WHERE kind = $k AND key = $key";
            cmd.Parameters.AddWithValue("$k", item.Kind);
            cmd.Parameters.AddWithValue("$key", item.Key);
            cmd.Parameters.AddWithValue("$now", Now);
            cmd.Parameters.AddWithValue("$by", actor);
            count += cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return count;
    }

    public int Approve(IReadOnlyList<ApprovalItem> items, string actor)
    {
        // Limited to some groups: "every PC" means every PC in those groups.
        if (Scope is { } scope) items = items.Select(i => i with { DeviceIds = (i.DeviceIds ?? scope.Devices.ToList()).Where(InScope).ToList() }).ToList();
        // Read before the transaction starts: it holds the tables.
        var rings = items.Any(i => i.Kind is UpdateKinds.App or UpdateKinds.Linux) ? RingResolver() : null;
        var ringOf = rings is null ? null : RingOfEveryPc(rings);
        string IfAppOpen(Guid pc) => ringOf!.GetValueOrDefault(pc) is { } ring && rings!.Get(ring) is { } r ? r.Settings.IfAppOpen : OpenAppModes.Wait;
        bool RestartsItself(Guid pc) => ringOf!.GetValueOrDefault(pc) is { } ring && rings!.Get(ring) is { Settings.LinuxRestart: true };
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        var perDevice = new Dictionary<(Guid Device, string Kind), List<string>>();

        foreach (var item in items.Take(1500))
        {
            if (item.Kind is not (UpdateKinds.App or UpdateKinds.Windows or UpdateKinds.Linux or UpdateKinds.MacOS)) continue;
            using var find = c.CreateCommand();
            find.Transaction = tx;
            find.CommandText = """
                SELECT u.device_id FROM device_updates u JOIN devices d ON d.id = u.device_id AND d.revoked = 0
                WHERE u.kind = $k AND u.key = $key
                AND NOT EXISTS (SELECT 1 FROM update_approvals a WHERE a.device_id = u.device_id AND a.kind = u.kind AND a.key = u.key AND a.status = 'approved')
                """;
            find.Parameters.AddWithValue("$k", item.Kind);
            find.Parameters.AddWithValue("$key", item.Key);
            using var r = find.ExecuteReader();
            while (r.Read())
            {
                var device = Guid.Parse(r.GetString(0));
                if (item.DeviceIds is { Count: > 0 } wanted && !wanted.Contains(device)) continue;
                if (!InScope(device)) continue;
                if (!perDevice.TryGetValue((device, item.Kind), out var keys)) perDevice[(device, item.Kind)] = keys = [];
                keys.Add(item.Key);
            }
        }

        foreach (var ((device, kind), keys) in perDevice)
        {
            var payload = JsonSerializer.Serialize(new InstallUpdatesPayload(keys, kind == UpdateKinds.App ? IfAppOpen(device) : null, kind == UpdateKinds.Linux && RestartsItself(device)), ProtocolJson.Default.InstallUpdatesPayload);
            var commandKind = kind switch { UpdateKinds.App => CommandKinds.InstallAppUpdates, UpdateKinds.Linux => CommandKinds.InstallLinuxUpdates, UpdateKinds.MacOS => CommandKinds.InstallMacUpdates, _ => CommandKinds.InstallWindowsUpdates };
            var commandId = CreateCommand(device, commandKind, payload, actor, c, tx);
            foreach (var key in keys)
            {
                using var approve = c.CreateCommand();
                approve.Transaction = tx;
                approve.CommandText = """
                    INSERT INTO update_approvals (device_id, kind, key, command_id, status, approved_at, approved_by)
                    VALUES ($d, $k, $key, $cid, 'approved', $now, $by)
                    ON CONFLICT(device_id, kind, key) DO UPDATE SET command_id = excluded.command_id, status = 'approved',
                        message = NULL, approved_at = excluded.approved_at, approved_by = excluded.approved_by, completed_at = NULL
                    """;
                approve.Parameters.AddWithValue("$d", device.ToString());
                approve.Parameters.AddWithValue("$k", kind);
                approve.Parameters.AddWithValue("$key", key);
                approve.Parameters.AddWithValue("$cid", commandId.ToString());
                approve.Parameters.AddWithValue("$now", Now);
                approve.Parameters.AddWithValue("$by", actor);
                approve.ExecuteNonQuery();
            }
        }
        tx.Commit();
        foreach (var device in perDevice.Keys.Select(k => k.Item1).Distinct()) RaiseQueued(device);
        return perDevice.Values.Sum(v => v.Count);
    }
}
