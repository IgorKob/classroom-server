using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace Classroom.LoadTest;

internal sealed class HttpApi : IDisposable
{
    private static readonly JsonSerializerOptions RequestJson = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http;
    private readonly Action<string> _log;
    private readonly int _agentCount;
    private string? _bearer;
    private int _rateLimitRetries;
    private int _rateLimitNotice;

    public HttpApi(LoadOptions options, X509Certificate2? ca, Action<string> log)
    {
        _log = log;
        _agentCount = options.Count;
        var handler = new HttpClientHandler();
        if (options.Insecure)
            handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        else if (ca is not null)
            handler.ServerCertificateCustomValidationCallback = (_, cert, _, errors) => Tls.ValidateWithCa(ca, cert, errors);
        _http = new HttpClient(handler) { BaseAddress = new Uri(options.BaseUrl + "/"), Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Classroom.LoadTest/1.0");
    }

    public string? Bearer { get => _bearer; set => _bearer = value; }
    public int RateLimitRetries => Volatile.Read(ref _rateLimitRetries);

    /// <summary>JSON-запрос с автоповтором только на 429 (rate limiter не обработал запрос, повтор безопасен).</summary>
    public async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var attempt = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(method, path);
            if (_bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _bearer);
            if (body is not null)
                request.Content = new StringContent(JsonSerializer.Serialize(body, RequestJson), Encoding.UTF8, "application/json");

            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                attempt++;
                var delay = GetRetryAfter(response) ?? TimeSpan.FromSeconds(Math.Min(15, 1 << Math.Min(attempt - 1, 4)));
                var wait = delay + TimeSpan.FromMilliseconds(Random.Shared.Next(50, 350));
                if (wait < TimeSpan.FromMilliseconds(250)) wait = TimeSpan.FromMilliseconds(250);
                if (wait > TimeSpan.FromSeconds(75)) wait = TimeSpan.FromSeconds(75);
                Interlocked.Increment(ref _rateLimitRetries);
                if (Interlocked.Exchange(ref _rateLimitNotice, 1) == 0)
                    _log($"HTTP 429 на {method} {path}: сработал rate limit (20 запросов/мин на IP для login/refresh/enroll); жду Retry-After (или backoff 1→2→4→8→15 с) и повторяю. Регистрация {_agentCount} агентов может занять несколько минут.");
                await Task.Delay(wait, ct).ConfigureAwait(false);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                var snippet = text.Length > 500 ? text[..500] : text;
                throw new HttpRequestException($"{method} {path} -> {(int)response.StatusCode}: {snippet}");
            }
            if (string.IsNullOrWhiteSpace(text)) return default;
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.Clone();
        }
    }

    private static TimeSpan? GetRetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta) return delta;
        if (header?.Date is { } date) return date - DateTimeOffset.UtcNow;
        if (response.Headers.TryGetValues("Retry-After", out var values) && long.TryParse(values.FirstOrDefault(), out var seconds))
            return TimeSpan.FromSeconds(seconds);
        return null;
    }

    public void Dispose() => _http.Dispose();
}
