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
