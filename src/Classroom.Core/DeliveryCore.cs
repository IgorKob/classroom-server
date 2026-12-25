using System.Security.Cryptography;
using System.Text.Json;
using Classroom.Contracts;
using Classroom.Manager;

namespace Classroom.Core;

public sealed partial class ServerCore
{
    private readonly SemaphoreSlim _deliveryGate = new(1, 1);

    private object ViewDelivery(DeliveryRecord d)
    {
        var targets = _store.ListDeliveryTargets(d.Id).Select(t =>
        {
            var ws = _store.GetWorkstationById(t.WorkstationId);
            var bytesDone = t.Status == "delivered" ? d.SizeBytes : Math.Min(t.BytesDone, d.SizeBytes);
            return (object)new
            {
                workstationId = t.WorkstationId, displayName = ws?.DisplayName ?? ws?.Name ?? t.WorkstationId,
                status = t.Status, error = t.Error, deliveredAt = t.DeliveredAt,
                bytesDone, sizeBytes = d.SizeBytes, progress = d.SizeBytes == 0 ? 0 : bytesDone * 100 / d.SizeBytes,
            };
        }).ToList();
        var states = _store.ListDeliveryTargets(d.Id).Select(t => t.Status).ToList();
        var status = d.State;
        if (d.State == "ready")
        {
            status = states.Count == 0 ? "failed"
                : states.All(x => x == "delivered") ? "delivered"
                : states.Any(x => x == "delivered") && states.Any(x => x is "waiting" or "failed") ? "partial"
                : states.Any(x => x == "waiting") ? "waiting"
                : states.Any(x => x == "failed") ? "failed"
                : d.State;
        }
        return new
        {
            id = d.Id, initiatorId = d.InitiatorId, text = d.Text, status,
            state = d.State, createdAt = d.CreatedAt, updatedAt = d.UpdatedAt, expiresAt = d.ExpiresAt,
            retryOf = d.RetryOf, targets,
            attachment = d.FileName is null ? null : new
            {
                fileName = d.FileName, sizeBytes = d.SizeBytes, sha256 = d.Sha256, uploaded = d.State != "draft",
            },
        };
    }

    public IReadOnlyList<object> ListDeliveries(AuthContext? auth, int limit = 100)
    {
        var ctx = RequireUser(auth);
        return _store.ListDeliveries(ctx.Actor.IsAdmin ? null : ctx.Actor.Id, limit)
            .Select(d => (object)ViewDelivery(d)).ToList();
    }

    public object GetDeliveryView(AuthContext? auth, string id)
    {
        var ctx = RequireUser(auth);
        var delivery = _store.GetDelivery(id) ?? throw new ProtocolException("NOT_FOUND", "Отправление не найдено");
        if (!ctx.Actor.IsAdmin && delivery.InitiatorId != ctx.Actor.Id)
            throw new ProtocolException("FORBIDDEN", "Отправление другого сотрудника недоступно");
        return ViewDelivery(delivery);
    }

    public async Task<object> CreateDeliveryAsync(AuthContext? auth, JsonElement body, string? suppliedKey,
        CancellationToken ct = default)
    {
        var ctx = RequireUser(auth);
        var targets = DeliveryTargetIds(body);
        var text = body.Text("text")?.Trim() ?? "";
        if (text.Length > 4000) throw new ProtocolException("VALIDATION_ERROR", "Текст не должен превышать 4000 символов");
        string? fileName = null;
        long sizeBytes = 0;
        string? sha256 = null;
        if (body.TryProp("attachment", out var attachment) && attachment.ValueKind != JsonValueKind.Null)
        {
            if (attachment.ValueKind != JsonValueKind.Object) throw new ProtocolException("VALIDATION_ERROR", "attachment должен быть объектом");
            fileName = SafeDeliveryFileName(attachment.RequiredText("fileName"));
            sizeBytes = attachment.Long("sizeBytes") ?? throw new ProtocolException("VALIDATION_ERROR", "Не указан размер файла");
            if (sizeBytes is < 0 or > 53_687_091_200) throw new ProtocolException("VALIDATION_ERROR", "Недопустимый размер файла");
            sha256 = attachment.Text("sha256")?.ToLowerInvariant();
            if (sha256 is not null && (sha256.Length != 64 || !sha256.All(Uri.IsHexDigit)))
                throw new ProtocolException("VALIDATION_ERROR", "Некорректный SHA-256");
        }
        if (text.Length == 0 && fileName is null)
            throw new ProtocolException("VALIDATION_ERROR", "Нужен текст или файл");

        await _deliveryGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var key = suppliedKey?.Trim();
            if (key?.Length > 128) throw new ProtocolException("VALIDATION_ERROR", "Ключ идемпотентности слишком длинный");
            if (!string.IsNullOrEmpty(key) && _store.GetDeliveryByIdempotency(ctx.Actor.Id, key) is { } existing)
                return ViewDelivery(existing);

            var stations = ResolveTransferScope(ctx.Actor, targets, requireLease: true);
            foreach (var ws in stations)
            {
                if (!Online(ws.Id)) throw new ProtocolException("TARGET_OFFLINE", $"ПК не в сети: {ws.DisplayName}");
                if (_store.GetModules(ws.Id).All(m => !string.Equals(m.Module, "delivery", StringComparison.Ordinal)))
                    throw new ProtocolException("MODULE_UNAVAILABLE", $"ПК не поддерживает получение сообщений: {ws.DisplayName}");
            }
            var now = Now();
            var expiresAt = now + DeliveryTtlHours() * 3_600_000L;
            if (fileName is not null)
            {
                var quota = SettingLong("file.vps_quota_bytes", 1_073_741_824);
                if (quota <= 0 || _store.GetVpsReservedBytes(now) + _store.DeliveryReservedBytes(now) +
                    _store.StaffReservedBytes(now) + sizeBytes > quota)
                    throw new ProtocolException("QUOTA_EXCEEDED", "Недостаточно места для файла");
            }
            key ??= "auto-" + NewId();
            var id = NewId();
            var delivery = new DeliveryRecord
            {
                Id = id, InitiatorId = ctx.Actor.Id, IdempotencyKey = key, Text = text, FileName = fileName,
                SizeBytes = sizeBytes, Sha256 = sha256, StorageKey = fileName is null ? null : "delivery-" + id,
                State = fileName is null ? "ready" : "draft", CreatedAt = now, UpdatedAt = now, ExpiresAt = expiresAt,
                RetryOf = body.Text("retryOf"),
            };
            var rows = stations.Select(w => new DeliveryTargetRecord(id, w.Id, "waiting", null, null, now)).ToList();
            _store.InsertDelivery(delivery, rows);
            _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "delivery.create", "delivery", id,
                stations[0].ClassroomId, detailsJson: JsonSerializer.Serialize(new { targets = targets.Count, fileName, sizeBytes }));
            if (delivery.State == "ready") await PushDeliveryAsync(delivery, ct).ConfigureAwait(false);
            await NotifyDeliveryAsync(ctx.Actor.Id, id).ConfigureAwait(false);
            return ViewDelivery(delivery);
        }
        finally
        {
            _deliveryGate.Release();
        }
    }

    public async Task<object> UploadDeliveryAsync(AuthContext? auth, string id, Stream body, long? contentLength,
        CancellationToken ct = default)
    {
        var ctx = RequireDeliveryOwner(auth, id);
        await _deliveryGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var delivery = _store.GetDelivery(id) ?? throw new ProtocolException("NOT_FOUND", "Отправление не найдено");
            if (delivery.FileName is null) throw new ProtocolException("VALIDATION_ERROR", "У отправления нет файла");
            if (delivery.State != "draft") throw new ProtocolException("CONFLICT", "Файл уже загружен или отправление отменено");
            var now = Now();
            if (delivery.ExpiresAt <= now) throw new ProtocolException("EXPIRED", "Срок отправления истёк");
            if (contentLength is not null && contentLength != delivery.SizeBytes)
                throw new ProtocolException("SIZE_MISMATCH", "Content-Length не совпадает с размером файла");
            var finalPath = StoredFilePath(delivery.StorageKey!);
            var tempPath = finalPath + "." + NewId() + ".upload";
            Directory.CreateDirectory(_fileDirectory);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            var completed = false;
            try
            {
                await using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536,
                                 FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    var buffer = new byte[65536];
                    while (true)
                    {
                        var read = await body.ReadAsync(buffer, ct).ConfigureAwait(false);
                        if (read == 0) break;
                        total += read;
                        if (total > delivery.SizeBytes) throw new ProtocolException("SIZE_MISMATCH", "Файл больше заявленного размера");
                        hash.AppendData(buffer, 0, read);
                        await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    }
                }
                if (total != delivery.SizeBytes) throw new ProtocolException("SIZE_MISMATCH", "Файл меньше заявленного размера");
                var digest = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
                if (delivery.Sha256 is not null && !string.Equals(delivery.Sha256, digest, StringComparison.OrdinalIgnoreCase))
                    throw new ProtocolException("HASH_MISMATCH", "SHA-256 файла не совпадает");
                File.Move(tempPath, finalPath, true);
                completed = true;
                delivery.Sha256 = digest;
                delivery.State = "ready";
                delivery.UpdatedAt = now;
                _store.SaveDelivery(delivery);
                _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "delivery.upload", "delivery", id, null,
                    detailsJson: JsonSerializer.Serialize(new { sizeBytes = total, sha256 = digest }));
                await PushDeliveryAsync(delivery, ct).ConfigureAwait(false);
                await NotifyDeliveryAsync(ctx.Actor.Id, id).ConfigureAwait(false);
                return ViewDelivery(delivery);
            }
            finally
            {
                if (!completed) TryDelete(tempPath);
            }
        }
        finally
        {
            _deliveryGate.Release();
        }
    }

    public async Task<object> CancelDeliveryAsync(AuthContext? auth, string id, CancellationToken ct = default)
    {
        RequireDeliveryOwner(auth, id);
        await _deliveryGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var delivery = _store.GetDelivery(id) ?? throw new ProtocolException("NOT_FOUND", "Отправление не найдено");
            if (delivery.State is not ("draft" or "ready"))
                throw new ProtocolException("CONFLICT", "Отправление уже завершено");
            var now = Now();
            foreach (var target in _store.ListDeliveryTargets(id).Where(t => t.Status == "waiting"))
                _store.SaveDeliveryTarget(target with { Status = "cancelled", UpdatedAt = now });
            if (delivery.StorageKey is not null) TryDelete(StoredFilePath(delivery.StorageKey));
            delivery.State = "cancelled";
            delivery.UpdatedAt = now;
            _store.SaveDelivery(delivery);
            await NotifyDeliveryAsync(delivery.InitiatorId, id).ConfigureAwait(false);
            return ViewDelivery(delivery);
        }
        finally
        {
            _deliveryGate.Release();
        }
    }

    public async Task<object> RetryDeliveryAsync(AuthContext? auth, string id, string? suppliedKey,
        CancellationToken ct = default)
    {
        var ctx = RequireUser(auth);
        await _deliveryGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var key = suppliedKey?.Trim();
            if (!string.IsNullOrEmpty(key) && _store.GetDeliveryByIdempotency(ctx.Actor.Id, key) is { } existing)
                return ViewDelivery(existing);
            var old = _store.GetDelivery(id) ?? throw new ProtocolException("NOT_FOUND", "Отправление не найдено");
            if (!ctx.Actor.IsAdmin && old.InitiatorId != ctx.Actor.Id)
                throw new ProtocolException("FORBIDDEN", "Отправление другого сотрудника недоступно");
            var now = Now();
            if (old.ExpiresAt <= now) throw new ProtocolException("EXPIRED", "Срок отправления истёк");
            var retryTargets = _store.ListDeliveryTargets(id).Where(t => t.Status is "failed" or "waiting").ToList();
            if (retryTargets.Count == 0) throw new ProtocolException("CONFLICT", "Нет получателей для повтора");
            if (old.FileName is not null)
            {
                if (old.State != "ready" || old.StorageKey is null || !File.Exists(StoredFilePath(old.StorageKey)))
                    throw new ProtocolException("EXPIRED", "Файл больше недоступен");
                var quota = SettingLong("file.vps_quota_bytes", 1_073_741_824);
                if (quota <= 0 || _store.GetVpsReservedBytes(now) + _store.DeliveryReservedBytes(now) +
                    _store.StaffReservedBytes(now) + old.SizeBytes > quota)
                    throw new ProtocolException("QUOTA_EXCEEDED", "Недостаточно места для повтора файла");
            }
            key ??= "auto-" + NewId();
            var newId = NewId();
            var copy = new DeliveryRecord
            {
                Id = newId, InitiatorId = ctx.Actor.Id, IdempotencyKey = key, Text = old.Text, FileName = old.FileName,
                SizeBytes = old.SizeBytes, Sha256 = old.Sha256, StorageKey = old.FileName is null ? null : "delivery-" + newId,
                State = old.FileName is null ? "ready" : "ready", CreatedAt = now, UpdatedAt = now,
                ExpiresAt = now + DeliveryTtlHours() * 3_600_000L, RetryOf = id,
            };
            if (old.FileName is not null)
                File.Copy(StoredFilePath(old.StorageKey!), StoredFilePath(copy.StorageKey!), true);
            foreach (var target in retryTargets.Where(t => t.Status == "waiting"))
                _store.SaveDeliveryTarget(target with { Status = "cancelled", UpdatedAt = now });
            _store.InsertDelivery(copy, retryTargets.Select(t =>
                new DeliveryTargetRecord(newId, t.WorkstationId, "waiting", null, null, now)).ToList());
            await PushDeliveryAsync(copy, ct).ConfigureAwait(false);
            await NotifyDeliveryAsync(ctx.Actor.Id, newId).ConfigureAwait(false);
            return ViewDelivery(copy);
        }
        finally
        {
            _deliveryGate.Release();
        }
    }

    public (FileStream Stream, DeliveryRecord Delivery) OpenDeliveryFile(string id, string workstationId, string capability)
    {
        ValidateFileCapability(capability, "delivery", id + ":" + workstationId);
        var delivery = _store.GetDelivery(id) ?? throw new ProtocolException("NOT_FOUND", "Отправление не найдено");
        var target = _store.GetDeliveryTarget(id, workstationId)
                     ?? throw new ProtocolException("FORBIDDEN", "ПК не является получателем");
        if (delivery.FileName is null || delivery.State != "ready" || delivery.StorageKey is null)
            throw new ProtocolException("CONFLICT", "Файл ещё не готов");
        if (delivery.ExpiresAt <= Now()) throw new ProtocolException("EXPIRED", "Срок отправления истёк");
        if (target.Status is not ("waiting" or "delivered")) throw new ProtocolException("CONFLICT", "Получение отменено");
        var path = StoredFilePath(delivery.StorageKey);
        if (!File.Exists(path)) throw new ProtocolException("NOT_FOUND", "Файл уже удалён");
        var ws = _store.GetWorkstationById(workstationId);
        _store.Audit(Now(), "workstation", workstationId, "workstation", "delivery.download", "delivery", id, ws?.ClassroomId);
        return (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan), delivery);
    }

    private async Task DeliveryAckAsync(ClientConnection connection, WorkstationRecord ws, Envelope e, CancellationToken ct)
    {
        var id = e.Payload.RequiredText("deliveryId");
        var status = e.Payload.RequiredText("status");
        if (status is not ("delivered" or "failed"))
            throw new ProtocolException("VALIDATION_ERROR", "status: delivered или failed");
        var delivery = _store.GetDelivery(id) ?? throw new ProtocolException("NOT_FOUND", "Отправление не найдено");
        var target = _store.GetDeliveryTarget(id, ws.Id) ?? throw new ProtocolException("FORBIDDEN", "Чужое отправление");
        if (target.Status == status)
        {
            await SendAsync(connection, "delivery.ack", new { deliveryId = id, status }, ct, e.Id);
            return;
        }
        if (delivery.State != "ready" || target.Status != "waiting" || delivery.ExpiresAt <= Now())
            throw new ProtocolException("CONFLICT", "Отправление уже завершено");
        var now = Now();
        var error = status == "failed" ? (e.Payload.Text("error") ?? "ПК не подтвердил получение") : null;
        if (error is { Length: > 500 }) error = error[..500];
        _store.SaveDeliveryTarget(target with
        {
            Status = status, Error = error, DeliveredAt = status == "delivered" ? now : null, UpdatedAt = now,
            BytesDone = status == "delivered" ? delivery.SizeBytes : target.BytesDone,
        });
        delivery.UpdatedAt = now;
        _store.SaveDelivery(delivery);
        _store.Audit(now, "workstation", ws.Id, "workstation", "delivery.ack", "delivery", id, ws.ClassroomId,
            status == "failed" ? "failed" : "success", error);
        await SendAsync(connection, "delivery.ack", new { deliveryId = id, status }, ct, e.Id);
        await NotifyDeliveryAsync(delivery.InitiatorId, id).ConfigureAwait(false);
    }

    private async Task DeliveryProgressAsync(ClientConnection connection, WorkstationRecord ws, Envelope e,
        CancellationToken ct)
    {
        var id = e.Payload.RequiredText("deliveryId");
        var delivery = _store.GetDelivery(id) ?? throw new ProtocolException("NOT_FOUND", "Отправление не найдено");
        var target = _store.GetDeliveryTarget(id, ws.Id) ?? throw new ProtocolException("FORBIDDEN", "Чужое отправление");
        if (delivery.FileName is null || delivery.SizeBytes <= 0)
            throw new ProtocolException("VALIDATION_ERROR", "У отправления нет файла");
        var bytesDone = e.Payload.Long("bytesDone") ?? throw new ProtocolException("VALIDATION_ERROR", "bytesDone обязателен");
        if (bytesDone < 0 || bytesDone > delivery.SizeBytes)
            throw new ProtocolException("VALIDATION_ERROR", "bytesDone вне диапазона");
        if (target.Status != "waiting")
            throw new ProtocolException("CONFLICT", "Отправление уже завершено");
        if (bytesDone < target.BytesDone)
            throw new ProtocolException("CONFLICT", "Прогресс не может уменьшаться");
        var now = Now();
        if (delivery.ExpiresAt <= now) throw new ProtocolException("EXPIRED", "Срок отправления истёк");
        if (bytesDone > target.BytesDone)
        {
            target = target with { BytesDone = bytesDone, UpdatedAt = now };
            _store.SaveDeliveryTarget(target);
            delivery.UpdatedAt = now;
            _store.SaveDelivery(delivery);
        }
        var progress = bytesDone * 100 / delivery.SizeBytes;
        await SendAsync(connection, "delivery.progress.ack",
            new { deliveryId = id, bytesDone, sizeBytes = delivery.SizeBytes, progress }, ct, e.Id);
        await PublishEventAsync("delivery.progress",
            new { deliveryId = id, workstationId = ws.Id, bytesDone, sizeBytes = delivery.SizeBytes, progress, status = "waiting" },
            ws.ClassroomId, ws.Id, "info", ct, persist: false);
        await NotifyDeliveryAsync(delivery.InitiatorId, id).ConfigureAwait(false);
    }

    private async Task PushPendingDeliveriesAsync(string workstationId, CancellationToken ct = default)
    {
        foreach (var delivery in _store.ListDeliveriesForWorkstation(workstationId, Now()))
        {
            if (_store.GetModules(workstationId).All(m => m.Module != "delivery")) continue;
            await SendDeliveryAsync(delivery, workstationId, ct).ConfigureAwait(false);
        }
    }

    private async Task PushDeliveryAsync(DeliveryRecord delivery, CancellationToken ct)
    {
        foreach (var target in _store.ListDeliveryTargets(delivery.Id).Where(t => t.Status == "waiting"))
            if (Online(target.WorkstationId)) await SendDeliveryAsync(delivery, target.WorkstationId, ct).ConfigureAwait(false);
    }

    private Task SendDeliveryAsync(DeliveryRecord d, string workstationId, CancellationToken ct)
    {
        var expiresAt = Math.Min(d.ExpiresAt, FileCapabilityExpiry(d.ExpiresAt));
        var payload = new
        {
            deliveryId = d.Id, text = d.Text, expiresAt = d.ExpiresAt,
            attachment = d.FileName is null ? null : new
            {
                fileName = d.FileName, sizeBytes = d.SizeBytes, sha256 = d.Sha256,
                downloadUrl = $"/api/v1/deliveries/{Uri.EscapeDataString(d.Id)}/attachment?workstationId={Uri.EscapeDataString(workstationId)}",
                downloadToken = CreateFileCapability(d.Id + ":" + workstationId, "delivery", expiresAt),
            },
        };
        return SendToWorkstationAsync(workstationId, Envelope.Create("delivery.receive", payload), ct);
    }

    private async Task NotifyDeliveryAsync(string userId, string id)
    {
        var delivery = _store.GetDelivery(id);
        if (delivery is null) return;
        await SendToUserAsync(userId, Envelope.Create("delivery.updated", ViewDelivery(delivery)));
    }

    private async Task ExpireDeliveriesAsync(long now, CancellationToken ct)
    {
        foreach (var delivery in _store.ListExpiredDeliveries(now))
        {
            if (delivery.StorageKey is not null) TryDelete(StoredFilePath(delivery.StorageKey));
            foreach (var target in _store.ListDeliveryTargets(delivery.Id).Where(t => t.Status == "waiting"))
                _store.SaveDeliveryTarget(target with { Status = "expired", Error = "Срок отправления истёк", UpdatedAt = now });
            delivery.State = "expired";
            delivery.UpdatedAt = now;
            _store.SaveDelivery(delivery);
            await NotifyDeliveryAsync(delivery.InitiatorId, delivery.Id).ConfigureAwait(false);
        }
    }

    private AuthContext RequireDeliveryOwner(AuthContext? auth, string id)
    {
        var ctx = RequireUser(auth);
        var delivery = _store.GetDelivery(id) ?? throw new ProtocolException("NOT_FOUND", "Отправление не найдено");
        if (!ctx.Actor.IsAdmin && delivery.InitiatorId != ctx.Actor.Id)
            throw new ProtocolException("FORBIDDEN", "Отправление другого сотрудника недоступно");
        return ctx;
    }

    private static List<string> DeliveryTargetIds(JsonElement body)
    {
        if (!body.TryProp("workstationIds", out var value) || value.ValueKind != JsonValueKind.Array)
            throw new ProtocolException("VALIDATION_ERROR", "Нужен список workstationIds");
        var ids = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            var id = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
            if (string.IsNullOrWhiteSpace(id)) throw new ProtocolException("VALIDATION_ERROR", "Некорректный идентификатор ПК");
            if (!ids.Contains(id, StringComparer.Ordinal)) ids.Add(id);
        }
        if (ids.Count is 0 or > 500) throw new ProtocolException("VALIDATION_ERROR", "Нужно от 1 до 500 получателей");
        return ids;
    }

    private long DeliveryTtlHours() => Math.Clamp(SettingLong("retention.files_hours", 24), 1, 8760);

    private static string SafeDeliveryFileName(string name)
    {
        name = name.Trim();
        if (name.Length is < 1 or > 255 || name is "." or ".." || name.Any(c => c is '/' or '\\' or '\0' || char.IsControl(c)))
            throw new ProtocolException("VALIDATION_ERROR", "Недопустимое имя файла");
        return name;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
