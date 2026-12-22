namespace Classroom.Manager;

public sealed partial class ClassroomStore
{
    public int PurgePolicyRevisions(long cutoff)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            DELETE FROM policy_revisions
            WHERE created_at<@cutoff
              AND revision<>(SELECT current_revision FROM policies p WHERE p.id=policy_revisions.policy_id)
            """;
        cmd.Parameters.AddWithValue("@cutoff", cutoff);
        return cmd.ExecuteNonQuery();
    }

    public (int Batches, int Commands) PurgeCommandHistory(long cutoff)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var ids = new List<string>();
        using (var select = c.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = """
                SELECT b.id FROM command_batches b
                WHERE b.completed_at IS NOT NULL AND b.completed_at<@cutoff
                  AND NOT EXISTS(SELECT 1 FROM commands c WHERE c.batch_id=b.id AND c.status NOT IN
                    ('succeeded','failed','timed_out','cancelled','expired'))
                ORDER BY b.completed_at LIMIT 500
                """;
            select.Parameters.AddWithValue("@cutoff", cutoff);
            using var r = select.ExecuteReader();
            while (r.Read()) ids.Add(r.GetString(0));
        }
        var commandCount = 0;
        foreach (var batchId in ids)
        {
            using (var detach = c.CreateCommand())
            {
                detach.Transaction = tx;
                detach.CommandText = "UPDATE commands SET retry_of=NULL WHERE retry_of IN(SELECT id FROM commands WHERE batch_id=@b)";
                detach.Parameters.AddWithValue("@b", batchId);
                detach.ExecuteNonQuery();
            }
            using (var transitions = c.CreateCommand())
            {
                transitions.Transaction = tx;
                transitions.CommandText = "DELETE FROM command_transitions WHERE command_id IN(SELECT id FROM commands WHERE batch_id=@b)";
                transitions.Parameters.AddWithValue("@b", batchId);
                transitions.ExecuteNonQuery();
            }
            using (var commands = c.CreateCommand())
            {
                commands.Transaction = tx;
                commands.CommandText = "DELETE FROM commands WHERE batch_id=@b";
                commands.Parameters.AddWithValue("@b", batchId);
                commandCount += commands.ExecuteNonQuery();
            }
            using (var batch = c.CreateCommand())
            {
                batch.Transaction = tx;
                batch.CommandText = "DELETE FROM command_batches WHERE id=@b";
                batch.Parameters.AddWithValue("@b", batchId);
                batch.ExecuteNonQuery();
            }
        }
        tx.Commit();
        return (ids.Count, commandCount);
    }

    public (int Events, int Diagnostics) PurgeEvents(long cutoff)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        int events, diag;
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM events WHERE at<@cutoff";
            cmd.Parameters.AddWithValue("@cutoff", cutoff);
            events = cmd.ExecuteNonQuery();
        }
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM diagnostic_events WHERE occurred_at<@cutoff";
            cmd.Parameters.AddWithValue("@cutoff", cutoff);
            diag = cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return (events, diag);
    }

    public int PurgeAudit(long cutoff)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM audit_logs WHERE at<@cutoff";
        cmd.Parameters.AddWithValue("@cutoff", cutoff);
        return cmd.ExecuteNonQuery();
    }

    public int PurgeFileTransfers(long cutoff)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            DELETE FROM file_transfers
            WHERE updated_at<@cutoff AND status IN('completed','failed','expired','cancelled')
            """;
        cmd.Parameters.AddWithValue("@cutoff", cutoff);
        return cmd.ExecuteNonQuery();
    }
}
