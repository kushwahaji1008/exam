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

public sealed record StudentWeekOption(
    string WeekKey,
    string Label,
    DateTime StartUtc,
    DateTime EndUtc,
    int ExamsCount,
    int PracticeCount,
    double AveragePercentage,
    double AccuracyPercentage,
    double TotalMarksScored,
    double TotalMaxMarks,
    long StudyMinutes);

public sealed record StudentSubjectWeeklyStat(
    string SubjectId,
    string SubjectName,
    int QuestionsTotal,
    int AttemptedCount,
    int CorrectCount,
    int IncorrectCount,
    int UnattemptedCount,
    double MarksScored,
    double MaxMarks,
    double AccuracyPercentage,
    double Percentage,
    int TimeSpentSeconds,
    double AvgSecondsPerQuestion,
    double? PreviousWeekAccuracy,
    double? AccuracyDelta,
    string StrengthStatus);

public sealed record StudentChapterWeeklyStat(
    string ChapterId,
    string ChapterName,
    string SubjectId,
    string SubjectName,
    int QuestionsTotal,
    int AttemptedCount,
    int CorrectCount,
    int IncorrectCount,
    int UnattemptedCount,
    double MarksScored,
    double MaxMarks,
    double AccuracyPercentage,
    int TimeSpentSeconds);

public sealed record StudentTopicWeeklyStat(
    string TopicId,
    string TopicName,
    string SubjectId,
    string SubjectName,
    int QuestionsTotal,
    int AttemptedCount,
    int CorrectCount,
    int IncorrectCount,
    int UnattemptedCount,
    double MarksScored,
    double MaxMarks,
    double AccuracyPercentage,
    int TimeSpentSeconds,
    double AvgSecondsPerQuestion,
    double? PreviousWeekAccuracy,
    double? AccuracyDelta,
    bool NeedsRevision,
    string RevisionReason);

public sealed record StudentWeeklyExamHistoryItem(
    string RecordId,
    string SourceType,
    string Title,
    string Subtitle,
    DateTime DateUtc,
    double MarksScored,
    double MaxMarks,
    double Percentage,
    double AccuracyPercentage,
    int CorrectCount,
    int IncorrectCount,
    int UnattemptedCount,
    int TimeSpentMinutes,
    bool Passed,
    double? Percentile);

public sealed record StudentWeekPerformanceSnapshot(
    string WeekKey,
    string Label,
    DateTime StartUtc,
    DateTime EndUtc,
    int ExamsTaken,
    int AssessmentsTaken,
    int PracticeTestsTaken,
    double MarksScored,
    double MaxMarks,
    double AveragePercentage,
    double AccuracyPercentage,
    int CorrectCount,
    int IncorrectCount,
    int UnattemptedCount,
    int TotalExamMinutes,
    int TotalStudyMinutes,
    double AvgSecondsPerQuestion,
    double? PreviousPercentage,
    double? PercentageDelta,
    double? PreviousAccuracy,
    double? AccuracyDelta,
    double? MarksDelta,
    List<StudentSubjectWeeklyStat> SubjectBreakdown,
    List<StudentChapterWeeklyStat> ChapterBreakdown,
    List<StudentTopicWeeklyStat> TopicBreakdown,
    List<StudentWeeklyExamHistoryItem> ExamHistory,
    List<StudentSubjectWeeklyStat> StrongSubjects,
    List<StudentSubjectWeeklyStat> WeakSubjects,
    List<StudentTopicWeeklyStat> StrongTopics,
    List<StudentTopicWeeklyStat> WeakTopics,
    List<StudentTopicWeeklyStat> TopicsRequiringRevision);

public sealed record StudentTimeByCategoryItem(
    string Key,
    string Name,
    int QuestionsCount,
    int TotalSeconds,
    double AvgSecondsPerQuestion,
    double AccuracyPercentage);

public sealed record StudentTimeManagementSnapshot(
    int TotalExamMinutes,
    int TotalStudyMinutes,
    double AvgSecondsPerQuestion,
    List<StudentTimeByCategoryItem> BySubject,
    List<StudentTimeByCategoryItem> ByTopic);

public sealed record StudentCompleteAnalyticsSnapshot(
    string UserId,
    string FullName,
    double TotalScore,
    double MaxPossibleScore,
    double AveragePercentage,
    double OverallAccuracy,
    double Percentile,
    double Gpa,
    double CourseCompletionRatePercentage,
    int TotalPublishedExams,
    int TotalAssessments,
    int TotalPracticeTests,
    int PassedCount,
    int FailedCount,
    int EnrolledCourses,
    int TotalStudyHours,
    string ActiveWeekKey,
    string? CompareWeekKey,
    List<StudentWeekOption> AvailableWeeks,
    StudentWeekPerformanceSnapshot SelectedWeek,
    StudentWeekPerformanceSnapshot? CompareWeek,
    List<StudentSubjectWeeklyStat> OverallSubjectBreakdown,
    List<StudentChapterWeeklyStat> OverallChapterBreakdown,
    List<StudentTopicWeeklyStat> OverallTopicBreakdown,
    List<StudentWeeklyExamHistoryItem> ExamTrendAndComparison,
    StudentTimeManagementSnapshot TimeManagement,
    List<StudentSubjectWeeklyStat> StrongSubjects,
    List<StudentSubjectWeeklyStat> WeakSubjects,
    List<StudentTopicWeeklyStat> StrongTopics,
    List<StudentTopicWeeklyStat> WeakTopics,
    List<StudentTopicWeeklyStat> TopicsRequiringRevision);

public sealed record StaffStudentWeeklyOverviewItem(
    string UserId,
    string FullName,
    string Email,
    string RollNumber,
    int EnrolledCourses,
    int EnrolledSeries,
    int ExamsTakenThisWeek,
    double WeekAveragePercentage,
    double WeekAccuracyPercentage,
    int StudyMinutesThisWeek,
    double OverallAveragePercentage,
    string? WeakestTopic,
    DateTime? LastActiveUtc);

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

    Task<StudentCompleteAnalyticsSnapshot?> GetStudentCompleteAnalyticsAsync(
        string userId,
        string? weekKey = null,
        string? compareWeekKey = null,
        CancellationToken ct = default) =>
        Task.FromResult<StudentCompleteAnalyticsSnapshot?>(null);

    Task<bool> CanStaffAccessStudentAnalyticsAsync(
        string callerUserId,
        string callerRole,
        string studentUserId,
        CancellationToken ct = default) =>
        Task.FromResult(string.Equals(callerRole, "SuperAdmin", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(callerRole, "Admin", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(callerUserId, studentUserId, StringComparison.Ordinal));

    Task<List<StaffStudentWeeklyOverviewItem>> GetStaffStudentsWeeklyOverviewAsync(
        string callerUserId,
        string callerRole,
        string? weekKey = null,
        CancellationToken ct = default) =>
        Task.FromResult(new List<StaffStudentWeeklyOverviewItem>());
}
