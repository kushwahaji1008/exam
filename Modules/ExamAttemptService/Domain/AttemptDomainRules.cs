using ExamAttemptService.Models;

namespace ExamAttemptService.Domain;

/// <summary>
/// Authoritative timing, question-membership, revision CAS, and lifecycle state-machine rules for ExamAttempts.
/// </summary>
public static class AttemptDomainRules
{
    public static bool IsTerminalStatus(AttemptStatus status) =>
        status is AttemptStatus.Submitted
            or AttemptStatus.Evaluated
            or AttemptStatus.Expired
            or AttemptStatus.Terminated
            or AttemptStatus.Invalidated;

    public static bool IsActiveStatus(AttemptStatus status) =>
        status is AttemptStatus.NotStarted
            or AttemptStatus.InProgress
            or AttemptStatus.Paused
            or AttemptStatus.Submitting;

    public static bool CanTransition(AttemptStatus current, AttemptStatus next)
    {
        if (current == next) return true;
        return current switch
        {
            AttemptStatus.NotStarted => next is AttemptStatus.InProgress or AttemptStatus.Submitting or AttemptStatus.Submitted or AttemptStatus.Expired or AttemptStatus.Terminated or AttemptStatus.Invalidated,
            AttemptStatus.InProgress => next is AttemptStatus.Paused or AttemptStatus.Submitting or AttemptStatus.Submitted or AttemptStatus.Expired or AttemptStatus.Terminated or AttemptStatus.Invalidated,
            AttemptStatus.Paused => next is AttemptStatus.InProgress or AttemptStatus.Submitting or AttemptStatus.Submitted or AttemptStatus.Expired or AttemptStatus.Terminated or AttemptStatus.Invalidated,
            AttemptStatus.Submitting => next is AttemptStatus.Submitted or AttemptStatus.Evaluated or AttemptStatus.Expired or AttemptStatus.InProgress,
            AttemptStatus.Submitted => next is AttemptStatus.Evaluated or AttemptStatus.Invalidated or AttemptStatus.InProgress,
            AttemptStatus.Evaluated => next is AttemptStatus.Invalidated or AttemptStatus.InProgress,
            AttemptStatus.Expired => next is AttemptStatus.Submitted or AttemptStatus.Evaluated or AttemptStatus.Invalidated or AttemptStatus.InProgress,
            AttemptStatus.Invalidated => next is AttemptStatus.Submitted or AttemptStatus.InProgress,
            AttemptStatus.Terminated => next is AttemptStatus.Submitted,
            _ => false
        };
    }

    /// <summary>
    /// Computes the server-authoritative deadline UTC for an active attempt:
    /// startedAt + duration + extraTime + pausedSeconds, capped by exam scheduledEndTime + gracePeriod.
    /// </summary>
    public static DateTime ComputeEffectiveDeadlineUtc(
        DateTime startedAtUtc,
        int baseDurationMinutes,
        int extraTimeGrantedMinutes,
        int totalPausedSeconds,
        DateTime? scheduledEndTimeUtc = null,
        int gracePeriodMinutes = 0)
    {
        var durationMins = Math.Max(1, baseDurationMinutes) + Math.Max(0, extraTimeGrantedMinutes);
        var startedUtc = DateTime.SpecifyKind(startedAtUtc, DateTimeKind.Utc);
        var durationDeadline = startedUtc
            .AddMinutes(durationMins)
            .AddSeconds(Math.Max(0, totalPausedSeconds));

        if (!scheduledEndTimeUtc.HasValue)
            return durationDeadline;

        var windowEnd = DateTime.SpecifyKind(scheduledEndTimeUtc.Value, DateTimeKind.Utc)
            .AddMinutes(Math.Max(0, gracePeriodMinutes));

        // Allow opening after scheduled end time with full exam duration instead of expiring immediately.
        if (windowEnd <= startedUtc)
            return durationDeadline;

        return durationDeadline <= windowEnd ? durationDeadline : windowEnd;
    }

    public static int ComputeRemainingSeconds(
        ExamAttempt attempt,
        DateTime utcNow,
        int fallbackDurationMinutes = 60)
    {
        if (IsTerminalStatus(attempt.Status))
            return 0;

        var baseDuration = attempt.BaseDurationMinutes > 0
            ? attempt.BaseDurationMinutes
            : fallbackDurationMinutes;

        var referenceNow = attempt.Status == AttemptStatus.Paused && attempt.LastPausedAt.HasValue
            ? DateTime.SpecifyKind(attempt.LastPausedAt.Value, DateTimeKind.Utc)
            : DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);

        if (attempt.ExpiresAt.HasValue && attempt.Status != AttemptStatus.Paused)
        {
            var effectiveDeadline = DateTime.SpecifyKind(attempt.ExpiresAt.Value, DateTimeKind.Utc);
            return Math.Max(0, (int)Math.Ceiling((effectiveDeadline - referenceNow).TotalSeconds));
        }

        var computedDeadline = ComputeEffectiveDeadlineUtc(
            attempt.StartedAt,
            baseDuration,
            attempt.ExtraTimeGrantedMinutes,
            attempt.TotalPausedSeconds,
            attempt.ScheduledEndTime,
            attempt.GracePeriodMinutes);

        return Math.Max(0, (int)Math.Ceiling((computedDeadline - referenceNow).TotalSeconds));
    }

    public static bool IsQuestionAllowed(ExamAttempt attempt, string questionId)
    {
        if (string.IsNullOrWhiteSpace(questionId)) return false;
        if (attempt.AllowedQuestionIds == null || attempt.AllowedQuestionIds.Count == 0)
            return true;

        return attempt.AllowedQuestionIds.Contains(questionId, StringComparer.Ordinal);
    }

    public static bool HasAnswerContent(
        string? selectedOption,
        IReadOnlyCollection<string>? selectedOptions,
        string? textAnswer,
        string? codeAnswer) =>
        !string.IsNullOrWhiteSpace(selectedOption)
        || (selectedOptions != null && selectedOptions.Count > 0)
        || !string.IsNullOrWhiteSpace(textAnswer)
        || !string.IsNullOrWhiteSpace(codeAnswer);
}
