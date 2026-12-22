using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Classroom.Contracts;
using Classroom.Core;

namespace Classroom.Host;

public sealed class WebSocketPeer
{
    private readonly WebSocket _socket;
    private readonly int _maxFrameBytes;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private int _closed;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public WebSocketPeer(WebSocket socket, int maxFrameBytes)
    {
        _socket = socket;
        _maxFrameBytes = maxFrameBytes;
    }

    public async Task SendAsync(Envelope envelope, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _closed) != 0) return;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, JsonOptions);
        await _sendLock.WaitAsync(ct);
        try
        {
            if (_socket.State != WebSocketState.Open) return;
            await _socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task CloseAsync(string reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        try
        {
            await _sendLock.WaitAsync();
            try
            {
                if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    var text = reason.Length > 100 ? reason[..100] : reason;
                    await _socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, text, CancellationToken.None);
                }
            }
            finally
            {
                _sendLock.Release();
            }
        }
        catch (WebSocketException) { }
        catch (ObjectDisposedException) { }
    }

    public async Task ReceiveLoopAsync(ClientConnection connection, ServerCore core, CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var message = new MemoryStream();
        var windowStart = Environment.TickCount64;
        var windowCount = 0;
        while (_socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            WebSocketReceiveResult result;
            try { result = await _socket.ReceiveAsync(buffer, ct); }
            catch (WebSocketException) { break; }
            if (result.MessageType == WebSocketMessageType.Close)
            {
                try
                {
                    if (_socket.State == WebSocketState.CloseReceived)
                        await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                }
                catch (WebSocketException) { }
                break;
            }
            if (result.MessageType != WebSocketMessageType.Text)
            {
                await SendAsync(Envelope.Create("error", new { code = "VALIDATION_ERROR", message = "Допустим только текстовый JSON" }), ct);
                await CloseAsync("binary unsupported");
                break;
            }
            message.Write(buffer, 0, result.Count);
            if (message.Length > _maxFrameBytes)
            {
                await SendAsync(Envelope.Create("error", new { code = "VALIDATION_ERROR", message = "Слишком большое сообщение" }), ct);
                await CloseAsync("message too large");
                break;
            }
            if (!result.EndOfMessage) continue;
            var now = Environment.TickCount64;
            if (now - windowStart >= 1000) { windowStart = now; windowCount = 0; }
            if (++windowCount > 300)
            {
                await SendAsync(Envelope.Create("error", new { code = "RATE_LIMITED", message = "Слишком много сообщений" }), ct);
                await CloseAsync("rate limited");
                break;
            }
            Envelope? envelope = null;
            try
            {
                envelope = JsonSerializer.Deserialize<Envelope>(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length), JsonOptions);
            }
            catch (JsonException)
            {
                await SendAsync(Envelope.Create("error", new { code = "VALIDATION_ERROR", message = "Некорректный JSON" }), ct);
            }
            message.SetLength(0);
            if (envelope is null) continue;
            await core.HandleMessageAsync(connection, envelope, ct);
        }
    }
}
