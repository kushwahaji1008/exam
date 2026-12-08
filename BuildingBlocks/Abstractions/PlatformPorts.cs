namespace ExamPlatform.BuildingBlocks.Abstractions;

/// <summary>
/// Cross-module staff isolation contract enforcing Teacher own-resource scope
/// and Admin connected-teacher scope across Exams, Attempts, Results, Proctoring, and Analytics.
/// </summary>
public interface IStaffScopeAuthorizationPort
{
    Task<bool> CanAccessExamAsync(
        string examId,
        string? callerUserId,
        string? callerRole,
        CancellationToken cancellationToken = default);

    Task<bool> CanAccessCreatorAsync(
        string? creatorUserId,
        string? callerUserId,
        string? callerRole,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns null for SuperAdmin (unrestricted), a single-element set for Teacher,
    /// or the Admin's Accepted connected teacher IDs (empty set if none).
    /// </summary>
    Task<HashSet<string>?> GetVisibleTeacherIdsForStaffAsync(
        string? callerUserId,
        string? callerRole,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks whether a caller (Admin/Teacher/SuperAdmin) can manage a Course, optionally checking
    /// a granular permission key ("sections", "chapters", "content", "assessments", "settings").
    /// </summary>
    Task<bool> CanManageCourseAsync(
        string courseId,
        string? callerUserId,
        string? callerRole,
        string? requiredPermission = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks whether a caller (Admin/Teacher/SuperAdmin) can manage an Exam Series, optionally checking
    /// a granular permission key ("exams", "materials", "settings").
    /// </summary>
    Task<bool> CanManageSeriesAsync(
        string seriesId,
        string? callerUserId,
        string? callerRole,
        string? requiredPermission = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns true if SuperAdmin, or if Admin created the Teacher OR holds an Accepted connection with them.
    /// </summary>
    Task<bool> IsTeacherEligibleForAdminAsync(
        string adminUserId,
        string? adminRole,
        string teacherUserId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns eligible Teacher IDs that an Admin (or SuperAdmin) can assign to Courses or Exam Series.
    /// </summary>
    Task<HashSet<string>> GetEligibleTeacherIdsForAdminAsync(
        string? callerUserId,
        string? callerRole,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Verifies whether a staff caller (Teacher/Admin/SuperAdmin) is permitted to view/manage the target user
    /// within strict tenant/connection/enrollment scope (Admins cannot access other Admins or SuperAdmins).
    /// </summary>
    Task<bool> CanAccessTargetUserAsync(
        string targetUserId,
        string? callerUserId,
        string? callerRole,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(true);
}

public sealed record RecordPlatformActivityCommand(
    string UserId,
    string EventType,
    string SourceModule,
    string SourceEntityId,
    string? CourseId = null,
    string? SeriesId = null,
    int DurationSeconds = 0,
    int QuestionsCount = 0,
    int CorrectCount = 0,
    string? DedupeKey = null);

/// <summary>
/// Cross-module port allowing CourseService, VideoClassesService, ExamAttemptService,
/// ResultService, and ExamService to publish genuine learning events into the Study Tracker & Points Ledger.
/// </summary>
public interface IStudyActivityRecorderPort
{
    Task RecordPlatformActivityAsync(
        RecordPlatformActivityCommand command,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Dispatches real-time SignalR and persistent notifications across modules.
/// </summary>
public interface IRealtimeNotificationDispatcher
{
    Task SendNotificationAsync(
        string userId,
        string title,
        string message,
        string type = "System",
        string? actionUrl = null,
        CancellationToken cancellationToken = default);

    Task BroadcastPresenceEventAsync(
        string eventName,
        object payload,
        CancellationToken cancellationToken = default);
}
