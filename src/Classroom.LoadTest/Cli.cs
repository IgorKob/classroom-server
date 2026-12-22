using System.Globalization;

namespace Classroom.LoadTest;

internal sealed class LoadOptions
{
    public string BaseUrl { get; init; } = "http://127.0.0.1:7443";
    public string User { get; init; } = "admin";
    public string LoginValue { get; init; } = "";
    public int Count { get; init; } = 100;
    public string? RoomName { get; init; }
    public bool Insecure { get; init; }
    public string? CaPath { get; init; }
    public int EnrollConcurrency { get; init; } = 20;
    public int ConnectConcurrency { get; init; } = 20;
    public int HoldSeconds { get; init; } = 11;
    public int WaitSeconds { get; init; } = 90;
    public int CommandTtlSeconds { get; init; } = 60;
    public string? ReportPath { get; init; }
}

internal sealed class UsageException(string message) : Exception(message);

internal static class Cli
{
    private static readonly HashSet<string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        "url", "user", "password", "count", "room-name", "insecure", "ca",
        "enroll-concurrency", "connect-concurrency", "hold-seconds", "wait-seconds",
        "command-ttl-seconds", "report", "help",
    };

    public static (bool Help, LoadOptions? Options) Parse(string[] args)
    {
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "-h" or "--help") return (true, null);
            if (!arg.StartsWith("--", StringComparison.Ordinal))
                throw new UsageException($"Неожиданный аргумент: {arg}");

            var body = arg[2..];
            string key;
            string? inline = null;
            var eq = body.IndexOf('=');
            if (eq >= 0) { key = body[..eq]; inline = body[(eq + 1)..]; }
            else key = body;
            if (key.Length == 0) throw new UsageException("Пустой параметр");
            if (!Known.Contains(key)) throw new UsageException($"Неизвестный параметр --{key}");

            if (key.Equals("insecure", StringComparison.OrdinalIgnoreCase) || key.Equals("help", StringComparison.OrdinalIgnoreCase))
            {
                if (inline is not null) throw new UsageException($"Флаг --{key} не принимает значения");
                map[key] = null;
                continue;
            }

            string value;
            if (inline is not null) value = inline;
            else
            {
                if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    throw new UsageException($"Параметр --{key} требует значения");
                value = args[++i];
            }
            map[key] = value;
        }

        if (map.ContainsKey("help")) return (true, null);

        var rawUrl = map.GetValueOrDefault("url") ?? "http://127.0.0.1:7443";
        var baseUrl = rawUrl.TrimEnd('/');
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new UsageException("--url должен быть абсолютным URL с http:// или https://");
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new UsageException("--url не должен содержать query или fragment");

        var user = map.GetValueOrDefault("user") ?? "admin";
        if (string.IsNullOrWhiteSpace(user)) throw new UsageException("--user не должен быть пустым");

        var loginValue = map.GetValueOrDefault("password") ?? Environment.GetEnvironmentVariable("CLASSROOM_TEST_PASSWORD") ?? "";
        if (string.IsNullOrEmpty(loginValue))
            throw new UsageException("Нужен --password или переменная окружения CLASSROOM_TEST_PASSWORD");

        var count = Int(map, "count", 100, 1, 500);
        var enrollConc = Int(map, "enroll-concurrency", 20, 1, 100);
        var connectConc = Int(map, "connect-concurrency", 20, 1, 100);
        var hold = Int(map, "hold-seconds", 11, 0, 600);
        var wait = Int(map, "wait-seconds", 90, 5, 900);
        var ttl = Int(map, "command-ttl-seconds", 60, 10, 3600);

        var roomName = map.GetValueOrDefault("room-name")?.Trim();
        if (roomName is { Length: 0 }) roomName = null;
        if (roomName is { Length: > 128 }) throw new UsageException("--room-name: не длиннее 128 символов");

        var insecure = map.ContainsKey("insecure");
        var caPath = map.GetValueOrDefault("ca");
        if (caPath is not null)
        {
            if (string.IsNullOrWhiteSpace(caPath)) throw new UsageException("--ca требует путь к PEM-файлу");
            if (!File.Exists(caPath)) throw new UsageException($"Файл CA не найден: {caPath}");
            caPath = Path.GetFullPath(caPath);
        }

        var reportPath = map.GetValueOrDefault("report");
        if (reportPath is { Length: 0 }) throw new UsageException("--report требует путь к файлу");

        return (false, new LoadOptions
        {
            BaseUrl = baseUrl,
            User = user,
            LoginValue = loginValue,
            Count = count,
            RoomName = roomName,
            Insecure = insecure,
            CaPath = caPath,
            EnrollConcurrency = Math.Min(enrollConc, count),
            ConnectConcurrency = Math.Min(connectConc, count),
            HoldSeconds = hold,
            WaitSeconds = wait,
            CommandTtlSeconds = ttl,
            ReportPath = reportPath,
        });
    }

    private static int Int(Dictionary<string, string?> map, string key, int fallback, int min, int max)
    {
        if (!map.TryGetValue(key, out var raw)) return fallback;
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < min || value > max)
            throw new UsageException($"--{key}: целое число от {min} до {max}, получено '{raw}'");
        return value;
    }

    public static void PrintUsage()
    {
        Console.WriteLine("""
            Classroom.LoadTest — нагрузочный клиент: N агентов ПК по WSS, одна команда test.ping.

            Использование:
              dotnet run --project src/Classroom.LoadTest -- --url https://host:7443 --user admin --password '<пароль>' [--count 100] [--ca path | --insecure]

            Параметры:
              --url URL                 Базовый URL сервера (http:// или https://), по умолчанию http://127.0.0.1:7443
              --user NAME               Администратор, по умолчанию admin
              --password VALUE          Пароль; также читается из CLASSROOM_TEST_PASSWORD
              --count N                 Число агентов ПК, по умолчанию 100 (1..500)
              --room-name NAME          Название создаваемой аудитории (по умолчанию «Нагрузка <suffix>»)
              --insecure                Не проверять TLS-сертификат сервера
              --ca PATH                 Проверять TLS-цепочку от указанного CA (PEM)
              --enroll-concurrency N    Параллельных enroll-запросов, по умолчанию 20
              --connect-concurrency N   Параллельных WS-подключений, по умолчанию 20
              --hold-seconds S          Сколько держать сокеты до отправки команды, по умолчанию 11 (0 — не держать)
              --wait-seconds S          Ожидание завершения команды, по умолчанию 90
              --command-ttl-seconds S   TTL immediate-команды, по умолчанию 60
              --report PATH             Записать JSON-отчёт в файл
              -h, --help                Показать справку

            Сценарий: login → аудитория → registration key (maxUses=count, ttl=3600) →
            count × enroll (modules test/1.0) → count × WSS (Authorization: Bearer credential) →
            hello → client.hello → ready → heartbeat каждые ~10 с → одна immediate-команда
            test.ping на все workstationIds → ack/progress/result → ожидание batch → метрики →
            закрытие всех сокетов NormalClosure.

            HTTP 429 (login/refresh/enroll: 20 запросов/мин на IP) обрабатывается автоматически:
            клиент ждёт Retry-After, а без заголовка — backoff 1→2→4→8→15 с, и повторяет запрос;
            100 enroll с одного IP занимают ~4–5 минут (прогресс печатается раз в 10 с).

            Коды выхода: 0 — PASS, 1 — FAIL (есть исключения или не все метрики сошлись), 2 — ошибка CLI.
            """);
    }
}
