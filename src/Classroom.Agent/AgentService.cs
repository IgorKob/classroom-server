using System.ServiceProcess;

namespace Classroom.Agent;

public sealed class AgentService : ServiceBase
{
    private readonly string? _configPath;
    private CancellationTokenSource? _cts;
    private Task? _worker;

    public AgentService() : this(null) { }
    public AgentService(string? configPath)
    {
        _configPath = configPath;
        ServiceName = "ClassroomAgent";
        CanStop = true;
        AutoLog = true;
    }

    protected override void OnStart(string[] args)
    {
        _cts = new CancellationTokenSource();
        _worker = Task.Run(async () =>
        {
            var store = new AgentStateStore(null, _configPath);
            var logger = new AgentLogger(store.LogsDirectory);
            try
            {
                var config = await store.LoadConfigAsync(_cts.Token);
                var runtime = new AgentRuntime(store, config, logger);
                await runtime.RunAsync(_cts.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { logger.Error("Служба ClassroomAgent остановлена из-за ошибки", ex); }
        });
    }

    protected override void OnStop()
    {
        _cts?.Cancel();
        try { _worker?.Wait(TimeSpan.FromSeconds(15)); } catch { }
    }
}
