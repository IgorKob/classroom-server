using System.Text.Json;

namespace Classroom.Agent;

public sealed record AgentConfig
{
    public string CoreUrl { get; init; } = "";
    public string CertificatePinSha256 { get; init; } = "";
    public string? RegistrationKey { get; init; }
}

public sealed record AgentIdentity
{
    public string DeviceId { get; init; } = "";
    public string? WorkstationId { get; init; }
    public string RegistrationStatus { get; init; } = "unregistered";
}

public static class AgentJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    public static async Task WriteAtomicAsync<T>(string path, T value, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(value, Options), ct);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
