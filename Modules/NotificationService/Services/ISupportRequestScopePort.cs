namespace NotificationService.Services;

public sealed record SupportScopeResolution(
    bool IsUnrestricted,
    bool CanReply,
    HashSet<string> VisibleStudentIds,
    HashSet<string> VisibleTeacherIds,
    HashSet<string> OwnedCourseIds,
    HashSet<string> OwnedSeriesIds,
    HashSet<string> OwnedExamIds);

public sealed record SupportContextOptionItem(string Id, string Title, string? Subtitle = null);

public sealed record SupportContextOptionsDto(
    List<SupportContextOptionItem> Courses,
    List<SupportContextOptionItem> Series,
    List<SupportContextOptionItem> Teachers);

public sealed record SupportUserProfileInfo(
    string UserId,
    string FullName,
    string Email,
    string Role,
    bool IsActive,
    bool IsDeleted);

/// <summary>
/// Cross-module port allowing NotificationService to enforce Student/Teacher/Admin/SuperAdmin
/// help-request visibility, permission checks, and targeted notification routing without coupling
/// to peer module internals.
/// </summary>
public interface ISupportRequestScopePort
{
    Task<SupportUserProfileInfo?> ResolveUserProfileAsync(
        string userId,
        CancellationToken cancellationToken = default);

    Task<SupportScopeResolution> GetStaffScopeAsync(
        string callerUserId,
        string callerRole,
        CancellationToken cancellationToken = default);

    Task<bool> CanTeacherReplyAsync(
        string teacherUserId,
        string? courseId,
        string? examSeriesId,
        CancellationToken cancellationToken = default);

    Task<(List<string> TeacherIds, List<string> AdminIds)> ResolveTicketRecipientsAsync(
        string? studentUserId,
        string? courseId,
        string? examSeriesId,
        string? examId,
        string? assignedTeacherId,
        CancellationToken cancellationToken = default);

    Task<SupportContextOptionsDto> GetContextOptionsAsync(
        string? userId,
        string? role,
        CancellationToken cancellationToken = default);
}
