using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace ExamPlatform.BuildingBlocks.Security;

/// <summary>
/// Validates critical security secrets at host startup so production deployments cannot boot
/// with placeholder values, empty keys, or known checked-in development defaults.
/// </summary>
public static class SecretConfigurationValidator
{
    private static readonly string[] KnownInsecurePlaceholders =
    {
        "SET_VIA_ENV",
        "YourSuperSecretKeyForJWTTokenGeneration12345678901234567890",
        "qawsedrftgyhujikolp1234567890"
    };

    public static void ValidateHostConfiguration(IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        var jwtKey = configuration["Jwt:Key"];
        if (string.IsNullOrWhiteSpace(jwtKey) || jwtKey.StartsWith("SET_VIA_ENV", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Jwt:Key is not configured. Supply a cryptographically random secret (>= 32 chars).");

        if (jwtKey.Length < 32)
            throw new InvalidOperationException("Jwt:Key must be at least 32 characters long.");

        if (!environment.IsDevelopment())
        {
            AssertProductionSafeSecret(jwtKey, "Jwt:Key");

            var internalKey = configuration["InternalAuth:ServiceKey"]
                ?? Environment.GetEnvironmentVariable("INTERNAL_SERVICE_KEY");
            if (!string.IsNullOrWhiteSpace(internalKey))
            {
                AssertProductionSafeSecret(internalKey, "InternalAuth:ServiceKey");
            }

            var mediaKey = configuration["MediaTicket:SecretKey"];
            if (!string.IsNullOrWhiteSpace(mediaKey))
            {
                if (mediaKey.Length < 32)
                    throw new InvalidOperationException("MediaTicket:SecretKey must be at least 32 characters long.");
                AssertProductionSafeSecret(mediaKey, "MediaTicket:SecretKey");
            }
        }
    }

    public static bool IsPlaceholderOrWeakDefault(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return true;

        foreach (var marker in KnownInsecurePlaceholders)
        {
            if (value.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static void AssertProductionSafeSecret(string value, string settingName)
    {
        if (IsPlaceholderOrWeakDefault(value))
            throw new InvalidOperationException(
                $"{settingName} cannot use a placeholder or known insecure default outside Development.");
    }
}
