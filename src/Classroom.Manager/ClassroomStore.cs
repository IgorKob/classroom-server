using Classroom.Contracts;
using Microsoft.Data.Sqlite;

namespace Classroom.Manager;

public sealed partial class ClassroomStore
{
    private readonly string _connectionString;

    public string DatabasePath { get; }

    public ClassroomStore(string databasePath)
    {
        DatabasePath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            Pooling = true,
        }.ToString();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=10000; PRAGMA synchronous=FULL;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    public void Migrate()
    {
        using var c = Open();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "PRAGMA journal_mode=WAL;";
            cmd.ExecuteScalar();
        }

        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = BaselineSql;
            cmd.ExecuteNonQuery();
        }

        using (var column = c.CreateCommand())
        {
            column.CommandText = "SELECT COUNT(*) FROM pragma_table_info('delivery_targets') WHERE name='bytes_done'";
            if (Convert.ToInt64(column.ExecuteScalar()) == 0)
            {
                using var alter = c.CreateCommand();
                alter.CommandText = "ALTER TABLE delivery_targets ADD COLUMN bytes_done INTEGER NOT NULL DEFAULT 0";
                alter.ExecuteNonQuery();
            }
        }

        using var tx = c.BeginTransaction();
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR IGNORE INTO schema_migrations(version,name,applied_at) VALUES
                    (1,'initial',@now),
                    (2,'command_cancel_flag',@now),
                    (3,'classroom_leases',@now),
                    (4,'help_requests',@now),
                    (5,'source_build',@now),
                    (6,'student_accounts',@now),
                    (7,'teacher_deliveries',@now),
                    (8,'delivery_progress',@now),
                    (9,'staff_transfers',@now);
                """;
            cmd.Parameters.AddWithValue("@now", Now());
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private const string BaselineSql = """
        CREATE TABLE IF NOT EXISTS schema_migrations(
            version INTEGER PRIMARY KEY, name TEXT NOT NULL, applied_at INTEGER NOT NULL);

        CREATE TABLE IF NOT EXISTS users(
            id TEXT PRIMARY KEY, username TEXT NOT NULL COLLATE NOCASE, display_name TEXT NOT NULL,
            role TEXT NOT NULL CHECK(role IN ('admin','teacher')),
            status TEXT NOT NULL CHECK(status IN ('active','disabled')), password_hash TEXT NOT NULL,
            created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL, last_login_at INTEGER,
            deleted_at INTEGER, version INTEGER NOT NULL DEFAULT 1);
        CREATE UNIQUE INDEX IF NOT EXISTS ux_users_username_live ON users(username) WHERE deleted_at IS NULL;

        CREATE TABLE IF NOT EXISTS students(
            id TEXT PRIMARY KEY, username TEXT NOT NULL COLLATE NOCASE, display_name TEXT NOT NULL,
            status TEXT NOT NULL CHECK(status IN ('active','disabled')), password_hash TEXT NOT NULL,
            created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL, last_login_at INTEGER,
            created_by TEXT, deleted_at INTEGER, version INTEGER NOT NULL DEFAULT 1);
        CREATE UNIQUE INDEX IF NOT EXISTS ux_students_username_live ON students(username) WHERE deleted_at IS NULL;

        CREATE TABLE IF NOT EXISTS student_sessions(
            id TEXT PRIMARY KEY, student_id TEXT NOT NULL REFERENCES students(id),
            token_hash TEXT NOT NULL UNIQUE, created_at INTEGER NOT NULL, expires_at INTEGER NOT NULL,
            last_seen_at INTEGER NOT NULL, revoked_at INTEGER, ip TEXT, client_version TEXT);
        CREATE INDEX IF NOT EXISTS ix_student_sessions_student ON student_sessions(student_id);

        CREATE TABLE IF NOT EXISTS user_classrooms(
            user_id TEXT NOT NULL REFERENCES users(id), classroom_id TEXT NOT NULL REFERENCES classrooms(id),
            PRIMARY KEY(user_id,classroom_id));

        CREATE TABLE IF NOT EXISTS classrooms(
            id TEXT PRIMARY KEY, name TEXT NOT NULL, number TEXT NOT NULL,
            width REAL NOT NULL DEFAULT 1200, height REAL NOT NULL DEFAULT 800,
            layout_json TEXT NOT NULL DEFAULT '{}', created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL,
            deleted_at INTEGER, version INTEGER NOT NULL DEFAULT 1);

        CREATE TABLE IF NOT EXISTS classroom_revisions(
            id TEXT PRIMARY KEY, classroom_id TEXT NOT NULL REFERENCES classrooms(id),
            revision INTEGER NOT NULL, layout_json TEXT NOT NULL, created_by TEXT REFERENCES users(id),
            created_at INTEGER NOT NULL, UNIQUE(classroom_id,revision));

        CREATE TABLE IF NOT EXISTS classroom_leases(
            classroom_id TEXT PRIMARY KEY REFERENCES classrooms(id), holder_id TEXT NOT NULL REFERENCES users(id),
            acquired_at INTEGER NOT NULL, renewed_at INTEGER NOT NULL, expires_at INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS lease_history(
            id INTEGER PRIMARY KEY AUTOINCREMENT, classroom_id TEXT NOT NULL, holder_id TEXT,
            action TEXT NOT NULL, at INTEGER NOT NULL, actor_id TEXT, detail_json TEXT NOT NULL DEFAULT '{}');

        CREATE TABLE IF NOT EXISTS workstations(
            id TEXT PRIMARY KEY, name TEXT NOT NULL, display_name TEXT NOT NULL,
            classroom_id TEXT REFERENCES classrooms(id),
            registration_status TEXT NOT NULL CHECK(registration_status IN ('pending','active','rejected','revoked')),
            admin_status TEXT NOT NULL DEFAULT 'active' CHECK(admin_status IN ('active','disabled')),
            token_hash TEXT, registration_method TEXT NOT NULL, client_version TEXT, os_info TEXT,
            ip_address TEXT, registered_at INTEGER NOT NULL, last_seen_at INTEGER,
            last_availability TEXT NOT NULL DEFAULT 'offline', created_at INTEGER NOT NULL,
            updated_at INTEGER NOT NULL, deleted_at INTEGER, version INTEGER NOT NULL DEFAULT 1);
        CREATE INDEX IF NOT EXISTS ix_ws_classroom ON workstations(classroom_id);

        CREATE TABLE IF NOT EXISTS workstation_modules(
            workstation_id TEXT NOT NULL REFERENCES workstations(id) ON DELETE CASCADE,
            module TEXT NOT NULL, version TEXT NOT NULL, capabilities_json TEXT NOT NULL DEFAULT '[]',
            reported_at INTEGER NOT NULL, PRIMARY KEY(workstation_id,module));

        CREATE TABLE IF NOT EXISTS registration_keys(
            id TEXT PRIMARY KEY, key_hash TEXT NOT NULL, classroom_id TEXT NOT NULL REFERENCES classrooms(id),
            created_by TEXT NOT NULL REFERENCES users(id), expires_at INTEGER NOT NULL,
            max_uses INTEGER NOT NULL DEFAULT 1, uses INTEGER NOT NULL DEFAULT 0,
            revoked_at INTEGER, created_at INTEGER NOT NULL);

        CREATE TABLE IF NOT EXISTS sessions(
            id TEXT PRIMARY KEY, subject_type TEXT NOT NULL CHECK(subject_type IN ('user','workstation')),
            subject_id TEXT NOT NULL, token_hash TEXT NOT NULL UNIQUE, refresh_hash TEXT UNIQUE,
            created_at INTEGER NOT NULL, expires_at INTEGER NOT NULL, last_seen_at INTEGER NOT NULL,
            revoked_at INTEGER, ip TEXT, client_version TEXT);

        CREATE TABLE IF NOT EXISTS command_batches(
            id TEXT PRIMARY KEY, initiator_id TEXT NOT NULL REFERENCES users(id), kind TEXT NOT NULL,
            idempotency_key TEXT NOT NULL, mode TEXT NOT NULL CHECK(mode IN ('immediate','deferred')),
            created_at INTEGER NOT NULL, expires_at INTEGER NOT NULL, completed_at INTEGER,
            status TEXT NOT NULL DEFAULT 'queued', target_json TEXT NOT NULL,
            version INTEGER NOT NULL DEFAULT 1, UNIQUE(initiator_id,idempotency_key));

        CREATE TABLE IF NOT EXISTS commands(
            id TEXT PRIMARY KEY, batch_id TEXT NOT NULL REFERENCES command_batches(id),
            workstation_id TEXT NOT NULL REFERENCES workstations(id), module TEXT NOT NULL,
            action TEXT NOT NULL, parameters_json TEXT NOT NULL, mode TEXT NOT NULL, status TEXT NOT NULL,
            issued_at INTEGER NOT NULL, expires_at INTEGER NOT NULL, delivered_at INTEGER,
            acknowledged_at INTEGER, started_at INTEGER, completed_at INTEGER,
            progress INTEGER NOT NULL DEFAULT 0, result_json TEXT, error_code TEXT, error_message TEXT,
            retry_of TEXT REFERENCES commands(id), attempt INTEGER NOT NULL DEFAULT 1,
            updated_at INTEGER NOT NULL, cancel_requested INTEGER NOT NULL DEFAULT 0);
        CREATE INDEX IF NOT EXISTS ix_cmd_batch ON commands(batch_id);
        CREATE INDEX IF NOT EXISTS ix_cmd_ws ON commands(workstation_id);
        CREATE INDEX IF NOT EXISTS ix_cmd_status_due ON commands(status,expires_at);
        CREATE TABLE IF NOT EXISTS command_transitions(
            id INTEGER PRIMARY KEY AUTOINCREMENT, command_id TEXT NOT NULL REFERENCES commands(id),
            from_status TEXT, to_status TEXT NOT NULL, at INTEGER NOT NULL, detail_json TEXT);

        CREATE TABLE IF NOT EXISTS policies(
            id TEXT PRIMARY KEY, type TEXT NOT NULL, name TEXT NOT NULL,
            description TEXT NOT NULL DEFAULT '', author_id TEXT NOT NULL REFERENCES users(id),
            current_revision INTEGER NOT NULL DEFAULT 1, created_at INTEGER NOT NULL,
            updated_at INTEGER NOT NULL, deleted_at INTEGER, version INTEGER NOT NULL DEFAULT 1);
        CREATE TABLE IF NOT EXISTS policy_revisions(
            id TEXT PRIMARY KEY, policy_id TEXT NOT NULL REFERENCES policies(id), revision INTEGER NOT NULL,
            schema_version INTEGER NOT NULL, parameters_json TEXT NOT NULL, sha256 TEXT NOT NULL,
            created_by TEXT NOT NULL REFERENCES users(id), created_at INTEGER NOT NULL,
            UNIQUE(policy_id,revision));
        CREATE TABLE IF NOT EXISTS policy_assignments(
            id TEXT PRIMARY KEY, policy_id TEXT NOT NULL REFERENCES policies(id),
            target_type TEXT NOT NULL CHECK(target_type IN ('workstation','classroom')),
            target_id TEXT NOT NULL, priority INTEGER NOT NULL DEFAULT 0, valid_from INTEGER,
            expires_at INTEGER, created_by TEXT NOT NULL REFERENCES users(id),
            created_at INTEGER NOT NULL, revoked_at INTEGER);
        CREATE INDEX IF NOT EXISTS ix_policy_assign_target ON policy_assignments(target_type,target_id);
        CREATE TABLE IF NOT EXISTS workstation_policy_states(
            workstation_id TEXT NOT NULL REFERENCES workstations(id), policy_type TEXT NOT NULL,
            desired_json TEXT NOT NULL DEFAULT '{}', desired_hash TEXT NOT NULL DEFAULT '',
            reported_json TEXT, reported_hash TEXT, status TEXT NOT NULL DEFAULT 'pending', error TEXT,
            desired_at INTEGER NOT NULL, reported_at INTEGER,
            PRIMARY KEY(workstation_id,policy_type));

        CREATE TABLE IF NOT EXISTS inventory_snapshots(
            workstation_id TEXT PRIMARY KEY REFERENCES workstations(id), received_at INTEGER NOT NULL,
            sha256 TEXT NOT NULL, hardware_json TEXT NOT NULL, software_json TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS diagnostic_events(
            id INTEGER PRIMARY KEY AUTOINCREMENT, workstation_id TEXT NOT NULL REFERENCES workstations(id),
            occurred_at INTEGER NOT NULL, severity TEXT NOT NULL, code TEXT NOT NULL,
            message TEXT NOT NULL, data_json TEXT NOT NULL DEFAULT '{}');

        CREATE TABLE IF NOT EXISTS file_transfers(
            id TEXT PRIMARY KEY, batch_id TEXT, sender_workstation_id TEXT NOT NULL,
            recipient_workstation_id TEXT NOT NULL, source_path TEXT NOT NULL, target_path TEXT NOT NULL,
            file_name TEXT NOT NULL, size_bytes INTEGER NOT NULL CHECK(size_bytes>=0), sha256 TEXT,
            transport TEXT NOT NULL CHECK(transport IN ('vps','lan')), status TEXT NOT NULL,
            expires_at INTEGER NOT NULL, storage_key TEXT, bytes_done INTEGER NOT NULL DEFAULT 0,
            error TEXT, created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_transfers_status ON file_transfers(status);
        CREATE INDEX IF NOT EXISTS ix_transfers_batch ON file_transfers(batch_id);

        CREATE TABLE IF NOT EXISTS events(
            id INTEGER PRIMARY KEY AUTOINCREMENT, type TEXT NOT NULL, at INTEGER NOT NULL,
            workstation_id TEXT, classroom_id TEXT, severity TEXT NOT NULL DEFAULT 'info',
            payload_json TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_events_at ON events(at);

        CREATE TABLE IF NOT EXISTS audit_logs(
            id INTEGER PRIMARY KEY AUTOINCREMENT, at INTEGER NOT NULL, actor_type TEXT NOT NULL,
            actor_id TEXT, actor_role TEXT, action TEXT NOT NULL, target_type TEXT, target_id TEXT,
            classroom_id TEXT, result TEXT NOT NULL, error TEXT, correlation_id TEXT, ip TEXT,
            details_json TEXT NOT NULL DEFAULT '{}');
        CREATE INDEX IF NOT EXISTS ix_audit_at ON audit_logs(at);
        CREATE INDEX IF NOT EXISTS ix_audit_actor ON audit_logs(actor_id);
        CREATE INDEX IF NOT EXISTS ix_audit_target ON audit_logs(target_id);

        CREATE TABLE IF NOT EXISTS system_settings(
            key TEXT PRIMARY KEY, value_json TEXT NOT NULL, version INTEGER NOT NULL DEFAULT 1,
            updated_by TEXT, updated_at INTEGER NOT NULL);

        CREATE TABLE IF NOT EXISTS help_requests(
            id TEXT PRIMARY KEY, workstation_id TEXT NOT NULL REFERENCES workstations(id),
            classroom_id TEXT, message TEXT NOT NULL DEFAULT '',
            status TEXT NOT NULL CHECK(status IN ('new','accepted','completed','cancelled')),
            created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL, accepted_by TEXT REFERENCES users(id),
            accepted_at INTEGER, completed_at INTEGER);
        CREATE TABLE IF NOT EXISTS deliveries(
            id TEXT PRIMARY KEY, initiator_id TEXT NOT NULL REFERENCES users(id),
            idempotency_key TEXT NOT NULL, text TEXT NOT NULL DEFAULT '', file_name TEXT,
            size_bytes INTEGER NOT NULL DEFAULT 0 CHECK(size_bytes>=0), sha256 TEXT, storage_key TEXT,
            state TEXT NOT NULL CHECK(state IN ('draft','ready','cancelled','expired')),
            created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL, expires_at INTEGER NOT NULL,
            retry_of TEXT REFERENCES deliveries(id),
            UNIQUE(initiator_id, idempotency_key));
        CREATE INDEX IF NOT EXISTS ix_deliveries_created ON deliveries(created_at DESC);
        CREATE INDEX IF NOT EXISTS ix_deliveries_expiry ON deliveries(expires_at);
        CREATE TABLE IF NOT EXISTS delivery_targets(
            delivery_id TEXT NOT NULL REFERENCES deliveries(id), workstation_id TEXT NOT NULL REFERENCES workstations(id),
            status TEXT NOT NULL CHECK(status IN ('waiting','delivered','failed','cancelled','expired')),
            error TEXT, delivered_at INTEGER, updated_at INTEGER NOT NULL,
            bytes_done INTEGER NOT NULL DEFAULT 0 CHECK(bytes_done>=0), PRIMARY KEY(delivery_id, workstation_id));
        CREATE INDEX IF NOT EXISTS ix_delivery_targets_ws ON delivery_targets(workstation_id, status);
        CREATE TABLE IF NOT EXISTS staff_transfers(
            id TEXT PRIMARY KEY, sender_user_id TEXT NOT NULL REFERENCES users(id),
            recipient_user_id TEXT NOT NULL REFERENCES users(id), comment TEXT NOT NULL DEFAULT '',
            file_name TEXT NOT NULL, size_bytes INTEGER NOT NULL CHECK(size_bytes>=0), sha256 TEXT,
            storage_key TEXT NOT NULL, state TEXT NOT NULL CHECK(state IN ('ready','downloaded','expired','cancelled')),
            created_at INTEGER NOT NULL, expires_at INTEGER NOT NULL, downloaded_at INTEGER);
        CREATE INDEX IF NOT EXISTS ix_staff_transfers_sender ON staff_transfers(sender_user_id, created_at DESC);
        CREATE INDEX IF NOT EXISTS ix_staff_transfers_recipient ON staff_transfers(recipient_user_id, created_at DESC);
        CREATE INDEX IF NOT EXISTS ix_staff_transfers_expiry ON staff_transfers(expires_at);
        """;

    public static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public long? GetSettingLong(string key)
    {
        var raw = GetSetting(key);
        return raw is not null && long.TryParse(raw.Trim('"'), out var n) ? n : null;
    }

    public string? GetSetting(string key)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT value_json FROM system_settings WHERE key=@key";
        cmd.Parameters.AddWithValue("@key", key);
        return cmd.ExecuteScalar() as string;
    }

    public IReadOnlyDictionary<string, string> GetSettings()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT key,value_json FROM system_settings ORDER BY key";
        using var r = cmd.ExecuteReader();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        while (r.Read()) result[r.GetString(0)] = r.GetString(1);
        return result;
    }

    public void SetSetting(string key, string valueJson, string actorId, long now)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO system_settings(key,value_json,version,updated_by,updated_at)
            VALUES(@key,@value,1,@actor,@now)
            ON CONFLICT(key) DO UPDATE SET value_json=excluded.value_json, version=version+1,
                updated_by=excluded.updated_by, updated_at=excluded.updated_at;
            """;
        cmd.Parameters.AddWithValue("@key", key);
        cmd.Parameters.AddWithValue("@value", valueJson);
        cmd.Parameters.AddWithValue("@actor", actorId);
        cmd.Parameters.AddWithValue("@now", now);
        cmd.ExecuteNonQuery();
    }

    public void SeedSetting(string key, string valueJson)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO system_settings(key,value_json,version,updated_at) VALUES(@key,@value,1,@now)";
        cmd.Parameters.AddWithValue("@key", key);
        cmd.Parameters.AddWithValue("@value", valueJson);
        cmd.Parameters.AddWithValue("@now", Now());
        cmd.ExecuteNonQuery();
    }

    public long Audit(long at, string actorType, string? actorId, string? actorRole, string action,
        string? targetType = null, string? targetId = null, string? classroomId = null,
        string result = "success", string? error = null, string? correlationId = null,
        string? ip = null, string detailsJson = "{}")
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO audit_logs(at,actor_type,actor_id,actor_role,action,target_type,target_id,
                classroom_id,result,error,correlation_id,ip,details_json)
            VALUES(@at,@atp,@aid,@role,@act,@tt,@tid,@cid,@res,@err,@corr,@ip,@details);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("@at", at);
        cmd.Parameters.AddWithValue("@atp", actorType);
        cmd.Parameters.AddWithValue("@aid", (object?)actorId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@role", (object?)actorRole ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@act", action);
        cmd.Parameters.AddWithValue("@tt", (object?)targetType ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@tid", (object?)targetId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@cid", (object?)classroomId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@res", result);
        cmd.Parameters.AddWithValue("@err", (object?)error ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@corr", (object?)correlationId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ip", (object?)ip ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@details", detailsJson);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    public IReadOnlyList<AuditRecord> ListAudit(int limit = 200, long? beforeId = null, string? action = null,
        string? actorId = null, string? result = null, string? targetType = null, string? search = null,
        long? from = null, long? to = null, string? actorType = null, string? actionPrefix = null)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        var where = new List<string> { "(@before IS NULL OR id < @before)" };
        cmd.Parameters.AddWithValue("@limit", Math.Clamp(limit, 1, 1000));
        cmd.Parameters.AddWithValue("@before", (object?)beforeId ?? DBNull.Value);
        if (action is not null)
        {
            where.Add("action = @action");
            cmd.Parameters.AddWithValue("@action", action);
        }
        if (!string.IsNullOrWhiteSpace(actionPrefix))
        {
            var prefixes = actionPrefix.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var clauses = new List<string>();
            for (var index = 0; index < prefixes.Length; index++)
            {
                var parameter = "@actionPrefix" + index;
                clauses.Add($"action LIKE {parameter} ESCAPE '\\'");
                cmd.Parameters.AddWithValue(parameter, EscapeLike(prefixes[index]) + "%");
            }
            if (clauses.Count > 0) where.Add("(" + string.Join(" OR ", clauses) + ")");
        }
        if (actorId is not null)
        {
            where.Add("actor_id = @actorId");
            cmd.Parameters.AddWithValue("@actorId", actorId);
        }
        if (actorType is not null)
        {
            where.Add("actor_type = @actorType");
            cmd.Parameters.AddWithValue("@actorType", actorType);
        }
        if (result is not null)
        {
            where.Add("result = @result");
            cmd.Parameters.AddWithValue("@result", result);
        }
        if (targetType is not null)
        {
            where.Add("target_type = @targetType");
            cmd.Parameters.AddWithValue("@targetType", targetType);
        }
        if (from is not null)
        {
            where.Add("at >= @from");
            cmd.Parameters.AddWithValue("@from", from.Value);
        }
        if (to is not null)
        {
            where.Add("at <= @to");
            cmd.Parameters.AddWithValue("@to", to.Value);
        }
        if (search is not null)
        {
            where.Add("""
                (action LIKE @search ESCAPE '\' OR COALESCE(error,'') LIKE @search ESCAPE '\'
                 OR COALESCE(details_json,'') LIKE @search ESCAPE '\' OR COALESCE(target_id,'') LIKE @search ESCAPE '\'
                 OR COALESCE(actor_id,'') LIKE @search ESCAPE '\' OR COALESCE(target_type,'') LIKE @search ESCAPE '\')
                """);
            cmd.Parameters.AddWithValue("@search", "%" + EscapeLike(search) + "%");
        }
        cmd.CommandText = $"""
            SELECT id,at,actor_type,actor_id,actor_role,action,target_type,target_id,classroom_id,
                   result,error,correlation_id,ip,details_json
            FROM audit_logs
            WHERE {string.Join(" AND ", where)}
            ORDER BY id DESC LIMIT @limit
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<AuditRecord>();
        while (r.Read())
            list.Add(new AuditRecord(r.GetInt64(0), r.GetInt64(1), r.GetString(2), NStr(r, 3), NStr(r, 4),
                r.GetString(5), NStr(r, 6), NStr(r, 7), NStr(r, 8), r.GetString(9), NStr(r, 10),
                NStr(r, 11), NStr(r, 12), r.GetString(13)));
        return list;
    }

    private static string EscapeLike(string value) => value
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal);

    public long AddEvent(string type, long at, string? workstationId, string? classroomId,
        string severity, string payloadJson)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO events(type,at,workstation_id,classroom_id,severity,payload_json)
            VALUES(@type,@at,@ws,@cls,@sev,@payload); SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("@type", type);
        cmd.Parameters.AddWithValue("@at", at);
        cmd.Parameters.AddWithValue("@ws", (object?)workstationId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@cls", (object?)classroomId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@sev", severity);
        cmd.Parameters.AddWithValue("@payload", payloadJson);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    public IReadOnlyList<EventRecord> ListEvents(long afterId = 0, int limit = 200,
        string? type = null, string? classroomId = null)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        var where = new List<string> { "id > @after" };
        if (type is not null) where.Add("type = @type");
        if (classroomId is not null) where.Add("classroom_id = @cls");
        cmd.CommandText = $"""
            SELECT id,type,at,workstation_id,classroom_id,severity,payload_json FROM events
            WHERE {string.Join(" AND ", where)} ORDER BY id LIMIT @limit
            """;
        cmd.Parameters.AddWithValue("@after", afterId);
        cmd.Parameters.AddWithValue("@limit", Math.Clamp(limit, 1, 1000));
        if (type is not null) cmd.Parameters.AddWithValue("@type", type);
        if (classroomId is not null) cmd.Parameters.AddWithValue("@cls", classroomId);
        using var r = cmd.ExecuteReader();
        var list = new List<EventRecord>();
        while (r.Read())
            list.Add(new EventRecord(r.GetInt64(0), r.GetString(1), r.GetInt64(2), NStr(r, 3),
                NStr(r, 4), r.GetString(5), r.GetString(6)));
        return list;
    }

    public string Backup(string backupDirectory, int keep)
    {
        Directory.CreateDirectory(backupDirectory);
        var name = $"classroom-{DateTime.UtcNow:yyyyMMdd'T'HHmmssfff'Z'}.db";
        var destination = Path.Combine(backupDirectory, name);
        var temp = destination + ".tmp";
        using (var source = Open())
        using (var target = new SqliteConnection(new SqliteConnectionStringBuilder
               { DataSource = temp, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
        {
            target.Open();
            source.BackupDatabase(target);
            target.Close();
        }

        using (var check = new SqliteConnection(new SqliteConnectionStringBuilder
               { DataSource = temp, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        {
            check.Open();
            using var cmd = check.CreateCommand();
            cmd.CommandText = "PRAGMA integrity_check;";
            if (cmd.ExecuteScalar() as string != "ok")
                throw new InvalidOperationException("Резервная копия не прошла integrity_check");
        }

        File.Move(temp, destination, overwrite: true);
        foreach (var old in Directory.GetFiles(backupDirectory, "classroom-*.db")
                     .OrderByDescending(f => f, StringComparer.Ordinal).Skip(Math.Max(1, keep)))
            File.Delete(old);
        return destination;
    }

    public static string? NStr(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    public static long? NLong(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt64(i);
}
