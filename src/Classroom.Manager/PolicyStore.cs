using Microsoft.Data.Sqlite;

namespace Classroom.Manager;

public sealed partial class ClassroomStore
{
    private const string PolicyColumns = "id,type,name,description,author_id,current_revision,created_at,updated_at,deleted_at,version";

    private static PolicyRecord ReadPolicy(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt32(5),
        r.GetInt64(6), r.GetInt64(7), NLong(r, 8), r.GetInt32(9));

    public PolicyRecord? GetPolicy(string id)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {PolicyColumns} FROM policies WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadPolicy(r) : null;
    }

    public IReadOnlyList<PolicyRecord> ListPolicies(bool includeDeleted = false)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {PolicyColumns} FROM policies {(includeDeleted ? "" : "WHERE deleted_at IS NULL")} ORDER BY updated_at DESC";
        using var r = cmd.ExecuteReader();
        var list = new List<PolicyRecord>();
        while (r.Read()) list.Add(ReadPolicy(r));
        return list;
    }

    public void InsertPolicy(PolicyRecord p, PolicyRevisionRecord rev)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO policies(id,type,name,description,author_id,current_revision,created_at,updated_at,deleted_at,version)
                VALUES(@id,@type,@n,@d,@a,@rev,@ca,@ua,@del,@v)
                """;
            AddPolicy(cmd, p);
            cmd.ExecuteNonQuery();
        }
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO policy_revisions(id,policy_id,revision,schema_version,parameters_json,sha256,created_by,created_at)
                VALUES(@id,@p,@r,@sv,@json,@h,@by,@at)
                """;
            AddPolicyRevision(cmd, rev);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void SavePolicyWithRevision(PolicyRecord p, PolicyRevisionRecord rev)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE policies SET type=@type,name=@n,description=@d,current_revision=@rev,updated_at=@ua,
                    deleted_at=@del,version=version+1 WHERE id=@id
                """;
            AddPolicy(cmd, p);
            cmd.ExecuteNonQuery();
        }
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO policy_revisions(id,policy_id,revision,schema_version,parameters_json,sha256,created_by,created_at)
                VALUES(@id,@p,@r,@sv,@json,@h,@by,@at)
                """;
            AddPolicyRevision(cmd, rev);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void SavePolicy(PolicyRecord p)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            UPDATE policies SET type=@type,name=@n,description=@d,current_revision=@rev,updated_at=@ua,
                deleted_at=@del,version=version+1 WHERE id=@id
            """;
        AddPolicy(cmd, p);
        cmd.ExecuteNonQuery();
    }

    private static void AddPolicy(SqliteCommand cmd, PolicyRecord p)
    {
        cmd.Parameters.AddWithValue("@id", p.Id);
        cmd.Parameters.AddWithValue("@type", p.Type);
        cmd.Parameters.AddWithValue("@n", p.Name);
        cmd.Parameters.AddWithValue("@d", p.Description);
        cmd.Parameters.AddWithValue("@a", p.AuthorId);
        cmd.Parameters.AddWithValue("@rev", p.CurrentRevision);
        cmd.Parameters.AddWithValue("@ca", p.CreatedAt);
        cmd.Parameters.AddWithValue("@ua", p.UpdatedAt);
        cmd.Parameters.AddWithValue("@del", (object?)p.DeletedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@v", p.Version);
    }

    private static void AddPolicyRevision(SqliteCommand cmd, PolicyRevisionRecord r)
    {
        cmd.Parameters.AddWithValue("@id", r.Id);
        cmd.Parameters.AddWithValue("@p", r.PolicyId);
        cmd.Parameters.AddWithValue("@r", r.Revision);
        cmd.Parameters.AddWithValue("@sv", r.SchemaVersion);
        cmd.Parameters.AddWithValue("@json", r.ParametersJson);
        cmd.Parameters.AddWithValue("@h", r.Sha256);
        cmd.Parameters.AddWithValue("@by", r.CreatedBy);
        cmd.Parameters.AddWithValue("@at", r.CreatedAt);
    }

    private static PolicyRevisionRecord ReadPolicyRevision(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3), r.GetString(4), r.GetString(5),
        r.GetString(6), r.GetInt64(7));

    private const string PolicyRevisionColumns = "id,policy_id,revision,schema_version,parameters_json,sha256,created_by,created_at";

    public PolicyRevisionRecord? GetPolicyRevision(string policyId, int revision)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {PolicyRevisionColumns} FROM policy_revisions WHERE policy_id=@p AND revision=@r";
        cmd.Parameters.AddWithValue("@p", policyId);
        cmd.Parameters.AddWithValue("@r", revision);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadPolicyRevision(r) : null;
    }

    public IReadOnlyList<PolicyRevisionRecord> ListPolicyRevisions(string policyId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {PolicyRevisionColumns} FROM policy_revisions WHERE policy_id=@p ORDER BY revision DESC";
        cmd.Parameters.AddWithValue("@p", policyId);
        using var r = cmd.ExecuteReader();
        var list = new List<PolicyRevisionRecord>();
        while (r.Read()) list.Add(ReadPolicyRevision(r));
        return list;
    }

    private static PolicyAssignmentRecord ReadAssignment(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4), NLong(r, 5),
        NLong(r, 6), r.GetString(7), r.GetInt64(8), NLong(r, 9));

    public IReadOnlyList<PolicyAssignmentRecord> ListAssignments(string? policyId = null, bool includeRevoked = false)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        var where = new List<string>();
        if (policyId is not null) { where.Add("policy_id=@p"); cmd.Parameters.AddWithValue("@p", policyId); }
        if (!includeRevoked) where.Add("revoked_at IS NULL");
        cmd.CommandText = $"""
            SELECT id,policy_id,target_type,target_id,priority,valid_from,expires_at,created_by,created_at,revoked_at
            FROM policy_assignments {(where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : "")}
            ORDER BY created_at DESC
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<PolicyAssignmentRecord>();
        while (r.Read()) list.Add(ReadAssignment(r));
        return list;
    }

    public void InsertAssignment(PolicyAssignmentRecord a)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO policy_assignments(id,policy_id,target_type,target_id,priority,valid_from,expires_at,created_by,created_at,revoked_at)
            VALUES(@id,@p,@tt,@ti,@pr,@vf,@ea,@by,@ca,@rev)
            """;
        cmd.Parameters.AddWithValue("@id", a.Id);
        cmd.Parameters.AddWithValue("@p", a.PolicyId);
        cmd.Parameters.AddWithValue("@tt", a.TargetType);
        cmd.Parameters.AddWithValue("@ti", a.TargetId);
        cmd.Parameters.AddWithValue("@pr", a.Priority);
        cmd.Parameters.AddWithValue("@vf", (object?)a.ValidFrom ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ea", (object?)a.ExpiresAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@by", a.CreatedBy);
        cmd.Parameters.AddWithValue("@ca", a.CreatedAt);
        cmd.Parameters.AddWithValue("@rev", (object?)a.RevokedAt ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public bool RevokeAssignment(string id, long now)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE policy_assignments SET revoked_at=@now WHERE id=@id AND revoked_at IS NULL";
        cmd.Parameters.AddWithValue("@now", now);
        cmd.Parameters.AddWithValue("@id", id);
        return cmd.ExecuteNonQuery() == 1;
    }

    public IReadOnlyList<PolicyCandidate> GetEffectivePolicyCandidates(long now)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT p.id,p.type,a.target_type,a.target_id,a.priority,a.valid_from,a.expires_at,
                   r.parameters_json,r.sha256,p.updated_at
            FROM policy_assignments a
            JOIN policies p ON p.id=a.policy_id
            JOIN policy_revisions r ON r.policy_id=p.id AND r.revision=p.current_revision
            WHERE a.revoked_at IS NULL AND p.deleted_at IS NULL
              AND (a.valid_from IS NULL OR a.valid_from<=@now)
              AND (a.expires_at IS NULL OR a.expires_at>@now)
            ORDER BY p.type,a.priority DESC,a.created_at,p.id
            """;
        cmd.Parameters.AddWithValue("@now", now);
        using var r = cmd.ExecuteReader();
        var list = new List<PolicyCandidate>();
        while (r.Read())
            list.Add(new PolicyCandidate(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
                r.GetInt32(4), NLong(r, 5), NLong(r, 6), r.GetString(7), r.GetString(8), r.GetInt64(9)));
        return list;
    }

    private static PolicyStateRecord ReadPolicyState(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), NStr(r, 4), NStr(r, 5),
        r.GetString(6), NStr(r, 7), r.GetInt64(8), NLong(r, 9));

    private const string PolicyStateColumns =
        "workstation_id,policy_type,desired_json,desired_hash,reported_json,reported_hash,status,error,desired_at,reported_at";

    public IReadOnlyList<PolicyStateRecord> ListPolicyStates(string workstationId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {PolicyStateColumns} FROM workstation_policy_states WHERE workstation_id=@w ORDER BY policy_type";
        cmd.Parameters.AddWithValue("@w", workstationId);
        using var r = cmd.ExecuteReader();
        var list = new List<PolicyStateRecord>();
        while (r.Read()) list.Add(ReadPolicyState(r));
        return list;
    }

    public PolicyStateRecord? GetPolicyState(string workstationId, string policyType)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {PolicyStateColumns} FROM workstation_policy_states WHERE workstation_id=@w AND policy_type=@t";
        cmd.Parameters.AddWithValue("@w", workstationId);
        cmd.Parameters.AddWithValue("@t", policyType);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadPolicyState(r) : null;
    }

    public void SavePolicyDesired(string workstationId, string policyType, string desiredJson,
        string desiredHash, string status, long now)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO workstation_policy_states(workstation_id,policy_type,desired_json,desired_hash,status,error,desired_at)
            VALUES(@w,@t,@j,@h,@s,NULL,@now)
            ON CONFLICT(workstation_id,policy_type) DO UPDATE SET desired_json=excluded.desired_json,
                desired_hash=excluded.desired_hash,status=excluded.status,error=NULL,desired_at=excluded.desired_at
            """;
        cmd.Parameters.AddWithValue("@w", workstationId);
        cmd.Parameters.AddWithValue("@t", policyType);
        cmd.Parameters.AddWithValue("@j", desiredJson);
        cmd.Parameters.AddWithValue("@h", desiredHash);
        cmd.Parameters.AddWithValue("@s", status);
        cmd.Parameters.AddWithValue("@now", now);
        cmd.ExecuteNonQuery();
    }

    public bool SavePolicyReport(string workstationId, string policyType, string desiredHash,
        string reportedJson, string reportedHash, string status, string? error, long now)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            UPDATE workstation_policy_states SET reported_json=@rj,reported_hash=@rh,status=@s,error=@e,
                reported_at=@now
            WHERE workstation_id=@w AND policy_type=@t AND desired_hash=@dh
            """;
        cmd.Parameters.AddWithValue("@rj", reportedJson);
        cmd.Parameters.AddWithValue("@rh", reportedHash);
        cmd.Parameters.AddWithValue("@s", status);
        cmd.Parameters.AddWithValue("@e", (object?)error ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@now", now);
        cmd.Parameters.AddWithValue("@w", workstationId);
        cmd.Parameters.AddWithValue("@t", policyType);
        cmd.Parameters.AddWithValue("@dh", desiredHash);
        return cmd.ExecuteNonQuery() == 1;
    }
}
