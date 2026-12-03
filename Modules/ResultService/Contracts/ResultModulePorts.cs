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

    public sealed record LeaderboardUserInfo(string FullName, string? ProfilePicture);
    public sealed record LeaderboardExamInfo(string ExamId, string Title, string? ThumbnailUrl, string? CourseId);

    public interface IResultDisplayLookup
    {
        Task<Dictionary<string, LeaderboardUserInfo>> GetUsersAsync(
            IEnumerable<string> userIds,
            CancellationToken cancellationToken = default);

        Task<Dictionary<string, LeaderboardExamInfo>> GetExamsAsync(
            IEnumerable<string> examIds,
            CancellationToken cancellationToken = default);
    }
}
