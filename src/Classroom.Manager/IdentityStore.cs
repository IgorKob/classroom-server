using Microsoft.Data.Sqlite;

namespace Classroom.Manager;

public sealed partial class ClassroomStore
{
    private const string UserColumns =
        "id,username,display_name,role,status,password_hash,created_at,updated_at,last_login_at,deleted_at,version";

    private static UserRecord ReadUser(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
        r.GetInt64(6), r.GetInt64(7), NLong(r, 8), NLong(r, 9), r.GetInt32(10));

    public int CountUsers()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM users WHERE deleted_at IS NULL";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public UserRecord? GetUserById(string id)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {UserColumns} FROM users WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadUser(r) : null;
    }

    public UserRecord? GetUserByUsername(string username)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {UserColumns} FROM users WHERE username=@u AND deleted_at IS NULL";
        cmd.Parameters.AddWithValue("@u", username);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadUser(r) : null;
    }

    public IReadOnlyList<UserRecord> ListUsers(bool includeDeleted = false)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {UserColumns} FROM users {(includeDeleted ? "" : "WHERE deleted_at IS NULL")} ORDER BY created_at";
        using var r = cmd.ExecuteReader();
        var result = new List<UserRecord>();
        while (r.Read()) result.Add(ReadUser(r));
        return result;
    }

    public void InsertUser(UserRecord u)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO users(id,username,display_name,role,status,password_hash,created_at,updated_at,
                              last_login_at,deleted_at,version)
            VALUES(@id,@u,@d,@r,@s,@p,@ca,@ua,@ll,@del,@v);
            """;
        AddUser(cmd, u);
        cmd.ExecuteNonQuery();
    }

    public void UpdateUser(UserRecord u)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            UPDATE users SET username=@u,display_name=@d,role=@r,status=@s,password_hash=@p,
                updated_at=@ua,last_login_at=@ll,deleted_at=@del,version=version+1 WHERE id=@id
            """;
        AddUser(cmd, u);
        cmd.ExecuteNonQuery();
    }

    private static void AddUser(SqliteCommand cmd, UserRecord u)
    {
        cmd.Parameters.AddWithValue("@id", u.Id);
        cmd.Parameters.AddWithValue("@u", u.Username);
        cmd.Parameters.AddWithValue("@d", u.DisplayName);
        cmd.Parameters.AddWithValue("@r", u.Role);
        cmd.Parameters.AddWithValue("@s", u.Status);
        cmd.Parameters.AddWithValue("@p", u.PasswordHash);
        cmd.Parameters.AddWithValue("@ca", u.CreatedAt);
        cmd.Parameters.AddWithValue("@ua", u.UpdatedAt);
        cmd.Parameters.AddWithValue("@ll", (object?)u.LastLoginAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@del", (object?)u.DeletedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@v", u.Version);
    }

    public void SetUserClassrooms(string userId, IEnumerable<string> classroomIds)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        using (var del = c.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM user_classrooms WHERE user_id=@u";
            del.Parameters.AddWithValue("@u", userId);
            del.ExecuteNonQuery();
        }
        foreach (var classroomId in classroomIds.Distinct(StringComparer.Ordinal))
        {
            using var ins = c.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT OR IGNORE INTO user_classrooms(user_id,classroom_id) VALUES(@u,@c)";
            ins.Parameters.AddWithValue("@u", userId);
            ins.Parameters.AddWithValue("@c", classroomId);
            ins.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public IReadOnlyList<string> GetUserClassroomIds(string userId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT classroom_id FROM user_classrooms WHERE user_id=@u ORDER BY classroom_id";
        cmd.Parameters.AddWithValue("@u", userId);
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    public void RemoveClassroomAssignments(string classroomId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM user_classrooms WHERE classroom_id=@c";
        cmd.Parameters.AddWithValue("@c", classroomId);
        cmd.ExecuteNonQuery();
    }

    private static SessionRecord ReadSession(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), NStr(r, 3), r.GetInt64(4), r.GetInt64(5),
        NLong(r, 6), r.GetInt64(7), NStr(r, 8), NStr(r, 9));

    public SessionRecord InsertSession(string id, string userId, string tokenHash, string refreshHash,
        long createdAt, long expiresAt, string? ip, string? clientVersion)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO sessions(id,subject_type,subject_id,token_hash,refresh_hash,created_at,
                expires_at,last_seen_at,revoked_at,ip,client_version)
            VALUES(@id,'user',@uid,@th,@rh,@ca,@ea,@ca,NULL,@ip,@cv);
            """;
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@uid", userId);
        cmd.Parameters.AddWithValue("@th", tokenHash);
        cmd.Parameters.AddWithValue("@rh", refreshHash);
        cmd.Parameters.AddWithValue("@ca", createdAt);
        cmd.Parameters.AddWithValue("@ea", expiresAt);
        cmd.Parameters.AddWithValue("@ip", (object?)ip ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@cv", (object?)clientVersion ?? DBNull.Value);
        cmd.ExecuteNonQuery();
        return new SessionRecord(id, userId, tokenHash, refreshHash, createdAt, expiresAt, null, createdAt, ip, clientVersion);
    }

    public SessionRecord? GetSessionByTokenHash(string tokenHash)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT id,subject_id,token_hash,refresh_hash,created_at,expires_at,revoked_at,last_seen_at,ip,client_version
            FROM sessions WHERE subject_type='user' AND token_hash=@h
            """;
        cmd.Parameters.AddWithValue("@h", tokenHash);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadSession(r) : null;
    }

    public SessionRecord? GetSessionByRefreshHash(string refreshHash)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT id,subject_id,token_hash,refresh_hash,created_at,expires_at,revoked_at,last_seen_at,ip,client_version
            FROM sessions WHERE subject_type='user' AND refresh_hash=@h
            """;
        cmd.Parameters.AddWithValue("@h", refreshHash);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadSession(r) : null;
    }

    public void TouchSession(string id, long now)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE sessions SET last_seen_at=@now WHERE id=@id";
        cmd.Parameters.AddWithValue("@now", now);
        cmd.Parameters.AddWithValue("@id", id);
        cmd.ExecuteNonQuery();
    }

    public void RotateSession(string id, string tokenHash, string refreshHash, long expiresAt, long now)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            UPDATE sessions SET token_hash=@th,refresh_hash=@rh,expires_at=@ea,last_seen_at=@now
            WHERE id=@id AND revoked_at IS NULL
            """;
        cmd.Parameters.AddWithValue("@th", tokenHash);
        cmd.Parameters.AddWithValue("@rh", refreshHash);
        cmd.Parameters.AddWithValue("@ea", expiresAt);
        cmd.Parameters.AddWithValue("@now", now);
        cmd.Parameters.AddWithValue("@id", id);
        cmd.ExecuteNonQuery();
    }

    public void RevokeSession(string id, long now)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE sessions SET revoked_at=@now WHERE id=@id AND revoked_at IS NULL";
        cmd.Parameters.AddWithValue("@now", now);
        cmd.Parameters.AddWithValue("@id", id);
        cmd.ExecuteNonQuery();
    }

    public void RevokeUserSessions(string userId, long now)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE sessions SET revoked_at=@now WHERE subject_type='user' AND subject_id=@u AND revoked_at IS NULL";
        cmd.Parameters.AddWithValue("@now", now);
        cmd.Parameters.AddWithValue("@u", userId);
        cmd.ExecuteNonQuery();
    }

    private const string WorkstationColumns =
        "id,name,display_name,classroom_id,registration_status,admin_status,token_hash,registration_method," +
        "client_version,os_info,ip_address,registered_at,last_seen_at,last_availability,created_at,updated_at,deleted_at,version";

    private static WorkstationRecord ReadWorkstation(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), NStr(r, 3), r.GetString(4), r.GetString(5),
        NStr(r, 6), r.GetString(7), NStr(r, 8), NStr(r, 9), NStr(r, 10), r.GetInt64(11), NLong(r, 12),
        r.GetString(13), r.GetInt64(14), r.GetInt64(15), NLong(r, 16), r.GetInt32(17));

    public WorkstationRecord? GetWorkstationById(string id)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {WorkstationColumns} FROM workstations WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadWorkstation(r) : null;
    }

    public WorkstationRecord? GetWorkstationByTokenHash(string tokenHash)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {WorkstationColumns} FROM workstations WHERE token_hash=@h";
        cmd.Parameters.AddWithValue("@h", tokenHash);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadWorkstation(r) : null;
    }

    public IReadOnlyList<WorkstationRecord> ListWorkstations(bool includeDeleted = false)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {WorkstationColumns} FROM workstations {(includeDeleted ? "" : "WHERE deleted_at IS NULL")} ORDER BY created_at";
        using var r = cmd.ExecuteReader();
        var list = new List<WorkstationRecord>();
        while (r.Read()) list.Add(ReadWorkstation(r));
        return list;
    }

    public void InsertWorkstation(WorkstationRecord w)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO workstations(id,name,display_name,classroom_id,registration_status,admin_status,token_hash,
                registration_method,client_version,os_info,ip_address,registered_at,last_seen_at,last_availability,
                created_at,updated_at,deleted_at,version)
            VALUES(@id,@n,@dn,@cls,@rs,@as,@th,@rm,@cv,@os,@ip,@ra,@ls,@la,@ca,@ua,@del,@v);
            """;
        AddWorkstation(cmd, w);
        cmd.ExecuteNonQuery();
    }

    public void UpdateWorkstation(WorkstationRecord w)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            UPDATE workstations SET name=@n,display_name=@dn,classroom_id=@cls,registration_status=@rs,
                admin_status=@as,token_hash=@th,registration_method=@rm,client_version=@cv,os_info=@os,
                ip_address=@ip,last_seen_at=@ls,last_availability=@la,updated_at=@ua,deleted_at=@del,
                version=version+1 WHERE id=@id
            """;
        AddWorkstation(cmd, w);
        cmd.ExecuteNonQuery();
    }

    public bool TryClaimWorkstation(string id, string classroomId, long now)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            UPDATE workstations SET classroom_id=@classroom, registration_status='active', updated_at=@now,
                version=version+1
            WHERE id=@id AND deleted_at IS NULL AND registration_status='pending' AND admin_status='active'
            """;
        cmd.Parameters.AddWithValue("@classroom", classroomId);
        cmd.Parameters.AddWithValue("@now", now);
        cmd.Parameters.AddWithValue("@id", id);
        return cmd.ExecuteNonQuery() == 1;
    }

    private static void AddWorkstation(SqliteCommand cmd, WorkstationRecord w)
    {
        cmd.Parameters.AddWithValue("@id", w.Id);
        cmd.Parameters.AddWithValue("@n", w.Name);
        cmd.Parameters.AddWithValue("@dn", w.DisplayName);
        cmd.Parameters.AddWithValue("@cls", (object?)w.ClassroomId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@rs", w.RegistrationStatus);
        cmd.Parameters.AddWithValue("@as", w.AdminStatus);
        cmd.Parameters.AddWithValue("@th", (object?)w.TokenHash ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@rm", w.RegistrationMethod);
        cmd.Parameters.AddWithValue("@cv", (object?)w.ClientVersion ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@os", (object?)w.OsInfo ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ip", (object?)w.IpAddress ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ra", w.RegisteredAt);
        cmd.Parameters.AddWithValue("@ls", (object?)w.LastSeenAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@la", w.LastAvailability);
        cmd.Parameters.AddWithValue("@ca", w.CreatedAt);
        cmd.Parameters.AddWithValue("@ua", w.UpdatedAt);
        cmd.Parameters.AddWithValue("@del", (object?)w.DeletedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@v", w.Version);
    }

    public void TouchWorkstation(string id, long now, string? ip)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE workstations SET last_seen_at=@now,ip_address=COALESCE(@ip,ip_address) WHERE id=@id";
        cmd.Parameters.AddWithValue("@now", now);
        cmd.Parameters.AddWithValue("@ip", (object?)ip ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@id", id);
        cmd.ExecuteNonQuery();
    }

    public void SetWorkstationAvailability(string id, string availability, long? lastSeen = null)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            UPDATE workstations SET last_availability=@a,last_seen_at=COALESCE(@ls,last_seen_at),updated_at=@now
            WHERE id=@id
            """;
        cmd.Parameters.AddWithValue("@a", availability);
        cmd.Parameters.AddWithValue("@ls", (object?)lastSeen ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@now", lastSeen ?? Now());
        cmd.Parameters.AddWithValue("@id", id);
        cmd.ExecuteNonQuery();
    }

    public void ResetWorkstationAvailability()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE workstations SET last_availability='offline' WHERE registration_status='active' AND last_availability<>'offline'";
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<WorkstationModuleRecord> GetModules(string workstationId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT workstation_id,module,version,capabilities_json,reported_at FROM workstation_modules WHERE workstation_id=@w ORDER BY module";
        cmd.Parameters.AddWithValue("@w", workstationId);
        using var r = cmd.ExecuteReader();
        var list = new List<WorkstationModuleRecord>();
        while (r.Read())
            list.Add(new WorkstationModuleRecord(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4)));
        return list;
    }

    public void ReplaceModules(string workstationId, IEnumerable<WorkstationModuleRecord> modules)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        using (var del = c.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM workstation_modules WHERE workstation_id=@w";
            del.Parameters.AddWithValue("@w", workstationId);
            del.ExecuteNonQuery();
        }
        foreach (var m in modules)
        {
            using var ins = c.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT OR REPLACE INTO workstation_modules(workstation_id,module,version,capabilities_json,reported_at)
                VALUES(@w,@m,@v,@cap,@at)
                """;
            ins.Parameters.AddWithValue("@w", workstationId);
            ins.Parameters.AddWithValue("@m", m.Module);
            ins.Parameters.AddWithValue("@v", m.Version);
            ins.Parameters.AddWithValue("@cap", m.CapabilitiesJson);
            ins.Parameters.AddWithValue("@at", m.ReportedAt);
            ins.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public RegistrationKeyRecord? ConsumeRegistrationKey(string keyHash, long now)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT id,key_hash,classroom_id,created_by,expires_at,max_uses,uses,revoked_at,created_at
            FROM registration_keys WHERE key_hash=@h AND revoked_at IS NULL AND expires_at>@now AND uses<max_uses
            LIMIT 1
            """;
        cmd.Parameters.AddWithValue("@h", keyHash);
        cmd.Parameters.AddWithValue("@now", now);
        RegistrationKeyRecord? key = null;
        using (var r = cmd.ExecuteReader())
        {
            if (r.Read())
                key = new RegistrationKeyRecord(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
                    r.GetInt64(4), r.GetInt32(5), r.GetInt32(6), NLong(r, 7), r.GetInt64(8));
        }
        if (key is null) return null;
        using var upd = c.CreateCommand();
        upd.Transaction = tx;
        upd.CommandText = "UPDATE registration_keys SET uses=uses+1 WHERE id=@id AND uses<max_uses";
        upd.Parameters.AddWithValue("@id", key.Id);
        if (upd.ExecuteNonQuery() != 1) return null;
        tx.Commit();
        return key with { Uses = key.Uses + 1 };
    }

    public void InsertRegistrationKey(RegistrationKeyRecord k)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO registration_keys(id,key_hash,classroom_id,created_by,expires_at,max_uses,uses,revoked_at,created_at)
            VALUES(@id,@h,@cls,@by,@ea,@max,@uses,@rev,@ca)
            """;
        cmd.Parameters.AddWithValue("@id", k.Id);
        cmd.Parameters.AddWithValue("@h", k.KeyHash);
        cmd.Parameters.AddWithValue("@cls", k.ClassroomId);
        cmd.Parameters.AddWithValue("@by", k.CreatedBy);
        cmd.Parameters.AddWithValue("@ea", k.ExpiresAt);
        cmd.Parameters.AddWithValue("@max", k.MaxUses);
        cmd.Parameters.AddWithValue("@uses", k.Uses);
        cmd.Parameters.AddWithValue("@rev", (object?)k.RevokedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ca", k.CreatedAt);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<RegistrationKeyRecord> ListRegistrationKeys()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id,key_hash,classroom_id,created_by,expires_at,max_uses,uses,revoked_at,created_at FROM registration_keys ORDER BY created_at DESC";
        using var r = cmd.ExecuteReader();
        var list = new List<RegistrationKeyRecord>();
        while (r.Read())
            list.Add(new RegistrationKeyRecord(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
                r.GetInt64(4), r.GetInt32(5), r.GetInt32(6), NLong(r, 7), r.GetInt64(8)));
        return list;
    }

    private const string ClassroomColumns =
        "id,name,number,width,height,layout_json,created_at,updated_at,deleted_at,version";

    private static ClassroomRecord ReadClassroom(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetDouble(3), r.GetDouble(4), r.GetString(5),
        r.GetInt64(6), r.GetInt64(7), NLong(r, 8), r.GetInt32(9));

    public ClassroomRecord? GetClassroom(string id)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {ClassroomColumns} FROM classrooms WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadClassroom(r) : null;
    }

    public IReadOnlyList<ClassroomRecord> ListClassrooms(bool includeDeleted = false)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {ClassroomColumns} FROM classrooms {(includeDeleted ? "" : "WHERE deleted_at IS NULL")} ORDER BY number,name";
        using var r = cmd.ExecuteReader();
        var list = new List<ClassroomRecord>();
        while (r.Read()) list.Add(ReadClassroom(r));
        return list;
    }

    public void InsertClassroom(ClassroomRecord x)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO classrooms(id,name,number,width,height,layout_json,created_at,updated_at,deleted_at,version)
            VALUES(@id,@n,@no,@w,@h,@l,@ca,@ua,@del,@v)
            """;
        AddClassroom(cmd, x);
        cmd.ExecuteNonQuery();
    }

    public void UpdateClassroom(ClassroomRecord x)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            UPDATE classrooms SET name=@n,number=@no,width=@w,height=@h,layout_json=@l,
                updated_at=@ua,deleted_at=@del,version=version+1 WHERE id=@id
            """;
        AddClassroom(cmd, x);
        cmd.ExecuteNonQuery();
    }

    public ClassroomRecord? SaveClassroomLayout(string id, long expectedVersion, string layoutJson,
        string revisionId, string actorId, long now)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE classrooms SET layout_json=@layout,updated_at=@now,version=version+1
                WHERE id=@id AND version=@version AND deleted_at IS NULL
                """;
            cmd.Parameters.AddWithValue("@layout", layoutJson);
            cmd.Parameters.AddWithValue("@now", now);
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@version", expectedVersion);
            if (cmd.ExecuteNonQuery() != 1) return null;
        }
        using (var revision = c.CreateCommand())
        {
            revision.Transaction = tx;
            revision.CommandText = """
                INSERT INTO classroom_revisions(id,classroom_id,revision,layout_json,created_by,created_at)
                VALUES(@id,@room,@version,@layout,@actor,@now)
                """;
            revision.Parameters.AddWithValue("@id", revisionId);
            revision.Parameters.AddWithValue("@room", id);
            revision.Parameters.AddWithValue("@version", expectedVersion + 1);
            revision.Parameters.AddWithValue("@layout", layoutJson);
            revision.Parameters.AddWithValue("@actor", actorId);
            revision.Parameters.AddWithValue("@now", now);
            revision.ExecuteNonQuery();
        }
        tx.Commit();
        using var read = c.CreateCommand();
        read.CommandText = $"SELECT {ClassroomColumns} FROM classrooms WHERE id=@id";
        read.Parameters.AddWithValue("@id", id);
        using var r = read.ExecuteReader();
        return r.Read() ? ReadClassroom(r) : null;
    }

    private static void AddClassroom(SqliteCommand cmd, ClassroomRecord x)
    {
        cmd.Parameters.AddWithValue("@id", x.Id);
        cmd.Parameters.AddWithValue("@n", x.Name);
        cmd.Parameters.AddWithValue("@no", x.Number);
        cmd.Parameters.AddWithValue("@w", x.Width);
        cmd.Parameters.AddWithValue("@h", x.Height);
        cmd.Parameters.AddWithValue("@l", x.LayoutJson);
        cmd.Parameters.AddWithValue("@ca", x.CreatedAt);
        cmd.Parameters.AddWithValue("@ua", x.UpdatedAt);
        cmd.Parameters.AddWithValue("@del", (object?)x.DeletedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@v", x.Version);
    }

    public void AddClassroomRevision(string id, string classroomId, int revision, string layoutJson, string userId, long at)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO classroom_revisions(id,classroom_id,revision,layout_json,created_by,created_at) VALUES(@id,@c,@r,@l,@u,@at)";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@c", classroomId);
        cmd.Parameters.AddWithValue("@r", revision);
        cmd.Parameters.AddWithValue("@l", layoutJson);
        cmd.Parameters.AddWithValue("@u", userId);
        cmd.Parameters.AddWithValue("@at", at);
        cmd.ExecuteNonQuery();
    }

    public LeaseRecord? GetLease(string classroomId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT classroom_id,holder_id,acquired_at,renewed_at,expires_at FROM classroom_leases WHERE classroom_id=@c";
        cmd.Parameters.AddWithValue("@c", classroomId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? new LeaseRecord(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4)) : null;
    }

    public IReadOnlyList<LeaseRecord> ListLeases()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT classroom_id,holder_id,acquired_at,renewed_at,expires_at FROM classroom_leases";
        using var r = cmd.ExecuteReader();
        var list = new List<LeaseRecord>();
        while (r.Read())
            list.Add(new LeaseRecord(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4)));
        return list;
    }

    public LeaseRecord? TryAcquireLease(string classroomId, string holderId, long now, long expiresAt)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        LeaseRecord? current = null;
        using (var read = c.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT classroom_id,holder_id,acquired_at,renewed_at,expires_at FROM classroom_leases WHERE classroom_id=@c";
            read.Parameters.AddWithValue("@c", classroomId);
            using var r = read.ExecuteReader();
            if (r.Read()) current = new LeaseRecord(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4));
        }
        if (current is not null && current.ExpiresAt > now && current.HolderId != holderId) return null;
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO classroom_leases(classroom_id,holder_id,acquired_at,renewed_at,expires_at)
            VALUES(@c,@h,@now,@now,@ea)
            ON CONFLICT(classroom_id) DO UPDATE SET holder_id=excluded.holder_id,
                acquired_at=CASE WHEN classroom_leases.holder_id=excluded.holder_id THEN classroom_leases.acquired_at ELSE excluded.acquired_at END,
                renewed_at=excluded.renewed_at,expires_at=excluded.expires_at
            """;
        cmd.Parameters.AddWithValue("@c", classroomId);
        cmd.Parameters.AddWithValue("@h", holderId);
        cmd.Parameters.AddWithValue("@now", now);
        cmd.Parameters.AddWithValue("@ea", expiresAt);
        cmd.ExecuteNonQuery();
        tx.Commit();
        return new LeaseRecord(classroomId, holderId, current?.HolderId == holderId ? current.AcquiredAt : now, now, expiresAt);
    }

    public LeaseRecord? RenewLease(string classroomId, string holderId, long now, long expiresAt)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            UPDATE classroom_leases SET renewed_at=@now,expires_at=@ea
            WHERE classroom_id=@c AND holder_id=@h AND expires_at>@now
            """;
        cmd.Parameters.AddWithValue("@now", now);
        cmd.Parameters.AddWithValue("@ea", expiresAt);
        cmd.Parameters.AddWithValue("@c", classroomId);
        cmd.Parameters.AddWithValue("@h", holderId);
        if (cmd.ExecuteNonQuery() == 0) return null;
        return GetLease(classroomId);
    }

    public LeaseRecord? ReleaseLease(string classroomId, long now, string? holderId = null)
    {
        using var c = Open();
        var current = GetLease(classroomId);
        if (current is null || current.ExpiresAt <= now || (holderId is not null && current.HolderId != holderId)) return null;
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM classroom_leases WHERE classroom_id=@c" + (holderId is null ? "" : " AND holder_id=@h");
        cmd.Parameters.AddWithValue("@c", classroomId);
        if (holderId is not null) cmd.Parameters.AddWithValue("@h", holderId);
        return cmd.ExecuteNonQuery() == 1 ? current : null;
    }

    public IReadOnlyList<LeaseRecord> ClearExpiredLeases(long now)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var expired = new List<LeaseRecord>();
        using (var read = c.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT classroom_id,holder_id,acquired_at,renewed_at,expires_at FROM classroom_leases WHERE expires_at<=@now";
            read.Parameters.AddWithValue("@now", now);
            using var r = read.ExecuteReader();
            while (r.Read())
                expired.Add(new LeaseRecord(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4)));
        }
        using (var del = c.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM classroom_leases WHERE expires_at<=@now";
            del.Parameters.AddWithValue("@now", now);
            del.ExecuteNonQuery();
        }
        tx.Commit();
        return expired;
    }

    public void RecordLeaseHistory(string classroomId, string? holderId, string action, long at, string actorId, string detailJson)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO lease_history(classroom_id,holder_id,action,at,actor_id,detail_json) VALUES(@c,@h,@a,@at,@by,@d)";
        cmd.Parameters.AddWithValue("@c", classroomId);
        cmd.Parameters.AddWithValue("@h", (object?)holderId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@a", action);
        cmd.Parameters.AddWithValue("@at", at);
        cmd.Parameters.AddWithValue("@by", actorId);
        cmd.Parameters.AddWithValue("@d", detailJson);
        cmd.ExecuteNonQuery();
    }
}
