using System.Collections.Concurrent;
using System.Text.Json;
using Classroom.Contracts;

namespace Classroom.Agent;

public sealed class AgentCommandProcessor
{
    private readonly CommandJournal _journal;
    private readonly PowerCommandExecutor _power;
    private readonly AgentLogger _logger;
    private readonly Func<long> _clock;
    private readonly CancellationToken _lifetime;
    private readonly ConcurrentDictionary<string, ActiveCommand> _active = new(StringComparer.Ordinal);

    private sealed class ActiveCommand(CancellationTokenSource cancellation)
    {
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public object Gate { get; } = new();
        public bool Started { get; set; }
        public bool CancelRequested { get; set; }
    }

    public AgentCommandProcessor(CommandJournal journal, PowerCommandExecutor power, AgentLogger logger,
        Func<long>? clock = null, CancellationToken lifetime = default)
    {
        _journal = journal;
        _power = power;
        _logger = logger;
        _clock = clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _lifetime = lifetime;
        _journal.MarkInflightUnknown(_clock());
    }

    public async Task HandleDispatchAsync(JsonElement payload,
        Func<string, object, CancellationToken, Task> send, CancellationToken ct)
    {
        var commandId = payload.RequiredText("commandId");
        if (commandId.Length > 128) throw new AgentCommandException("VALIDATION_ERROR", "Слишком длинный commandId");
        var existing = _journal.Get(commandId);
        if (existing is not null)
        {
            await ResendExistingAsync(existing, send, ct);
            return;
        }
        var module = (payload.Text("module") ?? "").Trim();
        var action = (payload.Text("action") ?? "").Trim();
        if (module.Length is 0 or > 96 || action.Length is 0 or > 96)
            throw new AgentCommandException("VALIDATION_ERROR", "Некорректный module или action");
        var parameters = payload.ObjectOrEmpty("parameters");
        if (parameters.ValueKind != JsonValueKind.Object || parameters.GetRawText().Length > 65_536)
            throw new AgentCommandException("VALIDATION_ERROR", "parameters должен быть объектом до 64 КБ");
        var expiresAt = payload.Long("expiresAt");
        var now = _clock();
        if (expiresAt is not null && expiresAt <= now)
        {
            _journal.Put(new CommandJournalEntry
            {
                CommandId = commandId, Module = module, Action = action, Status = "failed",
                ErrorCode = "EXPIRED", ErrorMessage = "Срок действия команды истёк", UpdatedAt = now,
            });
            await send("command.result", ResultPayload(_journal.Get(commandId)!), ct);
            return;
        }

        await send("command.ack", new { commandId }, ct);
        _journal.Put(new CommandJournalEntry
        {
            CommandId = commandId, Module = module, Action = action, Status = "acked", UpdatedAt = now,
        });
        if (!string.Equals(module, "power", StringComparison.OrdinalIgnoreCase))
        {
            var result = Failed(commandId, module, action, "UNSUPPORTED_COMMAND",
                $"Модуль '{module}' не поддерживается агентом");
            _journal.Put(result);
            await send("command.result", ResultPayload(result), ct);
            return;
        }
        int delay;
        string? comment;
        try
        {
            delay = PowerCommandExecutor.ReadDelaySeconds(parameters);
            comment = parameters.Text("comment");
        }
        catch (AgentCommandException ex)
        {
            var result = Failed(commandId, module, action, ex.Code, ex.Message);
            _journal.Put(result);
            await send("command.result", ResultPayload(result), ct);
            return;
        }
        var running = _journal.Get(commandId)! with { Status = "running", UpdatedAt = _clock() };
        _journal.Put(running);
        var active = new ActiveCommand(CancellationTokenSource.CreateLinkedTokenSource(_lifetime));
        _active[commandId] = active;
        if (delay > 0)
        {
            try { await send("command.progress", new { commandId, progress = 0 }, ct); }
            catch { }
        }
        _ = Task.Run(() => RunPowerAsync(commandId, action, comment, delay, active, send));
    }

    private async Task RunPowerAsync(string commandId, string action, string? comment, int delay,
        ActiveCommand active, Func<string, object, CancellationToken, Task> send)
    {
        var entry = _journal.Get(commandId)!;
        string? outcome = null;
        object? result = null;
        string? errorCode = null;
        string? errorMessage = null;
        var started = false;
        try
        {
            if (delay > 0) await Task.Delay(TimeSpan.FromSeconds(delay), active.Cancellation.Token);
            lock (active.Gate)
            {
                if (active.CancelRequested) outcome = "cancelled";
                else { active.Started = true; started = true; }
            }
            if (started)
            {
                result = await _power.ExecuteAsync(action, comment, active.Cancellation.Token);
                outcome = "succeeded";
            }
        }
        catch (OperationCanceledException) when (active.CancelRequested)
        {
            outcome = "cancelled";
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            outcome = started ? "unknown" : "failed";
            errorCode = "AGENT_STOPPED";
            errorMessage = "Агент остановлен во время выполнения команды";
        }
        catch (AgentCommandException ex)
        {
            outcome = "failed"; errorCode = ex.Code; errorMessage = ex.Message;
        }
        catch (Exception ex)
        {
            outcome = started ? "unknown" : "failed";
            errorCode = started ? "POWER_UNKNOWN" : "AGENT_ERROR";
            errorMessage = "Не удалось выполнить команду питания";
            _logger.Error($"Ошибка команды питания {commandId}", ex);
        }
        finally
        {
            _active.TryRemove(commandId, out _);
            active.Cancellation.Dispose();
        }
        var terminal = outcome == "unknown"
            ? entry with { Status = "unknown", ErrorCode = errorCode, ErrorMessage = errorMessage, UpdatedAt = _clock() }
            : new CommandJournalEntry
            {
                CommandId = commandId, Module = entry.Module, Action = entry.Action, Status = outcome!,
                Result = ToJson(result), ErrorCode = errorCode, ErrorMessage = errorMessage, UpdatedAt = _clock(),
            };
        _journal.Put(terminal);
        try
        {
            await send(terminal.Status == "unknown" ? "command.unknown" : "command.result",
                terminal.Status == "unknown" ? new { commandId } : ResultPayload(terminal), CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.Warn($"Результат команды {commandId} будет повторно отправлен после reconnect: {ex.GetType().Name}");
        }
    }

    public async Task HandleReconcileAsync(JsonElement payload,
        Func<string, object, CancellationToken, Task> send, CancellationToken ct)
    {
        var commandId = payload.RequiredText("commandId");
        var existing = _journal.Get(commandId);
        if (existing is null)
        {
            await send("command.unknown", new { commandId }, ct);
            return;
        }
        if (existing.Status is "acked" or "running")
        {
            if (!_active.ContainsKey(commandId))
            {
                var unknown = existing with
                {
                    Status = "unknown", ErrorCode = "UNKNOWN_OUTCOME",
                    ErrorMessage = "Агент не может подтвердить исход команды", UpdatedAt = _clock(),
                };
                _journal.Put(unknown);
                await send("command.unknown", new { commandId }, ct);
                return;
            }
            if (existing.Status == "acked") await send("command.ack", new { commandId }, ct);
            else await send("command.progress", new { commandId, progress = 0 }, ct);
            return;
        }
        await ResendExistingAsync(existing, send, ct);
    }

    public async Task HandleCancelAsync(JsonElement payload,
        Func<string, object, CancellationToken, Task> send, CancellationToken ct)
    {
        var commandId = payload.RequiredText("commandId");
        if (!_active.TryGetValue(commandId, out var active))
        {
            await send("command.cancel.reject",
                new { commandId, reason = "Команда уже завершена или не поддерживает отмену" }, ct);
            return;
        }
        lock (active.Gate)
        {
            if (active.Started)
            {
                // Native shutdown/restart has already been requested; reject outside the lock.
            }
            else
            {
                active.CancelRequested = true;
                active.Cancellation.Cancel();
                return;
            }
        }
        await send("command.cancel.reject",
            new { commandId, reason = "Нативный запрос уже передан Windows" }, ct);
    }

    private async Task ResendExistingAsync(CommandJournalEntry entry,
        Func<string, object, CancellationToken, Task> send, CancellationToken ct)
    {
        switch (entry.Status)
        {
            case "succeeded":
            case "failed":
            case "cancelled":
                await send("command.result", ResultPayload(entry), ct);
                break;
            case "unknown":
                await send("command.unknown", new { commandId = entry.CommandId }, ct);
                break;
            case "acked" when _active.ContainsKey(entry.CommandId):
                await send("command.ack", new { commandId = entry.CommandId }, ct);
                break;
            case "running" when _active.ContainsKey(entry.CommandId):
                await send("command.progress", new { commandId = entry.CommandId, progress = 0 }, ct);
                break;
            default:
                var unknown = entry with
                {
                    Status = "unknown", ErrorCode = "UNKNOWN_OUTCOME",
                    ErrorMessage = "Агент не может подтвердить исход команды", UpdatedAt = _clock(),
                };
                _journal.Put(unknown);
                await send("command.unknown", new { commandId = entry.CommandId }, ct);
                break;
        }
    }

    private CommandJournalEntry Failed(string commandId, string module, string action, string code, string message) =>
        new()
        {
            CommandId = commandId, Module = module, Action = action, Status = "failed",
            ErrorCode = code, ErrorMessage = message, UpdatedAt = _clock(),
        };

    private static object ResultPayload(CommandJournalEntry entry)
    {
        var result = new Dictionary<string, object?>
        {
            ["commandId"] = entry.CommandId, ["status"] = entry.Status,
        };
        if (entry.Result is not null) result["result"] = entry.Result.Value;
        if (entry.ErrorCode is not null) result["errorCode"] = entry.ErrorCode;
        if (entry.ErrorMessage is not null) result["errorMessage"] = entry.ErrorMessage;
        return result;
    }

    private static JsonElement? ToJson(object? value) =>
        value is null ? null : JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web);
}
