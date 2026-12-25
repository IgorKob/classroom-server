using System.Text.Json;
using Classroom.Contracts;
using Classroom.Manager;

namespace Classroom.Core;

public sealed partial class ServerCore
{
    public object GetMe(AuthContext? auth)
    {
        if (auth is null) throw new ProtocolException("AUTH_INVALID", "Требуется авторизация");
        if (auth.Actor.IsWorkstation)
        {
            var ws = _store.GetWorkstationById(auth.Actor.Id)!;
            return new { kind = "workstation", id = ws.Id, name = ws.Name, displayName = ws.DisplayName,
                workstation = ViewWorkstation(ws, Online(ws.Id)) };
        }
        var user = _store.GetUserById(auth.Actor.Id) ?? throw new ProtocolException("AUTH_INVALID", "Пользователь не найден");
        return new { kind = "user", user = ViewUser(user) };
    }

    public IReadOnlyList<object> ListEvents(AuthContext? auth, long afterId = 0, int limit = 200,
        string? type = null, string? classroomId = null)
    {
        var ctx = RequireUser(auth);
        var allowed = AllowedClassroomIds(ctx.Actor).ToHashSet(StringComparer.Ordinal);
        if (classroomId is not null) EnsureClassroomAccess(ctx.Actor, classroomId);
        return _store.ListEvents(afterId, Math.Clamp(limit, 1, 1000), type, classroomId)
            .Where(e => ctx.Actor.IsAdmin
                || (e.ClassroomId is not null && allowed.Contains(e.ClassroomId))
                || e.Type.StartsWith("student.session.", StringComparison.Ordinal))
            .Select(e => (object)new
            {
                id = e.Id, type = e.Type, at = e.At, workstationId = e.WorkstationId, classroomId = e.ClassroomId,
                severity = e.Severity, payload = ParseJson(e.PayloadJson),
            }).ToList();
    }

    public IReadOnlyList<object> ListAudit(AuthContext? auth, int limit = 200, long? beforeId = null,
        string? action = null, string? actorId = null, string? result = null, string? targetType = null,
        string? search = null, long? from = null, long? to = null, string? actionPrefix = null)
    {
        var ctx = RequireUser(auth);
        action = AuditFilter(action, 96, "action");
        result = AuditFilter(result, 32, "result");
        targetType = AuditFilter(targetType, 64, "targetType");
        search = AuditFilter(search, 200, "search");
        var prefixes = string.IsNullOrWhiteSpace(actionPrefix)
            ? null
            : NormalizeActionPrefixes(actionPrefix);
        var isAdmin = ctx.Actor.IsAdmin;
        actorId = isAdmin ? AuditFilter(actorId, 128, "actorId") : ctx.Actor.Id;
        if (from is not null && to is not null && from > to)
            throw new ProtocolException("VALIDATION_ERROR", "Начало периода больше конца периода");
        if (from is < 0 || to is < 0)
            throw new ProtocolException("VALIDATION_ERROR", "Границы периода не могут быть отрицательными");
        var actorType = isAdmin ? null : "user";
        return _store.ListAudit(Math.Clamp(limit, 1, 1000), beforeId, action, actorId, result, targetType,
                search, from, to, actorType, prefixes).Select(a => (object)new
        {
            id = a.Id, at = a.At, actorType = a.ActorType, actorId = a.ActorId, actorRole = a.ActorRole,
            action = a.Action, targetType = a.TargetType, targetId = a.TargetId, classroomId = a.ClassroomId,
            result = a.Result, error = a.Error, correlationId = a.CorrelationId, ip = a.Ip,
            details = ParseJson(a.DetailsJson),
        }).ToList();
    }

    private static string? AuditFilter(string? value, int maxLength, string name)
    {
        if (value is null) return null;
        var trimmed = value.Trim();
        if (trimmed.Length == 0) return null;
        if (trimmed.Length > maxLength)
            throw new ProtocolException("VALIDATION_ERROR", $"Фильтр '{name}' слишком длинный");
        return trimmed;
    }

    private static string NormalizeActionPrefixes(string value)
    {
        var parts = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) throw new ProtocolException("VALIDATION_ERROR", "Пустой фильтр actionPrefix");
        if (parts.Length > 12) throw new ProtocolException("VALIDATION_ERROR", "Слишком много префиксов actionPrefix");
        foreach (var part in parts)
        {
            if (part.Length > 96)
                throw new ProtocolException("VALIDATION_ERROR", "Префикс действия слишком длинный");
            if (part.Any(char.IsControl) || part.Contains('%') || part.Contains('\\'))
                throw new ProtocolException("VALIDATION_ERROR", "Некорректный префикс действия");
        }
        return string.Join(",", parts.Distinct(StringComparer.Ordinal));
    }

    public object CreateBackup(AuthContext? auth)
    {
        var ctx = RequireAdmin(auth);
        var dir = _options.BackupDirectory ?? Path.Combine(Path.GetDirectoryName(_store.DatabasePath)!, "backups");
        var keep = (int)Math.Clamp(SettingLong("backup.keep", 7), 1, 1000);
        var path = _store.Backup(dir, keep);
        var now = Now();
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "backup.create", "system", "backup",
            detailsJson: JsonSerializer.Serialize(new { file = Path.GetFileName(path) }));
        return new { file = Path.GetFileName(path), path, createdAt = now };
    }

    public IReadOnlyList<object> ListHelpRequests(AuthContext? auth)
    {
        var ctx = RequireUser(auth);
        if (ctx.Actor.IsAdmin) return _store.ListHelpRequests().Select(ViewHelp).ToList();
        var allowed = AllowedClassroomIds(ctx.Actor).ToHashSet(StringComparer.Ordinal);
        return _store.ListHelpRequests().Where(h => h.ClassroomId is not null && allowed.Contains(h.ClassroomId))
            .Select(ViewHelp).ToList();
    }

    private static object ViewHelp(HelpRequestRecord h) => new
    {
        id = h.Id, workstationId = h.WorkstationId, classroomId = h.ClassroomId, message = h.Message,
        status = h.Status, createdAt = h.CreatedAt, updatedAt = h.UpdatedAt, acceptedBy = h.AcceptedBy,
        acceptedAt = h.AcceptedAt, completedAt = h.CompletedAt,
    };

    public async Task<object> UpdateHelpRequestAsync(AuthContext? auth, string id, JsonElement body, CancellationToken ct = default)
    {
        var ctx = RequireUser(auth);
        var help = _store.GetHelpRequest(id) ?? throw new ProtocolException("NOT_FOUND", "Запрос помощи не найден");
        if (!ctx.Actor.IsAdmin)
        {
            if (help.ClassroomId is null) throw new ProtocolException("FORBIDDEN", "Нет доступа к запросу");
            EnsureClassroomAccess(ctx.Actor, help.ClassroomId);
            if (help.Status == "accepted" && help.AcceptedBy != ctx.Actor.Id)
                throw new ProtocolException("FORBIDDEN", "Запрос уже принят другим преподавателем");
        }
        var status = body.RequiredText("status");
        if (status is not ("accepted" or "completed" or "cancelled"))
            throw new ProtocolException("VALIDATION_ERROR", "status: accepted, completed или cancelled");
        if (help.Status == "completed" || help.Status == "cancelled")
            throw new ProtocolException("CONFLICT", "Запрос уже закрыт");
        var now = Now();
        help = help with
        {
            Status = status, UpdatedAt = now,
            AcceptedBy = status == "accepted" ? ctx.Actor.Id : help.AcceptedBy,
            AcceptedAt = status == "accepted" ? now : help.AcceptedAt,
            CompletedAt = status == "completed" ? now : help.CompletedAt,
        };
        _store.UpdateHelpRequest(help);
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, $"help.{status}", "help_request", id, help.ClassroomId);
        await PublishEventAsync($"help.{status}", ViewHelp(help), help.ClassroomId, help.WorkstationId, "info", ct);
        return ViewHelp(help);
    }

    private bool CanSeeWorkstation(Actor actor, WorkstationRecord ws)
    {
        if (actor.IsAdmin) return true;
        return actor.IsTeacher && ws.ClassroomId is not null && _store.GetUserClassroomIds(actor.Id).Contains(ws.ClassroomId);
    }

    private static string TelemetryTopic(string workstationId) => "telemetry:" + workstationId;

    private bool HasTelemetrySubscribers(string workstationId)
    {
        lock (_gate)
            return _userConnections.Values.SelectMany(x => x).Any(c => c.Topics.ContainsKey(TelemetryTopic(workstationId)));
    }

    private ClientConnection? FindUserConnection(string id)
    {
        lock (_gate) return _userConnections.Values.SelectMany(x => x).FirstOrDefault(c => c.Id == id);
    }

    private async Task TelemetrySubscribeAsync(ClientConnection connection, Envelope e, CancellationToken ct)
    {
        var ctx = RequireUser(connection.Auth);
        var workstationId = e.Payload.RequiredText("workstationId");
        var ws = _store.GetWorkstationById(workstationId);
        if (ws is null || ws.DeletedAt is not null) throw new ProtocolException("NOT_FOUND", "ПК не найден");
        if (!CanSeeWorkstation(ctx.Actor, ws)) throw new ProtocolException("FORBIDDEN", "Нет доступа к телеметрии этого ПК");
        var topic = TelemetryTopic(workstationId);
        var had = HasTelemetrySubscribers(ws.Id);
        if (!had && !Online(ws.Id)) throw new ProtocolException("TARGET_OFFLINE", "ПК не в сети");
        connection.Topics[topic] = 1;
        if (!had)
        {
            var intervalMs = Math.Clamp(e.Payload.LongOr("intervalMs", 1000), 250, 60_000);
            await SendToWorkstationAsync(ws.Id, Envelope.Create("telemetry.start", new
            {
                requestId = "tm-" + ws.Id, workstationId = ws.Id, intervalMs,
                metrics = e.Payload.TryProp("metrics", out var m) ? m.Clone() : (JsonElement?)null,
            }), ct);
        }
        await SendAsync(connection, "telemetry.subscribed", new { workstationId = ws.Id }, ct, e.Id);
    }

    private async Task TelemetryUnsubscribeAsync(ClientConnection connection, Envelope e, CancellationToken ct)
    {
        RequireUser(connection.Auth);
        var workstationId = e.Payload.RequiredText("workstationId");
        connection.Topics.TryRemove(TelemetryTopic(workstationId), out _);
        if (!HasTelemetrySubscribers(workstationId))
            await SendToWorkstationAsync(workstationId, Envelope.Create("telemetry.stop",
                new { requestId = "tm-" + workstationId, workstationId }), ct);
        await SendAsync(connection, "telemetry.unsubscribed", new { workstationId }, ct, e.Id);
    }

    private async Task TelemetryHistoryRequestAsync(ClientConnection connection, Envelope e, CancellationToken ct)
    {
        var ctx = RequireUser(connection.Auth);
        var workstationId = e.Payload.RequiredText("workstationId");
        var ws = _store.GetWorkstationById(workstationId);
        if (ws is null || ws.DeletedAt is not null) throw new ProtocolException("NOT_FOUND", "ПК не найден");
        if (!CanSeeWorkstation(ctx.Actor, ws)) throw new ProtocolException("FORBIDDEN", "Нет доступа к истории телеметрии");
        if (!Online(ws.Id)) throw new ProtocolException("TARGET_OFFLINE", "ПК не в сети");
        var requestId = NewId();
        _telemetryWaiters[requestId] = new TelemetryWait { SubscriberId = connection.Id, WorkstationId = ws.Id };
        await SendToWorkstationAsync(ws.Id, Envelope.Create("telemetry.history.request", new
        {
            requestId, workstationId = ws.Id,
            from = e.Payload.TryProp("from", out var from) ? from.Clone() : (JsonElement?)null,
            to = e.Payload.TryProp("to", out var to) ? to.Clone() : (JsonElement?)null,
            metrics = e.Payload.TryProp("metrics", out var metrics) ? metrics.Clone() : (JsonElement?)null,
        }), ct);
        await SendAsync(connection, "telemetry.history.accepted", new { requestId, workstationId = ws.Id }, ct, e.Id);
    }

    private async Task TelemetryFromWorkstationAsync(ClientConnection connection, WorkstationRecord ws, Envelope e, CancellationToken ct)
    {
        if (e.Type == "telemetry.history.response")
        {
            var requestId = e.Payload.Text("requestId");
            if (requestId is null || !_telemetryWaiters.TryRemove(requestId, out var waiter) || waiter.WorkstationId != ws.Id) return;
            var requester = FindUserConnection(waiter.SubscriberId);
            if (requester is null) return;
            await SendAsync(requester, "telemetry.history", new
            {
                requestId, workstationId = ws.Id,
                data = e.Payload.TryProp("data", out var data) ? data.Clone() : (object?)null,
                error = e.Payload.Text("error"),
            }, ct, requestId);
            return;
        }
        if (!HasTelemetrySubscribers(ws.Id))
        {
            await SendAsync(connection, "telemetry.stop", new { requestId = "tm-" + ws.Id, workstationId = ws.Id }, ct);
            return;
        }
        List<ClientConnection> subscribers;
        lock (_gate)
            subscribers = _userConnections.Values.SelectMany(x => x)
                .Where(c => c.Topics.ContainsKey(TelemetryTopic(ws.Id))).ToList();
        foreach (var subscriber in subscribers)
        {
            if (!CanSeeWorkstation(subscriber.Auth.Actor, ws))
            {
                subscriber.Topics.TryRemove(TelemetryTopic(ws.Id), out _);
                continue;
            }
            await SendAsync(subscriber, "telemetry.sample", new
            {
                workstationId = ws.Id, at = Now(),
                data = e.Payload.TryProp("data", out var sample) ? sample.Clone() : ParseJson(e.Payload.GetRawText()),
            }, ct);
        }
        if (!HasTelemetrySubscribers(ws.Id))
            await SendAsync(connection, "telemetry.stop", new { requestId = "tm-" + ws.Id, workstationId = ws.Id }, ct);
    }

    private async Task CleanupTelemetryForConnectionAsync(ClientConnection connection)
    {
        foreach (var topic in connection.Topics.Keys.Where(k => k.StartsWith("telemetry:", StringComparison.Ordinal)).ToList())
        {
            var workstationId = topic["telemetry:".Length..];
            connection.Topics.TryRemove(topic, out _);
            if (!HasTelemetrySubscribers(workstationId))
                await SendToWorkstationAsync(workstationId, Envelope.Create("telemetry.stop",
                    new { requestId = "tm-" + workstationId, workstationId }));
        }
    }

    public IReadOnlyDictionary<string, JsonElement> GetSettings(AuthContext? auth)
    {
        RequireAdmin(auth);
        return _store.GetSettings().Where(kv => kv.Key != "core.signing_secret")
            .ToDictionary(kv => kv.Key, kv => ParseJson(kv.Value));
    }

    public object UpdateSettingAsync(AuthContext? auth, string key, JsonElement body)
    {
        var ctx = RequireAdmin(auth);
        if (!body.TryProp("value", out var value)) throw new ProtocolException("VALIDATION_ERROR", "Нужно поле value");
        if (key == "core.signing_secret") throw new ProtocolException("FORBIDDEN", "Служебный ключ недоступен через API");
        string stored;
        if (key is "command.power_deferral_allowed" or "file.allow_lan")
        {
            bool boolValue;
            if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) boolValue = value.GetBoolean();
            else if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) && n is 0 or 1) boolValue = n == 1;
            else throw new ProtocolException("VALIDATION_ERROR", "value должно быть boolean");
            stored = boolValue ? "true" : "false";
        }
        else
        {
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var n))
                throw new ProtocolException("VALIDATION_ERROR", "value должно быть целым числом");
            var bounds = key switch
            {
                "command.default_ttl_seconds" => (1L, 2_592_000L),
                "command.max_batch_targets" => (1L, 10_000L),
                "file.vps_quota_bytes" => (0L, 1_000_000_000_000_000L),
                "file.vps_threshold_bytes" => (0L, 1_000_000_000_000L),
                "file.token_ttl_seconds" => (30L, 86_400L),
                "retention.audit_days" or "retention.commands_days" or "retention.events_days" or
                    "retention.policy_history_days" or "retention.logs_days" => (0L, 36_500L),
                "retention.files_hours" => (1L, 8_760L),
                "backup.keep" => (1L, 1_000L),
                _ => throw new ProtocolException("VALIDATION_ERROR", $"Настройка не найдена: {key}"),
            };
            if (n < bounds.Item1 || n > bounds.Item2)
                throw new ProtocolException("VALIDATION_ERROR", $"Допустимый диапазон: {bounds.Item1}…{bounds.Item2}");
            stored = n.ToString();
        }
        var now = Now();
        _store.SetSetting(key, stored, ctx.Actor.Id, now);
        _store.Audit(now, "user", ctx.Actor.Id, ctx.Actor.Role, "settings.update", "setting", key,
            detailsJson: JsonSerializer.Serialize(new { value = stored }));
        return new { key, value = ParseJson(stored), updatedAt = now };
    }

    private async Task<int> CleanupExpiredFilesAsync(long now, CancellationToken ct)
    {
        var expired = _store.ListExpiredFileTransfers(now);
        var count = 0;
        foreach (var transfer in expired)
        {
            if (transfer.Transport == "vps")
            {
                try
                {
                    var path = StoredFilePath(transfer.StorageKey ?? transfer.BatchId ?? transfer.Id);
                    if (File.Exists(path)) File.Delete(path);
                }
                catch (IOException) { continue; }
            }
            transfer.Status = "expired";
            transfer.Error = "EXPIRED";
            transfer.UpdatedAt = now;
            _store.SaveFileTransfer(transfer);
            count++;
        }
        if (count > 0)
            await PublishEventAsync("file.expired", new { count }, null, null, "info", ct);
        return count;
    }

    public Task<object> RunRetentionAsync(AuthContext? auth, CancellationToken ct = default)
    {
        RequireAdmin(auth);
        return RunRetentionAsync(ct);
    }

    public async Task<object> RunRetentionAsync(CancellationToken ct = default)
    {
        var now = Now();
        var staffFiles = await ExpireStaffTransfersAsync(now, ct);
        var staffRows = _store.PurgeStaffTransferHistory();
        var cleanedFiles = await CleanupExpiredFilesAsync(now, ct) + staffFiles + staffRows;
        var policyDays = SettingLong("retention.policy_history_days", 90);
        var commandDays = SettingLong("retention.commands_days", 30);
        var eventDays = SettingLong("retention.events_days", 30);
        var auditDays = SettingLong("retention.audit_days", 180);
        var policyRevisions = policyDays > 0 ? _store.PurgePolicyRevisions(now - policyDays * 86_400_000L) : 0;
        var (batches, commands) = commandDays > 0 ? _store.PurgeCommandHistory(now - commandDays * 86_400_000L) : (0, 0);
        var (events, diagnostics) = eventDays > 0 ? _store.PurgeEvents(now - eventDays * 86_400_000L) : (0, 0);
        var audit = auditDays > 0 ? _store.PurgeAudit(now - auditDays * 86_400_000L) : 0;
        var fileRows = commandDays > 0 ? _store.PurgeFileTransfers(now - commandDays * 86_400_000L) : 0;
        var result = new RetentionCounts(policyRevisions, batches, commands, events, diagnostics, audit, fileRows);
        if (cleanedFiles + policyRevisions + batches + commands + events + diagnostics + audit + fileRows > 0)
            _store.Audit(now, "system", "maintenance", "system", "maintenance.retention", "system", "retention",
                detailsJson: JsonSerializer.Serialize(new
                {
                    cleanedFiles, staffRows, policyRevisions, batches, commands, events, diagnostics, audit, fileRows,
                }));
        return new { cleanedFiles, retention = result };
    }
}
