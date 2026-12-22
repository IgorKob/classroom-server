using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Classroom.Contracts;

public static class Protocol
{
    public const string Version = "1.0";
    public const int DefaultHeartbeatMs = 10_000;
    public const int DefaultHeartbeatTimeoutMs = 30_000;
    public const long DefaultFrameLimit = 1_048_576;
}

public sealed record Envelope
{
    private static readonly JsonSerializerOptions WireOptions = new(JsonSerializerDefaults.Web);

    [JsonPropertyName("v")] public string V { get; init; } = Protocol.Version;
    [JsonPropertyName("type")] public string Type { get; init; } = "";
    [JsonPropertyName("id")] public string Id { get; init; } = NewId();
    [JsonPropertyName("at")] public string At { get; init; } = Now();
    [JsonPropertyName("payload")] public JsonElement Payload { get; init; }
    [JsonPropertyName("replyTo")] public string? ReplyTo { get; init; }
    [JsonPropertyName("correlationId")] public string? CorrelationId { get; init; }
    [JsonPropertyName("idempotencyKey")] public string? IdempotencyKey { get; init; }

    public static string NewId() => Guid.CreateVersion7().ToString();
    public static string Now() => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

    public static Envelope Create(string type, object? payload = null, string? replyTo = null,
        string? correlationId = null, string? idempotencyKey = null) => new()
    {
        Type = type,
        Payload = JsonSerializer.SerializeToElement(payload ?? new { }, WireOptions),
        ReplyTo = replyTo,
        CorrelationId = correlationId,
        IdempotencyKey = idempotencyKey,
    };
}

public sealed class ProtocolException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed record Actor(string Kind, string Id, string? Role = null, string? Username = null, string? DisplayName = null)
{
    public bool IsUser => Kind == "user";
    public bool IsAdmin => Role == "admin";
    public bool IsTeacher => Role == "teacher";
    public bool IsWorkstation => Kind == "workstation";
}

public static class JsonRead
{
    public static bool TryProp(this JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value)) return true;
        value = default;
        return false;
    }

    public static string? Text(this JsonElement element, string name, string? fallback = null)
    {
        if (!element.TryProp(name, out var v) || v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return fallback;
        return v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString();
    }

    public static string RequiredText(this JsonElement element, string name)
    {
        var value = element.Text(name);
        if (string.IsNullOrWhiteSpace(value)) throw new ProtocolException("VALIDATION_ERROR", $"Поле '{name}' обязательно");
        return value;
    }

    public static long? Long(this JsonElement element, string name)
    {
        if (!element.TryProp(name, out var v) || v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)) return n;
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out n)) return n;
        throw new ProtocolException("VALIDATION_ERROR", $"Поле '{name}' должно быть целым числом");
    }

    public static long LongOr(this JsonElement element, string name, long fallback) => element.Long(name) ?? fallback;

    public static int? Int(this JsonElement element, string name)
    {
        var value = element.Long(name);
        if (value is null) return null;
        if (value < int.MinValue || value > int.MaxValue)
            throw new ProtocolException("VALIDATION_ERROR", $"Поле '{name}' вне диапазона");
        return (int)value;
    }

    public static bool BoolOr(this JsonElement element, string name, bool fallback)
    {
        if (!element.TryProp(name, out var v) || v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return fallback;
        return v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.String && bool.TryParse(v.GetString(), out var b) && b);
    }

    public static IEnumerable<string> Texts(this JsonElement element, string name)
    {
        if (!element.TryProp(name, out var arr) || arr.ValueKind != JsonValueKind.Array) yield break;
        foreach (var item in arr.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                yield return item.GetString()!;
    }

    public static JsonElement ObjectOrEmpty(this JsonElement element, string name)
    {
        if (!element.TryProp(name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return JsonSerializer.SerializeToElement(new { });
        return value;
    }

    public static string Json(this JsonElement element) => element.GetRawText();
}

public static class CanonicalJson
{
    public static string Normalize(string json)
    {
        using var doc = JsonDocument.Parse(json);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
            Write(doc.RootElement, writer);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static string Normalize(JsonElement element)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
            Write(element, writer);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void Write(JsonElement e, Utf8JsonWriter w)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                w.WriteStartObject();
                foreach (var p in e.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    w.WritePropertyName(p.Name);
                    Write(p.Value, w);
                }
                w.WriteEndObject();
                break;
            case JsonValueKind.Array:
                w.WriteStartArray();
                foreach (var item in e.EnumerateArray()) Write(item, w);
                w.WriteEndArray();
                break;
            default:
                e.WriteTo(w);
                break;
        }
    }

    public static string Hash(string json)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(json)));
        return Convert.ToHexStringLower(bytes);
    }

    public static string Hash(JsonElement element) => Hash(element.GetRawText());
}
