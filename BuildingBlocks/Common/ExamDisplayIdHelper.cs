using System.Globalization;

namespace ExamPlatform.BuildingBlocks.Common;

/// <summary>
/// Deterministic display-ID helper converting an exam ID (e.g. EXM-708692) and sequential
/// section/question/option ordering into 9-digit question display IDs (e.g. 708692001) and
/// 11-digit option display IDs (e.g. 70869200101) for teachers and students.
/// </summary>
public static class ExamDisplayIdHelper
{
    public static string ExtractExamNumericPrefix6(string? examId)
    {
        if (string.IsNullOrWhiteSpace(examId)) return "000000";

        Span<char> buf = stackalloc char[examId.Length];
        int count = 0;
        foreach (var ch in examId)
        {
            if (char.IsAsciiDigit(ch))
                buf[count++] = ch;
        }

        if (count == 0) return "000000";
        var digits = new string(buf[..count]);
        return digits.Length switch
        {
            > 6 => digits[^6..],
            < 6 => digits.PadLeft(6, '0'),
            _ => digits
        };
    }

    public static string FormatQuestionDisplayId(string? examId, int oneBasedQuestionIndex)
    {
        var clamped = Math.Clamp(oneBasedQuestionIndex, 1, 999);
        return string.Create(CultureInfo.InvariantCulture, $"{ExtractExamNumericPrefix6(examId)}{clamped:D3}");
    }

    public static string FormatOptionDisplayId(string questionDisplayId, int oneBasedOptionIndex)
    {
        var clamped = Math.Clamp(oneBasedOptionIndex, 1, 99);
        return string.Create(CultureInfo.InvariantCulture, $"{questionDisplayId}{clamped:D2}");
    }

    public static List<string> BuildOrderedQuestionIds(
        IEnumerable<(int OrderIndex, IEnumerable<string> QuestionIds)>? sections,
        IEnumerable<string>? unsectionedQuestionIds)
    {
        var ordered = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (sections != null)
        {
            foreach (var sec in sections.OrderBy(s => s.OrderIndex))
            {
                if (sec.QuestionIds == null) continue;
                foreach (var qId in sec.QuestionIds)
                {
                    if (!string.IsNullOrWhiteSpace(qId) && seen.Add(qId))
                        ordered.Add(qId);
                }
            }
        }

        if (unsectionedQuestionIds != null)
        {
            foreach (var qId in unsectionedQuestionIds)
            {
                if (!string.IsNullOrWhiteSpace(qId) && seen.Add(qId))
                    ordered.Add(qId);
            }
        }

        return ordered;
    }

    public static Dictionary<string, string> BuildQuestionDisplayIdMap(
        string? examId,
        IEnumerable<(int OrderIndex, IEnumerable<string> QuestionIds)>? sections,
        IEnumerable<string>? unsectionedQuestionIds)
    {
        var ordered = BuildOrderedQuestionIds(sections, unsectionedQuestionIds);
        var map = new Dictionary<string, string>(ordered.Count, StringComparer.Ordinal);
        for (int i = 0; i < ordered.Count; i++)
        {
            map[ordered[i]] = FormatQuestionDisplayId(examId, i + 1);
        }
        return map;
    }

    public static bool TryResolveQuestionNumber(string? rawToken, string? examId, out int oneBasedIndex)
    {
        oneBasedIndex = 0;
        if (string.IsNullOrWhiteSpace(rawToken)) return false;

        var trimmed = rawToken.Trim().TrimStart('#');
        if (trimmed.StartsWith("Q", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[1..].Trim();

        if (!trimmed.All(char.IsAsciiDigit) || trimmed.Length == 0)
            return false;

        if (trimmed.Length == 9)
        {
            var prefix = ExtractExamNumericPrefix6(examId);
            if (trimmed.StartsWith(prefix, StringComparison.Ordinal) &&
                int.TryParse(trimmed[6..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int suffixIdx) &&
                suffixIdx >= 1)
            {
                oneBasedIndex = suffixIdx;
                return true;
            }
        }

        if (trimmed.Length <= 3 &&
            int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int shortIdx) &&
            shortIdx >= 1)
        {
            oneBasedIndex = shortIdx;
            return true;
        }

        return false;
    }

    public static bool TryResolveOptionNumber(string? rawToken, string? questionDisplayId, out int oneBasedOptionIndex)
    {
        oneBasedOptionIndex = 0;
        if (string.IsNullOrWhiteSpace(rawToken)) return false;

        var trimmed = rawToken.Trim().TrimStart('#');
        if (trimmed.StartsWith("OPTION", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[6..].Trim();
        else if (trimmed.StartsWith("OPT", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[3..].Trim();

        if (trimmed.Length == 1 && char.IsAsciiLetter(trimmed[0]))
        {
            oneBasedOptionIndex = char.ToUpperInvariant(trimmed[0]) - 'A' + 1;
            return oneBasedOptionIndex >= 1;
        }

        if (!trimmed.All(char.IsAsciiDigit) || trimmed.Length == 0)
            return false;

        if (trimmed.Length == 11 && !string.IsNullOrWhiteSpace(questionDisplayId))
        {
            if (trimmed.StartsWith(questionDisplayId, StringComparison.Ordinal) &&
                int.TryParse(trimmed[9..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int suffixOpt) &&
                suffixOpt >= 1)
            {
                oneBasedOptionIndex = suffixOpt;
                return true;
            }
        }

        if (trimmed.Length <= 2 &&
            int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int shortOpt) &&
            shortOpt >= 1)
        {
            oneBasedOptionIndex = shortOpt;
            return true;
        }

        return false;
    }
}
