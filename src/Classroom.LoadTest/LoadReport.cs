using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Classroom.LoadTest;

/// <summary>Итоговый отчёт прогона. Сериализуется в camelCase (JsonSerializerDefaults.Web).</summary>
internal sealed class LoadReport
{
    private readonly ConcurrentDictionary<string, byte> _exceptionSet = new(StringComparer.Ordinal);

    public bool Ok { get; set; }
    public string StartedAt { get; set; } = "";
    public string FinishedAt { get; set; } = "";
    public long DurationMs { get; set; }
    public string Url { get; set; } = "";
    public string User { get; set; } = "";
    public int RequestedAgents { get; set; }
    public string? ClassroomId { get; set; }
    public string? RegistrationKeyId { get; set; }
    public string? BatchId { get; set; }

    // Агенты и их WS-сессии.
    public int Enrolled { get; set; }
    public int Connected { get; set; }
    public int Ready { get; set; }
    public int HeartbeatsSent { get; set; }
    public int ClosedGracefully { get; set; }

    // Команда: targeted — сколько команд создал сервер, dispatched — сколько агентов получили
    // command.dispatch, sent — сколько command.result отправлено, success — из них succeeded,
    // failed — сколько из RequestedAgents команд не завершилось успехом (включая потерянные).
    public int Targeted { get; set; }
    public int Dispatched { get; set; }
    public int Sent { get; set; }
    public int Success { get; set; }
    public int Failed { get; set; }

    public LatencyStats DispatchToSuccessMs { get; set; } = new();
    public LatencyStats ServerIssuedToCompletedMs { get; set; } = new();
    public ServerResult Server { get; set; } = new();
    public int RateLimitRetries { get; set; }
    public string[] Exceptions { get; set; } = [];

    [JsonIgnore] public int ExceptionCount => _exceptionSet.Count;

    public void AddException(string message) => _exceptionSet.TryAdd(message, 0);

    public void Seal() => Exceptions = _exceptionSet.Keys.OrderBy(x => x, StringComparer.Ordinal).ToArray();
}

/// <summary>p50/p95 — ближайший ранг (nearest-rank) по отсортированным samples; значения в миллисекундах.</summary>
internal sealed class LatencyStats
{
    public int Samples { get; set; }
    public double? P50 { get; set; }
    public double? P95 { get; set; }
    public double? Min { get; set; }
    public double? Max { get; set; }

    public static LatencyStats From(IEnumerable<double> values)
    {
        var sorted = values.Where(v => !double.IsNaN(v) && !double.IsInfinity(v)).OrderBy(v => v).ToArray();
        if (sorted.Length == 0) return new LatencyStats();
        return new LatencyStats
        {
            Samples = sorted.Length,
            P50 = Round(Percentile(sorted, 0.50)),
            P95 = Round(Percentile(sorted, 0.95)),
            Min = Round(sorted[0]),
            Max = Round(sorted[^1]),
        };
    }

    private static double Percentile(double[] sorted, double quantile)
    {
        var rank = (int)Math.Ceiling(quantile * sorted.Length);
        return sorted[Math.Clamp(rank - 1, 0, sorted.Length - 1)];
    }

    private static double Round(double value) => Math.Round(value, 2);
}

internal sealed class ServerResult
{
    public string? BatchStatus { get; set; }
    public int Targeted { get; set; }
    public int Succeeded { get; set; }
    public int Failed { get; set; }
    public int Pending { get; set; }
}

internal static class ReportPrinter
{
    private static readonly JsonSerializerOptions Pretty = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
    private static readonly JsonSerializerOptions Compact = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Печатает сводку и RESULT_JSON. Возвращает false, если не удалось записать --report.</summary>
    public static bool Print(LoadOptions options, LoadReport report)
    {
        var n = report.RequestedAgents;
        Console.WriteLine();
        Console.WriteLine("=== Classroom.LoadTest ===");
        Console.WriteLine($"startedAt: {report.StartedAt}  finishedAt: {report.FinishedAt}  durationMs: {report.DurationMs}");
        Console.WriteLine($"url: {report.Url}  user: {report.User}  agents: {n}");
        Console.WriteLine($"classroomId: {report.ClassroomId ?? "-"}  registrationKeyId: {report.RegistrationKeyId ?? "-"}  batchId: {report.BatchId ?? "-"}");
        Console.WriteLine($"connected: {report.Connected}/{n}  ready: {report.Ready}/{n}  enrolled: {report.Enrolled}/{n}");
        Console.WriteLine($"targeted: {report.Targeted}  dispatched: {report.Dispatched}  sent: {report.Sent}  success: {report.Success}  failed: {report.Failed}");
        Console.WriteLine($"dispatchToSuccessMs: p50={Fmt(report.DispatchToSuccessMs.P50)} p95={Fmt(report.DispatchToSuccessMs.P95)} min={Fmt(report.DispatchToSuccessMs.Min)} max={Fmt(report.DispatchToSuccessMs.Max)} samples={report.DispatchToSuccessMs.Samples}");
        Console.WriteLine($"server: batch={report.Server.BatchStatus ?? "-"} targeted={report.Server.Targeted} succeeded={report.Server.Succeeded} failed={report.Server.Failed} pending={report.Server.Pending}");
        Console.WriteLine($"serverIssuedToCompletedMs: p50={Fmt(report.ServerIssuedToCompletedMs.P50)} p95={Fmt(report.ServerIssuedToCompletedMs.P95)} samples={report.ServerIssuedToCompletedMs.Samples}");
        Console.WriteLine($"heartbeatsSent: {report.HeartbeatsSent}  closedGracefully: {report.ClosedGracefully}/{report.Connected}  rateLimitRetries: {report.RateLimitRetries}");
        Console.WriteLine($"exceptions: {report.Exceptions.Length}");
        foreach (var item in report.Exceptions) Console.WriteLine("  - " + item);
        Console.WriteLine("RESULT: " + (report.Ok ? "PASS" : "FAIL"));
        Console.WriteLine("RESULT_JSON: " + JsonSerializer.Serialize(report, Compact));

        if (options.ReportPath is null) return true;
        try
        {
            var full = Path.GetFullPath(options.ReportPath);
            File.WriteAllText(full, JsonSerializer.Serialize(report, Pretty) + Environment.NewLine);
            Console.WriteLine("report: " + full);
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Не удалось записать --report '{options.ReportPath}': {ex.Message}");
            return false;
        }
    }

    private static string Fmt(double? value) =>
        value is null ? "n/a" : value.Value.ToString("0.##", CultureInfo.InvariantCulture);
}
