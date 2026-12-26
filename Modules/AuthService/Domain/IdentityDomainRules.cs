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
        "SuperAdmin",
        "Security Manager",
        "Monitoring Manager",
        "Operations Manager",
        "Developer",
        "Support Manager"
    };

    private static readonly HashSet<string> ReservedBuiltInRoleNames = new(StringComparer.OrdinalIgnoreCase)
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

    public static bool IsBuiltInRoleName(string? roleName) =>
        !string.IsNullOrWhiteSpace(roleName) && ReservedBuiltInRoleNames.Contains(roleName.Trim());

    public static string GenerateOpaqueToken(int byteLength = 32) =>
        Base64UrlEncode(RandomNumberGenerator.GetBytes(byteLength));

    public static string HashTokenSha256(string rawToken) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken ?? string.Empty)));

    public static string HashRecoveryCode(string plainCode)
    {
        var normalized = (plainCode ?? string.Empty).Trim().ToUpperInvariant();
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = SHA256.HashData(Concat(salt, Encoding.UTF8.GetBytes(normalized)));
        return $"{Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool VerifyRecoveryCodeHash(string plainCode, string? storedSaltedHash)
    {
        if (string.IsNullOrWhiteSpace(plainCode) || string.IsNullOrWhiteSpace(storedSaltedHash))
            return false;

        var parts = storedSaltedHash.Split('$');
        if (parts.Length != 2) return false;

        try
        {
            var salt = Convert.FromBase64String(parts[0]);
            var expected = Convert.FromBase64String(parts[1]);
            var normalized = plainCode.Trim().ToUpperInvariant();
            var actual = SHA256.HashData(Concat(salt, Encoding.UTF8.GetBytes(normalized)));
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch
        {
            return false;
        }
    }

    public static string HashShortCode(string code, string saltContext)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var payload = Encoding.UTF8.GetBytes($"{saltContext}:{(code ?? string.Empty).Trim()}");
        var hash = SHA256.HashData(Concat(salt, payload));
        return $"{Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool VerifyShortCodeHash(string code, string saltContext, string? storedSaltedHash)
    {
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(storedSaltedHash))
            return false;

        var parts = storedSaltedHash.Split('$');
        if (parts.Length != 2) return false;

        try
        {
            var salt = Convert.FromBase64String(parts[0]);
            var expected = Convert.FromBase64String(parts[1]);
            var payload = Encoding.UTF8.GetBytes($"{saltContext}:{code.Trim()}");
            var actual = SHA256.HashData(Concat(salt, payload));
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch
        {
            return false;
        }
    }

    public static (bool Valid, string? ErrorMessage) ValidatePasswordPolicy(
        string? password,
        int minLength = 8,
        bool requireUppercase = true,
        bool requireLowercase = true,
        bool requireDigit = true,
        bool requireSymbol = false)
    {
        if (string.IsNullOrEmpty(password))
            return (false, "Password is required.");

        var effectiveMin = Math.Max(6, minLength);
        if (password.Length < effectiveMin)
            return (false, $"Password must be at least {effectiveMin} characters long.");

        if (requireUppercase && !password.Any(char.IsUpper))
            return (false, "Password must contain at least one uppercase letter.");

        if (requireLowercase && !password.Any(char.IsLower))
            return (false, "Password must contain at least one lowercase letter.");

        if (requireDigit && !password.Any(char.IsDigit))
            return (false, "Password must contain at least one digit.");

        if (requireSymbol && !password.Any(c => !char.IsLetterOrDigit(c)))
            return (false, "Password must contain at least one special character.");

        return (true, null);
    }

    private static byte[] Concat(byte[] a, byte[] b)
    {
        var result = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, result, 0, a.Length);
        Buffer.BlockCopy(b, 0, result, a.Length, b.Length);
        return result;
    }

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
