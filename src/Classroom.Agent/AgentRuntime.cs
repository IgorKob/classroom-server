namespace Classroom.Agent;

public sealed class AgentRuntime : IAsyncDisposable
{
    private readonly AgentStateStore _store;
    private AgentConfig _config;
    private readonly AgentLogger _logger;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<double> _jitter;
    private readonly Func<long> _clock;
    private volatile AgentIdentity _identity = new();
    private volatile bool _connected;
    private volatile string? _lastError;
    private string? _credential;
    private CoreApiClient? _api;

    public AgentRuntime(AgentStateStore store, AgentConfig config, AgentLogger logger,
        Func<TimeSpan, CancellationToken, Task>? delay = null, Func<double>? jitter = null, Func<long>? clock = null)
    {
        _store = store;
        _config = config;
        _logger = logger;
        _delay = delay ?? Task.Delay;
        _jitter = jitter ?? Random.Shared.NextDouble;
        _clock = clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public AgentIdentity Identity => _identity;

    public async Task RunAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_config.CoreUrl))
            throw new InvalidOperationException("В agent.json не указан coreUrl");
        _api = new CoreApiClient(_config.CoreUrl, _config.CertificatePinSha256);
        try
        {
            var identity = await _store.LoadOrCreateIdentityAsync(ct);
            var credential = await _store.LoadCredentialAsync(ct);
            if (credential is null || string.IsNullOrWhiteSpace(identity.WorkstationId))
            {
                EnrollmentResult? result = null;
                var enrollAttempt = 0;
                while (result is null)
                {
                    try
                    {
                        result = await _api.EnrollAsync(Environment.MachineName, AgentInfo.OsInfo, AgentInfo.Version,
                            AgentInfo.Modules, _config.RegistrationKey, ct);
                    }
                    catch (AgentCoreException ex) when (ex.StatusCode is >= 400 and < 500 and not 408 and not 429)
                    {
                        throw;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        _lastError = ex.Message;
                        _logger.Error("Enroll не выполнен; повтор после backoff", ex);
                        await WriteStatusAsync(false, _lastError, CancellationToken.None);
                        var wait = AgentBackoff.Delay(enrollAttempt, _jitter());
                        enrollAttempt = Math.Min(enrollAttempt + 1, AgentBackoff.BaseSeconds.Length - 1);
                        await _delay(wait, ct);
                    }
                }
                await _store.SaveCredentialAsync(result.Credential, ct);
                credential = result.Credential;
                identity = identity with
                {
                    WorkstationId = result.WorkstationId, RegistrationStatus = result.RegistrationStatus,
                };
                await _store.SaveIdentityAsync(identity, ct);
                if (!string.IsNullOrWhiteSpace(_config.RegistrationKey))
                {
                    _config = _config with { RegistrationKey = null };
                    await _store.SaveConfigAsync(_config, ct);
                }
                _logger.Info($"Enroll выполнен: {identity.WorkstationId}; статус {identity.RegistrationStatus}");
            }
            _identity = identity;
            _credential = credential;
            await WriteStatusAsync(false, null, ct);

            await using var beacon = new LanBeacon(() => _identity, AgentInfo.Version, AgentInfo.OsInfo, _logger);
            beacon.Start(ct);
            var journal = new CommandJournal(Path.Combine(_store.Root, "commands.json"));
            journal.Prune(_clock() - 30L * 86_400_000L);
            var power = new PowerCommandExecutor(new WindowsSystemPower(), _clock);
            var commands = new AgentCommandProcessor(journal, power, _logger, _clock, ct);
            var deliveries = new DeliveryReceiver(_store, _api, _logger, _clock);
            var client = new AgentClient(_config, _api, () => _identity, UpdateIdentityAsync, commands, deliveries,
                new TelemetrySampler(_clock), new InventoryCollector(), _logger, OnConnectionChangedAsync);

            var retryIndex = 0;
            while (!ct.IsCancellationRequested)
            {
                var reachedReady = false;
                try
                {
                    var session = await client.RunOnceAsync(_credential, ct);
                    reachedReady = session.Ready;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (AgentAccessRevokedException)
                {
                    _logger.Warn("Core отозвал доступ ПК; автоматические подключения остановлены");
                    var revoked = _identity with { RegistrationStatus = "revoked" };
                    _identity = revoked;
                    try { await _store.SaveIdentityAsync(revoked, CancellationToken.None); } catch { }
                    _lastError = "Доступ отозван администратором";
                    _connected = false;
                    await WriteStatusAsync(false, _lastError, CancellationToken.None);
                    return;
                }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                    _logger.Error("Соединение с Core завершилось ошибкой", ex);
                    _connected = false;
                    await WriteStatusAsync(false, _lastError, CancellationToken.None);
                }
                if (ct.IsCancellationRequested) break;
                if (reachedReady) retryIndex = 0;
                var wait = AgentBackoff.Delay(retryIndex, _jitter());
                retryIndex = Math.Min(retryIndex + 1, AgentBackoff.BaseSeconds.Length - 1);
                _logger.Info($"Переподключение через {wait.TotalSeconds:0.0} с");
                try { await _delay(wait, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            }
        }
        finally
        {
            _connected = false;
            await WriteStatusAsync(false, _lastError, CancellationToken.None);
            _api?.Dispose();
            _api = null;
        }
    }

    private async Task UpdateIdentityAsync(AgentIdentity identity, CancellationToken ct)
    {
        var previous = _identity;
        if (previous == identity) return;
        _identity = identity;
        await _store.SaveIdentityAsync(identity, ct);
        await WriteStatusAsync(_connected, _lastError, CancellationToken.None);
    }

    private async Task OnConnectionChangedAsync(bool connected, CancellationToken ct)
    {
        _connected = connected;
        if (connected)
        {
            _lastError = null;
            _logger.Info("Core: агент готов к работе");
        }
        else _logger.Warn("Core: соединение потеряно");
        await WriteStatusAsync(connected, _lastError, CancellationToken.None);
    }

    private async Task WriteStatusAsync(bool connected, string? lastError, CancellationToken ct)
    {
        try
        {
            var identity = _identity;
            if (string.IsNullOrWhiteSpace(identity.DeviceId)) return;
            var state = identity.RegistrationStatus == "revoked" ? "revoked"
                : connected ? "connected" : "disconnected";
            await AgentJson.WriteAtomicAsync(Path.Combine(_store.Root, "status.json"), new
            {
                state, connected = connected, workstationId = identity.WorkstationId,
                registrationStatus = identity.RegistrationStatus, hostname = Environment.MachineName,
                ipv4 = NetworkFacts.GetIpv4Addresses(), mac = NetworkFacts.GetMacAddresses(),
                agentVersion = AgentInfo.Version, lastError, updatedAt = _clock(),
            }, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            _logger.Warn($"Файл состояния не записан: {ex.GetType().Name}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _connected = false;
        await Task.CompletedTask;
    }
}
