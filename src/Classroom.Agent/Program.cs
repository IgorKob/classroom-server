using System.ServiceProcess;
using System.Windows.Forms;

namespace Classroom.Agent;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        AgentStateStore? store = null;
        AgentLogger? logger = null;
        try
        {
            var configPath = ValueAfter(args, "--config");
            var dataRoot = Environment.GetEnvironmentVariable("CLASSROOM_AGENT_DATA");
            store = new AgentStateStore(dataRoot, configPath);
            logger = new AgentLogger(store.LogsDirectory);
            if (args.Contains("--service", StringComparer.OrdinalIgnoreCase))
            {
                ServiceBase.Run(new AgentService(configPath));
                return 0;
            }
            if (args.Contains("--tray", StringComparer.OrdinalIgnoreCase))
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayApplication(store, logger));
                return 0;
            }
            if (args.Contains("--version", StringComparer.OrdinalIgnoreCase))
            {
                logger.Info("Версия " + AgentInfo.Version);
                return 0;
            }

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, eventArgs) =>
            {
                eventArgs.Cancel = true;
                cts.Cancel();
            };
            var config = store.LoadConfigAsync(cts.Token).GetAwaiter().GetResult();
            using var runtimeCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            var runtime = new AgentRuntime(store, config, logger);
            try { runtime.RunAsync(runtimeCts.Token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
            return 0;
        }
        catch (Exception ex)
        {
            logger?.Error("ClassroomAgent завершился с ошибкой", ex);
            return 1;
        }
    }

    private static string? ValueAfter(string[] args, string option)
    {
        var index = Array.FindIndex(args, x => string.Equals(x, option, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}
