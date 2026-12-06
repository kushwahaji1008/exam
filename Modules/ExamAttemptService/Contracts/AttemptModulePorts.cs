using ExamAttemptService.Models;
using ExamPlatform.BuildingBlocks.Abstractions;

namespace ExamAttemptService.Services
{
    public interface IAttemptExamProvider
    {
        Task<AttemptExamMetadata?> GetExamMetadataAsync(string examId);
        Task<List<AttemptQuestionDto>> GetSanitizedQuestionsAsync(IReadOnlyList<string> questionIds);
        Task<List<AttemptQuestionDto>> GetSanitizedQuestionsForExamAsync(string examId, IReadOnlyList<string> questionIds) =>
            GetSanitizedQuestionsAsync(questionIds);
        Task<bool> HasExamPurchaseAccessAsync(string examId, string studentId) => Task.FromResult(true);
        Task<string> GetStudentPreferredLanguageAsync(string studentId, CancellationToken ct = default) => Task.FromResult("en");
    }

    public interface IAttemptSubmittedHandler
    {
        Task OnAttemptSubmittedAsync(string attemptId);
    }

    public interface IAttemptReopenedHandler
    {
        Task OnAttemptReopenedAsync(string attemptId);
    }

    public sealed record AttemptSubmittedIntegrationEvent(
        string AttemptId,
        string ExamId,
        string StudentId,
        bool AutoSubmitted,
        DateTime SubmittedAtUtc) : IntegrationEventBase;
}
