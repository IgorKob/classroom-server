using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Classroom.Agent;
using Xunit;

namespace Classroom.Agent.Tests;

public sealed class AgentFlowTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "classroom-agent-tests",
        Guid.NewGuid().ToString("N"));
    private readonly AgentLogger _logger;

    public AgentFlowTests()
    {
        Directory.CreateDirectory(_root);
        _logger = new AgentLogger(Path.Combine(_root, "logs"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static JsonElement Payload(object value) =>
        JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web);

    private static async Task WaitForAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException("Условие не выполнено вовремя");
            await Task.Delay(20);
        }
    }

    private sealed class FakePower : ISystemPower
    {
        public int Calls { get; private set; }
        public TaskCompletionSource<int>? Gate { get; set; }
        public Task<int> RequestAsync(string action, string? comment, CancellationToken ct)
        {
            Calls++;
            return Gate?.Task ?? Task.FromResult(0);
        }
        public Task<int> AbortAsync(CancellationToken ct) => Task.FromResult(0);
    }

    private static Func<string, object, CancellationToken, Task> Collector(
        ConcurrentQueue<(string Type, JsonElement Payload)> sent) =>
        (type, payload, _) =>
        {
            sent.Enqueue((type, Payload(payload)));
            return Task.CompletedTask;
        };

    [Fact]
    public async Task PowerCommand_AcknowledgesExecutes_AndDuplicateIsIdempotent()
    {
        var journal = new CommandJournal(Path.Combine(_root, "commands.json"));
        var fake = new FakePower();
        using var lifetime = new CancellationTokenSource();
        var processor = new AgentCommandProcessor(journal,
            new PowerCommandExecutor(fake, () => 100, "windows"), _logger, () => 100, lifetime.Token);
        var sent = new ConcurrentQueue<(string Type, JsonElement Payload)>();
        var dispatch = Payload(new
        {
            commandId = "cmd-1", module = "Power", action = "shutdown",
            parameters = new { comment = "Плановое выключение" }, expiresAt = 50_000,
        });

        await processor.HandleDispatchAsync(dispatch, Collector(sent), CancellationToken.None);
        await WaitForAsync(() => sent.Any(x => x.Type == "command.result"));
        var list = sent.ToList();
        Assert.Equal("command.ack", list[0].Type);
        var result = list.Last(x => x.Type == "command.result").Payload;
        Assert.Equal("cmd-1", result.GetProperty("commandId").GetString());
        Assert.Equal("succeeded", result.GetProperty("status").GetString());
        Assert.Equal("shutdown", result.GetProperty("result").GetProperty("action").GetString());
        Assert.Equal(1, fake.Calls);
        Assert.Equal("succeeded", journal.Get("cmd-1")!.Status);

        // A repeated dispatch (for example after a reconnect) returns the saved result, not another shutdown.
        await processor.HandleDispatchAsync(dispatch, Collector(sent), CancellationToken.None);
        Assert.Equal(2, sent.Count(x => x.Type == "command.result" && x.Payload.GetProperty("commandId").GetString() == "cmd-1"));
        Assert.Equal(1, fake.Calls);
    }

    [Fact]
    public async Task UnsupportedModule_FailsAfterAck_AndUnknownMessageDoesNotExecute()
    {
        var processor = new AgentCommandProcessor(new CommandJournal(Path.Combine(_root, "commands.json")),
            new PowerCommandExecutor(new FakePower(), () => 100, "windows"), _logger, () => 100);
        var sent = new ConcurrentQueue<(string Type, JsonElement Payload)>();
        await processor.HandleDispatchAsync(Payload(new
        {
            commandId = "cmd-2", module = "terminal", action = "exec", parameters = new { }, expiresAt = 50_000,
        }), Collector(sent), CancellationToken.None);
        var list = sent.ToList();
        Assert.Equal("command.ack", list[0].Type);
        var result = list.Last(x => x.Type == "command.result").Payload;
        Assert.Equal("failed", result.GetProperty("status").GetString());
        Assert.Equal("UNSUPPORTED_COMMAND", result.GetProperty("errorCode").GetString());

        await processor.HandleReconcileAsync(Payload(new { commandId = "never-seen" }), Collector(sent),
            CancellationToken.None);
        Assert.Contains(sent, x => x.Type == "command.unknown" &&
                                   x.Payload.GetProperty("commandId").GetString() == "never-seen");
    }

    [Fact]
    public async Task DelayedPower_CanBeCancelledBeforeWindowsIsCalled_AndLateCancelIsRejected()
    {
        var journal = new CommandJournal(Path.Combine(_root, "commands.json"));
        var fake = new FakePower();
        using var lifetime = new CancellationTokenSource();
        var processor = new AgentCommandProcessor(journal,
            new PowerCommandExecutor(fake, () => 100, "windows"), _logger, () => 100, lifetime.Token);
        var sent = new ConcurrentQueue<(string Type, JsonElement Payload)>();
        var send = Collector(sent);
        await processor.HandleDispatchAsync(Payload(new
        {
            commandId = "delayed", module = "power", action = "reboot",
            parameters = new { delaySeconds = 30 }, expiresAt = 50_000,
        }), send, CancellationToken.None);
        await processor.HandleCancelAsync(Payload(new { commandId = "delayed" }), send, CancellationToken.None);
        await WaitForAsync(() => sent.Any(x => x.Type == "command.result" &&
                                             x.Payload.GetProperty("commandId").GetString() == "delayed"));
        var result = sent.Last(x => x.Type == "command.result").Payload;
        Assert.Equal("cancelled", result.GetProperty("status").GetString());
        Assert.Equal(0, fake.Calls);
        Assert.Equal("cancelled", journal.Get("delayed")!.Status);

        // A command whose native request already started cannot be reversed by command.cancel.
        var startedGate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Gate = startedGate;
        await processor.HandleDispatchAsync(Payload(new
        {
            commandId = "started", module = "power", action = "shutdown", parameters = new { }, expiresAt = 50_000,
        }), send, CancellationToken.None);
        await WaitForAsync(() => fake.Calls == 1);
        await processor.HandleCancelAsync(Payload(new { commandId = "started" }), send, CancellationToken.None);
        Assert.Contains(sent, x => x.Type == "command.cancel.reject" &&
                                   x.Payload.GetProperty("commandId").GetString() == "started");
        startedGate.SetResult(0);
        await WaitForAsync(() => journal.Get("started")?.Status == "succeeded");
    }

    [Fact]
    public async Task RestartedProcessor_ReportsUnknown_AndDoesNotReplayAckedPower()
    {
        var journalPath = Path.Combine(_root, "commands.json");
        var journal = new CommandJournal(journalPath);
        journal.Put(new CommandJournalEntry
        {
            CommandId = "interrupted", Module = "power", Action = "shutdown", Status = "acked", UpdatedAt = 100,
        });
        var fake = new FakePower();
        var restarted = new AgentCommandProcessor(new CommandJournal(journalPath),
            new PowerCommandExecutor(fake, () => 200, "windows"), _logger, () => 200);
        var sent = new ConcurrentQueue<(string Type, JsonElement Payload)>();
        await restarted.HandleReconcileAsync(Payload(new { commandId = "interrupted" }), Collector(sent),
            CancellationToken.None);
        Assert.Contains(sent, x => x.Type == "command.unknown");
        Assert.Equal("unknown", new CommandJournal(journalPath).Get("interrupted")!.Status);
        Assert.Equal(0, fake.Calls);
    }

    private sealed class TestHttpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private readonly byte[] _body;
        public int Port { get; }
        public int RequestCount => _requests;
        public ConcurrentQueue<string> Heads { get; } = new();
        private int _requests;

        public TestHttpServer(byte[] body)
        {
            _body = body;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch (OperationCanceledException) { return; }
                catch (SocketException) { return; }
                Interlocked.Increment(ref _requests);
                using (client)
                {
                    try
                    {
                        using var stream = client.GetStream();
                        var head = new List<byte>();
                        var marker = 0;
                        var buffer = new byte[1024];
                        while (marker < 4)
                        {
                            var read = await stream.ReadAsync(buffer, _cts.Token);
                            if (read == 0) break;
                            for (var i = 0; i < read; i++)
                            {
                                var value = buffer[i];
                                head.Add(value);
                                marker = (marker, value) switch
                                {
                                    (0, 13) => 1, (1, 10) => 2, (2, 13) => 3, (3, 10) => 4,
                                    (_, 13) => 1, _ => 0,
                                };
                            }
                        }
                        Heads.Enqueue(Encoding.ASCII.GetString(head.ToArray()));
                        var header = Encoding.ASCII.GetBytes(
                            $"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: {_body.Length}\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(header, _cts.Token);
                        await stream.WriteAsync(_body, _cts.Token);
                        await stream.FlushAsync(_cts.Token);
                    }
                    catch (IOException) { }
                    catch (OperationCanceledException) { return; }
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            _cts.Dispose();
        }
    }

    [Fact]
    public async Task DeliveryReceiver_StreamsVerifiesSavesAndAcknowledges_ThenDeduplicates()
    {
        var bytes = Encoding.UTF8.GetBytes("учебный файл для аудитории");
        var digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        await using var server = new TestHttpServer(bytes);
        using var api = new CoreApiClient($"http://127.0.0.1:{server.Port}/", "");
        var store = new AgentStateStore(_root, exportDirectory: Path.Combine(_root, "desktop"));
        var receiver = new DeliveryReceiver(store, api, _logger);
        var sent = new ConcurrentQueue<(string Type, JsonElement Payload)>();
        var payload = Payload(new Dictionary<string, object?>
        {
            ["deliveryId"] = "delivery-1", ["text"] = "Сделайте задание",
            ["attachment"] = new Dictionary<string, object?>
            {
                ["fileName"] = "task.txt", ["sizeBytes"] = bytes.Length, ["sha256"] = digest,
                ["downloadUrl"] = "/api/v1/deliveries/delivery-1/attachment?workstationId=ws-1",
                ["downloadToken"] = "file-capability-1",
            },
        });
        await receiver.ReceiveAsync(payload, Collector(sent), CancellationToken.None);

        var final = Path.Combine(store.InboxDirectory, "delivery-1", "task.txt");
        Assert.True(File.Exists(final));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(final));
        var exported = Path.Combine(store.ExportDirectory, "task.txt");
        Assert.True(File.Exists(exported));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(exported));
        Assert.True(File.Exists(Path.Combine(store.InboxDirectory, "delivery-1", "receipt.json")));
        Assert.True(File.Exists(Path.Combine(store.NotificationsDirectory, "delivery-1.json")));
        Assert.Contains(sent, x => x.Type == "delivery.progress" && x.Payload.GetProperty("bytesDone").GetInt64() == bytes.Length);
        var ack = Assert.Single(sent.Where(x => x.Type == "delivery.ack").Select(x => x.Payload));
        Assert.Equal("delivered", ack.GetProperty("status").GetString());
        Assert.Equal(1, server.RequestCount);
        Assert.Contains("Authorization: File file-capability-1", server.Heads.Single());

        await receiver.ReceiveAsync(payload, Collector(sent), CancellationToken.None);
        Assert.Equal(1, server.RequestCount);
        Assert.Single(Directory.GetFiles(store.ExportDirectory, "task*.txt"));
        Assert.Equal(2, sent.Count(x => x.Type == "delivery.ack" && x.Payload.GetProperty("status").GetString() == "delivered"));
    }

    [Fact]
    public async Task DeliveryReceiver_HashMismatchFailsWithoutFinalFile()
    {
        var expected = Encoding.UTF8.GetBytes("expected");
        var actual = Encoding.UTF8.GetBytes("tampered");
        await using var server = new TestHttpServer(actual);
        using var api = new CoreApiClient($"http://127.0.0.1:{server.Port}/", "");
        var store = new AgentStateStore(_root, exportDirectory: Path.Combine(_root, "desktop"));
        var receiver = new DeliveryReceiver(store, api, _logger);
        var sent = new ConcurrentQueue<(string Type, JsonElement Payload)>();
        var digest = Convert.ToHexString(SHA256.HashData(expected)).ToLowerInvariant();
        var payload = Payload(new Dictionary<string, object?>
        {
            ["deliveryId"] = "delivery-bad",
            ["attachment"] = new Dictionary<string, object?>
            {
                ["fileName"] = "bad.bin", ["sizeBytes"] = actual.Length, ["sha256"] = digest,
                ["downloadUrl"] = "/api/v1/deliveries/delivery-bad/attachment?workstationId=ws-1",
                ["downloadToken"] = "file-capability-2",
            },
        });
        await receiver.ReceiveAsync(payload, Collector(sent), CancellationToken.None);

        Assert.False(File.Exists(Path.Combine(store.InboxDirectory, "delivery-bad", "bad.bin")));
        Assert.False(File.Exists(Path.Combine(store.InboxDirectory, "delivery-bad", "receipt.json")));
        Assert.False(Directory.Exists(store.ExportDirectory));
        var ack = sent.Last(x => x.Type == "delivery.ack").Payload;
        Assert.Equal("failed", ack.GetProperty("status").GetString());
        Assert.Contains("SHA-256", ack.GetProperty("error").GetString());
    }

    [Fact]
    public async Task CoreApiClient_RequiresTlsPin_AndRejectsForeignAttachmentHost()
    {
        Assert.Throws<ArgumentException>(() => new CoreApiClient("https://core.example/", ""));
        Assert.Throws<ArgumentException>(() => new CoreApiClient("http://core.example/", ""));
        using var api = new CoreApiClient("http://127.0.0.1:9/", "");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            api.DownloadAttachmentAsync("https://evil.example/file", "cap", 10, new MemoryStream(), null));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            api.DownloadAttachmentAsync("//evil.example/file", "cap", 10, new MemoryStream(), null));
    }

    [Fact]
    public async Task LanBeacon_AnswersUnicastDiscoveryQuery_WithoutCredential()
    {
        int port;
        using (var reservation = new UdpClient(AddressFamily.InterNetwork))
        {
            reservation.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            port = ((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
        }
        var identity = new AgentIdentity
        {
            DeviceId = "device-e2e", WorkstationId = "ws-e2e", RegistrationStatus = "pending",
        };
        await using var beacon = new LanBeacon(() => identity, "0.1.0", "Windows", _logger, port,
            TimeSpan.FromHours(1), () => []);
        using var stop = new CancellationTokenSource();
        beacon.Start(stop.Token);
        await Task.Delay(200);
        using var client = new UdpClient(AddressFamily.InterNetwork);
        client.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var request = JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = LanBeaconProtocol.DiscoveryType, requestId = "probe-1",
        });
        await client.SendAsync(request.AsMemory(), new IPEndPoint(IPAddress.Loopback, port), CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var response = await client.ReceiveAsync(timeout.Token);
        using var document = JsonDocument.Parse(response.Buffer);
        var root = document.RootElement;
        Assert.Equal(LanBeaconProtocol.BeaconType, root.GetProperty("type").GetString());
        Assert.Equal("probe-1", root.GetProperty("replyTo").GetString());
        Assert.Equal("device-e2e", root.GetProperty("deviceId").GetString());
        Assert.Equal("ws-e2e", root.GetProperty("workstationId").GetString());
        Assert.Equal("pending", root.GetProperty("status").GetString());
        Assert.DoesNotContain("credential", root.GetRawText(), StringComparison.OrdinalIgnoreCase);
        stop.Cancel();
    }
}
