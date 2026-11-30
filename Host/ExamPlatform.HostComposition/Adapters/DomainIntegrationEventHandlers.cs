using AnalyticsService.Services;
using EnrollmentService.Services;
using ExamPlatform.BuildingBlocks.Abstractions;
using Microsoft.Extensions.Logging;
using WalletService.Services;

namespace ExamPlatform.HostComposition.Adapters;

/// <summary>
/// Integration event consumers invoked after durable outbox claims (EnrollmentOutbox / WalletOutbox).
/// Debounces global analytics projection rebuilds so payment/enrollment bursts do not stampede the database.
/// </summary>
public sealed class AnalyticsIntegrationEventHandler :
    IIntegrationEventHandler<EnrollmentActivatedIntegrationEvent>,
    IIntegrationEventHandler<WalletDebitedIntegrationEvent>,
    IIntegrationEventHandler<ReferralRewardedIntegrationEvent>
{
    private readonly AnalyticsManagementService _analytics;
    private readonly IPlatformCache? _cache;
    private readonly ILogger<AnalyticsIntegrationEventHandler> _logger;

    public AnalyticsIntegrationEventHandler(
        AnalyticsManagementService analytics,
        ILogger<AnalyticsIntegrationEventHandler> logger,
        IPlatformCache? cache = null)
    {
        _analytics = analytics;
        _logger = logger;
        _cache = cache;
    }

    public Task HandleAsync(EnrollmentActivatedIntegrationEvent @event, CancellationToken cancellationToken = default) =>
        SafeRefreshAsync($"Enrollment:{@event.ItemType}:{@event.ItemId}", cancellationToken);

    public Task HandleAsync(WalletDebitedIntegrationEvent @event, CancellationToken cancellationToken = default) =>
        SafeRefreshAsync($"WalletDebit:{@event.SourceService}:{@event.ReferenceId}", cancellationToken);

    public Task HandleAsync(ReferralRewardedIntegrationEvent @event, CancellationToken cancellationToken = default) =>
        SafeRefreshAsync($"Referral:{@event.ReferralCode}", cancellationToken);

    private async Task SafeRefreshAsync(string source, CancellationToken cancellationToken)
    {
        try
        {
            if (_cache != null)
            {
                var windowCount = await _cache.IncrementCounterAsync(
                    "analytics:platform:debounce",
                    TimeSpan.FromSeconds(15),
                    cancellationToken).ConfigureAwait(false);
                if (windowCount > 1)
                    return;
            }

            await _analytics.RefreshPlatformProjectionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Non-fatal analytics projection update skipped for {Source}.", source);
        }
    }
}
