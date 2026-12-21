using System.Globalization;
using System.Text.Json;
using DeviceHaven.Server.Security;
using DeviceHaven.Shared;
using Microsoft.Data.Sqlite;

namespace DeviceHaven.Server.Data;

/// <summary>An enrolment code as the console lists it: never the code itself.</summary>
public sealed record EnrollmentCodeInfo(string Id, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, string? Note, int MaxUses, int Uses, DateTimeOffset? LastUsedAt, string? LastUsedBy);

public sealed record DeviceSummary(
    Guid Id,
    string Hostname,
    string OsName,
    string OsVersion,
    string AgentVersion,
    DateTimeOffset EnrolledAt,
    DateTimeOffset? LastSeen,
    string? LastIp,
    bool Revoked,
    string? PrimaryIp,
    long GroupId = 1,
    string? GroupName = null,
    bool? ScriptsAllowed = null,
    bool Live = false,
    DateTimeOffset? LostAt = null,
    string? LostMessage = null,
    DateTimeOffset? WipeRequestedAt = null,
    string? DisplayName = null,
    string? PlatformReported = null,
    string? Kind = null)
{
    /// <summary>windows, linux or macos: as the agent said, or from the operating system's name for older agents.</summary>
    public string Platform => AgentPlatforms.Of(PlatformReported, OsName);
}

public sealed record DeviceDetail(DeviceSummary Device, InventorySnapshot? Inventory, DateTimeOffset? InventoryAt);

public sealed record AuditEntry(long Id, DateTimeOffset At, string Actor, string Action, string? Target, string? Detail);

public sealed record DeviceAuth(Guid Id, string Hostname, string? InventoryHash, string? UpdatesHash);

/// <summary>All database reads and writes, kept in one place and parameterised throughout.</summary>
public sealed partial class Store
{
    private readonly Database _db;
    private readonly TimeProvider _time;

    public Store(Database db, TimeProvider time)
    {
        _db = db;
        _time = time;
    }

    internal string Now => _time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
    internal Database Db => _db;
    internal TimeProvider Time => _time;

    // ---------- Enrolment codes ----------

    /// <summary>
    /// Creates a code. <paramref name="maxUses"/> above 1 makes a deployment
    /// code, for installing on many PCs with one silent install command.
    /// </summary>
    public (string Code, DateTimeOffset ExpiresAt) CreateEnrollmentCode(TimeSpan validFor, string? note, int maxUses = 1, long? groupId = null, Guid? imageId = null)
    {
        var code = Secrets.NewEnrollmentCode();
        var expires = _time.GetUtcNow().Add(validFor);
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO enrollment_codes (code_hash, created_at, expires_at, note, max_uses, group_id, image_id) VALUES ($h, $c, $e, $n, $m, $g, $i)";
        cmd.Parameters.AddWithValue("$g", (object?)groupId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$i", (object?)imageId?.ToString() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$m", Math.Clamp(maxUses, 1, 1000));
        cmd.Parameters.AddWithValue("$h", Secrets.Hash(Secrets.NormalizeEnrollmentCode(code)));
        cmd.Parameters.AddWithValue("$c", Now);
        cmd.Parameters.AddWithValue("$e", expires.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$n", (object?)note ?? DBNull.Value);
        cmd.ExecuteNonQuery();
        return (code, expires);
    }

    /// <summary>
    /// Codes made in the last two weeks (not the ones imaging makes), with how many PCs used each. A code that's
    /// still unused usually means a PC was given the agent but can't reach this server.
    /// </summary>
    public IReadOnlyList<EnrollmentCodeInfo> ListEnrollmentCodes()
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT code_hash, created_at, expires_at, note, max_uses, uses, used_at, used_by FROM enrollment_codes
            WHERE image_id IS NULL AND created_at >= $since ORDER BY created_at DESC LIMIT 100
            """;
        cmd.Parameters.AddWithValue("$since", _time.GetUtcNow().AddDays(-14).ToString("O", CultureInfo.InvariantCulture));
        using var r = cmd.ExecuteReader();
        var list = new List<EnrollmentCodeInfo>();
        static DateTimeOffset At(string s) => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        while (r.Read())
            list.Add(new EnrollmentCodeInfo(r.GetString(0)[..16], At(r.GetString(1)), At(r.GetString(2)), r.IsDBNull(3) ? null : r.GetString(3),
                r.GetInt32(4), r.GetInt32(5), r.IsDBNull(6) ? null : At(r.GetString(6)), r.IsDBNull(7) ? null : r.GetString(7)));
        return list;
    }

    /// <summary>Stops a code working (by the id the list gives).</summary>
    public bool CancelEnrollmentCode(string id)
    {
        if (id.Length != 16 || !id.All(Uri.IsHexDigit)) return false;
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE enrollment_codes SET expires_at = $now WHERE substr(code_hash, 1, 16) = $id AND expires_at > $now";
        cmd.Parameters.AddWithValue("$id", id.ToUpperInvariant());
        cmd.Parameters.AddWithValue("$now", Now);
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>
    /// Uses one go of a code in a single statement, so PCs racing with the same
    /// code can't exceed its limit. Returns false for unknown, used-up or expired codes.
    /// </summary>
    public bool TryConsumeEnrollmentCode(string code, string usedBy, SqliteConnection c, SqliteTransaction tx) =>
        TryConsumeEnrollmentCode(code, usedBy, c, tx, out _, out _);

    public bool TryConsumeEnrollmentCode(string code, string usedBy, SqliteConnection c, SqliteTransaction tx, out long? groupId) =>
        TryConsumeEnrollmentCode(code, usedBy, c, tx, out groupId, out _);

    /// <summary>As above, also giving the group PCs enrolled with this code join, and the image it was made for (codes made for an image carry both).</summary>
    public bool TryConsumeEnrollmentCode(string code, string usedBy, SqliteConnection c, SqliteTransaction tx, out long? groupId, out Guid? imageId)
    {
        groupId = null;
        imageId = null;
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE enrollment_codes SET uses = uses + 1, used_at = $now, used_by = $by
            WHERE code_hash = $h AND uses < max_uses AND expires_at > $now
            RETURNING group_id, image_id
            """;
        cmd.Parameters.AddWithValue("$h", Secrets.Hash(Secrets.NormalizeEnrollmentCode(code)));
        cmd.Parameters.AddWithValue("$now", Now);
        cmd.Parameters.AddWithValue("$by", usedBy);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return false;
        groupId = r.IsDBNull(0) ? null : r.GetInt64(0);
        imageId = r.IsDBNull(1) ? null : Guid.Parse(r.GetString(1));
        return true;
    }

    // ---------- Devices ----------

    public EnrollResponse? Enroll(EnrollRequest request, string? ip)
    {
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        var id = Guid.NewGuid();
        if (!TryConsumeEnrollmentCode(request.EnrollmentCode, id.ToString(), c, tx, out var groupId, out var imageId))
            return null;

        var (token, hash) = Secrets.NewDeviceToken(id);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO devices (id, hostname, os_name, os_version, agent_version, token_hash, enrolled_at, last_seen, last_ip, group_id, image_id, image_version, platform)
            VALUES ($id, $host, $os, $ver, $agent, $hash, $now, $now, $ip,
                    (SELECT id FROM device_groups WHERE id = $group), $image,
                    (SELECT COALESCE(NULLIF(active_version, 0), built_version) FROM os_images WHERE id = $image), $platform)
            """;
        cmd.Parameters.AddWithValue("$platform", AgentPlatforms.Of(null, request.OsName));
        cmd.Parameters.AddWithValue("$image", (object?)imageId?.ToString() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$group", (object?)groupId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.Parameters.AddWithValue("$host", Clip(request.Hostname, 64));
        cmd.Parameters.AddWithValue("$os", Clip(request.OsName, 128));
        cmd.Parameters.AddWithValue("$ver", Clip(request.OsVersion, 64));
        cmd.Parameters.AddWithValue("$agent", Clip(request.AgentVersion, 32));
        cmd.Parameters.AddWithValue("$hash", hash);
        cmd.Parameters.AddWithValue("$now", Now);
        cmd.Parameters.AddWithValue("$ip", (object?)ip ?? DBNull.Value);
        cmd.ExecuteNonQuery();
        tx.Commit();
        // Installed from an image: start its after-install steps.
        if (imageId is { } image)
        {
            StartSetupRun(id, image);
            InstallEnrolled(id, Clip(request.Hostname, 64), image, ip, groupId, GetSetupRun(id) is not null);
        }
        return new EnrollResponse(id, token, GetAgentSettings());
    }

    /// <summary>Checks a device token. Revoked devices are always refused.</summary>
    public DeviceAuth? Authenticate(string? bearerToken)
    {
        if (!Secrets.TryParseDeviceToken(bearerToken, out var id, out var secret)) return null;
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT token_hash, hostname, inventory_hash, updates_hash FROM devices WHERE id = $id AND revoked = 0";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return Secrets.HashMatches(secret, r.GetString(0))
            ? new DeviceAuth(id, r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3))
            : null;
    }

    public void RecordCheckIn(Guid id, string agentVersion, string? ip, InventorySnapshot? inventory, string? inventoryHash, DateTimeOffset? agentTime = null)
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        if (inventory is null)
        {
            cmd.CommandText = "UPDATE devices SET last_seen = $now, last_ip = $ip, agent_version = $agent, clock_offset = $clock WHERE id = $id";
        }
        else
        {
            cmd.CommandText = """
                UPDATE devices SET last_seen = $now, last_ip = $ip, agent_version = $agent, clock_offset = $clock,
                    hostname = $host, os_name = $os, os_version = $ver,
                    inventory_json = $inv, inventory_hash = $ihash, inventory_at = $now,
                    primary_ip = $pip, platform = $platform, kind = $kind
                WHERE id = $id
                """;
            cmd.Parameters.AddWithValue("$platform", AgentPlatforms.Of(inventory.Platform, inventory.OsName));
            cmd.Parameters.AddWithValue("$kind", (object?)Clip(inventory.Kind, 32) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$pip", (object?)inventory.PrimaryIpv4 ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$host", Clip(inventory.Hostname, 64));
            cmd.Parameters.AddWithValue("$os", Clip(inventory.OsName, 128));
            cmd.Parameters.AddWithValue("$ver", Clip(inventory.OsVersion, 64));
            cmd.Parameters.AddWithValue("$inv", JsonSerializer.Serialize(inventory, ProtocolJson.Default.InventorySnapshot));
            cmd.Parameters.AddWithValue("$ihash", inventoryHash ?? InventoryHash.Compute(inventory));
        }
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.Parameters.AddWithValue("$now", Now);
        cmd.Parameters.AddWithValue("$ip", (object?)ip ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$agent", Clip(agentVersion, 32));
        cmd.Parameters.AddWithValue("$clock", agentTime is { } t ? (long)(t - _time.GetUtcNow()).TotalSeconds : DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Seconds the PC's clock was ahead of (or, negative, behind) the server's at its last check-in.</summary>
    public long? GetClockOffset(Guid id)
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT clock_offset FROM devices WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        return cmd.ExecuteScalar() as long?;
    }

    public IReadOnlyList<DeviceSummary> ListDevices()
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {SummaryColumns} FROM devices ORDER BY COALESCE(display_name, hostname) COLLATE NOCASE";
        using var r = cmd.ExecuteReader();
        var list = new List<DeviceSummary>();
        while (r.Read())
        {
            var d = ReadSummary(r);
            if (InScope(d.Id)) list.Add(d);
        }
        return list;
    }

    public DeviceDetail? GetDevice(Guid id)
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {SummaryColumns}, inventory_json, inventory_at FROM devices WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var summary = ReadSummary(r);
        var inventory = r.IsDBNull(19) ? null : JsonSerializer.Deserialize(r.GetString(19), ProtocolJson.Default.InventorySnapshot);
        return new DeviceDetail(summary, inventory, ParseDate(r, 20));
    }

    public bool RevokeDevice(Guid id)
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE devices SET revoked = 1 WHERE id = $id AND revoked = 0";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        return cmd.ExecuteNonQuery() == 1;
    }

    private const string SummaryColumns =
        "id, hostname, os_name, os_version, agent_version, enrolled_at, last_seen, last_ip, revoked, primary_ip, " +
        "COALESCE(group_id, 1), (SELECT g.name FROM device_groups g WHERE g.id = COALESCE(devices.group_id, 1)), caps_scripts, " +
        "lost_at, lost_message, wipe_requested_at, display_name, platform, kind";

    private static DeviceSummary ReadSummary(SqliteDataReader r) => new(
        Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
        ParseDate(r, 5)!.Value, ParseDate(r, 6), r.IsDBNull(7) ? null : r.GetString(7), r.GetInt64(8) != 0,
        r.IsDBNull(9) ? null : r.GetString(9), r.GetInt64(10), r.IsDBNull(11) ? null : r.GetString(11),
        r.IsDBNull(12) ? null : r.GetInt64(12) != 0, false,
        ParseDate(r, 13), r.IsDBNull(14) ? null : r.GetString(14), ParseDate(r, 15), r.IsDBNull(16) ? null : r.GetString(16),
        r.IsDBNull(17) ? null : r.GetString(17), r.IsDBNull(18) ? null : r.GetString(18));

    /// <summary>Sets the friendly name shown in the console (null or blank goes back to the computer name).</summary>
    public bool SetDisplayName(Guid id, string? name)
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE devices SET display_name = $n WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.Parameters.AddWithValue("$n", string.IsNullOrWhiteSpace(name) ? DBNull.Value : name.Trim());
        return cmd.ExecuteNonQuery() == 1;
    }

    // ---------- Lost and reset ----------

    public void SetLost(Guid id, string? message)
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = message is null
            ? "UPDATE devices SET lost_at = NULL, lost_message = NULL WHERE id = $id"
            : "UPDATE devices SET lost_at = COALESCE(lost_at, $now), lost_message = $m WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.Parameters.AddWithValue("$now", Now);
        cmd.Parameters.AddWithValue("$m", (object?)message ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public void SetWipeRequested(Guid id)
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE devices SET wipe_requested_at = $now WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.Parameters.AddWithValue("$now", Now);
        cmd.ExecuteNonQuery();
    }

    // ---------- Settings ----------

    private const string AgentSettingsKey = "agent.global";

    public AgentSettings GetAgentSettings()
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT value FROM settings WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", AgentSettingsKey);
        var json = cmd.ExecuteScalar() as string;
        var settings = json is null ? null : JsonSerializer.Deserialize(json, ProtocolJson.Default.AgentSettings);
        return (settings ?? AgentSettings.Default).Normalize();
    }

    public AgentSettings SaveAgentSettings(AgentSettings settings)
    {
        var normalized = settings.Normalize();
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO settings (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
        cmd.Parameters.AddWithValue("$k", AgentSettingsKey);
        cmd.Parameters.AddWithValue("$v", JsonSerializer.Serialize(normalized, ProtocolJson.Default.AgentSettings));
        cmd.ExecuteNonQuery();
        return normalized;
    }

    // ---------- Audit ----------

    public void Audit(string actor, string action, string? target = null, string? detail = null)
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO audit_log (at, actor, action, target, detail) VALUES ($at, $actor, $action, $target, $detail)";
        cmd.Parameters.AddWithValue("$at", Now);
        cmd.Parameters.AddWithValue("$actor", Clip(actor, 128));
        cmd.Parameters.AddWithValue("$action", Clip(action, 64));
        cmd.Parameters.AddWithValue("$target", (object?)target ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$detail", (object?)detail ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    /// <summary>The newest entries, optionally only actions starting with <paramref name="actionPrefix"/> ("policy.").</summary>
    public IReadOnlyList<AuditEntry> ReadAudit(int take, string? actionPrefix = null)
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, at, actor, action, target, detail FROM audit_log"
            + (actionPrefix is null ? "" : " WHERE substr(action, 1, length($prefix)) = $prefix") + " ORDER BY id DESC LIMIT $take";
        cmd.Parameters.AddWithValue("$take", Math.Clamp(take, 1, 1000));
        if (actionPrefix is not null) cmd.Parameters.AddWithValue("$prefix", actionPrefix);
        using var r = cmd.ExecuteReader();
        var list = new List<AuditEntry>();
        while (r.Read())
        {
            list.Add(new AuditEntry(r.GetInt64(0), ParseDate(r, 1)!.Value, r.GetString(2), r.GetString(3),
                r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5)));
        }
        return list;
    }

    // ---------- Helpers ----------

    internal static DateTimeOffset? ParseDate(SqliteDataReader r, int i) =>
        r.IsDBNull(i) ? null : DateTimeOffset.Parse(r.GetString(i), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    internal static string Clip(string? value, int max)
    {
        var v = (value ?? "").Trim();
        return v.Length <= max ? v : v[..max];
    }
}
