using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Classroom.Agent;

public static class PinnedTls
{
    public static string NormalizePin(string? pin) =>
        (pin ?? "").Replace(":", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal).Trim().ToLowerInvariant();

    public static bool IsWellFormed(string? pin)
    {
        var normalized = NormalizePin(pin);
        return normalized.Length == 64 && normalized.All(Uri.IsHexDigit);
    }

    public static bool Validate(X509Certificate? certificate, string? expectedPin)
    {
        if (certificate is null || !IsWellFormed(expectedPin)) return false;
        var actual = Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())).ToLowerInvariant();
        var expected = NormalizePin(expectedPin);
        return CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.ASCII.GetBytes(actual), System.Text.Encoding.ASCII.GetBytes(expected));
    }

    public static RemoteCertificateValidationCallback Callback(string pin) =>
        (_, certificate, _, _) => Validate(certificate, pin);
}
