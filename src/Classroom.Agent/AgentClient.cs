using System.Net.WebSockets;
using System.Text.Json;
using Classroom.Contracts;

namespace Classroom.Agent;

public sealed class AgentAccessRevokedException : Exception
{
    public AgentAccessRevokedException() : base("Core отозвал доступ агента") { }
}

public sealed record AgentSessionResult(bool Ready);

public sealed class AgentClient
{
    private const int MaxMessageBytes = 1_048_576;
    private static readonly JsonSerializerOptions WireOptions = new(JsonSerializerDefaults.Web);
    private readonly AgentConfig _config;
    private readonly CoreApiClient _api;
    private readonly Func<AgentIdentity> _getIdentity;
    private readonly Func<AgentIdentity, CancellationToken, Task> _updateIdentity;
    private readonly AgentCommandProcessor _commands;
    private readonly DeliveryReceiver _deliveries;
    private readonly TelemetrySampler _telemetry;
    private readonly InventoryCollector _inventory;
    private readonly AgentLogger _logger;
    private readonly Func<bool, CancellationToken, Task>? _connectionChanged;
    private int _heartbeatIntervalMs = Protocol.DefaultHeartbeatMs;
    private int _heartbeatTimeoutMs = Protocol.DefaultHeartbeatTimeoutMs;
    private readonly object _telemetryGate = new();
    private CancellationTokenSource? _telemetryCts;

    public AgentClient(AgentConfig config, CoreApiClient api, Func<AgentIdentity> getIdentity,
        Func<AgentIdentity, CancellationToken, Task> updateIdentity,
        AgentCommandProcessor commands, DeliveryReceiver deliveries, TelemetrySampler telemetry,
        InventoryCollector inventory, AgentLogger logger,
        Func<bool, CancellationToken, Task>? connectionChanged = null)
    {
        _config = config;
        _api = api;
        _getIdentity = getIdentity;
        _updateIdentity = updateIdentity;
        _commands = commands;
        _deliveries = deliveries;
        _telemetry = telemetry;
        _inventory = inventory;
        _logger = logger;
        _connectionChanged = connectionChanged;
    }

    public async Task<AgentSessionResult> RunOnceAsync(string credential, CancellationToken ct)
    {
        if (!await _api.IsCredentialAcceptedAsync(credential, ct).ConfigureAwait(false))
            throw new AgentAccessRevokedException();
        using var socket = new ClientWebSocket();
        if (_api.BaseAddress.Scheme == "https")
            socket.Options.RemoteCertificateValidationCallback = PinnedTls.Callback(_config.CertificatePinSha256);
        socket.Options.SetRequestHeader("Authorization", "Bearer " + credential);
        await socket.ConnectAsync(WebSocketUri(_api.BaseAddress), ct).ConfigureAwait(false);

        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var sendGate = new SemaphoreSlim(1, 1);
        Task Send(string type, object payload, CancellationToken sendCt) =>
            SendEnvelopeAsync(socket, sendGate, type, payload, sendCt);
        var heartbeat = HeartbeatLoopAsync(socket, sendGate, sessionCts);
        var ready = false;
        var contacted = false;
        try
        {
            await Send("client.hello", HelloPayload(), sessionCts.Token).ConfigureAwait(false);
            while (socket.State == WebSocketState.Open && !sessionCts.IsCancellationRequested)
            {
                JsonDocument? document;
                using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCts.Token))
                {
                    readCts.CancelAfter(Math.Clamp(_heartbeatTimeoutMs + 2000, 5000, 180_000));
                    try { document = await ReceiveAsync(socket, readCts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!sessionCts.IsCancellationRequested)
                    {
                        throw new TimeoutException("Core не отвечает на heartbeat");
                    }
                }
                if (document is null) break;
                using (document)
                {
                    var root = document.RootElement;
                    var type = root.TryGetProperty("type", out var typeElement) ? typeElement.GetString() ?? "" : "";
                    var payload = root.TryGetProperty("payload", out var payloadElement) ? payloadElement : default;
                    var justReady = await DispatchAsync(socket, sendGate, type, payload, sessionCts.Token).ConfigureAwait(false);
                    if (!contacted && type is "hello" or "ready" or "enrollment.pending")
                    {
                        contacted = true;
                        if (_connectionChanged is not null)
                            await _connectionChanged(true, sessionCts.Token).ConfigureAwait(false);
                    }
                    if (justReady) ready = true;
                }
            }
        }
        finally
        {
            sessionCts.Cancel();
            StopTelemetryLoop();
            try { await heartbeat.ConfigureAwait(false); } catch (OperationCanceledException) { }
            if (contacted && _connectionChanged is not null)
            {
                try { await _connectionChanged(false, CancellationToken.None).ConfigureAwait(false); } catch { }
            }
        }
        return new AgentSessionResult(ready);
    }

    private async Task<bool> DispatchAsync(ClientWebSocket socket, SemaphoreSlim sendGate, string type,
        JsonElement payload, CancellationToken ct)
    {
        Task Send(string outgoingType, object outgoingPayload, CancellationToken sendCt) =>
            SendEnvelopeAsync(socket, sendGate, outgoingType, outgoingPayload, sendCt);
        switch (type)
        {
            case "hello":
                UpdateHeartbeatSettings(payload);
                return false;
            case "ready":
                await MarkActiveAsync(ct).ConfigureAwait(false);
                await StartInventoryAsync(Send, ct).ConfigureAwait(false);
                await SendDiagnosticAsync(Send, "AGENT_CONNECTED", "info",
                    "Агент подключён и готов к работе", ct).ConfigureAwait(false);
                return true;
            case "enrollment.pending":
                await MarkStatusAsync("pending", ct).ConfigureAwait(false);
                return false;
            case "enrollment.approved":
                await ApplyRegistrationStatusAsync(payload.Text("registrationStatus") ?? "active", Send, ct).ConfigureAwait(false);
                return false;
            case "workstation.status":
                await ApplyRegistrationStatusAsync(payload.Text("registrationStatus") ?? "", Send, ct).ConfigureAwait(false);
                return false;
            case "command.dispatch":
                try { await _commands.HandleDispatchAsync(payload, Send, ct).ConfigureAwait(false); }
                catch (AgentCommandException ex) { _logger.Warn($"Некорректная команда: {ex.Message}"); }
                return false;
            case "command.query":
                await _commands.HandleReconcileAsync(payload, Send, ct).ConfigureAwait(false);
                return false;
            case "command.cancel":
                await _commands.HandleCancelAsync(payload, Send, ct).ConfigureAwait(false);
                return false;
            case "delivery.receive":
                var cloned = payload.Clone();
                _ = ReceiveDeliveryInBackgroundAsync(cloned, Send, ct);
                return false;
            case "telemetry.start":
                var interval = (int)Math.Clamp(payload.LongOr("intervalMs", 1000), 250, 60_000);
                StartTelemetryLoop(Send, interval, ct);
                return false;
            case "telemetry.stop":
                StopTelemetryLoop();
                return false;
            case "telemetry.history.request":
                var requestId = payload.RequiredText("requestId");
                var from = payload.Long("from");
                var to = payload.Long("to");
                var history = _telemetry.History(from, to).Select(s => new { at = s.At, data = s }).ToList();
                await Send("telemetry.history.response", new { requestId, data = history }, ct).ConfigureAwait(false);
                return false;
            case "error":
                var code = payload.Text("code") ?? "CORE_ERROR";
                var message = payload.Text("message") ?? "Ошибка Core";
                if (code is "AUTH_INVALID" or "FORBIDDEN" or "TARGET_DISABLED")
                    throw new AgentAccessRevokedException();
                if (code != "ENROLLMENT_PENDING") _logger.Warn($"Core: {code} {message}");
                return false;
            case "command.result.ack":
            case "command.acknowledged":
            case "command.progress.ack":
            case "delivery.ack":
            case "delivery.progress.ack":
            case "telemetry.started":
            case "heartbeat.ack":
            case "inventory.ack":
            case "diagnostic.ack":
                return false;
            default:
                _logger.Info($"Неизвестное сообщение Core проигнорировано: {type}");
                return false;
        }
    }

    private async Task ReceiveDeliveryInBackgroundAsync(JsonElement payload,
        Func<string, object, CancellationToken, Task> send, CancellationToken ct)
    {
        try { await _deliveries.ReceiveAsync(payload, send, ct).ConfigureAwait(false); }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { _logger.Error("Фоновая доставка завершилась ошибкой", ex); }
    }

    private async Task ApplyRegistrationStatusAsync(string status,
        Func<string, object, CancellationToken, Task> send, CancellationToken ct)
    {
        if (status is not ("pending" or "active"))
            throw new AgentAccessRevokedException();
        await MarkStatusAsync(status, ct).ConfigureAwait(false);
        if (status == "active")
            await send("client.hello", HelloPayload(), ct).ConfigureAwait(false);
    }

    private async Task MarkActiveAsync(CancellationToken ct)
    {
        var current = _getIdentity();
        if (current.RegistrationStatus != "active")
            await _updateIdentity(current with { RegistrationStatus = "active" }, ct).ConfigureAwait(false);
    }

    private async Task MarkStatusAsync(string status, CancellationToken ct)
    {
        var current = _getIdentity();
        if (current.RegistrationStatus != status)
            await _updateIdentity(current with { RegistrationStatus = status }, ct).ConfigureAwait(false);
    }

    private object HelloPayload() => new
    {
        clientVersion = AgentInfo.Version,
        osInfo = AgentInfo.OsInfo,
        modules = AgentInfo.Modules.Select(m => new
        {
            module = m.Module, version = m.Version, capabilities = m.Capabilities,
        }),
    };

    private void UpdateHeartbeatSettings(JsonElement payload)
    {
        if (payload.ValueKind == JsonValueKind.Object)
        {
            _heartbeatIntervalMs = (int)Math.Clamp(payload.LongOr("heartbeatIntervalMs", _heartbeatIntervalMs),
                250, 600_000);
            _heartbeatTimeoutMs = (int)Math.Clamp(payload.LongOr("heartbeatTimeoutMs", _heartbeatTimeoutMs),
                1000, 300_000);
        }
    }

    private async Task HeartbeatLoopAsync(ClientWebSocket socket, SemaphoreSlim sendGate,
        CancellationTokenSource sessionCts)
    {
        try
        {
            while (!sessionCts.IsCancellationRequested)
            {
                await Task.Delay(Volatile.Read(ref _heartbeatIntervalMs), sessionCts.Token).ConfigureAwait(false);
                await SendEnvelopeAsync(socket, sendGate, "heartbeat", new { }, sessionCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!sessionCts.IsCancellationRequested)
            {
                _logger.Warn($"Heartbeat не отправлен: {ex.GetType().Name}");
                sessionCts.Cancel();
            }
        }
    }

    private static Task SendEnvelopeAsync(ClientWebSocket socket, SemaphoreSlim sendGate, string type, object payload,
        CancellationToken ct) =>
        SendEnvelopeCoreAsync(socket, sendGate, type, payload, ct);

    private static async Task SendEnvelopeCoreAsync(ClientWebSocket socket, SemaphoreSlim sendGate, string type,
        object payload, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(Envelope.Create(type, payload), WireOptions);
        await sendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (socket.State != WebSocketState.Open) throw new WebSocketException("WebSocket закрыт");
            await socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally
        {
            sendGate.Release();
        }
    }

    private async Task StartInventoryAsync(Func<string, object, CancellationToken, Task> send, CancellationToken ct)
    {
        var snapshot = _inventory.Collect();
        await send("inventory.report", new { hardware = snapshot.Hardware, software = snapshot.Software }, ct).ConfigureAwait(false);
        _ = InventoryScheduleAsync(send, ct);
    }

    private async Task InventoryScheduleAsync(Func<string, object, CancellationToken, Task> send, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromHours(6), ct).ConfigureAwait(false);
                var snapshot = _inventory.Collect();
                await send("inventory.report", new { hardware = snapshot.Hardware, software = snapshot.Software }, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger.Warn($"Плановая инвентаризация не отправлена: {ex.GetType().Name}"); }
    }

    private async Task SendDiagnosticAsync(Func<string, object, CancellationToken, Task> send, string code,
        string severity, string message, CancellationToken ct)
    {
        try
        {
            await send("diagnostic.report", new
            {
                code, severity, message, data = new
                {
                    agentVersion = AgentInfo.Version, modules = AgentInfo.Modules.Select(m => m.Module).ToArray(),
                    connection = "wss", policyModule = "not_installed",
                },
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) { _logger.Warn($"Диагностика не отправлена: {ex.GetType().Name}"); }
    }

    private void StartTelemetryLoop(Func<string, object, CancellationToken, Task> send, int intervalMs,
        CancellationToken sessionToken)
    {
        lock (_telemetryGate)
        {
            _telemetryCts?.Cancel();
            _telemetryCts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
            var local = _telemetryCts;
            _ = TelemetryLoopAsync(send, intervalMs, local);
        }
    }

    private async Task TelemetryLoopAsync(Func<string, object, CancellationToken, Task> send, int intervalMs,
        CancellationTokenSource cts)
    {
        try
        {
            while (!cts.IsCancellationRequested)
            {
                var sample = _telemetry.Capture();
                await send("telemetry.sample", new { data = sample }, cts.Token).ConfigureAwait(false);
                await Task.Delay(intervalMs, cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger.Warn($"Телеметрия не отправлена: {ex.GetType().Name}"); }
    }

    private void StopTelemetryLoop()
    {
        lock (_telemetryGate) _telemetryCts?.Cancel();
    }

    private static Uri WebSocketUri(Uri baseAddress)
    {
        var builder = new UriBuilder(baseAddress)
        {
            Scheme = baseAddress.Scheme == "https" ? "wss" : "ws",
            Path = baseAddress.AbsolutePath.TrimEnd('/') + "/ws",
            Query = "",
        };
        return builder.Uri;
    }

    private static async Task<JsonDocument?> ReceiveAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[65536];
        using var stream = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            if (result.MessageType != WebSocketMessageType.Text) throw new WebSocketException("Допустим только текстовый JSON");
            stream.Write(buffer, 0, result.Count);
            if (stream.Length > MaxMessageBytes) throw new WebSocketException("Слишком большое сообщение Core");
            if (!result.EndOfMessage) continue;
            return JsonDocument.Parse(stream.ToArray());
        }
    }
}
