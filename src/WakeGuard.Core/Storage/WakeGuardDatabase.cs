using Microsoft.Data.Sqlite;

namespace WakeGuard.Core.Storage;

/// <summary>
/// Manages the SQLite connection, WAL configuration, and versioned schema migrations.
/// </summary>
public sealed class WakeGuardDatabase
{
    public const int CurrentSchemaVersion = 3;

    private readonly string _connectionString;

    public WakeGuardDatabase(string? databasePath = null, bool disablePooling = false)
    {
        DatabasePath = string.IsNullOrWhiteSpace(databasePath)
            ? GetDefaultDatabasePath()
            : databasePath;

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = !disablePooling
        };
        _connectionString = builder.ToString();
    }

    public string DatabasePath { get; }

    public static string GetDefaultDatabasePath()
    {
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (!string.IsNullOrWhiteSpace(programData))
        {
            var programDataDir = Path.Combine(programData, "WakeGuard");
            if (StoragePathHelper.IsDirectoryWritable(programDataDir))
            {
                return Path.Combine(programDataDir, "wakeguard.db");
            }
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = Path.GetTempPath();
        }
        return Path.Combine(localAppData, "WakeGuard", "wakeguard.db");
    }

    public void Initialize()
    {
        var dir = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        ExecuteNonQuery(conn, "PRAGMA journal_mode=WAL;");
        ExecuteNonQuery(conn, "PRAGMA busy_timeout=5000;");
        ExecuteNonQuery(conn, "PRAGMA foreign_keys=ON;");

        var version = ReadUserVersion(conn);
        if (version < 1)
        {
            ApplyV1Schema(conn);
        }

        if (version < 2)
        {
            ApplyV2Migration(conn);
        }

        if (version < 3)
        {
            ApplyV3Migration(conn);
        }
    }

    public SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        ExecuteNonQuery(conn, "PRAGMA busy_timeout=5000;");
        ExecuteNonQuery(conn, "PRAGMA foreign_keys=ON;");
        // With WAL, NORMAL is as safe against a crash and flushes to disk only at checkpoints, not on every commit;
        // only a power cut can lose the last few writes
        ExecuteNonQuery(conn, "PRAGMA synchronous=NORMAL;");
        return conn;
    }

    private static int ReadUserVersion(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        var result = cmd.ExecuteScalar();
        return Convert.ToInt32(result);
    }

    private static void ApplyV1Schema(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS request_entities (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                caller_type TEXT NOT NULL,
                canonical_name TEXT NOT NULL,
                canonical_key TEXT NOT NULL UNIQUE,
                resolved_path TEXT,
                status TEXT NOT NULL,
                is_managed INTEGER NOT NULL DEFAULT 0,
                is_drifted INTEGER NOT NULL DEFAULT 0,
                desired_override_types TEXT NOT NULL DEFAULT '',
                last_observed_override_types TEXT NOT NULL DEFAULT '',
                observed_request_types TEXT NOT NULL DEFAULT '',
                last_reason TEXT,
                user_note TEXT,
                date_added_utc TEXT NOT NULL,
                first_seen_utc TEXT NOT NULL,
                last_seen_utc TEXT NOT NULL,
                last_violation_utc TEXT,
                total_violation_count INTEGER NOT NULL DEFAULT 0
            );

            CREATE INDEX IF NOT EXISTS ix_request_entities_ordering
                ON request_entities(last_violation_utc DESC, last_seen_utc DESC);

            CREATE TABLE IF NOT EXISTS request_entity_instances (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                entity_id INTEGER NOT NULL REFERENCES request_entities(id) ON DELETE CASCADE,
                raw_caller_name TEXT NOT NULL,
                hardware_instance_id TEXT NOT NULL DEFAULT '',
                resolved_path TEXT,
                is_override_active INTEGER NOT NULL DEFAULT 0,
                first_seen_utc TEXT NOT NULL,
                last_seen_utc TEXT NOT NULL,
                seen_count INTEGER NOT NULL DEFAULT 1,
                UNIQUE(entity_id, raw_caller_name, hardware_instance_id)
            );

            CREATE TABLE IF NOT EXISTS poll_snapshots (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                captured_utc TEXT NOT NULL,
                active_plan_guid TEXT NOT NULL,
                active_plan_name TEXT NOT NULL,
                display_timeout_sec INTEGER NOT NULL,
                sleep_timeout_sec INTEGER NOT NULL,
                effective_idle_sec INTEGER NOT NULL,
                display_state TEXT NOT NULL,
                active_request_count INTEGER NOT NULL,
                blocking_request_count INTEGER NOT NULL,
                active_entities_json TEXT NOT NULL,
                is_display_violating INTEGER NOT NULL,
                is_sleep_violating INTEGER NOT NULL,
                trigger_reason TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_poll_snapshots_captured
                ON poll_snapshots(captured_utc DESC);

            CREATE TABLE IF NOT EXISTS sleep_violations (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                violation_type TEXT NOT NULL,
                started_utc TEXT NOT NULL,
                ended_utc TEXT,
                duration_over_timeout_sec INTEGER NOT NULL DEFAULT 0,
                max_idle_sec INTEGER NOT NULL DEFAULT 0,
                active_plan_guid TEXT NOT NULL,
                active_plan_name TEXT NOT NULL,
                configured_timeout_sec INTEGER NOT NULL,
                end_reason TEXT
            );

            CREATE INDEX IF NOT EXISTS ix_sleep_violations_started
                ON sleep_violations(started_utc DESC);

            CREATE TABLE IF NOT EXISTS violation_culprits (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                violation_id INTEGER NOT NULL REFERENCES sleep_violations(id) ON DELETE CASCADE,
                entity_id INTEGER NOT NULL REFERENCES request_entities(id) ON DELETE CASCADE,
                request_types TEXT NOT NULL,
                reason TEXT,
                UNIQUE(violation_id, entity_id)
            );

            CREATE INDEX IF NOT EXISTS ix_violation_culprits_entity
                ON violation_culprits(entity_id, violation_id DESC);

            CREATE TABLE IF NOT EXISTS managed_settings (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                setting_key TEXT NOT NULL UNIQUE,
                category TEXT NOT NULL,
                scope_id TEXT NOT NULL,
                display_name TEXT NOT NULL,
                original_value TEXT NOT NULL,
                desired_value TEXT NOT NULL,
                last_observed_value TEXT,
                is_locked INTEGER NOT NULL DEFAULT 0,
                lock_reason TEXT,
                is_managed INTEGER NOT NULL DEFAULT 1,
                last_checked_utc TEXT,
                updated_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS change_log (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                timestamp_utc TEXT NOT NULL,
                action_type TEXT NOT NULL,
                entity_id INTEGER REFERENCES request_entities(id) ON DELETE SET NULL,
                setting_key TEXT,
                target_description TEXT NOT NULL,
                previous_value TEXT,
                new_value TEXT,
                command_executed TEXT,
                exit_code INTEGER,
                succeeded INTEGER NOT NULL,
                error_message TEXT,
                initiator TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_change_log_entity
                ON change_log(entity_id, id DESC);

            CREATE TABLE IF NOT EXISTS external_notes (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                note_key TEXT NOT NULL UNIQUE,
                title TEXT NOT NULL,
                content TEXT NOT NULL,
                is_seed INTEGER NOT NULL DEFAULT 0,
                updated_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS app_settings (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL,
                updated_utc TEXT NOT NULL
            );

            PRAGMA user_version = 1;
            """;
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    private static void ApplyV2Migration(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();
        if (!ColumnExists(conn, tx, "violation_culprits", "audio_sessions_summary"))
        {
            using var alterCmd = conn.CreateCommand();
            alterCmd.Transaction = tx;
            alterCmd.CommandText = "ALTER TABLE violation_culprits ADD COLUMN audio_sessions_summary TEXT;";
            alterCmd.ExecuteNonQuery();
        }

        using var verCmd = conn.CreateCommand();
        verCmd.Transaction = tx;
        verCmd.CommandText = "PRAGMA user_version = 2;";
        verCmd.ExecuteNonQuery();
        tx.Commit();
    }

    /// <summary>v3: one row per minute of the heuristic's score and thresholds, for the dashboard chart.</summary>
    private static void ApplyV3Migration(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS heuristic_history (
                minute_utc INTEGER PRIMARY KEY,
                score REAL NOT NULL,
                hold_threshold REAL NOT NULL,
                release_threshold REAL NOT NULL,
                phase INTEGER NOT NULL,
                is_holding INTEGER NOT NULL,
                label TEXT
            );

            PRAGMA user_version = 3;
            """;
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    private static bool ColumnExists(SqliteConnection conn, SqliteTransaction tx, string tableName, string columnName)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"PRAGMA table_info({tableName});";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static void ExecuteNonQuery(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
