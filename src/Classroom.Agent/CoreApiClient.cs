using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Classroom.Agent;

public sealed record AgentModuleInfo(string Module, string Version, string[] Capabilities);

public sealed record EnrollmentResult(string WorkstationId, string Credential, string RegistrationStatus, string? ClassroomId);

public sealed class AgentCoreException(string code, string message, int? statusCode = null) : Exception(message)
{
    public string Code { get; } = code;
    public int? StatusCode { get; } = statusCode;
}

public sealed class CoreApiClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly Uri _baseUri;

    public CoreApiClient(string coreUrl, string certificatePinSha256)
    {
        if (!Uri.TryCreate(coreUrl.TrimEnd('/') + "/", UriKind.Absolute, out var parsed) ||
            parsed.Scheme is not ("http" or "https"))
            throw new ArgumentException("coreUrl должен быть абсолютным http(s) URL", nameof(coreUrl));
        _baseUri = parsed;
        if (_baseUri.Scheme == "http" && !_baseUri.IsLoopback)
            throw new ArgumentException("HTTP разрешён только для loopback; для Core нужен HTTPS с pin", nameof(coreUrl));
        if (_baseUri.Scheme == "https" && !PinnedTls.IsWellFormed(certificatePinSha256))
            throw new ArgumentException("Для HTTPS обязателен SHA-256 pin сертификата Core", nameof(certificatePinSha256));
        var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
        if (_baseUri.Scheme == "https") handler.SslOptions.RemoteCertificateValidationCallback = PinnedTls.Callback(certificatePinSha256);
        _http = new HttpClient(handler) { BaseAddress = _baseUri, Timeout = TimeSpan.FromMinutes(5) };
    }

    public Uri BaseAddress => _baseUri;

    public async Task<EnrollmentResult> EnrollAsync(string name, string osInfo, string clientVersion,
        IReadOnlyList<AgentModuleInfo> modules, string? registrationKey, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["name"] = name, ["displayName"] = name, ["osInfo"] = osInfo,
            ["clientVersion"] = clientVersion,
            ["modules"] = modules.Select(m => new { module = m.Module, version = m.Version, capabilities = m.Capabilities }),
        };
        if (!string.IsNullOrWhiteSpace(registrationKey)) body["registrationKey"] = registrationKey.Trim();
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/v1/workstations/enroll")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        using var response = await _http.SendAsync(request, ct);
        using var document = await ReadJsonAsync(response, ct);
        if (!response.IsSuccessStatusCode) throw ApiError(response, document);
        var root = document.RootElement;
        var id = root.TryGetProperty("workstationId", out var idElement) ? idElement.GetString() : null;
        var credential = root.TryGetProperty("credential", out var credentialElement) ? credentialElement.GetString() : null;
        var status = root.TryGetProperty("registrationStatus", out var statusElement) ? statusElement.GetString() : null;
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(credential) || string.IsNullOrWhiteSpace(status))
            throw new AgentCoreException("PROTOCOL_ERROR", "Core вернул неполный ответ enroll");
        var classroomId = root.TryGetProperty("classroomId", out var room) && room.ValueKind == JsonValueKind.String
            ? room.GetString() : null;
        return new EnrollmentResult(id, credential, status, classroomId);
    }

    /// <summary>Returns false only when Core definitely rejected the credential; network failures throw.</summary>
    public async Task<bool> IsCredentialAcceptedAsync(string credential, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/v1/auth/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        using var response = await _http.SendAsync(request, ct);
        if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden) return false;
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Core auth/me: {(int)response.StatusCode}");
        return true;
    }

    public async Task DownloadAttachmentAsync(string relativeUrl, string fileToken, long expectedSize,
        Stream destination, Func<long, Task>? onProgress, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(relativeUrl) || relativeUrl.StartsWith("//", StringComparison.Ordinal))
            throw new InvalidDataException("Некорректный URL вложения");
        var uri = new Uri(_baseUri, relativeUrl);
        if (!string.Equals(uri.Scheme, _baseUri.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Authority, _baseUri.Authority, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Вложение должно находиться на Core");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("File", fileToken);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            using var document = await ReadJsonAsync(response, ct);
            throw ApiError(response, document);
        }
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[65536];
        long total = 0;
        while (true)
        {
            var read = await input.ReadAsync(buffer, ct);
            if (read == 0) break;
            total += read;
            if (expectedSize >= 0 && total > expectedSize) throw new InvalidDataException("Файл больше заявленного размера");
            await destination.WriteAsync(buffer.AsMemory(0, read), ct);
            if (onProgress is not null) await onProgress(total);
        }
        if (expectedSize >= 0 && total != expectedSize) throw new InvalidDataException("Файл меньше заявленного размера");
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        if (string.IsNullOrWhiteSpace(text)) return JsonDocument.Parse("{}");
        try { return JsonDocument.Parse(text); }
        catch (JsonException) { return JsonDocument.Parse("{}"); }
    }

    private static AgentCoreException ApiError(HttpResponseMessage response, JsonDocument document)
    {
        var code = "CORE_ERROR";
        var message = $"Core вернул ошибку {(int)response.StatusCode}";
        if (document.RootElement.ValueKind == JsonValueKind.Object &&
            document.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
        {
            if (error.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String) code = c.GetString() ?? code;
            if (error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String) message = m.GetString() ?? message;
        }
        return new AgentCoreException(code, message, (int)response.StatusCode);
    }

    public void Dispose() => _http.Dispose();
}
