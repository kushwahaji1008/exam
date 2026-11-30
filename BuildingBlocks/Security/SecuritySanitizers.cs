using System.Text.RegularExpressions;

namespace ExamPlatform.BuildingBlocks.Security;

public static partial class CsvSecuritySanitizer
{
    private static readonly char[] FormulaTriggerChars = ['=', '+', '-', '@', '\t', '\r'];

    /// <summary>
    /// Escapes a CSV cell value and neutralizes spreadsheet formula injection triggers.
    /// </summary>
    public static string EscapeCell(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var trimmedStart = value.TrimStart();
        var neutralized = trimmedStart.Length > 0 && FormulaTriggerChars.Contains(trimmedStart[0])
            ? "'" + value
            : value;

        if (neutralized.Contains(',') || neutralized.Contains('"') || neutralized.Contains('\n') || neutralized.Contains('\r'))
            return $"\"{neutralized.Replace("\"", "\"\"")}\"";

        return neutralized;
    }
}

public static partial class SensitiveDataMasker
{
    private static readonly string[] SensitivePropertyMarkers =
    {
        "password",
        "secret",
        "token",
        "authorization",
        "cookie",
        "connectionstring",
        "apikey",
        "servicekey"
    };

    [GeneratedRegex(@"([?&](?:access_token|ticket|token|refreshToken|code)=)[^&\s]+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex QuerySecretRegex();

    [GeneratedRegex(@"(Bearer\s+)[A-Za-z0-9\-_=]+\.[A-Za-z0-9\-_=]+\.[A-Za-z0-9\-_.+/=]*", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex BearerJwtRegex();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9\-_=]{8,}\.[A-Za-z0-9\-_=]{8,}\.[A-Za-z0-9\-_.+/=]*", RegexOptions.Compiled)]
    private static partial Regex RawJwtRegex();

    [GeneratedRegex(@"(mongodb(?:\+srv)?:\/\/[^:\s/]+:)[^@\s]+(@)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex MongoCredentialsRegex();

    [GeneratedRegex(@"((?:password|pwd|secret)=)[^;,\s""']+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ConnectionSecretRegex();

    public static bool IsSensitivePropertyName(string? propertyName)
    {
        if (string.IsNullOrWhiteSpace(propertyName))
            return false;

        foreach (var marker in SensitivePropertyMarkers)
        {
            if (propertyName.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public static string MaskQueryString(string? queryString)
    {
        if (string.IsNullOrEmpty(queryString))
            return string.Empty;

        return QuerySecretRegex().Replace(queryString, "$1[REDACTED]");
    }

    public static string RedactText(string? input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        var sanitized = QuerySecretRegex().Replace(input, "$1[REDACTED]");
        sanitized = BearerJwtRegex().Replace(sanitized, "$1[REDACTED]");
        sanitized = RawJwtRegex().Replace(sanitized, "[REDACTED_JWT]");
        sanitized = MongoCredentialsRegex().Replace(sanitized, "$1[REDACTED]$2");
        sanitized = ConnectionSecretRegex().Replace(sanitized, "$1[REDACTED]");
        return sanitized;
    }

    public static string MaskEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
            return "[empty]";

        var at = email.IndexOf('@');
        if (at <= 1)
            return "***";

        return $"{email[0]}***{email[at..]}";
    }
}
