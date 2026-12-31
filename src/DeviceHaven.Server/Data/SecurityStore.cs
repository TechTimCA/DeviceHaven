using System.Globalization;
using System.Text.Json;
using DeviceHaven.Shared;
using Microsoft.Data.Sqlite;

namespace DeviceHaven.Server.Data;

public sealed record RecoveryKeyInfo(string ProtectorId, string Volume, DateTimeOffset FirstSeen, DateTimeOffset LastSeen, DateTimeOffset? RemovedAt);

public sealed record RecoveryKeyMatch(Guid DeviceId, string Hostname, string ProtectorId, string Volume, DateTimeOffset? RemovedAt);

public sealed record AdminPasswordInfo(Guid RotationId, string Account, string State, DateTimeOffset CreatedAt, DateTimeOffset? AppliedAt, string? Message);

/// <summary>A PC's score and the facts behind it, for the Security page.</summary>
public sealed record DeviceSecurity(Guid Id, string Hostname, string Group, DateTimeOffset? LastSeen, SecurityScore Score,
    PolicyReport? Policy, string? WantedPolicyHash, [property: System.Text.Json.Serialization.JsonIgnore] UpdatePolicy? Effective = null);

/// <summary>BitLocker keys, admin passwords and policy results. Secrets arrive and leave already encrypted.</summary>
public sealed partial class Store
{
    // ---------- BitLocker recovery keys ----------

    /// <summary>Saves the keys the PC holds now. Keys it no longer has are kept, marked as removed, in case an old backup needs one.</summary>
    public void SaveRecoveryKeys(Guid deviceId, IReadOnlyList<(RecoveryKey Key, string Protected)> keys, string? hash)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        var now = Now;
        foreach (var (key, secret) in keys)
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO recovery_keys (device_id, protector_id, volume, secret, first_seen, last_seen)
                VALUES ($d, $p, $v, $s, $now, $now)
                ON CONFLICT(device_id, protector_id) DO UPDATE SET volume = excluded.volume, secret = excluded.secret, last_seen = $now, removed_at = NULL
                """;
            cmd.Parameters.AddWithValue("$d", deviceId.ToString());
            cmd.Parameters.AddWithValue("$p", key.ProtectorId);
            cmd.Parameters.AddWithValue("$v", key.Volume);
            cmd.Parameters.AddWithValue("$s", secret);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.ExecuteNonQuery();
        }
        using (var gone = c.CreateCommand())
        {
            gone.Transaction = tx;
            var ids = keys.Select((k, i) => (k.Key.ProtectorId, Name: $"$k{i}")).ToList();
            gone.CommandText = "UPDATE recovery_keys SET removed_at = $now WHERE device_id = $d AND removed_at IS NULL"
                + (ids.Count > 0 ? $" AND protector_id NOT IN ({string.Join(", ", ids.Select(i => i.Name))})" : "");
            foreach (var (id, name) in ids) gone.Parameters.AddWithValue(name, id);
            gone.Parameters.AddWithValue("$d", deviceId.ToString());
            gone.Parameters.AddWithValue("$now", now);
            gone.ExecuteNonQuery();
        }
        using (var h = c.CreateCommand())
        {
            h.Transaction = tx;
            h.CommandText = "UPDATE devices SET escrow_hash = $h WHERE id = $d";
            h.Parameters.AddWithValue("$h", (object?)hash ?? DBNull.Value);
            h.Parameters.AddWithValue("$d", deviceId.ToString());
            h.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public string? GetEscrowHash(Guid deviceId) =>
        Scalar("SELECT escrow_hash FROM devices WHERE id = $d", ("$d", deviceId.ToString())) as string;

    public IReadOnlyList<RecoveryKeyInfo> ListRecoveryKeys(Guid deviceId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT protector_id, volume, first_seen, last_seen, removed_at FROM recovery_keys WHERE device_id = $d ORDER BY removed_at IS NOT NULL, volume, last_seen DESC";
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        using var r = cmd.ExecuteReader();
        var list = new List<RecoveryKeyInfo>();
        while (r.Read()) list.Add(new RecoveryKeyInfo(r.GetString(0), r.GetString(1), ParseDate(r, 2)!.Value, ParseDate(r, 3)!.Value, ParseDate(r, 4)));
        return list;
    }

    /// <summary>The encrypted recovery password, for an admin who asked to see it.</summary>
    public string? GetRecoveryKeySecret(Guid deviceId, string protectorId) =>
        Scalar("SELECT secret FROM recovery_keys WHERE device_id = $d AND protector_id = $p", ("$d", deviceId.ToString()), ("$p", protectorId)) as string;

    /// <summary>Finds keys by the start of their ID, as shown on a PC's BitLocker recovery screen.</summary>
    public IReadOnlyList<RecoveryKeyMatch> FindRecoveryKeys(string idStart)
    {
        var hex = new string(idStart.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        if (hex.Length < 4) return [];
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT k.device_id, d.hostname, k.protector_id, k.volume, k.removed_at FROM recovery_keys k
            JOIN devices d ON d.id = k.device_id
            WHERE upper(replace(substr(k.protector_id, 2), '-', '')) LIKE $p ORDER BY d.hostname LIMIT 20
            """;
        cmd.Parameters.AddWithValue("$p", hex + "%");
        using var r = cmd.ExecuteReader();
        var list = new List<RecoveryKeyMatch>();
        while (r.Read()) list.Add(new RecoveryKeyMatch(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetString(3), ParseDate(r, 4)));
        return list.Where(x => InScope(x.DeviceId)).ToList();
    }

    // ---------- Managed admin passwords ----------

    /// <summary>Queues a new password for a PC, unless one is already on its way.</summary>
    public Guid? RequestAdminRotation(Guid deviceId, AdminPasswordPolicy policy, string actor)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        using (var busy = c.CreateCommand())
        {
            busy.Transaction = tx;
            busy.CommandText = """
                SELECT COUNT(*) FROM admin_passwords a JOIN commands m ON m.id = a.command_id
                WHERE a.device_id = $d AND a.state IN ('requested', 'staged') AND m.status IN ('pending', 'sent')
                """;
            busy.Parameters.AddWithValue("$d", deviceId.ToString());
            if (Convert.ToInt64(busy.ExecuteScalar(), CultureInfo.InvariantCulture) > 0) return null;
        }
        using (var stale = c.CreateCommand())
        {
            stale.Transaction = tx;
            stale.CommandText = "UPDATE admin_passwords SET state = 'failed', message = COALESCE(message, 'The PC never finished it.'), secret = NULL WHERE device_id = $d AND state IN ('requested', 'staged')";
            stale.Parameters.AddWithValue("$d", deviceId.ToString());
            stale.ExecuteNonQuery();
        }
        var rotation = Guid.NewGuid();
        var payload = JsonSerializer.Serialize(new AdminRotatePayload(rotation, policy.Account, policy.Length), ProtocolJson.Default.AdminRotatePayload);
        var command = CreateCommand(deviceId, CommandKinds.RotateAdminPassword, payload, actor, c, tx);
        using (var insert = c.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText = """
                INSERT INTO admin_passwords (rotation_id, device_id, account, state, command_id, created_at) VALUES ($r, $d, $a, 'requested', $c, $now);
                UPDATE devices SET admin_rotate_due = NULL WHERE id = $d;
                """;
            insert.Parameters.AddWithValue("$r", rotation.ToString());
            insert.Parameters.AddWithValue("$d", deviceId.ToString());
            insert.Parameters.AddWithValue("$a", policy.Account);
            insert.Parameters.AddWithValue("$c", command.ToString());
            insert.Parameters.AddWithValue("$now", Now);
            insert.ExecuteNonQuery();
        }
        tx.Commit();
        return rotation;
    }

    /// <summary>The PC sent the new password, before setting it. Accepted only for a rotation this server asked that PC for.</summary>
    public bool StageAdminPassword(Guid deviceId, Guid rotationId, string account, string protectedSecret) =>
        Execute("UPDATE admin_passwords SET secret = $s, state = 'staged' WHERE rotation_id = $r AND device_id = $d AND account = $a AND state = 'requested'",
            ("$s", protectedSecret), ("$r", rotationId.ToString()), ("$d", deviceId.ToString()), ("$a", account)) == 1;

    /// <summary>The PC set the password (or couldn't). Only then does it become the one shown.</summary>
    public bool FinishAdminPassword(Guid deviceId, Guid rotationId, bool applied, string? message)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        int changed;
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = applied
                ? """
                  UPDATE admin_passwords SET state = 'old', secret = secret WHERE device_id = $d AND state = 'current';
                  UPDATE admin_passwords SET state = 'current', applied_at = $now, message = NULL WHERE rotation_id = $r AND device_id = $d AND state = 'staged';
                  """
                : "UPDATE admin_passwords SET state = 'failed', secret = NULL, message = $m WHERE rotation_id = $r AND device_id = $d AND state = 'staged'";
            cmd.Parameters.AddWithValue("$d", deviceId.ToString());
            cmd.Parameters.AddWithValue("$r", rotationId.ToString());
            cmd.Parameters.AddWithValue("$now", Now);
            cmd.Parameters.AddWithValue("$m", Clip(message ?? "Failed", 300));
            changed = cmd.ExecuteNonQuery();
        }
        // Keep the three passwords before the current one (a restored backup may still use one); forget older ones.
        using (var trim = c.CreateCommand())
        {
            trim.Transaction = tx;
            trim.CommandText = """
                DELETE FROM admin_passwords WHERE device_id = $d AND state IN ('old', 'failed') AND rotation_id NOT IN
                  (SELECT rotation_id FROM admin_passwords WHERE device_id = $d AND state IN ('old', 'failed') ORDER BY created_at DESC LIMIT 3)
                """;
            trim.Parameters.AddWithValue("$d", deviceId.ToString());
            trim.ExecuteNonQuery();
        }
        tx.Commit();
        return changed > 0;
    }

    public IReadOnlyList<AdminPasswordInfo> ListAdminPasswords(Guid deviceId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT rotation_id, account, state, created_at, applied_at, message FROM admin_passwords WHERE device_id = $d ORDER BY created_at DESC LIMIT 10";
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        using var r = cmd.ExecuteReader();
        var list = new List<AdminPasswordInfo>();
        while (r.Read())
            list.Add(new AdminPasswordInfo(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), ParseDate(r, 3)!.Value, ParseDate(r, 4), r.IsDBNull(5) ? null : r.GetString(5)));
        return list;
    }

    /// <summary>The current password (encrypted), the account and when it was set.</summary>
    public (string Account, string Secret, DateTimeOffset AppliedAt)? GetCurrentAdminPassword(Guid deviceId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT account, secret, applied_at FROM admin_passwords WHERE device_id = $d AND state = 'current' AND secret IS NOT NULL ORDER BY applied_at DESC LIMIT 1";
        cmd.Parameters.AddWithValue("$d", deviceId.ToString());
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetString(0), r.GetString(1), ParseDate(r, 2)!.Value) : null;
    }

    /// <summary>Someone saw the password: change it again after the group's waiting time.</summary>
    public void RotateAdminPasswordAt(Guid deviceId, DateTimeOffset at) =>
        Execute("UPDATE devices SET admin_rotate_due = $t WHERE id = $d AND (admin_rotate_due IS NULL OR admin_rotate_due > $t)",
            ("$t", at.ToString("O", CultureInfo.InvariantCulture)), ("$d", deviceId.ToString()));

    /// <summary>
    /// After a restore the saved passwords may be older than the ones on the PCs, so every managed PC gets a new one.
    /// (BitLocker keys fix themselves: the PCs see the server's copy differs and send theirs again.)
    /// </summary>
    public int RotateAllAdminPasswordsSoon() =>
        Execute("UPDATE devices SET admin_rotate_due = $now WHERE revoked = 0", ("$now", Now));

    /// <summary>PCs whose group manages admin passwords and that need a new one now.</summary>
    public IReadOnlyList<(Guid DeviceId, AdminPasswordPolicy Policy)> AdminRotationsDue()
    {
        var now = Time.GetUtcNow();
        var groups = ListGroups().Where(g => g.Policy.AdminPassword is { Enabled: true }).ToDictionary(g => g.Id, g => g.Policy.AdminPassword!);
        if (groups.Count == 0) return [];
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT d.id, COALESCE(d.group_id, 1), d.admin_rotate_due,
                   (SELECT applied_at FROM admin_passwords a WHERE a.device_id = d.id AND a.state = 'current' ORDER BY applied_at DESC LIMIT 1),
                   (SELECT account FROM admin_passwords a WHERE a.device_id = d.id AND a.state = 'current' ORDER BY applied_at DESC LIMIT 1),
                   (SELECT COUNT(*) FROM admin_passwords a JOIN commands m ON m.id = a.command_id WHERE a.device_id = d.id AND a.state IN ('requested', 'staged') AND m.status IN ('pending', 'sent')),
                   (SELECT MAX(created_at) FROM admin_passwords a WHERE a.device_id = d.id AND a.state = 'failed')
            FROM devices d WHERE d.revoked = 0
            """;
        using var r = cmd.ExecuteReader();
        var due = new List<(Guid, AdminPasswordPolicy)>();
        while (r.Read())
        {
            if (!groups.TryGetValue(r.GetInt64(1), out var policy) || r.GetInt64(5) > 0) continue;
            if (ParseDate(r, 6) is { } failed && now - failed < TimeSpan.FromHours(1)) continue;   // wait a while after a failure
            var applied = ParseDate(r, 3);
            var account = r.IsDBNull(4) ? null : r.GetString(4);
            var needs = applied is null
                || !string.Equals(account, policy.Account, StringComparison.OrdinalIgnoreCase)
                || now - applied.Value >= TimeSpan.FromDays(policy.RotateDays)
                || ParseDate(r, 2) is { } at && at <= now;
            if (needs) due.Add((Guid.Parse(r.GetString(0)), policy));
        }
        return due;
    }

    // ---------- Group settings ----------

    public void SavePolicyResult(Guid deviceId, PolicyReport report)
    {
        Execute("UPDATE devices SET policy_result = $p WHERE id = $d",
            ("$p", JsonSerializer.Serialize(report with { Errors = report.Errors?.Take(10).Select(e => Clip(e, 300)).ToList(), Corrected = null }, ProtocolJson.Default.PolicyReport)),
            ("$d", deviceId.ToString()));
        if (report.Corrected is { Count: > 0 } corrected) RecordDrift(deviceId, corrected);
    }

    // ---------- Security score ----------

    public IReadOnlyList<DeviceSecurity> ListDeviceSecurity(Guid? onlyDevice = null)
    {
        var groups = ListGroups().ToDictionary(g => g.Id);
        var pendingDays = PendingSecurityUpdateDays();
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT d.id, d.hostname, COALESCE(d.group_id, 1), d.last_seen, d.inventory_json, d.policy_result, d.updates_at,
                   EXISTS (SELECT 1 FROM recovery_keys k WHERE k.device_id = d.id AND k.removed_at IS NULL AND upper(k.volume) = 'C:'),
                   EXISTS (SELECT 1 FROM admin_passwords a WHERE a.device_id = d.id AND a.state = 'current')
            FROM devices d WHERE d.revoked = 0 AND ($id IS NULL OR d.id = $id) ORDER BY d.hostname COLLATE NOCASE
            """;
        cmd.Parameters.AddWithValue("$id", (object?)onlyDevice?.ToString() ?? DBNull.Value);
        using var r = cmd.ExecuteReader();
        var configurations = ListConfigurations();
        var devicePolicies = ListDevicePolicies();
        var takesPolicies = ListDevicePolicyStates();
        var rings = RingResolver();
        var list = new List<DeviceSecurity>();
        while (r.Read())
        {
            var id = Guid.Parse(r.GetString(0));
            var group = groups.GetValueOrDefault(r.GetInt64(2));
            var inventory = r.IsDBNull(4) ? null : JsonSerializer.Deserialize(r.GetString(4), ProtocolJson.Default.InventorySnapshot);
            var policy = r.IsDBNull(5) ? null : JsonSerializer.Deserialize(r.GetString(5), ProtocolJson.Default.PolicyReport);
            int? days = r.IsDBNull(6) ? null : pendingDays.GetValueOrDefault(id);
            var effective = EffectivePolicy(id, r.GetInt64(2), group?.Policy ?? UpdatePolicy.Default, configurations);
            var managed = effective.AdminPassword is { Enabled: true } && r.GetInt64(8) != 0;
            var score = SecurityRules.Score(new SecurityRules.Facts(inventory, r.GetInt64(7) != 0, managed, days,
                inventory?.Linux is not null && rings.For(id, r.GetInt64(2)).Ring?.Settings is { LinuxSecurityAuto: true, Paused: false }));
            var wanted = GroupSettingsFor(id, effective, takesPolicies.ContainsKey(id), policies: devicePolicies).Hash;
            list.Add(new DeviceSecurity(id, r.GetString(1), group?.Name ?? "Everyone", ParseDate(r, 3), score, policy, wanted, effective));
        }
        return list.Where(x => InScope(x.Id)).ToList();
    }

    /// <summary>
    /// SQL, on device_updates u: a security update for Windows, or a Linux package its distribution marks as one. Microsoft leaves
    /// the severity out of many monthly updates, so their category counts too. An empty severity means there is none.
    /// </summary>
    private const string IsSecurityUpdate = "(u.kind IN ('windows', 'linux', 'macos') AND (COALESCE(u.severity, '') <> '' OR u.categories LIKE '%Security Updates%' OR u.categories LIKE '%Critical Updates%'))";

    /// <summary>For each PC, how many days its oldest waiting security update has been waiting.</summary>
    private Dictionary<Guid, int> PendingSecurityUpdateDays()
    {
        var now = Time.GetUtcNow();
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT u.device_id, MIN(f.first_seen_at) FROM device_updates u
            JOIN update_first_seen f ON f.kind = u.kind AND f.key = CASE WHEN u.kind = 'linux' THEN u.key || '@' || u.available_version ELSE u.key END
            WHERE {IsSecurityUpdate} GROUP BY u.device_id
            """;
        using var r = cmd.ExecuteReader();
        var result = new Dictionary<Guid, int>();
        while (r.Read())
            if (ParseDate(r, 1) is { } first) result[Guid.Parse(r.GetString(0))] = Math.Max(0, (int)(now - first).TotalDays);
        return result;
    }

    private object? Scalar(string sql, params (string Name, object Value)[] args)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        return cmd.ExecuteScalar();
    }
}
