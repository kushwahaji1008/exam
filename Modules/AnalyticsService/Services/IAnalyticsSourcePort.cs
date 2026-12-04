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

public sealed record AdvancedSectionAnalyticsItem(
    string SectionId,
    string SectionTitle,
    int OrderIndex,
    int QuestionCount,
    double MaxSectionMarks,
    int AttemptedAnswers,
    int CorrectAnswers,
    int WrongAnswers,
    int UnattemptedCount,
    double AccuracyPercentage,
    double AverageMarksEarned,
    double TotalNegativeDeductions);

public sealed record AdvancedQuestionAnalyticsItem(
    string QuestionId,
    string DisplayQuestionId,
    string SectionTitle,
    int Appearances,
    int CorrectCount,
    int WrongCount,
    int SkippedCount,
    double AccuracyPercentage,
    double SkipRatePercentage,
    double NegativeDeductions);

public sealed record ExamProctoringAnalyticsSummary(
    int TotalSessions,
    int FlaggedSessions,
    int SuspendedSessions,
    int TotalViolations,
    double AverageRiskScore,
    Dictionary<string, int> ViolationsByType);

public sealed record AdvancedExamAnalyticsSnapshot(
    string ExamId,
    string ExamTitle,
    string CreatedBy,
    int QuestionCount,
    double TotalMarks,
    double PassingMarks,
    long TotalAttempts,
    long InProgressAttempts,
    long CompletedAttempts,
    long DroppedAttempts,
    long EvaluatedResults,
    long PassedCount,
    long FailedCount,
    double PassRatePercentage,
    double CompletionRatePercentage,
    double DropoutRatePercentage,
    double AverageScore,
    double HighestScore,
    double LowestScore,
    double AveragePercentage,
    double MedianPercentage,
    double AverageCompletionTimeMinutes,
    int[] ScoreDistributionBuckets,
    List<AdvancedSectionAnalyticsItem> SectionBreakdown,
    List<AdvancedQuestionAnalyticsItem> QuestionBreakdown,
    ExamProctoringAnalyticsSummary Proctoring);

public sealed record AnalyticsCourseMetricItem(
    string CourseId,
    string Title,
    string Status,
    long Enrollments,
    decimal RevenueCoins,
    int LinkedExamCount);

public sealed record AnalyticsSeriesMetricItem(
    string SeriesId,
    string Title,
    bool IsPublished,
    long Enrollments,
    decimal RevenueCoins,
    int ExamCount);

public sealed record AnalyticsExamSummaryItem(
    string ExamId,
    string Title,
    string Status,
    long TotalAttempts,
    long CompletedAttempts,
    long EvaluatedCount,
    long PassedCount,
    double PassRatePercentage,
    double AveragePercentage,
    double AverageCompletionMinutes,
    int ProctoringAlerts);

public sealed record DailyActivityPoint(
    string Date,
    long Attempts,
    long Completed,
    long Enrollments,
    decimal RevenueCoins);

public sealed record TeacherAdvancedAnalyticsSnapshot(
    string TeacherId,
    long TotalCourses,
    long PublishedCourses,
    long TotalSeries,
    long TotalExams,
    long ActiveExams,
    long TotalEnrollments,
    decimal TotalRevenueCoins,
    long TotalAttempts,
    long EvaluatedResults,
    double OverallPassRatePercentage,
    double AverageScorePercentage,
    long CertificatesIssued,
    long TotalProctoringAlerts,
    List<AnalyticsCourseMetricItem> Courses,
    List<AnalyticsSeriesMetricItem> Series,
    List<AnalyticsExamSummaryItem> Exams,
    List<DailyActivityPoint> Trend14Days);

public sealed record TeacherPerformanceSummaryItem(
    string TeacherId,
    string TeacherName,
    long CoursesCount,
    long ExamsCount,
    long TotalAttempts,
    double AveragePassRatePercentage);

public sealed record AdminAdvancedAnalyticsSnapshot(
    long TotalUsers,
    long StudentsCount,
    long TeachersCount,
    long AdminsCount,
    long NewUsersLast7Days,
    long ActiveToday,
    long TotalCourses,
    long PublishedCourses,
    long TotalSeries,
    long TotalExams,
    long ActiveExams,
    long TotalQuestions,
    long TotalEnrollments,
    decimal CourseRevenueCoins,
    decimal SeriesRevenueCoins,
    decimal TotalWalletCredits,
    decimal TotalWalletDebits,
    long CertificatesIssued,
    long TotalAttempts,
    long InProgressAttempts,
    long SubmittedAttempts,
    long EvaluatedResults,
    long DroppedAttempts,
    double OverallPassRatePercentage,
    double AverageScorePercentage,
    int TotalProctoringSessions,
    int FlaggedProctoringSessions,
    int TotalProctoringViolations,
    Dictionary<string, int> TopViolationTypes,
    List<AnalyticsCourseMetricItem> TopCourses,
    List<AnalyticsSeriesMetricItem> TopSeries,
    List<AnalyticsExamSummaryItem> TopExams,
    List<TeacherPerformanceSummaryItem> TeacherBreakdown,
    List<DailyActivityPoint> Trend14Days);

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

    Task<bool> CanTeacherAccessExamAsync(string examId, string userId, CancellationToken ct = default) =>
        Task.FromResult(true);

    Task<AdvancedExamAnalyticsSnapshot?> GetAdvancedExamAnalyticsAsync(string examId, CancellationToken ct = default) =>
        Task.FromResult<AdvancedExamAnalyticsSnapshot?>(null);

    Task<TeacherAdvancedAnalyticsSnapshot> GetTeacherAdvancedAnalyticsAsync(string teacherUserId, CancellationToken ct = default) =>
        Task.FromResult(new TeacherAdvancedAnalyticsSnapshot(
            teacherUserId, 0, 0, 0, 0, 0, 0, 0m, 0, 0, 0, 0, 0, 0,
            new List<AnalyticsCourseMetricItem>(),
            new List<AnalyticsSeriesMetricItem>(),
            new List<AnalyticsExamSummaryItem>(),
            new List<DailyActivityPoint>()));

    Task<AdminAdvancedAnalyticsSnapshot> GetAdminAdvancedAnalyticsAsync(CancellationToken ct = default) =>
        Task.FromResult(new AdminAdvancedAnalyticsSnapshot(
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0m, 0m, 0m, 0m, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, new Dictionary<string, int>(),
            new List<AnalyticsCourseMetricItem>(),
            new List<AnalyticsSeriesMetricItem>(),
            new List<AnalyticsExamSummaryItem>(),
            new List<TeacherPerformanceSummaryItem>(),
            new List<DailyActivityPoint>()));
}
