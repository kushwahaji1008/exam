using ExamService.Models;

namespace ExamService.Services
{
    public interface IExamAnalyticsProvider
    {
        Task<ExamStatisticsDto> GetExamStatisticsAsync(Exam exam);
        Task<PerformanceMetricsDto> GetPerformanceMetricsAsync(Exam exam);
        Task<CompletionStatsDto> GetCompletionStatsAsync(Exam exam);
        Task<QuestionAnalysisDto> GetQuestionAnalysisAsync(Exam exam);
    }

    public interface IExamQuestionAutomation
    {
        Task<ExamCsvImportResponse> ImportExamCsvAsync(
            string csvContent,
            string createdBy,
            string? examId,
            string? targetSectionTitle,
            bool dryRun,
            bool skipInvalidRows);

        Task<AutoGenerateExamQuestionsResponse> SelectRandomBankQuestionsAsync(
            AutoGenerateExamQuestionsRequest request);

        Task BindExclusiveQuestionsAsync(IEnumerable<string> questionIds, string examId);

        (byte[] Bytes, string ContentType, string FileName) GenerateExamSectionCsvTemplate();
    }
    public interface IExamAnswerKeyEvaluationPort
    {
        Task<ExamAnswerKeyEvaluationSummary> EvaluateExamAttemptsAsync(
            string examId,
            bool publishResults = false,
            CancellationToken cancellationToken = default);
    }

    public sealed record SeriesPracticeSubjectInfo(string Id, string Name, string CategoryId, int QuestionCount);
    public sealed record SeriesPracticeTopicInfo(string Id, string Name, string SubjectId, int QuestionCount);
    public sealed record SeriesPracticeOptionSource(string Id, string Text);
    public sealed record SeriesPracticeSourceQuestion(
        string QuestionId,
        string QuestionText,
        string Type,
        List<SeriesPracticeOptionSource> Options,
        string? CodeSnippet,
        string? ImageUrl,
        string? CorrectAnswer,
        List<string> CorrectOptions,
        string? Explanation);

    public sealed record SeriesPracticeCatalogDto(
        int TotalPracticeQuestions,
        List<SeriesPracticeSubjectInfo> Subjects,
        List<SeriesPracticeTopicInfo> Topics);

    public sealed record SeriesAnalyticsSummaryDto(
        string SeriesId,
        string Title,
        int TotalExams,
        int PublishedExams,
        int MaterialsCount,
        int EnrolledStudents,
        int TotalAttempts,
        int UniqueAttemptingStudents,
        double AverageScorePercentage,
        double ParticipationRatePercentage);

    public interface IExamSeriesAccessAndContentPort
    {
        Task<bool> HasSeriesAccessAsync(string userId, string seriesId, CancellationToken cancellationToken = default);
        Task<int> GetSeriesEnrollmentCountAsync(string seriesId, CancellationToken cancellationToken = default);
        string SignMediaUrl(string rawUrl, string userId);
        bool IsLocalPlatformMedia(string rawUrl);
        Task SyncSeriesCatalogSqlAsync(ExamSeries series, CancellationToken cancellationToken = default);
        Task SyncExamSeriesMappingSqlAsync(Exam exam, CancellationToken cancellationToken = default);
        Task RemoveExamSeriesMappingSqlAsync(string examId, CancellationToken cancellationToken = default);
        Task<SeriesPracticeCatalogDto> GetPracticeCatalogAsync(CancellationToken cancellationToken = default);
        Task<SeriesPracticeCatalogDto> GetPracticeCatalogAsync(
            IEnumerable<string>? allowedCategoryIds,
            IEnumerable<string>? allowedSubjectIds,
            CancellationToken cancellationToken = default) =>
            GetPracticeCatalogAsync(cancellationToken);
        Task<List<SeriesPracticeSourceQuestion>> SelectPracticeQuestionsAsync(
            string? subjectId,
            string? topicId,
            string? difficultyId,
            int count,
            CancellationToken cancellationToken = default);
        Task<List<SeriesPracticeSourceQuestion>> SelectPracticeQuestionsAsync(
            IEnumerable<string>? allowedCategoryIds,
            IEnumerable<string>? allowedSubjectIds,
            IEnumerable<string>? subjectIds,
            IEnumerable<string>? topicIds,
            string? difficultyId,
            int count,
            CancellationToken cancellationToken = default) =>
            SelectPracticeQuestionsAsync(
                subjectIds?.FirstOrDefault(),
                topicIds?.FirstOrDefault(),
                difficultyId,
                count,
                cancellationToken);
        Task<SeriesAnalyticsSummaryDto> GetSeriesAnalyticsAsync(
            ExamSeries series,
            List<Exam> exams,
            CancellationToken cancellationToken = default);
    }
}

namespace ExamService.Controllers.V1
{
    public sealed record ExamQuestionOptionDetail(string Id, string Text);

    public sealed record ExamQuestionDetailDto(
        string Id,
        string QuestionText,
        string Type,
        List<ExamQuestionOptionDetail> Options);

    public interface IExamQuestionDetailResolver
    {
        Task<List<object>> ResolveQuestionsByIdsAsync(IReadOnlyList<string> questionIds);
        Task<List<object>> ResolveQuestionsForExamAsync(string examId, IReadOnlyList<string> orderedQuestionIds) =>
            ResolveQuestionsByIdsAsync(orderedQuestionIds);
        Task<List<ExamQuestionDetailDto>> ResolveQuestionDetailsAsync(IReadOnlyList<string> questionIds) =>
            Task.FromResult(new List<ExamQuestionDetailDto>());
    }
}
