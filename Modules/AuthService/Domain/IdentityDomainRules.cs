using System.Security.Cryptography;
using System.Text;

namespace AuthService.Domain;

/// <summary>
/// Pure identity domain invariants, role reservation rules, and cryptographic MFA pre-auth token utilities.
/// </summary>
public static class IdentityDomainRules
{
    private static readonly HashSet<string> ReservedSystemRoleNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Student",
        "Teacher",
        "Admin",
        "SuperAdmin"
    };

    public static string NormalizeIdentifier(string value) =>
        (value ?? string.Empty).Trim().ToLowerInvariant();

    public static bool IsReservedSystemRoleName(string? roleName) =>
        !string.IsNullOrWhiteSpace(roleName) && ReservedSystemRoleNames.Contains(roleName.Trim());

    public static string CreateMfaChallengeToken(string userId, string jwtSigningKey, TimeSpan? lifetime = null)
    {
        var exp = DateTimeOffset.UtcNow.Add(lifetime ?? TimeSpan.FromMinutes(5)).ToUnixTimeSeconds();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        var payload = $"mfa-challenge-v1|{userId}|{exp}|{nonce}";
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        var sig = ComputeHmac(payloadBytes, jwtSigningKey);
        return $"{Base64UrlEncode(payloadBytes)}.{Base64UrlEncode(sig)}";
    }

    public static bool ValidateMfaChallengeToken(string? token, string expectedUserId, string jwtSigningKey)
    {
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(expectedUserId) || string.IsNullOrWhiteSpace(jwtSigningKey))
            return false;

        var parts = token.Split('.');
        if (parts.Length != 2) return false;

        byte[] payloadBytes;
        byte[] providedSig;
        try
        {
            payloadBytes = Base64UrlDecode(parts[0]);
            providedSig = Base64UrlDecode(parts[1]);
        }
        catch
        {
            return false;
        }

        var expectedSig = ComputeHmac(payloadBytes, jwtSigningKey);
        if (!CryptographicOperations.FixedTimeEquals(providedSig, expectedSig))
            return false;

        var segments = Encoding.UTF8.GetString(payloadBytes).Split('|');
        if (segments.Length != 4 || segments[0] != "mfa-challenge-v1")
            return false;

        if (!string.Equals(segments[1], expectedUserId.Trim(), StringComparison.Ordinal))
            return false;

        if (!long.TryParse(segments[2], out var expUnix))
            return false;

        return DateTimeOffset.UtcNow.ToUnixTimeSeconds() <= expUnix;
    }

    private static byte[] ComputeHmac(byte[] payloadBytes, string signingKey)
    {
        var keyBytes = SHA256.HashData(Encoding.UTF8.GetBytes($"mfa-challenge-key:{signingKey}"));
        using var hmac = new HMACSHA256(keyBytes);
        return hmac.ComputeHash(payloadBytes);
    }

    private static string Base64UrlEncode(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string input)
    {
        var padded = input.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2: padded += "=="; break;
            case 3: padded += "="; break;
        }
        return Convert.FromBase64String(padded);
    }
}
