using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Classroom.LoadTest;

internal sealed class LoadRun
{
    private readonly LoadOptions _options;
    private readonly LoadReport _report;
    private readonly X509Certificate2? _ca;
    private readonly HttpApi _api;
    private readonly LoadAgent?[] _agents;
    private readonly SemaphoreSlim _enrollSem;
    private readonly SemaphoreSlim _connectSem;
    private readonly Uri _wsUri;
    private readonly Stopwatch _watch = new();
    private DateTime _enrollDeadline = DateTime.MaxValue;
    private int _enrolled;
    private int _connected;
    private int _ready;
    private int _closed;

    public LoadRun(LoadOptions options, LoadReport report, X509Certificate2? ca)
    {
        _options = options;
        _report = report;
        _ca = ca;
        _api = new HttpApi(options, ca, Log);
        _agents = new LoadAgent?[options.Count];
        _enrollSem = new SemaphoreSlim(options.EnrollConcurrency, options.EnrollConcurrency);
        _connectSem = new SemaphoreSlim(options.ConnectConcurrency, options.ConnectConcurrency);
        _wsUri = BuildWsUri(options.BaseUrl);
    }

    private static Uri BuildWsUri(string baseUrl) =>
        new((baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? "wss://" + baseUrl[8..]
            : "ws://" + baseUrl[7..]) + "/ws");

    public async Task ExecuteAsync()
    {
        _watch.Start();
        _report.StartedAt = DateTimeOffset.Now.ToString("O");
        using var cancel = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            Console.Error.WriteLine("Ctrl+C: прерываю сценарий и закрываю соединения...");
            cancel.Cancel();
        };
        Console.CancelKeyPress += onCancel;
        var ticker = ProgressLoopAsync(cancel.Token);
        try
        {
            await RunScenarioAsync(cancel.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _report.AddException("cancelled: выполнение прервано (Ctrl+C)");
        }
        catch (Exception ex)
        {
            _report.AddException("scenario: " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            cancel.Cancel();
            try { await ticker.ConfigureAwait(false); } catch { }
            await CloseAllAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            Aggregate();
            _api.Dispose();
            _watch.Stop();
            _report.DurationMs = _watch.ElapsedMilliseconds;
            _report.FinishedAt = DateTimeOffset.Now.ToString("O");
            Evaluate();
            Console.CancelKeyPress -= onCancel;
        }
    }

    private async Task RunScenarioAsync(CancellationToken ct)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];

        // 1. login администратора
        var loginInput = _options.LoginValue;
        var login = await _api.SendAsync(HttpMethod.Post, "api/v1/auth/login",
            new { username = _options.User, password = loginInput }, ct).ConfigureAwait(false);
        _api.Bearer = login.GetProperty("token").GetString() ?? throw new InvalidOperationException("login: в ответе нет token");
        Log($"login ok: {login.GetProperty("user").GetProperty("username").GetString()}");

        // 2. аудитория
        var roomName = string.IsNullOrWhiteSpace(_options.RoomName) ? $"Нагрузка {suffix}" : _options.RoomName!;
        var room = await _api.SendAsync(HttpMethod.Post, "api/v1/classrooms",
            new { name = roomName, number = "LT-" + suffix, layout = new { objects = Array.Empty<object>() } }, ct).ConfigureAwait(false);
        _report.ClassroomId = room.GetProperty("id").GetString();
        Log($"classroom: \"{roomName}\" ({_report.ClassroomId})");

        // 3. registration key: maxUses=count, ttl=3600
        var keyResponse = await _api.SendAsync(HttpMethod.Post, "api/v1/registration-keys",
            new { classroomId = _report.ClassroomId, ttlSeconds = 3600, maxUses = _options.Count }, ct).ConfigureAwait(false);
        _report.RegistrationKeyId = keyResponse.GetProperty("id").GetString();
        var enrollCode = keyResponse.GetProperty("key").GetString() ?? throw new InvalidOperationException("registration key: в ответе нет key");
        Log($"registration key: {_report.RegistrationKeyId} (maxUses={_options.Count}, ttl=3600s)");

        // 4–5. enroll и WSS-подключение: ограниченный параллелизм; 429/Retry-After обрабатывает HttpApi.
        _enrollDeadline = DateTime.UtcNow.AddSeconds(EnrollBudgetSeconds(_options.Count));
        Log($"enroll {_options.Count} agents (concurrency {_options.EnrollConcurrency}) + open WSS (concurrency {_options.ConnectConcurrency})...");
        var agentTasks = new Task[_options.Count];
        for (var i = 0; i < agentTasks.Length; i++) agentTasks[i] = RunAgentAsync(i, enrollCode, suffix, ct);
        await Task.WhenAll(agentTasks).ConfigureAwait(false);

        var readyCount = Volatile.Read(ref _ready);
        Log($"enrolled={Volatile.Read(ref _enrolled)}/{_options.Count} connected={Volatile.Read(ref _connected)}/{_options.Count} ready={readyCount}/{_options.Count}");
        if (readyCount == 0)
            throw new InvalidOperationException("ни один агент не прошёл hello → client.hello → ready; команда не отправлялась");

        // 6. держим сокеты; по умолчанию пауза гарантирует хотя бы один heartbeat (интервал из hello).
        if (_options.HoldSeconds > 0)
        {
            var live = _agents.OfType<LoadAgent>().Where(a => a.IsReady && a.Failure is null).ToList();
            if (live.Count == 0) throw new InvalidOperationException("все агенты потеряли соединение до отправки команды");
            var maxHeartbeatMs = live.Max(a => a.HeartbeatIntervalMs);
            var holdMs = Math.Max(_options.HoldSeconds * 1000L, maxHeartbeatMs + 500);
            Log($"hold {holdMs / 1000.0:0.#}s: sockets stay open, heartbeat every {maxHeartbeatMs / 1000.0:0.#}s");
            await Task.Delay(TimeSpan.FromMilliseconds(holdMs), ct).ConfigureAwait(false);
        }

        // 7. одна immediate-команда test.ping на ВСЕ workstationIds зарегистрированных агентов.
        var workstationIds = _agents.OfType<LoadAgent>().Select(a => a.WorkstationId).ToArray();
        if (workstationIds.Length == 0) throw new InvalidOperationException("нет зарегистрированных агентов для команды");
        var created = await _api.SendAsync(HttpMethod.Post, "api/v1/commands", new
        {
            mode = "immediate",
            module = "test",
            action = "ping",
            parameters = new { message = "loadtest", tag = suffix, agents = _options.Count },
            targets = new { workstationIds },
            ttlSeconds = _options.CommandTtlSeconds,
            idempotencyKey = "load-" + suffix,
        }, ct).ConfigureAwait(false);
        _report.BatchId = created.GetProperty("id").GetString();
        var createdCommands = created.TryGetProperty("commands", out var cc) && cc.ValueKind == JsonValueKind.Array ? cc.GetArrayLength() : 0;
        _report.Targeted = createdCommands;
        Log($"command created: batch={_report.BatchId} mode=immediate module=test action=ping targeted={createdCommands} (workstationIds={workstationIds.Length})");

        // 8. ждём терминальный статус batch (succeeded/failed/partial/…), но не дольше --wait-seconds.
        JsonElement batch = default;
        var status = "";
        var deadline = DateTime.UtcNow.AddSeconds(_options.WaitSeconds);
        while (true)
        {
            batch = await _api.SendAsync(HttpMethod.Get, "api/v1/batches/" + _report.BatchId, null, ct).ConfigureAwait(false);
            status = batch.TryGetProperty("status", out var st) ? st.GetString() ?? "" : "";
            if (IsTerminal(status)) break;
            if (DateTime.UtcNow >= deadline)
            {
                _report.AddException($"batch timeout: status={status} after {_options.WaitSeconds}s");
                break;
            }
            await Task.Delay(200, ct).ConfigureAwait(false);
        }

        // 9. при терминальном batch результаты уже отправлены; на всякий случай даём receive-loop'ам дописать метрики.
        var localDeadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < localDeadline)
        {
            var list = _agents.OfType<LoadAgent>().ToList();
            if (list.Sum(a => a.ResultsSent) >= list.Sum(a => a.DispatchesReceived)) break;
            await Task.Delay(25, ct).ConfigureAwait(false);
        }

        // 10. разбивка по командам из batch + серверная задержка issuedAt → completedAt.
        var commands = batch.ValueKind == JsonValueKind.Object && batch.TryGetProperty("commands", out var arr) && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().ToList()
            : [];
        int succeeded = 0, failed = 0, pending = 0;
        var serverLatencies = new List<double>();
        foreach (var command in commands)
        {
            var commandStatus = command.TryGetProperty("status", out var s) ? s.GetString() ?? "" : "";
            if (commandStatus == "succeeded") succeeded++;
            else if (IsTerminal(commandStatus)) failed++;
            else pending++;
            if (commandStatus == "succeeded" && TryTimestamp(command, "issuedAt", out var issued) &&
                TryTimestamp(command, "completedAt", out var completed) && completed >= issued)
                serverLatencies.Add(completed - issued);
        }
        _report.Server = new ServerResult
        {
            BatchStatus = status,
            Targeted = commands.Count,
            Succeeded = succeeded,
            Failed = failed,
            Pending = pending,
        };
        _report.ServerIssuedToCompletedMs = LatencyStats.From(serverLatencies);
        Log($"batch: status={status} commands={commands.Count} succeeded={succeeded} failed={failed} pending={pending}");
    }

    private async Task RunAgentAsync(int index, string enrollCode, string suffix, CancellationToken ct)
    {
        var stage = "enroll";
        LoadAgent? agent = null;
        try
        {
            // enroll (модуль test/1.0 указан и при регистрации, и в client.hello)
            await _enrollSem.WaitAsync(ct).ConfigureAwait(false);
            string workstationId;
            string credential;
            try
            {
                using var enrollCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var remaining = _enrollDeadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) throw new TimeoutException("enrollment deadline exceeded");
                enrollCts.CancelAfter(remaining);
                var enrollment = await _api.SendAsync(HttpMethod.Post, "api/v1/workstations/enroll", new
                {
                    registrationKey = enrollCode,
                    name = $"load-{suffix}-{index:D3}",
                    displayName = $"Load agent {index:D3}",
                    clientVersion = "1.0.0",
                    osInfo = Environment.OSVersion.VersionString,
                    modules = new[] { new { module = "test", version = "1.0", capabilities = new[] { "command.cancel" } } },
                }, enrollCts.Token).ConfigureAwait(false);
                workstationId = enrollment.GetProperty("workstationId").GetString() ?? throw new InvalidOperationException("enroll: в ответе нет workstationId");
                credential = enrollment.GetProperty("credential").GetString() ?? throw new InvalidOperationException("enroll: в ответе нет credential");
                if (enrollment.TryGetProperty("registrationStatus", out var rs) && rs.GetString() != "active")
                    throw new InvalidOperationException("enroll: registrationStatus=" + rs.GetString());
            }
            finally { _enrollSem.Release(); }

            agent = new LoadAgent(index, workstationId, credential, _wsUri, _options.Insecure, _ca);
            _agents[index] = agent;
            Interlocked.Increment(ref _enrolled);

            // WSS + handshake hello → client.hello → ready
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(30));
            await _connectSem.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                stage = "connect";
                await agent.ConnectAsync(connectCts.Token).ConfigureAwait(false);
                Interlocked.Increment(ref _connected);
                stage = "ready";
                await agent.WaitReadyAsync(connectCts.Token).ConfigureAwait(false);
                Interlocked.Increment(ref _ready);
            }
            finally { _connectSem.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            _report.AddException($"agent #{index:D3}: {stage} timeout: {ex.Message}");
        }
        catch (Exception ex)
        {
            // Если агент уже успел записать причину (error-кадр, обрыв receive-loop), используем её.
            var detail = agent?.Failure ?? $"{ex.GetType().Name}: {ex.Message}";
            _report.AddException($"agent #{index:D3}: {detail}");
        }
    }

    private async Task CloseAllAsync(TimeSpan timeout)
    {
        var list = _agents.OfType<LoadAgent>().ToList();
        if (list.Count == 0) return;
        var tasks = list.Select(async agent =>
        {
            try
            {
                if (await agent.CloseGracefullyAsync(timeout).ConfigureAwait(false))
                    Interlocked.Increment(ref _closed);
            }
            catch (Exception ex)
            {
                _report.AddException($"agent #{agent.Index:D3}: close: {ex.GetType().Name}: {ex.Message}");
            }
            finally { agent.Dispose(); }
        }).ToArray();
        await Task.WhenAll(tasks).ConfigureAwait(false);
        Log($"closed gracefully: {Volatile.Read(ref _closed)}/{list.Count}");
    }

    private void Aggregate()
    {
        var list = _agents.OfType<LoadAgent>().ToList();
        _report.Enrolled = Volatile.Read(ref _enrolled);
        _report.Connected = Volatile.Read(ref _connected);
        _report.Ready = Volatile.Read(ref _ready);
        _report.ClosedGracefully = Volatile.Read(ref _closed);
        _report.HeartbeatsSent = list.Sum(a => a.HeartbeatsSent);
        _report.Dispatched = list.Sum(a => a.DispatchesReceived);
        _report.Sent = list.Sum(a => a.ResultsSent);
        _report.Success = list.Sum(a => a.ResultsSucceeded);
        _report.Failed = Math.Max(0, _options.Count - _report.Success);
        _report.RateLimitRetries = _api.RateLimitRetries;
        _report.DispatchToSuccessMs = LatencyStats.From(
            list.Where(a => a.ResultsSucceeded > 0).Select(a => a.DispatchToSuccessMs));
        foreach (var agent in list)
            if (agent.Failure is { } failure) _report.AddException($"agent #{agent.Index:D3}: {failure}");
        _report.Seal();
    }

    private void Evaluate()
    {
        var n = _options.Count;
        _report.Ok =
            _report.Enrolled == n && _report.Connected == n && _report.Ready == n &&
            _report.Targeted == n && _report.Dispatched == n && _report.Sent == n && _report.Success == n &&
            _report.Failed == 0 &&
            _report.Server.BatchStatus == "succeeded" && _report.Server.Succeeded == n &&
            _report.Server.Failed == 0 && _report.Server.Pending == 0 &&
            _report.ClosedGracefully == n &&
            (_options.HoldSeconds == 0 || _report.HeartbeatsSent >= n) &&
            _report.Exceptions.Length == 0;
    }

    private async Task ProgressLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var list = _agents.OfType<LoadAgent>().ToList();
                Log($"progress: enrolled={Volatile.Read(ref _enrolled)}/{_options.Count} connected={Volatile.Read(ref _connected)}/{_options.Count} ready={Volatile.Read(ref _ready)}/{_options.Count} heartbeats={list.Sum(a => a.HeartbeatsSent)} dispatches={list.Sum(a => a.DispatchesReceived)} results={list.Sum(a => a.ResultsSent)} 429retries={_api.RateLimitRetries} exceptions={_report.ExceptionCount}");
            }
        }
        catch (OperationCanceledException) { }
    }

    private void Log(string message) => Console.WriteLine($"[{_watch.Elapsed.TotalSeconds,6:0.0}s] {message}");

    // 100 enroll с одного IP при лимите 20/мин занимают ~5 окон (≈4–5 мин); запас на задержки и повторные 429.
    private static int EnrollBudgetSeconds(int count) => Math.Max(180, (int)Math.Ceiling(count / 20.0) * 70 + 120);

    private static bool IsTerminal(string status) =>
        status is "succeeded" or "failed" or "cancelled" or "expired" or "timed_out" or "partial";

    private static bool TryTimestamp(JsonElement element, string name, out double milliseconds)
    {
        milliseconds = 0;
        return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out milliseconds);
    }
}
