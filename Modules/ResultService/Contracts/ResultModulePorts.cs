using ResultService.Models;

namespace ResultService.Services
{
    public interface IAttemptEvaluationSource
    {
        Task<EvaluationInputData?> LoadEvaluationDataAsync(string attemptId);
        Task<List<string>> GetEvaluableAttemptIdsForExamAsync(string examId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new List<string>());
        Task UpdateEvaluatedAttemptAsync(
            string attemptId,
            double score,
            double percentage,
            bool passed,
            IReadOnlyList<QuestionGrade> breakdown);
        Task NotifyResultPublishedAsync(
            string userId,
            string examId,
            double score,
            double maxScore,
            bool passed);
    }

    public interface ICertificateAccessResolver
    {
        Task<bool> CanTeacherManageExamAsync(string teacherUserId, string examId, CancellationToken cancellationToken = default);
        Task<List<string>> GetTeacherManagedExamIdsAsync(string teacherUserId, CancellationToken cancellationToken = default);
    }
}
