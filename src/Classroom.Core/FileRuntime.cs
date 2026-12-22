using System.Security.Cryptography;
using System.Text.Json;
using Classroom.Contracts;
using Classroom.Manager;

namespace Classroom.Core;

public sealed partial class ServerCore
{
    private string StoredFilePath(string storageKey)
    {
        var root = Path.GetFullPath(_fileDirectory) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(_fileDirectory, storageKey + ".bin"));
        if (!path.StartsWith(root, StringComparison.Ordinal)) throw new ProtocolException("VALIDATION_ERROR", "Некорректный ключ файла");
        return path;
    }

    private async Task FailUploadBatchAsync(string batchId, string error, long now)
    {
        foreach (var transfer in _store.ListFileTransfers(batchId).Where(t => t.Transport == "vps"))
        {
            transfer.Status = "failed";
            transfer.Error = error.Length > 500 ? error[..500] : error;
            transfer.UpdatedAt = now;
            _store.SaveFileTransfer(transfer);
        }
        await PublishEventAsync("file.failed", new { batchId, error }, null, null, "warning");
    }

    public async Task<object> UploadFileAsync(string batchId, string capability, Stream body, long? contentLength,
        CancellationToken ct = default)
    {
        ValidateFileCapability(capability, "upload", batchId);
        var transfers = _store.ListFileTransfers(batchId).Where(t => t.Transport == "vps").ToList();
        if (transfers.Count == 0) throw new ProtocolException("NOT_FOUND", "Передача не найдена");
        var now = Now();
        if (transfers[0].ExpiresAt <= now) throw new ProtocolException("EXPIRED", "Срок передачи истёк");
        if (transfers.All(t => t.Status == "ready"))
            return new { batchId, alreadyUploaded = true, transfers = transfers.Select(ViewTransfer).ToList() };
        if (transfers.Any(t => t.Status is not ("awaiting_upload" or "uploading")))
            throw new ProtocolException("CONFLICT", "Передача уже завершена или недоступна для загрузки");
        var first = transfers[0];
        if (contentLength is not null && contentLength != first.SizeBytes)
            throw new ProtocolException("VALIDATION_ERROR", "Content-Length не совпадает с sizeBytes");
        var tempPath = StoredFilePath(batchId) + "." + NewId() + ".upload";
        var finalPath = StoredFilePath(batchId);
        Directory.CreateDirectory(_fileDirectory);
        var digest = "";
        long total = 0;
        try
        {
            await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65_536,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[65_536];
                int read;
                while ((read = await body.ReadAsync(buffer, ct)) > 0)
                {
                    total += read;
                    if (total > first.SizeBytes) throw new ProtocolException("SIZE_MISMATCH", "Файл больше заявленного размера");
                    await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                    hash.AppendData(buffer, 0, read);
                }
                await fs.FlushAsync(ct);
                if (total != first.SizeBytes) throw new ProtocolException("SIZE_MISMATCH", "Размер файла не совпадает с заявленным");
                digest = Convert.ToHexStringLower(hash.GetHashAndReset());
            }
            if (first.Sha256 is not null && !string.Equals(first.Sha256, digest, StringComparison.OrdinalIgnoreCase))
                throw new ProtocolException("HASH_MISMATCH", "SHA-256 загруженного файла не совпадает");
            File.Move(tempPath, finalPath, overwrite: true);
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            await FailUploadBatchAsync(batchId, ex is ProtocolException p ? p.Message : "Загрузка прервана", now);
            if (ex is ProtocolException or OperationCanceledException) throw;
            throw new ProtocolException("UPLOAD_FAILED", "Не удалось сохранить файл");
        }

        foreach (var transfer in transfers)
        {
            transfer.Sha256 = digest;
            transfer.Status = "ready";
            transfer.StorageKey = batchId;
            transfer.BytesDone = total;
            transfer.Error = null;
            transfer.UpdatedAt = now;
            _store.SaveFileTransfer(transfer);
        }
        _store.Audit(now, "workstation", first.SenderWorkstationId, "workstation", "file.upload", "file_batch", batchId,
            _store.GetWorkstationById(first.SenderWorkstationId)?.ClassroomId, detailsJson: JsonSerializer.Serialize(new { sizeBytes = total, sha256 = digest }));
        await PublishEventAsync("file.uploaded", new { batchId, sha256 = digest, sizeBytes = total },
            _store.GetWorkstationById(first.SenderWorkstationId)?.ClassroomId, first.SenderWorkstationId, "info", ct);
        foreach (var t in transfers) await SendFileInstructionsAsync(t.RecipientWorkstationId, now, ct);
        return new { batchId, uploaded = true, sha256 = digest, sizeBytes = total, transfers = transfers.Select(ViewTransfer).ToList() };
    }

    public (FileStream Stream, FileTransferRecord Transfer) OpenDownload(string transferId, string capability)
    {
        ValidateFileCapability(capability, "download", transferId);
        var transfer = _store.GetFileTransfer(transferId) ?? throw new ProtocolException("NOT_FOUND", "Передача не найдена");
        if (transfer.Transport != "vps") throw new ProtocolException("VALIDATION_ERROR", "Файл не хранится на сервере");
        var now = Now();
        if (transfer.ExpiresAt <= now) throw new ProtocolException("EXPIRED", "Срок хранения файла истёк");
        if (transfer.Status is not ("ready" or "downloading" or "completed"))
            throw new ProtocolException("CONFLICT", "Файл ещё не готов или передача завершилась ошибкой");
        var path = StoredFilePath(transfer.StorageKey ?? transfer.BatchId ?? transfer.Id);
        if (!File.Exists(path)) throw new ProtocolException("NOT_FOUND", "Временный файл уже удалён");
        if (transfer.Status == "ready")
        {
            transfer.Status = "downloading";
            transfer.UpdatedAt = now;
            _store.SaveFileTransfer(transfer);
        }
        _store.Audit(now, "workstation", transfer.RecipientWorkstationId, "workstation", "file.download", "file_transfer", transfer.Id,
            _store.GetWorkstationById(transfer.RecipientWorkstationId)?.ClassroomId);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65_536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return (stream, transfer);
    }

    private async Task FileProgressAsync(ClientConnection connection, WorkstationRecord ws, Envelope e, CancellationToken ct)
    {
        var transfer = _store.GetFileTransfer(e.Payload.RequiredText("transferId"))
                       ?? throw new ProtocolException("NOT_FOUND", "Передача не найдена");
        if (transfer.SenderWorkstationId != ws.Id && transfer.RecipientWorkstationId != ws.Id)
            throw new ProtocolException("FORBIDDEN", "Чужой файл");
        if (transfer.Status is "completed" or "failed" or "expired" or "cancelled") return;
        var bytes = e.Payload.Long("bytesDone") ?? transfer.BytesDone;
        if (bytes < 0 || bytes > transfer.SizeBytes) throw new ProtocolException("VALIDATION_ERROR", "bytesDone вне диапазона");
        transfer.BytesDone = bytes;
        transfer.Status = transfer.Transport == "lan" ? "transferring" :
            transfer.Status == "awaiting_upload" ? "uploading" : transfer.Status == "ready" ? "downloading" : transfer.Status;
        transfer.UpdatedAt = Now();
        _store.SaveFileTransfer(transfer);
        await PublishEventAsync("file.progress", new
        {
            transferId = transfer.Id, batchId = transfer.BatchId, bytesDone = bytes, sizeBytes = transfer.SizeBytes,
            progress = transfer.SizeBytes == 0 ? 0 : bytes * 100 / transfer.SizeBytes, status = transfer.Status,
        }, _store.GetWorkstationById(transfer.SenderWorkstationId)?.ClassroomId, ws.Id, "info", ct, persist: false);
    }

    private async Task FileResultAsync(ClientConnection connection, WorkstationRecord ws, Envelope e, CancellationToken ct)
    {
        var transfer = _store.GetFileTransfer(e.Payload.RequiredText("transferId"))
                       ?? throw new ProtocolException("NOT_FOUND", "Передача не найдена");
        if (transfer.SenderWorkstationId != ws.Id && transfer.RecipientWorkstationId != ws.Id)
            throw new ProtocolException("FORBIDDEN", "Чужой файл");
        var status = e.Payload.RequiredText("status");
        if (status is not ("completed" or "failed"))
            throw new ProtocolException("VALIDATION_ERROR", "status: completed или failed");
        var now = Now();
        if (transfer.Status is "completed" or "failed" or "expired" or "cancelled")
        {
            if (transfer.Status == status)
            {
                await SendAsync(connection, "file.result.ack", new { transferId = transfer.Id, status = transfer.Status }, ct, e.Id);
                return;
            }
            throw new ProtocolException("CONFLICT", "Передача уже завершена с другим статусом");
        }
        if (status == "completed")
        {
            var reported = e.Payload.Text("sha256")?.ToLowerInvariant();
            if (reported is null || reported.Length != 64 || !reported.All(Uri.IsHexDigit))
                throw new ProtocolException("VALIDATION_ERROR", "Для завершения передачи нужен SHA-256");
            if (transfer.Sha256 is not null && !string.Equals(transfer.Sha256, reported, StringComparison.OrdinalIgnoreCase))
            {
                transfer.Status = "failed";
                transfer.Error = "HASH_MISMATCH";
                transfer.UpdatedAt = now;
                _store.SaveFileTransfer(transfer);
                _store.Audit(now, "workstation", ws.Id, "workstation", "file.result", "file_transfer", transfer.Id,
                    ws.ClassroomId, "failed", "HASH_MISMATCH");
                await SendAsync(connection, "file.result.ack", new { transferId = transfer.Id, status = "failed", code = "HASH_MISMATCH" }, ct, e.Id);
                await PublishEventAsync("file.failed", new { transferId = transfer.Id, error = "HASH_MISMATCH" },
                    ws.ClassroomId, ws.Id, "warning", ct);
                return;
            }
            if (transfer.Sha256 is null)
            {
                foreach (var t in _store.ListFileTransfers(transfer.BatchId).Where(t => t.Sha256 is null))
                {
                    t.Sha256 = reported;
                    t.UpdatedAt = now;
                    _store.SaveFileTransfer(t);
                }
            }
            transfer.Sha256 = reported;
            transfer.Status = "completed";
            transfer.BytesDone = transfer.SizeBytes;
            transfer.Error = null;
        }
        else
        {
            transfer.Status = "failed";
            transfer.Error = e.Payload.Text("error") ?? "Клиент сообщил об ошибке";
        }
        transfer.UpdatedAt = now;
        _store.SaveFileTransfer(transfer);
        _store.Audit(now, "workstation", ws.Id, "workstation", "file.result", "file_transfer", transfer.Id,
            ws.ClassroomId, status == "completed" ? "success" : "failed", transfer.Error);
        await SendAsync(connection, "file.result.ack", new { transferId = transfer.Id, status = transfer.Status }, ct, e.Id);
        await PublishEventAsync(status == "completed" ? "file.completed" : "file.failed", new
        {
            transferId = transfer.Id, batchId = transfer.BatchId, status = transfer.Status, error = transfer.Error,
        }, ws.ClassroomId, ws.Id, status == "failed" ? "warning" : "info", ct);
    }
}
