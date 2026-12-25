using System.Security.Cryptography;
using System.Text.Json;
using Classroom.Contracts;
using Classroom.Manager;

namespace Classroom.Core;

public sealed partial class ServerCore
{
    private readonly SemaphoreSlim _staffTransferGate = new(1, 1);

    public IReadOnlyList<object> ListStaffDirectory(AuthContext? auth)
    {
        var ctx = RequireUser(auth);
        return _store.ListUsers()
            .Where(u => u.Id != ctx.Actor.Id && u.DeletedAt is null && u.Status == "active")
            .OrderBy(u => u.DisplayName, StringComparer.CurrentCulture)
            .Select(u => (object)new { id = u.Id, displayName = u.DisplayName, role = u.Role })
            .ToList();
    }

    private object ViewStaffTransfer(StaffTransferRecord t)
    {
        var sender = _store.GetUserById(t.SenderUserId);
        var recipient = _store.GetUserById(t.RecipientUserId);
        var uploaded = File.Exists(StoredFilePath(t.StorageKey));
        var state = t.State is "ready" or "downloaded" && t.ExpiresAt <= Now() ? "expired" : t.State;
        var status = state == "ready" && !uploaded ? "uploading" : state;
        return new
        {
            id = t.Id, senderId = t.SenderUserId,
            senderName = sender?.DisplayName ?? sender?.Username ?? "Сотрудник",
            recipientId = t.RecipientUserId,
            recipientName = recipient?.DisplayName ?? recipient?.Username ?? "Сотрудник",
            comment = t.Comment, fileName = t.FileName, sizeBytes = t.SizeBytes, sha256 = t.Sha256,
            state, status, uploaded, createdAt = t.CreatedAt, expiresAt = t.ExpiresAt, downloadedAt = t.DownloadedAt,
        };
    }

    public IReadOnlyList<object> ListStaffTransfers(AuthContext? auth, string? box, int limit = 200)
    {
        var ctx = RequireUser(auth);
        var direction = string.IsNullOrWhiteSpace(box) ? "inbox" : box.Trim().ToLowerInvariant();
        if (direction is not ("inbox" or "outbox"))
            throw new ProtocolException("VALIDATION_ERROR", "box: inbox или outbox");
        return _store.ListStaffTransfers(ctx.Actor.Id, direction == "inbox", limit)
            .Select(t => (object)ViewStaffTransfer(t)).ToList();
    }

    public async Task<object> CreateStaffTransferAsync(AuthContext? auth, JsonElement body, CancellationToken ct = default)
    {
        var ctx = RequireUser(auth);
        if (!ctx.Actor.IsAdmin && !ctx.Actor.IsTeacher)
            throw new ProtocolException("FORBIDDEN", "Недостаточно прав для отправки файла");
        var recipientId = body.RequiredText("recipientId").Trim();
        if (recipientId == ctx.Actor.Id)
            throw new ProtocolException("VALIDATION_ERROR", "Нельзя отправить файл самому себе");
        var recipient = _store.GetUserById(recipientId);
        if (recipient is null || recipient.DeletedAt is not null || recipient.Status != "active")
            throw new ProtocolException("NOT_FOUND", "Получатель не найден или недоступен");
        var fileName = SafeDeliveryFileName(body.RequiredText("fileName"));
        var sizeBytes = body.Long("sizeBytes") ?? throw new ProtocolException("VALIDATION_ERROR", "sizeBytes обязателен");
        if (sizeBytes is < 0 or > 50L * 1024 * 1024 * 1024)
            throw new ProtocolException("VALIDATION_ERROR", "Недопустимый размер файла");
        var comment = body.Text("comment")?.Trim() ?? "";
        if (comment.Length > 2000)
            throw new ProtocolException("VALIDATION_ERROR", "Комментарий не должен превышать 2000 символов");
        var requestedSha = body.Text("sha256")?.ToLowerInvariant();
        if (requestedSha is not null && (requestedSha.Length != 64 || !requestedSha.All(Uri.IsHexDigit)))
            throw new ProtocolException("VALIDATION_ERROR", "sha256 должен быть 64 hex-символа");
        var now = Now();
        var quota = Math.Max(0, SettingLong("file.vps_quota_bytes", 1L * 1024 * 1024 * 1024));
        var reserved = _store.GetVpsReservedBytes(now) + _store.DeliveryReservedBytes(now) + _store.StaffReservedBytes(now);
        if (quota <= 0 || reserved + sizeBytes > quota)
            throw new ProtocolException("QUOTA_EXCEEDED", "Недостаточно квоты временного хранилища");
        var ttlHours = Math.Clamp(SettingLong("retention.files_hours", 24), 1, 8760);
        var id = NewId();
        var transfer = new StaffTransferRecord(id, ctx.Actor.Id, recipient.Id, comment, fileName, sizeBytes,
            requestedSha, "staff-" + id, "ready", now, now + ttlHours * 3_600_000L, null);
        _store.InsertStaffTransfer(transfer);
        return ViewStaffTransfer(transfer);
    }

    public async Task<object> UploadStaffTransferAsync(AuthContext? auth, string id, Stream body,
        long? contentLength, CancellationToken ct = default)
    {
        var ctx = RequireUser(auth);
        await _staffTransferGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var transfer = _store.GetStaffTransfer(id) ?? throw new ProtocolException("NOT_FOUND", "Передача не найдена");
            if (transfer.SenderUserId != ctx.Actor.Id)
                throw new ProtocolException("FORBIDDEN", "Загрузить файл может только отправитель");
            if (transfer.State != "ready")
                throw new ProtocolException("CONFLICT", "Передача уже завершена или отменена");
            var now = Now();
            if (transfer.ExpiresAt <= now) throw new ProtocolException("EXPIRED", "Срок хранения передачи истёк");
            var recipient = _store.GetUserById(transfer.RecipientUserId);
            if (recipient is null || recipient.DeletedAt is not null || recipient.Status != "active")
                throw new ProtocolException("CONFLICT", "Получатель недоступен");
            var finalPath = StoredFilePath(transfer.StorageKey);
            if (File.Exists(finalPath)) throw new ProtocolException("CONFLICT", "Файл уже загружен");
            if (contentLength is not null && contentLength != transfer.SizeBytes)
                throw new ProtocolException("SIZE_MISMATCH", "Content-Length не совпадает с размером файла");
            var quota = Math.Max(0, SettingLong("file.vps_quota_bytes", 1L * 1024 * 1024 * 1024));
            var reserved = _store.GetVpsReservedBytes(now) + _store.DeliveryReservedBytes(now) +
                           _store.StaffReservedBytes(now, transfer.Id);
            if (quota <= 0 || reserved + transfer.SizeBytes > quota)
                throw new ProtocolException("QUOTA_EXCEEDED", "Недостаточно квоты временного хранилища");
            var tempPath = finalPath + "." + NewId() + ".upload";
            Directory.CreateDirectory(_fileDirectory);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            var completed = false;
            try
            {
                await using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                                 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    var buffer = new byte[65536];
                    while (true)
                    {
                        var read = await body.ReadAsync(buffer, ct).ConfigureAwait(false);
                        if (read == 0) break;
                        total += read;
                        if (total > transfer.SizeBytes)
                            throw new ProtocolException("SIZE_MISMATCH", "Файл больше заявленного размера");
                        hash.AppendData(buffer, 0, read);
                        await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    }
                }
                if (total != transfer.SizeBytes)
                    throw new ProtocolException("SIZE_MISMATCH", "Файл меньше заявленного размера");
                var digest = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
                if (transfer.Sha256 is not null && !string.Equals(transfer.Sha256, digest, StringComparison.OrdinalIgnoreCase))
                    throw new ProtocolException("HASH_MISMATCH", "SHA-256 файла не совпадает");
                File.Move(tempPath, finalPath, true);
                completed = true;
                var updated = transfer with { Sha256 = digest };
                _store.SaveStaffTransfer(updated);
                _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "staff_file.send", "staff_transfer", id,
                    detailsJson: JsonSerializer.Serialize(new
                    {
                        recipientId = updated.RecipientUserId, fileName = updated.FileName,
                        sizeBytes = updated.SizeBytes, sha256 = digest,
                    }));
                var view = ViewStaffTransfer(updated);
                await SendToUserAsync(updated.RecipientUserId,
                    Envelope.Create("staff_transfer.updated", view), ct).ConfigureAwait(false);
                await SendToUserAsync(updated.SenderUserId,
                    Envelope.Create("staff_transfer.updated", view), ct).ConfigureAwait(false);
                return view;
            }
            finally
            {
                if (!completed) TryDelete(tempPath);
            }
        }
        finally
        {
            _staffTransferGate.Release();
        }
    }

    public async Task<object> CancelStaffTransferAsync(AuthContext? auth, string id, CancellationToken ct = default)
    {
        var ctx = RequireUser(auth);
        await _staffTransferGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var transfer = _store.GetStaffTransfer(id) ?? throw new ProtocolException("NOT_FOUND", "Передача не найдена");
            if (!ctx.Actor.IsAdmin && transfer.SenderUserId != ctx.Actor.Id)
                throw new ProtocolException("FORBIDDEN", "Отменить передачу может отправитель или администратор");
            if (transfer.State != "ready")
                throw new ProtocolException("CONFLICT", "Передача уже завершена");
            var now = Now();
            TryDelete(StoredFilePath(transfer.StorageKey));
            var cancelled = transfer with { State = "cancelled" };
            _store.SaveStaffTransfer(cancelled);
            _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "staff_file.cancel", "staff_transfer", id);
            var view = ViewStaffTransfer(cancelled);
            await SendToUserAsync(cancelled.RecipientUserId,
                Envelope.Create("staff_transfer.updated", view), ct).ConfigureAwait(false);
            await SendToUserAsync(cancelled.SenderUserId,
                Envelope.Create("staff_transfer.updated", view), ct).ConfigureAwait(false);
            return view;
        }
        finally
        {
            _staffTransferGate.Release();
        }
    }

    public (FileStream Stream, StaffTransferRecord Transfer) OpenStaffTransferContent(AuthContext? auth, string id)
    {
        var ctx = RequireUser(auth);
        var transfer = _store.GetStaffTransfer(id) ?? throw new ProtocolException("NOT_FOUND", "Передача не найдена");
        if (!ctx.Actor.IsAdmin && ctx.Actor.Id != transfer.SenderUserId && ctx.Actor.Id != transfer.RecipientUserId)
            throw new ProtocolException("FORBIDDEN", "Нет доступа к файлу сотрудника");
        if (transfer.State is "expired" or "cancelled" || transfer.ExpiresAt <= Now())
            throw new ProtocolException("EXPIRED", "Срок хранения файла истёк");
        if (transfer.State is not ("ready" or "downloaded"))
            throw new ProtocolException("CONFLICT", "Файл недоступен");
        var path = StoredFilePath(transfer.StorageKey);
        if (!File.Exists(path)) throw new ProtocolException("NOT_FOUND", "Файл ещё не загружен");
        return (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan), transfer);
    }

    public async Task CompleteStaffTransferDownloadAsync(AuthContext? auth, string id, long bytes,
        CancellationToken ct = default)
    {
        var ctx = RequireUser(auth);
        await _staffTransferGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var transfer = _store.GetStaffTransfer(id) ?? throw new ProtocolException("NOT_FOUND", "Передача не найдена");
            if (!ctx.Actor.IsAdmin && ctx.Actor.Id != transfer.SenderUserId && ctx.Actor.Id != transfer.RecipientUserId)
                throw new ProtocolException("FORBIDDEN", "Нет доступа к файлу сотрудника");
            var now = Now();
            var recipientDownload = ctx.Actor.Id == transfer.RecipientUserId;
            var updated = transfer;
            if (recipientDownload && transfer.State == "ready")
            {
                updated = transfer with { State = "downloaded", DownloadedAt = now };
                _store.SaveStaffTransfer(updated);
            }
            _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "staff_file.download", "staff_transfer", id,
                detailsJson: JsonSerializer.Serialize(new { recipientDownload, bytes }));
            if (!ReferenceEquals(updated, transfer))
            {
                var view = ViewStaffTransfer(updated);
                await SendToUserAsync(updated.SenderUserId,
                    Envelope.Create("staff_transfer.updated", view), ct).ConfigureAwait(false);
                await SendToUserAsync(updated.RecipientUserId,
                    Envelope.Create("staff_transfer.updated", view), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _staffTransferGate.Release();
        }
    }

    private async Task<int> ExpireStaffTransfersAsync(long now, CancellationToken ct)
    {
        var expired = _store.ListExpiredStaffTransfers(now);
        var count = 0;
        foreach (var transfer in expired)
        {
            await _staffTransferGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var current = _store.GetStaffTransfer(transfer.Id);
                if (current is null || current.State is not ("ready" or "downloaded") || current.ExpiresAt > now)
                    continue;
                TryDelete(StoredFilePath(current.StorageKey));
                var updated = current with { State = "expired" };
                _store.SaveStaffTransfer(updated);
                _store.Audit(now, "system", "maintenance", "system", "staff_file.expire", "staff_transfer", current.Id);
                var view = ViewStaffTransfer(updated);
                await SendToUserAsync(updated.SenderUserId,
                    Envelope.Create("staff_transfer.updated", view), ct).ConfigureAwait(false);
                await SendToUserAsync(updated.RecipientUserId,
                    Envelope.Create("staff_transfer.updated", view), ct).ConfigureAwait(false);
                count++;
            }
            finally
            {
                _staffTransferGate.Release();
            }
        }
        return count;
    }
}
