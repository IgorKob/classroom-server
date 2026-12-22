using System.Text.Json;
using Classroom.Contracts;
using Classroom.Manager;

namespace Classroom.Core;

public sealed partial class ServerCore
{
    private async Task DispatchCommandAsync(CommandRecord command, CancellationToken ct)
    {
        var now = Now();
        if (command.Status != "queued") return;
        if (command.ExpiresAt <= now)
        {
            command.Status = "expired";
            command.CompletedAt = command.ExpiresAt;
            command.ErrorCode = "EXPIRED";
            command.ErrorMessage = "Срок действия команды истёк";
            command.UpdatedAt = now;
            _store.SaveCommand(command);
            _store.AddCommandTransition(command.Id, "queued", command.Status, now, null);
            await CommandChangedAsync(command, "expired", ct);
            return;
        }

        ClientConnection? connection;
        lock (_gate) _workstationConnections.TryGetValue(command.WorkstationId, out connection);
        if (connection is null)
        {
            if (command.Mode == "immediate")
            {
                command.Status = "failed";
                command.CompletedAt = now;
                command.ErrorCode = "TARGET_OFFLINE";
                command.ErrorMessage = "ПК не в сети";
                command.UpdatedAt = now;
                _store.SaveCommand(command);
                _store.AddCommandTransition(command.Id, "queued", command.Status, now, null);
                await CommandChangedAsync(command, "failed", ct);
            }
            return;
        }

        command.Status = "dispatched";
        command.UpdatedAt = now;
        _store.SaveCommand(command);
        _store.AddCommandTransition(command.Id, "queued", command.Status, now, null);
        try
        {
            await connection.SendAsync(Envelope.Create("command.dispatch", new
            {
                commandId = command.Id, command.BatchId, command.Mode, command.Module, command.Action,
                parameters = ParseJson(command.ParametersJson), command.IssuedAt, command.ExpiresAt,
                command.RetryOf, command.Attempt,
            }, correlationId: command.Id), ct);
        }
        catch
        {
            await connection.CloseAsync("Ошибка отправки команды");
            command.Status = command.Mode == "immediate" ? "failed" : "queued";
            command.CompletedAt = command.Mode == "immediate" ? now : null;
            command.ErrorCode = command.Mode == "immediate" ? "DISPATCH_FAILED" : null;
            command.ErrorMessage = command.Mode == "immediate" ? "Не удалось отправить команду" : null;
            command.UpdatedAt = now;
            _store.SaveCommand(command);
            _store.AddCommandTransition(command.Id, "dispatched", command.Status, now, null);
            await CommandChangedAsync(command, command.Status, ct);
            return;
        }
        await CommandChangedAsync(command, "dispatched", ct);
    }

    private async Task CommandChangedAsync(CommandRecord command, string eventSuffix, CancellationToken ct)
    {
        await RefreshBatchAsync(command.BatchId, Now(), ct);
        var batch = _store.GetBatch(command.BatchId)!;
        var ws = _store.GetWorkstationById(command.WorkstationId);
        var terminal = IsTerminal(command.Status);
        await PublishEventAsync(terminal ? "command.completed" : "command.status", new
        {
            commandId = command.Id, batchId = command.BatchId, workstationId = command.WorkstationId,
            command.Status, eventSuffix, progress = command.Progress, errorCode = command.ErrorCode,
        }, ws?.ClassroomId, ws?.Id, command.Status == "failed" ? "warning" : "info", ct, persist: terminal);
        await SendToUserAsync(batch.InitiatorId, Envelope.Create("command.updated", new
        {
            command = ViewCommand(command), batchStatus = batch.Status, batchCompletedAt = batch.CompletedAt,
        }), ct);
    }

    private CommandRecord OwnedCommand(WorkstationRecord ws, string id)
    {
        var command = _store.GetCommand(id) ?? throw new ProtocolException("NOT_FOUND", "Команда не найдена");
        if (command.WorkstationId != ws.Id) throw new ProtocolException("FORBIDDEN", "Команда адресована другому ПК");
        return command;
    }

    private async Task CommandAckAsync(ClientConnection connection, WorkstationRecord ws, Envelope e, CancellationToken ct)
    {
        var command = OwnedCommand(ws, e.Payload.RequiredText("commandId"));
        var now = Now();
        if (!IsTerminal(command.Status) && command.Status != "unknown")
        {
            var old = command.Status;
            command.AcknowledgedAt ??= now;
            command.DeliveredAt ??= now;
            if (command.Status is "queued" or "dispatched") command.Status = "delivered";
            command.UpdatedAt = now;
            _store.SaveCommand(command);
            if (old != command.Status) _store.AddCommandTransition(command.Id, old, command.Status, now, null);
            await CommandChangedAsync(command, "ack", ct);
        }
        await SendAsync(connection, "command.acknowledged", new { commandId = command.Id, status = command.Status }, ct, e.Id);
    }

    private async Task CommandProgressAsync(ClientConnection connection, WorkstationRecord ws, Envelope e, CancellationToken ct)
    {
        var command = OwnedCommand(ws, e.Payload.RequiredText("commandId"));
        if (IsTerminal(command.Status)) return;
        var progress = e.Payload.Int("progress") ?? throw new ProtocolException("VALIDATION_ERROR", "progress обязателен");
        if (progress is < 0 or > 100) throw new ProtocolException("VALIDATION_ERROR", "progress: от 0 до 100");
        var now = Now();
        var old = command.Status;
        command.Progress = progress;
        command.AcknowledgedAt ??= now;
        command.DeliveredAt ??= now;
        if (old is "queued" or "dispatched" or "delivered" or "unknown")
        {
            command.Status = "running";
            command.StartedAt ??= now;
        }
        command.UpdatedAt = now;
        _store.SaveCommand(command);
        if (old != command.Status) _store.AddCommandTransition(command.Id, old, command.Status, now, null);
        await CommandChangedAsync(command, "progress", ct);
        await SendAsync(connection, "command.progress.ack", new { commandId = command.Id, progress }, ct, e.Id);
    }

    private async Task CommandResultAsync(ClientConnection connection, WorkstationRecord ws, Envelope e, CancellationToken ct)
    {
        var command = OwnedCommand(ws, e.Payload.RequiredText("commandId"));
        var status = e.Payload.RequiredText("status");
        if (status is not ("succeeded" or "failed" or "cancelled"))
            throw new ProtocolException("VALIDATION_ERROR", "status: succeeded, failed или cancelled");
        var now = Now();
        if (IsTerminal(command.Status))
        {
            if (command.Status == status)
            {
                await SendAsync(connection, "command.result.ack", new { commandId = command.Id, status = command.Status, duplicate = true }, ct, e.Id);
                return;
            }
            throw new ProtocolException("CONFLICT", "Команда уже завершена с другим статусом");
        }
        var old = command.Status;
        command.Status = status;
        command.CompletedAt = now;
        command.UpdatedAt = now;
        if (status == "succeeded") command.Progress = 100;
        if (e.Payload.TryProp("result", out var result))
            command.ResultJson = result.ValueKind == JsonValueKind.Null ? null : result.GetRawText();
        var errorCode = e.Payload.Text("errorCode");
        var errorMessage = e.Payload.Text("errorMessage");
        if (status == "failed")
        {
            command.ErrorCode = string.IsNullOrWhiteSpace(errorCode) ? "CLIENT_ERROR" : errorCode;
            command.ErrorMessage = errorMessage ?? "Ошибка выполнения на клиенте";
        }
        else if (status == "cancelled")
        {
            command.ErrorCode = null;
            command.ErrorMessage = null;
        }
        command.CancelRequested = false;
        _store.SaveCommand(command);
        _store.AddCommandTransition(command.Id, old, status, now, null);
        _store.Audit(now, "workstation", ws.Id, "workstation", "command.result", "command", command.Id,
            ws.ClassroomId, status == "failed" ? "failed" : "success", command.ErrorCode);
        await CommandChangedAsync(command, "result", ct);
        await SendAsync(connection, "command.result.ack", new { commandId = command.Id, status }, ct, e.Id);
    }

    private async Task CommandUnknownAsync(ClientConnection connection, WorkstationRecord ws, Envelope e, CancellationToken ct)
    {
        var command = OwnedCommand(ws, e.Payload.RequiredText("commandId"));
        if (IsTerminal(command.Status)) return;
        var now = Now();
        var old = command.Status;
        command.Status = "unknown";
        command.ErrorCode = "UNKNOWN_OUTCOME";
        command.ErrorMessage = "Клиент не подтвердил результат; автоматический повтор запрещён";
        command.UpdatedAt = now;
        _store.SaveCommand(command);
        if (old != command.Status) _store.AddCommandTransition(command.Id, old, command.Status, now, null);
        await CommandChangedAsync(command, "unknown", ct);
    }

    private async Task CommandCancelRejectAsync(ClientConnection connection, WorkstationRecord ws, Envelope e, CancellationToken ct)
    {
        var command = OwnedCommand(ws, e.Payload.RequiredText("commandId"));
        if (!command.CancelRequested) return;
        command.CancelRequested = false;
        command.UpdatedAt = Now();
        _store.SaveCommand(command);
        await PublishEventAsync("command.cancel.rejected", new
        {
            commandId = command.Id, batchId = command.BatchId, reason = e.Payload.Text("reason"),
        }, ws.ClassroomId, ws.Id, "warning", ct, persist: false);
    }

    public async Task<object> CancelCommandAsync(AuthContext? auth, string id, CancellationToken ct = default)
    {
        var ctx = RequireUser(auth);
        var command = _store.GetCommand(id) ?? throw new ProtocolException("NOT_FOUND", "Команда не найдена");
        var batch = _store.GetBatch(command.BatchId)!;
        if (!ctx.Actor.IsAdmin && batch.InitiatorId != ctx.Actor.Id)
            throw new ProtocolException("FORBIDDEN", "Отменить команду может инициатор или администратор");
        if (IsTerminal(command.Status)) throw new ProtocolException("CONFLICT", "Команда уже завершена");
        var now = Now();
        if (command.Status == "queued")
        {
            var old = command.Status;
            command.Status = "cancelled";
            command.CompletedAt = now;
            command.UpdatedAt = now;
            _store.SaveCommand(command);
            _store.AddCommandTransition(command.Id, old, command.Status, now, null);
            _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "command.cancel", "command", command.Id);
            await CommandChangedAsync(command, "cancelled", ct);
            return ViewCommand(command);
        }
        if (command.CancelRequested) return ViewCommand(command);
        ClientConnection? connection;
        lock (_gate) _workstationConnections.TryGetValue(command.WorkstationId, out connection);
        if (connection is null) throw new ProtocolException("TARGET_OFFLINE", "ПК не в сети — отмена не может быть доставлена");
        command.CancelRequested = true;
        command.UpdatedAt = now;
        _store.SaveCommand(command);
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "command.cancel", "command", command.Id,
            result: "requested");
        await SendAsync(connection, "command.cancel", new { commandId = command.Id, batchId = command.BatchId }, ct, correlationId: command.Id);
        await PublishEventAsync("command.cancel.requested", new { commandId = command.Id, batchId = command.BatchId },
            _store.GetWorkstationById(command.WorkstationId)?.ClassroomId, command.WorkstationId, "info", ct, persist: false);
        return ViewCommand(command);
    }

    public async Task<object> CancelBatchAsync(AuthContext? auth, string batchId, CancellationToken ct = default)
    {
        var batch = GetBatch(auth, batchId);
        var list = _store.ListCommandsByBatch(batchId);
        var errors = new List<object>();
        var cancelled = 0;
        foreach (var command in list.Where(c => !IsTerminal(c.Status)))
        {
            try
            {
                await CancelCommandAsync(auth, command.Id, ct);
                cancelled++;
            }
            catch (ProtocolException ex)
            {
                errors.Add(new { commandId = command.Id, code = ex.Code, message = ex.Message });
            }
        }
        return new { batchId, cancelled, errors };
    }

    public async Task<object> RetryBatchAsync(AuthContext? auth, string batchId, JsonElement body,
        string? envelopeKey, CancellationToken ct = default)
    {
        var ctx = RequireUser(auth);
        var batch = _store.GetBatch(batchId) ?? throw new ProtocolException("NOT_FOUND", "Групповая операция не найдена");
        if (!ctx.Actor.IsAdmin && batch.InitiatorId != ctx.Actor.Id)
            throw new ProtocolException("FORBIDDEN", "Повторить операцию может инициатор или администратор");
        var all = _store.ListCommandsByBatch(batchId);
        var retryable = new HashSet<string>(StringComparer.Ordinal) { "failed", "timed_out", "cancelled", "expired", "unknown" };
        var requestedIds = body.Texts("commandIds").ToHashSet(StringComparer.Ordinal);
        var requestedWs = body.Texts("workstationIds").ToHashSet(StringComparer.Ordinal);
        var selected = all.Where(c =>
            (requestedIds.Count == 0 && requestedWs.Count == 0 ? retryable.Contains(c.Status)
                : requestedIds.Contains(c.Id) || requestedWs.Contains(c.WorkstationId)) &&
            !IsTerminalSuccess(c)).ToList();
        if (requestedIds.Count > 0 || requestedWs.Count > 0)
        {
            var unknownIds = requestedIds.Where(id => all.All(c => c.Id != id)).ToList();
            if (unknownIds.Count > 0) throw new ProtocolException("VALIDATION_ERROR", "commandIds содержит чужие или неизвестные команды");
            if (selected.Count == 0) throw new ProtocolException("VALIDATION_ERROR", "Нет команд для повторной отправки");
        }
        if (selected.Count == 0) throw new ProtocolException("NO_RETRYABLE_COMMANDS", "Нет неуспешных команд для повтора");
        var first = selected[0];
        var retryKey = body.Text("idempotencyKey") ?? envelopeKey ?? "retry-" + NewId();
        var payload = JsonSerializer.SerializeToElement(new
        {
            module = first.Module, action = first.Action, parameters = ParseJson(first.ParametersJson), mode = batch.Mode,
            ttlSeconds = body.Long("ttlSeconds") ?? SettingLong("command.default_ttl_seconds", 300),
            targets = new { workstationIds = selected.Select(c => c.WorkstationId).Distinct().ToList() },
            idempotencyKey = retryKey,
        });
        var sourceByWs = selected.GroupBy(c => c.WorkstationId).ToDictionary(g => g.Key, g => g.OrderByDescending(c => c.IssuedAt).First());
        var retryInfo = sourceByWs.ToDictionary(kv => kv.Key, kv => (kv.Value.Id, kv.Value.Attempt + 1));
        await CreateCommandsAsync(auth, payload, retryKey, ct, retryInfo);
        var newBatch = _store.GetBatchByIdempotencyKey(ctx.Actor.Id, retryKey)!;
        _store.Audit(Now(), "user", ctx.Actor.Id, ctx.Actor.Role, "command.retry", "batch", newBatch.Id,
            detailsJson: JsonSerializer.Serialize(new { sourceBatchId = batchId, count = selected.Count }));
        return ViewBatch(newBatch);
    }

    private static bool IsTerminalSuccess(CommandRecord c) => c.Status == "succeeded";

    private async Task ExpireCommandsAsync(long now, CancellationToken ct)
    {
        foreach (var command in _store.ListNonterminalCommands().Where(c => c.ExpiresAt <= now))
        {
            var old = command.Status;
            command.Status = old == "queued" ? "expired" : "timed_out";
            command.CompletedAt = command.ExpiresAt;
            command.ErrorCode = old == "queued" ? "EXPIRED" : old == "unknown" ? "TIMEOUT_UNKNOWN" : "TIMEOUT";
            command.ErrorMessage = old == "queued" ? "Срок действия команды истёк" :
                old == "unknown" ? "Исход остался неизвестным; автоматический повтор запрещён" : "Истекло время ожидания";
            command.UpdatedAt = now;
            _store.SaveCommand(command);
            _store.AddCommandTransition(command.Id, old, command.Status, now, null);
            await CommandChangedAsync(command, command.Status, ct);
        }
    }
}
