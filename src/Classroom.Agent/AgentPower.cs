using System.Diagnostics;
using System.Text.Json;
using Classroom.Contracts;

namespace Classroom.Agent;

public sealed class AgentCommandException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public interface ISystemPower
{
    Task<int> RequestAsync(string action, string? comment, CancellationToken ct);
    Task<int> AbortAsync(CancellationToken ct);
}

public sealed class WindowsSystemPower : ISystemPower
{
    public Task<int> RequestAsync(string action, string? comment, CancellationToken ct) =>
        RunAsync(action switch
        {
            "shutdown" => ["/s", "/t", "0"],
            "reboot" => ["/r", "/t", "0"],
            _ => throw new AgentCommandException("UNSUPPORTED_COMMAND", $"Неизвестное действие питания: {action}"),
        }, comment, ct);

    public Task<int> AbortAsync(CancellationToken ct) => RunAsync(["/a"], null, ct);

    private static async Task<int> RunAsync(IEnumerable<string> arguments, string? comment, CancellationToken ct)
    {
        var start = new ProcessStartInfo
        {
            FileName = "shutdown.exe", UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        if (!string.IsNullOrWhiteSpace(comment))
        {
            start.ArgumentList.Add("/c");
            start.ArgumentList.Add(comment);
        }
        using var process = Process.Start(start)
            ?? throw new AgentCommandException("POWER_FAILED", "Не удалось запустить shutdown.exe");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AgentCommandException("POWER_TIMEOUT", "shutdown.exe не завершился за 15 секунд");
        }
        return process.ExitCode;
    }
}

public sealed class PowerCommandExecutor(ISystemPower power, Func<long> clock, string? osOverride = null)
{
    public bool IsSupported => osOverride is not null || OperatingSystem.IsWindows();

    public async Task<object> ExecuteAsync(string action, string? comment, CancellationToken ct = default)
    {
        action = action.ToLowerInvariant();
        if (action is not ("shutdown" or "reboot"))
            throw new AgentCommandException("UNSUPPORTED_COMMAND", $"Неизвестное действие питания: {action}");
        if (!IsSupported)
            throw new AgentCommandException("UNSUPPORTED_OS", "Управление питанием доступно только в Windows");
        if (comment is { Length: > 512 })
            throw new AgentCommandException("VALIDATION_ERROR", "comment не должен превышать 512 символов");
        if (comment is not null && comment.Any(char.IsControl))
            throw new AgentCommandException("VALIDATION_ERROR", "comment не должен содержать управляющие символы");
        var exitCode = await power.RequestAsync(action, comment, ct);
        if (exitCode != 0)
            throw new AgentCommandException("POWER_FAILED", $"shutdown.exe завершился с кодом {exitCode}");
        return new { action, exitCode, scheduled = true, at = clock() };
    }

    public static int ReadDelaySeconds(JsonElement parameters)
    {
        var delay = parameters.Int("delaySeconds") ?? 0;
        if (delay is < 0 or > 300)
            throw new AgentCommandException("VALIDATION_ERROR", "delaySeconds: от 0 до 300");
        return delay;
    }
}
