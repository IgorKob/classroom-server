using Microsoft.Data.Sqlite;

namespace Classroom.Manager;

public sealed partial class ClassroomStore
{
    private const string StaffTransferColumns =
        "id,sender_user_id,recipient_user_id,comment,file_name,size_bytes,sha256,storage_key,state," +
        "created_at,expires_at,downloaded_at";

    private static StaffTransferRecord ReadStaffTransfer(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt64(5),
        NStr(r, 6), r.GetString(7), r.GetString(8), r.GetInt64(9), r.GetInt64(10), NLong(r, 11));

    public StaffTransferRecord? GetStaffTransfer(string id)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {StaffTransferColumns} FROM staff_transfers WHERE id=@id";
        cmd.Parameters.AddWithValue("@id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadStaffTransfer(r) : null;
    }

    public void InsertStaffTransfer(StaffTransferRecord x)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO staff_transfers({StaffTransferColumns})
            VALUES(@id,@sender,@recipient,@comment,@name,@size,@sha,@storage,@state,@created,@expires,@downloaded)
            """;
        AddStaffTransferParameters(cmd, x);
        cmd.ExecuteNonQuery();
    }

    public void SaveStaffTransfer(StaffTransferRecord x)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            UPDATE staff_transfers SET comment=@comment,file_name=@name,size_bytes=@size,sha256=@sha,
                state=@state,expires_at=@expires,downloaded_at=@downloaded
            WHERE id=@id
            """;
        AddStaffTransferParameters(cmd, x);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<StaffTransferRecord> ListStaffTransfers(string userId, bool inbox, int limit = 200)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT {StaffTransferColumns} FROM staff_transfers
            WHERE {(inbox ? "recipient_user_id" : "sender_user_id")}=@u
            ORDER BY created_at DESC LIMIT @limit
            """;
        cmd.Parameters.AddWithValue("@u", userId);
        cmd.Parameters.AddWithValue("@limit", Math.Clamp(limit, 1, 1000));
        using var r = cmd.ExecuteReader();
        var list = new List<StaffTransferRecord>();
        while (r.Read()) list.Add(ReadStaffTransfer(r));
        return list;
    }

    public IReadOnlyList<StaffTransferRecord> ListStaffTransfersForUser(string userId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {StaffTransferColumns} FROM staff_transfers WHERE sender_user_id=@u OR recipient_user_id=@u";
        cmd.Parameters.AddWithValue("@u", userId);
        using var r = cmd.ExecuteReader();
        var list = new List<StaffTransferRecord>();
        while (r.Read()) list.Add(ReadStaffTransfer(r));
        return list;
    }

    public IReadOnlyList<StaffTransferRecord> ListExpiredStaffTransfers(long now)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT {StaffTransferColumns} FROM staff_transfers
            WHERE state IN ('ready','downloaded') AND expires_at<=@now ORDER BY expires_at LIMIT 200
            """;
        cmd.Parameters.AddWithValue("@now", now);
        using var r = cmd.ExecuteReader();
        var list = new List<StaffTransferRecord>();
        while (r.Read()) list.Add(ReadStaffTransfer(r));
        return list;
    }

    public int PurgeStaffTransferHistory()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM staff_transfers WHERE state IN ('expired','cancelled')";
        return cmd.ExecuteNonQuery();
    }

    public long StaffReservedBytes(long now, string? excludingId = null)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT COALESCE(sum(size_bytes),0) FROM staff_transfers
            WHERE state='ready' AND expires_at>@now AND (@excluding IS NULL OR id<>@excluding)
            """;
        cmd.Parameters.AddWithValue("@now", now);
        cmd.Parameters.AddWithValue("@excluding", (object?)excludingId ?? DBNull.Value);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static void AddStaffTransferParameters(SqliteCommand cmd, StaffTransferRecord x)
    {
        cmd.Parameters.AddWithValue("@id", x.Id);
        cmd.Parameters.AddWithValue("@sender", x.SenderUserId);
        cmd.Parameters.AddWithValue("@recipient", x.RecipientUserId);
        cmd.Parameters.AddWithValue("@comment", x.Comment);
        cmd.Parameters.AddWithValue("@name", x.FileName);
        cmd.Parameters.AddWithValue("@size", x.SizeBytes);
        cmd.Parameters.AddWithValue("@sha", (object?)x.Sha256 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@storage", x.StorageKey);
        cmd.Parameters.AddWithValue("@state", x.State);
        cmd.Parameters.AddWithValue("@created", x.CreatedAt);
        cmd.Parameters.AddWithValue("@expires", x.ExpiresAt);
        cmd.Parameters.AddWithValue("@downloaded", (object?)x.DownloadedAt ?? DBNull.Value);
    }
}
