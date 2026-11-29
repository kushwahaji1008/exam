namespace AuthService.Services;

/// <summary>
/// Port decoupling AuthService referral triggers from WalletService ledger execution.
/// </summary>
public interface IReferralRewardHandler
{
    Task<(bool Success, string Message)> CreditReferralPairAsync(
        string referrerUserId,
        string referrerName,
        string referredUserId,
        string referredName,
        string referredEmail,
        string referralCode);
}
