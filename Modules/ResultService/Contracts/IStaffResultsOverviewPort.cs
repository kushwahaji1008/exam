using ResultService.Models;

namespace ResultService.Services
{
    public sealed class StaffExamResultSummaryDto
    {
        public string ExamId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string CourseId { get; set; } = string.Empty;
        public string ThumbnailUrl { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public string CreatedBy { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; }
        public DateTime? ScheduledStartTime { get; set; }
        public bool HasAnswerKey { get; set; }
        public int AnswerKeyCount { get; set; }
        public int TotalQuestions { get; set; }
        public double TotalMarks { get; set; }
        public double PassingMarks { get; set; }
        public int TotalAttempts { get; set; }
        public int CompletedAttempts { get; set; }
        public int InProgressAttempts { get; set; }
        public int EvaluatedCount { get; set; }
        public int AwaitingEvaluationCount { get; set; }
        public int PublishedCount { get; set; }
        public int PassedCount { get; set; }
        public double AveragePercentage { get; set; }
        public double HighestScore { get; set; }
        public DateTime? LatestAttemptAt { get; set; }
    }

    public sealed class StaffExamStudentSubmissionDto
    {
        public string AttemptId { get; set; } = string.Empty;
        public string ExamId { get; set; } = string.Empty;
        public string UserId { get; set; } = string.Empty;
        public string StudentName { get; set; } = string.Empty;
        public string StudentEmail { get; set; } = string.Empty;
        public string? ProfilePicture { get; set; }
        public string AttemptStatus { get; set; } = string.Empty;
        public DateTime AttemptStartedAt { get; set; }
        public DateTime? AttemptSubmittedAt { get; set; }
        public int TimeSpentMinutes { get; set; }
        public int TotalQuestions { get; set; }
        public int AnsweredCount { get; set; }
        public string? ResultId { get; set; }
        public ResultStatus? ResultStatus { get; set; }
        public bool IsAwaitingAnswerKey { get; set; }
        public double? TotalScore { get; set; }
        public double? MaxScore { get; set; }
        public double? PassingScore { get; set; }
        public double? Percentage { get; set; }
        public bool? IsPassed { get; set; }
        public int? Rank { get; set; }
        public DateTime? CalculatedAt { get; set; }
        public DateTime? PublishedAt { get; set; }
        public string? CertificateId { get; set; }
        public string? CertificateVerificationCode { get; set; }
    }

    public sealed class StaffExamSubmissionsResponseDto
    {
        public StaffExamResultSummaryDto Exam { get; set; } = new();
        public List<StaffExamStudentSubmissionDto> Submissions { get; set; } = new();
    }

    public interface IStaffResultsOverviewPort
    {
        Task<List<StaffExamResultSummaryDto>> GetStaffExamResultSummariesAsync(
            string callerUserId,
            bool isAdmin,
            CancellationToken cancellationToken = default);

        Task<bool> CanTeacherAccessExamAsync(
            string examId,
            string callerUserId,
            CancellationToken cancellationToken = default);

        Task<StaffExamSubmissionsResponseDto?> GetExamStudentSubmissionsAsync(
            string examId,
            CancellationToken cancellationToken = default);

        Task<List<StaffExamResultSummaryDto>> GetStaffExamResultSummariesScopedAsync(
            string callerUserId,
            string? callerRole,
            CancellationToken cancellationToken = default) =>
            GetStaffExamResultSummariesAsync(
                callerUserId,
                string.Equals(callerRole, "Admin", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(callerRole, "SuperAdmin", StringComparison.OrdinalIgnoreCase),
                cancellationToken);

        Task<bool> CanStaffAccessExamAsync(
            string examId,
            string callerUserId,
            string? callerRole,
            CancellationToken cancellationToken = default) =>
            CanTeacherAccessExamAsync(examId, callerUserId, cancellationToken);
    }
}
