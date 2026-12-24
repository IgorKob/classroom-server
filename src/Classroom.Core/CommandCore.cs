using System.Text.Json;
using System.Text.RegularExpressions;
using Classroom.Contracts;
using Classroom.Manager;

namespace Classroom.Core;

public sealed partial class ServerCore
{
    private static readonly Regex ActionPattern = new("^[A-Za-z0-9_.-]{1,96}$", RegexOptions.Compiled);
    private static readonly HashSet<string> TerminalStatuses = new(StringComparer.Ordinal)
    {
        "succeeded", "failed", "timed_out", "cancelled", "expired",
    };
    private static readonly HashSet<string> ReadOnlyActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "ping", "status", "screenshot", "screen.capture", "getprocesses", "process.list", "processes.list",
        "processes", "getprocess", "inventory.get",
    };

    private static bool IsTerminal(string status) => TerminalStatuses.Contains(status);

    private static JsonElement ParseJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return JsonSerializer.SerializeToElement(new { });
        try { return JsonDocument.Parse(json).RootElement.Clone(); }
        catch (JsonException) { return JsonSerializer.SerializeToElement(new { raw = json }); }
    }

    private object ViewCommand(CommandRecord c) => new
    {
        id = c.Id, batchId = c.BatchId, workstationId = c.WorkstationId, module = c.Module, action = c.Action,
        parameters = ParseJson(c.ParametersJson), mode = c.Mode, status = c.Status, progress = c.Progress,
        issuedAt = c.IssuedAt, expiresAt = c.ExpiresAt, deliveredAt = c.DeliveredAt, acknowledgedAt = c.AcknowledgedAt,
        startedAt = c.StartedAt, completedAt = c.CompletedAt,
        result = c.ResultJson is null ? (object?)null : ParseJson(c.ResultJson),
        error = c.ErrorCode is null ? null : new { code = c.ErrorCode, message = c.ErrorMessage },
        retryOf = c.RetryOf, attempt = c.Attempt, updatedAt = c.UpdatedAt, cancelRequested = c.CancelRequested,
    };

    private object ViewBatch(BatchRecord b, IReadOnlyList<CommandRecord>? commands = null) => new
    {
        id = b.Id, initiatorId = b.InitiatorId, kind = b.Kind, mode = b.Mode, status = b.Status,
        createdAt = b.CreatedAt, expiresAt = b.ExpiresAt, completedAt = b.CompletedAt,
        targets = ParseJson(b.TargetJson), idempotencyKey = b.IdempotencyKey,
        commands = (commands ?? _store.ListCommandsByBatch(b.Id)).Select(ViewCommand).ToList(),
    };

    private static bool IsReadOnlyAction(string action) =>
        ReadOnlyActions.Contains(action) ||
        action.StartsWith("get.", StringComparison.OrdinalIgnoreCase) ||
        action.EndsWith(".get", StringComparison.OrdinalIgnoreCase) ||
        action.EndsWith(".list", StringComparison.OrdinalIgnoreCase);

    private static bool IsDeferredForbidden(string module, string action)
    {
        var m = module.ToLowerInvariant();
        var a = action.ToLowerInvariant();
        var combined = m + "." + a;
        return m.Contains("screenshot") || m.Contains("process") || a.Contains("screenshot") ||
               a.StartsWith("process", StringComparison.Ordinal) || combined.Contains("screen.capture") ||
               combined.Contains("process.list");
    }

    private static bool IsPowerAction(string module, string action)
    {
        var m = module.ToLowerInvariant();
        var a = action.ToLowerInvariant();
        return m == "power" || a is "shutdown" or "reboot" or "poweroff" or "restart" or "power.off" or "power.reboot";
    }

    /// <summary>Терминальные/оболочечные команды — только для администратора, включая повтор старых операций.</summary>
    private static bool IsTerminalOperation(string module, string action)
    {
        var m = module.ToLowerInvariant();
        var a = action.ToLowerInvariant();
        var root = m.Split('.')[0];
        return root is "terminal" or "shell" or "console" or "cmd" or "powershell" or "pwsh" or "bash" or "sh"
               || a.Contains("terminal", StringComparison.Ordinal);
    }

    public async Task<object> CreateCommandsAsync(AuthContext? auth, JsonElement body, string? envelopeKey,
        CancellationToken ct = default, IReadOnlyDictionary<string, (string RetryOf, int Attempt)>? retryInfo = null)
    {
        var ctx = RequireUser(auth);
        if (!ctx.Actor.IsAdmin && !ctx.Actor.IsTeacher)
            throw new ProtocolException("FORBIDDEN", "Недостаточно прав для отправки команд");
        var module = body.RequiredText("module").Trim();
        var action = body.RequiredText("action").Trim();
        if (!ActionPattern.IsMatch(module) || !ActionPattern.IsMatch(action))
            throw new ProtocolException("VALIDATION_ERROR", "Некорректный module или action");
        if (!ctx.Actor.IsAdmin && IsTerminalOperation(module, action))
            throw new ProtocolException("FORBIDDEN", "Терминальные команды доступны только администратору");
        var mode = body.Text("mode") ?? "immediate";
        if (mode is not ("immediate" or "deferred")) throw new ProtocolException("VALIDATION_ERROR", "mode: immediate или deferred");
        var parametersElement = body.ObjectOrEmpty("parameters");
        if (parametersElement.ValueKind != JsonValueKind.Object)
            throw new ProtocolException("VALIDATION_ERROR", "parameters должен быть объектом");
        var parametersJson = CanonicalJson.Normalize(parametersElement);
        if (parametersJson.Length > 65_536) throw new ProtocolException("VALIDATION_ERROR", "parameters слишком большие");
        var key = body.Text("idempotencyKey") ?? envelopeKey;
        if (string.IsNullOrWhiteSpace(key)) key = "auto-" + NewId();
        if (key.Length > 128) throw new ProtocolException("VALIDATION_ERROR", "idempotencyKey слишком длинный");
        var existing = _store.GetBatchByIdempotencyKey(ctx.Actor.Id, key);
        if (existing is not null) return ViewBatch(existing);

        var now = Now();
        var ttlSeconds = body.Long("ttlSeconds") ?? SettingLong("command.default_ttl_seconds", 300);
        if (ttlSeconds is < 1 or > 2_592_000)
            throw new ProtocolException("VALIDATION_ERROR", "ttlSeconds: от 1 до 2592000");
        var expiresAt = now + ttlSeconds * 1000;
        if (mode == "deferred" && IsDeferredForbidden(module, action))
            throw new ProtocolException("DEFERRED_NOT_ALLOWED", "Эта операция выполняется только онлайн");
        if (mode == "deferred" && IsPowerAction(module, action) && !SettingBool("command.power_deferral_allowed", false))
            throw new ProtocolException("DEFERRED_NOT_ALLOWED", "Управление питанием по умолчанию не откладывается");

        var targets = body.TryProp("targets", out var t) ? t : body;
        if (targets.ValueKind != JsonValueKind.Object) throw new ProtocolException("VALIDATION_ERROR", "targets должен быть объектом");
        var allAllowed = targets.BoolOr("allAllowed", false);
        var allowedClassrooms = AllowedClassroomIds(ctx.Actor).ToHashSet(StringComparer.Ordinal);
        var targetIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in targets.Texts("workstationIds").Concat(body.TryProp("workstationIds", out _) ? body.Texts("workstationIds") : []))
        {
            var w = _store.GetWorkstationById(id);
            if (w is null || w.DeletedAt is not null) throw new ProtocolException("NOT_FOUND", $"ПК не найден: {id}");
            if (!ctx.Actor.IsAdmin)
            {
                if (w.ClassroomId is null || !allowedClassrooms.Contains(w.ClassroomId))
                    throw new ProtocolException("FORBIDDEN", "ПК вне назначенных аудиторий");
            }
            targetIds.Add(id);
        }
        foreach (var id in targets.Texts("classroomIds").Concat(body.TryProp("classroomIds", out _) ? body.Texts("classroomIds") : []))
        {
            var room = _store.GetClassroom(id);
            if (room is null || room.DeletedAt is not null) throw new ProtocolException("NOT_FOUND", $"Аудитория не найдена: {id}");
            if (!ctx.Actor.IsAdmin && !allowedClassrooms.Contains(id))
                throw new ProtocolException("FORBIDDEN", "Аудитория не назначена пользователю");
            foreach (var w in _store.ListWorkstations().Where(w => w.ClassroomId == id && w.RegistrationStatus == "active" && w.AdminStatus == "active"))
                targetIds.Add(w.Id);
        }
        if (allAllowed)
        {
            foreach (var w in _store.ListWorkstations().Where(w =>
                         w.RegistrationStatus == "active" && w.AdminStatus == "active" &&
                         (ctx.Actor.IsAdmin || (w.ClassroomId is not null && allowedClassrooms.Contains(w.ClassroomId)))))
                targetIds.Add(w.Id);
        }
        if (targetIds.Count == 0) throw new ProtocolException("NO_TARGETS", "Не выбрано ни одного активного ПК");
        var maxTargets = Math.Clamp(SettingLong("command.max_batch_targets", 500), 1, 10_000);
        if (targetIds.Count > maxTargets)
            throw new ProtocolException("VALIDATION_ERROR", $"Слишком много получателей (максимум {maxTargets})");

        var stationMap = targetIds.Select(id => _store.GetWorkstationById(id)!).Where(w => w is not null)
            .ToDictionary(w => w.Id, StringComparer.Ordinal);
        if (!ctx.Actor.IsAdmin && !IsReadOnlyAction(action))
            foreach (var roomId in stationMap.Values.Where(w => w.ClassroomId is not null).Select(w => w.ClassroomId!).Distinct())
                EnsureLease(ctx.Actor, roomId);

        var batchId = NewId();
        var commands = new List<CommandRecord>();
        foreach (var w in stationMap.Values.OrderBy(w => w.Id, StringComparer.Ordinal))
        {
            string? failureCode = null;
            string? failureMessage = null;
            if (w.RegistrationStatus != "active") { failureCode = "TARGET_INACTIVE"; failureMessage = "ПК не активирован"; }
            else if (w.AdminStatus != "active") { failureCode = "TARGET_DISABLED"; failureMessage = "ПК отключён администратором"; }
            else if (mode == "immediate" && (!Online(w.Id) || w.LastAvailability == "unresponsive"))
            { failureCode = "TARGET_OFFLINE"; failureMessage = "ПК не в сети"; }
            else
            {
                var modules = _store.GetModules(w.Id);
                if (modules.Count > 0 && modules.All(m => !string.Equals(m.Module, module, StringComparison.Ordinal)))
                { failureCode = "MODULE_UNAVAILABLE"; failureMessage = $"Модуль '{module}' не зарегистрирован"; }
            }
            string? retryOf = null;
            var attempt = 1;
            if (retryInfo is not null && retryInfo.TryGetValue(w.Id, out var retry))
            {
                retryOf = retry.RetryOf;
                attempt = retry.Attempt;
            }
            commands.Add(new CommandRecord
            {
                Id = NewId(), BatchId = batchId, WorkstationId = w.Id, Module = module, Action = action,
                ParametersJson = parametersJson, Mode = mode,
                Status = failureCode is null ? "queued" : "failed", IssuedAt = now, ExpiresAt = expiresAt,
                CompletedAt = failureCode is null ? null : now, ErrorCode = failureCode, ErrorMessage = failureMessage,
                UpdatedAt = now, RetryOf = retryOf, Attempt = attempt,
            });
        }
        var targetRecord = new
        {
            requestedWorkstationIds = targets.Texts("workstationIds").ToList(),
            requestedClassroomIds = targets.Texts("classroomIds").ToList(),
            allAllowed, resolvedWorkstationIds = stationMap.Keys.Order(StringComparer.Ordinal).ToList(),
        };
        var batch = new BatchRecord
        {
            Id = batchId, InitiatorId = ctx.Actor.Id, Kind = "command", IdempotencyKey = key, Mode = mode,
            CreatedAt = now, ExpiresAt = expiresAt, Status = "queued", TargetJson = JsonSerializer.Serialize(targetRecord, WireJson),
            Version = 1,
        };
        _store.InsertBatchWithCommands(batch, commands);
        var auditDetails = new Dictionary<string, object?>
        {
            ["mode"] = mode, ["module"] = module, ["action"] = action, ["targetCount"] = commands.Count,
        };
        if (IsTerminalOperation(module, action))
        {
            auditDetails["parametersSha256"] = CanonicalJson.Hash(parametersJson);
            auditDetails["parametersLength"] = parametersJson.Length;
        }
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "command.send", "batch", batchId,
            detailsJson: JsonSerializer.Serialize(auditDetails));

        foreach (var c in commands.Where(c => c.Status == "queued"))
            await DispatchCommandAsync(c, ct);
        await RefreshBatchAsync(batchId, now, ct);
        batch = _store.GetBatch(batchId)!;
        return ViewBatch(batch);
    }

    public IReadOnlyList<object> ListBatches(AuthContext? auth, int limit = 100)
    {
        var ctx = RequireUser(auth);
        var batches = _store.ListBatches(Math.Clamp(limit, 1, 500), ctx.Actor.IsAdmin ? null : ctx.Actor.Id);
        return batches.Select(b => (object)ViewBatch(b)).ToList();
    }

    public object GetBatch(AuthContext? auth, string id)
    {
        var ctx = RequireUser(auth);
        var batch = _store.GetBatch(id);
        if (batch is null) throw new ProtocolException("NOT_FOUND", "Групповая операция не найдена");
        if (!ctx.Actor.IsAdmin && batch.InitiatorId != ctx.Actor.Id && !TeacherCanReadBatch(ctx.Actor, id))
            throw new ProtocolException("FORBIDDEN", "Нет доступа к операции");
        return ViewBatch(batch);
    }

    private bool TeacherCanReadBatch(Actor teacher, string batchId)
    {
        if (!teacher.IsTeacher) return false;
        var allowed = AllowedClassroomIds(teacher).ToHashSet(StringComparer.Ordinal);
        return _store.ListCommandsByBatch(batchId).Any(c =>
            _store.GetWorkstationById(c.WorkstationId)?.ClassroomId is { } room && allowed.Contains(room));
    }

    public object GetCommand(AuthContext? auth, string id)
    {
        var ctx = RequireUser(auth);
        var command = _store.GetCommand(id);
        if (command is null) throw new ProtocolException("NOT_FOUND", "Команда не найдена");
        var batch = _store.GetBatch(command.BatchId)!;
        if (!ctx.Actor.IsAdmin && batch.InitiatorId != ctx.Actor.Id && !TeacherCanReadBatch(ctx.Actor, batch.Id))
            throw new ProtocolException("FORBIDDEN", "Нет доступа к команде");
        return ViewCommand(command);
    }

    public IReadOnlyList<object> ListCommands(AuthContext? auth, string? workstationId, string? status,
        string? batchId, int limit = 200)
    {
        var ctx = RequireUser(auth);
        if (!ctx.Actor.IsAdmin && batchId is null && workstationId is null)
            return _store.ListCommands(null, status, null, Math.Clamp(limit, 1, 500))
                .Where(c => _store.GetBatch(c.BatchId)?.InitiatorId == ctx.Actor.Id)
                .Select(c => (object)ViewCommand(c)).ToList();
        var list = _store.ListCommands(workstationId, status, batchId, Math.Clamp(limit, 1, 500));
        return list.Where(c => ctx.Actor.IsAdmin || _store.GetBatch(c.BatchId)?.InitiatorId == ctx.Actor.Id ||
                               TeacherCanReadBatch(ctx.Actor, c.BatchId))
            .Select(c => (object)ViewCommand(c)).ToList();
    }

    private async Task RefreshBatchAsync(string batchId, long now, CancellationToken ct)
    {
        var batch = _store.GetBatch(batchId);
        if (batch is null) return;
        var commands = _store.ListCommandsByBatch(batchId);
        if (commands.Count == 0) return;
        var allTerminal = commands.All(c => IsTerminal(c.Status));
        string status;
        if (!allTerminal)
        {
            if (commands.All(c => c.Status == "queued")) status = "queued";
            else if (commands.All(c => c is { Status: "queued" or "unknown" }) && commands.Any(c => c.Status == "unknown"))
                status = "unknown";
            else status = "running";
        }
        else if (commands.All(c => c.Status == "succeeded")) status = "succeeded";
        else if (commands.All(c => c.Status == "failed")) status = "failed";
        else if (commands.All(c => c.Status == "cancelled")) status = "cancelled";
        else if (commands.All(c => c.Status == "expired")) status = "expired";
        else if (commands.All(c => c.Status == "timed_out")) status = "timed_out";
        else if (commands.Any(c => c.Status == "succeeded")) status = "partial";
        else status = "failed";
        var completedAt = allTerminal ? commands.Max(c => c.CompletedAt ?? now) : (long?)null;
        if (batch.Status != status || batch.CompletedAt != completedAt)
        {
            _store.SetBatchStatus(batchId, status, completedAt);
            var updated = _store.GetBatch(batchId)!;
            await SendToUserAsync(updated.InitiatorId, Envelope.Create("batch.updated", new
            {
                batchId = updated.Id, status = updated.Status, completedAt = updated.CompletedAt,
            }), ct);
        }
    }
}
