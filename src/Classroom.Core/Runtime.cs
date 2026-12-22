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
            if (parts.Length != 4 || !int.TryParse(parts[1], out var iterations) || iterations < 100_000 || iterations > 2_000_000)
                return false;
            HashAlgorithmName algorithm;
            int expectedLength;
            switch (parts[0])
            {
                case "pbkdf2-sha512":
                    algorithm = HashAlgorithmName.SHA512;
                    expectedLength = 64;
                    break;
                case "pbkdf2_sha256":
                    // Passwords created by the pre-1.1 prototype; upgraded on the first successful login.
                    algorithm = HashAlgorithmName.SHA256;
                    expectedLength = 32;
                    break;
                default:
                    return false;
            }
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            if (expected.Length != expectedLength || salt.Length < 8) return false;
            var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, algorithm, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (Exception exception) when (exception is FormatException or OverflowException)
        {
            return false;
        }
    }

    public static bool IsLegacyPasswordHash(string encoded) =>
        encoded.StartsWith("pbkdf2_sha256$", StringComparison.Ordinal);
}
