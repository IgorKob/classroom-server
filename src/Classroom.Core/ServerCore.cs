using System.Collections.Concurrent;
using System.Text.Json;
using Classroom.Contracts;
using Classroom.Manager;

namespace Classroom.Core;

public sealed partial class ServerCore
{
    private readonly ClassroomStore _store;
    private readonly CoreOptions _options;
    private readonly Func<long> _clock;
    private readonly object _gate = new();
    private readonly Dictionary<string, ClientConnection> _workstationConnections = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<ClientConnection>> _userConnections = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _policyGate = new(1, 1);
    private readonly ConcurrentDictionary<string, TelemetryWait> _telemetryWaiters = new(StringComparer.Ordinal);
    private readonly string _fileDirectory;
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);
    private string _signingSecret = "";
    private long _lastPolicySweep;

    private sealed class TelemetryWait
    {
        public required string SubscriberId { get; init; }
        public required string WorkstationId { get; init; }
    }

    public ClassroomStore Store => _store;
    public CoreOptions Options => _options;

    public ServerCore(ClassroomStore store, CoreOptions? options = null, Func<long>? clock = null)
    {
        _store = store;
        _options = options ?? new CoreOptions();
        _clock = clock ?? ClassroomStore.Now;
        _fileDirectory = Path.GetFullPath(_options.FileDirectory ??
            Path.Combine(Path.GetDirectoryName(store.DatabasePath)!, "files"));
    }

    public long Now() => _clock();

    public void Initialize(string bootstrapUser, string? bootstrapSecret)
    {
        _store.Migrate();
        _fileDirectoryCreate();
        _store.ResetWorkstationAvailability();
        _store.MarkInflightUnknown(Now());
        SeedDefaults();
        if (_store.CountUsers() == 0)
        {
            if (string.IsNullOrWhiteSpace(bootstrapSecret))
                throw new InvalidOperationException("Для пустой базы нужен CLASSROOM_BOOTSTRAP_SECRET");
            var now = Now();
            var user = new UserRecord(NewId(), string.IsNullOrWhiteSpace(bootstrapUser) ? "admin" : bootstrapUser.Trim(),
                "Администратор", "admin", "active", Credentials.HashPassword(bootstrapSecret), now, now, null, null, 1);
            _store.InsertUser(user);
            _store.Audit(now, "system", null, "admin", "user.bootstrap", "user", user.Id, result: "success");
        }
        _signingSecret = _store.GetSetting("core.signing_secret") ?? Credentials.NewSecret(48);
        _store.SeedSetting("core.signing_secret", JsonSerializer.Serialize(_signingSecret));
        _lastPolicySweep = 0;
    }

    private void _fileDirectoryCreate() => Directory.CreateDirectory(_fileDirectory);

    private void SeedDefaults()
    {
        var defaults = new Dictionary<string, string>
        {
            ["command.default_ttl_seconds"] = "300",
            ["command.max_batch_targets"] = "500",
            ["command.power_deferral_allowed"] = "false",
            ["file.allow_lan"] = "true",
            ["file.vps_quota_bytes"] = (1L * 1024 * 1024 * 1024).ToString(),
            ["file.vps_threshold_bytes"] = (10L * 1024 * 1024).ToString(),
            ["file.token_ttl_seconds"] = "900",
            ["retention.audit_days"] = "180",
            ["retention.commands_days"] = "30",
            ["retention.events_days"] = "30",
            ["retention.files_hours"] = "24",
            ["retention.policy_history_days"] = "90",
            ["retention.logs_days"] = "14",
            ["backup.keep"] = "7",
        };
        foreach (var (key, value) in defaults) _store.SeedSetting(key, value);
    }

    private static string NewId() => Guid.CreateVersion7().ToString();

    private long SettingLong(string key, long fallback) => _store.GetSettingLong(key) ?? fallback;

    private bool SettingBool(string key, bool fallback)
    {
        var raw = _store.GetSetting(key)?.Trim();
        if (bool.TryParse(raw, out var b)) return b;
        return long.TryParse(raw, out var n) ? n != 0 : fallback;
    }

    public AuthContext? Authenticate(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        var tokenHash = Credentials.HashToken(token);
        var session = _store.GetSessionByTokenHash(tokenHash);
        if (session is not null)
        {
            var now = Now();
            if (session.RevokedAt is not null || session.ExpiresAt <= now) return null;
            var user = _store.GetUserById(session.UserId);
            if (user is null || user.DeletedAt is not null || user.Status != "active") return null;
            _store.TouchSession(session.Id, now);
            return new AuthContext(new Actor("user", user.Id, user.Role, user.Username, user.DisplayName), session.Id, null);
        }

        var ws = _store.GetWorkstationByTokenHash(tokenHash);
        if (ws is null || ws.DeletedAt is not null || ws.AdminStatus != "active" ||
            ws.RegistrationStatus is not ("pending" or "active")) return null;
        _store.TouchWorkstation(ws.Id, Now(), ws.IpAddress);
        return new AuthContext(new Actor("workstation", ws.Id, "workstation", ws.Name, ws.DisplayName), null, ws);
    }

    private static AuthContext RequireUser(AuthContext? auth)
    {
        if (auth is null || !auth.Actor.IsUser) throw new ProtocolException("AUTH_INVALID", "Требуется вход пользователя");
        return auth;
    }

    private static AuthContext RequireAdmin(AuthContext? auth)
    {
        var a = RequireUser(auth);
        if (!a.Actor.IsAdmin) throw new ProtocolException("FORBIDDEN", "Требуются права администратора");
        return a;
    }

    private static AuthContext RequireWorkstation(AuthContext? auth)
    {
        if (auth is null || !auth.Actor.IsWorkstation) throw new ProtocolException("FORBIDDEN", "Требуется агент ПК");
        return auth;
    }

    private IReadOnlyList<string> AllowedClassroomIds(Actor actor)
    {
        if (actor.IsAdmin) return _store.ListClassrooms().Select(x => x.Id).ToList();
        return actor.IsTeacher ? _store.GetUserClassroomIds(actor.Id) : [];
    }

    private void EnsureClassroomAccess(Actor actor, string classroomId)
    {
        if (actor.IsAdmin) return;
        if (!actor.IsTeacher || !_store.GetUserClassroomIds(actor.Id).Contains(classroomId))
            throw new ProtocolException("FORBIDDEN", "Аудитория не назначена пользователю");
    }

    private void EnsureLease(Actor actor, string classroomId)
    {
        if (actor.IsAdmin) return;
        var lease = _store.GetLease(classroomId);
        if (lease is null || lease.HolderId != actor.Id || lease.ExpiresAt <= Now())
            throw new ProtocolException("LEASE_REQUIRED", "Нужен эксклюзивный сеанс управления аудиторией");
    }

    private object ViewUser(UserRecord u, IReadOnlyList<string>? classroomIds = null) => new
    {
        id = u.Id, username = u.Username, displayName = u.DisplayName, role = u.Role, status = u.Status,
        createdAt = u.CreatedAt, updatedAt = u.UpdatedAt, lastLoginAt = u.LastLoginAt, deletedAt = u.DeletedAt,
        classroomIds = classroomIds ?? _store.GetUserClassroomIds(u.Id),
    };

    private static object ViewWorkstation(WorkstationRecord w, bool online = false) => new
    {
        id = w.Id, name = w.Name, displayName = w.DisplayName, classroomId = w.ClassroomId,
        registrationStatus = w.RegistrationStatus, adminStatus = w.AdminStatus,
        availability = online ? (w.LastAvailability == "unresponsive" ? "unresponsive" : "online") : w.LastAvailability,
        clientVersion = w.ClientVersion, osInfo = w.OsInfo, ipAddress = w.IpAddress, registeredAt = w.RegisteredAt,
        lastSeenAt = w.LastSeenAt, registrationMethod = w.RegistrationMethod, deletedAt = w.DeletedAt,
    };

    public async Task AttachConnectionAsync(ClientConnection connection, CancellationToken ct = default)
    {
        var now = Now();
        connection.LastSeen = now;
        ClientConnection? replaced = null;
        if (connection.IsWorkstation)
        {
            var ws = _store.GetWorkstationById(connection.SubjectId);
            if (ws is null || ws.DeletedAt is not null || ws.AdminStatus != "active" ||
                ws.RegistrationStatus is not ("pending" or "active"))
                throw new ProtocolException("FORBIDDEN", "ПК не допущен к работе");
            lock (_gate)
            {
                if (_workstationConnections.TryGetValue(connection.SubjectId, out var old) && !ReferenceEquals(old, connection))
                {
                    _workstationConnections.Remove(connection.SubjectId);
                    replaced = old;
                }
                _workstationConnections[connection.SubjectId] = connection;
            }
            if (replaced is not null) await replaced.CloseAsync("Сеанс заменён новым подключением");
            _store.SetWorkstationAvailability(connection.SubjectId, "online", now);
            await SendAsync(connection, "hello", new
            {
                protocolVersion = Protocol.Version, serverTime = now, heartbeatIntervalMs = _options.HeartbeatMs,
                heartbeatTimeoutMs = _options.HeartbeatTimeoutMs, connectionId = connection.Id,
                subjectType = "workstation", subjectId = connection.SubjectId, registrationStatus = ws.RegistrationStatus,
            }, ct);
            if (ws.RegistrationStatus == "active")
            {
                await PublishEventAsync("workstation.online", new { workstationId = ws.Id, availability = "online" },
                    ws.ClassroomId, ws.Id, "info", ct);
                _store.Audit(now, "workstation", ws.Id, "workstation", "workstation.connect", "workstation", ws.Id,
                    ws.ClassroomId, "success");
            }
        }
        else
        {
            lock (_gate)
            {
                if (!_userConnections.TryGetValue(connection.SubjectId, out var set))
                    _userConnections[connection.SubjectId] = set = [];
                set.Add(connection);
            }
            await SendAsync(connection, "hello", new
            {
                protocolVersion = Protocol.Version, serverTime = now, heartbeatIntervalMs = _options.HeartbeatMs,
                heartbeatTimeoutMs = _options.HeartbeatTimeoutMs, connectionId = connection.Id,
                subjectType = "user", subjectId = connection.SubjectId,
            }, ct);
        }
    }

    public async Task DetachConnectionAsync(ClientConnection connection)
    {
        if (Interlocked.Exchange(ref connection.Detached, 1) != 0) return;
        Interlocked.Exchange(ref connection.Closed, 1);
        var now = Now();
        if (connection.IsWorkstation)
        {
            var wasCurrent = false;
            lock (_gate)
            {
                if (_workstationConnections.TryGetValue(connection.SubjectId, out var current) &&
                    ReferenceEquals(current, connection))
                {
                    _workstationConnections.Remove(connection.SubjectId);
                    wasCurrent = true;
                }
            }
            if (!wasCurrent) return;
            var availability = connection.Unresponsive != 0 ? "unresponsive" : "offline";
            _store.SetWorkstationAvailability(connection.SubjectId, availability, now);
            var ws = _store.GetWorkstationById(connection.SubjectId);
            if (ws?.RegistrationStatus == "active")
            {
                await PublishEventAsync("workstation.offline", new { workstationId = ws.Id, availability },
                    ws.ClassroomId, ws.Id, "info");
                _store.Audit(now, "workstation", ws.Id, "workstation",
                    availability == "unresponsive" ? "workstation.unresponsive" : "workstation.disconnect",
                    "workstation", ws.Id, ws.ClassroomId, "warning");
            }
        }
        else
        {
            var lastConnection = false;
            lock (_gate)
            {
                if (_userConnections.TryGetValue(connection.SubjectId, out var set))
                {
                    set.Remove(connection);
                    if (set.Count == 0)
                    {
                        _userConnections.Remove(connection.SubjectId);
                        lastConnection = true;
                    }
                }
            }
            await CleanupTelemetryForConnectionAsync(connection);
            if (lastConnection)
            {
                foreach (var lease in _store.ListLeases().Where(l => l.HolderId == connection.SubjectId))
                {
                    var released = _store.ReleaseLease(lease.ClassroomId, now, connection.SubjectId);
                    if (released is null) continue;
                    _store.RecordLeaseHistory(lease.ClassroomId, lease.HolderId, "disconnect_release", now,
                        connection.SubjectId, "{}");
                    await PublishEventAsync("classroom.lease.released",
                        new { classroomId = lease.ClassroomId, holderId = lease.HolderId, reason = "disconnect" },
                        lease.ClassroomId, null, "info");
                }
            }
        }
    }

    public async Task SendAsync(ClientConnection connection, string type, object payload,
        CancellationToken ct = default, string? replyTo = null, string? correlationId = null)
    {
        try
        {
            await connection.SendAsync(Envelope.Create(type, payload, replyTo, correlationId), ct);
        }
        catch
        {
            var _ = connection.CloseAsync("Ошибка отправки");
        }
    }

    private async Task SendErrorAsync(ClientConnection connection, ProtocolException ex, string? replyTo,
        CancellationToken ct = default) =>
        await SendAsync(connection, "error", new { code = ex.Code, message = ex.Message, retryable = false }, ct, replyTo);

    private async Task SendToUserAsync(string userId, Envelope message, CancellationToken ct = default)
    {
        List<ClientConnection> targets;
        lock (_gate)
            targets = _userConnections.TryGetValue(userId, out var set) ? set.ToList() : [];
        foreach (var connection in targets)
        {
            try { await connection.SendAsync(message, ct); }
            catch { await connection.CloseAsync("Ошибка доставки события"); }
        }
    }

    private async Task SendToWorkstationAsync(string workstationId, Envelope message, CancellationToken ct = default)
    {
        ClientConnection? connection;
        lock (_gate) _workstationConnections.TryGetValue(workstationId, out connection);
        if (connection is not null) await SendAsync(connection, message.Type, message.Payload, ct, message.ReplyTo, message.CorrelationId);
    }

    private bool Online(string workstationId)
    {
        lock (_gate) return _workstationConnections.ContainsKey(workstationId);
    }

    public async Task SweepAsync(CancellationToken ct = default)
    {
        var now = Now();
        var cutoff = now - _options.HeartbeatTimeoutMs;
        List<ClientConnection> stale;
        lock (_gate)
            stale = _workstationConnections.Values.Where(c => c.LastSeen < cutoff && c.Unresponsive == 0).ToList();
        foreach (var connection in stale)
        {
            connection.Unresponsive = 1;
            lock (_gate)
            {
                if (_workstationConnections.TryGetValue(connection.SubjectId, out var current) &&
                    ReferenceEquals(current, connection))
                {
                    _workstationConnections.Remove(connection.SubjectId);
                    _store.SetWorkstationAvailability(connection.SubjectId, "unresponsive", now);
                    var ws = _store.GetWorkstationById(connection.SubjectId);
                    if (ws is not null)
                        _store.Audit(now, "workstation", ws.Id, "workstation", "workstation.unresponsive",
                            "workstation", ws.Id, ws.ClassroomId, "warning");
                }
            }
            await connection.CloseAsync("Heartbeat timeout");
            await PublishEventAsync("workstation.unresponsive", new { workstationId = connection.SubjectId }, null,
                connection.SubjectId, "warning", ct);
        }

        await ExpireCommandsAsync(now, ct);
        await ExpireLeasesAsync(now, ct);
        await ExpireDeliveriesAsync(now, ct);
        await ExpireStaffTransfersAsync(now, ct);
        if (now - _lastLanReconcile >= 5000)
        {
            _lastLanReconcile = now;
            await ReconcileLanPlaceholdersAsync(now, ct);
        }
        if (now - _lastPolicySweep >= 1000)
        {
            _lastPolicySweep = now;
            await RecomputePoliciesAsync(null, now, ct);
        }
    }

    private async Task ExpireLeasesAsync(long now, CancellationToken ct)
    {
        foreach (var expired in _store.ClearExpiredLeases(now))
        {
            _store.RecordLeaseHistory(expired.ClassroomId, expired.HolderId, "expired", now, "system", "{}");
            await PublishEventAsync("classroom.lease.expired",
                new { classroomId = expired.ClassroomId, holderId = expired.HolderId },
                expired.ClassroomId, null, "info", ct);
        }
    }

    public async Task HandleMessageAsync(ClientConnection connection, Envelope envelope, CancellationToken ct = default)
    {
        if (Volatile.Read(ref connection.Closed) != 0) return;
        if (connection.IsWorkstation)
        {
            lock (_gate)
                if (!_workstationConnections.TryGetValue(connection.SubjectId, out var current) ||
                    !ReferenceEquals(current, connection)) return;
        }
        if (envelope.V != Protocol.Version)
        {
            await SendErrorAsync(connection, new ProtocolException("UNSUPPORTED_PROTOCOL", "Поддерживается протокол 1.0"), envelope.Id, ct);
            return;
        }
        connection.LastSeen = Now();
        try
        {
            if (connection.IsWorkstation) await HandleWorkstationMessageAsync(connection, envelope, ct);
            else await HandleUserMessageAsync(connection, envelope, ct);
        }
        catch (ProtocolException ex)
        {
            await SendErrorAsync(connection, ex, envelope.Id, ct);
        }
        catch (JsonException)
        {
            await SendErrorAsync(connection, new ProtocolException("VALIDATION_ERROR", "Некорректный JSON в payload"), envelope.Id, ct);
        }
    }

    private async Task HandleWorkstationMessageAsync(ClientConnection connection, Envelope e, CancellationToken ct)
    {
        var now = Now();
        var ws = _store.GetWorkstationById(connection.SubjectId);
        if (ws is null || ws.AdminStatus != "active" || ws.RegistrationStatus is not ("pending" or "active"))
            throw new ProtocolException("FORBIDDEN", "ПК не допущен");
        switch (e.Type)
        {
            case "heartbeat":
                connection.LastSeen = now;
                _store.TouchWorkstation(ws.Id, now, ws.IpAddress);
                await SendAsync(connection, "heartbeat.ack", new { at = now }, ct, e.Id);
                return;
            case "client.hello":
                if (ws.RegistrationStatus == "active") await HelloWorkstationAsync(connection, e.Payload, ct);
                else await SendAsync(connection, "enrollment.pending", new { workstationId = ws.Id }, ct, e.Id);
                return;
        }
        if (ws.RegistrationStatus == "pending")
            throw new ProtocolException("ENROLLMENT_PENDING", "Ожидается подтверждение администратора");

        switch (e.Type)
        {
            case "command.ack": await CommandAckAsync(connection, ws, e, ct); break;
            case "command.progress": await CommandProgressAsync(connection, ws, e, ct); break;
            case "command.result": await CommandResultAsync(connection, ws, e, ct); break;
            case "command.unknown": await CommandUnknownAsync(connection, ws, e, ct); break;
            case "command.cancel.reject": await CommandCancelRejectAsync(connection, ws, e, ct); break;
            case "policy.report": await PolicyReportAsync(connection, ws, e, ct); break;
            case "inventory.report": await InventoryReportAsync(connection, ws, e, ct); break;
            case "diagnostic.report": await DiagnosticReportAsync(connection, ws, e, ct); break;
            case "help.request": await HelpRequestAsync(connection, ws, e, ct); break;
            case "telemetry.sample":
            case "telemetry.history.response": await TelemetryFromWorkstationAsync(connection, ws, e, ct); break;
            case "file.progress": await FileProgressAsync(connection, ws, e, ct); break;
            case "file.result": await FileResultAsync(connection, ws, e, ct); break;
            case "delivery.ack": await DeliveryAckAsync(connection, ws, e, ct); break;
            case "delivery.progress": await DeliveryProgressAsync(connection, ws, e, ct); break;
            default: throw new ProtocolException("UNKNOWN_MESSAGE", $"Неизвестный тип сообщения: {e.Type}");
        }
    }

    private async Task HelloWorkstationAsync(ClientConnection connection, JsonElement payload, CancellationToken ct)
    {
        var now = Now();
        var ws = _store.GetWorkstationById(connection.SubjectId)!;
        var modules = new List<WorkstationModuleRecord>();
        if (payload.TryProp("modules", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in arr.EnumerateArray())
            {
                var module = m.Text("module");
                var version = m.Text("version");
                if (string.IsNullOrWhiteSpace(module) || string.IsNullOrWhiteSpace(version)) continue;
                var capabilities = m.TryProp("capabilities", out var caps)
                    ? caps.GetRawText() : "[]";
                modules.Add(new WorkstationModuleRecord(ws.Id, module, version, capabilities, now));
            }
        }
        _store.ReplaceModules(ws.Id, modules);
        var updated = ws with
        {
            ClientVersion = payload.Text("clientVersion") ?? ws.ClientVersion,
            OsInfo = payload.Text("osInfo") ?? ws.OsInfo,
            LastSeenAt = now, UpdatedAt = now,
        };
        _store.UpdateWorkstation(updated);
        await SendAsync(connection, "ready", new { serverTime = now, workstationId = ws.Id }, ct);

        foreach (var cmd in _store.ListQueuedCommandsForWorkstation(ws.Id, now))
            await DispatchCommandAsync(cmd, ct);
        foreach (var cmd in _store.ListCommandsForReconcile(ws.Id, now))
            await SendAsync(connection, "command.query", new { commandId = cmd.Id, batchId = cmd.BatchId }, ct);
        foreach (var state in _store.ListPolicyStates(ws.Id))
        {
            if (state.DesiredHash.Length == 0 && state.Status is "unassigned" or "conflict") continue;
            await SendPolicyDesiredAsync(connection, state, ct);
        }
        await SendFileInstructionsAsync(ws.Id, now, ct);
        await PushPendingDeliveriesAsync(ws.Id, ct);
        if (HasTelemetrySubscribers(ws.Id))
            await SendAsync(connection, "telemetry.start", new { requestId = "tm-" + ws.Id, workstationId = ws.Id, intervalMs = 1000 }, ct);
        await PublishEventAsync("workstation.modules", new { workstationId = ws.Id, modules = modules.Select(x => new { x.Module, x.Version }) },
            ws.ClassroomId, ws.Id, "info", ct);
    }

    private async Task InventoryReportAsync(ClientConnection connection, WorkstationRecord ws, Envelope e, CancellationToken ct)
    {
        var now = Now();
        var hardware = e.Payload.TryProp("hardware", out var h) ? h.GetRawText() : "{}";
        var software = e.Payload.TryProp("software", out var s) ? s.GetRawText() : "[]";
        var digest = CanonicalJson.Hash(CanonicalJson.Normalize("{\"hardware\":" + hardware + ",\"software\":" + software + "}"));
        _store.SaveInventory(new InventoryRecord(ws.Id, now, digest, hardware, software));
        _store.Audit(now, "workstation", ws.Id, "workstation", "inventory.report", "workstation", ws.Id, ws.ClassroomId);
        await SendAsync(connection, "inventory.ack", new { receivedAt = now, sha256 = digest }, ct, e.Id);
        await PublishEventAsync("inventory.updated", new { workstationId = ws.Id, sha256 = digest }, ws.ClassroomId, ws.Id, "info", ct);
    }

    private async Task DiagnosticReportAsync(ClientConnection connection, WorkstationRecord ws, Envelope e, CancellationToken ct)
    {
        var now = Now();
        var severity = e.Payload.Text("severity") ?? "warning";
        var code = e.Payload.RequiredText("code");
        var message = e.Payload.Text("message") ?? "";
        var data = e.Payload.TryProp("data", out var d) ? d.GetRawText() : "{}";
        _store.AddDiagnosticEvent(ws.Id, now, severity, code, message, data);
        await SendAsync(connection, "diagnostic.ack", new { receivedAt = now }, ct, e.Id);
        await PublishEventAsync("diagnostic.warning",
            new { workstationId = ws.Id, severity, code, message, data = JsonDocument.Parse(data).RootElement.Clone() },
            ws.ClassroomId, ws.Id, severity, ct);
    }

    private async Task HelpRequestAsync(ClientConnection connection, WorkstationRecord ws, Envelope e, CancellationToken ct)
    {
        var now = Now();
        var id = NewId();
        var message = e.Payload.Text("message") ?? "";
        if (message.Length > 1000) throw new ProtocolException("VALIDATION_ERROR", "Сообщение слишком длинное");
        var help = new HelpRequestRecord(id, ws.Id, ws.ClassroomId, message, "new", now, now, null, null, null);
        _store.InsertHelpRequest(help);
        await SendAsync(connection, "help.accepted", new { id }, ct, e.Id);
        await PublishEventAsync("help.requested", new { id, workstationId = ws.Id, classroomId = ws.ClassroomId, message },
            ws.ClassroomId, ws.Id, "warning", ct);
    }

    private async Task HandleUserMessageAsync(ClientConnection connection, Envelope e, CancellationToken ct)
    {
        switch (e.Type)
        {
            case "heartbeat":
                connection.LastSeen = Now();
                if (connection.Auth.UserSessionId is not null) _store.TouchSession(connection.Auth.UserSessionId, Now());
                await SendAsync(connection, "heartbeat.ack", new { at = connection.LastSeen }, ct, e.Id);
                return;
            case "client.hello":
                await SendAsync(connection, "ready", new { serverTime = Now() }, ct, e.Id);
                return;
            case "subscribe":
                foreach (var topic in e.Payload.Texts("topics")) connection.Topics[topic] = 1;
                await SendAsync(connection, "subscribed", new { topics = connection.Topics.Keys.Order() }, ct, e.Id);
                return;
            case "unsubscribe":
                foreach (var topic in e.Payload.Texts("topics")) connection.Topics.TryRemove(topic, out _);
                await SendAsync(connection, "unsubscribed", new { topics = connection.Topics.Keys.Order() }, ct, e.Id);
                return;
            case "telemetry.subscribe": await TelemetrySubscribeAsync(connection, e, ct); return;
            case "telemetry.unsubscribe": await TelemetryUnsubscribeAsync(connection, e, ct); return;
            case "telemetry.history.request": await TelemetryHistoryRequestAsync(connection, e, ct); return;
            default: throw new ProtocolException("UNKNOWN_MESSAGE", $"Неизвестный тип сообщения: {e.Type}");
        }
    }

    public async Task PublishEventAsync(string type, object payload, string? classroomId, string? workstationId = null,
        string severity = "info", CancellationToken ct = default, bool persist = true)
    {
        var now = Now();
        var payloadJson = JsonSerializer.Serialize(payload, WireJson);
        long? eventId = persist ? _store.AddEvent(type, now, workstationId, classroomId, severity, payloadJson) : null;
        List<ClientConnection> targets;
        lock (_gate) targets = _userConnections.Values.SelectMany(x => x).ToList();
        var deliver = new List<ClientConnection>();
        var payloadElement = JsonDocument.Parse(payloadJson).RootElement.Clone();
        foreach (var c in targets)
        {
            if (c.Auth.Actor.IsTeacher && classroomId is not null &&
                !_store.GetUserClassroomIds(c.SubjectId).Contains(classroomId)) continue;
            if (c.Auth.Actor.IsTeacher && classroomId is null && !type.StartsWith("student.session.", StringComparison.Ordinal)) continue;
            if (!TopicMatches(c, type)) continue;
            deliver.Add(c);
        }
        var envelope = Envelope.Create("event", new
        {
            eventId, type, at = now, classroomId, workstationId, severity, payload = payloadElement,
        });
        foreach (var c in deliver)
        {
            try { await c.SendAsync(envelope, ct); }
            catch { await c.CloseAsync("Ошибка доставки события"); }
        }
    }

    private static bool TopicMatches(ClientConnection c, string type)
    {
        if (c.Topics.IsEmpty) return false;
        if (c.Topics.ContainsKey("*") || c.Topics.ContainsKey(type)) return true;
        foreach (var topic in c.Topics.Keys)
            if (topic.EndsWith(".*", StringComparison.Ordinal) && type.StartsWith(topic[..^1], StringComparison.Ordinal))
                return true;
        return false;
    }
}
