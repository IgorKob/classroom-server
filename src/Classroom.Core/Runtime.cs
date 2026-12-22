using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Classroom.Contracts;
using Classroom.Manager;

namespace Classroom.Core;

public sealed class CoreOptions
{
    public int HeartbeatMs { get; init; } = Protocol.DefaultHeartbeatMs;
    public int HeartbeatTimeoutMs { get; init; } = Protocol.DefaultHeartbeatTimeoutMs;
    public int SessionTtlMinutes { get; init; } = 12 * 60;
    public int RefreshTtlDays { get; init; } = 30;
    public int MaxFrameBytes { get; init; } = (int)Protocol.DefaultFrameLimit;
    public int LeaseDefaultSeconds { get; init; } = 300;
    public bool AllowInsecureTls { get; init; }
    public string? FileDirectory { get; init; }
    public string? BackupDirectory { get; init; }
}

public sealed record AuthContext(Actor Actor, string? UserSessionId, WorkstationRecord? Workstation);

public sealed class ClientConnection
{
    public required string Id { get; init; }
    public required AuthContext Auth { get; init; }
    public required Func<Envelope, CancellationToken, Task> Send { get; init; }
    public required Func<string, Task> Close { get; init; }
    public ConcurrentDictionary<string, byte> Topics { get; } = new(StringComparer.Ordinal);
    public long LastSeen { get; set; }
    public long ConnectedAt { get; init; }
    public int Closed;
    public int Detached;
    public int Unresponsive;
    public bool IsWorkstation => Auth.Actor.IsWorkstation;
    public string SubjectId => Auth.Actor.Id;

    public Task SendAsync(Envelope message, CancellationToken ct = default) =>
        Volatile.Read(ref Closed) == 0 ? Send(message, ct) : Task.CompletedTask;

    public Task CloseAsync(string reason) =>
        Interlocked.Exchange(ref Closed, 1) == 0 ? Close(reason) : Task.CompletedTask;
}

public static class Credentials
{
    private const int Iterations = 210_000;

    public static string NewSecret(int bytes = 32) =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string HashToken(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA512, 64);
        return $"pbkdf2-sha512${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool VerifyPassword(string password, string encoded)
    {
        try
        {
            var parts = encoded.Split('$');
            if (parts.Length != 4 || parts[0] != "pbkdf2-sha512" || !int.TryParse(parts[1], out var iterations)) return false;
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA512, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
