using System.Globalization;
using System.Text.RegularExpressions;
using ExamService.Models;

namespace ExamService.Domain;

/// <summary>
/// Encapsulates exam domain invariants, state transitions, version arithmetic, and instruction HTML sanitization.
/// </summary>
public static partial class ExamDomainRules
{
    [GeneratedRegex(@"<\s*(script|iframe|object|embed|style|svg|math|form|input|button|link|meta)[^>]*>[\s\S]*?<\s*/\s*\1\s*>|<\s*(script|iframe|object|embed|svg|meta|link|base)[^>]*/?>", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex DangerousTagRegex();

    [GeneratedRegex(@"\s+on[a-z]+\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex InlineEventHandlerRegex();

    [GeneratedRegex(@"(?:javascript|vbscript|data\s*:\s*text/html)\s*:", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex DangerousUriRegex();

    public static string? SanitizeInstructionsHtml(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return html;

        var sanitized = DangerousTagRegex().Replace(html, string.Empty);
        sanitized = InlineEventHandlerRegex().Replace(sanitized, string.Empty);
        sanitized = DangerousUriRegex().Replace(sanitized, "blocked:");
        return sanitized;
    }

    public static (bool Valid, string? Error) ValidateScheduleAndPricing(
        DateTime? start,
        DateTime? end,
        int totalMarks,
        int passingMarks,
        decimal price,
        decimal discountPrice)
    {
        if (start.HasValue && end.HasValue && end.Value < start.Value)
            return (false, "Scheduled end time must be after scheduled start time.");

        if (totalMarks > 0 && passingMarks > totalMarks)
            return (false, "Passing marks cannot exceed total marks.");

        if (discountPrice > 0 && discountPrice > price)
            return (false, "Discount price cannot exceed regular price.");

        return (true, null);
    }

    public static bool CanTransition(ExamStatus current, ExamStatus next)
    {
        if (current == next) return true;
        return current switch
        {
            ExamStatus.Draft => next is ExamStatus.Published or ExamStatus.Scheduled or ExamStatus.Active or ExamStatus.Archived,
            ExamStatus.Published => next is ExamStatus.Draft or ExamStatus.Scheduled or ExamStatus.Active or ExamStatus.Completed or ExamStatus.Cancelled or ExamStatus.Archived,
            ExamStatus.Scheduled => next is ExamStatus.Draft or ExamStatus.Published or ExamStatus.Active or ExamStatus.Completed or ExamStatus.Cancelled or ExamStatus.Archived,
            ExamStatus.Active => next is ExamStatus.Published or ExamStatus.Completed or ExamStatus.Cancelled or ExamStatus.Archived,
            ExamStatus.Completed => next is ExamStatus.Archived or ExamStatus.Published,
            ExamStatus.Cancelled => next is ExamStatus.Draft or ExamStatus.Archived,
            ExamStatus.Archived => next is ExamStatus.Draft,
            _ => false
        };
    }

    public static string ComputeNextMinorVersion(IEnumerable<string> existingVersions, string currentVersion)
    {
        int maxMajor = 1;
        int maxMinor = 0;

        foreach (var raw in existingVersions.Append(currentVersion))
        {
            if (TryParseSemverPair(raw, out int major, out int minor))
            {
                if (major > maxMajor || (major == maxMajor && minor > maxMinor))
                {
                    maxMajor = major;
                    maxMinor = minor;
                }
            }
        }

        return string.Create(CultureInfo.InvariantCulture, $"{maxMajor}.{maxMinor + 1}");
    }

    private static bool TryParseSemverPair(string? raw, out int major, out int minor)
    {
        major = 1;
        minor = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var parts = raw.Trim().Split('.');
        if (parts.Length == 2 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var maj) &&
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var min))
        {
            major = Math.Max(1, maj);
            minor = Math.Max(0, min);
            return true;
        }

        return false;
    }
}
