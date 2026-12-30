using System.Globalization;
using Microsoft.Data.Sqlite;
using WakeGuard.Core.Models;

namespace WakeGuard.Core.Storage;

/// <summary>
/// Parameterized SQLite repository for all WakeGuard tables.
/// </summary>
public sealed class WakeGuardStore
{
    private readonly WakeGuardDatabase _db;

    public WakeGuardStore(WakeGuardDatabase db)
    {
        _db = db;
    }

    public static string ToIsoUtc(DateTimeOffset dto) =>
        dto.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);

    public static DateTimeOffset FromIsoUtc(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    public static DateTimeOffset? FromNullableIsoUtc(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : FromIsoUtc(reader.GetString(ordinal));

    public IReadOnlyList<RequestEntity> GetEntitiesOrdered(bool includeInstances = true)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, caller_type, canonical_name, canonical_key, resolved_path, status,
                   is_managed, is_drifted, desired_override_types, last_observed_override_types,
                   observed_request_types, last_reason, user_note, date_added_utc,
                   first_seen_utc, last_seen_utc, last_violation_utc, total_violation_count
            FROM request_entities
            ORDER BY COALESCE(last_violation_utc, '') DESC, last_seen_utc DESC, id DESC;
            """;

        var entities = new List<RequestEntity>();
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                entities.Add(ReadEntity(reader));
            }
        }

        if (includeInstances && entities.Count > 0)
        {
            var byId = entities.ToDictionary(e => e.Id);
            using var instCmd = conn.CreateCommand();
            instCmd.CommandText = """
                SELECT id, entity_id, raw_caller_name, hardware_instance_id, resolved_path,
                       is_override_active, first_seen_utc, last_seen_utc, seen_count
                FROM request_entity_instances
                ORDER BY last_seen_utc DESC, id ASC;
                """;
            using var instReader = instCmd.ExecuteReader();
            while (instReader.Read())
            {
                var inst = ReadEntityInstance(instReader);
                if (byId.TryGetValue(inst.EntityId, out var parent))
                {
                    parent.Instances.Add(inst);
                }
            }
        }

        return entities;
    }

    public RequestEntity? GetEntityById(long entityId, bool includeInstances = true)
    {
        using var conn = _db.OpenConnection();
        return GetEntityInternal(conn, null, "id = @id", ("@id", entityId), includeInstances);
    }

    public RequestEntity? GetEntityByCanonicalKey(string canonicalKey, bool includeInstances = true)
    {
        using var conn = _db.OpenConnection();
        return GetEntityInternal(conn, null, "canonical_key = @key", ("@key", canonicalKey), includeInstances);
    }

    public RequestEntity UpsertEntity(RequestEntity entity)
    {
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();

        var existing = GetEntityInternal(conn, tx, "canonical_key = @key", ("@key", entity.CanonicalKey), includeInstances: false);
        if (existing is null)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO request_entities (
                    caller_type, canonical_name, canonical_key, resolved_path, status,
                    is_managed, is_drifted, desired_override_types, last_observed_override_types,
                    observed_request_types, last_reason, user_note, date_added_utc,
                    first_seen_utc, last_seen_utc, last_violation_utc, total_violation_count
                ) VALUES (
                    @caller_type, @canonical_name, @canonical_key, @resolved_path, @status,
                    @is_managed, @is_drifted, @desired, @last_observed,
                    @observed_req, @last_reason, @user_note, @date_added,
                    @first_seen, @last_seen, @last_violation, @total_violations
                );
                SELECT last_insert_rowid();
                """;
            BindEntityParams(cmd, entity);
            entity.Id = Convert.ToInt64(cmd.ExecuteScalar());
        }
        else
        {
            entity.Id = existing.Id;
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE request_entities SET
                    caller_type = @caller_type,
                    canonical_name = @canonical_name,
                    resolved_path = @resolved_path,
                    status = @status,
                    is_managed = @is_managed,
                    is_drifted = @is_drifted,
                    desired_override_types = @desired,
                    last_observed_override_types = @last_observed,
                    observed_request_types = @observed_req,
                    last_reason = @last_reason,
                    user_note = @user_note,
                    date_added_utc = @date_added,
                    first_seen_utc = @first_seen,
                    last_seen_utc = @last_seen,
                    last_violation_utc = @last_violation,
                    total_violation_count = @total_violations
                WHERE id = @id;
                """;
            cmd.Parameters.AddWithValue("@id", entity.Id);
            BindEntityParams(cmd, entity);
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
        return GetEntityById(entity.Id)!;
    }

    public RequestEntityInstance UpsertEntityInstance(
        long entityId,
        string rawCallerName,
        string? hardwareInstanceId,
        string? resolvedPath,
        bool? isOverrideActive,
        DateTimeOffset observedUtc,
        bool incrementSeenCount = true)
    {
        var hwId = hardwareInstanceId ?? string.Empty;
        var ts = ToIsoUtc(observedUtc);

        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();

        using var selectCmd = conn.CreateCommand();
        selectCmd.Transaction = tx;
        selectCmd.CommandText = """
            SELECT id, seen_count, is_override_active, resolved_path
            FROM request_entity_instances
            WHERE entity_id = @eid AND raw_caller_name = @raw AND hardware_instance_id = @hw;
            """;
        selectCmd.Parameters.AddWithValue("@eid", entityId);
        selectCmd.Parameters.AddWithValue("@raw", rawCallerName);
        selectCmd.Parameters.AddWithValue("@hw", hwId);

        long? existingId = null;
        var seenCount = 0;
        var currentOverrideActive = false;
        string? currentPath = null;

        using (var reader = selectCmd.ExecuteReader())
        {
            if (reader.Read())
            {
                existingId = reader.GetInt64(0);
                seenCount = reader.GetInt32(1);
                currentOverrideActive = reader.GetInt32(2) != 0;
                currentPath = reader.IsDBNull(3) ? null : reader.GetString(3);
            }
        }

        if (existingId is null)
        {
            using var insertCmd = conn.CreateCommand();
            insertCmd.Transaction = tx;
            insertCmd.CommandText = """
                INSERT INTO request_entity_instances (
                    entity_id, raw_caller_name, hardware_instance_id, resolved_path,
                    is_override_active, first_seen_utc, last_seen_utc, seen_count
                ) VALUES (
                    @eid, @raw, @hw, @path, @active, @ts, @ts, @cnt
                );
                SELECT last_insert_rowid();
                """;
            insertCmd.Parameters.AddWithValue("@eid", entityId);
            insertCmd.Parameters.AddWithValue("@raw", rawCallerName);
            insertCmd.Parameters.AddWithValue("@hw", hwId);
            insertCmd.Parameters.AddWithValue("@path", (object?)resolvedPath ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@active", (isOverrideActive ?? false) ? 1 : 0);
            insertCmd.Parameters.AddWithValue("@ts", ts);
            insertCmd.Parameters.AddWithValue("@cnt", incrementSeenCount ? 1 : 0);
            existingId = Convert.ToInt64(insertCmd.ExecuteScalar());
        }
        else
        {
            var nextCount = incrementSeenCount ? seenCount + 1 : seenCount;
            var nextActive = isOverrideActive ?? currentOverrideActive;
            var nextPath = resolvedPath ?? currentPath;

            using var updateCmd = conn.CreateCommand();
            updateCmd.Transaction = tx;
            updateCmd.CommandText = """
                UPDATE request_entity_instances SET
                    resolved_path = @path,
                    is_override_active = @active,
                    last_seen_utc = @ts,
                    seen_count = @cnt
                WHERE id = @id;
                """;
            updateCmd.Parameters.AddWithValue("@id", existingId.Value);
            updateCmd.Parameters.AddWithValue("@path", (object?)nextPath ?? DBNull.Value);
            updateCmd.Parameters.AddWithValue("@active", nextActive ? 1 : 0);
            updateCmd.Parameters.AddWithValue("@ts", ts);
            updateCmd.Parameters.AddWithValue("@cnt", nextCount);
            updateCmd.ExecuteNonQuery();
        }

        using var fetchCmd = conn.CreateCommand();
        fetchCmd.Transaction = tx;
        fetchCmd.CommandText = """
            SELECT id, entity_id, raw_caller_name, hardware_instance_id, resolved_path,
                   is_override_active, first_seen_utc, last_seen_utc, seen_count
            FROM request_entity_instances WHERE id = @id;
            """;
        fetchCmd.Parameters.AddWithValue("@id", existingId.Value);
        using var r = fetchCmd.ExecuteReader();
        r.Read();
        var instance = ReadEntityInstance(r);
        tx.Commit();
        return instance;
    }

    public void SetInstanceOverrideActive(long instanceId, bool isOverrideActive)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE request_entity_instances SET is_override_active = @active WHERE id = @id;";
        cmd.Parameters.AddWithValue("@active", isOverrideActive ? 1 : 0);
        cmd.Parameters.AddWithValue("@id", instanceId);
        cmd.ExecuteNonQuery();
    }

    public void ClearAllInstanceOverridesForEntity(long entityId)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE request_entity_instances SET is_override_active = 0 WHERE entity_id = @eid;";
        cmd.Parameters.AddWithValue("@eid", entityId);
        cmd.ExecuteNonQuery();
    }

    public void UpdateEntityNote(long entityId, string? userNote, DateTimeOffset nowUtc)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE request_entities SET user_note = @note, last_seen_utc = @ts WHERE id = @id;";
        cmd.Parameters.AddWithValue("@note", string.IsNullOrWhiteSpace(userNote) ? DBNull.Value : userNote.Trim());
        cmd.Parameters.AddWithValue("@ts", ToIsoUtc(nowUtc));
        cmd.Parameters.AddWithValue("@id", entityId);
        cmd.ExecuteNonQuery();
    }

    public bool DeleteEntity(long entityId)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM request_entities WHERE id = @id;";
        cmd.Parameters.AddWithValue("@id", entityId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public long CreateViolation(SleepViolation violation)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO sleep_violations (
                violation_type, started_utc, ended_utc, duration_over_timeout_sec,
                max_idle_sec, active_plan_guid, active_plan_name, configured_timeout_sec, end_reason
            ) VALUES (
                @type, @started, @ended, @dur, @max_idle, @guid, @plan, @timeout, @end_reason
            );
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("@type", violation.ViolationType.ToString());
        cmd.Parameters.AddWithValue("@started", ToIsoUtc(violation.StartedUtc));
        cmd.Parameters.AddWithValue("@ended", violation.EndedUtc is { } ended ? ToIsoUtc(ended) : DBNull.Value);
        cmd.Parameters.AddWithValue("@dur", violation.DurationOverTimeoutSec);
        cmd.Parameters.AddWithValue("@max_idle", violation.MaxIdleSec);
        cmd.Parameters.AddWithValue("@guid", violation.ActivePlanGuid.ToString());
        cmd.Parameters.AddWithValue("@plan", violation.ActivePlanName);
        cmd.Parameters.AddWithValue("@timeout", (long)violation.ConfiguredTimeoutSec);
        cmd.Parameters.AddWithValue("@end_reason", violation.EndReason?.ToString() ?? (object)DBNull.Value);

        violation.Id = Convert.ToInt64(cmd.ExecuteScalar());
        return violation.Id;
    }

    public void UpdateViolationProgress(long violationId, int durationOverTimeoutSec, int maxIdleSec)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE sleep_violations
            SET duration_over_timeout_sec = MAX(duration_over_timeout_sec, @dur),
                max_idle_sec = MAX(max_idle_sec, @max_idle)
            WHERE id = @id;
            """;
        cmd.Parameters.AddWithValue("@id", violationId);
        cmd.Parameters.AddWithValue("@dur", durationOverTimeoutSec);
        cmd.Parameters.AddWithValue("@max_idle", maxIdleSec);
        cmd.ExecuteNonQuery();
    }

    public void CloseViolation(long violationId, DateTimeOffset endedUtc, ViolationEndReason reason)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE sleep_violations
            SET ended_utc = @ended, end_reason = @reason
            WHERE id = @id AND ended_utc IS NULL;
            """;
        cmd.Parameters.AddWithValue("@id", violationId);
        cmd.Parameters.AddWithValue("@ended", ToIsoUtc(endedUtc));
        cmd.Parameters.AddWithValue("@reason", reason.ToString());
        cmd.ExecuteNonQuery();
    }

    public int CloseAllOpenViolations(DateTimeOffset endedUtc, ViolationEndReason reason)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE sleep_violations
            SET ended_utc = CASE WHEN started_utc > @ended THEN started_utc ELSE @ended END,
                end_reason = @reason
            WHERE ended_utc IS NULL;
            """;
        cmd.Parameters.AddWithValue("@ended", ToIsoUtc(endedUtc));
        cmd.Parameters.AddWithValue("@reason", reason.ToString());
        return cmd.ExecuteNonQuery();
    }

    public void UpdateEntityLastSeen(long entityId, DateTimeOffset lastSeenUtc)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE request_entities
            SET last_seen_utc = @ts
            WHERE id = @id AND last_seen_utc < @ts;
            """;
        cmd.Parameters.AddWithValue("@id", entityId);
        cmd.Parameters.AddWithValue("@ts", ToIsoUtc(lastSeenUtc));
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<SleepViolation> GetOpenViolations()
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, violation_type, started_utc, ended_utc, duration_over_timeout_sec,
                   max_idle_sec, active_plan_guid, active_plan_name, configured_timeout_sec, end_reason
            FROM sleep_violations
            WHERE ended_utc IS NULL
            ORDER BY started_utc DESC;
            """;

        var list = new List<SleepViolation>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(ReadViolation(reader));
        }

        return list;
    }

    /// <summary>
    /// Links a culprit entity to a violation. Returns true if this is a newly added culprit
    /// for this violation episode (so callers can increment <c>total_violation_count</c> once per episode).
    /// </summary>
    public bool UpsertViolationCulprit(
        long violationId,
        long entityId,
        PowerRequestTypeFlags requestTypes,
        string? reason,
        string? audioSessionsSummary = null)
    {
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();

        using var checkCmd = conn.CreateCommand();
        checkCmd.Transaction = tx;
        checkCmd.CommandText = "SELECT id, request_types FROM violation_culprits WHERE violation_id = @vid AND entity_id = @eid;";
        checkCmd.Parameters.AddWithValue("@vid", violationId);
        checkCmd.Parameters.AddWithValue("@eid", entityId);

        long? existingId = null;
        var existingFlags = PowerRequestTypeFlags.None;
        using (var reader = checkCmd.ExecuteReader())
        {
            if (reader.Read())
            {
                existingId = reader.GetInt64(0);
                existingFlags = PowerRequestTypeHelper.ParseFlags(reader.GetString(1));
            }
        }

        if (existingId is null)
        {
            using var insertCmd = conn.CreateCommand();
            insertCmd.Transaction = tx;
            insertCmd.CommandText = """
                INSERT INTO violation_culprits (violation_id, entity_id, request_types, reason, audio_sessions_summary)
                VALUES (@vid, @eid, @types, @reason, @audio);
                """;
            insertCmd.Parameters.AddWithValue("@vid", violationId);
            insertCmd.Parameters.AddWithValue("@eid", entityId);
            insertCmd.Parameters.AddWithValue("@types", PowerRequestTypeHelper.FormatFlags(requestTypes));
            insertCmd.Parameters.AddWithValue("@reason", (object?)reason ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@audio", (object?)audioSessionsSummary ?? DBNull.Value);
            insertCmd.ExecuteNonQuery();
            tx.Commit();
            return true;
        }

        var merged = existingFlags | requestTypes;
        using var updateCmd = conn.CreateCommand();
        updateCmd.Transaction = tx;
        updateCmd.CommandText = """
            UPDATE violation_culprits
            SET request_types = @types,
                reason = COALESCE(@reason, reason),
                audio_sessions_summary = COALESCE(@audio, audio_sessions_summary)
            WHERE id = @id;
            """;
        updateCmd.Parameters.AddWithValue("@id", existingId.Value);
        updateCmd.Parameters.AddWithValue("@types", PowerRequestTypeHelper.FormatFlags(merged));
        updateCmd.Parameters.AddWithValue("@reason", (object?)reason ?? DBNull.Value);
        updateCmd.Parameters.AddWithValue("@audio", (object?)audioSessionsSummary ?? DBNull.Value);
        updateCmd.ExecuteNonQuery();
        tx.Commit();
        return false;
    }

    public IReadOnlyList<SleepViolation> GetViolationsForEntity(long entityId)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT v.id, v.violation_type, v.started_utc, v.ended_utc, v.duration_over_timeout_sec,
                   v.max_idle_sec, v.active_plan_guid, v.active_plan_name, v.configured_timeout_sec, v.end_reason,
                   vc.id, vc.entity_id, vc.request_types, vc.reason, vc.audio_sessions_summary, e.canonical_name, e.caller_type
            FROM sleep_violations v
            INNER JOIN violation_culprits vc ON vc.violation_id = v.id
            INNER JOIN request_entities e ON e.id = vc.entity_id
            WHERE vc.entity_id = @eid
            ORDER BY v.started_utc DESC, v.id DESC;
            """;
        cmd.Parameters.AddWithValue("@eid", entityId);

        var list = new List<SleepViolation>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var violation = ReadViolation(reader);
            violation.Culprits.Add(new ViolationCulprit
            {
                Id = reader.GetInt64(10),
                ViolationId = violation.Id,
                EntityId = reader.GetInt64(11),
                RequestTypes = PowerRequestTypeHelper.ParseFlags(reader.GetString(12)),
                Reason = reader.IsDBNull(13) ? null : reader.GetString(13),
                AudioSessionsSummary = reader.IsDBNull(14) ? null : reader.GetString(14),
                CanonicalName = reader.GetString(15),
                CallerType = ParseEnumOrDefault(reader.GetString(16), CallerType.Process)
            });
            list.Add(violation);
        }

        return list;
    }

    public IReadOnlyList<SleepViolation> GetAllViolations(int limit = 200)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, violation_type, started_utc, ended_utc, duration_over_timeout_sec,
                   max_idle_sec, active_plan_guid, active_plan_name, configured_timeout_sec, end_reason
            FROM sleep_violations
            ORDER BY started_utc DESC, id DESC
            LIMIT @limit;
            """;
        cmd.Parameters.AddWithValue("@limit", limit);

        var violations = new List<SleepViolation>();
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                violations.Add(ReadViolation(reader));
            }
        }

        if (violations.Count == 0)
        {
            return violations;
        }

        var map = violations.ToDictionary(v => v.Id);
        using var cCmd = conn.CreateCommand();
        cCmd.CommandText = """
            SELECT vc.id, vc.violation_id, vc.entity_id, vc.request_types, vc.reason, vc.audio_sessions_summary, e.canonical_name, e.caller_type
            FROM violation_culprits vc
            INNER JOIN request_entities e ON e.id = vc.entity_id
            WHERE vc.violation_id IN (SELECT id FROM sleep_violations ORDER BY started_utc DESC, id DESC LIMIT @limit);
            """;
        cCmd.Parameters.AddWithValue("@limit", limit);

        using var cReader = cCmd.ExecuteReader();
        while (cReader.Read())
        {
            var vid = cReader.GetInt64(1);
            if (map.TryGetValue(vid, out var v))
            {
                v.Culprits.Add(new ViolationCulprit
                {
                    Id = cReader.GetInt64(0),
                    ViolationId = vid,
                    EntityId = cReader.GetInt64(2),
                    RequestTypes = PowerRequestTypeHelper.ParseFlags(cReader.GetString(3)),
                    Reason = cReader.IsDBNull(4) ? null : cReader.GetString(4),
                    AudioSessionsSummary = cReader.IsDBNull(5) ? null : cReader.GetString(5),
                    CanonicalName = cReader.GetString(6),
                    CallerType = ParseEnumOrDefault(cReader.GetString(7), CallerType.Process)
                });
            }
        }

        return violations;
    }

    public IReadOnlyList<SleepViolation> GetViolationsInRange(DateTimeOffset startUtc, DateTimeOffset endUtc)
    {
        var startIso = ToIsoUtc(startUtc);
        var endIso = ToIsoUtc(endUtc);

        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, violation_type, started_utc, ended_utc, duration_over_timeout_sec,
                   max_idle_sec, active_plan_guid, active_plan_name, configured_timeout_sec, end_reason
            FROM sleep_violations
            WHERE started_utc < @end AND (ended_utc IS NULL OR ended_utc >= @start)
            ORDER BY started_utc ASC, id ASC;
            """;
        cmd.Parameters.AddWithValue("@start", startIso);
        cmd.Parameters.AddWithValue("@end", endIso);

        var violations = new List<SleepViolation>();
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                violations.Add(ReadViolation(reader));
            }
        }

        if (violations.Count == 0)
        {
            return violations;
        }

        var map = violations.ToDictionary(v => v.Id);
        using var cCmd = conn.CreateCommand();
        cCmd.CommandText = """
            SELECT vc.id, vc.violation_id, vc.entity_id, vc.request_types, vc.reason, vc.audio_sessions_summary, e.canonical_name, e.caller_type
            FROM violation_culprits vc
            INNER JOIN request_entities e ON e.id = vc.entity_id
            INNER JOIN sleep_violations v ON v.id = vc.violation_id
            WHERE v.started_utc < @end AND (v.ended_utc IS NULL OR v.ended_utc >= @start);
            """;
        cCmd.Parameters.AddWithValue("@start", startIso);
        cCmd.Parameters.AddWithValue("@end", endIso);

        using var cReader = cCmd.ExecuteReader();
        while (cReader.Read())
        {
            var vid = cReader.GetInt64(1);
            if (map.TryGetValue(vid, out var v))
            {
                v.Culprits.Add(new ViolationCulprit
                {
                    Id = cReader.GetInt64(0),
                    ViolationId = vid,
                    EntityId = cReader.GetInt64(2),
                    RequestTypes = PowerRequestTypeHelper.ParseFlags(cReader.GetString(3)),
                    Reason = cReader.IsDBNull(4) ? null : cReader.GetString(4),
                    AudioSessionsSummary = cReader.IsDBNull(5) ? null : cReader.GetString(5),
                    CanonicalName = cReader.GetString(6),
                    CallerType = ParseEnumOrDefault(cReader.GetString(7), CallerType.Process)
                });
            }
        }

        return violations;
    }

    public long InsertPollSnapshot(PollSnapshot snapshot)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO poll_snapshots (
                captured_utc, active_plan_guid, active_plan_name, display_timeout_sec,
                sleep_timeout_sec, effective_idle_sec, display_state, active_request_count,
                blocking_request_count, active_entities_json, is_display_violating,
                is_sleep_violating, trigger_reason
            ) VALUES (
                @captured, @guid, @plan, @d_timeout, @s_timeout, @idle, @d_state,
                @req_cnt, @blk_cnt, @json, @d_viol, @s_viol, @trigger
            );
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("@captured", ToIsoUtc(snapshot.CapturedUtc));
        cmd.Parameters.AddWithValue("@guid", snapshot.ActivePlanGuid.ToString());
        cmd.Parameters.AddWithValue("@plan", snapshot.ActivePlanName);
        cmd.Parameters.AddWithValue("@d_timeout", (long)snapshot.DisplayTimeoutSec);
        cmd.Parameters.AddWithValue("@s_timeout", (long)snapshot.SleepTimeoutSec);
        cmd.Parameters.AddWithValue("@idle", snapshot.EffectiveIdleSec);
        cmd.Parameters.AddWithValue("@d_state", snapshot.DisplayState.ToString());
        cmd.Parameters.AddWithValue("@req_cnt", snapshot.ActiveRequestCount);
        cmd.Parameters.AddWithValue("@blk_cnt", snapshot.BlockingRequestCount);
        cmd.Parameters.AddWithValue("@json", snapshot.ActiveEntitiesJson);
        cmd.Parameters.AddWithValue("@d_viol", snapshot.IsDisplayViolating ? 1 : 0);
        cmd.Parameters.AddWithValue("@s_viol", snapshot.IsSleepViolating ? 1 : 0);
        cmd.Parameters.AddWithValue("@trigger", snapshot.TriggerReason);

        snapshot.Id = Convert.ToInt64(cmd.ExecuteScalar());
        return snapshot.Id;
    }

    public IReadOnlyList<PollSnapshot> GetPollSnapshots(int limit = 500)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, captured_utc, active_plan_guid, active_plan_name, display_timeout_sec,
                   sleep_timeout_sec, effective_idle_sec, display_state, active_request_count,
                   blocking_request_count, active_entities_json, is_display_violating,
                   is_sleep_violating, trigger_reason
            FROM poll_snapshots
            ORDER BY captured_utc DESC, id DESC
            LIMIT @limit;
            """;
        cmd.Parameters.AddWithValue("@limit", limit);

        var list = new List<PollSnapshot>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new PollSnapshot
            {
                Id = reader.GetInt64(0),
                CapturedUtc = FromIsoUtc(reader.GetString(1)),
                ActivePlanGuid = Guid.Parse(reader.GetString(2)),
                ActivePlanName = reader.GetString(3),
                DisplayTimeoutSec = (uint)reader.GetInt64(4),
                SleepTimeoutSec = (uint)reader.GetInt64(5),
                EffectiveIdleSec = reader.GetInt32(6),
                DisplayState = ParseEnumOrDefault(reader.GetString(7), DisplayState.On),
                ActiveRequestCount = reader.GetInt32(8),
                BlockingRequestCount = reader.GetInt32(9),
                ActiveEntitiesJson = reader.GetString(10),
                IsDisplayViolating = reader.GetInt32(11) != 0,
                IsSleepViolating = reader.GetInt32(12) != 0,
                TriggerReason = reader.GetString(13)
            });
        }

        return list;
    }

    public IReadOnlyList<PollSnapshot> GetPollSnapshotsInRange(DateTimeOffset startUtc, DateTimeOffset endUtc)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, captured_utc, active_plan_guid, active_plan_name, display_timeout_sec,
                   sleep_timeout_sec, effective_idle_sec, display_state, active_request_count,
                   blocking_request_count, active_entities_json, is_display_violating,
                   is_sleep_violating, trigger_reason
            FROM poll_snapshots
            WHERE captured_utc >= @start AND captured_utc < @end
            ORDER BY captured_utc ASC, id ASC;
            """;
        cmd.Parameters.AddWithValue("@start", ToIsoUtc(startUtc));
        cmd.Parameters.AddWithValue("@end", ToIsoUtc(endUtc));

        var list = new List<PollSnapshot>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new PollSnapshot
            {
                Id = reader.GetInt64(0),
                CapturedUtc = FromIsoUtc(reader.GetString(1)),
                ActivePlanGuid = Guid.Parse(reader.GetString(2)),
                ActivePlanName = reader.GetString(3),
                DisplayTimeoutSec = (uint)reader.GetInt64(4),
                SleepTimeoutSec = (uint)reader.GetInt64(5),
                EffectiveIdleSec = reader.GetInt32(6),
                DisplayState = ParseEnumOrDefault(reader.GetString(7), DisplayState.On),
                ActiveRequestCount = reader.GetInt32(8),
                BlockingRequestCount = reader.GetInt32(9),
                ActiveEntitiesJson = reader.GetString(10),
                IsDisplayViolating = reader.GetInt32(11) != 0,
                IsSleepViolating = reader.GetInt32(12) != 0,
                TriggerReason = reader.GetString(13)
            });
        }

        return list;
    }

    public PollSnapshot? GetLatestPollSnapshotBefore(DateTimeOffset beforeUtc)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, captured_utc, active_plan_guid, active_plan_name, display_timeout_sec,
                   sleep_timeout_sec, effective_idle_sec, display_state, active_request_count,
                   blocking_request_count, active_entities_json, is_display_violating,
                   is_sleep_violating, trigger_reason
            FROM poll_snapshots
            WHERE captured_utc <= @before
            ORDER BY captured_utc DESC, id DESC
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@before", ToIsoUtc(beforeUtc));

        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        return new PollSnapshot
        {
            Id = reader.GetInt64(0),
            CapturedUtc = FromIsoUtc(reader.GetString(1)),
            ActivePlanGuid = Guid.Parse(reader.GetString(2)),
            ActivePlanName = reader.GetString(3),
            DisplayTimeoutSec = (uint)reader.GetInt64(4),
            SleepTimeoutSec = (uint)reader.GetInt64(5),
            EffectiveIdleSec = reader.GetInt32(6),
            DisplayState = ParseEnumOrDefault(reader.GetString(7), DisplayState.On),
            ActiveRequestCount = reader.GetInt32(8),
            BlockingRequestCount = reader.GetInt32(9),
            ActiveEntitiesJson = reader.GetString(10),
            IsDisplayViolating = reader.GetInt32(11) != 0,
            IsSleepViolating = reader.GetInt32(12) != 0,
            TriggerReason = reader.GetString(13)
        };
    }

    public int PrunePollSnapshotsOlderThan(DateTimeOffset cutoffUtc)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM poll_snapshots WHERE captured_utc < @cutoff;";
        cmd.Parameters.AddWithValue("@cutoff", ToIsoUtc(cutoffUtc));
        return cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Records one heuristic sample into its minute, keeping the minute's highest score (and that sample's
    /// label and phase) so short bursts of work still show on a per-minute chart.
    /// </summary>
    public void RecordHeuristicSample(HeuristicHistoryPoint sample)
    {
        var minute = sample.MinuteUtc.ToUnixTimeSeconds() / 60;
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO heuristic_history (minute_utc, score, hold_threshold, release_threshold, phase, is_holding, label)
            VALUES (@m, @score, @hold, @release, @phase, @holding, @label)
            ON CONFLICT(minute_utc) DO UPDATE SET
                hold_threshold = excluded.hold_threshold,
                release_threshold = excluded.release_threshold,
                is_holding = MAX(is_holding, excluded.is_holding),
                phase = CASE WHEN excluded.score >= score THEN excluded.phase ELSE phase END,
                label = CASE WHEN excluded.score >= score THEN excluded.label ELSE label END,
                score = MAX(score, excluded.score);
            """;
        cmd.Parameters.AddWithValue("@m", minute);
        cmd.Parameters.AddWithValue("@score", sample.Score);
        cmd.Parameters.AddWithValue("@hold", sample.HoldThreshold);
        cmd.Parameters.AddWithValue("@release", sample.ReleaseThreshold);
        cmd.Parameters.AddWithValue("@phase", (int)sample.Phase);
        cmd.Parameters.AddWithValue("@holding", sample.IsHolding ? 1 : 0);
        cmd.Parameters.AddWithValue("@label", (object?)sample.Label ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<HeuristicHistoryPoint> GetHeuristicHistory(DateTimeOffset fromUtc, DateTimeOffset toUtc)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT minute_utc, score, hold_threshold, release_threshold, phase, is_holding, label
            FROM heuristic_history
            WHERE minute_utc >= @from AND minute_utc <= @to
            ORDER BY minute_utc;
            """;
        cmd.Parameters.AddWithValue("@from", fromUtc.ToUnixTimeSeconds() / 60);
        cmd.Parameters.AddWithValue("@to", toUtc.ToUnixTimeSeconds() / 60);
        using var reader = cmd.ExecuteReader();
        var list = new List<HeuristicHistoryPoint>();
        while (reader.Read())
        {
            list.Add(new HeuristicHistoryPoint(
                DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(0) * 60),
                reader.GetDouble(1),
                reader.GetDouble(2),
                reader.GetDouble(3),
                (HeuristicPhase)reader.GetInt32(4),
                reader.GetInt32(5) != 0,
                reader.IsDBNull(6) ? null : reader.GetString(6)));
        }

        return list;
    }

    public int PruneHeuristicHistoryOlderThan(DateTimeOffset cutoffUtc)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM heuristic_history WHERE minute_utc < @cutoff;";
        cmd.Parameters.AddWithValue("@cutoff", cutoffUtc.ToUnixTimeSeconds() / 60);
        return cmd.ExecuteNonQuery();
    }

    public ManagedSetting UpsertManagedSetting(ManagedSetting setting)
    {
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();

        using var checkCmd = conn.CreateCommand();
        checkCmd.Transaction = tx;
        checkCmd.CommandText = "SELECT id FROM managed_settings WHERE setting_key = @key;";
        checkCmd.Parameters.AddWithValue("@key", setting.SettingKey);
        var existingObj = checkCmd.ExecuteScalar();

        if (existingObj is null or DBNull)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO managed_settings (
                    setting_key, category, scope_id, display_name, original_value,
                    desired_value, last_observed_value, is_locked, lock_reason,
                    is_managed, last_checked_utc, updated_utc
                ) VALUES (
                    @key, @cat, @scope, @name, @orig, @desired, @obs, @locked,
                    @lock_reason, @managed, @checked, @updated
                );
                SELECT last_insert_rowid();
                """;
            BindManagedSettingParams(cmd, setting);
            setting.Id = Convert.ToInt64(cmd.ExecuteScalar());
        }
        else
        {
            setting.Id = Convert.ToInt64(existingObj);
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE managed_settings SET
                    category = @cat,
                    scope_id = @scope,
                    display_name = @name,
                    original_value = @orig,
                    desired_value = @desired,
                    last_observed_value = @obs,
                    is_locked = @locked,
                    lock_reason = @lock_reason,
                    is_managed = @managed,
                    last_checked_utc = @checked,
                    updated_utc = @updated
                WHERE id = @id;
                """;
            cmd.Parameters.AddWithValue("@id", setting.Id);
            BindManagedSettingParams(cmd, setting);
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
        return GetManagedSettingByKey(setting.SettingKey)!;
    }

    public ManagedSetting? GetManagedSettingByKey(string settingKey)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, setting_key, category, scope_id, display_name, original_value,
                   desired_value, last_observed_value, is_locked, lock_reason,
                   is_managed, last_checked_utc, updated_utc
            FROM managed_settings
            WHERE setting_key = @key;
            """;
        cmd.Parameters.AddWithValue("@key", settingKey);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadManagedSetting(reader) : null;
    }

    public IReadOnlyList<ManagedSetting> GetAllManagedSettings()
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, setting_key, category, scope_id, display_name, original_value,
                   desired_value, last_observed_value, is_locked, lock_reason,
                   is_managed, last_checked_utc, updated_utc
            FROM managed_settings
            ORDER BY category ASC, display_name ASC;
            """;
        var list = new List<ManagedSetting>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(ReadManagedSetting(reader));
        }
        return list;
    }

    /// <summary>
    /// Strictly append-only write to <c>change_log</c>. No update or delete methods exist.
    /// </summary>
    public long AppendChangeLog(ChangeLogEntry entry)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO change_log (
                timestamp_utc, action_type, entity_id, setting_key, target_description,
                previous_value, new_value, command_executed, exit_code, succeeded,
                error_message, initiator
            ) VALUES (
                @ts, @action, @eid, @skey, @target, @prev, @next, @cmd, @exit, @ok, @err, @init
            );
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("@ts", ToIsoUtc(entry.TimestampUtc));
        cmd.Parameters.AddWithValue("@action", entry.ActionType.ToString());
        cmd.Parameters.AddWithValue("@eid", (object?)entry.EntityId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@skey", (object?)entry.SettingKey ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@target", entry.TargetDescription);
        cmd.Parameters.AddWithValue("@prev", (object?)entry.PreviousValue ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@next", (object?)entry.NewValue ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@cmd", (object?)entry.CommandExecuted ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@exit", (object?)entry.ExitCode ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ok", entry.Succeeded ? 1 : 0);
        cmd.Parameters.AddWithValue("@err", (object?)entry.ErrorMessage ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@init", entry.Initiator.ToString());

        entry.Id = Convert.ToInt64(cmd.ExecuteScalar());
        return entry.Id;
    }

    public IReadOnlyList<ChangeLogEntry> GetChangeLog(int limit = 500)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, timestamp_utc, action_type, entity_id, setting_key, target_description,
                   previous_value, new_value, command_executed, exit_code, succeeded,
                   error_message, initiator
            FROM change_log
            ORDER BY id DESC
            LIMIT @limit;
            """;
        cmd.Parameters.AddWithValue("@limit", limit);
        var list = new List<ChangeLogEntry>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(ReadChangeLogEntry(reader));
        }
        return list;
    }

    public IReadOnlyList<ChangeLogEntry> GetChangeLogInRange(
        DateTimeOffset startUtc,
        DateTimeOffset endUtc,
        ChangeActionType? actionType = null)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = actionType is { }
            ? """
              SELECT id, timestamp_utc, action_type, entity_id, setting_key, target_description,
                     previous_value, new_value, command_executed, exit_code, succeeded,
                     error_message, initiator
              FROM change_log
              WHERE timestamp_utc >= @start AND timestamp_utc < @end AND action_type = @action
              ORDER BY timestamp_utc ASC, id ASC;
              """
            : """
              SELECT id, timestamp_utc, action_type, entity_id, setting_key, target_description,
                     previous_value, new_value, command_executed, exit_code, succeeded,
                     error_message, initiator
              FROM change_log
              WHERE timestamp_utc >= @start AND timestamp_utc < @end
              ORDER BY timestamp_utc ASC, id ASC;
              """;
        cmd.Parameters.AddWithValue("@start", ToIsoUtc(startUtc));
        cmd.Parameters.AddWithValue("@end", ToIsoUtc(endUtc));
        if (actionType is { } at)
        {
            cmd.Parameters.AddWithValue("@action", at.ToString());
        }

        var list = new List<ChangeLogEntry>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(ReadChangeLogEntry(reader));
        }
        return list;
    }

    public IReadOnlyList<ChangeLogEntry> GetChangeLogForEntity(long entityId)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, timestamp_utc, action_type, entity_id, setting_key, target_description,
                   previous_value, new_value, command_executed, exit_code, succeeded,
                   error_message, initiator
            FROM change_log
            WHERE entity_id = @eid
            ORDER BY id DESC;
            """;
        cmd.Parameters.AddWithValue("@eid", entityId);
        var list = new List<ChangeLogEntry>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(ReadChangeLogEntry(reader));
        }
        return list;
    }

    public void UpsertExternalNote(ExternalNote note)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO external_notes (note_key, title, content, is_seed, updated_utc)
            VALUES (@key, @title, @content, @seed, @updated)
            ON CONFLICT(note_key) DO UPDATE SET
                title = excluded.title,
                content = excluded.content,
                is_seed = excluded.is_seed,
                updated_utc = excluded.updated_utc;
            """;
        cmd.Parameters.AddWithValue("@key", note.NoteKey);
        cmd.Parameters.AddWithValue("@title", note.Title);
        cmd.Parameters.AddWithValue("@content", note.Content);
        cmd.Parameters.AddWithValue("@seed", note.IsSeed ? 1 : 0);
        cmd.Parameters.AddWithValue("@updated", ToIsoUtc(note.UpdatedUtc));
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<ExternalNote> GetAllExternalNotes()
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, note_key, title, content, is_seed, updated_utc
            FROM external_notes
            ORDER BY id ASC;
            """;
        var list = new List<ExternalNote>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new ExternalNote
            {
                Id = reader.GetInt64(0),
                NoteKey = reader.GetString(1),
                Title = reader.GetString(2),
                Content = reader.GetString(3),
                IsSeed = reader.GetInt32(4) != 0,
                UpdatedUtc = FromIsoUtc(reader.GetString(5))
            });
        }
        return list;
    }

    public void SetAppSetting(string key, string value, DateTimeOffset updatedUtc)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO app_settings (key, value, updated_utc)
            VALUES (@k, @v, @ts)
            ON CONFLICT(key) DO UPDATE SET
                value = excluded.value,
                updated_utc = excluded.updated_utc;
            """;
        cmd.Parameters.AddWithValue("@k", key);
        cmd.Parameters.AddWithValue("@v", value);
        cmd.Parameters.AddWithValue("@ts", ToIsoUtc(updatedUtc));
        cmd.ExecuteNonQuery();
    }

    public string? GetAppSetting(string key)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM app_settings WHERE key = @k;";
        cmd.Parameters.AddWithValue("@k", key);
        var result = cmd.ExecuteScalar();
        return result is null or DBNull ? null : Convert.ToString(result);
    }

    public IReadOnlyDictionary<string, string> GetAllAppSettings()
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT key, value FROM app_settings ORDER BY key ASC;";
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            map[reader.GetString(0)] = reader.GetString(1);
        }
        return map;
    }

    /// <summary>Clears all rows across all SQLite tables inside a single transaction (used by Factory Reset).</summary>
    public void ResetAllData()
    {
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            DELETE FROM violation_culprits;
            DELETE FROM sleep_violations;
            DELETE FROM poll_snapshots;
            DELETE FROM heuristic_history;
            DELETE FROM change_log;
            DELETE FROM request_entity_instances;
            DELETE FROM request_entities;
            DELETE FROM managed_settings;
            DELETE FROM external_notes;
            DELETE FROM app_settings;
            """;
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    /// <summary>
    /// Atomically imports entities, instances, managed settings, external notes, and app settings
    /// inside a single SQLite transaction so any failure rolls back all writes.
    /// </summary>
    internal (int Entities, int Instances, int ManagedSettings, int ExternalNotes, int AppSettings) ImportStateTransaction(
        IReadOnlyList<RequestEntity> entities,
        IReadOnlyList<ManagedSetting> managedSettings,
        IReadOnlyList<ExternalNote> externalNotes,
        IReadOnlyList<KeyValuePair<string, string>> appSettings,
        DateTimeOffset importedUtc)
    {
        using var conn = _db.OpenConnection();
        using var tx = conn.BeginTransaction();

        var entitiesImported = 0;
        var instancesImported = 0;
        foreach (var entity in entities)
        {
            var existing = GetEntityInternal(conn, tx, "canonical_key = @key", ("@key", entity.CanonicalKey), includeInstances: false);
            long entityId;
            if (existing is null)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO request_entities (
                        caller_type, canonical_name, canonical_key, resolved_path, status,
                        is_managed, is_drifted, desired_override_types, last_observed_override_types,
                        observed_request_types, last_reason, user_note, date_added_utc,
                        first_seen_utc, last_seen_utc, last_violation_utc, total_violation_count
                    ) VALUES (
                        @caller_type, @canonical_name, @canonical_key, @resolved_path, @status,
                        @is_managed, @is_drifted, @desired, @last_observed,
                        @observed_req, @last_reason, @user_note, @date_added,
                        @first_seen, @last_seen, @last_violation, @total_violations
                    );
                    SELECT last_insert_rowid();
                    """;
                BindEntityParams(cmd, entity);
                entityId = Convert.ToInt64(cmd.ExecuteScalar());
            }
            else
            {
                entityId = existing.Id;
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE request_entities SET
                        caller_type = @caller_type,
                        canonical_name = @canonical_name,
                        resolved_path = @resolved_path,
                        status = @status,
                        is_managed = @is_managed,
                        is_drifted = @is_drifted,
                        desired_override_types = @desired,
                        last_observed_override_types = @last_observed,
                        observed_request_types = @observed_req,
                        last_reason = @last_reason,
                        user_note = @user_note,
                        date_added_utc = @date_added,
                        first_seen_utc = @first_seen,
                        last_seen_utc = @last_seen,
                        last_violation_utc = @last_violation,
                        total_violation_count = @total_violations
                    WHERE id = @id;
                    """;
                cmd.Parameters.AddWithValue("@id", entityId);
                BindEntityParams(cmd, entity);
                cmd.ExecuteNonQuery();
            }
            entitiesImported++;

            foreach (var inst in entity.Instances ?? [])
            {
                var hwId = inst.HardwareInstanceId ?? string.Empty;
                var ts = ToIsoUtc(inst.LastSeenUtc);

                using var selectCmd = conn.CreateCommand();
                selectCmd.Transaction = tx;
                selectCmd.CommandText = """
                    SELECT id, is_override_active, resolved_path
                    FROM request_entity_instances
                    WHERE entity_id = @eid AND raw_caller_name = @raw AND hardware_instance_id = @hw;
                    """;
                selectCmd.Parameters.AddWithValue("@eid", entityId);
                selectCmd.Parameters.AddWithValue("@raw", inst.RawCallerName);
                selectCmd.Parameters.AddWithValue("@hw", hwId);

                long? existingInstId = null;
                var currentOverrideActive = false;
                string? currentPath = null;
                using (var reader = selectCmd.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        existingInstId = reader.GetInt64(0);
                        currentOverrideActive = reader.GetInt32(1) != 0;
                        currentPath = reader.IsDBNull(2) ? null : reader.GetString(2);
                    }
                }

                if (existingInstId is null)
                {
                    using var insertCmd = conn.CreateCommand();
                    insertCmd.Transaction = tx;
                    insertCmd.CommandText = """
                        INSERT INTO request_entity_instances (
                            entity_id, raw_caller_name, hardware_instance_id, resolved_path,
                            is_override_active, first_seen_utc, last_seen_utc, seen_count
                        ) VALUES (
                            @eid, @raw, @hw, @path, @active, @ts, @ts, 0
                        );
                        """;
                    insertCmd.Parameters.AddWithValue("@eid", entityId);
                    insertCmd.Parameters.AddWithValue("@raw", inst.RawCallerName);
                    insertCmd.Parameters.AddWithValue("@hw", hwId);
                    insertCmd.Parameters.AddWithValue("@path", (object?)inst.ResolvedPath ?? DBNull.Value);
                    insertCmd.Parameters.AddWithValue("@active", inst.IsOverrideActive ? 1 : 0);
                    insertCmd.Parameters.AddWithValue("@ts", ts);
                    insertCmd.ExecuteNonQuery();
                }
                else
                {
                    using var updateCmd = conn.CreateCommand();
                    updateCmd.Transaction = tx;
                    updateCmd.CommandText = """
                        UPDATE request_entity_instances SET
                            resolved_path = @path,
                            is_override_active = @active,
                            last_seen_utc = @ts
                        WHERE id = @id;
                        """;
                    updateCmd.Parameters.AddWithValue("@id", existingInstId.Value);
                    updateCmd.Parameters.AddWithValue("@path", (object?)(inst.ResolvedPath ?? currentPath) ?? DBNull.Value);
                    updateCmd.Parameters.AddWithValue("@active", inst.IsOverrideActive ? 1 : 0);
                    updateCmd.Parameters.AddWithValue("@ts", ts);
                    updateCmd.ExecuteNonQuery();
                }
                instancesImported++;
            }
        }

        var settingsImported = 0;
        foreach (var setting in managedSettings)
        {
            using var checkCmd = conn.CreateCommand();
            checkCmd.Transaction = tx;
            checkCmd.CommandText = "SELECT id FROM managed_settings WHERE setting_key = @key;";
            checkCmd.Parameters.AddWithValue("@key", setting.SettingKey);
            var existingObj = checkCmd.ExecuteScalar();
            if (existingObj is null or DBNull)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO managed_settings (
                        setting_key, category, scope_id, display_name, original_value,
                        desired_value, last_observed_value, is_locked, lock_reason,
                        is_managed, last_checked_utc, updated_utc
                    ) VALUES (
                        @key, @cat, @scope, @name, @orig, @desired, @obs, @locked,
                        @lock_reason, @managed, @checked, @updated
                    );
                    """;
                BindManagedSettingParams(cmd, setting);
                cmd.ExecuteNonQuery();
            }
            else
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE managed_settings SET
                        category = @cat,
                        scope_id = @scope,
                        display_name = @name,
                        original_value = @orig,
                        desired_value = @desired,
                        last_observed_value = @obs,
                        is_locked = @locked,
                        lock_reason = @lock_reason,
                        is_managed = @managed,
                        last_checked_utc = @checked,
                        updated_utc = @updated
                    WHERE id = @id;
                    """;
                cmd.Parameters.AddWithValue("@id", Convert.ToInt64(existingObj));
                BindManagedSettingParams(cmd, setting);
                cmd.ExecuteNonQuery();
            }
            settingsImported++;
        }

        var notesImported = 0;
        foreach (var note in externalNotes)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO external_notes (note_key, title, content, is_seed, updated_utc)
                VALUES (@key, @title, @content, @seed, @updated)
                ON CONFLICT(note_key) DO UPDATE SET
                    title = excluded.title,
                    content = excluded.content,
                    is_seed = excluded.is_seed,
                    updated_utc = excluded.updated_utc;
                """;
            cmd.Parameters.AddWithValue("@key", note.NoteKey);
            cmd.Parameters.AddWithValue("@title", note.Title);
            cmd.Parameters.AddWithValue("@content", note.Content);
            cmd.Parameters.AddWithValue("@seed", note.IsSeed ? 1 : 0);
            cmd.Parameters.AddWithValue("@updated", ToIsoUtc(note.UpdatedUtc));
            cmd.ExecuteNonQuery();
            notesImported++;
        }

        var appSettingsImported = 0;
        var importedIso = ToIsoUtc(importedUtc);
        foreach (var (key, value) in appSettings)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO app_settings (key, value, updated_utc)
                VALUES (@k, @v, @ts)
                ON CONFLICT(key) DO UPDATE SET
                    value = excluded.value,
                    updated_utc = excluded.updated_utc;
                """;
            cmd.Parameters.AddWithValue("@k", key);
            cmd.Parameters.AddWithValue("@v", value);
            cmd.Parameters.AddWithValue("@ts", importedIso);
            cmd.ExecuteNonQuery();
            appSettingsImported++;
        }

        tx.Commit();
        return (entitiesImported, instancesImported, settingsImported, notesImported, appSettingsImported);
    }

    private static RequestEntity? GetEntityInternal(
        SqliteConnection conn,
        SqliteTransaction? tx,
        string whereClause,
        (string Name, object Value) param,
        bool includeInstances)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"""
            SELECT id, caller_type, canonical_name, canonical_key, resolved_path, status,
                   is_managed, is_drifted, desired_override_types, last_observed_override_types,
                   observed_request_types, last_reason, user_note, date_added_utc,
                   first_seen_utc, last_seen_utc, last_violation_utc, total_violation_count
            FROM request_entities
            WHERE {whereClause};
            """;
        cmd.Parameters.AddWithValue(param.Name, param.Value);

        RequestEntity? entity = null;
        using (var reader = cmd.ExecuteReader())
        {
            if (reader.Read())
            {
                entity = ReadEntity(reader);
            }
        }

        if (entity is not null && includeInstances)
        {
            using var instCmd = conn.CreateCommand();
            instCmd.Transaction = tx;
            instCmd.CommandText = """
                SELECT id, entity_id, raw_caller_name, hardware_instance_id, resolved_path,
                       is_override_active, first_seen_utc, last_seen_utc, seen_count
                FROM request_entity_instances
                WHERE entity_id = @eid
                ORDER BY last_seen_utc DESC, id ASC;
                """;
            instCmd.Parameters.AddWithValue("@eid", entity.Id);
            using var instReader = instCmd.ExecuteReader();
            while (instReader.Read())
            {
                entity.Instances.Add(ReadEntityInstance(instReader));
            }
        }

        return entity;
    }

    private static void BindEntityParams(SqliteCommand cmd, RequestEntity entity)
    {
        cmd.Parameters.AddWithValue("@caller_type", entity.CallerType.ToString());
        cmd.Parameters.AddWithValue("@canonical_name", entity.CanonicalName);
        cmd.Parameters.AddWithValue("@canonical_key", entity.CanonicalKey);
        cmd.Parameters.AddWithValue("@resolved_path", (object?)entity.ResolvedPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@status", entity.Status.ToString());
        cmd.Parameters.AddWithValue("@is_managed", entity.IsManaged ? 1 : 0);
        cmd.Parameters.AddWithValue("@is_drifted", entity.IsDrifted ? 1 : 0);
        cmd.Parameters.AddWithValue("@desired", PowerRequestTypeHelper.FormatFlags(entity.DesiredOverrideTypes));
        cmd.Parameters.AddWithValue("@last_observed", PowerRequestTypeHelper.FormatFlags(entity.LastObservedOverrideTypes));
        cmd.Parameters.AddWithValue("@observed_req", PowerRequestTypeHelper.FormatFlags(entity.ObservedRequestTypes));
        cmd.Parameters.AddWithValue("@last_reason", (object?)entity.LastReason ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@user_note", (object?)entity.UserNote ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@date_added", ToIsoUtc(entity.DateAddedUtc));
        cmd.Parameters.AddWithValue("@first_seen", ToIsoUtc(entity.FirstSeenUtc));
        cmd.Parameters.AddWithValue("@last_seen", ToIsoUtc(entity.LastSeenUtc));
        cmd.Parameters.AddWithValue("@last_violation", entity.LastViolationUtc is { } lv ? ToIsoUtc(lv) : DBNull.Value);
        cmd.Parameters.AddWithValue("@total_violations", entity.TotalViolationCount);
    }

    private static RequestEntity ReadEntity(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        CallerType = ParseEnumOrDefault(r.GetString(1), CallerType.Process),
        CanonicalName = r.GetString(2),
        CanonicalKey = r.GetString(3),
        ResolvedPath = r.IsDBNull(4) ? null : r.GetString(4),
        Status = ParseEnumOrDefault(r.GetString(5), EntityStatus.External),
        IsManaged = r.GetInt32(6) != 0,
        IsDrifted = r.GetInt32(7) != 0,
        DesiredOverrideTypes = PowerRequestTypeHelper.ParseFlags(r.GetString(8)),
        LastObservedOverrideTypes = PowerRequestTypeHelper.ParseFlags(r.GetString(9)),
        ObservedRequestTypes = PowerRequestTypeHelper.ParseFlags(r.GetString(10)),
        LastReason = r.IsDBNull(11) ? null : r.GetString(11),
        UserNote = r.IsDBNull(12) ? null : r.GetString(12),
        DateAddedUtc = FromIsoUtc(r.GetString(13)),
        FirstSeenUtc = FromIsoUtc(r.GetString(14)),
        LastSeenUtc = FromIsoUtc(r.GetString(15)),
        LastViolationUtc = FromNullableIsoUtc(r, 16),
        TotalViolationCount = r.GetInt32(17)
    };

    private static RequestEntityInstance ReadEntityInstance(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        EntityId = r.GetInt64(1),
        RawCallerName = r.GetString(2),
        HardwareInstanceId = r.GetString(3),
        ResolvedPath = r.IsDBNull(4) ? null : r.GetString(4),
        IsOverrideActive = r.GetInt32(5) != 0,
        FirstSeenUtc = FromIsoUtc(r.GetString(6)),
        LastSeenUtc = FromIsoUtc(r.GetString(7)),
        SeenCount = r.GetInt32(8)
    };

    private static SleepViolation ReadViolation(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        ViolationType = ParseEnumOrDefault(r.GetString(1), ViolationType.SleepBlocked),
        StartedUtc = FromIsoUtc(r.GetString(2)),
        EndedUtc = FromNullableIsoUtc(r, 3),
        DurationOverTimeoutSec = r.GetInt32(4),
        MaxIdleSec = r.GetInt32(5),
        ActivePlanGuid = Guid.Parse(r.GetString(6)),
        ActivePlanName = r.GetString(7),
        ConfiguredTimeoutSec = (uint)r.GetInt64(8),
        EndReason = r.IsDBNull(9) ? null : (Enum.TryParse<ViolationEndReason>(r.GetString(9), ignoreCase: true, out var endReason) ? endReason : null)
    };

    private static void BindManagedSettingParams(SqliteCommand cmd, ManagedSetting s)
    {
        cmd.Parameters.AddWithValue("@key", s.SettingKey);
        cmd.Parameters.AddWithValue("@cat", s.Category.ToString());
        cmd.Parameters.AddWithValue("@scope", s.ScopeId);
        cmd.Parameters.AddWithValue("@name", s.DisplayName);
        cmd.Parameters.AddWithValue("@orig", s.OriginalValue);
        cmd.Parameters.AddWithValue("@desired", s.DesiredValue);
        cmd.Parameters.AddWithValue("@obs", (object?)s.LastObservedValue ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@locked", s.IsLocked ? 1 : 0);
        cmd.Parameters.AddWithValue("@lock_reason", (object?)s.LockReason ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@managed", s.IsManaged ? 1 : 0);
        cmd.Parameters.AddWithValue("@checked", s.LastCheckedUtc is { } c ? ToIsoUtc(c) : DBNull.Value);
        cmd.Parameters.AddWithValue("@updated", ToIsoUtc(s.UpdatedUtc));
    }

    private static ManagedSetting ReadManagedSetting(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        SettingKey = r.GetString(1),
        Category = ParseEnumOrDefault(r.GetString(2), ManagedSettingCategory.PowerPlanSetting),
        ScopeId = r.GetString(3),
        DisplayName = r.GetString(4),
        OriginalValue = r.GetString(5),
        DesiredValue = r.GetString(6),
        LastObservedValue = r.IsDBNull(7) ? null : r.GetString(7),
        IsLocked = r.GetInt32(8) != 0,
        LockReason = r.IsDBNull(9) ? null : r.GetString(9),
        IsManaged = r.GetInt32(10) != 0,
        LastCheckedUtc = FromNullableIsoUtc(r, 11),
        UpdatedUtc = FromIsoUtc(r.GetString(12))
    };

    private static ChangeLogEntry ReadChangeLogEntry(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        TimestampUtc = FromIsoUtc(r.GetString(1)),
        ActionType = ParseEnumOrDefault(r.GetString(2), ChangeActionType.SettingChanged),
        EntityId = r.IsDBNull(3) ? null : r.GetInt64(3),
        SettingKey = r.IsDBNull(4) ? null : r.GetString(4),
        TargetDescription = r.GetString(5),
        PreviousValue = r.IsDBNull(6) ? null : r.GetString(6),
        NewValue = r.IsDBNull(7) ? null : r.GetString(7),
        CommandExecuted = r.IsDBNull(8) ? null : r.GetString(8),
        ExitCode = r.IsDBNull(9) ? null : r.GetInt32(9),
        Succeeded = r.GetInt32(10) != 0,
        ErrorMessage = r.IsDBNull(11) ? null : r.GetString(11),
        Initiator = ParseEnumOrDefault(r.GetString(12), ChangeInitiator.System)
    };

    private static TEnum ParseEnumOrDefault<TEnum>(string? value, TEnum fallback) where TEnum : struct, Enum =>
        !string.IsNullOrWhiteSpace(value) && Enum.TryParse<TEnum>(value, ignoreCase: true, out var parsed)
            ? parsed
            : fallback;
}
