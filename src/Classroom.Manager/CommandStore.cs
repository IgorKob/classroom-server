using Microsoft.Data.Sqlite;

namespace Classroom.Manager;

public sealed partial class ClassroomStore
{
    private static BatchRecord ReadBatch(SqliteDataReader r) => new()
    {
        Id = r.GetString(0), InitiatorId = r.GetString(1), Kind = r.GetString(2), IdempotencyKey = r.GetString(3),
        Mode = r.GetString(4), CreatedAt = r.GetInt64(5), ExpiresAt = r.GetInt64(6), CompletedAt = NLong(r, 7),
        Status = r.GetString(8), TargetJson = r.GetString(9), Version = r.GetInt32(10),
    };

    private const string BatchColumns = "id,initiator_id,kind,idempotency_key,mode,created_at,expires_at,completed_at,status,target_json,version";

    public BatchRecord? GetBatch(string id)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {BatchColumns} FROM command_batches WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadBatch(r) : null;
    }

    public BatchRecord? GetBatchByIdempotencyKey(string initiatorId, string key)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {BatchColumns} FROM command_batches WHERE initiator_id=@u AND idempotency_key=@k";
        cmd.Parameters.AddWithValue("@u", initiatorId);
        cmd.Parameters.AddWithValue("@k", key);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadBatch(r) : null;
    }

    public IReadOnlyList<BatchRecord> ListBatches(int limit = 100, string? initiatorId = null)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT {BatchColumns} FROM command_batches
            {(initiatorId is null ? "" : "WHERE initiator_id=@u")}
            ORDER BY created_at DESC LIMIT @limit
            """;
        cmd.Parameters.AddWithValue("@limit", Math.Clamp(limit, 1, 1000));
        if (initiatorId is not null) cmd.Parameters.AddWithValue("@u", initiatorId);
        using var r = cmd.ExecuteReader();
        var list = new List<BatchRecord>();
        while (r.Read()) list.Add(ReadBatch(r));
        return list;
    }

    public void InsertBatchWithCommands(BatchRecord b, IReadOnlyCollection<CommandRecord> commands)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO command_batches(id,initiator_id,kind,idempotency_key,mode,created_at,expires_at,
                    completed_at,status,target_json,version)
                VALUES(@id,@u,@k,@key,@m,@ca,@ea,@done,@s,@tj,@v)
                """;
            cmd.Parameters.AddWithValue("@id", b.Id);
            cmd.Parameters.AddWithValue("@u", b.InitiatorId);
            cmd.Parameters.AddWithValue("@k", b.Kind);
            cmd.Parameters.AddWithValue("@key", b.IdempotencyKey);
            cmd.Parameters.AddWithValue("@m", b.Mode);
            cmd.Parameters.AddWithValue("@ca", b.CreatedAt);
            cmd.Parameters.AddWithValue("@ea", b.ExpiresAt);
            cmd.Parameters.AddWithValue("@done", (object?)b.CompletedAt ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@s", b.Status);
            cmd.Parameters.AddWithValue("@tj", b.TargetJson);
            cmd.Parameters.AddWithValue("@v", b.Version);
            cmd.ExecuteNonQuery();
        }
        foreach (var x in commands)
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO commands(id,batch_id,workstation_id,module,action,parameters_json,mode,status,
                    issued_at,expires_at,delivered_at,acknowledged_at,started_at,completed_at,progress,result_json,
                    error_code,error_message,retry_of,attempt,updated_at,cancel_requested)
                VALUES(@id,@b,@w,@m,@a,@p,@mode,@s,@ia,@ea,@del,@ack,@st,@co,@pg,@res,@ec,@em,@ro,@at,@ua,@cr)
                """;
            AddCommandParameters(cmd, x);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static void AddCommandParameters(SqliteCommand cmd, CommandRecord x)
    {
        cmd.Parameters.AddWithValue("@id", x.Id);
        cmd.Parameters.AddWithValue("@b", x.BatchId);
        cmd.Parameters.AddWithValue("@w", x.WorkstationId);
        cmd.Parameters.AddWithValue("@m", x.Module);
        cmd.Parameters.AddWithValue("@a", x.Action);
        cmd.Parameters.AddWithValue("@p", x.ParametersJson);
        cmd.Parameters.AddWithValue("@mode", x.Mode);
        cmd.Parameters.AddWithValue("@s", x.Status);
        cmd.Parameters.AddWithValue("@ia", x.IssuedAt);
        cmd.Parameters.AddWithValue("@ea", x.ExpiresAt);
        cmd.Parameters.AddWithValue("@del", (object?)x.DeliveredAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ack", (object?)x.AcknowledgedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@st", (object?)x.StartedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@co", (object?)x.CompletedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@pg", x.Progress);
        cmd.Parameters.AddWithValue("@res", (object?)x.ResultJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ec", (object?)x.ErrorCode ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@em", (object?)x.ErrorMessage ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ro", (object?)x.RetryOf ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@at", x.Attempt);
        cmd.Parameters.AddWithValue("@ua", x.UpdatedAt);
        cmd.Parameters.AddWithValue("@cr", x.CancelRequested ? 1 : 0);
    }

    private const string CommandColumns =
        "id,batch_id,workstation_id,module,action,parameters_json,mode,status,issued_at,expires_at," +
        "delivered_at,acknowledged_at,started_at,completed_at,progress,result_json,error_code,error_message," +
        "retry_of,attempt,updated_at,cancel_requested";

    private static CommandRecord ReadCommand(SqliteDataReader r) => new()
    {
        Id = r.GetString(0), BatchId = r.GetString(1), WorkstationId = r.GetString(2), Module = r.GetString(3),
        Action = r.GetString(4), ParametersJson = r.GetString(5), Mode = r.GetString(6), Status = r.GetString(7),
        IssuedAt = r.GetInt64(8), ExpiresAt = r.GetInt64(9), DeliveredAt = NLong(r, 10), AcknowledgedAt = NLong(r, 11),
        StartedAt = NLong(r, 12), CompletedAt = NLong(r, 13), Progress = r.GetInt32(14), ResultJson = NStr(r, 15),
        ErrorCode = NStr(r, 16), ErrorMessage = NStr(r, 17), RetryOf = NStr(r, 18), Attempt = r.GetInt32(19),
        UpdatedAt = r.GetInt64(20), CancelRequested = r.GetInt64(21) != 0,
    };

    public CommandRecord? GetCommand(string id)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {CommandColumns} FROM commands WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadCommand(r) : null;
    }

    public IReadOnlyList<CommandRecord> ListCommandsByBatch(string batchId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {CommandColumns} FROM commands WHERE batch_id=@b ORDER BY workstation_id";
        cmd.Parameters.AddWithValue("@b", batchId);
        using var r = cmd.ExecuteReader();
        var list = new List<CommandRecord>();
        while (r.Read()) list.Add(ReadCommand(r));
        return list;
    }

    public IReadOnlyList<CommandRecord> ListNonterminalCommands()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT {CommandColumns} FROM commands
            WHERE status IN ('queued','dispatched','delivered','running','unknown','reconciling')
            ORDER BY issued_at
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<CommandRecord>();
        while (r.Read()) list.Add(ReadCommand(r));
        return list;
    }

    public IReadOnlyList<CommandRecord> ListQueuedCommandsForWorkstation(string workstationId, long now)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT {CommandColumns} FROM commands
            WHERE workstation_id=@w AND status='queued' AND expires_at>@now ORDER BY issued_at
            """;
        cmd.Parameters.AddWithValue("@w", workstationId);
        cmd.Parameters.AddWithValue("@now", now);
        using var r = cmd.ExecuteReader();
        var list = new List<CommandRecord>();
        while (r.Read()) list.Add(ReadCommand(r));
        return list;
    }

    public IReadOnlyList<CommandRecord> ListCommandsForReconcile(string workstationId, long now)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT {CommandColumns} FROM commands
            WHERE workstation_id=@w AND status IN ('dispatched','delivered','running','unknown','reconciling')
              AND expires_at>@now ORDER BY issued_at
            """;
        cmd.Parameters.AddWithValue("@w", workstationId);
        cmd.Parameters.AddWithValue("@now", now);
        using var r = cmd.ExecuteReader();
        var list = new List<CommandRecord>();
        while (r.Read()) list.Add(ReadCommand(r));
        return list;
    }

    public IReadOnlyList<CommandRecord> ListCommands(string? workstationId = null, string? status = null,
        string? batchId = null, int limit = 200)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        var where = new List<string>();
        if (workstationId is not null) { where.Add("workstation_id=@w"); cmd.Parameters.AddWithValue("@w", workstationId); }
        if (status is not null) { where.Add("status=@s"); cmd.Parameters.AddWithValue("@s", status); }
        if (batchId is not null) { where.Add("batch_id=@b"); cmd.Parameters.AddWithValue("@b", batchId); }
        cmd.CommandText = $"SELECT {CommandColumns} FROM commands {(where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : "")} ORDER BY issued_at DESC LIMIT @limit";
        cmd.Parameters.AddWithValue("@limit", Math.Clamp(limit, 1, 2000));
        using var r = cmd.ExecuteReader();
        var list = new List<CommandRecord>();
        while (r.Read()) list.Add(ReadCommand(r));
        return list;
    }

    public void SaveCommand(CommandRecord x)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            UPDATE commands SET status=@s,delivered_at=@del,acknowledged_at=@ack,started_at=@st,
                completed_at=@co,progress=@pg,result_json=@res,error_code=@ec,error_message=@em,
                retry_of=@ro,attempt=@at,updated_at=@ua,cancel_requested=@cr
            WHERE id=@id
            """;
        AddCommandParameters(cmd, x);
        cmd.ExecuteNonQuery();
    }

    public void SetBatchStatus(string batchId, string status, long? completedAt)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE command_batches SET status=@s,completed_at=@co,version=version+1 WHERE id=@id";
        cmd.Parameters.AddWithValue("@s", status);
        cmd.Parameters.AddWithValue("@co", (object?)completedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@id", batchId);
        cmd.ExecuteNonQuery();
    }

    public void AddCommandTransition(string commandId, string? from, string to, long at, string? detailJson)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO command_transitions(command_id,from_status,to_status,at,detail_json) VALUES(@c,@f,@t,@at,@d)";
        cmd.Parameters.AddWithValue("@c", commandId);
        cmd.Parameters.AddWithValue("@f", (object?)from ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@t", to);
        cmd.Parameters.AddWithValue("@at", at);
        cmd.Parameters.AddWithValue("@d", (object?)detailJson ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public void SetCommandRetryInfo(string commandId, string retryOf, int attempt, long now)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE commands SET retry_of=@ro,attempt=@a,updated_at=@now WHERE id=@id";
        cmd.Parameters.AddWithValue("@ro", retryOf);
        cmd.Parameters.AddWithValue("@a", attempt);
        cmd.Parameters.AddWithValue("@now", now);
        cmd.Parameters.AddWithValue("@id", commandId);
        cmd.ExecuteNonQuery();
    }

    public int MarkInflightUnknown(long now)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var previous = new List<(string Id, string Status)>();
        using (var select = c.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = "SELECT id,status FROM commands WHERE status IN ('dispatched','delivered','running')";
            using var r = select.ExecuteReader();
            while (r.Read()) previous.Add((r.GetString(0), r.GetString(1)));
        }
        foreach (var item in previous)
        {
            using var update = c.CreateCommand();
            update.Transaction = tx;
            update.CommandText = """
                UPDATE commands SET status='unknown',error_code='UNKNOWN_OUTCOME',
                    error_message='Клиент не подтвердил результат; автоматический повтор запрещён',updated_at=@now
                WHERE id=@id
                """;
            update.Parameters.AddWithValue("@now", now);
            update.Parameters.AddWithValue("@id", item.Id);
            update.ExecuteNonQuery();
            using var transition = c.CreateCommand();
            transition.Transaction = tx;
            transition.CommandText = "INSERT INTO command_transitions(command_id,from_status,to_status,at,detail_json) VALUES(@id,@from,'unknown',@now,NULL)";
            transition.Parameters.AddWithValue("@id", item.Id);
            transition.Parameters.AddWithValue("@from", item.Status);
            transition.Parameters.AddWithValue("@now", now);
            transition.ExecuteNonQuery();
        }
        tx.Commit();
        return previous.Count;
    }
}
