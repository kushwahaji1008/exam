using ExamPlatform.BuildingBlocks.Abstractions;

namespace WalletService.Services
{
    public interface IWalletReferralService
    {
        Task<(string ReferralCode, bool CanApplyReferralCode, string? ReferredByCode, bool ReferralRewarded)> GetReferralStatusAsync(string userId);
        Task<(bool Success, string Message, string? AppliedCode)> ApplyReferralCodeAsync(string userId, string referralCode);
    }

    public sealed record WalletDebitedIntegrationEvent(
        string UserId,
        decimal Amount,
        string ReferenceId,
        string SourceService,
        string IdempotencyKey,
        DateTime OccurredAtUtc) : IntegrationEventBase;

    public sealed record ReferralRewardedIntegrationEvent(
        string ReferrerUserId,
        string ReferredUserId,
        decimal CoinsEach,
        string ReferralCode,
        DateTime OccurredAtUtc) : IntegrationEventBase;
}
