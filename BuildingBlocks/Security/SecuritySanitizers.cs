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
    [GeneratedRegex(@"([?&](?:access_token|ticket|token|refreshToken|code)=)[^&\s]+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex QuerySecretRegex();

    public static string MaskQueryString(string? queryString)
    {
        if (string.IsNullOrEmpty(queryString))
            return string.Empty;

        return QuerySecretRegex().Replace(queryString, "$1[REDACTED]");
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
