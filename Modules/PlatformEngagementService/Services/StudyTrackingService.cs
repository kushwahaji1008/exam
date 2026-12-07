using System.Globalization;
using System.Text.Json;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using Microsoft.EntityFrameworkCore;
using PlatformEngagementService.Contracts;
using PlatformEngagementService.Models;

namespace PlatformEngagementService.Services;

public sealed class StudyTrackingService : IStudyActivityRecorderPort
{
    private static readonly int[] StreakMilestones = { 3, 7, 14, 30, 60, 100 };

    private static readonly HashSet<string> ServerOnlyEventTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ExamPassed",
        "ExamEvaluated",
        "CourseCompleted",
        "UnitTestSubmitted"
    };

    private readonly IDbContextFactory<PlatformRelationalDbContext> _dbFactory;
    private readonly IEngagementDirectoryAndCatalogPort _directory;
    private readonly LeaderboardAndPointsService _leaderboard;
    private readonly GamificationService _gamification;
    private readonly IRealtimeNotificationDispatcher? _notifier;

    public StudyTrackingService(
        IDbContextFactory<PlatformRelationalDbContext> dbFactory,
        IEngagementDirectoryAndCatalogPort directory,
        LeaderboardAndPointsService leaderboard,
        GamificationService gamification,
        IRealtimeNotificationDispatcher? notifier = null)
    {
        _dbFactory = dbFactory;
        _directory = directory;
        _leaderboard = leaderboard;
        _gamification = gamification;
        _notifier = notifier;
    }

    public async Task<object> StartSessionAsync(string userId, StartStudySessionRequest request, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await EngagementSqlHelper.EnsureUsersExistAsync(db, _directory, new[] { userId }, ct);

        var profile = await GetOrCreateProfileAsync(db, userId, request.TimeZoneId, ct);

        // Idempotent by ClientSessionNonce if provided
        if (!string.IsNullOrWhiteSpace(request.ClientSessionNonce))
        {
            var existingNonce = await db.StudySessions
                .FirstOrDefaultAsync(s => s.UserId == userId && s.ClientSessionNonce == request.ClientSessionNonce, ct);
            if (existingNonce != null)
            {
                return new
                {
                    sessionId = existingNonce.Id,
                    isActive = existingNonce.IsActive,
                    activeSeconds = existingNonce.ActiveSeconds,
                    timeZoneId = profile.TimeZoneId,
                    startedAtUtc = existingNonce.StartedAtUtc
                };
            }
        }

        // Enforce single active session per student (auto-close any prior active sessions to avoid multi-tab multiplier inflation)
        var activeSessions = await db.StudySessions
            .Where(s => s.UserId == userId && s.IsActive)
            .ToListAsync(ct);
        foreach (var prev in activeSessions)
        {
            prev.IsActive = false;
            prev.EndedAtUtc = prev.LastHeartbeatAtUtc > now.AddMinutes(-5) ? now : prev.LastHeartbeatAtUtc;
        }

        var session = new SqlStudySession
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            CourseId = string.IsNullOrWhiteSpace(request.CourseId) ? null : request.CourseId.Trim(),
            ExamSeriesId = string.IsNullOrWhiteSpace(request.ExamSeriesId) ? null : request.ExamSeriesId.Trim(),
            ContentType = string.IsNullOrWhiteSpace(request.ContentType) ? "CourseLesson" : request.ContentType.Trim(),
            ResourceId = string.IsNullOrWhiteSpace(request.ResourceId) ? null : request.ResourceId.Trim(),
            ClientSessionNonce = string.IsNullOrWhiteSpace(request.ClientSessionNonce) ? null : request.ClientSessionNonce.Trim(),
            TimeZoneId = profile.TimeZoneId,
            StartedAtUtc = now,
            LastHeartbeatAtUtc = now,
            ActiveSeconds = 0,
            IsActive = true
        };

        db.StudySessions.Add(session);

        var localDate = EngagementSqlHelper.ToLocalDateString(now, profile.TimeZoneId);
        var summary = await GetOrCreateDailySummaryAsync(db, userId, localDate, profile.DailyGoalMinutes, ct);
        summary.SessionCount += 1;
        AppendCourseId(summary, session.CourseId);
        summary.UpdatedAtUtc = now;

        await ReconcileBrokenStreakAsync(profile, localDate, ct);
        await db.SaveChangesAsync(ct);

        return new
        {
            sessionId = session.Id,
            isActive = session.IsActive,
            activeSeconds = session.ActiveSeconds,
            timeZoneId = profile.TimeZoneId,
            startedAtUtc = session.StartedAtUtc
        };
    }

    public async Task<(bool Found, bool Forbidden, object? Result)> HeartbeatSessionAsync(
        string userId,
        Guid sessionId,
        StudyHeartbeatRequest request,
        CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var session = await db.StudySessions.FirstOrDefaultAsync(s => s.Id == sessionId, ct);
        if (session == null) return (false, false, null);
        if (!string.Equals(session.UserId, userId, StringComparison.Ordinal)) return (true, true, null);
        if (!session.IsActive)
        {
            return (true, false, new { sessionId = session.Id, isActive = false, addedSeconds = 0, totalSessionSeconds = session.ActiveSeconds });
        }

        var profile = await GetOrCreateProfileAsync(db, userId, request.TimeZoneId ?? session.TimeZoneId, ct);
        var localDate = EngagementSqlHelper.ToLocalDateString(now, profile.TimeZoneId);
        await ReconcileBrokenStreakAsync(profile, localDate, ct);

        int addedSeconds = 0;
        if (request.IsTabVisible && request.IsUserActive)
        {
            // Strict server-side elapsed bounding without positive fudge buffer
            var serverElapsed = (int)Math.Max(0, (now - session.LastHeartbeatAtUtc).TotalSeconds);
            var boundedClient = request.ClientElapsedSeconds > 0 ? request.ClientElapsedSeconds : serverElapsed;
            addedSeconds = Math.Clamp(Math.Min(boundedClient, serverElapsed), 0, 90);
        }

        session.LastHeartbeatAtUtc = now;
        if (addedSeconds > 0)
        {
            var summary = await GetOrCreateDailySummaryAsync(db, userId, localDate, profile.DailyGoalMinutes, ct);
            int previousActiveSeconds = summary.TotalStudySeconds;

            session.ActiveSeconds += addedSeconds;
            profile.TotalStudySeconds += addedSeconds;
            profile.UpdatedAtUtc = now;
            summary.TotalStudySeconds += addedSeconds;
            AppendCourseId(summary, session.CourseId);
            summary.UpdatedAtUtc = now;

            await db.SaveChangesAsync(ct);

            // Award active learning block content engagement points strictly based on verified active time blocks
            await AwardActiveStudyTimeBlocksIfEarnedAsync(db, profile, summary, session, previousActiveSeconds, localDate, ct);
            await EvaluateGoalAndStreakAsync(db, profile, summary, localDate, ct);
        }
        else
        {
            await db.SaveChangesAsync(ct);
        }

        return (true, false, new
        {
            sessionId = session.Id,
            isActive = session.IsActive,
            addedSeconds,
            totalSessionSeconds = session.ActiveSeconds,
            currentStreak = profile.CurrentStreak,
            longestStreak = profile.LongestStreak,
            skippedIdle = !request.IsTabVisible || !request.IsUserActive
        });
    }

    public async Task<(bool Found, bool Forbidden, object? Result)> EndSessionAsync(
        string userId,
        Guid sessionId,
        int finalElapsedSeconds,
        CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var session = await db.StudySessions.FirstOrDefaultAsync(s => s.Id == sessionId, ct);
        if (session == null) return (false, false, null);
        if (!string.Equals(session.UserId, userId, StringComparison.Ordinal)) return (true, true, null);

        if (!session.IsActive)
            return (true, false, new { sessionId = session.Id, isActive = false, totalSessionSeconds = session.ActiveSeconds });

        var profile = await GetOrCreateProfileAsync(db, userId, session.TimeZoneId, ct);
        var serverElapsed = (int)Math.Max(0, (now - session.LastHeartbeatAtUtc).TotalSeconds);
        var added = Math.Clamp(Math.Min(Math.Max(0, finalElapsedSeconds), serverElapsed), 0, 90);

        session.ActiveSeconds += added;
        session.IsActive = false;
        session.EndedAtUtc = now;
        session.LastHeartbeatAtUtc = now;

        if (added > 0)
        {
            var localDate = EngagementSqlHelper.ToLocalDateString(now, profile.TimeZoneId);
            await ReconcileBrokenStreakAsync(profile, localDate, ct);
            var summary = await GetOrCreateDailySummaryAsync(db, userId, localDate, profile.DailyGoalMinutes, ct);
            int previousSeconds = summary.TotalStudySeconds;

            profile.TotalStudySeconds += added;
            profile.UpdatedAtUtc = now;
            summary.TotalStudySeconds += added;
            AppendCourseId(summary, session.CourseId);
            summary.UpdatedAtUtc = now;

            await db.SaveChangesAsync(ct);
            await AwardActiveStudyTimeBlocksIfEarnedAsync(db, profile, summary, session, previousSeconds, localDate, ct);
            await EvaluateGoalAndStreakAsync(db, profile, summary, localDate, ct);
        }
        else
        {
            await db.SaveChangesAsync(ct);
        }

        return (true, false, new
        {
            sessionId = session.Id,
            isActive = false,
            totalSessionSeconds = session.ActiveSeconds,
            endedAtUtc = session.EndedAtUtc
        });
    }

    public async Task RecordPlatformActivityAsync(RecordPlatformActivityCommand command, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(command.UserId) || string.IsNullOrWhiteSpace(command.EventType))
            return;

        await RecordActivityInternalAsync(
            command.UserId,
            command.EventType,
            command.CourseId,
            command.SeriesId,
            command.SourceEntityId,
            command.DurationSeconds,
            command.QuestionsCount,
            command.CorrectCount,
            null,
            command.DedupeKey,
            trustedServerEvent: true,
            ct);
    }

    public async Task<(bool Accepted, bool Duplicate, int PointsAwarded)> RecordManualOrClientActivityAsync(
        string userId,
        RecordStudyActivityRequest request,
        CancellationToken ct = default)
    {
        var eventTypeTrimmed = request.EventType.Trim();
        if (ServerOnlyEventTypes.Contains(eventTypeTrimmed))
            return (false, false, 0);

        // Deterministic hourly fallback dedupe key prevents accidental double-submission / refresh spam
        var effectiveDedupe = !string.IsNullOrWhiteSpace(request.DedupeKey)
            ? request.DedupeKey.Trim()
            : $"client:{userId}:{eventTypeTrimmed.ToLowerInvariant()}:{request.ResourceId ?? request.CourseId ?? "general"}:{DateTime.UtcNow:yyyyMMddHH}";

        return await RecordActivityInternalAsync(
            userId,
            eventTypeTrimmed,
            request.CourseId,
            request.ExamSeriesId,
            request.ResourceId,
            request.DurationSeconds,
            request.QuestionsCount,
            request.CorrectCount,
            request.TimeZoneId,
            effectiveDedupe,
            trustedServerEvent: false,
            ct);
    }

    private async Task<(bool Accepted, bool Duplicate, int PointsAwarded)> RecordActivityInternalAsync(
        string userId,
        string eventType,
        string? courseId,
        string? seriesId,
        string? resourceId,
        int durationSeconds,
        int questionsCount,
        int correctCount,
        string? timeZoneId,
        string? dedupeKey,
        bool trustedServerEvent,
        CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await EngagementSqlHelper.EnsureUsersExistAsync(db, _directory, new[] { userId }, ct);

        if (!string.IsNullOrWhiteSpace(dedupeKey))
        {
            var exists = await db.StudyActivityEvents.AnyAsync(e => e.DedupeKey == dedupeKey, ct);
            if (exists) return (true, true, 0);
        }

        var profile = await GetOrCreateProfileAsync(db, userId, timeZoneId, ct);
        var localDate = EngagementSqlHelper.ToLocalDateString(now, profile.TimeZoneId);
        await ReconcileBrokenStreakAsync(profile, localDate, ct);

        int maxDurationAllowed = trustedServerEvent ? 10800 : 1800;
        var boundedDuration = Math.Clamp(durationSeconds, 0, maxDurationAllowed);

        var normType = eventType.Trim().ToLowerInvariant();
        var evt = new SqlStudyActivityEvent
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            EventType = eventType.Trim(),
            CourseId = string.IsNullOrWhiteSpace(courseId) ? null : courseId.Trim(),
            ExamSeriesId = string.IsNullOrWhiteSpace(seriesId) ? null : seriesId.Trim(),
            ResourceId = string.IsNullOrWhiteSpace(resourceId) ? null : resourceId.Trim(),
            DurationSeconds = boundedDuration,
            Quantity = Math.Max(1, questionsCount),
            LocalDate = localDate,
            DedupeKey = string.IsNullOrWhiteSpace(dedupeKey) ? null : dedupeKey.Trim(),
            OccurredAtUtc = now
        };

        db.StudyActivityEvents.Add(evt);

        var summary = await GetOrCreateDailySummaryAsync(db, userId, localDate, profile.DailyGoalMinutes, ct);
        switch (normType)
        {
            case "lessoncompleted":
            case "chaptercompleted":
                summary.LessonsCompleted += 1;
                break;
            case "videowatched":
                summary.VideosWatched += 1;
                break;
            case "materialaccessed":
                summary.MaterialsAccessed += 1;
                break;
            case "practicetestcompleted":
            case "practicecompleted":
            case "unittestsubmitted":
            case "unittestcompleted":
            case "examattempted":
                summary.TestsAttempted += 1;
                summary.QuestionsPracticed += Math.Max(0, questionsCount);
                break;
        }

        // Case-insensitive duration tracking for actual completed assessments & trusted video/lesson learning
        bool addDuration = boundedDuration > 0 && normType is
            "practicetestcompleted" or "practicecompleted" or "examattempted" or
            "unittestsubmitted" or "unittestcompleted" or "videowatched" or
            "lessoncompleted" or "chaptercompleted" or "materialaccessed";

        if (addDuration)
        {
            summary.TotalStudySeconds += boundedDuration;
            profile.TotalStudySeconds += boundedDuration;
        }

        AppendCourseId(summary, evt.CourseId);
        summary.UpdatedAtUtc = now;

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            return (true, true, 0);
        }

        await EvaluateGoalAndStreakAsync(db, profile, summary, localDate, ct);

        var ruleKey = MapEventTypeToPointRule(normType);
        double? accuracyPct = null;
        int? performanceCustomPts = null;

        if (normType == "exampassed" && trustedServerEvent)
        {
            var config = await _gamification.GetSettingsAsync(ct);
            double pct = questionsCount > 0
                ? Math.Clamp(correctCount * 100.0 / questionsCount, 0, 100)
                : Math.Clamp(durationSeconds, 0, 100);
            accuracyPct = pct;
            if (config.ExamScorePointMultiplier > 0)
            {
                var rules = await _leaderboard.GetPointRulesAsync(ct);
                var baseRule = rules.FirstOrDefault(r => string.Equals(r.RuleKey, "EXAM_PASS", StringComparison.OrdinalIgnoreCase));
                int minPassPts = baseRule?.Points ?? 50;
                performanceCustomPts = Math.Max(minPassPts, (int)Math.Round(pct * config.ExamScorePointMultiplier));
            }
        }
        else if (normType == "examevaluated" && trustedServerEvent)
        {
            accuracyPct = questionsCount > 0 ? Math.Clamp(correctCount * 100.0 / questionsCount, 0, 100) : Math.Clamp(durationSeconds, 0, 100);
            var config = await _gamification.GetSettingsAsync(ct);
            performanceCustomPts = Math.Max(5, (int)Math.Round(accuracyPct.Value * Math.Max(0.1, config.ExamScorePointMultiplier * 0.4)));
            ruleKey = "EXAM_PASS";
        }
        else if (normType is "practicetestcompleted" or "practicecompleted" or "unittestsubmitted" or "unittestcompleted" && questionsCount > 0)
        {
            accuracyPct = Math.Clamp(correctCount * 100.0 / questionsCount, 0, 100);
            var config = await _gamification.GetSettingsAsync(ct);
            if (accuracyPct.Value < config.MinPracticeScorePercentageForPoints)
            {
                performanceCustomPts = 2; // Minimal participation credit when accuracy is very low
            }
            else
            {
                int bonusForScore = (int)Math.Round(accuracyPct.Value / 5.0); // up to +20 performance-weighted points
                performanceCustomPts = Math.Max(5, bonusForScore);
            }
        }

        int pts = 0;
        if (ruleKey != null)
        {
            pts = await _leaderboard.AwardPointsAsync(
                userId,
                ruleKey,
                eventType,
                resourceId ?? evt.Id.ToString(),
                courseId,
                seriesId,
                !string.IsNullOrWhiteSpace(dedupeKey) ? $"pts:{dedupeKey}" : $"pts:{evt.Id}",
                profile.TimeZoneId,
                ct,
                performanceCustomPts,
                accuracyPct);
        }
        else
        {
            await _gamification.EvaluateBadgesAndLevelAsync(userId, accuracyPct, false, resourceId, ct);
        }

        return (true, false, pts);
    }

    private async Task AwardActiveStudyTimeBlocksIfEarnedAsync(
        PlatformRelationalDbContext db,
        SqlStudentStudyProfile profile,
        SqlDailyStudySummary summary,
        SqlStudySession session,
        int previousDailySeconds,
        string localDate,
        CancellationToken ct)
    {
        var config = await db.GamificationConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.ConfigKey == "DEFAULT", ct)
            ?? new SqlGamificationConfig();
        int blockSec = Math.Max(60, config.ContentMinutesPerPointBlock * 60);
        int prevBlocks = previousDailySeconds / blockSec;
        int curBlocks = summary.TotalStudySeconds / blockSec;

        for (int b = prevBlocks + 1; b <= curBlocks; b++)
        {
            await _leaderboard.AwardPointsAsync(
                profile.UserId,
                "ACTIVE_STUDY_TIME",
                "ActiveStudyBlock",
                $"{localDate}#block{b}",
                session.CourseId,
                session.ExamSeriesId,
                $"pts:study_block:{profile.UserId}:{localDate}:{b}",
                profile.TimeZoneId,
                ct,
                config.PointsPerContentBlock);
        }
    }

    public async Task<object> UpdateCourseItemProgressAsync(
        string userId,
        string courseId,
        UpdateCourseItemProgressRequest request,
        CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await EngagementSqlHelper.EnsureUsersExistAsync(db, _directory, new[] { userId }, ct);
        var profile = await GetOrCreateProfileAsync(db, userId, request.TimeZoneId, ct);

        var entry = await db.CourseProgressEntries
            .FirstOrDefaultAsync(p => p.UserId == userId && p.CourseId == courseId && p.ItemId == request.ItemId, ct);

        bool newlyCompleted = false;
        if (entry == null)
        {
            entry = new SqlCourseProgressEntry
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                CourseId = courseId,
                ItemId = request.ItemId,
                ContentType = request.ContentType,
                WatchedSeconds = Math.Clamp(request.WatchedSecondsDelta, 0, 120),
                IsCompleted = request.MarkCompleted,
                FirstAccessedAtUtc = now,
                LastAccessedAtUtc = now,
                CompletedAtUtc = request.MarkCompleted ? now : null
            };
            newlyCompleted = request.MarkCompleted;
            db.CourseProgressEntries.Add(entry);
        }
        else
        {
            entry.WatchedSeconds += Math.Clamp(request.WatchedSecondsDelta, 0, 120);
            entry.LastAccessedAtUtc = now;
            if (request.MarkCompleted && !entry.IsCompleted)
            {
                entry.IsCompleted = true;
                entry.CompletedAtUtc = now;
                newlyCompleted = true;
            }
        }

        await db.SaveChangesAsync(ct);

        if (newlyCompleted)
        {
            await RecordActivityInternalAsync(
                userId,
                string.Equals(request.ContentType, "Video", StringComparison.OrdinalIgnoreCase) ? "VideoWatched" : "LessonCompleted",
                courseId,
                null,
                request.ItemId,
                Math.Max(60, request.WatchedSecondsDelta),
                1,
                1,
                profile.TimeZoneId,
                $"course_item_done:{userId}:{courseId}:{request.ItemId}",
                trustedServerEvent: true,
                ct);

            // Check chapter completion & full course completion
            var chapterNode = await db.CourseContents.AsNoTracking()
                .Where(c => c.CourseId == courseId && c.ItemId == request.ItemId && !c.IsDeleted)
                .Select(c => new { c.ChapterId })
                .FirstOrDefaultAsync(ct);
            if (chapterNode != null)
            {
                var chapterItemIds = await db.CourseContents.AsNoTracking()
                    .Where(c => c.ChapterId == chapterNode.ChapterId && !c.IsDeleted)
                    .Select(c => c.ItemId)
                    .ToListAsync(ct);
                if (chapterItemIds.Count > 0)
                {
                    var doneInChapter = await db.CourseProgressEntries
                        .CountAsync(p => p.UserId == userId && p.CourseId == courseId && p.IsCompleted && chapterItemIds.Contains(p.ItemId), ct);
                    if (doneInChapter >= chapterItemIds.Count)
                    {
                        await _leaderboard.AwardPointsAsync(
                            userId,
                            "CHAPTER_COMPLETE",
                            "ChapterCompleted",
                            chapterNode.ChapterId,
                            courseId,
                            null,
                            $"pts:chapter_done:{userId}:{chapterNode.ChapterId}",
                            profile.TimeZoneId,
                            ct);
                    }
                }
            }

            var course = await _directory.GetCourseSummaryAsync(courseId, ct);
            if (course != null && course.TotalCurriculumItems > 0)
            {
                int doneCount = await db.CourseProgressEntries
                    .CountAsync(p => p.UserId == userId && p.CourseId == courseId && p.IsCompleted, ct);
                if (doneCount >= course.TotalCurriculumItems)
                {
                    await _leaderboard.AwardPointsAsync(
                        userId,
                        "COURSE_COMPLETE",
                        "CourseCompleted",
                        courseId,
                        courseId,
                        null,
                        $"pts:course_done:{userId}:{courseId}",
                        profile.TimeZoneId,
                        ct);
                }
            }
        }

        var completedItemIds = await db.CourseProgressEntries
            .AsNoTracking()
            .Where(p => p.UserId == userId && p.CourseId == courseId && p.IsCompleted)
            .Select(p => p.ItemId)
            .ToListAsync(ct);

        return new
        {
            courseId,
            itemId = entry.ItemId,
            isCompleted = entry.IsCompleted,
            watchedSeconds = entry.WatchedSeconds,
            completedItemIds
        };
    }

    public async Task<object> GetCourseProgressForStudentAsync(string userId, string courseId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var entries = await db.CourseProgressEntries
            .AsNoTracking()
            .Where(p => p.UserId == userId && p.CourseId == courseId)
            .ToListAsync(ct);

        var course = await _directory.GetCourseSummaryAsync(courseId, ct);
        int totalItems = course?.TotalCurriculumItems ?? 0;
        int completedCount = entries.Count(e => e.IsCompleted);

        return new
        {
            courseId,
            totalItems,
            completedCount,
            completionPercentage = totalItems > 0 ? Math.Round(Math.Min(100.0, completedCount * 100.0 / totalItems), 2) : 0,
            completedItemIds = entries.Where(e => e.IsCompleted).Select(e => e.ItemId).ToList(),
            items = entries.Select(e => new { e.ItemId, e.ContentType, e.IsCompleted, e.WatchedSeconds, e.CompletedAtUtc }).ToList()
        };
    }

    public async Task<(bool ValidTimeZone, object? Goals)> UpdateGoalsAsync(
        string userId,
        UpdateStudyGoalsRequest request,
        CancellationToken ct = default)
    {
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(request.TimeZoneId.Trim(), out var resolved))
            return (false, null);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await EngagementSqlHelper.EnsureUsersExistAsync(db, _directory, new[] { userId }, ct);
        var profile = await GetOrCreateProfileAsync(db, userId, resolved.Id, ct);

        bool switchingBetweenNonUtc = !string.Equals(profile.TimeZoneId, "UTC", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(profile.TimeZoneId, resolved.Id, StringComparison.OrdinalIgnoreCase);

        if (switchingBetweenNonUtc && profile.TimeZoneUpdatedAtUtc.HasValue &&
            profile.TimeZoneUpdatedAtUtc.Value > DateTime.UtcNow.AddHours(-12))
        {
            // Keep existing timezone within 12h cooldown while still honoring goal minute updates
        }
        else if (!string.Equals(profile.TimeZoneId, resolved.Id, StringComparison.OrdinalIgnoreCase))
        {
            profile.TimeZoneId = resolved.Id;
            profile.TimeZoneUpdatedAtUtc = DateTime.UtcNow;
        }

        profile.DailyGoalMinutes = request.DailyGoalMinutes;
        profile.MinStreakMinutes = request.MinStreakMinutes;
        profile.UpdatedAtUtc = DateTime.UtcNow;

        var localDate = EngagementSqlHelper.ToLocalDateString(DateTime.UtcNow, profile.TimeZoneId);
        await ReconcileBrokenStreakAsync(profile, localDate, ct);
        var todaySummary = await db.DailyStudySummaries.FirstOrDefaultAsync(d => d.UserId == userId && d.LocalDate == localDate, ct);
        if (todaySummary != null)
        {
            todaySummary.DailyGoalMinutes = request.DailyGoalMinutes;
            todaySummary.GoalMet = todaySummary.TotalStudySeconds >= request.DailyGoalMinutes * 60;
            await EvaluateGoalAndStreakAsync(db, profile, todaySummary, localDate, ct);
        }

        await db.SaveChangesAsync(ct);
        return (true, new
        {
            profile.DailyGoalMinutes,
            profile.MinStreakMinutes,
            profile.TimeZoneId,
            profile.CurrentStreak,
            profile.LongestStreak
        });
    }

    public async Task<object> GetStudentDashboardAsync(string userId, int days = 30, CancellationToken ct = default)
    {
        days = Math.Clamp(days, 7, 120);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var profile = await db.StudentStudyProfiles.FirstOrDefaultAsync(p => p.UserId == userId, ct);
        if (profile == null)
        {
            var userPrefTz = await db.UserDirectory.AsNoTracking()
                .Where(u => u.UserId == userId)
                .Select(u => u.PreferredExamLanguage)
                .FirstOrDefaultAsync(ct);
            _ = userPrefTz;
            profile = new SqlStudentStudyProfile { UserId = userId, TimeZoneId = "UTC", DailyGoalMinutes = 30, MinStreakMinutes = 15 };
        }

        var tz = EngagementSqlHelper.ResolveTimeZone(profile.TimeZoneId);
        var localNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz);
        var todayLocal = DateOnly.FromDateTime(localNow.Date);
        var todayStr = todayLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        // Fix broken streak cleanly before serving dashboard
        if (await ReconcileBrokenStreakAsync(profile, todayStr, ct) && profile.UserId == userId && db.Entry(profile).State != EntityState.Detached)
        {
            await db.SaveChangesAsync(ct);
        }

        var cutoffLocal = todayLocal.AddDays(-(days - 1)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var summaries = await db.DailyStudySummaries
            .AsNoTracking()
            .Where(s => s.UserId == userId && string.Compare(s.LocalDate, cutoffLocal) >= 0)
            .OrderBy(s => s.LocalDate)
            .ToListAsync(ct);

        var byDate = summaries.ToDictionary(s => s.LocalDate, StringComparer.Ordinal);
        var weekCutoff = todayLocal.AddDays(-6).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var monthCutoff = todayLocal.AddDays(-29).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        long todaySec = byDate.TryGetValue(todayStr, out var tSum) ? tSum.TotalStudySeconds : 0;
        long weeklySec = summaries.Where(s => string.Compare(s.LocalDate, weekCutoff) >= 0).Sum(s => (long)s.TotalStudySeconds);
        long monthlySec = summaries.Where(s => string.Compare(s.LocalDate, monthCutoff) >= 0).Sum(s => (long)s.TotalStudySeconds);

        int weeklyActiveDays = summaries.Count(s => string.Compare(s.LocalDate, weekCutoff) >= 0 && s.TotalStudySeconds > 0);
        int monthlyActiveDays = summaries.Count(s => string.Compare(s.LocalDate, monthCutoff) >= 0 && s.TotalStudySeconds > 0);

        var calendar = new List<object>(days);
        for (var d = todayLocal.AddDays(-(days - 1)); d <= todayLocal; d = d.AddDays(1))
        {
            var key = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            byDate.TryGetValue(key, out var s);
            calendar.Add(new
            {
                localDate = key,
                studyMinutes = s != null ? Math.Round(s.TotalStudySeconds / 60.0, 1) : 0,
                studySeconds = s?.TotalStudySeconds ?? 0,
                sessionsCount = s?.SessionCount ?? 0,
                lessonsCompleted = s?.LessonsCompleted ?? 0,
                videosWatched = s?.VideosWatched ?? 0,
                materialsAccessed = s?.MaterialsAccessed ?? 0,
                testsAttempted = s?.TestsAttempted ?? 0,
                questionsPracticed = s?.QuestionsPracticed ?? 0,
                goalMet = s?.GoalMet ?? false,
                streakQualified = (s?.TotalStudySeconds ?? 0) >= profile.MinStreakMinutes * 60
            });
        }

        var courseProgressEntries = await db.CourseProgressEntries
            .AsNoTracking()
            .Where(p => p.UserId == userId)
            .ToListAsync(ct);

        var courseSummaries = await _directory.GetStudentEnrolledCourseSummariesAsync(
            userId,
            courseProgressEntries.Select(p => p.CourseId),
            ct);
        var summaryMap = courseSummaries.ToDictionary(c => c.CourseId, StringComparer.Ordinal);
        var enrolledCourseIds = summaryMap.Keys
            .Union(courseProgressEntries.Select(p => p.CourseId))
            .Distinct()
            .ToList();

        var courseProgressList = enrolledCourseIds.Select(cid =>
        {
            summaryMap.TryGetValue(cid, out var c);
            var entries = courseProgressEntries.Where(p => p.CourseId == cid).ToList();
            int completed = entries.Count(e => e.IsCompleted);
            int total = c?.TotalCurriculumItems ?? 0;
            return new
            {
                courseId = cid,
                courseTitle = c?.Title ?? cid,
                category = c?.Category ?? "",
                completedItems = completed,
                totalItems = total,
                completionPercentage = total > 0 ? Math.Round(Math.Min(100.0, completed * 100.0 / total), 1) : 0,
                watchedMinutes = Math.Round(entries.Sum(e => e.WatchedSeconds) / 60.0, 1),
                lastAccessedAtUtc = entries.Count > 0 ? entries.Max(e => e.LastAccessedAtUtc) : (DateTime?)null
            };
        }).ToList();

        var recentEvents = await db.StudyActivityEvents
            .AsNoTracking()
            .Where(e => e.UserId == userId)
            .OrderByDescending(e => e.OccurredAtUtc)
            .Take(20)
            .Select(e => new { e.Id, e.EventType, e.CourseId, e.ExamSeriesId, e.ResourceId, e.DurationSeconds, e.Quantity, e.LocalDate, e.OccurredAtUtc })
            .ToListAsync(ct);

        List<int> unlockedMilestones;
        try { unlockedMilestones = JsonSerializer.Deserialize<List<int>>(profile.MilestonesUnlockedJson) ?? new(); }
        catch { unlockedMilestones = new(); }

        var gamificationSummary = await _gamification.GetStudentGamificationSummaryAsync(userId, ct);

        return new
        {
            profile = new
            {
                profile.TimeZoneId,
                profile.DailyGoalMinutes,
                profile.MinStreakMinutes,
                profile.CurrentStreak,
                profile.LongestStreak,
                profile.TotalActiveDays,
                profile.LastQualifiedLocalDate,
                milestonesUnlocked = unlockedMilestones,
                profile.ContentEngagementPoints,
                profile.TestPerformancePoints,
                profile.BonusPoints,
                profile.TotalPoints,
                profile.CurrentLevelKey,
                profile.CurrentLevelName
            },
            totals = new
            {
                todayStudySeconds = todaySec,
                todayStudyMinutes = Math.Round(todaySec / 60.0, 1),
                weeklyStudySeconds = weeklySec,
                weeklyStudyMinutes = Math.Round(weeklySec / 60.0, 1),
                monthlyStudySeconds = monthlySec,
                monthlyStudyMinutes = Math.Round(monthlySec / 60.0, 1),
                totalStudySeconds = profile.TotalStudySeconds,
                totalStudyMinutes = Math.Round(profile.TotalStudySeconds / 60.0, 1),
                weeklyConsistencyPercentage = Math.Round(weeklyActiveDays * 100.0 / 7.0, 1),
                monthlyConsistencyPercentage = Math.Round(monthlyActiveDays * 100.0 / 30.0, 1),
                todayGoalMet = tSum?.GoalMet ?? false,
                todaySessions = tSum?.SessionCount ?? 0,
                todayLessonsCompleted = tSum?.LessonsCompleted ?? 0,
                todayVideosWatched = tSum?.VideosWatched ?? 0,
                todayMaterialsAccessed = tSum?.MaterialsAccessed ?? 0,
                todayTestsAttempted = tSum?.TestsAttempted ?? 0,
                todayQuestionsPracticed = tSum?.QuestionsPracticed ?? 0
            },
            calendar,
            courseProgress = courseProgressList,
            recentActivities = recentEvents,
            gamification = gamificationSummary
        };
    }

    private async Task<bool> ReconcileBrokenStreakAsync(
        SqlStudentStudyProfile profile,
        string currentLocalDate,
        CancellationToken ct)
    {
        if (profile.CurrentStreak <= 0 || string.IsNullOrWhiteSpace(profile.LastQualifiedLocalDate))
            return false;

        if (!DateOnly.TryParseExact(currentLocalDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var today))
            return false;
        if (!DateOnly.TryParseExact(profile.LastQualifiedLocalDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var lastQual))
            return false;

        // If student neither studied today nor yesterday in their configured timezone, streak was missed and resets to 0
        if (lastQual < today.AddDays(-1))
        {
            profile.CurrentStreak = 0;
            profile.UpdatedAtUtc = DateTime.UtcNow;

            List<int> unlocked;
            try { unlocked = JsonSerializer.Deserialize<List<int>>(profile.MilestonesUnlockedJson) ?? new(); }
            catch { unlocked = new(); }

            await _leaderboard.SyncProfileStreakOnSnapshotsAsync(profile.UserId, 0, unlocked.Count, ct);
            return true;
        }

        return false;
    }

    private async Task EvaluateGoalAndStreakAsync(
        PlatformRelationalDbContext db,
        SqlStudentStudyProfile profile,
        SqlDailyStudySummary summary,
        string localDate,
        CancellationToken ct)
    {
        bool goalJustMet = !summary.GoalMet && summary.TotalStudySeconds >= profile.DailyGoalMinutes * 60;
        if (goalJustMet)
            summary.GoalMet = true;

        bool streakQualified = summary.TotalStudySeconds >= profile.MinStreakMinutes * 60 &&
                               !string.Equals(profile.LastQualifiedLocalDate, localDate, StringComparison.Ordinal);
        int hitMilestone = 0;
        int unlockedCount = 0;

        if (streakQualified)
        {
            var today = DateOnly.ParseExact(localDate, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var yesterday = today.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            bool hasLast = DateOnly.TryParseExact(profile.LastQualifiedLocalDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var lastQualDate);
            if (hasLast && lastQualDate > today)
            {
                if (goalJustMet)
                    await db.SaveChangesAsync(ct);
            }
            else
            {
                profile.CurrentStreak = string.Equals(profile.LastQualifiedLocalDate, yesterday, StringComparison.Ordinal)
                    ? profile.CurrentStreak + 1
                    : 1;
                profile.LongestStreak = Math.Max(profile.LongestStreak, profile.CurrentStreak);
                profile.TotalActiveDays += 1;
                profile.LastQualifiedLocalDate = localDate;
                profile.UpdatedAtUtc = DateTime.UtcNow;

                List<int> unlocked;
                try { unlocked = JsonSerializer.Deserialize<List<int>>(profile.MilestonesUnlockedJson) ?? new(); }
                catch { unlocked = new(); }

                hitMilestone = StreakMilestones.FirstOrDefault(m => m == profile.CurrentStreak && !unlocked.Contains(m));
                if (hitMilestone > 0)
                {
                    unlocked.Add(hitMilestone);
                    unlocked.Sort();
                    profile.MilestonesUnlockedJson = JsonSerializer.Serialize(unlocked);
                }
                unlockedCount = unlocked.Count;
            }
        }

        if (goalJustMet || streakQualified)
        {
            // Commit profile/summary first so subsequent Leaderboard/Gamification DbContexts never get overwritten by stale EF tracking.
            await db.SaveChangesAsync(ct);
        }

        if (goalJustMet)
        {
            await _leaderboard.AwardPointsAsync(
                profile.UserId,
                "STUDY_GOAL_MET",
                "DailyGoalMet",
                localDate,
                null,
                null,
                $"pts:goal:{profile.UserId}:{localDate}",
                profile.TimeZoneId,
                ct);
        }

        if (streakQualified && profile.LastQualifiedLocalDate == localDate)
        {
            if (hitMilestone > 0)
            {
                await _leaderboard.AwardPointsAsync(
                    profile.UserId,
                    "STREAK_MILESTONE",
                    "StreakMilestone",
                    hitMilestone.ToString(CultureInfo.InvariantCulture),
                    null,
                    null,
                    $"pts:streak:{profile.UserId}:{hitMilestone}",
                    profile.TimeZoneId,
                    ct);

                if (_notifier != null)
                {
                    await _notifier.SendNotificationAsync(
                        profile.UserId,
                        $"{hitMilestone}-Day Study Streak!",
                        $"Awesome consistency! You hit a {hitMilestone}-day learning streak.",
                        "Achievement",
                        "/student/study",
                        ct);
                }
            }

            await _leaderboard.SyncProfileStreakOnSnapshotsAsync(profile.UserId, profile.CurrentStreak, unlockedCount, ct);
            await _gamification.EvaluateBadgesAndLevelAsync(profile.UserId, null, false, localDate, ct);
        }
    }

    private static async Task<SqlStudentStudyProfile> GetOrCreateProfileAsync(
        PlatformRelationalDbContext db,
        string userId,
        string? timeZoneId,
        CancellationToken ct)
    {
        var profile = await db.StudentStudyProfiles.FirstOrDefaultAsync(p => p.UserId == userId, ct);
        if (profile == null)
        {
            var tz = EngagementSqlHelper.ResolveTimeZone(timeZoneId);
            profile = new SqlStudentStudyProfile
            {
                UserId = userId,
                TimeZoneId = tz.Id,
                DailyGoalMinutes = 30,
                MinStreakMinutes = 15,
                UpdatedAtUtc = DateTime.UtcNow
            };
            db.StudentStudyProfiles.Add(profile);
        }
        else if (!string.IsNullOrWhiteSpace(timeZoneId) &&
                 !string.Equals(timeZoneId.Trim(), "UTC", StringComparison.OrdinalIgnoreCase) &&
                 TimeZoneInfo.TryFindSystemTimeZoneById(timeZoneId.Trim(), out var resolved) &&
                 profile.TimeZoneId == "UTC")
        {
            profile.TimeZoneId = resolved.Id;
        }
        return profile;
    }

    private static async Task<SqlDailyStudySummary> GetOrCreateDailySummaryAsync(
        PlatformRelationalDbContext db,
        string userId,
        string localDate,
        int dailyGoalMinutes,
        CancellationToken ct)
    {
        var summary = await db.DailyStudySummaries
            .FirstOrDefaultAsync(s => s.UserId == userId && s.LocalDate == localDate, ct);
        if (summary == null)
        {
            summary = new SqlDailyStudySummary
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                LocalDate = localDate,
                DailyGoalMinutes = dailyGoalMinutes,
                UpdatedAtUtc = DateTime.UtcNow
            };
            db.DailyStudySummaries.Add(summary);
        }
        return summary;
    }

    private static void AppendCourseId(SqlDailyStudySummary summary, string? courseId)
    {
        if (string.IsNullOrWhiteSpace(courseId)) return;
        List<string> list;
        try { list = JsonSerializer.Deserialize<List<string>>(summary.CoursesStudiedJson) ?? new(); }
        catch { list = new(); }

        if (!list.Contains(courseId, StringComparer.Ordinal))
        {
            list.Add(courseId);
            summary.CoursesStudiedJson = JsonSerializer.Serialize(list);
        }
    }

    private static string? MapEventTypeToPointRule(string normEventType) =>
        normEventType switch
        {
            "lessoncompleted" => "LESSON_COMPLETE",
            "chaptercompleted" => "CHAPTER_COMPLETE",
            "videowatched" => "VIDEO_WATCH",
            "materialaccessed" => "MATERIAL_ACCESS",
            "coursecompleted" => "COURSE_COMPLETE",
            "examattempted" => "EXAM_ATTEMPT",
            "exampassed" or "examevaluated" => "EXAM_PASS",
            "unittestsubmitted" or "unittestcompleted" => "UNIT_TEST_SUBMIT",
            "practicetestcompleted" or "practicecompleted" => "PRACTICE_SUBMIT",
            _ => null
        };
}
