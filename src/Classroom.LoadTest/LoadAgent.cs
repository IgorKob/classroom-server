using System.Diagnostics;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Classroom.Contracts;

namespace Classroom.LoadTest;

/// <summary>
/// Один WSS-агент ПК: держит соединение, проходит hello → client.hello → ready,
/// шлёт heartbeat, отвечает ack/progress/result на command.dispatch и корректно закрывается.
/// </summary>
internal sealed class LoadAgent : IDisposable
{
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);
    private static readonly object[] Modules =
    [
        new { module = "test", version = "1.0", capabilities = new[] { "command.cancel" } },
    ];

    private readonly int _index;
    private readonly string _workstationId;
    private readonly string _credential;
    private readonly Uri _wsUri;
    private readonly bool _insecure;
    private readonly X509Certificate2? _ca;
    private readonly ClientWebSocket _socket = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _heartbeatCts = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _receiveTask = Task.CompletedTask;
    private Task _heartbeatTask = Task.CompletedTask;
    private long _heartbeatIntervalMs = Protocol.DefaultHeartbeatMs;
    private int _heartbeatsSent;
    private int _dispatchesReceived;
    private int _resultsSent;
    private int _resultsSucceeded;
    private double _dispatchToSuccessMs;
    private string? _failure;
    private volatile bool _serverClosed;
    private volatile bool _closing;

    public LoadAgent(int index, string workstationId, string credential, Uri wsUri, bool insecure, X509Certificate2? ca)
    {
        _index = index;
        _workstationId = workstationId;
        _credential = credential;
        _wsUri = wsUri;
        _insecure = insecure;
        _ca = ca;
    }

    public int Index => _index;
    public string WorkstationId => _workstationId;
    public bool IsReady => _ready.Task.IsCompletedSuccessfully;
    public string? Failure => Volatile.Read(ref _failure);
    public int HeartbeatsSent => Volatile.Read(ref _heartbeatsSent);
    public int DispatchesReceived => Volatile.Read(ref _dispatchesReceived);
    public int ResultsSent => Volatile.Read(ref _resultsSent);
    public int ResultsSucceeded => Volatile.Read(ref _resultsSucceeded);
    public double DispatchToSuccessMs => _dispatchToSuccessMs;
    public long HeartbeatIntervalMs => Interlocked.Read(ref _heartbeatIntervalMs);

    public async Task ConnectAsync(CancellationToken ct)
    {
        if (_insecure)
            _socket.Options.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
        else if (_ca is not null)
        {
            var ca = _ca;
            _socket.Options.RemoteCertificateValidationCallback = (_, cert, _, errors) => Tls.ValidateWithCa(ca, cert, errors);
        }
        _socket.Options.SetRequestHeader("Authorization", "Bearer " + _credential);
        await _socket.ConnectAsync(_wsUri, ct).ConfigureAwait(false);
        _receiveTask = Task.Run(ReceiveLoopAsync);
    }

    public async Task WaitReadyAsync(CancellationToken ct)
    {
        try
        {
            await _ready.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // ReceiveLoop завершился до ready и отменил TCS; отдаём содержательную причину.
            throw new InvalidOperationException(Failure ?? "соединение закрыто до ready");
        }
    }

    /// <summary>Отправляет close frame, ждёт ответный close от сервера и только потом освобождает сокет.</summary>
    public async Task<bool> CloseGracefullyAsync(TimeSpan timeout)
    {
        _closing = true;
        _heartbeatCts.Cancel();
        try { await _heartbeatTask.ConfigureAwait(false); } catch { }

        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await _sendLock.WaitAsync(cts.Token).ConfigureAwait(false);
            try
            {
                if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", cts.Token).ConfigureAwait(false);
            }
            finally { _sendLock.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (ObjectDisposedException) { }

        try { await _receiveTask.WaitAsync(cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception) { }

        if (!_serverClosed)
        {
            try { _socket.Abort(); } catch { }
        }
        return _serverClosed;
    }

    public void Dispose()
    {
        _closing = true;
        try { _heartbeatCts.Cancel(); } catch { }
        try { _socket.Abort(); } catch { }
        _socket.Dispose();
        _heartbeatCts.Dispose();
        _sendLock.Dispose();
    }

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (_socket.State is WebSocketState.Open or WebSocketState.CloseSent)
            {
                WebSocketReceiveResult result;
                try { result = await _socket.ReceiveAsync(buffer, CancellationToken.None).ConfigureAwait(false); }
                catch (WebSocketException ex) { if (!_closing) SetFailure("receive: " + ex.Message); break; }
                catch (ObjectDisposedException) { break; }

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    _serverClosed = true;
                    if (_socket.State == WebSocketState.CloseReceived) await ReplyCloseAsync().ConfigureAwait(false);
                    break;
                }

                message.Write(buffer, 0, result.Count);
                if (message.Length > 2 * 1024 * 1024) { SetFailure("receive: frame > 2 MiB"); break; }
                if (!result.EndOfMessage) continue;

                var json = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                message.SetLength(0);
                try { await HandleMessageAsync(json).ConfigureAwait(false); }
                catch (Exception ex) { if (!_closing) SetFailure("handle: " + ex.Message); }
            }
        }
        catch (Exception ex) { if (!_closing) SetFailure("receive: " + ex.Message); }
        finally
        {
            if (!_closing && _serverClosed && Failure is null) SetFailure("server closed connection");
            _ready.TrySetCanceled();
        }
    }

    private async Task HandleMessageAsync(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
        var payload = root.TryGetProperty("payload", out var p) ? p : default;

        switch (type)
        {
            case "hello":
                if (payload.ValueKind == JsonValueKind.Object &&
                    payload.TryGetProperty("heartbeatIntervalMs", out var hb) && hb.TryGetInt64(out var ms) && ms > 0)
                    Interlocked.Exchange(ref _heartbeatIntervalMs, Math.Clamp(ms, 500, 60_000));
                await SendAsync("client.hello", new
                {
                    clientVersion = "1.0.0",
                    osInfo = Environment.OSVersion.VersionString,
                    modules = Modules,
                }).ConfigureAwait(false);
                break;

            case "ready":
                if (_ready.TrySetResult()) _heartbeatTask = Task.Run(HeartbeatLoopAsync);
                break;

            case "command.dispatch":
                await HandleDispatchAsync(payload).ConfigureAwait(false);
                break;

            case "heartbeat.ack":
                break;

            case "error":
                var code = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("code", out var c) ? c.GetString() : null;
                var text = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("message", out var m) ? m.GetString() : null;
                SetFailure($"ws error {code ?? "?"}: {text ?? "?"}");
                break;

            // command.acknowledged / command.progress.ack / command.result.ack / event и т.п. не нужны для метрик.
        }
    }

    private async Task HandleDispatchAsync(JsonElement payload)
    {
        var commandId = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("commandId", out var cid) ? cid.GetString() : null;
        if (string.IsNullOrWhiteSpace(commandId)) { SetFailure("command.dispatch без commandId"); return; }
        var action = payload.TryGetProperty("action", out var a) ? a.GetString() ?? "ping" : "ping";

        var started = Stopwatch.GetTimestamp();
        Interlocked.Increment(ref _dispatchesReceived);
        try
        {
            await SendAsync("command.ack", new { commandId }).ConfigureAwait(false);
            await SendAsync("command.progress", new { commandId, progress = 50 }).ConfigureAwait(false);
            await SendAsync("command.result", new
            {
                commandId,
                status = "succeeded",
                result = new { ok = true, echo = action, workstationId = _workstationId, agent = _index },
            }).ConfigureAwait(false);
            Interlocked.Increment(ref _resultsSent);
            Interlocked.Increment(ref _resultsSucceeded);
            _dispatchToSuccessMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }
        catch (Exception ex)
        {
            if (!_closing) SetFailure($"command {commandId}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task HeartbeatLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(HeartbeatIntervalMs));
        try
        {
            while (await timer.WaitForNextTickAsync(_heartbeatCts.Token).ConfigureAwait(false))
            {
                await SendAsync("heartbeat", new { }, _heartbeatCts.Token).ConfigureAwait(false);
                Interlocked.Increment(ref _heartbeatsSent);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_closing) SetFailure("heartbeat: " + ex.Message); }
    }

    private async Task SendAsync(string type, object payload, CancellationToken ct = default)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(Envelope.Create(type, payload), WireJson);
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_socket.State != WebSocketState.Open)
                throw new WebSocketException($"WebSocket в состоянии {_socket.State}");
            await _socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally { _sendLock.Release(); }
    }

    private async Task ReplyCloseAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _sendLock.WaitAsync(cts.Token).ConfigureAwait(false);
            try
            {
                if (_socket.State == WebSocketState.CloseReceived)
                    await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token).ConfigureAwait(false);
            }
            finally { _sendLock.Release(); }
        }
        catch { }
    }

    private void SetFailure(string message) => Interlocked.CompareExchange(ref _failure, message, null);
}

internal static class Tls
{
    /// <summary>Та же проверка, что в Classroom.TestClient: цепочка строится от указанного CA, имя проверяется.</summary>
    public static bool ValidateWithCa(X509Certificate2 ca, X509Certificate? certificate, SslPolicyErrors errors)
    {
        if (certificate is null) return false;
        if ((errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) != 0) return false;
        using var leaf = certificate as X509Certificate2 ?? new X509Certificate2(certificate);
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(leaf);
    }
}
