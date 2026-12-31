using Microsoft.Data.Sqlite;

namespace DeviceHaven.Server.Data;

/// <summary>
/// One SQLite file holds everything. There is no database server to install
/// or expose on the network. (Encryption of the file itself is planned; the
/// secrets inside are already stored only as hashes.)
/// </summary>
public sealed class Database
{
    private readonly string _connectionString;

    /// <param name="dataDirectory">The folder the database file is in.</param>
    /// <param name="pooling">Off for a copy that's deleted afterwards: pooled connections would keep the file open.</param>
    public Database(string dataDirectory, bool pooling = true)
    {
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(dataDirectory, "devicehaven.db"),
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            ForeignKeys = true,
            Pooling = pooling,
        }.ToString();
    }

    public SqliteConnection Open() => Open(_connectionString);

    /// <summary>A connection that shares nothing with the others and is really closed afterwards, for copying the database.</summary>
    public SqliteConnection OpenAlone() =>
        Open(new SqliteConnectionStringBuilder(_connectionString) { Cache = SqliteCacheMode.Private, Pooling = false }.ToString());

    /// <summary>Closes this database's idle connections, so its files can be replaced or deleted. Only while nothing uses it.</summary>
    public void ClosePool()
    {
        using var c = new SqliteConnection(_connectionString);
        SqliteConnection.ClearPool(c);
    }

    private static SqliteConnection Open(string connectionString)
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode = WAL; PRAGMA busy_timeout = 5000;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    public void Migrate()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS schema_info (version INTEGER NOT NULL);

            CREATE TABLE IF NOT EXISTS enrollment_codes (
                code_hash   TEXT PRIMARY KEY,
                created_at  TEXT NOT NULL,
                expires_at  TEXT NOT NULL,
                used_at     TEXT,
                used_by     TEXT,
                note        TEXT,
                max_uses    INTEGER NOT NULL DEFAULT 1,
                uses        INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS devices (
                id              TEXT PRIMARY KEY,
                hostname        TEXT NOT NULL,
                os_name         TEXT NOT NULL,
                os_version      TEXT NOT NULL,
                agent_version   TEXT NOT NULL,
                token_hash      TEXT NOT NULL,
                enrolled_at     TEXT NOT NULL,
                last_seen       TEXT,
                last_ip         TEXT,
                inventory_json  TEXT,
                inventory_hash  TEXT,
                inventory_at    TEXT,
                revoked         INTEGER NOT NULL DEFAULT 0,
                primary_ip      TEXT
            );

            CREATE TABLE IF NOT EXISTS settings (
                key   TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS audit_log (
                id      INTEGER PRIMARY KEY AUTOINCREMENT,
                at      TEXT NOT NULL,
                actor   TEXT NOT NULL,
                action  TEXT NOT NULL,
                target  TEXT,
                detail  TEXT
            );

            -- The audit log can only be added to, never changed or deleted.
            CREATE TRIGGER IF NOT EXISTS audit_log_no_update BEFORE UPDATE ON audit_log
            BEGIN SELECT RAISE(ABORT, 'audit log is append-only'); END;
            CREATE TRIGGER IF NOT EXISTS audit_log_no_delete BEFORE DELETE ON audit_log
            BEGIN SELECT RAISE(ABORT, 'audit log is append-only'); END;

            CREATE TABLE IF NOT EXISTS commands (
                id            TEXT PRIMARY KEY,
                device_id     TEXT NOT NULL,
                kind          TEXT NOT NULL,
                payload       TEXT,
                status        TEXT NOT NULL,          -- pending, sent, done, failed
                created_at    TEXT NOT NULL,
                created_by    TEXT NOT NULL,
                sent_at       TEXT,
                completed_at  TEXT,
                result        TEXT
            );
            CREATE INDEX IF NOT EXISTS commands_device ON commands (device_id, status);

            -- What each PC reported as waiting, replaced on every new report.
            CREATE TABLE IF NOT EXISTS device_updates (
                device_id          TEXT NOT NULL,
                kind               TEXT NOT NULL,     -- app or windows
                key                TEXT NOT NULL,     -- winget id or Windows update id
                title              TEXT NOT NULL,
                current_version    TEXT,
                available_version  TEXT,
                severity           TEXT,
                kb                 TEXT,
                size_bytes         INTEGER,
                may_restart        INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (device_id, kind, key)
            );

            -- Your approvals, and how each install went.
            CREATE TABLE IF NOT EXISTS update_approvals (
                device_id     TEXT NOT NULL,
                kind          TEXT NOT NULL,
                key           TEXT NOT NULL,
                command_id    TEXT NOT NULL,
                status        TEXT NOT NULL,          -- approved, installed, failed
                message       TEXT,
                approved_at   TEXT NOT NULL,
                approved_by   TEXT NOT NULL,
                completed_at  TEXT,
                PRIMARY KEY (device_id, kind, key)
            );

            INSERT INTO schema_info (version)
            SELECT 1 WHERE NOT EXISTS (SELECT 1 FROM schema_info);
            """;
        command.ExecuteNonQuery();

        // Version 0.3: people who sign in to the console, their sessions, and API keys.
        using (var auth = connection.CreateCommand())
        {
            auth.CommandText = """
                CREATE TABLE IF NOT EXISTS users (
                    id             INTEGER PRIMARY KEY AUTOINCREMENT,
                    username       TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    password_hash  TEXT NOT NULL,
                    role           TEXT NOT NULL,
                    totp_secret    TEXT,
                    totp_pending   TEXT,
                    totp_last_step INTEGER NOT NULL DEFAULT 0,
                    created_at     TEXT NOT NULL,
                    last_login_at  TEXT,
                    failed_logins  INTEGER NOT NULL DEFAULT 0,
                    locked_until   TEXT
                );
                CREATE TABLE IF NOT EXISTS sessions (
                    token_hash TEXT PRIMARY KEY,
                    user_id    INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
                    stage      INTEGER NOT NULL,
                    created_at TEXT NOT NULL,
                    expires_at TEXT NOT NULL,
                    ip         TEXT
                );
                CREATE TABLE IF NOT EXISTS api_keys (
                    id           INTEGER PRIMARY KEY AUTOINCREMENT,
                    name         TEXT NOT NULL,
                    key_hash     TEXT NOT NULL UNIQUE,
                    role         TEXT NOT NULL,
                    created_at   TEXT NOT NULL,
                    created_by   TEXT NOT NULL,
                    last_used_at TEXT
                );
                """;
            auth.ExecuteNonQuery();
        }

        // Version 0.3: device groups with update policies, and when each update was first seen.
        using (var groups = connection.CreateCommand())
        {
            groups.CommandText = """
                CREATE TABLE IF NOT EXISTS device_groups (
                    id         INTEGER PRIMARY KEY AUTOINCREMENT,
                    name       TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    policy     TEXT,
                    created_at TEXT NOT NULL
                );
                INSERT INTO device_groups (id, name, policy, created_at)
                SELECT 1, 'Everyone', NULL, strftime('%Y-%m-%dT%H:%M:%fZ', 'now')
                WHERE NOT EXISTS (SELECT 1 FROM device_groups WHERE id = 1);
                CREATE TABLE IF NOT EXISTS alert_destinations (
                    id           INTEGER PRIMARY KEY AUTOINCREMENT,
                    name         TEXT NOT NULL,
                    kind         TEXT NOT NULL,
                    enabled      INTEGER NOT NULL DEFAULT 1,
                    target       TEXT NOT NULL,
                    config       TEXT NOT NULL,
                    created_at   TEXT NOT NULL,
                    last_sent_at TEXT,
                    last_result  TEXT
                );
                CREATE TABLE IF NOT EXISTS alert_state (
                    device_id  TEXT NOT NULL,
                    key        TEXT NOT NULL,
                    kind       TEXT NOT NULL,
                    title      TEXT NOT NULL,
                    message    TEXT NOT NULL,
                    since      TEXT NOT NULL,
                    alerted_at TEXT,
                    PRIMARY KEY (device_id, key)
                );
                CREATE TABLE IF NOT EXISTS alert_history (
                    id        INTEGER PRIMARY KEY AUTOINCREMENT,
                    at        TEXT NOT NULL,
                    device_id TEXT NOT NULL,
                    hostname  TEXT NOT NULL,
                    kind      TEXT NOT NULL,
                    title     TEXT NOT NULL,
                    message   TEXT NOT NULL,
                    resolved  INTEGER NOT NULL,
                    delivery  TEXT
                );
                -- 0.3 switches the live connection on (it existed before but was never offered).
                UPDATE settings SET value = json_set(value, '$.liveConnection', json('true'))
                WHERE key = 'agent.global' AND NOT EXISTS (SELECT 1 FROM settings WHERE key = 'migrated.live_on');
                INSERT OR IGNORE INTO settings (key, value) VALUES ('migrated.live_on', '1');
                CREATE TABLE IF NOT EXISTS app_catalog (
                    id           TEXT PRIMARY KEY COLLATE NOCASE,
                    name         TEXT NOT NULL,
                    publisher    TEXT,
                    self_service INTEGER NOT NULL DEFAULT 0,
                    added_at     TEXT NOT NULL,
                    added_by     TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS scripts (
                    id          INTEGER PRIMARY KEY AUTOINCREMENT,
                    name        TEXT NOT NULL,
                    description TEXT,
                    body        TEXT NOT NULL,
                    timeout     INTEGER NOT NULL DEFAULT 300,
                    updated_at  TEXT NOT NULL,
                    updated_by  TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS update_first_seen (
                    kind          TEXT NOT NULL,
                    key           TEXT NOT NULL,
                    first_seen_at TEXT NOT NULL,
                    PRIMARY KEY (kind, key)
                );
                """;
            groups.ExecuteNonQuery();
        }

        // Version 0.1.9: devices.primary_ip (the PC's own main IPv4 address).
        AddColumnIfMissing(connection, "devices", "primary_ip", "TEXT");

        // Version 0.2: update reports.
        AddColumnIfMissing(connection, "devices", "updates_hash", "TEXT");
        AddColumnIfMissing(connection, "devices", "updates_at", "TEXT");
        AddColumnIfMissing(connection, "devices", "group_id", "INTEGER");
        AddColumnIfMissing(connection, "devices", "caps_scripts", "INTEGER");
        AddColumnIfMissing(connection, "devices", "display_name", "TEXT");
        AddColumnIfMissing(connection, "devices", "lost_at", "TEXT");             // 0.11: lost mode
        AddColumnIfMissing(connection, "devices", "lost_message", "TEXT");
        AddColumnIfMissing(connection, "devices", "wipe_requested_at", "TEXT");   // 0.11: reset to factory settings
        AddColumnIfMissing(connection, "devices", "agent_update_requested", "INTEGER");
        AddColumnIfMissing(connection, "commands", "output", "TEXT");
        AddColumnIfMissing(connection, "device_updates", "categories", "TEXT");
        AddColumnIfMissing(connection, "devices", "reboot_pending", "INTEGER NOT NULL DEFAULT 0");
        AddColumnIfMissing(connection, "devices", "updates_error", "TEXT");

        // Version 0.9: enrolment codes made for an image put PCs straight into a group.
        AddColumnIfMissing(connection, "enrollment_codes", "group_id", "INTEGER");
        using (var imaging = connection.CreateCommand())
        {
            // Version 0.9: imaging.
            imaging.CommandText = """
                CREATE TABLE IF NOT EXISTS imaging_sources (
                    id             TEXT PRIMARY KEY,
                    name           TEXT NOT NULL,
                    file_name      TEXT NOT NULL,
                    size           INTEGER NOT NULL,
                    sha256         TEXT NOT NULL,
                    install_path   TEXT NOT NULL,
                    install_size   INTEGER NOT NULL,
                    install_sha256 TEXT NOT NULL,
                    editions       TEXT NOT NULL,
                    boot           TEXT,
                    added_at       TEXT NOT NULL,
                    added_by       TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS imaging_drivers (
                    id        TEXT PRIMARY KEY,
                    name      TEXT NOT NULL,
                    file_name TEXT NOT NULL,
                    size      INTEGER NOT NULL,
                    sha256    TEXT NOT NULL,
                    added_at  TEXT NOT NULL,
                    added_by  TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS os_images (
                    id                  TEXT PRIMARY KEY,
                    name                TEXT NOT NULL,
                    source_id           TEXT NOT NULL,
                    edition_index       INTEGER NOT NULL,
                    edition_name        TEXT NOT NULL,
                    settings            TEXT NOT NULL,
                    settings_hash       TEXT NOT NULL,
                    built_settings_hash TEXT,
                    admin_password      BLOB,
                    status              TEXT NOT NULL,
                    step                TEXT,
                    percent             INTEGER NOT NULL DEFAULT 0,
                    message             TEXT,
                    log                 TEXT,
                    builder_id          TEXT,
                    command_id          TEXT,
                    token_hash          TEXT,
                    build_started_at    TEXT,
                    built_version       INTEGER NOT NULL DEFAULT 0,
                    built_at            TEXT,
                    files               TEXT,
                    inspection          TEXT,
                    created_at          TEXT NOT NULL,
                    created_by          TEXT NOT NULL,
                    updated_at          TEXT NOT NULL
                );
                """;
            imaging.ExecuteNonQuery();
        }
        AddColumnIfMissing(connection, "imaging_sources", "boot", "TEXT");

        // Version 0.8: scheduled jobs (commands that expire if a PC stays offline).
        AddColumnIfMissing(connection, "commands", "expires_at", "TEXT");
        using (var schedules = connection.CreateCommand())
        {
            schedules.CommandText = """
                CREATE TABLE IF NOT EXISTS scheduled_jobs (
                    id              INTEGER PRIMARY KEY AUTOINCREMENT,
                    name            TEXT NOT NULL,
                    enabled         INTEGER NOT NULL DEFAULT 1,
                    kind            TEXT NOT NULL,
                    item_id         TEXT,
                    restart_minutes INTEGER,
                    message         TEXT,
                    targets         TEXT NOT NULL,
                    schedule        TEXT NOT NULL,
                    wake_first      INTEGER NOT NULL DEFAULT 0,
                    catch_up_hours  INTEGER NOT NULL DEFAULT 12,
                    last_run_at     TEXT,
                    last_result     TEXT,
                    woke_for        TEXT,
                    created_at      TEXT NOT NULL,
                    created_by      TEXT NOT NULL
                );
                """;
            schedules.ExecuteNonQuery();
        }

        // Version 0.10: BitLocker recovery keys, managed admin passwords, group settings.
        AddColumnIfMissing(connection, "devices", "escrow_hash", "TEXT");
        AddColumnIfMissing(connection, "devices", "admin_rotate_due", "TEXT");
        AddColumnIfMissing(connection, "devices", "policy_result", "TEXT");
        using (var security = connection.CreateCommand())
        {
            security.CommandText = """
                CREATE TABLE IF NOT EXISTS recovery_keys (
                    device_id    TEXT NOT NULL,
                    protector_id TEXT NOT NULL,
                    volume       TEXT NOT NULL,
                    secret       TEXT NOT NULL,      -- encrypted with Data Protection
                    first_seen   TEXT NOT NULL,
                    last_seen    TEXT NOT NULL,
                    removed_at   TEXT,
                    PRIMARY KEY (device_id, protector_id)
                );
                CREATE TABLE IF NOT EXISTS admin_passwords (
                    rotation_id  TEXT PRIMARY KEY,
                    device_id    TEXT NOT NULL,
                    account      TEXT NOT NULL,
                    secret       TEXT,               -- encrypted with Data Protection
                    state        TEXT NOT NULL,      -- requested, staged, current, old, failed
                    command_id   TEXT,
                    message      TEXT,
                    created_at   TEXT NOT NULL,
                    applied_at   TEXT
                );
                CREATE INDEX IF NOT EXISTS admin_passwords_device ON admin_passwords (device_id, state);
                """;
            security.ExecuteNonQuery();
        }

        // Version 0.11: performance history and Defender reports.
        AddColumnIfMissing(connection, "devices", "defender_json", "TEXT");
        AddColumnIfMissing(connection, "devices", "defender_hash", "TEXT");
        AddColumnIfMissing(connection, "devices", "defender_at", "TEXT");
        // Version 0.13: technicians limited to some groups, and accounts that sign in with Microsoft Entra ID.
        AddColumnIfMissing(connection, "users", "scope", "TEXT");
        AddColumnIfMissing(connection, "users", "entra_oid", "TEXT");
        using (var perf = connection.CreateCommand())
        {
            perf.CommandText = """
                CREATE TABLE IF NOT EXISTS perf_minute (
                    device_id TEXT NOT NULL, at INTEGER NOT NULL,
                    cpu REAL NOT NULL, cpu_max REAL NOT NULL, mem REAL NOT NULL, disk_free REAL NOT NULL,
                    net_in INTEGER NOT NULL, net_out INTEGER NOT NULL,
                    PRIMARY KEY (device_id, at)
                ) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS perf_hour (
                    device_id TEXT NOT NULL, at INTEGER NOT NULL, n INTEGER NOT NULL,
                    cpu_sum REAL NOT NULL, cpu_max REAL NOT NULL, mem_sum REAL NOT NULL, mem_max REAL NOT NULL, disk_free REAL NOT NULL,
                    net_in_sum INTEGER NOT NULL, net_out_sum INTEGER NOT NULL,
                    PRIMARY KEY (device_id, at)
                ) WITHOUT ROWID;
                CREATE INDEX IF NOT EXISTS perf_minute_at ON perf_minute (at);
                """;
            perf.ExecuteNonQuery();
        }

        // Version 0.12: configurations, each aimed at groups and PCs.
        using (var configurations = connection.CreateCommand())
        {
            configurations.CommandText = """
                CREATE TABLE IF NOT EXISTS configurations (
                    id          INTEGER PRIMARY KEY,
                    name        TEXT NOT NULL,
                    type        TEXT NOT NULL,
                    description TEXT,
                    settings    TEXT NOT NULL,
                    targets     TEXT NOT NULL,
                    paused      INTEGER NOT NULL DEFAULT 0,
                    priority    INTEGER NOT NULL DEFAULT 50,
                    revision    INTEGER NOT NULL DEFAULT 1,
                    updated_at  TEXT NOT NULL,
                    updated_by  TEXT NOT NULL
                );
                """;
            configurations.ExecuteNonQuery();
        }

        // Version 0.12: saved list views (filters, columns and sort), personal or shared with every technician.
        using (var views = connection.CreateCommand())
        {
            views.CommandText = """
                CREATE TABLE IF NOT EXISTS saved_views (
                    id          INTEGER PRIMARY KEY,
                    page        TEXT NOT NULL,
                    name        TEXT NOT NULL COLLATE NOCASE,
                    owner       TEXT NOT NULL COLLATE NOCASE,
                    shared      INTEGER NOT NULL DEFAULT 0,
                    state       TEXT NOT NULL,
                    updated_at  TEXT NOT NULL,
                    UNIQUE (page, owner, name)
                );
                """;
            views.ExecuteNonQuery();
        }

        // Version 0.13: vulnerability data from Microsoft, the NVD and CISA, matched to each PC's Windows build and apps.
        using (var vulns = connection.CreateCommand())
        {
            vulns.CommandText = """
                CREATE TABLE IF NOT EXISTS vuln_cves (
                    id          TEXT PRIMARY KEY,
                    title       TEXT,
                    score       REAL,
                    severity    TEXT NOT NULL,
                    exploited   INTEGER NOT NULL DEFAULT 0,
                    published   TEXT,
                    updated_at  TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS vuln_windows (
                    cve             TEXT NOT NULL,
                    build           INTEGER NOT NULL,
                    fixed_revision  INTEGER NOT NULL,
                    kb              TEXT,
                    product         TEXT,
                    doc             TEXT NOT NULL,
                    released        TEXT,
                    PRIMARY KEY (cve, build)
                );
                CREATE INDEX IF NOT EXISTS vuln_windows_doc ON vuln_windows (doc);
                CREATE TABLE IF NOT EXISTS vuln_app_ranges (
                    cve         TEXT NOT NULL,
                    product     TEXT NOT NULL,
                    exact       TEXT,
                    start_incl  TEXT,
                    start_excl  TEXT,
                    end_incl    TEXT,
                    end_excl    TEXT
                );
                CREATE INDEX IF NOT EXISTS vuln_app_ranges_product ON vuln_app_ranges (product, cve);
                CREATE TABLE IF NOT EXISTS vuln_kev (
                    cve         TEXT PRIMARY KEY,
                    added       TEXT,
                    ransomware  INTEGER NOT NULL DEFAULT 0
                );
                CREATE TABLE IF NOT EXISTS vuln_feed_state (
                    key    TEXT PRIMARY KEY,
                    value  TEXT NOT NULL
                );
                """;
            vulns.ExecuteNonQuery();
        }

        // Version 0.13: every install result, kept after its approval is tidied away (patch rings, compliance).
        using (var history = connection.CreateCommand())
        {
            history.CommandText = """
                CREATE TABLE IF NOT EXISTS update_history (
                    device_id  TEXT NOT NULL,
                    kind       TEXT NOT NULL,
                    key        TEXT NOT NULL,
                    version    TEXT,
                    status     TEXT NOT NULL,
                    message    TEXT,
                    at         TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS update_history_key ON update_history (kind, key, device_id, at);
                """;
            history.ExecuteNonQuery();
        }

        // Version 0.13.162: who approved each install, and the restart each PC is waiting for (Updates, Monitor pages).
        AddColumnIfMissing(connection, "update_history", "approved_by", "TEXT");
        AddColumnIfMissing(connection, "devices", "restart_plan", "TEXT");
        AddColumnIfMissing(connection, "devices", "version_holds", "TEXT");
        using (var index = connection.CreateCommand())
        {
            index.CommandText = "CREATE INDEX IF NOT EXISTS update_history_at ON update_history (at)";
            index.ExecuteNonQuery();
        }

        // Version 0.13: image passwords beyond the admin's, what a build contains, and update packages for images.
        AddColumnIfMissing(connection, "os_images", "secrets", "BLOB");
        AddColumnIfMissing(connection, "os_images", "built_features", "INTEGER");
        AddColumnIfMissing(connection, "imaging_drivers", "models", "TEXT");
        AddColumnIfMissing(connection, "imaging_drivers", "source", "TEXT");   // where DeviceHaven fetched it from (Dell, HP, Lenovo)
        AddColumnIfMissing(connection, "os_images", "active_version", "INTEGER");
        AddColumnIfMissing(connection, "os_images", "rebuild_tried_at", "TEXT");
        AddColumnIfMissing(connection, "enrollment_codes", "image_id", "TEXT");
        AddColumnIfMissing(connection, "devices", "image_id", "TEXT");
        AddColumnIfMissing(connection, "devices", "image_version", "INTEGER");   // the image's build that installed it
        // windows, linux or macos (null on rows from before: the console works it out from os_name), and the kind
        // of computer a Linux or Mac agent says it is (server, container, vm, proxmox, raspberry-pi, laptop, desktop).
        AddColumnIfMissing(connection, "devices", "platform", "TEXT");
        AddColumnIfMissing(connection, "devices", "kind", "TEXT");
        using (var updates = connection.CreateCommand())
        {
            updates.CommandText = """
                CREATE TABLE IF NOT EXISTS captures (
                    id             TEXT PRIMARY KEY,
                    device_id      TEXT NOT NULL,
                    hostname       TEXT NOT NULL,
                    serial         TEXT,
                    mac            TEXT,
                    base_source_id TEXT NOT NULL,
                    status         TEXT NOT NULL,
                    message        TEXT,
                    received       INTEGER NOT NULL,
                    source_id      TEXT,
                    created_at     TEXT NOT NULL,
                    updated_at     TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS image_versions (
                    image_id       TEXT NOT NULL,
                    version        INTEGER NOT NULL,
                    built_at       TEXT NOT NULL,
                    message        TEXT,
                    files          TEXT NOT NULL,
                    built_features INTEGER NOT NULL,
                    PRIMARY KEY (image_id, version)
                );
                CREATE TABLE IF NOT EXISTS setup_runs (
                    device_id  TEXT PRIMARY KEY,
                    image_id   TEXT NOT NULL,
                    image_name TEXT NOT NULL,
                    steps      TEXT NOT NULL,
                    current    INTEGER NOT NULL,
                    status     TEXT NOT NULL,
                    started_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS installs (
                    id            TEXT PRIMARY KEY,
                    how           TEXT NOT NULL,
                    status        TEXT NOT NULL,
                    stage         INTEGER NOT NULL,
                    detail        TEXT,
                    percent       INTEGER NOT NULL DEFAULT 0,
                    ip            TEXT,
                    manufacturer  TEXT,
                    model         TEXT,
                    serial        TEXT,
                    macs          TEXT,
                    disk          TEXT,
                    image_id      TEXT,
                    image_name    TEXT,
                    image_version INTEGER,
                    prestaged     TEXT,
                    approved_by   TEXT,
                    device_id     TEXT,
                    hostname      TEXT,
                    logs_command  TEXT,
                    events        TEXT NOT NULL,
                    started_at    TEXT NOT NULL,
                    updated_at    TEXT NOT NULL,
                    finished_at   TEXT
                );
                CREATE INDEX IF NOT EXISTS installs_device ON installs (device_id);
                CREATE TABLE IF NOT EXISTS prestaged_pcs (
                    id         TEXT PRIMARY KEY,
                    serial     TEXT,
                    mac        TEXT,
                    name       TEXT,
                    group_id   INTEGER,
                    image_id   TEXT,
                    note       TEXT,
                    created_at TEXT NOT NULL,
                    used_by    TEXT,
                    used_at    TEXT
                );
                CREATE TABLE IF NOT EXISTS imaging_files (
                    id         TEXT PRIMARY KEY,
                    name       TEXT NOT NULL,
                    file_name  TEXT NOT NULL,
                    size       INTEGER NOT NULL,
                    sha256     TEXT NOT NULL,
                    added_at   TEXT NOT NULL,
                    added_by   TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS imaging_updates (
                    id         TEXT PRIMARY KEY,
                    name       TEXT NOT NULL,
                    file_name  TEXT NOT NULL,
                    size       INTEGER NOT NULL,
                    sha256     TEXT NOT NULL,
                    added_at   TEXT NOT NULL,
                    added_by   TEXT NOT NULL
                );
                """;
            updates.ExecuteNonQuery();
            AddColumnIfMissing(connection, "prestaged_pcs", "replaces", "TEXT");   // reinstalls pushed from the console
        }

        // Version 0.13: settings a PC found changed and put back.
        using (var drift = connection.CreateCommand())
        {
            drift.CommandText = """
                CREATE TABLE IF NOT EXISTS policy_drift (
                    id         INTEGER PRIMARY KEY,
                    device_id  TEXT NOT NULL,
                    at         TEXT NOT NULL,
                    value_key  TEXT NOT NULL,
                    setting    TEXT
                );
                CREATE INDEX IF NOT EXISTS policy_drift_at ON policy_drift (at);
                CREATE INDEX IF NOT EXISTS policy_drift_value ON policy_drift (device_id, value_key, at);
                """;
            drift.ExecuteNonQuery();
        }

        // Version 0.13: groups chosen by rules.
        using (var smart = connection.CreateCommand())
        {
            smart.CommandText = """
                CREATE TABLE IF NOT EXISTS smart_groups (
                    id          INTEGER PRIMARY KEY,
                    name        TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    match       TEXT NOT NULL,
                    rules       TEXT NOT NULL,
                    updated_at  TEXT NOT NULL,
                    updated_by  TEXT NOT NULL
                );
                """;
            smart.ExecuteNonQuery();
        }

        // Version 0.13: risky actions waiting for a second admin.
        using (var requests = connection.CreateCommand())
        {
            requests.CommandText = """
                CREATE TABLE IF NOT EXISTS change_requests (
                    id            INTEGER PRIMARY KEY,
                    kind          TEXT NOT NULL,
                    summary       TEXT NOT NULL,
                    payload       TEXT NOT NULL,
                    requested_by  TEXT NOT NULL,
                    requested_at  TEXT NOT NULL,
                    status        TEXT NOT NULL,
                    decided_by    TEXT,
                    decided_at    TEXT,
                    note          TEXT
                );
                """;
            requests.ExecuteNonQuery();
        }

        // Version 0.11: updates you've declined everywhere.
        using (var declines = connection.CreateCommand())
        {
            declines.CommandText = """
                CREATE TABLE IF NOT EXISTS update_declines (
                    kind        TEXT NOT NULL,
                    key         TEXT NOT NULL,
                    declined_at TEXT NOT NULL,
                    declined_by TEXT NOT NULL,
                    PRIMARY KEY (kind, key)
                ) WITHOUT ROWID;
                """;
            declines.ExecuteNonQuery();
        }

        // Version 0.11: automations (when something happens to a PC, do things) and what they did.
        using (var automations = connection.CreateCommand())
        {
            automations.CommandText = """
                CREATE TABLE IF NOT EXISTS automation_rules (
                    id         INTEGER PRIMARY KEY,
                    spec       TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    updated_by TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS automation_runs (
                    id        INTEGER PRIMARY KEY,
                    rule_id   INTEGER NOT NULL,
                    rule_name TEXT NOT NULL,
                    device_id TEXT NOT NULL,
                    hostname  TEXT NOT NULL,
                    at        TEXT NOT NULL,
                    reason    TEXT NOT NULL,
                    result    TEXT NOT NULL,
                    ok        INTEGER NOT NULL
                );
                CREATE INDEX IF NOT EXISTS automation_runs_rule ON automation_runs (rule_id, device_id, at);
                CREATE TABLE IF NOT EXISTS automation_seen (
                    rule_id     INTEGER NOT NULL,
                    device_id   TEXT NOT NULL,
                    problem_key TEXT NOT NULL,
                    PRIMARY KEY (rule_id, device_id, problem_key)
                ) WITHOUT ROWID;
                """;
            automations.ExecuteNonQuery();
        }

        // Version 0.11: asset details typed in for each PC (who has it, where, warranty).
        using (var assets = connection.CreateCommand())
        {
            assets.CommandText = """
                CREATE TABLE IF NOT EXISTS device_assets (
                    device_id  TEXT PRIMARY KEY,
                    data       TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    updated_by TEXT NOT NULL
                );
                """;
            assets.ExecuteNonQuery();
        }

        // Version 0.14: device policies (screen lock, power, Windows Update), each PC's own values, and what each PC reports.
        using (var policies = connection.CreateCommand())
        {
            policies.CommandText = """
                CREATE TABLE IF NOT EXISTS device_policies (
                    id          INTEGER PRIMARY KEY,
                    name        TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    description TEXT,
                    priority    INTEGER NOT NULL,
                    settings    TEXT NOT NULL,
                    targets     TEXT NOT NULL,
                    created_at  TEXT NOT NULL,
                    updated_at  TEXT NOT NULL,
                    updated_by  TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS device_policy_overrides (
                    device_id  TEXT NOT NULL,
                    setting_id TEXT NOT NULL,
                    value      TEXT,
                    set_at     TEXT NOT NULL,
                    set_by     TEXT NOT NULL,
                    PRIMARY KEY (device_id, setting_id)
                ) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS device_policy_state (
                    device_id TEXT PRIMARY KEY,
                    held_hash TEXT NOT NULL,
                    report    TEXT,
                    at        TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS device_policy_corrections (
                    device_id  TEXT NOT NULL,
                    setting_id TEXT NOT NULL,
                    at         TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS device_policy_corrections_at ON device_policy_corrections (at);
                """;
            policies.ExecuteNonQuery();
        }
        // Version 0.13.125: a policy's own registry values.
        AddColumnIfMissing(connection, "device_policies", "custom", "TEXT");

        // Version 0.13.128: policies become GPOs, linked to the top of the tree, groups and smart groups, with a link
        // order in each place; groups nest and can block inheritance.
        using (var gpo = connection.CreateCommand())
        {
            gpo.CommandText = """
                CREATE TABLE IF NOT EXISTS policy_links (
                    policy_id  INTEGER NOT NULL,
                    kind       TEXT NOT NULL,
                    target     TEXT NOT NULL,
                    enforced   INTEGER NOT NULL DEFAULT 0,
                    enabled    INTEGER NOT NULL DEFAULT 1,
                    link_order INTEGER NOT NULL,
                    PRIMARY KEY (policy_id, kind, target)
                ) WITHOUT ROWID;
                """;
            gpo.ExecuteNonQuery();
        }
        AddColumnIfMissing(connection, "device_groups", "parent_id", "INTEGER");
        AddColumnIfMissing(connection, "device_groups", "sort", "INTEGER NOT NULL DEFAULT 0");
        AddColumnIfMissing(connection, "device_groups", "block_inheritance", "INTEGER NOT NULL DEFAULT 0");
        if (AddColumnIfMissing(connection, "device_policies", "status", "TEXT")) LinkOlderPolicies(connection);

        // Version 0.13.130: comments on a GPO's settings, and each GPO's History (every version, to restore one).
        AddColumnIfMissing(connection, "device_policies", "comments", "TEXT");
        using (var history = connection.CreateCommand())
        {
            history.CommandText = """
                CREATE TABLE IF NOT EXISTS policy_versions (
                    policy_id INTEGER NOT NULL,
                    version   INTEGER NOT NULL,
                    at        TEXT NOT NULL,
                    actor     TEXT NOT NULL,
                    reason    TEXT,
                    changes   TEXT NOT NULL,
                    snapshot  TEXT NOT NULL,
                    PRIMARY KEY (policy_id, version)
                ) WITHOUT ROWID;
                """;
            history.ExecuteNonQuery();
        }

        // Version 0.13.133: Refresh policy now (like gpupdate /force): the PC re-applies its GPOs at its next check-in.
        using (var refresh = connection.CreateCommand())
        {
            refresh.CommandText = """
                CREATE TABLE IF NOT EXISTS policy_refresh (
                    device_id    TEXT PRIMARY KEY,
                    requested_at TEXT NOT NULL,
                    requested_by TEXT NOT NULL,
                    sent_at      TEXT,
                    done_at      TEXT
                );
                """;
            refresh.ExecuteNonQuery();
        }

        // Version 0.13.135: which PCs each catalog app was sent to, and how each went, like package_deployments.
        using (var apps = connection.CreateCommand())
        {
            apps.CommandText = """
                CREATE TABLE IF NOT EXISTS app_deployments (
                    app_id     TEXT NOT NULL COLLATE NOCASE,
                    device_id  TEXT NOT NULL,
                    action     TEXT NOT NULL,
                    command_id TEXT NOT NULL,
                    at         TEXT NOT NULL,
                    status     TEXT,
                    message    TEXT,
                    PRIMARY KEY (app_id, device_id)
                );
                """;
            apps.ExecuteNonQuery();
        }

        // Version 0.14: passkeys and recovery codes, as more ways to do two-step sign-in.
        using (var signIn = connection.CreateCommand())
        {
            signIn.CommandText = """
                CREATE TABLE IF NOT EXISTS user_passkeys (
                    id            INTEGER PRIMARY KEY AUTOINCREMENT,
                    user_id       INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
                    credential_id TEXT NOT NULL UNIQUE,
                    public_key    BLOB NOT NULL,
                    alg           INTEGER NOT NULL,
                    sign_count    INTEGER NOT NULL DEFAULT 0,
                    name          TEXT NOT NULL,
                    rp_id         TEXT NOT NULL,
                    created_at    TEXT NOT NULL,
                    last_used_at  TEXT
                );
                CREATE INDEX IF NOT EXISTS user_passkeys_user ON user_passkeys (user_id);
                CREATE TABLE IF NOT EXISTS user_recovery_codes (
                    user_id   INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
                    code_hash TEXT NOT NULL,
                    used_at   TEXT,
                    PRIMARY KEY (user_id, code_hash)
                );
                """;
            signIn.ExecuteNonQuery();
        }
        AddColumnIfMissing(connection, "users", "webauthn_handle", "TEXT");

        // Version 0.7: your own MSI/EXE packages.
        using var packages = connection.CreateCommand();
        packages.CommandText = """
            CREATE TABLE IF NOT EXISTS software_packages (
                id              TEXT PRIMARY KEY,
                name            TEXT NOT NULL,
                version         TEXT NOT NULL,
                file_name       TEXT NOT NULL,
                kind            TEXT NOT NULL,
                sha256          TEXT NOT NULL,
                size            INTEGER NOT NULL,
                install_args    TEXT,
                uninstall_args  TEXT,
                detect_name     TEXT,
                timeout_minutes INTEGER NOT NULL DEFAULT 60,
                added_at        TEXT NOT NULL,
                added_by        TEXT NOT NULL,
                updated_at      TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS package_assignments (
                package_id TEXT NOT NULL,
                group_id   INTEGER NOT NULL,
                PRIMARY KEY (package_id, group_id)
            );
            CREATE TABLE IF NOT EXISTS package_deployments (
                package_id TEXT NOT NULL,
                device_id  TEXT NOT NULL,
                action     TEXT NOT NULL,
                version    TEXT NOT NULL,
                command_id TEXT NOT NULL,
                at         TEXT NOT NULL,
                PRIMARY KEY (package_id, device_id)
            );
            """;
        packages.ExecuteNonQuery();

        MigrateAppAssignments(connection);

        // 0.13.161: staged rollouts (a change goes to a few devices first). base: a GPO as it was, for devices still waiting.
        using var rollouts = connection.CreateCommand();
        rollouts.CommandText = """
            CREATE TABLE IF NOT EXISTS rollouts (
                id               INTEGER PRIMARY KEY AUTOINCREMENT,
                kind             TEXT NOT NULL,
                subject          TEXT NOT NULL COLLATE NOCASE,
                title            TEXT NOT NULL,
                version          TEXT,
                state            TEXT NOT NULL,
                stage            INTEGER NOT NULL,
                stage_started_at TEXT NOT NULL,
                created_at       TEXT NOT NULL,
                created_by       TEXT NOT NULL,
                reason           TEXT,
                ended_at         TEXT,
                rules            TEXT NOT NULL,
                base             TEXT
            );
            CREATE INDEX IF NOT EXISTS ix_rollouts_state ON rollouts (state);
            CREATE TABLE IF NOT EXISTS rollout_devices (
                rollout_id INTEGER NOT NULL REFERENCES rollouts (id) ON DELETE CASCADE,
                device_id  TEXT NOT NULL,
                stage      INTEGER NOT NULL,
                offered_at TEXT,
                result     TEXT,
                result_at  TEXT,
                message    TEXT,
                ignored    INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (rollout_id, device_id)
            );
            """;
        rollouts.ExecuteNonQuery();

        // 0.13.144: update rings (who gets updates when), and who each ring is for.
        using var rings = connection.CreateCommand();
        rings.CommandText = """
            CREATE TABLE IF NOT EXISTS update_rings (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                name        TEXT NOT NULL UNIQUE COLLATE NOCASE,
                description TEXT,
                sort        INTEGER NOT NULL DEFAULT 0,
                is_default  INTEGER NOT NULL DEFAULT 0,
                settings    TEXT NOT NULL,
                created_at  TEXT NOT NULL,
                updated_at  TEXT,
                updated_by  TEXT
            );
            CREATE TABLE IF NOT EXISTS update_ring_targets (
                ring_id  INTEGER NOT NULL,
                kind     TEXT NOT NULL,
                target   TEXT NOT NULL COLLATE NOCASE,
                excluded INTEGER NOT NULL DEFAULT 0,
                added_at TEXT NOT NULL,
                added_by TEXT NOT NULL,
                PRIMARY KEY (ring_id, kind, target)
            );
            """;
        rings.ExecuteNonQuery();

        // 0.13.144: what each update is (its title and KB stay after PCs install it), and pausing, pushing and rolling back one update.
        AddColumnIfMissing(connection, "update_first_seen", "title", "TEXT");
        AddColumnIfMissing(connection, "update_first_seen", "kb", "TEXT");
        AddColumnIfMissing(connection, "update_first_seen", "severity", "TEXT");
        AddColumnIfMissing(connection, "update_first_seen", "categories", "TEXT");
        AddColumnIfMissing(connection, "update_first_seen", "may_restart", "INTEGER");
        using var marks = connection.CreateCommand();
        marks.CommandText = """
            CREATE TABLE IF NOT EXISTS update_marks (
                kind  TEXT NOT NULL,
                key   TEXT NOT NULL,
                mark  TEXT NOT NULL,     -- paused, pushed or rolled_back
                at    TEXT NOT NULL,
                by    TEXT NOT NULL,
                PRIMARY KEY (kind, key, mark)
            ) WITHOUT ROWID;
            """;
        marks.ExecuteNonQuery();

        // How far each PC's clock is from the server's, in seconds (ahead is positive), at its last check-in.
        AddColumnIfMissing(connection, "devices", "clock_offset", "INTEGER");
        AddColumnIfMissing(connection, "app_catalog", "detect", "TEXT");   // what a Mac app is called in the Applications folder

        // Network discovery: devices seen on your networks, by network card (or address when the card isn't known).
        using var discovered = connection.CreateCommand();
        discovered.CommandText = """
            CREATE TABLE IF NOT EXISTS discovered_devices (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                mac         TEXT UNIQUE,
                ip          TEXT NOT NULL,
                hostname    TEXT,
                name        TEXT,
                vendor      TEXT,
                ports       TEXT NOT NULL DEFAULT '',
                unifi_name  TEXT,
                uplink      TEXT,
                network     TEXT,
                first_seen  TEXT NOT NULL,
                last_seen   TEXT NOT NULL,
                ignored     INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS discovered_devices_ip ON discovered_devices (ip);
            """;
        discovered.ExecuteNonQuery();
    }

    /// <summary>
    /// Version 0.13.140: app assignments (Required, Available, Uninstall, Excluded) to every PC, groups, smart groups or
    /// single PCs. The first time, self-service catalog apps become Available to every PC and package group
    /// assignments become Required for those groups, so every PC gets what it got before.
    /// </summary>
    private static void MigrateAppAssignments(Microsoft.Data.Sqlite.SqliteConnection connection)
    {
        using var check = connection.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'app_assignments'";
        var existed = Convert.ToInt64(check.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0;
        using var create = connection.CreateCommand();
        create.CommandText = """
            CREATE TABLE IF NOT EXISTS app_assignments (
                app_key  TEXT NOT NULL COLLATE NOCASE,
                kind     TEXT NOT NULL,
                target   TEXT NOT NULL COLLATE NOCASE,
                intent   TEXT NOT NULL,
                category TEXT,
                added_at TEXT NOT NULL,
                added_by TEXT NOT NULL,
                PRIMARY KEY (app_key, kind, target)
            );
            """;
        create.ExecuteNonQuery();
        if (existed) return;
        using var copy = connection.CreateCommand();
        copy.CommandText = """
            INSERT OR IGNORE INTO app_assignments (app_key, kind, target, intent, added_at, added_by)
                SELECT 'catalog/' || id, 'every', '', 'available', added_at, added_by FROM app_catalog WHERE self_service = 1;
            INSERT OR IGNORE INTO app_assignments (app_key, kind, target, intent, added_at, added_by)
                SELECT 'package/' || a.package_id, 'group', CAST(a.group_id AS TEXT), 'required', p.updated_at, p.added_by
                FROM package_assignments a JOIN software_packages p ON p.id = a.package_id;
            """;
        copy.ExecuteNonQuery();
    }

    /// <summary>Adds a column to an older database. True when it was added just now.</summary>
    private static bool AddColumnIfMissing(Microsoft.Data.Sqlite.SqliteConnection connection, string table, string column, string type)
    {
        using var check = connection.CreateCommand();
        check.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = $c";
        check.Parameters.AddWithValue("$c", column);
        if (Convert.ToInt64(check.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0) return false;
        using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {type}";
        alter.ExecuteNonQuery();
        return true;
    }

    /// <summary>
    /// Policies from before GPO links were "for" groups and PCs, in one priority order. Each is linked to every PC,
    /// in that order, and what it was for becomes its Applies to: every PC gets exactly what it got before.
    /// </summary>
    private static void LinkOlderPolicies(Microsoft.Data.Sqlite.SqliteConnection connection)
    {
        var rows = new List<(long Id, string Targets)>();
        using (var read = connection.CreateCommand())
        {
            read.CommandText = "SELECT id, targets FROM device_policies ORDER BY priority, id";
            using var r = read.ExecuteReader();
            while (r.Read()) rows.Add((r.GetInt64(0), r.GetString(1)));
        }
        using var tx = connection.BeginTransaction();
        var order = 0;
        foreach (var (id, json) in rows)
        {
            var targets = System.Text.Json.JsonSerializer.Deserialize(json, DevicePolicyJson.Default.ListPolicyTarget) ?? [];
            var everyone = targets.Any(t => t.Kind == PolicyTargetKinds.All && !t.Exclude);
            var kept = targets.Where(t => t.Kind != PolicyTargetKinds.All && (t.Exclude || !everyone)).ToList();
            if (targets.Any(t => !t.Exclude))
            {
                using var link = connection.CreateCommand();
                link.Transaction = tx;
                link.CommandText = "INSERT OR IGNORE INTO policy_links (policy_id, kind, target, enforced, enabled, link_order) VALUES ($p, 'root', '', 0, 1, $o)";
                link.Parameters.AddWithValue("$p", id);
                link.Parameters.AddWithValue("$o", ++order);
                link.ExecuteNonQuery();
            }
            using var update = connection.CreateCommand();
            update.Transaction = tx;
            update.CommandText = "UPDATE device_policies SET targets = $t WHERE id = $p";
            update.Parameters.AddWithValue("$t", System.Text.Json.JsonSerializer.Serialize(kept, DevicePolicyJson.Default.ListPolicyTarget));
            update.Parameters.AddWithValue("$p", id);
            update.ExecuteNonQuery();
        }
        tx.Commit();
    }
}
