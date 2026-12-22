using Microsoft.Data.Sqlite;

namespace Classroom.Manager;

public sealed partial class ClassroomStore
{
    private const string StudentColumns =
        "id,username,display_name,status,password_hash,created_at,updated_at,last_login_at,created_by,deleted_at,version";

    private static StudentRecord ReadStudent(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
        r.GetInt64(5), r.GetInt64(6), NLong(r, 7), NStr(r, 8), NLong(r, 9), r.GetInt32(10));

    public int CountStudents()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM students WHERE deleted_at IS NULL";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public StudentRecord? GetStudentById(string id)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {StudentColumns} FROM students WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadStudent(r) : null;
    }

    public StudentRecord? GetStudentByUsername(string username)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {StudentColumns} FROM students WHERE username=@u AND deleted_at IS NULL";
        cmd.Parameters.AddWithValue("@u", username);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadStudent(r) : null;
    }

    public IReadOnlyList<StudentRecord> ListStudents(bool includeDeleted = false)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {StudentColumns} FROM students {(includeDeleted ? "" : "WHERE deleted_at IS NULL")} ORDER BY display_name COLLATE NOCASE, username COLLATE NOCASE";
        using var r = cmd.ExecuteReader();
        var result = new List<StudentRecord>();
        while (r.Read()) result.Add(ReadStudent(r));
        return result;
    }

    public IReadOnlyList<AuditRecord> ListStudentActivity(int limit = 100)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT id,at,actor_type,actor_id,actor_role,action,target_type,target_id,classroom_id,
                   result,error,correlation_id,ip,details_json
            FROM audit_logs WHERE action IN ('student.login','student.logout')
            ORDER BY id DESC LIMIT @limit
            """;
        cmd.Parameters.AddWithValue("@limit", Math.Clamp(limit, 1, 1000));
        using var r = cmd.ExecuteReader();
        var list = new List<AuditRecord>();
        while (r.Read())
            list.Add(new AuditRecord(r.GetInt64(0), r.GetInt64(1), r.GetString(2), NStr(r, 3), NStr(r, 4),
                r.GetString(5), NStr(r, 6), NStr(r, 7), NStr(r, 8), r.GetString(9), NStr(r, 10),
                NStr(r, 11), NStr(r, 12), r.GetString(13)));
        return list;
    }

    public void InsertStudent(StudentRecord s)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO students(id,username,display_name,status,password_hash,created_at,updated_at,
                                 last_login_at,created_by,deleted_at,version)
            VALUES(@id,@u,@d,@s,@p,@ca,@ua,@ll,@by,@del,@v);
            """;
        AddStudent(cmd, s);
        cmd.ExecuteNonQuery();
    }

    public void UpdateStudent(StudentRecord s)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            UPDATE students SET username=@u,display_name=@d,status=@s,password_hash=@p,
                updated_at=@ua,last_login_at=@ll,deleted_at=@del,version=version+1 WHERE id=@id
            """;
        AddStudent(cmd, s);
        cmd.ExecuteNonQuery();
    }

    private static void AddStudent(SqliteCommand cmd, StudentRecord s)
    {
        cmd.Parameters.AddWithValue("@id", s.Id);
        cmd.Parameters.AddWithValue("@u", s.Username);
        cmd.Parameters.AddWithValue("@d", s.DisplayName);
        cmd.Parameters.AddWithValue("@s", s.Status);
        cmd.Parameters.AddWithValue("@p", s.PasswordHash);
        cmd.Parameters.AddWithValue("@ca", s.CreatedAt);
        cmd.Parameters.AddWithValue("@ua", s.UpdatedAt);
        cmd.Parameters.AddWithValue("@ll", (object?)s.LastLoginAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@by", (object?)s.CreatedBy ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@del", (object?)s.DeletedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@v", s.Version);
    }

    public void InsertStudentSession(string id, string studentId, string tokenHash, long createdAt,
        long expiresAt, long lastSeenAt, string? ip, string? clientVersion)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO student_sessions(id,student_id,token_hash,created_at,expires_at,last_seen_at,ip,client_version)
            VALUES(@id,@sid,@hash,@ca,@ea,@seen,@ip,@client);
            """;
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@sid", studentId);
        cmd.Parameters.AddWithValue("@hash", tokenHash);
        cmd.Parameters.AddWithValue("@ca", createdAt);
        cmd.Parameters.AddWithValue("@ea", expiresAt);
        cmd.Parameters.AddWithValue("@seen", lastSeenAt);
        cmd.Parameters.AddWithValue("@ip", (object?)ip ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@client", (object?)clientVersion ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public StudentSessionRecord? GetStudentSessionByTokenHash(string tokenHash)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT id,student_id,token_hash,created_at,expires_at,last_seen_at,revoked_at,ip,client_version
            FROM student_sessions WHERE token_hash=@hash
            """;
        cmd.Parameters.AddWithValue("@hash", tokenHash);
        using var r = cmd.ExecuteReader();
        return r.Read()
            ? new StudentSessionRecord(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3),
                r.GetInt64(4), r.GetInt64(5), NLong(r, 6), NStr(r, 7), NStr(r, 8))
            : null;
    }

    public void TouchStudentSession(string sessionId, long now)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE student_sessions SET last_seen_at=@now WHERE id=@id";
        cmd.Parameters.AddWithValue("@now", now);
        cmd.Parameters.AddWithValue("@id", sessionId);
        cmd.ExecuteNonQuery();
    }

    public void RevokeStudentSession(string sessionId, long now)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE student_sessions SET revoked_at=@now WHERE id=@id AND revoked_at IS NULL";
        cmd.Parameters.AddWithValue("@now", now);
        cmd.Parameters.AddWithValue("@id", sessionId);
        cmd.ExecuteNonQuery();
    }

    public int RevokeStudentSessions(string studentId, long now)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE student_sessions SET revoked_at=@now WHERE student_id=@id AND revoked_at IS NULL";
        cmd.Parameters.AddWithValue("@now", now);
        cmd.Parameters.AddWithValue("@id", studentId);
        return cmd.ExecuteNonQuery();
    }

    public bool HasActiveStudentSession(string studentId, long now)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT 1 FROM student_sessions
            WHERE student_id=@id AND revoked_at IS NULL AND expires_at>@now LIMIT 1
            """;
        cmd.Parameters.AddWithValue("@id", studentId);
        cmd.Parameters.AddWithValue("@now", now);
        return cmd.ExecuteScalar() is not null;
    }
}
