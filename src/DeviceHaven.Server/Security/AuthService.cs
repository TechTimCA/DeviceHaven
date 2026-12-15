using System.Globalization;
using DeviceHaven.Server.Data;
using Microsoft.AspNetCore.DataProtection;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace DeviceHaven.Server.Security;

public static class Roles
{
    /// <summary>Everything, on every PC.</summary>
    public const string Admin = "admin";

    /// <summary>Works on PCs (remote, scripts, updates, installs) but can't change groups, configurations or settings.</summary>
    public const string Technician = "technician";

    /// <summary>Looks but doesn't change anything.</summary>
    public const string Viewer = "viewer";

    public static bool IsValid(string? role) => role is Admin or Technician or Viewer;
}

/// <summary>Who is making a request: a signed-in person or an API key.</summary>
public sealed record Principal(long? UserId, string Name, string Role, bool IsApiKey, IReadOnlyList<long>? Scope = null)
{
    /// <summary>A full admin: settings, groups, configurations, technicians, every PC.</summary>
    public bool IsAdmin => Role == Roles.Admin;

    /// <summary>Can act on PCs: admins and technicians.</summary>
    public bool CanAct => Role is Roles.Admin or Roles.Technician;

    /// <summary>The groups this person is limited to, or null for every group. Admins are never limited.</summary>
    public IReadOnlyList<long>? Groups => IsAdmin ? null : Scope;
}

public sealed record UserInfo(long Id, string Username, string Role, bool MfaEnrolled, DateTimeOffset CreatedAt, DateTimeOffset? LastLoginAt, bool Locked,
    IReadOnlyList<long>? Scope = null, bool Microsoft = false);

/// <summary>How an account can do the second step: authenticator app, how many passkeys, how many unused recovery codes.</summary>
public sealed record SignInMethods(bool App, int Passkeys, int RecoveryCodes)
{
    public bool Any => App || Passkeys > 0;
}

public sealed record PasskeyInfo(long Id, string Name, string CredentialId, string RpId, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt);

public sealed record StoredPasskey(long Id, long UserId, string Username, byte[] PublicKey, int Alg, uint SignCount, string RpId, string Name);

public sealed record ApiKeyInfo(long Id, string Name, string Role, DateTimeOffset CreatedAt, string CreatedBy, DateTimeOffset? LastUsedAt);

public enum SessionStage { NeedsMfa = 1, NeedsMfaEnrollment = 2, Complete = 3 }

public sealed record SessionInfo(long UserId, string Username, string Role, SessionStage Stage, bool MfaEnrolled, IReadOnlyList<long>? Scope = null);

/// <summary>
/// Accounts, sign-in sessions and API keys. Passwords are PBKDF2 hashes,
/// session tokens and API keys are stored only as SHA-256 hashes, and each
/// person's two-step secret is encrypted with the server's data-protection keys.
/// </summary>
public sealed class AuthService(Database db, TimeProvider time, IDataProtectionProvider dataProtection)
{
    public const int MaxFailedLogins = 8;
    public static readonly TimeSpan LockoutTime = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan SessionIdle = TimeSpan.FromHours(12);
    public static readonly TimeSpan SessionMax = TimeSpan.FromDays(7);
    public const string ApiKeyPrefix = "dhk_";

    private readonly IDataProtector _secrets = dataProtection.CreateProtector("DeviceHaven.Totp.v1");
    private DateTimeOffset Now => time.GetUtcNow();
    private static string Iso(DateTimeOffset t) => t.ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset? Date(SqliteDataReader r, int i) =>
        r.IsDBNull(i) ? null : DateTimeOffset.Parse(r.GetString(i), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    // ---------- Users ----------

    public bool AnyUsers()
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM users)";
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
    }

    public static string? UsernameProblem(string? username) =>
        string.IsNullOrWhiteSpace(username) || username.Trim().Length is < 3 or > 64
            ? "Usernames are 3 to 64 characters."
            : username.Trim().Any(ch => !(char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_' or '@'))
                ? "Use letters, numbers, dots, dashes, underscores or @."
                : null;

    /// <summary>Creates an account. Returns the new id, or null if the username is taken.</summary>
    public long? CreateUser(string username, string password, string role)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO users (username, password_hash, role, created_at) VALUES ($u, $p, $r, $now)
            ON CONFLICT(username) DO NOTHING RETURNING id
            """;
        cmd.Parameters.AddWithValue("$u", username.Trim());
        cmd.Parameters.AddWithValue("$p", Passwords.Hash(password));
        cmd.Parameters.AddWithValue("$r", role);
        cmd.Parameters.AddWithValue("$now", Iso(Now));
        return cmd.ExecuteScalar() is long id ? id : null;
    }

    public IReadOnlyList<UserInfo> ListUsers()
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, username, role, (totp_secret IS NOT NULL OR EXISTS (SELECT 1 FROM user_passkeys p WHERE p.user_id = users.id)), created_at, last_login_at, locked_until, scope, entra_oid IS NOT NULL FROM users ORDER BY username COLLATE NOCASE";
        using var r = cmd.ExecuteReader();
        var list = new List<UserInfo>();
        while (r.Read())
            list.Add(new UserInfo(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetBoolean(3), Date(r, 4)!.Value, Date(r, 5), Date(r, 6) > Now,
                ReadScope(r, 7), r.GetBoolean(8)));
        return list;
    }

    public int CountAdmins()
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM users WHERE role = 'admin'";
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public bool DeleteUser(long id) =>
        Exec("DELETE FROM user_passkeys WHERE user_id = $id; DELETE FROM user_recovery_codes WHERE user_id = $id; DELETE FROM sessions WHERE user_id = $id; DELETE FROM users WHERE id = $id",
            ("$id", id)) > 0;

    public bool SetRole(long id, string role) => Exec("UPDATE users SET role = $r WHERE id = $id", ("$id", id), ("$r", role)) > 0;

    /// <summary>Limits someone to some groups (null: every group). Signs them out so the change takes effect at once.</summary>
    public bool SetScope(long id, IReadOnlyList<long>? groups) =>
        Exec("UPDATE users SET scope = $s WHERE id = $id; DELETE FROM sessions WHERE user_id = $id",
            ("$id", id), ("$s", groups is null ? DBNull.Value : System.Text.Json.JsonSerializer.Serialize(groups))) > 0;

    private static IReadOnlyList<long>? ReadScope(SqliteDataReader r, int i)
    {
        if (r.IsDBNull(i)) return null;
        try { return System.Text.Json.JsonSerializer.Deserialize<List<long>>(r.GetString(i)); }
        catch (System.Text.Json.JsonException) { return []; }   // unreadable: no groups, never every group
    }

    /// <summary>
    /// Clears two-step sign-in (authenticator app, passkeys and recovery codes) so the person sets it up again
    /// at next sign-in, and signs them out.
    /// </summary>
    public bool ResetMfa(long id) =>
        Exec("""
            DELETE FROM user_passkeys WHERE user_id = $id; DELETE FROM user_recovery_codes WHERE user_id = $id; DELETE FROM sessions WHERE user_id = $id;
            UPDATE users SET totp_secret = NULL, totp_pending = NULL, totp_last_step = 0 WHERE id = $id
            """, ("$id", id)) > 0;

    public bool SetPassword(long id, string password) =>
        Exec("UPDATE users SET password_hash = $p, failed_logins = 0, locked_until = NULL WHERE id = $id; DELETE FROM sessions WHERE user_id = $id",
            ("$id", id), ("$p", Passwords.Hash(password))) > 0;

    public long? FindUserId(string username)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id FROM users WHERE username = $u";
        cmd.Parameters.AddWithValue("$u", username.Trim());
        return cmd.ExecuteScalar() is long id ? id : null;
    }

    // ---------- Sign-in ----------

    public enum LoginResult { Ok, Invalid, Locked }

    /// <summary>
    /// Checks a username and password. Wrong guesses count towards a
    /// 15-minute lock; the answer never says whether the username exists.
    /// </summary>
    public (LoginResult Result, long UserId) CheckPassword(string? username, string? password)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password) || password.Length > 256)
            return (LoginResult.Invalid, 0);

        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, password_hash, locked_until FROM users WHERE username = $u";
        cmd.Parameters.AddWithValue("$u", username.Trim());
        using var r = cmd.ExecuteReader();
        if (!r.Read())
        {
            Passwords.Verify(password, Passwords.Hash("timing-equaliser")); // same work as a real check
            return (LoginResult.Invalid, 0);
        }
        var id = r.GetInt64(0);
        if (Date(r, 2) > Now) return (LoginResult.Locked, id);
        var ok = Passwords.Verify(password, r.GetString(1));
        r.Close();

        if (ok)
        {
            Exec("UPDATE users SET failed_logins = 0, locked_until = NULL WHERE id = $id", ("$id", id));
            return (LoginResult.Ok, id);
        }
        Exec($"""
            UPDATE users SET failed_logins = failed_logins + 1,
              locked_until = CASE WHEN failed_logins + 1 >= {MaxFailedLogins} THEN $until ELSE locked_until END
            WHERE id = $id
            """, ("$id", id), ("$until", Iso(Now + LockoutTime)));
        return (LoginResult.Invalid, id);
    }

    public string CreateSession(long userId, SessionStage stage, string? ip)
    {
        var token = Secrets.NewOpaqueToken();
        Exec("""
            INSERT INTO sessions (token_hash, user_id, stage, created_at, expires_at, ip)
            VALUES ($h, $u, $s, $now, $exp, $ip)
            """, ("$h", Secrets.Hash(token)), ("$u", userId), ("$s", (int)stage), ("$now", Iso(Now)),
            ("$exp", Iso(Now + SessionIdle)), ("$ip", (object?)ip ?? DBNull.Value));
        return token;
    }

    public SessionInfo? GetSession(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 200) return null;
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT s.user_id, u.username, u.role, s.stage, (u.totp_secret IS NOT NULL OR EXISTS (SELECT 1 FROM user_passkeys p WHERE p.user_id = u.id)),
              s.created_at, s.expires_at, u.scope
            FROM sessions s JOIN users u ON u.id = s.user_id WHERE s.token_hash = $h
            """;
        cmd.Parameters.AddWithValue("$h", Secrets.Hash(token));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var created = Date(r, 5)!.Value;
        var expires = Date(r, 6)!.Value;
        var info = new SessionInfo(r.GetInt64(0), r.GetString(1), r.GetString(2), (SessionStage)r.GetInt32(3), r.GetBoolean(4), ReadScope(r, 7));
        r.Close();
        if (expires <= Now || Now - created > SessionMax)
        {
            EndSession(token);
            return null;
        }
        // Slide the idle timeout, at most once every 5 minutes.
        if (expires - Now < SessionIdle - TimeSpan.FromMinutes(5))
            Exec("UPDATE sessions SET expires_at = $exp WHERE token_hash = $h", ("$exp", Iso(Now + SessionIdle)), ("$h", Secrets.Hash(token)));
        return info;
    }

    public void SetSessionStage(string token, SessionStage stage) =>
        Exec("UPDATE sessions SET stage = $s WHERE token_hash = $h", ("$s", (int)stage), ("$h", Secrets.Hash(token)));

    public void EndSession(string token) => Exec("DELETE FROM sessions WHERE token_hash = $h", ("$h", Secrets.Hash(token)));

    public void RecordLogin(long userId) => Exec("UPDATE users SET last_login_at = $now WHERE id = $id", ("$id", userId), ("$now", Iso(Now)));

    // ---------- Two-step verification ----------

    /// <summary>Starts (or restarts) setting up an authenticator app; returns the new secret.</summary>
    public byte[] BeginMfaEnrollment(long userId)
    {
        var secret = Totp.NewSecret();
        Exec("UPDATE users SET totp_pending = $s WHERE id = $id", ("$id", userId), ("$s", _secrets.Protect(Convert.ToBase64String(secret))));
        return secret;
    }

    public bool CompleteMfaEnrollment(long userId, string? code)
    {
        var (pending, _, lastStep) = ReadSecrets(userId);
        if (pending is null) return false;
        var step = Totp.Verify(pending, code, Now, lastStep);
        if (step is null) return false;
        Exec("UPDATE users SET totp_secret = totp_pending, totp_pending = NULL, totp_last_step = $step WHERE id = $id", ("$id", userId), ("$step", step.Value));
        return true;
    }

    public bool VerifyMfa(long userId, string? code)
    {
        var (_, secret, lastStep) = ReadSecrets(userId);
        if (secret is null) return false;
        var step = Totp.Verify(secret, code, Now, lastStep);
        if (step is null) return false;
        // Remember the step so the same code can't be used twice.
        Exec("UPDATE users SET totp_last_step = $step WHERE id = $id AND totp_last_step < $step", ("$id", userId), ("$step", step.Value));
        return true;
    }

    private (byte[]? Pending, byte[]? Secret, long LastStep) ReadSecrets(long userId)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT totp_pending, totp_secret, totp_last_step FROM users WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", userId);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return (null, null, long.MaxValue);
        byte[]? Unprotect(int i) => r.IsDBNull(i) ? null : Convert.FromBase64String(_secrets.Unprotect(r.GetString(i)));
        return (Unprotect(0), Unprotect(1), r.GetInt64(2));
    }

    /// <summary>Takes the authenticator app off an account (only when it has a passkey too: never the last way in).</summary>
    public bool RemoveApp(long userId) =>
        Exec("UPDATE users SET totp_secret = NULL, totp_pending = NULL WHERE id = $id AND EXISTS (SELECT 1 FROM user_passkeys WHERE user_id = $id)", ("$id", userId)) > 0;

    /// <summary>The ways an account can do the second step of signing in.</summary>
    public SignInMethods Methods(long userId)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT totp_secret IS NOT NULL,
              (SELECT COUNT(*) FROM user_passkeys WHERE user_id = $id),
              (SELECT COUNT(*) FROM user_recovery_codes WHERE user_id = $id AND used_at IS NULL)
            FROM users WHERE id = $id
            """;
        cmd.Parameters.AddWithValue("$id", userId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? new SignInMethods(r.GetBoolean(0), r.GetInt32(1), r.GetInt32(2)) : new SignInMethods(false, 0, 0);
    }

    // ---------- Passkeys ----------

    public const int MaxPasskeys = 20;

    /// <summary>The random id passkeys know this account by (never the username, which can change).</summary>
    public byte[] PasskeyHandle(long userId)
    {
        using (var c = db.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT webauthn_handle FROM users WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", userId);
            if (cmd.ExecuteScalar() is string existing && WebAuthn.FromBase64Url(existing) is { } bytes) return bytes;
        }
        var handle = RandomNumberGenerator.GetBytes(32);
        Exec("UPDATE users SET webauthn_handle = $h WHERE id = $id AND webauthn_handle IS NULL", ("$id", userId), ("$h", WebAuthn.Base64Url(handle)));
        return PasskeyHandle(userId);
    }

    public IReadOnlyList<PasskeyInfo> ListPasskeys(long userId)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, name, credential_id, rp_id, created_at, last_used_at FROM user_passkeys WHERE user_id = $u ORDER BY id";
        cmd.Parameters.AddWithValue("$u", userId);
        using var r = cmd.ExecuteReader();
        var list = new List<PasskeyInfo>();
        while (r.Read()) list.Add(new PasskeyInfo(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), Date(r, 4)!.Value, Date(r, 5)));
        return list;
    }

    /// <summary>Keeps a new passkey. False when the account has as many as it may, or the passkey is already someone's.</summary>
    public bool AddPasskey(long userId, PasskeyKey key, string name, string rpId)
    {
        if (ListPasskeys(userId).Count >= MaxPasskeys) return false;
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO user_passkeys (user_id, credential_id, public_key, alg, sign_count, name, rp_id, created_at)
            VALUES ($u, $cid, $pk, $alg, $count, $name, $rp, $now) ON CONFLICT(credential_id) DO NOTHING
            """;
        cmd.Parameters.AddWithValue("$u", userId);
        cmd.Parameters.AddWithValue("$cid", WebAuthn.Base64Url(key.CredentialId));
        cmd.Parameters.AddWithValue("$pk", key.PublicKey);
        cmd.Parameters.AddWithValue("$alg", key.Alg);
        cmd.Parameters.AddWithValue("$count", (long)key.SignCount);
        cmd.Parameters.AddWithValue("$name", name);
        cmd.Parameters.AddWithValue("$rp", rpId);
        cmd.Parameters.AddWithValue("$now", Iso(Now));
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>A passkey by the id the browser sends, with its owner.</summary>
    public StoredPasskey? FindPasskey(string? credentialId)
    {
        if (string.IsNullOrEmpty(credentialId) || credentialId.Length > 1400) return null;
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT p.id, p.user_id, u.username, p.public_key, p.alg, p.sign_count, p.rp_id, p.name
            FROM user_passkeys p JOIN users u ON u.id = p.user_id WHERE p.credential_id = $cid
            """;
        cmd.Parameters.AddWithValue("$cid", credentialId);
        using var r = cmd.ExecuteReader();
        return r.Read()
            ? new StoredPasskey(r.GetInt64(0), r.GetInt64(1), r.GetString(2), (byte[])r[3], r.GetInt32(4), (uint)r.GetInt64(5), r.GetString(6), r.GetString(7))
            : null;
    }

    public void PasskeyUsed(long passkeyId, uint signCount) =>
        Exec("UPDATE user_passkeys SET sign_count = $c, last_used_at = $now WHERE id = $id", ("$id", passkeyId), ("$c", (long)signCount), ("$now", Iso(Now)));

    public bool RenamePasskey(long userId, long passkeyId, string name) =>
        Exec("UPDATE user_passkeys SET name = $n WHERE id = $id AND user_id = $u", ("$id", passkeyId), ("$u", userId), ("$n", name)) > 0;

    /// <summary>Removes a passkey, unless it's the account's last way to do the second step.</summary>
    public bool RemovePasskey(long userId, long passkeyId) =>
        Exec("""
            DELETE FROM user_passkeys WHERE id = $id AND user_id = $u
              AND ((SELECT totp_secret FROM users WHERE id = $u) IS NOT NULL OR (SELECT COUNT(*) FROM user_passkeys WHERE user_id = $u) > 1)
            """, ("$id", passkeyId), ("$u", userId)) > 0;

    // ---------- Recovery codes ----------

    public const int RecoveryCodeCount = 10;

    /// <summary>Ten new one-time codes, replacing any the account had. Shown once; only their hashes are kept.</summary>
    public IReadOnlyList<string> NewRecoveryCodes(long userId)
    {
        var codes = Enumerable.Range(0, RecoveryCodeCount).Select(_ => Secrets.NewEnrollmentCode()).ToList();
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        using (var del = c.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM user_recovery_codes WHERE user_id = $u";
            del.Parameters.AddWithValue("$u", userId);
            del.ExecuteNonQuery();
        }
        foreach (var code in codes)
        {
            using var ins = c.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT OR IGNORE INTO user_recovery_codes (user_id, code_hash) VALUES ($u, $h)";
            ins.Parameters.AddWithValue("$u", userId);
            ins.Parameters.AddWithValue("$h", RecoveryHash(code));
            ins.ExecuteNonQuery();
        }
        tx.Commit();
        return codes;
    }

    /// <summary>Uses up one recovery code. True if it was one of the account's unused codes.</summary>
    public bool UseRecoveryCode(long userId, string? code)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Length > 64) return false;
        return Exec("UPDATE user_recovery_codes SET used_at = $now WHERE user_id = $u AND code_hash = $h AND used_at IS NULL",
            ("$u", userId), ("$h", RecoveryHash(code)), ("$now", Iso(Now))) > 0;
    }

    private static string RecoveryHash(string code) => Secrets.Hash("recovery:" + Secrets.NormalizeEnrollmentCode(code));

    // ---------- API keys ----------

    /// <summary>Creates an API key for scripts and automation. The key is shown once; only its hash is kept.</summary>
    public (long Id, string Key) CreateApiKey(string name, string role, string createdBy)
    {
        var key = ApiKeyPrefix + Secrets.NewOpaqueToken();
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO api_keys (name, key_hash, role, created_at, created_by) VALUES ($n, $h, $r, $now, $by) RETURNING id";
        cmd.Parameters.AddWithValue("$n", name.Trim());
        cmd.Parameters.AddWithValue("$h", Secrets.Hash(key));
        cmd.Parameters.AddWithValue("$r", role);
        cmd.Parameters.AddWithValue("$now", Iso(Now));
        cmd.Parameters.AddWithValue("$by", createdBy);
        return ((long)cmd.ExecuteScalar()!, key);
    }

    public Principal? AuthenticateApiKey(string? key)
    {
        if (key is null || !key.StartsWith(ApiKeyPrefix, StringComparison.Ordinal) || key.Length > 200) return null;
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, name, role FROM api_keys WHERE key_hash = $h";
        cmd.Parameters.AddWithValue("$h", Secrets.Hash(key));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var p = new Principal(null, $"api-key:{r.GetString(1)}", r.GetString(2), true);
        var id = r.GetInt64(0);
        r.Close();
        Exec("UPDATE api_keys SET last_used_at = $now WHERE id = $id", ("$id", id), ("$now", Iso(Now)));
        return p;
    }

    public IReadOnlyList<ApiKeyInfo> ListApiKeys()
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, name, role, created_at, created_by, last_used_at FROM api_keys ORDER BY id";
        using var r = cmd.ExecuteReader();
        var list = new List<ApiKeyInfo>();
        while (r.Read()) list.Add(new ApiKeyInfo(r.GetInt64(0), r.GetString(1), r.GetString(2), Date(r, 3)!.Value, r.GetString(4), Date(r, 5)));
        return list;
    }

    public bool DeleteApiKey(long id) => Exec("DELETE FROM api_keys WHERE id = $id", ("$id", id)) > 0;

    private int Exec(string sql, params (string Name, object Value)[] args)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
        return cmd.ExecuteNonQuery();
    }
}
