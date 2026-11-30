namespace AnalyticsService.Services;

public sealed record AdminDashboardSnapshot(
    long TotalUsers,
    long ActiveExams,
    long TotalExams,
    long TotalCourses,
    long TotalAttempts,
    long TotalEnrollments,
    decimal Revenue);

public sealed record StudentDashboardSnapshot(
    long ExamsTaken,
    long ResultsCount,
    double AverageScore,
    long UpcomingExams,
    long EnrolledCourses);

public sealed record InstructorDashboardSnapshot(
    long CoursesCreated,
    long ExamsCreated,
    long TotalStudentsEnrolled);

public sealed record ExamQuestionAccuracyItem(
    string QuestionId,
    int Attempts,
    int Correct,
    double Accuracy);

public sealed record ExamAnalyticsSnapshot(
    string ExamId,
    long TotalAttempts,
    long CompletedAttempts,
    long DroppedAttempts,
    long EvaluatedResults,
    double AverageScore,
    double HighestScore,
    double AveragePercentage,
    double HighestPercentage,
    double LowestPercentage,
    double PassRatePercentage,
    double CompletionRatePercentage,
    double DropoutRatePercentage,
    double AverageCompletionTimeMinutes,
    int[] ScoreDistributionBuckets,
    List<ExamQuestionAccuracyItem> QuestionBreakdown);

public sealed record PlatformOverviewSnapshot(
    long TotalUsers,
    long TotalExams,
    long TotalAttempts,
    long ActiveAttempts);

public sealed record UserActivitySnapshot(
    long TotalRegistrations,
    long ActiveToday);

public sealed record PlatformExamStatsSnapshot(
    long TotalExamsConducted,
    long ActiveExams,
    long CompletedExams);

public sealed record AttemptStatsSnapshot(
    long TotalAttempts,
    long CompletedAttempts);

public sealed record RevenueStatsSnapshot(
    decimal TotalCourseSales,
    decimal TotalWalletCredits,
    long PaidEnrollments);

public sealed record ActivityHeatmapSnapshot(
    long SampleSize,
    int PeakHourUtc,
    Dictionary<int, int> HourlyDistribution);

public sealed record QuestionAnalyticsSnapshot(
    string QuestionId,
    int TotalAppearances,
    int CorrectCount,
    double CorrectRatePercentage,
    double IncorrectRatePercentage,
    string DifficultyLevel,
    Dictionary<string, int> ResponseDistribution,
    double DiscriminationIndex);

public sealed record StudentAnalyticsSnapshot(
    string UserId,
    double TotalScore,
    double AveragePercentage,
    double Percentile,
    double Gpa,
    double CourseCompletionRatePercentage,
    long TotalAttempts,
    int Passed,
    long EnrolledCourses,
    double TotalHours,
    string[] TopTopics,
    string[] WeakTopics);

public sealed record ExamReportSummarySnapshot(
    string ExamId,
    long TotalAttempts,
    int EvaluatedResults,
    double AveragePercentage,
    int PassedCount);

public sealed record PlatformReportSummarySnapshot(
    long TotalUsers,
    long TotalCourses,
    long TotalExams,
    long TotalAttempts,
    long TotalResults);

/// <summary>
/// Port decoupling AnalyticsService from reading peer module MongoDB databases directly.
/// Implemented in the host using server-side MongoDB aggregation pipelines.
/// </summary>
public interface IAnalyticsSourcePort
{
    Task<AdminDashboardSnapshot> GetAdminDashboardAsync(CancellationToken ct = default);
    Task<StudentDashboardSnapshot> GetStudentDashboardAsync(string userId, CancellationToken ct = default);
    Task<InstructorDashboardSnapshot> GetInstructorDashboardAsync(string userId, CancellationToken ct = default);
    Task<ExamAnalyticsSnapshot> GetExamAnalyticsAsync(string examId, CancellationToken ct = default);
    Task<PlatformOverviewSnapshot> GetPlatformOverviewAsync(CancellationToken ct = default);
    Task<UserActivitySnapshot> GetUserActivityAsync(CancellationToken ct = default);
    Task<PlatformExamStatsSnapshot> GetPlatformExamStatsAsync(CancellationToken ct = default);
    Task<AttemptStatsSnapshot> GetAttemptStatsAsync(CancellationToken ct = default);
    Task<RevenueStatsSnapshot> GetRevenueStatsAsync(CancellationToken ct = default);
    Task<ActivityHeatmapSnapshot> GetActivityHeatmapAsync(CancellationToken ct = default);
    Task<QuestionAnalyticsSnapshot> GetQuestionAnalyticsAsync(string questionId, CancellationToken ct = default);
    Task<StudentAnalyticsSnapshot> GetStudentAnalyticsAsync(string userId, CancellationToken ct = default);
    Task<ExamReportSummarySnapshot> GetExamReportSummaryAsync(string examId, CancellationToken ct = default);
    Task<PlatformReportSummarySnapshot> GetPlatformReportSummaryAsync(CancellationToken ct = default);
}
