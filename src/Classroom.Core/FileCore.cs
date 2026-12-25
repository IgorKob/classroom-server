using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Classroom.Contracts;
using Classroom.Manager;

namespace Classroom.Core;

public sealed partial class ServerCore
{
    private object ViewTransfer(FileTransferRecord t) => new
    {
        id = t.Id, batchId = t.BatchId, senderWorkstationId = t.SenderWorkstationId,
        recipientWorkstationId = t.RecipientWorkstationId, sourcePath = t.SourcePath, targetPath = t.TargetPath,
        fileName = t.FileName, sizeBytes = t.SizeBytes, sha256 = t.Sha256, transport = t.Transport,
        status = t.Status, expiresAt = t.ExpiresAt, bytesDone = t.BytesDone, progress = t.SizeBytes == 0 ? 0 : t.BytesDone * 100 / t.SizeBytes,
        error = t.Error, createdAt = t.CreatedAt, updatedAt = t.UpdatedAt,
    };

    private IReadOnlyList<WorkstationRecord> ResolveTransferScope(Actor actor, IReadOnlyList<string> ids, bool requireLease)
    {
        var stations = new List<WorkstationRecord>();
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            var w = _store.GetWorkstationById(id) ?? throw new ProtocolException("NOT_FOUND", $"ПК не найден: {id}");
            if (w.DeletedAt is not null || w.RegistrationStatus != "active" || w.AdminStatus != "active")
                throw new ProtocolException("TARGET_OFFLINE", $"ПК недоступен для передачи: {id}");
            if (!actor.IsAdmin)
            {
                if (!actor.IsTeacher || w.ClassroomId is null)
                    throw new ProtocolException("FORBIDDEN", "Нет доступа к ПК");
                EnsureClassroomAccess(actor, w.ClassroomId);
                if (requireLease) EnsureLease(actor, w.ClassroomId);
            }
            stations.Add(w);
        }
        return stations;
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string value)
    {
        var s = value.Replace('-', '+').Replace('_', '/');
        s = s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=');
        return Convert.FromBase64String(s);
    }

    private string CreateFileCapability(string objectId, string purpose, long expiresAt)
    {
        var body = Encoding.UTF8.GetBytes($"{objectId}|{purpose}|{expiresAt}");
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(_signingSecret), body);
        return Base64Url(body) + "." + Base64Url(mac);
    }

    private string ValidateFileCapability(string value, string purpose, string objectId)
    {
        var parts = value.Split('.', 2);
        if (parts.Length != 2) throw new ProtocolException("AUTH_INVALID", "Некорректный файловый токен");
        byte[] body;
        try { body = FromBase64Url(parts[0]); }
        catch (FormatException) { throw new ProtocolException("AUTH_INVALID", "Некорректный файловый токен"); }
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(_signingSecret), body);
        byte[] signature;
        try { signature = FromBase64Url(parts[1]); }
        catch (FormatException) { throw new ProtocolException("AUTH_INVALID", "Некорректный файловый токен"); }
        if (!CryptographicOperations.FixedTimeEquals(expected, signature))
            throw new ProtocolException("AUTH_INVALID", "Подпись файлового токена неверна");
        var text = Encoding.UTF8.GetString(body);
        var sep = text.LastIndexOf('|');
        var sep2 = sep > 0 ? text.LastIndexOf('|', sep - 1) : -1;
        if (sep2 <= 0 || !long.TryParse(text[(sep + 1)..], out var expiresAt)) throw new ProtocolException("AUTH_INVALID", "Некорректный файловый токен");
        if (text[(sep2 + 1)..sep] != purpose || text[..sep2] != objectId)
            throw new ProtocolException("FORBIDDEN", "Токен не подходит к этой операции");
        if (expiresAt <= Now()) throw new ProtocolException("EXPIRED", "Срок действия файлового токена истёк");
        return objectId;
    }

    private long FileCapabilityExpiry(long transferExpiry)
    {
        var ttl = Math.Clamp(SettingLong("file.token_ttl_seconds", 900), 30, 86_400);
        return Math.Min(Now() + ttl * 1000, transferExpiry);
    }

    public IReadOnlyList<object> ListFileTransfers(AuthContext? auth, string? batchId = null, string? workstationId = null)
    {
        var ctx = RequireUser(auth);
        var allowed = AllowedClassroomIds(ctx.Actor).ToHashSet(StringComparer.Ordinal);
        return _store.ListFileTransfers(batchId, workstationId).Where(t =>
        {
            if (ctx.Actor.IsAdmin) return true;
            var s = _store.GetWorkstationById(t.SenderWorkstationId)?.ClassroomId;
            var r = _store.GetWorkstationById(t.RecipientWorkstationId)?.ClassroomId;
            return s is not null && allowed.Contains(s) && r is not null && allowed.Contains(r);
        }).Select(t => (object)ViewTransfer(t)).ToList();
    }

    public async Task<object> CreateFileTransfersAsync(AuthContext? auth, JsonElement body, CancellationToken ct = default)
    {
        var ctx = RequireUser(auth);
        if (!ctx.Actor.IsAdmin && !ctx.Actor.IsTeacher) throw new ProtocolException("FORBIDDEN", "Недостаточно прав для передачи файлов");
        var senderId = body.RequiredText("senderWorkstationId");
        var recipientIds = body.Texts("recipientWorkstationIds").Distinct(StringComparer.Ordinal).ToList();
        if (recipientIds.Count == 0) throw new ProtocolException("VALIDATION_ERROR", "Нужен хотя бы один получатель");
        if (recipientIds.Count > Math.Clamp(SettingLong("command.max_batch_targets", 500), 1, 10_000))
            throw new ProtocolException("VALIDATION_ERROR", "Слишком много получателей");
        if (recipientIds.Contains(senderId)) throw new ProtocolException("VALIDATION_ERROR", "Отправитель не может быть получателем");
        var allIds = new[] { senderId }.Concat(recipientIds).ToList();
        ResolveTransferScope(ctx.Actor, allIds, requireLease: true);
        var sourcePath = body.RequiredText("sourcePath");
        var targetPath = body.RequiredText("targetPath");
        if (sourcePath.Length > 2048 || targetPath.Length > 2048) throw new ProtocolException("VALIDATION_ERROR", "Слишком длинный путь");
        var fileName = body.RequiredText("fileName");
        if (fileName.Length > 255 || fileName.IndexOfAny(['/', '\\', '\0']) >= 0 || fileName is "." or ".." ||
            fileName.Any(char.IsControl)) throw new ProtocolException("VALIDATION_ERROR", "Некорректное имя файла");
        var size = body.Long("sizeBytes") ?? throw new ProtocolException("VALIDATION_ERROR", "sizeBytes обязателен");
        if (size is < 0 or > 50L * 1024 * 1024 * 1024) throw new ProtocolException("VALIDATION_ERROR", "Некорректный размер файла");
        var requestedSha = body.Text("sha256")?.ToLowerInvariant();
        if (requestedSha is not null && (requestedSha.Length != 64 || !requestedSha.All(Uri.IsHexDigit)))
            throw new ProtocolException("VALIDATION_ERROR", "sha256 должен быть 64 hex-символа");
        var requested = body.Text("transport") ?? "auto";
        if (requested is not ("auto" or "vps" or "lan")) throw new ProtocolException("VALIDATION_ERROR", "transport: auto, vps или lan");
        var now = Now();
        var quota = Math.Max(0, SettingLong("file.vps_quota_bytes", 1L * 1024 * 1024 * 1024));
        var reserved = _store.GetVpsReservedBytes(now) + _store.DeliveryReservedBytes(now) + _store.StaffReservedBytes(now);
        var fitsQuota = quota > 0 && reserved + size <= quota;
        var allowLan = SettingBool("file.allow_lan", true);
        var threshold = Math.Max(0, SettingLong("file.vps_threshold_bytes", 10L * 1024 * 1024));
        bool useVps;
        if (requested == "vps")
        {
            if (!fitsQuota) throw new ProtocolException("QUOTA_EXCEEDED", "Недостаточно квоты временного хранилища");
            useVps = true;
        }
        else if (requested == "lan")
        {
            if (!allowLan) throw new ProtocolException("TRANSPORT_UNAVAILABLE", "LAN-передачи отключены");
            useVps = false;
        }
        else
        {
            useVps = size <= threshold && fitsQuota;
            if (!useVps && !allowLan && fitsQuota) useVps = true;
            if (!useVps && !allowLan) throw new ProtocolException("NO_TRANSPORT", "Нет доступного способа передачи файла");
        }
        var expiresAt = now + Math.Max(1, SettingLong("retention.files_hours", 24)) * 3_600_000L;
        var batchId = NewId();
        var transfers = recipientIds.Select(id => new FileTransferRecord
        {
            Id = NewId(), BatchId = batchId, SenderWorkstationId = senderId, RecipientWorkstationId = id,
            SourcePath = sourcePath, TargetPath = targetPath, FileName = fileName, SizeBytes = size,
            Sha256 = requestedSha, Transport = useVps ? "vps" : "lan",
            Status = useVps ? "awaiting_upload" : "awaiting_lan", ExpiresAt = expiresAt, BytesDone = 0,
            StorageKey = useVps ? batchId : null, CreatedAt = now, UpdatedAt = now,
        }).ToList();
        _store.InsertFileTransfers(transfers);
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "file.transfer.create", "file_batch", batchId,
            detailsJson: JsonSerializer.Serialize(new { transport = transfers[0].Transport, recipients = transfers.Count, sizeBytes = size, fileName }));
        foreach (var id in allIds) await SendFileInstructionsAsync(id, now, ct);
        return new { batchId, transport = transfers[0].Transport, transfers = transfers.Select(ViewTransfer).ToList() };
    }

    private async Task SendFileInstructionsAsync(string workstationId, long now, CancellationToken ct)
    {
        var ws = _store.GetWorkstationById(workstationId);
        if (ws is null || ws.RegistrationStatus != "active" || ws.AdminStatus != "active" || ws.DeletedAt is not null) return;
        var transfers = _store.ListFileTransfers(workstationId: workstationId).Where(t => t.ExpiresAt > now).ToList();
        foreach (var group in transfers.Where(t => t.Transport == "vps" && t.Status == "awaiting_upload" && t.SenderWorkstationId == ws.Id)
                     .GroupBy(t => t.BatchId!).Where(g => g.Key is not null))
        {
            var first = group.First();
            var capability = CreateFileCapability(group.Key!, "upload", FileCapabilityExpiry(first.ExpiresAt));
            await SendToWorkstationAsync(ws.Id, Envelope.Create("file.upload", new
            {
                batchId = group.Key, transferIds = group.Select(t => t.Id).ToList(), fileName = first.FileName,
                sizeBytes = first.SizeBytes, sha256 = first.Sha256, expiresAt = first.ExpiresAt,
                method = "PUT", url = $"/api/v1/file-batches/{group.Key}/content", token = capability,
            }), ct);
        }
        foreach (var t in transfers.Where(t => t.Transport == "vps" && t.RecipientWorkstationId == ws.Id &&
                                                  t.Status is "ready" or "downloading"))
        {
            var capability = CreateFileCapability(t.Id, "download", FileCapabilityExpiry(t.ExpiresAt));
            await SendToWorkstationAsync(ws.Id, Envelope.Create("file.download", new
            {
                transferId = t.Id, batchId = t.BatchId, fileName = t.FileName, sizeBytes = t.SizeBytes,
                sha256 = t.Sha256, expiresAt = t.ExpiresAt, method = "GET",
                url = $"/api/v1/file-transfers/{t.Id}/content", token = capability,
            }), ct);
        }
        foreach (var t in transfers.Where(t => t.Transport == "lan" && t.Status is "awaiting_lan" or "transferring"))
        {
            if (t.SenderWorkstationId != ws.Id && t.RecipientWorkstationId != ws.Id) continue;
            await SendToWorkstationAsync(ws.Id, Envelope.Create("file.lan.offer", new
            {
                transferId = t.Id, batchId = t.BatchId, senderWorkstationId = t.SenderWorkstationId,
                recipientWorkstationId = t.RecipientWorkstationId, sourcePath = t.SourcePath, targetPath = t.TargetPath,
                fileName = t.FileName, sizeBytes = t.SizeBytes, sha256 = t.Sha256, expiresAt = t.ExpiresAt,
            }), ct);
        }
    }
}
