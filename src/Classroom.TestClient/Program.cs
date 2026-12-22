using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Classroom.Contracts;

Console.OutputEncoding = Encoding.UTF8;
var argsMap = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
for (var i = 0; i < args.Length; i++)
{
    if (!args[i].StartsWith("--", StringComparison.Ordinal)) continue;
    var key = args[i][2..];
    argsMap[key] = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : null;
}

var baseUrl = (argsMap.GetValueOrDefault("url") ?? "http://127.0.0.1:7443").TrimEnd('/');
var username = argsMap.GetValueOrDefault("user") ?? "admin";
var loginInput = argsMap.GetValueOrDefault("password") ?? Environment.GetEnvironmentVariable("CLASSROOM_TEST_PASSWORD") ?? "";
var insecure = argsMap.ContainsKey("insecure");
var verbose = argsMap.ContainsKey("verbose");
var caPath = argsMap.GetValueOrDefault("ca");
if (string.IsNullOrEmpty(loginInput))
{
    Console.Error.WriteLine("Нужен --password или CLASSROOM_TEST_PASSWORD");
    return 2;
}

var handler = new HttpClientHandler();
if (insecure) handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
else if (!string.IsNullOrWhiteSpace(caPath))
{
    var deploymentCa = X509CertificateLoader.LoadCertificateFromFile(caPath);
    handler.ServerCertificateCustomValidationCallback = (_, cert, _, errors) => ValidateWithCa(deploymentCa, cert, errors);
}
using var http = new HttpClient(handler) { BaseAddress = new Uri(baseUrl + "/") };
string? authHeader = null;
var suffix = Guid.NewGuid().ToString("N")[..8];
using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var ct = cts.Token;

try
{
    var login = await Send("POST", "api/v1/auth/login", new { username, password = loginInput });
    authHeader = login.GetProperty("token").GetString()!;
    Console.WriteLine($"login ok: {login.GetProperty("user").GetProperty("username").GetString()}");

    var room = await Send("POST", "api/v1/classrooms", new { name = "Аудитория " + suffix, number = "T-" + suffix, layout = new { objects = Array.Empty<object>() } });
    var classroomId = room.GetProperty("id").GetString()!;
    var regKey = await Send("POST", "api/v1/registration-keys", new { classroomId, ttlSeconds = 300, maxUses = 3 });
    var enrollment = await Send("POST", "api/v1/workstations/enroll", new
    {
        registrationKey = regKey.GetProperty("key").GetString(),
        name = "test-pc-" + suffix,
        displayName = "Тестовый ПК",
        clientVersion = "1.0.0",
        osInfo = Environment.OSVersion.VersionString,
        modules = new[] { new { module = "test", version = "1.0", capabilities = new[] { "command.cancel" } } },
    });
    var workstationId = enrollment.GetProperty("workstationId").GetString()!;
    var stationKeyValue = enrollment.GetProperty("credential").GetString()!;
    if (enrollment.GetProperty("registrationStatus").GetString() != "active") throw new Exception("Ключ не активировал ПК");
    Console.WriteLine($"workstation active: {workstationId}");

    var wsUri = new Uri((baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        ? "wss://" + baseUrl[8..] : "ws://" + baseUrl[7..]) + "/ws");
    using var socket = new ClientWebSocket();
    socket.Options.SetRequestHeader("Authorization", "Bearer " + stationKeyValue);
    if (insecure) socket.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
    else if (!string.IsNullOrWhiteSpace(caPath))
    {
        var deploymentCa = X509CertificateLoader.LoadCertificateFromFile(caPath);
        socket.Options.RemoteCertificateValidationCallback = (_, cert, _, errors) => ValidateWithCa(deploymentCa, cert, errors);
    }
    await socket.ConnectAsync(wsUri, ct);
    var queue = new ConcurrentQueue<JsonElement>();
    var sendLock = new SemaphoreSlim(1, 1);
    using var loops = CancellationTokenSource.CreateLinkedTokenSource(ct);
    var receive = Task.Run(async () =>
    {
        try { await ReceiveLoopAsync(socket, queue, sendLock, loops.Token, verbose); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine("RECEIVE_FAIL " + ex);
            throw;
        }
    }, loops.Token);

    async Task SendWs(string type, object payload)
    {
        var envelope = Envelope.Create(type, payload);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await sendLock.WaitAsync(ct);
        try { await socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct); }
        finally { sendLock.Release(); }
    }

    await WaitFor(queue, e => e.GetProperty("type").GetString() == "hello", ct);
    await SendWs("client.hello", new { clientVersion = "1.0.0", modules = new[] { new { module = "test", version = "1.0", capabilities = new[] { "command.cancel" } } } });
    await WaitFor(queue, e => e.GetProperty("type").GetString() == "ready", ct);

    var idem = "smoke-" + suffix;
    var commandPayload = new
    {
        mode = "immediate", module = "test", action = "ping", parameters = new { message = "hello" },
        targets = new { workstationIds = new[] { workstationId } }, ttlSeconds = 60, idempotencyKey = idem,
    };
    var created = await Send("POST", "api/v1/commands", commandPayload);
    var batchId = created.GetProperty("id").GetString()!;
    var commandId = created.GetProperty("commands")[0].GetProperty("id").GetString()!;
    var repeat = await Send("POST", "api/v1/commands", commandPayload);
    if (repeat.GetProperty("id").GetString() != batchId) throw new Exception("idempotencyKey не вернул ту же группу");

    JsonElement final = default;
    var deadline = DateTime.UtcNow.AddSeconds(12);
    while (DateTime.UtcNow < deadline)
    {
        final = await Send("GET", "api/v1/commands/" + commandId);
        if (final.GetProperty("status").GetString() == "succeeded") break;
        if (final.GetProperty("status").GetString() is "failed" or "timed_out" or "unknown") break;
        await Task.Delay(100, ct);
    }
    if (final.ValueKind == JsonValueKind.Undefined || final.GetProperty("status").GetString() != "succeeded")
        throw new Exception("Команда не завершилась: " + final);
    if (final.GetProperty("progress").GetInt32() != 100) throw new Exception("Неверный итоговый прогресс");

    var batch = await Send("GET", "api/v1/batches/" + batchId);
    if (batch.GetProperty("status").GetString() != "succeeded") throw new Exception("Группа не завершилась успешно");
    Console.WriteLine($"PASS command {commandId}: ack/progress/result, batch {batchId} succeeded");
    Console.WriteLine($"PASS timing: {DateTime.UtcNow:O}");

    loops.Cancel();
    try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None); } catch { }
    try { await receive; } catch (OperationCanceledException) { }
    Console.WriteLine("PASS smoke");
    return 0;

    async Task<JsonElement> Send(string method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (authHeader is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authHeader);
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new Exception($"{(int)response.StatusCode} {method} {path}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine("FAIL " + ex.Message);
    return 1;
}

static async Task ReceiveLoopAsync(ClientWebSocket socket, ConcurrentQueue<JsonElement> queue, SemaphoreSlim sendLock, CancellationToken ct, bool verbose)
{
    var buffer = new byte[8192];
    while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
    {
        using var message = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close) return;
            message.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);
        if (result.MessageType != WebSocketMessageType.Text) continue;
        using var doc = JsonDocument.Parse(message.ToArray());
        var envelope = doc.RootElement.Clone();
        queue.Enqueue(envelope);
        var type = envelope.GetProperty("type").GetString();
        if (verbose) Console.WriteLine("WS <- " + type);
        if (type != "command.dispatch") continue;
        var payload = envelope.GetProperty("payload");
        var commandId = payload.GetProperty("commandId").GetString()!;
        var replies = new (string Type, object Body)[]
        {
            ("command.ack", new { commandId }),
            ("command.progress", new { commandId, progress = 50 }),
            ("command.result", new { commandId, status = "succeeded", result = new { ok = true, echo = payload.GetProperty("action").GetString() } }),
        };
        foreach (var reply in replies)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(Envelope.Create(reply.Type, reply.Body), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            await sendLock.WaitAsync(ct);
            try { await socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct); }
            finally { sendLock.Release(); }
        }
    }
}

static async Task<JsonElement> WaitFor(ConcurrentQueue<JsonElement> queue, Func<JsonElement, bool> predicate, CancellationToken ct)
{
    while (!ct.IsCancellationRequested)
    {
        while (queue.TryDequeue(out var item))
        {
            var type = item.GetProperty("type").GetString();
            if (type == "error") throw new Exception("WS error: " + item.GetProperty("payload").GetRawText());
            if (predicate(item)) return item;
        }
        await Task.Delay(50, ct);
    }
    throw new TimeoutException();
}

static bool ValidateWithCa(X509Certificate2 ca, X509Certificate? certificate, SslPolicyErrors errors)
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
