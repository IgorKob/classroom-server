using Microsoft.Data.Sqlite;

namespace Classroom.Manager;

public sealed partial class ClassroomStore
{
    private const string DeliveryColumns =
        "id,initiator_id,idempotency_key,text,file_name,size_bytes,sha256,storage_key,state,created_at,updated_at,expires_at,retry_of";
    private const string DeliveryTargetColumns =
        "delivery_id,workstation_id,status,error,delivered_at,updated_at,bytes_done";

    private static DeliveryRecord ReadDelivery(SqliteDataReader r) => new()
    {
        Id = r.GetString(0), InitiatorId = r.GetString(1), IdempotencyKey = r.GetString(2), Text = r.GetString(3),
        FileName = NStr(r, 4), SizeBytes = r.GetInt64(5), Sha256 = NStr(r, 6), StorageKey = NStr(r, 7),
        State = r.GetString(8), CreatedAt = r.GetInt64(9), UpdatedAt = r.GetInt64(10), ExpiresAt = r.GetInt64(11),
        RetryOf = NStr(r, 12),
    };

    private static DeliveryTargetRecord ReadDeliveryTarget(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), NStr(r, 3), NLong(r, 4), r.GetInt64(5), r.GetInt64(6));

    public DeliveryRecord? GetDelivery(string id)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {DeliveryColumns} FROM deliveries WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadDelivery(r) : null;
    }

    public DeliveryRecord? GetDeliveryByIdempotency(string initiatorId, string key)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {DeliveryColumns} FROM deliveries WHERE initiator_id=@u AND idempotency_key=@key";
        cmd.Parameters.AddWithValue("@u", initiatorId);
        cmd.Parameters.AddWithValue("@key", key);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadDelivery(r) : null;
    }

    public IReadOnlyList<DeliveryRecord> ListDeliveries(string? initiatorId, int limit = 100)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT {DeliveryColumns} FROM deliveries
            {(initiatorId is null ? "" : "WHERE initiator_id=@u")}
            ORDER BY created_at DESC LIMIT @limit
            """;
        if (initiatorId is not null) cmd.Parameters.AddWithValue("@u", initiatorId);
        cmd.Parameters.AddWithValue("@limit", Math.Clamp(limit, 1, 500));
        using var r = cmd.ExecuteReader();
        var list = new List<DeliveryRecord>();
        while (r.Read()) list.Add(ReadDelivery(r));
        return list;
    }

    public IReadOnlyList<DeliveryTargetRecord> ListDeliveryTargets(string deliveryId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {DeliveryTargetColumns} FROM delivery_targets WHERE delivery_id=@id ORDER BY workstation_id";
        cmd.Parameters.AddWithValue("@id", deliveryId);
        using var r = cmd.ExecuteReader();
        var list = new List<DeliveryTargetRecord>();
        while (r.Read()) list.Add(ReadDeliveryTarget(r));
        return list;
    }

    public DeliveryTargetRecord? GetDeliveryTarget(string deliveryId, string workstationId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {DeliveryTargetColumns} FROM delivery_targets WHERE delivery_id=@id AND workstation_id=@w";
        cmd.Parameters.AddWithValue("@id", deliveryId);
        cmd.Parameters.AddWithValue("@w", workstationId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadDeliveryTarget(r) : null;
    }

    public void InsertDelivery(DeliveryRecord delivery, IReadOnlyCollection<DeliveryTargetRecord> targets)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = $"""
                INSERT INTO deliveries({DeliveryColumns})
                VALUES(@id,@user,@key,@text,@name,@size,@sha,@storage,@state,@created,@updated,@expires,@retry)
                """;
            AddDeliveryParameters(cmd, delivery);
            cmd.ExecuteNonQuery();
        }
        foreach (var target in targets)
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"""
                INSERT INTO delivery_targets({DeliveryTargetColumns})
                VALUES(@id,@workstation,@status,@error,@delivered,@updated,@bytes)
                """;
            cmd.Parameters.AddWithValue("@id", target.DeliveryId);
            cmd.Parameters.AddWithValue("@workstation", target.WorkstationId);
            cmd.Parameters.AddWithValue("@status", target.Status);
            cmd.Parameters.AddWithValue("@error", (object?)target.Error ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@delivered", (object?)target.DeliveredAt ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@updated", target.UpdatedAt);
            cmd.Parameters.AddWithValue("@bytes", target.BytesDone);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void SaveDelivery(DeliveryRecord delivery)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            UPDATE deliveries SET text=@text,file_name=@name,size_bytes=@size,sha256=@sha,storage_key=@storage,
                state=@state,updated_at=@updated,expires_at=@expires WHERE id=@id
            """;
        AddDeliveryParameters(cmd, delivery);
        cmd.ExecuteNonQuery();
    }

    public void SaveDeliveryTarget(DeliveryTargetRecord target)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            UPDATE delivery_targets SET status=@status,error=@error,delivered_at=@delivered,updated_at=@updated,bytes_done=@bytes
            WHERE delivery_id=@id AND workstation_id=@workstation
            """;
        cmd.Parameters.AddWithValue("@id", target.DeliveryId);
        cmd.Parameters.AddWithValue("@workstation", target.WorkstationId);
        cmd.Parameters.AddWithValue("@status", target.Status);
        cmd.Parameters.AddWithValue("@error", (object?)target.Error ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@delivered", (object?)target.DeliveredAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@updated", target.UpdatedAt);
        cmd.Parameters.AddWithValue("@bytes", target.BytesDone);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<DeliveryRecord> ListDeliveriesForWorkstation(string workstationId, long now)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT {string.Join(",", DeliveryColumns.Split(',').Select(x => "d." + x))}
            FROM deliveries d JOIN delivery_targets t ON t.delivery_id=d.id
            WHERE t.workstation_id=@w AND t.status='waiting' AND d.state='ready' AND d.expires_at>@now
            ORDER BY d.created_at
            """;
        cmd.Parameters.AddWithValue("@w", workstationId);
        cmd.Parameters.AddWithValue("@now", now);
        using var r = cmd.ExecuteReader();
        var list = new List<DeliveryRecord>();
        while (r.Read()) list.Add(ReadDelivery(r));
        return list;
    }

    public IReadOnlyList<DeliveryRecord> ListExpiredDeliveries(long now)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT {DeliveryColumns} FROM deliveries
            WHERE state IN ('draft','ready') AND expires_at<=@now ORDER BY expires_at LIMIT 200
            """;
        cmd.Parameters.AddWithValue("@now", now);
        using var r = cmd.ExecuteReader();
        var list = new List<DeliveryRecord>();
        while (r.Read()) list.Add(ReadDelivery(r));
        return list;
    }

    public long DeliveryReservedBytes(long now)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT COALESCE(sum(size_bytes),0) FROM deliveries
            WHERE file_name IS NOT NULL AND state IN ('draft','ready') AND expires_at>@now
            """;
        cmd.Parameters.AddWithValue("@now", now);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static void AddDeliveryParameters(SqliteCommand cmd, DeliveryRecord d)
    {
        cmd.Parameters.AddWithValue("@id", d.Id);
        cmd.Parameters.AddWithValue("@user", d.InitiatorId);
        cmd.Parameters.AddWithValue("@key", d.IdempotencyKey);
        cmd.Parameters.AddWithValue("@text", d.Text);
        cmd.Parameters.AddWithValue("@name", (object?)d.FileName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@size", d.SizeBytes);
        cmd.Parameters.AddWithValue("@sha", (object?)d.Sha256 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@storage", (object?)d.StorageKey ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@state", d.State);
        cmd.Parameters.AddWithValue("@created", d.CreatedAt);
        cmd.Parameters.AddWithValue("@updated", d.UpdatedAt);
        cmd.Parameters.AddWithValue("@expires", d.ExpiresAt);
        cmd.Parameters.AddWithValue("@retry", (object?)d.RetryOf ?? DBNull.Value);
    }
}
