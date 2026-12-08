using PlatformEngagementService.Models;

namespace PlatformEngagementService.Contracts;

public sealed record CatalogCourseSummary(
    string CourseId,
    string Title,
    string Category,
    string CreatedBy,
    bool IsPublished,
    decimal Price,
    decimal DiscountPrice,
    int TotalCurriculumItems,
    List<string> CurriculumItemIds);

public sealed record CatalogSeriesSummary(
    string SeriesId,
    string Title,
    string CreatedBy,
    bool IsPublished,
    bool IsArchived,
    int ExamCount,
    int MaterialsCount,
    List<string> ExamIds);

public sealed record CatalogExamSummary(
    string ExamId,
    string Title,
    string CreatedBy,
    string CourseId,
    string ExamSeriesId,
    string Status,
    double TotalMarks,
    double PassingMarks);

public sealed record CatalogEnrollmentRecord(
    string UserId,
    string TargetId, // CourseId or SeriesId
    string Kind,     // Course | ExamSeries
    DateTime EnrolledAtUtc);

public sealed record CatalogAttemptRecord(
    string AttemptId,
    string ExamId,
    string UserId,
    string Status,
    DateTime StartedAtUtc,
    DateTime? SubmittedAtUtc);

public sealed record CatalogResultRecord(
    string ExamId,
    string UserId,
    double TotalScore,
    double MaxScore,
    double Percentage,
    bool IsPassed,
    string Status);

public sealed record CatalogAnalyticsSnapshot(
    List<CatalogCourseSummary> Courses,
    List<CatalogSeriesSummary> Series,
    List<CatalogExamSummary> Exams,
    List<CatalogEnrollmentRecord> Enrollments,
    List<CatalogAttemptRecord> Attempts,
    List<CatalogResultRecord> Results,
    Dictionary<string, int>? AssessmentsByCourse = null);

public sealed record MongoHealthSummary(
    bool Reachable,
    long UsersCount,
    long CoursesCount,
    long ExamSeriesCount,
    long ExamsCount,
    long QuestionsCount,
    long AttemptsCount,
    long ResultsCount,
    double PingLatencyMs);

public interface IEngagementDirectoryAndCatalogPort
{
    Task<Dictionary<string, ConnectionUserSummaryDto>> GetUsersByIdsAsync(
        IEnumerable<string> userIds,
        CancellationToken ct = default);

    Task<List<ConnectionUserSummaryDto>> SearchUsersByRoleAsync(
        string role,
        string? search,
        int limit = 50,
        CancellationToken ct = default);

    Task<(long TotalStudents, long TotalTeachers, long TotalAdmins, long TotalSuperAdmins)> GetRoleCountsAsync(
        CancellationToken ct = default);

    Task<CatalogAnalyticsSnapshot> GetCatalogAnalyticsSnapshotAsync(CancellationToken ct = default);

    Task<CatalogCourseSummary?> GetCourseSummaryAsync(string courseId, CancellationToken ct = default);

    Task<List<CatalogCourseSummary>> GetStudentEnrolledCourseSummariesAsync(
        string userId,
        IEnumerable<string>? additionalCourseIds = null,
        CancellationToken ct = default);

    Task<MongoHealthSummary> GetMongoHealthSummaryAsync(CancellationToken ct = default);
}
