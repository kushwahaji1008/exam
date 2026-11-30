namespace ProctoringService.Services
{
    public interface IProctoringAttemptSuspender
    {
        Task SuspendAttemptAsync(string attemptId, string reason);
    }

    public interface IProctoringAttemptVerifier
    {
        Task<(bool Found, bool IsOwner, bool IsActive, string? ExamId)> VerifyAttemptOwnershipAsync(
            string attemptId,
            string studentId);
    }

    public interface IProctoringSnapshotStorage
    {
        Task<(string StorageUrl, string? StorageKey)> SaveSnapshotAsync(
            string sessionId,
            string snapshotId,
            byte[] imageBytes,
            string contentType,
            CancellationToken cancellationToken = default);

        string SignSnapshotUrl(string? rawUrl, string userId);
    }
}
