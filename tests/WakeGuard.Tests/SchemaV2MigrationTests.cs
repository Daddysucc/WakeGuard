using Microsoft.Data.Sqlite;
using WakeGuard.Core.Models;
using WakeGuard.Core.Storage;

namespace WakeGuard.Tests;

public sealed class SchemaV2MigrationTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"wakeguard_v1_mig_{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        try { if (File.Exists(_dbPath)) File.Delete(_dbPath); } catch { }
        try { if (File.Exists(_dbPath + "-wal")) File.Delete(_dbPath + "-wal"); } catch { }
        try { if (File.Exists(_dbPath + "-shm")) File.Delete(_dbPath + "-shm"); } catch { }
    }

    [Fact]
    public void Migrates_V1_Database_To_V2_Preserving_Data_And_Adding_AudioSummary_Column()
    {
        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();

        // Create authentic v1 schema WITHOUT audio_sessions_summary
        using (var conn = new SqliteConnection(connStr))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE request_entities (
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
                CREATE TABLE request_entity_instances (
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
                CREATE TABLE poll_snapshots (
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
                CREATE TABLE sleep_violations (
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
                CREATE TABLE violation_culprits (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    violation_id INTEGER NOT NULL REFERENCES sleep_violations(id) ON DELETE CASCADE,
                    entity_id INTEGER NOT NULL REFERENCES request_entities(id) ON DELETE CASCADE,
                    request_types TEXT NOT NULL,
                    reason TEXT,
                    UNIQUE(violation_id, entity_id)
                );
                CREATE TABLE managed_settings (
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
                CREATE TABLE change_log (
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
                CREATE TABLE external_notes (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    note_key TEXT NOT NULL UNIQUE,
                    title TEXT NOT NULL,
                    content TEXT NOT NULL,
                    is_seed INTEGER NOT NULL DEFAULT 0,
                    updated_utc TEXT NOT NULL
                );
                CREATE TABLE app_settings (
                    key TEXT PRIMARY KEY,
                    value TEXT NOT NULL,
                    updated_utc TEXT NOT NULL
                );
                INSERT INTO request_entities (caller_type, canonical_name, canonical_key, status, date_added_utc, first_seen_utc, last_seen_utc)
                VALUES ('Driver', 'NVIDIA High Definition Audio', 'DRIVER:nvidia high definition audio', 'Blocked', '2026-12-05T12:00:00.0000000Z', '2026-12-05T12:00:00.0000000Z', '2026-12-05T12:00:00.0000000Z');
                INSERT INTO sleep_violations (violation_type, started_utc, active_plan_guid, active_plan_name, configured_timeout_sec)
                VALUES ('SleepBlocked', '2026-12-05T13:00:00.0000000Z', '381b4222-f694-41f0-9685-ff5bb260df2e', 'Balanced', 1800);
                INSERT INTO violation_culprits (violation_id, entity_id, request_types, reason)
                VALUES (1, 1, 'SYSTEM', 'An audio stream is currently in use.');
                PRAGMA user_version = 1;
                """;
            cmd.ExecuteNonQuery();
        }

        // Initialize via WakeGuardDatabase -> should upgrade v1 -> v2 cleanly
        var db = new WakeGuardDatabase(_dbPath, disablePooling: true);
        db.Initialize();
        var store = new WakeGuardStore(db);

        using (var conn = db.OpenConnection())
        {
            using var vCmd = conn.CreateCommand();
            vCmd.CommandText = "PRAGMA user_version;";
            Assert.Equal((long)WakeGuardDatabase.CurrentSchemaVersion, Convert.ToInt64(vCmd.ExecuteScalar()));
        }

        var existingViolations = store.GetViolationsForEntity(1);
        var existing = Assert.Single(existingViolations);
        Assert.Null(existing.Culprits[0].AudioSessionsSummary);

        // New v2 insert with audio_sessions_summary works
        var v2Id = store.CreateViolation(new SleepViolation
        {
            ViolationType = ViolationType.SleepBlocked,
            StartedUtc = new DateTimeOffset(2026, 12, 7, 19, 0, 0, TimeSpan.Zero),
            ActivePlanGuid = Guid.Parse("381b4222-f694-41f0-9685-ff5bb260df2e"),
            ActivePlanName = "Balanced",
            ConfiguredTimeoutSec = 1800
        });
        store.UpsertViolationCulprit(v2Id, 1, PowerRequestTypeFlags.System, "Audio", "Active audio apps: HueSync.exe (playing)");

        var after = store.GetViolationsForEntity(1);
        Assert.Equal(2, after.Count);
        Assert.Equal("Active audio apps: HueSync.exe (playing)", after[0].Culprits[0].AudioSessionsSummary);
    }
}
