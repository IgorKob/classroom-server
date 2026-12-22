using Microsoft.Data.Sqlite;

namespace Classroom.Manager;

public sealed partial class ClassroomStore
{
    private const string TransferColumns =
        "id,batch_id,sender_workstation_id,recipient_workstation_id,source_path,target_path,file_name,size_bytes," +
        "sha256,transport,status,expires_at,storage_key,bytes_done,error,created_at,updated_at";

    private static FileTransferRecord ReadTransfer(SqliteDataReader r) => new()
    {
        Id = r.GetString(0), BatchId = NStr(r, 1), SenderWorkstationId = r.GetString(2),
        RecipientWorkstationId = r.GetString(3), SourcePath = r.GetString(4), TargetPath = r.GetString(5),
        FileName = r.GetString(6), SizeBytes = r.GetInt64(7), Sha256 = NStr(r, 8), Transport = r.GetString(9),
        Status = r.GetString(10), ExpiresAt = r.GetInt64(11), StorageKey = NStr(r, 12), BytesDone = r.GetInt64(13),
        Error = NStr(r, 14), CreatedAt = r.GetInt64(15), UpdatedAt = r.GetInt64(16),
    };

    public FileTransferRecord? GetFileTransfer(string id)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {TransferColumns} FROM file_transfers WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadTransfer(r) : null;
    }

    public IReadOnlyList<FileTransferRecord> ListFileTransfers(string? batchId = null, string? workstationId = null, int limit = 500)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        var where = new List<string>();
        if (batchId is not null) { where.Add("batch_id=@b"); cmd.Parameters.AddWithValue("@b", batchId); }
        if (workstationId is not null)
        {
            where.Add("(sender_workstation_id=@w OR recipient_workstation_id=@w)");
            cmd.Parameters.AddWithValue("@w", workstationId);
        }
        cmd.CommandText = $"""
            SELECT {TransferColumns} FROM file_transfers {(where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : "")}
            ORDER BY created_at DESC LIMIT @limit
            """;
        cmd.Parameters.AddWithValue("@limit", Math.Clamp(limit, 1, 2000));
        using var r = cmd.ExecuteReader();
        var list = new List<FileTransferRecord>();
        while (r.Read()) list.Add(ReadTransfer(r));
        return list;
    }

    public void InsertFileTransfers(IReadOnlyCollection<FileTransferRecord> transfers)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        foreach (var t in transfers)
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"""
                INSERT INTO file_transfers({TransferColumns})
                VALUES(@id,@b,@sw,@rw,@sp,@tp,@fn,@size,@sha,@tr,@st,@ea,@key,@done,@err,@ca,@ua)
                """;
            AddTransferParameters(cmd, t);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void SaveFileTransfer(FileTransferRecord t)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            UPDATE file_transfers SET sha256=@sha,status=@st,storage_key=@key,bytes_done=@done,error=@err,updated_at=@ua
            WHERE id=@id
            """;
        AddTransferParameters(cmd, t);
        cmd.ExecuteNonQuery();
    }

    private static void AddTransferParameters(SqliteCommand cmd, FileTransferRecord t)
    {
        cmd.Parameters.AddWithValue("@id", t.Id);
        cmd.Parameters.AddWithValue("@b", (object?)t.BatchId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@sw", t.SenderWorkstationId);
        cmd.Parameters.AddWithValue("@rw", t.RecipientWorkstationId);
        cmd.Parameters.AddWithValue("@sp", t.SourcePath);
        cmd.Parameters.AddWithValue("@tp", t.TargetPath);
        cmd.Parameters.AddWithValue("@fn", t.FileName);
        cmd.Parameters.AddWithValue("@size", t.SizeBytes);
        cmd.Parameters.AddWithValue("@sha", (object?)t.Sha256 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@tr", t.Transport);
        cmd.Parameters.AddWithValue("@st", t.Status);
        cmd.Parameters.AddWithValue("@ea", t.ExpiresAt);
        cmd.Parameters.AddWithValue("@key", (object?)t.StorageKey ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@done", t.BytesDone);
        cmd.Parameters.AddWithValue("@err", (object?)t.Error ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ca", t.CreatedAt);
        cmd.Parameters.AddWithValue("@ua", t.UpdatedAt);
    }

    public long GetVpsReservedBytes(long now)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT COALESCE(sum(size_bytes),0) FROM file_transfers
            WHERE transport='vps' AND expires_at>@now AND status NOT IN ('expired','failed','cancelled')
            """;
        cmd.Parameters.AddWithValue("@now", now);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    public IReadOnlyList<FileTransferRecord> ListExpiredFileTransfers(long now)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {TransferColumns} FROM file_transfers WHERE expires_at<=@now AND status NOT IN ('expired','failed','cancelled') ORDER BY expires_at LIMIT 500";
        cmd.Parameters.AddWithValue("@now", now);
        using var r = cmd.ExecuteReader();
        var list = new List<FileTransferRecord>();
        while (r.Read()) list.Add(ReadTransfer(r));
        return list;
    }

    public InventoryRecord? GetInventory(string workstationId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT workstation_id,received_at,sha256,hardware_json,software_json FROM inventory_snapshots WHERE workstation_id=@w";
        cmd.Parameters.AddWithValue("@w", workstationId);
        using var r = cmd.ExecuteReader();
        return r.Read()
            ? new InventoryRecord(r.GetString(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4))
            : null;
    }

    public void SaveInventory(InventoryRecord i)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO inventory_snapshots(workstation_id,received_at,sha256,hardware_json,software_json)
            VALUES(@w,@at,@h,@hw,@sw)
            ON CONFLICT(workstation_id) DO UPDATE SET received_at=excluded.received_at,sha256=excluded.sha256,
                hardware_json=excluded.hardware_json,software_json=excluded.software_json
            """;
        cmd.Parameters.AddWithValue("@w", i.WorkstationId);
        cmd.Parameters.AddWithValue("@at", i.ReceivedAt);
        cmd.Parameters.AddWithValue("@h", i.Sha256);
        cmd.Parameters.AddWithValue("@hw", i.HardwareJson);
        cmd.Parameters.AddWithValue("@sw", i.SoftwareJson);
        cmd.ExecuteNonQuery();
    }

    public void AddDiagnosticEvent(string workstationId, long at, string severity, string code, string message, string dataJson)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO diagnostic_events(workstation_id,occurred_at,severity,code,message,data_json)
            VALUES(@w,@at,@sev,@code,@msg,@data)
            """;
        cmd.Parameters.AddWithValue("@w", workstationId);
        cmd.Parameters.AddWithValue("@at", at);
        cmd.Parameters.AddWithValue("@sev", severity);
        cmd.Parameters.AddWithValue("@code", code);
        cmd.Parameters.AddWithValue("@msg", message);
        cmd.Parameters.AddWithValue("@data", dataJson);
        cmd.ExecuteNonQuery();
    }

    private static HelpRequestRecord ReadHelp(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), NStr(r, 2), r.GetString(3), r.GetString(4), r.GetInt64(5),
        r.GetInt64(6), NStr(r, 7), NLong(r, 8), NLong(r, 9));

    public void InsertHelpRequest(HelpRequestRecord h)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO help_requests(id,workstation_id,classroom_id,message,status,created_at,updated_at,
                accepted_by,accepted_at,completed_at)
            VALUES(@id,@w,@c,@m,@s,@ca,@ua,@ab,@aa,@co)
            """;
        cmd.Parameters.AddWithValue("@id", h.Id);
        cmd.Parameters.AddWithValue("@w", h.WorkstationId);
        cmd.Parameters.AddWithValue("@c", (object?)h.ClassroomId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@m", h.Message);
        cmd.Parameters.AddWithValue("@s", h.Status);
        cmd.Parameters.AddWithValue("@ca", h.CreatedAt);
        cmd.Parameters.AddWithValue("@ua", h.UpdatedAt);
        cmd.Parameters.AddWithValue("@ab", (object?)h.AcceptedBy ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@aa", (object?)h.AcceptedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@co", (object?)h.CompletedAt ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<HelpRequestRecord> ListHelpRequests(string? classroomId = null)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT id,workstation_id,classroom_id,message,status,created_at,updated_at,accepted_by,accepted_at,completed_at
            FROM help_requests WHERE (@c IS NULL OR classroom_id=@c) ORDER BY created_at DESC LIMIT 500
            """;
        cmd.Parameters.AddWithValue("@c", (object?)classroomId ?? DBNull.Value);
        using var r = cmd.ExecuteReader();
        var list = new List<HelpRequestRecord>();
        while (r.Read()) list.Add(ReadHelp(r));
        return list;
    }

    public HelpRequestRecord? GetHelpRequest(string id)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT id,workstation_id,classroom_id,message,status,created_at,updated_at,accepted_by,accepted_at,completed_at
            FROM help_requests WHERE id=@id
            """;
        cmd.Parameters.AddWithValue("@id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadHelp(r) : null;
    }

    public void UpdateHelpRequest(HelpRequestRecord h)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE help_requests SET status=@s,updated_at=@ua,accepted_by=@ab,accepted_at=@aa,completed_at=@co WHERE id=@id";
        cmd.Parameters.AddWithValue("@s", h.Status);
        cmd.Parameters.AddWithValue("@ua", h.UpdatedAt);
        cmd.Parameters.AddWithValue("@ab", (object?)h.AcceptedBy ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@aa", (object?)h.AcceptedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@co", (object?)h.CompletedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@id", h.Id);
        cmd.ExecuteNonQuery();
    }

    public void DeleteExpiredEvents(long cutoff)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM events WHERE at<@cutoff";
        cmd.Parameters.AddWithValue("@cutoff", cutoff);
        cmd.ExecuteNonQuery();
    }

    public void DeleteExpiredDiagnostics(long cutoff)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM diagnostic_events WHERE occurred_at<@cutoff";
        cmd.Parameters.AddWithValue("@cutoff", cutoff);
        cmd.ExecuteNonQuery();
    }
}
