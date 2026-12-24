using System.Text.Json;
using Classroom.Contracts;
using Classroom.Core;

namespace Classroom.Host;

internal static class ApiHelpers
{
    public static string? Bearer(HttpRequest request)
    {
        var header = request.Headers.Authorization.FirstOrDefault();
        return header is not null && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? header[7..].Trim() : null;
    }

    public static string? FileToken(HttpRequest request)
    {
        var header = request.Headers.Authorization.FirstOrDefault();
        return header is not null && header.StartsWith("File ", StringComparison.OrdinalIgnoreCase)
            ? header[5..].Trim() : null;
    }

    public static async Task<JsonElement> ReadJsonAsync(HttpRequest request, bool optional = false)
    {
        if (optional && request.ContentLength == 0) return JsonSerializer.SerializeToElement(new { });
        using var document = await JsonDocument.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new ProtocolException("VALIDATION_ERROR", "Тело запроса должно быть JSON-объектом");
        return document.RootElement.Clone();
    }

    public static IResult Error(ProtocolException ex)
    {
        var status = ex.Code switch
        {
            "AUTH_INVALID" => 401,
            "FORBIDDEN" => 403,
            "NOT_FOUND" => 404,
            "CONFLICT" or "LEASE_BUSY" or "LEASE_EXPIRED" or "LEASE_NOT_HELD" or "ALREADY_TERMINAL" or
                "VERSION_CONFLICT" => 409,
            "RATE_LIMITED" => 429,
            "TARGET_OFFLINE" or "TARGET_INACTIVE" or "TARGET_DISABLED" or "MODULE_UNAVAILABLE" or
                "QUOTA_EXCEEDED" or "TRANSPORT_UNAVAILABLE" or "NO_TRANSPORT" or "DEFERRED_NOT_ALLOWED" or
                "REGISTRATION_KEY_INVALID" => 409,
            _ => 400,
        };
        return Results.Json(new { error = new { code = ex.Code, message = ex.Message } }, statusCode: status);
    }

    public static async Task<IResult> HandleAsync(HttpContext http, Func<Task<object>> action)
    {
        try
        {
            return Results.Json(await action());
        }
        catch (ProtocolException ex)
        {
            return Error(ex);
        }
        catch (JsonException)
        {
            return Error(new ProtocolException("VALIDATION_ERROR", "Некорректный JSON"));
        }
    }

    public static IResult Handle(Func<object?> action)
    {
        try
        {
            return Results.Json(action());
        }
        catch (ProtocolException ex)
        {
            return Error(ex);
        }
        catch (JsonException)
        {
            return Error(new ProtocolException("VALIDATION_ERROR", "Некорректный JSON"));
        }
    }

    public static AuthContext? Auth(this HttpContext http, ServerCore core) =>
        core.Authenticate(Bearer(http.Request));

    public static Task<JsonElement> BodyAsync(this HttpContext http, bool optional = false) =>
        ReadJsonAsync(http.Request, optional);

    public static string? Query(this HttpContext http, string name)
    {
        var value = http.Request.Query[name].ToString();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    public static long? QueryLong(this HttpContext http, string name)
    {
        var raw = http.Query(name);
        if (raw is null) return null;
        if (!long.TryParse(raw, out var value)) throw new ProtocolException("VALIDATION_ERROR", $"Некорректный параметр {name}");
        return value;
    }

    public static int? QueryInt(this HttpContext http, string name)
    {
        var value = http.QueryLong(name);
        if (value is null) return null;
        if (value < int.MinValue || value > int.MaxValue) throw new ProtocolException("VALIDATION_ERROR", $"Некорректный параметр {name}");
        return (int)value;
    }
}
