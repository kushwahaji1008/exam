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
