using AuthService.Domain;
using AuthService.Models;
using ExamPlatform.BuildingBlocks.Abstractions;
using MongoDB.Driver;

namespace AuthService.Services;

/// <summary>
/// Issues and verifies short-lived step-up re-authentication tokens (X-Reauth-Token)
/// backed by hashed MongoDB mfa_challenges entries with Purpose = "Reauth".
/// </summary>
public sealed class ReauthenticationService : IReauthenticationVerifier
{
    private readonly MongoDbService _mongoDb;
    private readonly ISecurityPolicyProvider? _policyProvider;

    public ReauthenticationService(MongoDbService mongoDb, ISecurityPolicyProvider? policyProvider = null)
    {
        _mongoDb = mongoDb;
        _policyProvider = policyProvider;
    }

    public async Task<(string Token, DateTime ExpiresAtUtc)> IssueReauthTokenAsync(
        string userId,
        string? ipAddress = null,
        CancellationToken ct = default)
    {
        var minutes = 5;
        if (_policyProvider != null)
        {
            var policy = await _policyProvider.GetPolicyAsync(ct);
            minutes = Math.Clamp(policy.ReauthTokenLifetimeMinutes, 1, 30);
        }

        var rawToken = IdentityDomainRules.GenerateOpaqueToken(32);
        var expires = DateTime.UtcNow.AddMinutes(minutes);

        var doc = new MfaChallengeDocument
        {
            Id = Guid.NewGuid().ToString("N"),
            TokenHash = IdentityDomainRules.HashTokenSha256(rawToken),
            UserId = userId,
            Purpose = "Reauth",
            Method = "StepUp",
            FailedAttempts = 0,
            MaxAttempts = 1,
            ExpiresAtUtc = expires,
            CreatedIp = ipAddress,
            CreatedAtUtc = DateTime.UtcNow
        };
        await _mongoDb.MfaChallenges.InsertOneAsync(doc, cancellationToken: ct);
        return (rawToken, expires);
    }

    public async Task<bool> ValidateReauthTokenAsync(
        string userId,
        string? reauthToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(reauthToken))
            return false;

        var hash = IdentityDomainRules.HashTokenSha256(reauthToken.Trim());
        var now = DateTime.UtcNow;

        return await _mongoDb.MfaChallenges.Find(c =>
            c.TokenHash == hash &&
            c.UserId == userId &&
            c.Purpose == "Reauth" &&
            c.ConsumedAtUtc == null &&
            c.ExpiresAtUtc > now)
            .AnyAsync(cancellationToken);
    }
}
