using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Classroom.LoadTest;

Console.OutputEncoding = Encoding.UTF8;

bool help;
LoadOptions? parsedOptions;
try
{
    (help, parsedOptions) = Cli.Parse(args);
}
catch (UsageException ex)
{
    Console.Error.WriteLine("Ошибка: " + ex.Message);
    Console.Error.WriteLine();
    Cli.PrintUsage();
    return 2;
}
if (help)
{
    Cli.PrintUsage();
    return 0;
}
if (parsedOptions is null) return 2;
var options = parsedOptions;

X509Certificate2? ca = null;
if (!options.Insecure && options.CaPath is not null)
{
    try { ca = X509CertificateLoader.LoadCertificateFromFile(options.CaPath); }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Не удалось загрузить CA из {options.CaPath}: {ex.Message}");
        return 2;
    }
}

var report = new LoadReport
{
    StartedAt = DateTimeOffset.Now.ToString("O"),
    Url = options.BaseUrl,
    User = options.User,
    RequestedAgents = options.Count,
};
var wall = Stopwatch.StartNew();
var exitCode = 1;
try
{
    var run = new LoadRun(options, report, ca);
    await run.ExecuteAsync();
    exitCode = report.Ok ? 0 : 1;
}
catch (Exception ex)
{
    report.AddException("fatal: " + ex.GetType().Name + ": " + ex.Message);
    report.Seal();
    exitCode = 1;
}
finally
{
    ca?.Dispose();
}

if (report.FinishedAt.Length == 0) report.FinishedAt = DateTimeOffset.Now.ToString("O");
if (report.DurationMs == 0) report.DurationMs = wall.ElapsedMilliseconds;
if (!ReportPrinter.Print(options, report)) exitCode = 1;
return exitCode;
