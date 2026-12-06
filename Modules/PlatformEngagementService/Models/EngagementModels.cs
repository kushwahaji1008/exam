using System.ComponentModel.DataAnnotations;

namespace PlatformEngagementService.Models;

// ==========================================
// 1. TEACHER-ADMIN CONNECTION DTOs
// ==========================================
public sealed record ConnectionUserSummaryDto(
    string UserId,
    string FullName,
    string Email,
    string Role,
    string? ProfilePicture,
    bool IsActive);

public sealed record ConnectionSearchCandidateDto(
    string UserId,
    string FullName,
    string Email,
    string Role,
    string? ProfilePicture,
    string ConnectionStatus, // None | Pending | Accepted
    Guid? ActiveConnectionId,
    string? InitiatedBy);

public sealed record TeacherAdminConnectionDto(
    Guid Id,
    string TeacherUserId,
    string AdminUserId,
    string InitiatedBy,
    string Status,
    string? RequestNote,
    string? ResponseNote,
    DateTime RequestedAtUtc,
    DateTime? RespondedAtUtc,
    DateTime? RevokedAtUtc,
    string? RevokedByUserId,
    ConnectionUserSummaryDto? Teacher,
    ConnectionUserSummaryDto? Admin);

public sealed record ConnectionHistoryItemDto(
    Guid Id,
    Guid ConnectionId,
    string TeacherUserId,
    string AdminUserId,
    string ActorUserId,
    string FromStatus,
    string ToStatus,
    string? Note,
    DateTime CreatedAtUtc);

public sealed record MyConnectionsResponseDto(
    List<TeacherAdminConnectionDto> IncomingPending,
    List<TeacherAdminConnectionDto> OutgoingPending,
    List<TeacherAdminConnectionDto> ActiveAccepted,
    List<TeacherAdminConnectionDto> PastRecords,
    List<ConnectionHistoryItemDto> History);

public sealed class CreateConnectionRequestDto
{
    [Required]
    public string TargetUserId { get; set; } = string.Empty;

    [MaxLength(500)]
    public string? Note { get; set; }
}

public sealed class RespondConnectionDto
{
    public bool Accept { get; set; }

    [MaxLength(500)]
    public string? Note { get; set; }
}

public sealed class RevokeConnectionDto
{
    [MaxLength(500)]
    public string? Reason { get; set; }
}

// ==========================================
// 2. STUDY TRACKING & STREAK DTOs
// ==========================================
public sealed class StartStudySessionRequest
{
    public string? CourseId { get; set; }
    public string? ExamSeriesId { get; set; }

    [MaxLength(48)]
    public string ContentType { get; set; } = "CourseLesson";

    [MaxLength(128)]
    public string? ResourceId { get; set; }

    [MaxLength(128)]
    public string? ClientSessionNonce { get; set; }

    [MaxLength(100)]
    public string TimeZoneId { get; set; } = "UTC";
}

public sealed class StudyHeartbeatRequest
{
    public bool IsTabVisible { get; set; } = true;
    public bool IsUserActive { get; set; } = true;
    public int ClientElapsedSeconds { get; set; } = 30;
    [MaxLength(100)]
    public string? TimeZoneId { get; set; }
}

public sealed class RecordStudyActivityRequest
{
    [Required, MaxLength(64)]
    public string EventType { get; set; } = string.Empty; // LessonCompleted | VideoWatched | MaterialAccessed | PracticeCompleted | ExamAttempted

    public string? CourseId { get; set; }
    public string? ExamSeriesId { get; set; }
    public string? ResourceId { get; set; }
    public int DurationSeconds { get; set; }
    public int QuestionsCount { get; set; } = 1;
    public int CorrectCount { get; set; }
    public string? TimeZoneId { get; set; }
    public string? DedupeKey { get; set; }
}

public sealed class UpdateStudyGoalsRequest
{
    [Range(5, 720)]
    public int DailyGoalMinutes { get; set; } = 30;

    [Range(1, 240)]
    public int MinStreakMinutes { get; set; } = 15;

    [Required, MaxLength(100)]
    public string TimeZoneId { get; set; } = "UTC";
}

public sealed class UpdateCourseItemProgressRequest
{
    [Required, MaxLength(128)]
    public string ItemId { get; set; } = string.Empty;

    [MaxLength(32)]
    public string ContentType { get; set; } = "Document";

    public int WatchedSecondsDelta { get; set; }
    public bool MarkCompleted { get; set; }
    public string? TimeZoneId { get; set; }
}

// ==========================================
// 3. LEADERBOARD & POINT RULE DTOs
// ==========================================
public sealed record LeaderboardEntryDto(
    int Rank,
    string UserId,
    string StudentName,
    string? ProfilePicture,
    long Points,
    int CurrentStreak,
    int AchievementsCount,
    bool IsCurrentUser);

public sealed record LeaderboardPageResponseDto(
    string Period,
    string PeriodKey,
    string Scope,
    string ScopeId,
    int Page,
    int PageSize,
    int TotalEntries,
    LeaderboardEntryDto? MyStanding,
    List<LeaderboardEntryDto> Entries);

public sealed class UpdatePointRuleRequest
{
    [Range(0, 10000)]
    public int Points { get; set; }

    [Range(0, 500)]
    public int DailyCap { get; set; }

    [Range(0, 86400)]
    public int CooldownSeconds { get; set; }

    public bool IsActive { get; set; } = true;
}

// ==========================================
// 4. LIVE PRESENCE & MONITORING DTOs
// ==========================================
public sealed class PresenceHeartbeatRequest
{
    [MaxLength(48)]
    public string CurrentActivity { get; set; } = "Online"; // Online | Studying | ExamAttempt | Teaching | Administering

    public string? ActiveCourseId { get; set; }
    public string? ActiveExamId { get; set; }
    public string? ActiveSeriesId { get; set; }
    public bool IsTabActive { get; set; } = true;
    [MaxLength(100)]
    public string? TimeZoneId { get; set; }
}

// ==========================================
// 5. GAMIFICATION: BADGES & LEVELS DTOs
// ==========================================
public sealed class UpsertBadgeDefinitionRequest
{
    [Required, MaxLength(64)]
    public string BadgeKey { get; set; } = string.Empty;

    [Required, MaxLength(120)]
    public string Name { get; set; } = string.Empty;

    [MaxLength(500)]
    public string Description { get; set; } = string.Empty;

    [MaxLength(48)]
    public string IconKey { get; set; } = "award";

    [Required, MaxLength(48)]
    public string CriteriaType { get; set; } = "StreakDays";

    [Range(0, 1000000)]
    public double ThresholdValue { get; set; } = 1;

    [Range(0, 5000)]
    public int BonusPoints { get; set; } = 25;

    public int DisplayOrder { get; set; } = 1;
    public bool IsActive { get; set; } = true;
}

public sealed class UpdateLevelDefinitionRequest
{
    [Required, MaxLength(80)]
    public string Name { get; set; } = string.Empty;

    [Range(0, 10000000)]
    public long MinPoints { get; set; }

    [Range(0, 10000000)]
    public long DemotionThresholdPoints { get; set; }

    [Range(0, 500)]
    public int MinBadgesRequired { get; set; }

    [MaxLength(24)]
    public string BadgeColor { get; set; } = "#4F46E5";

    [MaxLength(300)]
    public string Description { get; set; } = string.Empty;

    public bool IsActive { get; set; } = true;
}

public sealed class UpdateGamificationSettingsRequest
{
    public bool EnableDemotion { get; set; }

    [MaxLength(48)]
    public string DemotionFloorLevelKey { get; set; } = "BEGINNER";

    public bool PreserveBadgesOnDemotion { get; set; } = true;

    [Range(1, 240)]
    public int ContentMinutesPerPointBlock { get; set; } = 10;

    [Range(1, 500)]
    public int PointsPerContentBlock { get; set; } = 5;

    [Range(0, 10)]
    public double ExamScorePointMultiplier { get; set; } = 0.5;

    [Range(0, 100)]
    public int MinPracticeScorePercentageForPoints { get; set; } = 30;
}

public sealed class AdminAdjustStudentPointsRequest
{
    [Range(-100000, 100000)]
    public int PointsDelta { get; set; }

    [MaxLength(32)]
    public string Category { get; set; } = "BonusStreak"; // ContentEngagement | TestPerformance | BonusStreak

    [Required, MaxLength(300)]
    public string Reason { get; set; } = string.Empty;
}
