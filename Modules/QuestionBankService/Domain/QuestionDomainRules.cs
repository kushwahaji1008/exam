using QuestionBankService.Models;

namespace QuestionBankService.Domain;

/// <summary>
/// Question lifecycle transition checks, negative-marking bounds, and streaming CSV row limit verification.
/// </summary>
public static class QuestionDomainRules
{
    public static bool CanTransitionStatus(QuestionStatus current, QuestionStatus next)
    {
        if (current == next) return true;
        return current switch
        {
            QuestionStatus.Draft => next is QuestionStatus.PendingReview or QuestionStatus.Approved or QuestionStatus.Published or QuestionStatus.Archived,
            QuestionStatus.PendingReview => next is QuestionStatus.Approved or QuestionStatus.Rejected or QuestionStatus.Draft or QuestionStatus.Published or QuestionStatus.Archived,
            QuestionStatus.Approved => next is QuestionStatus.Published or QuestionStatus.Draft or QuestionStatus.Archived,
            QuestionStatus.Rejected => next is QuestionStatus.Draft or QuestionStatus.PendingReview or QuestionStatus.Archived,
            QuestionStatus.Published => next is QuestionStatus.Draft or QuestionStatus.PendingReview or QuestionStatus.Rejected or QuestionStatus.Archived,
            QuestionStatus.Archived => next is QuestionStatus.Draft or QuestionStatus.Published,
            _ => false
        };
    }

    public static (bool Valid, string? Error) ValidateMarks(double marks, double negativeMarks)
    {
        if (marks <= 0 || marks > 1000)
            return (false, "Marks must be greater than 0 and at most 1000.");
        if (negativeMarks < 0 || negativeMarks > marks)
            return (false, "Negative marks cannot be negative or exceed question marks.");
        return (true, null);
    }

    /// <summary>
    /// Validates CSV record boundaries using bounded row counts before allocating full parsed row matrices.
    /// </summary>
    public static int CountLogicalCsvDataRowsBounded(string csvText, int maxAllowedDataRows, out bool exceededLimit)
    {
        exceededLimit = false;
        if (string.IsNullOrEmpty(csvText)) return 0;

        int i = csvText[0] == '\uFEFF' ? 1 : 0;
        int len = csvText.Length;
        bool inQuotes = false;
        bool hasAnyRecordChar = false;
        int recordCount = 0;

        for (; i < len; i++)
        {
            char c = csvText[i];
            if (c == '"')
            {
                if (inQuotes && i + 1 < len && csvText[i + 1] == '"')
                {
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
                hasAnyRecordChar = true;
            }
            else if (!inQuotes && (c == '\r' || c == '\n'))
            {
                if (c == '\r' && i + 1 < len && csvText[i + 1] == '\n') i++;
                if (hasAnyRecordChar)
                {
                    recordCount++;
                    hasAnyRecordChar = false;
                    // Header row + maxAllowedDataRows
                    if (recordCount - 1 > maxAllowedDataRows)
                    {
                        exceededLimit = true;
                        return recordCount - 1;
                    }
                }
            }
            else if (!char.IsWhiteSpace(c))
            {
                hasAnyRecordChar = true;
            }
        }

        if (hasAnyRecordChar)
        {
            recordCount++;
            if (recordCount - 1 > maxAllowedDataRows)
                exceededLimit = true;
        }

        return Math.Max(0, recordCount - 1);
    }
}
