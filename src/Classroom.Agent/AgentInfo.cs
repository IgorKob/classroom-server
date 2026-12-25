using System.Reflection;
using System.Runtime.InteropServices;

namespace Classroom.Agent;

public static class AgentInfo
{
    public static string Version
    {
        get
        {
            var assembly = Assembly.GetExecutingAssembly();
            return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                       ?.Split('+')[0] ?? "0.1.0";
        }
    }

    public static string OsInfo => RuntimeInformation.OSDescription.Trim();

    public static IReadOnlyList<AgentModuleInfo> Modules { get; } =
    [
        new("power", Version, ["shutdown", "reboot", "delay", "cancel"]),
        new("delivery", Version, ["message", "file", "progress", "inbox"]),
        new("inventory", Version, ["report", "schedule"]),
        new("diagnostic", Version, ["report"]),
        new("telemetry", Version, ["start", "stop", "sample", "history"]),
    ];
}

public static class AgentBackoff
{
    public static readonly int[] BaseSeconds = [1, 2, 5, 10, 30, 60];

    public static TimeSpan Delay(int attempt, double jitter01)
    {
        var index = Math.Clamp(attempt, 0, BaseSeconds.Length - 1);
        var factor = 0.8 + 0.4 * Math.Clamp(jitter01, 0, 1);
        return TimeSpan.FromSeconds(BaseSeconds[index] * factor);
    }
}
