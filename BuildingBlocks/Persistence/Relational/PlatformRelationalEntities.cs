using System.ComponentModel.DataAnnotations;

namespace ExamPlatform.BuildingBlocks.Persistence.Relational;

public sealed class SqlUserDirectory
{
    [Key, MaxLength(64)]
    public string UserId { get; set; } = string.Empty;

    [MaxLength(256)]
    public string EmailNormalized { get; set; } = string.Empty;

    [MaxLength(200)]
    public string FullName { get; set; } = string.Empty;

    [MaxLength(32)]
    public string Role { get; set; } = "Student";

    [MaxLength(1024)]
    public string? ProfilePicture { get; set; }

    public bool IsActive { get; set; } = true;
    public bool IsApproved { get; set; } = true;
    public bool IsDeleted { get; set; } = false;

    [MaxLength(64)]
    public string? RollNumber { get; set; }

    [MaxLength(8)]
    public string PreferredExamLanguage { get; set; } = "en";

    [MaxLength(64)]
    public string? CreatedByUserId { get; set; }

    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SqlRevokedToken
{
    [Key, MaxLength(128)]
    public string Jti { get; set; } = string.Empty;

    [MaxLength(64)]
    public string UserId { get; set; } = string.Empty;

    [MaxLength(128)]
    public string Reason { get; set; } = "Revoked";

    public DateTime RevokedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAtUtc { get; set; }
}

public sealed class SqlAuditEvent
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(64)]
    public string UserId { get; set; } = string.Empty;

    [MaxLength(120)]
    public string Action { get; set; } = string.Empty;

    [MaxLength(80)]
    public string ResourceType { get; set; } = string.Empty;

    [MaxLength(128)]
    public string ResourceId { get; set; } = string.Empty;

    [MaxLength(64)]
    public string IpAddress { get; set; } = string.Empty;

    [MaxLength(128)]
    public string CorrelationId { get; set; } = string.Empty;

    public string MetadataJson { get; set; } = "{}";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SqlTeacherAdminConnection
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(64)]
    public string TeacherUserId { get; set; } = string.Empty;

    [MaxLength(64)]
    public string AdminUserId { get; set; } = string.Empty;

    /// <summary>Teacher or Admin</summary>
    [MaxLength(32)]
    public string InitiatedBy { get; set; } = "Teacher";

    /// <summary>Pending | Accepted | Rejected | Cancelled | Revoked</summary>
    [MaxLength(32)]
    public string Status { get; set; } = "Pending";

    /// <summary>
    /// Populated as "{TeacherUserId}::{AdminUserId}" while Status is Pending or Accepted
    /// to guarantee zero duplicate active/pending connection pairs at DB constraint level.
    /// </summary>
    [MaxLength(160)]
    public string? ActivePairGuard { get; set; }

    [MaxLength(500)]
    public string? RequestNote { get; set; }

    [MaxLength(500)]
    public string? ResponseNote { get; set; }

    public DateTime RequestedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? RespondedAtUtc { get; set; }
    public DateTime? RevokedAtUtc { get; set; }

    [MaxLength(64)]
    public string? RevokedByUserId { get; set; }

    public long Version { get; set; } = 1;
}

public sealed class SqlConnectionHistory
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ConnectionId { get; set; }

    [MaxLength(64)]
    public string TeacherUserId { get; set; } = string.Empty;

    [MaxLength(64)]
    public string AdminUserId { get; set; } = string.Empty;

    [MaxLength(64)]
    public string ActorUserId { get; set; } = string.Empty;

    [MaxLength(32)]
    public string FromStatus { get; set; } = string.Empty;

    [MaxLength(32)]
    public string ToStatus { get; set; } = string.Empty;

    [MaxLength(500)]
    public string? Note { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SqlStudentStudyProfile
{
    [Key, MaxLength(64)]
    public string UserId { get; set; } = string.Empty;

    [MaxLength(100)]
    public string TimeZoneId { get; set; } = "UTC";

    public int DailyGoalMinutes { get; set; } = 30;
    public int MinStreakMinutes { get; set; } = 15;
    public int CurrentStreak { get; set; }
    public int LongestStreak { get; set; }
    public int TotalActiveDays { get; set; }

    [MaxLength(16)]
    public string? LastQualifiedLocalDate { get; set; }

    public long TotalStudySeconds { get; set; }
    public string MilestonesUnlockedJson { get; set; } = "[]";
    public DateTime? TimeZoneUpdatedAtUtc { get; set; }
    public long ContentEngagementPoints { get; set; }
    public long TestPerformancePoints { get; set; }
    public long BonusPoints { get; set; }
    public long TotalPoints { get; set; }

    [MaxLength(48)]
    public string CurrentLevelKey { get; set; } = "BEGINNER";

    [MaxLength(80)]
    public string CurrentLevelName { get; set; } = "Beginner";

    public DateTime? LastLevelEvaluatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SqlStudySession
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(64)]
    public string UserId { get; set; } = string.Empty;

    [MaxLength(64)]
    public string? CourseId { get; set; }

    [MaxLength(64)]
    public string? ExamSeriesId { get; set; }

    [MaxLength(48)]
    public string ContentType { get; set; } = "CourseLesson";

    [MaxLength(128)]
    public string? ResourceId { get; set; }

    [MaxLength(128)]
    public string? ClientSessionNonce { get; set; }

    [MaxLength(100)]
    public string TimeZoneId { get; set; } = "UTC";

    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastHeartbeatAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? EndedAtUtc { get; set; }
    public int ActiveSeconds { get; set; }
    public bool IsActive { get; set; } = true;
}

public sealed class SqlDailyStudySummary
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(64)]
    public string UserId { get; set; } = string.Empty;

    [MaxLength(16)]
    public string LocalDate { get; set; } = string.Empty; // yyyy-MM-dd

    public int TotalStudySeconds { get; set; }
    public int SessionCount { get; set; }
    public int LessonsCompleted { get; set; }
    public int VideosWatched { get; set; }
    public int MaterialsAccessed { get; set; }
    public int TestsAttempted { get; set; }
    public int QuestionsPracticed { get; set; }
    public string CoursesStudiedJson { get; set; } = "[]";
    public int DailyGoalMinutes { get; set; } = 30;
    public bool GoalMet { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SqlStudyActivityEvent
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(64)]
    public string UserId { get; set; } = string.Empty;

    public Guid? SessionId { get; set; }

    [MaxLength(64)]
    public string EventType { get; set; } = string.Empty;

    [MaxLength(64)]
    public string? CourseId { get; set; }

    [MaxLength(64)]
    public string? ExamSeriesId { get; set; }

    [MaxLength(128)]
    public string? ResourceId { get; set; }

    public int DurationSeconds { get; set; }
    public int Quantity { get; set; } = 1;

    [MaxLength(16)]
    public string LocalDate { get; set; } = string.Empty;

    [MaxLength(160)]
    public string? DedupeKey { get; set; }

    public DateTime OccurredAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SqlCourseProgressEntry
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(64)]
    public string UserId { get; set; } = string.Empty;

    [MaxLength(64)]
    public string CourseId { get; set; } = string.Empty;

    [MaxLength(128)]
    public string ItemId { get; set; } = string.Empty;

    [MaxLength(32)]
    public string ContentType { get; set; } = "Document";

    public int WatchedSeconds { get; set; }
    public bool IsCompleted { get; set; }
    public DateTime FirstAccessedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastAccessedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAtUtc { get; set; }
}

public sealed class SqlPointRule
{
    [Key, MaxLength(64)]
    public string RuleKey { get; set; } = string.Empty;

    [MaxLength(120)]
    public string DisplayName { get; set; } = string.Empty;

    [MaxLength(500)]
    public string Description { get; set; } = string.Empty;

    [MaxLength(32)]
    public string Category { get; set; } = "ContentEngagement"; // ContentEngagement | TestPerformance | BonusStreak

    public int Points { get; set; }
    public int DailyCap { get; set; } = 0; // 0 = uncapped per day
    public int CooldownSeconds { get; set; } = 0;
    public bool IsActive { get; set; } = true;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SqlPointsLedgerTransaction
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(64)]
    public string UserId { get; set; } = string.Empty;

    [MaxLength(64)]
    public string RuleKey { get; set; } = string.Empty;

    [MaxLength(32)]
    public string Category { get; set; } = "ContentEngagement"; // ContentEngagement | TestPerformance | BonusStreak

    public int Points { get; set; }

    [MaxLength(64)]
    public string? CourseId { get; set; }

    [MaxLength(64)]
    public string? ExamSeriesId { get; set; }

    [MaxLength(64)]
    public string ReferenceType { get; set; } = string.Empty;

    [MaxLength(128)]
    public string ReferenceId { get; set; } = string.Empty;

    [MaxLength(200)]
    public string? DedupeKey { get; set; }

    [MaxLength(16)]
    public string WeekKey { get; set; } = string.Empty; // yyyy-Www

    [MaxLength(16)]
    public string MonthKey { get; set; } = string.Empty; // yyyy-MM

    public DateTime AwardedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SqlLeaderboardSnapshot
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(16)]
    public string PeriodType { get; set; } = "Weekly"; // Weekly | Monthly | Overall

    [MaxLength(16)]
    public string PeriodKey { get; set; } = string.Empty; // 2026-W49 | 2026-12 | ALL

    [MaxLength(24)]
    public string ScopeType { get; set; } = "Global"; // Global | Course | ExamSeries

    [MaxLength(64)]
    public string ScopeId { get; set; } = "GLOBAL";

    [MaxLength(64)]
    public string UserId { get; set; } = string.Empty;

    public long TotalPoints { get; set; }
    public long ContentPoints { get; set; }
    public long TestPoints { get; set; }
    public int CurrentStreak { get; set; }
    public int AchievementsCount { get; set; }
    public int Rank { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SqlUserLivePresence
{
    [Key, MaxLength(64)]
    public string UserId { get; set; } = string.Empty;

    [MaxLength(32)]
    public string Role { get; set; } = "Student";

    [MaxLength(48)]
    public string CurrentActivity { get; set; } = "Online"; // Online | Studying | ExamAttempt | Teaching | Administering

    [MaxLength(64)]
    public string? ActiveCourseId { get; set; }

    [MaxLength(64)]
    public string? ActiveExamId { get; set; }

    [MaxLength(64)]
    public string? ActiveSeriesId { get; set; }

    public int ConnectionCount { get; set; } = 1;
    public bool IsTabActive { get; set; } = true;
    public DateTime LastHeartbeatAtUtc { get; set; } = DateTime.UtcNow;

    [MaxLength(64)]
    public string? LastIpAddress { get; set; }

    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SqlDailyActiveUser
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(64)]
    public string UserId { get; set; } = string.Empty;

    [MaxLength(32)]
    public string Role { get; set; } = "Student";

    [MaxLength(16)]
    public string ActiveDateUtc { get; set; } = string.Empty;

    public DateTime FirstSeenAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastSeenAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SqlExamSeriesCatalog
{
    [Key, MaxLength(64)]
    public string SeriesId { get; set; } = string.Empty;

    [MaxLength(250)]
    public string Title { get; set; } = string.Empty;

    [MaxLength(64)]
    public string CreatedBy { get; set; } = string.Empty;

    public bool IsPublished { get; set; }
    public decimal Price { get; set; }
    public decimal DiscountPrice { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SqlExamSeriesExamMap
{
    [Key, MaxLength(64)]
    public string ExamId { get; set; } = string.Empty;

    [MaxLength(64)]
    public string SeriesId { get; set; } = string.Empty;

    [MaxLength(250)]
    public string Title { get; set; } = string.Empty;

    [MaxLength(64)]
    public string CreatedBy { get; set; } = string.Empty;

    [MaxLength(32)]
    public string Status { get; set; } = "Draft";

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}


// =========================================================================
// GAMIFICATION: BADGES, LEVELS, PROGRESSION CONFIG
// =========================================================================

public sealed class SqlBadgeDefinition
{
    [Key, MaxLength(64)]
    public string BadgeKey { get; set; } = string.Empty;

    [MaxLength(120)]
    public string Name { get; set; } = string.Empty;

    [MaxLength(500)]
    public string Description { get; set; } = string.Empty;

    [MaxLength(48)]
    public string IconKey { get; set; } = "award";

    /// <summary>TotalActivities | StreakDays | TestsCompleted | MinAccuracy | MinExamPercentage | ChaptersCompleted | MinPoints</summary>
    [MaxLength(48)]
    public string CriteriaType { get; set; } = "TotalActivities";

    public double ThresholdValue { get; set; } = 1;
    public int BonusPoints { get; set; } = 25;
    public int DisplayOrder { get; set; } = 1;
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SqlStudentBadge
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(64)]
    public string UserId { get; set; } = string.Empty;

    [MaxLength(64)]
    public string BadgeKey { get; set; } = string.Empty;

    public double ProgressValue { get; set; }

    [MaxLength(128)]
    public string? ReferenceId { get; set; }

    public DateTime EarnedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SqlLevelDefinition
{
    [Key, MaxLength(48)]
    public string LevelKey { get; set; } = string.Empty;

    [MaxLength(80)]
    public string Name { get; set; } = string.Empty;

    public int SortOrder { get; set; }
    public long MinPoints { get; set; }
    public long DemotionThresholdPoints { get; set; }
    public int MinBadgesRequired { get; set; }

    [MaxLength(24)]
    public string BadgeColor { get; set; } = "#4F46E5";

    [MaxLength(300)]
    public string Description { get; set; } = string.Empty;

    public bool IsActive { get; set; } = true;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SqlStudentLevelHistory
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(64)]
    public string UserId { get; set; } = string.Empty;

    [MaxLength(48)]
    public string FromLevelKey { get; set; } = string.Empty;

    [MaxLength(80)]
    public string FromLevelName { get; set; } = string.Empty;

    [MaxLength(48)]
    public string ToLevelKey { get; set; } = string.Empty;

    [MaxLength(80)]
    public string ToLevelName { get; set; } = string.Empty;

    /// <summary>Promoted | Demoted | Initial</summary>
    [MaxLength(24)]
    public string Direction { get; set; } = "Promoted";

    public long PointsAtChange { get; set; }

    [MaxLength(500)]
    public string Reason { get; set; } = string.Empty;

    public DateTime ChangedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SqlGamificationConfig
{
    [Key, MaxLength(32)]
    public string ConfigKey { get; set; } = "DEFAULT";

    public bool EnableDemotion { get; set; } = false;

    [MaxLength(48)]
    public string DemotionFloorLevelKey { get; set; } = "BEGINNER";

    public bool PreserveBadgesOnDemotion { get; set; } = true;
    public int ContentMinutesPerPointBlock { get; set; } = 10;
    public int PointsPerContentBlock { get; set; } = 5;
    public double ExamScorePointMultiplier { get; set; } = 0.5;
    public int MinPracticeScorePercentageForPoints { get; set; } = 30;

    [MaxLength(64)]
    public string? UpdatedBy { get; set; }

    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

// =========================================================================
// COURSES HIERARCHY, COLLABORATIVE TEACHER ASSIGNMENTS & AUDITS
// =========================================================================

public sealed class SqlCourseCatalog
{
    [Key, MaxLength(64)]
    public string CourseId { get; set; } = string.Empty;

    [MaxLength(250)]
    public string Title { get; set; } = string.Empty;

    [MaxLength(64)]
    public string CreatedBy { get; set; } = string.Empty;

    [MaxLength(32)]
    public string Status { get; set; } = "Draft";

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SqlCourseSectionNode
{
    [Key, MaxLength(64)]
    public string Id { get; set; } = string.Empty;

    [MaxLength(64)]
    public string CourseId { get; set; } = string.Empty;

    [MaxLength(250)]
    public string Title { get; set; } = string.Empty;

    public int OrderIndex { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SqlCourseChapterNode
{
    [Key, MaxLength(64)]
    public string Id { get; set; } = string.Empty;

    [MaxLength(64)]
    public string CourseId { get; set; } = string.Empty;

    [MaxLength(64)]
    public string SectionId { get; set; } = string.Empty;

    [MaxLength(250)]
    public string Title { get; set; } = string.Empty;

    [MaxLength(1000)]
    public string? Description { get; set; }

    public int OrderIndex { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SqlCourseContentNode
{
    [Key, MaxLength(128)]
    public string ItemId { get; set; } = string.Empty;

    [MaxLength(64)]
    public string CourseId { get; set; } = string.Empty;

    [MaxLength(64)]
    public string SectionId { get; set; } = string.Empty;

    [MaxLength(64)]
    public string ChapterId { get; set; } = string.Empty;

    [MaxLength(250)]
    public string Title { get; set; } = string.Empty;

    [MaxLength(32)]
    public string ContentType { get; set; } = "Document";

    [MaxLength(64)]
    public string? AssessmentId { get; set; }

    public int DurationSeconds { get; set; }
    public int OrderIndex { get; set; }
    public bool IsDeleted { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SqlCourseTeacherAssignment
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(64)]
    public string CourseId { get; set; } = string.Empty;

    [MaxLength(64)]
    public string TeacherUserId { get; set; } = string.Empty;

    [MaxLength(64)]
    public string AssignedByUserId { get; set; } = string.Empty;

    public bool CanManageSections { get; set; } = true;
    public bool CanManageChapters { get; set; } = true;
    public bool CanManageContent { get; set; } = true;
    public bool CanManageAssessments { get; set; } = true;
    public bool CanEditSettings { get; set; } = false;
    public bool IsActive { get; set; } = true;
    public DateTime AssignedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? RevokedAtUtc { get; set; }
}

public sealed class SqlSeriesTeacherAssignment
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(64)]
    public string SeriesId { get; set; } = string.Empty;

    [MaxLength(64)]
    public string TeacherUserId { get; set; } = string.Empty;

    [MaxLength(64)]
    public string AssignedByUserId { get; set; } = string.Empty;

    public bool CanManageExams { get; set; } = true;
    public bool CanManageMaterials { get; set; } = true;
    public bool CanEditSettings { get; set; } = false;
    public bool IsActive { get; set; } = true;
    public DateTime AssignedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? RevokedAtUtc { get; set; }
}

public sealed class SqlTeacherAssignmentHistory
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(24)]
    public string TargetType { get; set; } = "Course"; // Course | ExamSeries

    [MaxLength(64)]
    public string TargetId { get; set; } = string.Empty;

    [MaxLength(64)]
    public string TeacherUserId { get; set; } = string.Empty;

    [MaxLength(64)]
    public string ActorUserId { get; set; } = string.Empty;

    [MaxLength(32)]
    public string Action { get; set; } = "Assigned"; // Assigned | PermissionsUpdated | Removed

    public string PermissionsJson { get; set; } = "{}";

    [MaxLength(500)]
    public string? Note { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

// =========================================================================
// QUESTION BANK BULK IMPORT & RESPONSE SHEET LOGS
// =========================================================================

public sealed class SqlQuestionImportJobLog
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(80)]
    public string JobId { get; set; } = string.Empty;

    [MaxLength(64)]
    public string UploadedBy { get; set; } = string.Empty;

    [MaxLength(260)]
    public string FileName { get; set; } = string.Empty;

    [MaxLength(16)]
    public string FileFormat { get; set; } = "csv";

    public int TotalDetected { get; set; }
    public int ValidCount { get; set; }
    public int InvalidCount { get; set; }
    public int DuplicateCount { get; set; }
    public int MissingTranslationCount { get; set; }

    [MaxLength(32)]
    public string Status { get; set; } = "Queued"; // Queued | Processing | Completed | Failed

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAtUtc { get; set; }
}

public sealed class SqlResponseSheetDownloadLog
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(80)]
    public string ResultId { get; set; } = string.Empty;

    [MaxLength(64)]
    public string ExamId { get; set; } = string.Empty;

    [MaxLength(64)]
    public string UserId { get; set; } = string.Empty;

    public bool IncludedExplanations { get; set; } = true;
    public DateTime DownloadedAtUtc { get; set; } = DateTime.UtcNow;
}
