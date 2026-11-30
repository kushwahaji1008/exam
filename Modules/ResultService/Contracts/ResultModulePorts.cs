using ResultService.Models;

namespace ResultService.Services
{
    public interface IAttemptEvaluationSource
    {
        Task<EvaluationInputData?> LoadEvaluationDataAsync(string attemptId);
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
}
