using Microsoft.Data.Sqlite;

namespace Classroom.Manager;

public sealed partial class ClassroomStore
{
    public int CountUserPolicyReferences(string userId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT
                (SELECT COUNT(*) FROM policies WHERE author_id=@u) +
                (SELECT COUNT(*) FROM policy_revisions WHERE created_by=@u) +
                (SELECT COUNT(*) FROM policy_assignments WHERE created_by=@u)
            """;
        cmd.Parameters.AddWithValue("@u", userId);
        return Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
    }

    public void PurgeClassroom(string classroomId)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var workstations = """
            SELECT id FROM workstations WHERE classroom_id=@id
            """;
        Execute(c, tx,
            $"UPDATE commands SET retry_of=NULL WHERE retry_of IN (SELECT id FROM commands WHERE workstation_id IN ({workstations}))",
            ("@id", classroomId));
        Execute(c, tx,
            $"DELETE FROM command_transitions WHERE command_id IN (SELECT id FROM commands WHERE workstation_id IN ({workstations}))",
            ("@id", classroomId));
        Execute(c, tx, $"DELETE FROM commands WHERE workstation_id IN ({workstations})", ("@id", classroomId));
        Execute(c, tx, $"DELETE FROM delivery_targets WHERE workstation_id IN ({workstations})", ("@id", classroomId));
        Execute(c, tx,
            $"DELETE FROM policy_assignments WHERE target_type='workstation' AND target_id IN ({workstations})",
            ("@id", classroomId));
        Execute(c, tx, $"DELETE FROM workstation_policy_states WHERE workstation_id IN ({workstations})",
            ("@id", classroomId));
        Execute(c, tx, $"DELETE FROM inventory_snapshots WHERE workstation_id IN ({workstations})",
            ("@id", classroomId));
        Execute(c, tx, $"DELETE FROM diagnostic_events WHERE workstation_id IN ({workstations})",
            ("@id", classroomId));
        Execute(c, tx,
            $"DELETE FROM file_transfers WHERE sender_workstation_id IN ({workstations}) OR recipient_workstation_id IN ({workstations})",
            ("@id", classroomId));
        Execute(c, tx, $"DELETE FROM help_requests WHERE workstation_id IN ({workstations})", ("@id", classroomId));
        Execute(c, tx,
            $"DELETE FROM sessions WHERE subject_type='workstation' AND subject_id IN ({workstations})",
            ("@id", classroomId));
        Execute(c, tx, $"DELETE FROM workstation_modules WHERE workstation_id IN ({workstations})",
            ("@id", classroomId));
        Execute(c, tx, "DELETE FROM workstations WHERE classroom_id=@id", ("@id", classroomId));
        Execute(c, tx, "DELETE FROM user_classrooms WHERE classroom_id=@id", ("@id", classroomId));
        Execute(c, tx, "DELETE FROM classroom_leases WHERE classroom_id=@id", ("@id", classroomId));
        Execute(c, tx, "DELETE FROM classroom_revisions WHERE classroom_id=@id", ("@id", classroomId));
        Execute(c, tx, "DELETE FROM registration_keys WHERE classroom_id=@id", ("@id", classroomId));
        Execute(c, tx,
            "DELETE FROM policy_assignments WHERE target_type='classroom' AND target_id=@id",
            ("@id", classroomId));
        Execute(c, tx, "DELETE FROM classrooms WHERE id=@id", ("@id", classroomId));
        tx.Commit();
    }

    public void PurgeUser(string userId, string actorId, long now)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();

        Execute(c, tx, "DELETE FROM sessions WHERE subject_type='user' AND subject_id=@u", ("@u", userId));
        Execute(c, tx, "DELETE FROM user_classrooms WHERE user_id=@u", ("@u", userId));
        Execute(c, tx, "UPDATE help_requests SET accepted_by=NULL WHERE accepted_by=@u", ("@u", userId));
        Execute(c, tx, "UPDATE classroom_revisions SET created_by=NULL WHERE created_by=@u", ("@u", userId));
        Execute(c, tx, "DELETE FROM registration_keys WHERE created_by=@u", ("@u", userId));

        var leases = SelectStrings(c, tx,
            "SELECT classroom_id || '|' || holder_id FROM classroom_leases WHERE holder_id=@u", ("@u", userId));
        foreach (var lease in leases)
        {
            var parts = lease.Split('|', 2);
            Execute(c, tx,
                "INSERT INTO lease_history(classroom_id,holder_id,action,at,actor_id,detail_json) " +
                "VALUES(@r,@h,'user_purged',@at,@a,'{}')",
                ("@r", parts[0]), ("@h", parts.Length > 1 ? parts[1] : userId), ("@at", now), ("@a", actorId));
        }
        Execute(c, tx, "DELETE FROM classroom_leases WHERE holder_id=@u", ("@u", userId));

        foreach (var batchId in SelectStrings(c, tx,
                     "SELECT id FROM command_batches WHERE initiator_id=@u", ("@u", userId)))
        {
            Execute(c, tx,
                "UPDATE commands SET retry_of=NULL WHERE retry_of IN(SELECT id FROM commands WHERE batch_id=@b)",
                ("@b", batchId));
            Execute(c, tx,
                "DELETE FROM command_transitions WHERE command_id IN(SELECT id FROM commands WHERE batch_id=@b)",
                ("@b", batchId));
            Execute(c, tx, "DELETE FROM commands WHERE batch_id=@b", ("@b", batchId));
            Execute(c, tx, "DELETE FROM command_batches WHERE id=@b", ("@b", batchId));
        }

        Execute(c, tx,
            "UPDATE deliveries SET retry_of=NULL WHERE retry_of IN(SELECT id FROM deliveries WHERE initiator_id=@u)",
            ("@u", userId));
        Execute(c, tx,
            "DELETE FROM delivery_targets WHERE delivery_id IN(SELECT id FROM deliveries WHERE initiator_id=@u)",
            ("@u", userId));
        Execute(c, tx, "DELETE FROM deliveries WHERE initiator_id=@u", ("@u", userId));
        Execute(c, tx,
            "DELETE FROM staff_transfers WHERE sender_user_id=@u OR recipient_user_id=@u", ("@u", userId));
        Execute(c, tx, "DELETE FROM users WHERE id=@u", ("@u", userId));
        tx.Commit();
    }

    private static int Execute(SqliteConnection connection, SqliteTransaction transaction, string sql,
        params (string Name, object Value)[] parameters)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        return cmd.ExecuteNonQuery();
    }

    private static List<string> SelectStrings(SqliteConnection connection, SqliteTransaction transaction, string sql,
        params (string Name, object Value)[] parameters)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        using var reader = cmd.ExecuteReader();
        var result = new List<string>();
        while (reader.Read()) result.Add(reader.GetString(0));
        return result;
    }
}
