using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Classroom.Contracts;
using Classroom.Core;

namespace Classroom.Host;

/// <summary>TLS JSON Lines protocol used by the existing classroom clients.</summary>
public sealed class LegacyCoreBridge : BackgroundService
{
    private readonly ServerCore _core;
    private readonly X509Certificate2 _certificate;
    private readonly IPAddress _address;
    private readonly int _port;
    private readonly ILogger<LegacyCoreBridge> _logger;

    public LegacyCoreBridge(ServerCore core, X509Certificate2 certificate, IPAddress address, int port,
        ILogger<LegacyCoreBridge> logger)
    {
        _core = core;
        _certificate = certificate;
        _address = address;
        _port = port;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var listener = new TcpListener(_address, _port);
        listener.Start();
        _logger.LogWarning("Legacy TLS JSON Lines protocol listening on {Address}:{Port}", _address, _port);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(stoppingToken); }
                catch (OperationCanceledException) { break; }
                _ = Task.Run(() => HandleClientAsync(client, stoppingToken), CancellationToken.None);
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken stoppingToken)
    {
        var remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
        using var _ = client;
        try
        {
            using var ssl = new SslStream(client.GetStream(), false);
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = _certificate,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                ClientCertificateRequired = false,
            }, stoppingToken);
            using var reader = new StreamReader(ssl, new UTF8Encoding(false), false, 65536, true);
            await using var writer = new StreamWriter(ssl, new UTF8Encoding(false), 65536, true) { AutoFlush = true, NewLine = "\n" };
            var writeGate = new SemaphoreSlim(1, 1);
            using var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            Task? eventsPump = null;
            async Task SendAsync(object payload)
            {
                await writeGate.WaitAsync(connectionCts.Token);
                try { await writer.WriteLineAsync(JsonSerializer.Serialize(payload)); }
                finally { writeGate.Release(); }
            }

            try
            {
                while (!stoppingToken.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(stoppingToken);
                    if (line is null) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    string? id = null;
                    object response;
                    var logout = false;
                    try
                    {
                        using var document = JsonDocument.Parse(line);
                        var request = document.RootElement;
                        if (request.ValueKind != JsonValueKind.Object) throw new ProtocolException("invalid_json", "Ожидался JSON-объект");
                        if (request.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String)
                            id = idElement.GetString();
                        if (Text(request, "op") == "events.subscribe")
                        {
                            var auth = _core.Authenticate(Text(request, "access_token"))
                                ?? throw new ProtocolException("authentication_failed", "Требуется вход сотрудника");
                            eventsPump ??= Task.Run(() => PumpStudentEventsAsync(auth, SendAsync, connectionCts.Token));
                            response = new { v = 1, id, ok = true, result = new { } };
                        }
                        else
                        {
                            var (result, close) = await HandleRequestAsync(request, remote, stoppingToken);
                            logout = close;
                            response = new { v = 1, id, ok = true, result };
                        }
                    }
                    catch (ProtocolException failure)
                    {
                        response = Error(id, MapErrorCode(failure.Code), failure.Message);
                    }
                    catch (JsonException)
                    {
                        response = Error(id, "invalid_json", "Некорректный JSON");
                    }
                    catch (Exception failure)
                    {
                        _logger.LogError(failure, "Legacy protocol request failed");
                        response = Error(id, "internal_error", "Внутренняя ошибка сервера");
                    }
                    await SendAsync(response);
                    if (logout) break;
                }
            }
            finally
            {
                connectionCts.Cancel();
                if (eventsPump is not null)
                {
                    try { await eventsPump; }
                    catch (OperationCanceledException) { }
                    catch (Exception failure) when (failure is IOException or SocketException or ObjectDisposedException) { }
                }
            }
        }
        catch (AuthenticationException failure)
        {
            _logger.LogWarning(failure, "Legacy TLS handshake failed");
        }
        catch (Exception failure) when (failure is IOException or SocketException or OperationCanceledException)
        {
            // A legacy client can drop the socket at any time.
        }
        catch (Exception failure)
        {
            _logger.LogError(failure, "Legacy protocol connection failed");
        }
    }

    private async Task<(object? Result, bool Logout)> HandleRequestAsync(JsonElement request, string remote, CancellationToken ct)
    {
        var operation = Text(request, "op") ?? throw new ProtocolException("invalid_json", "Не указана операция");
        if (operation == "staff.login")
        {
            var result = JsonSerializer.SerializeToElement(_core.Login(
                Text(request, "username") ?? "", Text(request, "password") ?? "", remote, "legacy-client"));
            var user = result.GetProperty("user");
            return (new
            {
                access_token = Text(result, "token"),
                expires_at = FromMillis(result.GetProperty("expiresAt").GetInt64()),
                user = new
                {
                    id = Text(user, "id"),
                    username = Text(user, "username"),
                    display_name = Text(user, "displayName") ?? Text(user, "username"),
                    role = Text(user, "role"),
                    classroom_ids = Strings(user, "classroomIds"),
                },
                permissions = new[] { "workstation.view", "command.send", "event.subscribe", "classroom.view", "classroom.control" },
            }, false);
        }

        var auth = _core.Authenticate(Text(request, "access_token"))
            ?? throw new ProtocolException("authentication_failed", "Требуется вход сотрудника");

        return operation switch
        {
            "staff.logout" => await LogoutAsync(auth),
            "events.subscribe" => (new { }, false),
            "events.list" => (ListStudentEvents(auth, 100), false),
            "classroom.list" => (MapClassrooms(_core.ListClassrooms(auth)), false),
            "workstation.list" => (MapWorkstations(_core.ListWorkstations(auth), Text(request, "classroom_id")), false),
            "lease.state" => (MapLease(RequiredText(request, "classroom_id"), ToElement(_core.GetLease(auth, RequiredText(request, "classroom_id")))), false),
            "lease.acquire" => (MapLease(RequiredText(request, "classroom_id"), await AcquireLeaseAsync(auth, RequiredText(request, "classroom_id"), ct)), false),
            "lease.release" => await ReleaseLeaseAsync(auth, RequiredText(request, "classroom_id"), ct),
            "command.list" => (MapCommands(_core.ListBatches(auth, 100)), false),
            "command.group.get" => (MapGroup(ToElement(_core.GetBatch(auth, RequiredText(request, "group_id")))), false),
            "command.cancel" => await CancelAsync(auth, RequiredText(request, "group_id"), ct),
            "command.retry" => await RetryAsync(auth, RequiredText(request, "group_id"), ct),
            "command.send" => await SendCommandAsync(auth, request, ct),
            _ => throw new ProtocolException("unsupported_operation", "Операция не поддерживается сервером"),
        };
    }

    private IReadOnlyList<object> ListStudentEvents(AuthContext auth, int limit) =>
        _core.ListStudentActivity(auth, limit)
            .Select(ToElement)
            .Select(StudentEvent)
            .Where(item => item is not null)
            .Select(item => (object)StudentEventView(item!))
            .ToArray();

    private async Task PumpStudentEventsAsync(AuthContext auth, Func<object, Task> send, CancellationToken ct)
    {
        long lastId = _core.ListStudentActivity(auth, 1).Select(ToElement)
            .Select(item => item.GetProperty("id").GetInt64()).DefaultIfEmpty(0).Max();
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
            foreach (var item in _core.ListStudentActivity(auth, 100).Select(ToElement)
                         .Reverse())
            {
                var id = item.GetProperty("id").GetInt64();
                if (id <= lastId) continue;
                lastId = id;
                if (StudentEvent(item) is not { } studentEvent) continue;
                var createdAt = FromMillis(studentEvent.At);
                await send(new
                {
                    v = 1,
                    @event = studentEvent.Type,
                    payload = new
                    {
                        event_id = studentEvent.Id,
                        created_at = createdAt,
                        payload = StudentEventPayload(studentEvent),
                        source_id = studentEvent.SourceId,
                        classroom_id = (string?)null,
                        time = createdAt,
                    },
                });
            }
        }
    }

    private static object StudentEventView(LegacyStudentEvent item) => new
    {
        id = item.Id,
        type = item.Type,
        source_id = item.SourceId,
        classroom_id = (string?)null,
        created_at = FromMillis(item.At),
        payload = StudentEventPayload(item),
    };

    private static object StudentEventPayload(LegacyStudentEvent item) => new
    {
        student_id = item.SourceId,
        username = item.Username,
        display_name = item.DisplayName,
        role = "student",
        reason = item.Reason,
    };

    private static LegacyStudentEvent? StudentEvent(JsonElement item)
    {
        if (Text(item, "result") != "success") return null;
        var action = Text(item, "action");
        var type = action switch
        {
            "student.login" => "student.session.started",
            "student.logout" => "student.session.ended",
            _ => null,
        };
        if (type is null) return null;
        var details = item.TryGetProperty("details", out var value) && value.ValueKind == JsonValueKind.Object
            ? value : default;
        var username = Text(details, "username") ?? "";
        var id = item.GetProperty("id").GetInt64();
        return new LegacyStudentEvent(
            "student-" + id,
            type,
            Text(item, "actorId"),
            item.GetProperty("at").GetInt64(),
            username,
            Text(details, "displayName") ?? username,
            action == "student.logout" ? "logout" : "login");
    }

    private sealed record LegacyStudentEvent(
        string Id, string Type, string? SourceId, long At, string Username, string DisplayName, string Reason);

    private async Task<(object? Result, bool Logout)> LogoutAsync(AuthContext auth)
    {
        await _core.LogoutAsync(auth);
        return (new { }, true);
    }

    private async Task<JsonElement> AcquireLeaseAsync(AuthContext auth, string classroomId, CancellationToken ct) =>
        ToElement(await _core.AcquireLeaseAsync(auth, classroomId, JsonSerializer.SerializeToElement(new { }), ct));

    private async Task<(object? Result, bool Logout)> ReleaseLeaseAsync(AuthContext auth, string classroomId, CancellationToken ct)
    {
        await _core.ReleaseLeaseAsync(auth, classroomId, ct);
        return (new { }, false);
    }

    private async Task<(object? Result, bool Logout)> CancelAsync(AuthContext auth, string groupId, CancellationToken ct)
    {
        await _core.CancelBatchAsync(auth, groupId, ct);
        return (MapGroup(ToElement(_core.GetBatch(auth, groupId))), false);
    }

    private async Task<(object? Result, bool Logout)> RetryAsync(AuthContext auth, string groupId, CancellationToken ct)
    {
        var batch = ToElement(await _core.RetryBatchAsync(auth, groupId, JsonSerializer.SerializeToElement(new { }), null, ct));
        var id = Text(batch, "id");
        return (new { retried = new[] { new { group_id = id } } }, false);
    }

    private async Task<(object? Result, bool Logout)> SendCommandAsync(AuthContext auth, JsonElement request, CancellationToken ct)
    {
        var module = RequiredText(request, "module");
        var action = RequiredText(request, "action");
        var mode = (Text(request, "mode") ?? "Immediate").ToLowerInvariant() is "deferred" ? "deferred" : "immediate";
        var sources = request.TryGetProperty("target", out var target) && target.ValueKind == JsonValueKind.Object
            ? Strings(target, "ids") : [];
        var parameters = request.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object
            ? payload : JsonSerializer.SerializeToElement(new { });
        var ttl = request.TryGetProperty("ttl_seconds", out var ttlValue) && TryMillis(ttlValue, out var parsed) ? parsed : 300;
        var body = JsonSerializer.SerializeToElement(new
        {
            mode, module, action, parameters, targets = new { workstationIds = sources }, ttlSeconds = ttl,
            idempotencyKey = "legacy-" + Guid.NewGuid().ToString("N"),
        });
        return (MapGroup(ToElement(await _core.CreateCommandsAsync(auth, body, null, ct))), false);
    }

    private static object MapClassrooms(IReadOnlyList<object> list) => list
        .Select(ToElement)
        .Select(item => new { id = Text(item, "id"), name = Text(item, "name"), number = Text(item, "number") })
        .ToArray();

    private static object MapWorkstations(IReadOnlyList<object> list, string? classroomId) => list
        .Select(ToElement)
        .Where(item => classroomId is null || Text(item, "classroomId") == classroomId)
        .Select(item => new
        {
            id = Text(item, "id"), name = Text(item, "name"), display_name = Text(item, "displayName") ?? Text(item, "name"),
            classroom_id = Text(item, "classroomId"), registration_status = Text(item, "registrationStatus"),
            availability = Text(item, "availability") ?? "offline",
            last_seen_at = item.TryGetProperty("lastSeenAt", out var last) && TryMillis(last, out var seen) ? FromMillis(seen) : null,
        })
        .ToArray();

    private static object MapLease(string classroomId, JsonElement lease)
    {
        var active = lease.TryGetProperty("active", out var flag) && flag.ValueKind == JsonValueKind.True;
        return new
        {
            classroom_id = active && Text(lease, "classroomId") is { } actual ? actual : classroomId,
            holder_id = active ? Text(lease, "holderId") : null,
            holder = active ? Text(lease, "holderId") : null,
            expires_at = active && lease.TryGetProperty("expiresAt", out var expiry) && TryMillis(expiry, out var ms) ? FromMillis(ms) : null,
            free = !active,
        };
    }

    private static object MapCommands(IReadOnlyList<object> batches)
    {
        var items = new List<object>();
        foreach (var batch in batches.Select(ToElement))
        {
            var id = Text(batch, "id");
            var initiator = Text(batch, "initiatorId");
            var mode = LegacyMode(Text(batch, "mode"));
            if (id is null || !batch.TryGetProperty("commands", out var commands) || commands.ValueKind != JsonValueKind.Array) continue;
            foreach (var command in commands.EnumerateArray())
                items.Add(MapCommand(command, id, initiator, mode));
        }
        return items.ToArray();
    }

    private static object MapGroup(JsonElement batch)
    {
        var id = Text(batch, "id") ?? "";
        var initiator = Text(batch, "initiatorId");
        var mode = LegacyMode(Text(batch, "mode"));
        var commands = batch.TryGetProperty("commands", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(command => MapCommand(command, id, initiator, mode)).ToArray()
            : Array.Empty<object>();
        return new { id, initiator_id = initiator, mode, commands };
    }

    private static object MapCommand(JsonElement command, string batchId, string? initiatorId, string mode)
    {
        var raw = Text(command, "status") ?? "unknown";
        var mapped = raw switch
        {
            "delivered" or "acknowledged" => "acknowledged",
            "expired" => "timed_out",
            _ => raw,
        };
        string? error = null;
        if (command.TryGetProperty("error", out var errorNode) && errorNode.ValueKind == JsonValueKind.Object)
        {
            error = Text(errorNode, "message") ?? Text(errorNode, "code");
            if (Text(errorNode, "code") == "TARGET_OFFLINE") mapped = "unavailable";
        }
        var issued = command.TryGetProperty("issuedAt", out var issuedElement) && TryMillis(issuedElement, out var issuedMs) ? issuedMs : 0;
        var updated = command.TryGetProperty("updatedAt", out var updatedElement) && TryMillis(updatedElement, out var updatedMs) ? updatedMs : issued;
        return new
        {
            id = Text(command, "id"), group_id = batchId, initiator_id = initiatorId,
            target_workstation_id = Text(command, "workstationId"), module = Text(command, "module"), action = Text(command, "action"),
            status = mapped, mode, created_at = FromMillis(issued), updated_at = FromMillis(updated),
            expires_at = command.TryGetProperty("expiresAt", out var exp) && TryMillis(exp, out var expMs) ? FromMillis(expMs) : null,
            error,
        };
    }

    private static string LegacyMode(string? mode) => mode == "deferred" ? "Deferred" : "Immediate";

    private static string MapErrorCode(string code) => code switch
    {
        "AUTH_INVALID" => "authentication_failed",
        "FORBIDDEN" => "permission_denied",
        "LEASE_REQUIRED" or "LEASE_BUSY" or "LEASE_EXPIRED" or "LEASE_NOT_HELD" or "NO_TARGETS" or "DEFERRED_NOT_ALLOWED" or "NO_RETRYABLE_COMMANDS" => "validation_error",
        "NOT_FOUND" => "validation_error",
        _ => code.ToLowerInvariant(),
    };

    private static object Error(string? id, string code, string message) =>
        new { v = 1, id, ok = false, error = new { code, message } };

    private static JsonElement ToElement(object value) => JsonSerializer.SerializeToElement(value);
    private static string FromMillis(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).ToString("O", CultureInfo.InvariantCulture);
    private static bool TryMillis(JsonElement value, out long ms)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out ms)) return true;
        ms = 0;
        return false;
    }
    private static string? Text(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() : null;
    private static string RequiredText(JsonElement value, string name) =>
        Text(value, name) ?? throw new ProtocolException("validation_error", $"Не указано поле {name}");
    private static string[] Strings(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Array
            ? property.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToArray()
            : [];
}
