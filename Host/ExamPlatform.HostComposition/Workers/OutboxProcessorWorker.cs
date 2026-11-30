using ExamAttemptService.Services;
using ExamPlatform.BuildingBlocks.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NotificationService.Services;
using EnrollmentService.Services;
using WalletService.Services;

namespace ExamPlatform.HostComposition.Workers;

/// <summary>
/// Unified event-driven + timer-fallback outbox dispatcher processing module outboxes
/// (AttemptOutbox, NotificationOutbox, EnrollmentOutbox, WalletOutbox) with atomic lease recovery,
/// inbox deduplication (processed_messages), retry backoff, and dead-letter archival.
/// </summary>
public sealed class OutboxProcessorWorker : BackgroundService
{
    private static readonly TimeSpan FallbackPollInterval = TimeSpan.FromSeconds(15);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOutboxWakeupSignal _wakeupSignal;
    private readonly ILogger<OutboxProcessorWorker> _logger;
    private readonly SemaphoreSlim _wakeGate = new(0, 1);

    public OutboxProcessorWorker(
        IServiceScopeFactory scopeFactory,
        IOutboxWakeupSignal wakeupSignal,
        ILogger<OutboxProcessorWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _wakeupSignal = wakeupSignal;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var pumpTask = PumpSignalsAsync(stoppingToken);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await RunSweepAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Unhandled exception during outbox sweep.");
                }

                try
                {
                    await _wakeGate.WaitAsync(FallbackPollInterval, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
        finally
        {
            await pumpTask.ConfigureAwait(false);
        }
    }

    public async Task<int> RunSweepAsync(CancellationToken cancellationToken = default)
    {
        int totalProcessed = 0;
        const int batchSize = 25;

        for (int pass = 0; pass < 4 && !cancellationToken.IsCancellationRequested; pass++)
        {
            using var scope = _scopeFactory.CreateScope();
            var sp = scope.ServiceProvider;

            var attemptResult = await sp.GetRequiredService<AttemptManagementService>()
                .ProcessOutboxDetailedAsync(batchSize, cancellationToken: cancellationToken).ConfigureAwait(false);
            var emailResult = await sp.GetRequiredService<NotificationManagementService>()
                .ProcessEmailOutboxAsync(batchSize, cancellationToken: cancellationToken).ConfigureAwait(false);
            var enrollmentResult = await sp.GetRequiredService<EnrollmentManager>()
                .ProcessOutboxAsync(batchSize, cancellationToken: cancellationToken).ConfigureAwait(false);
            var walletResult = await sp.GetRequiredService<WalletManager>()
                .ProcessOutboxAsync(batchSize, cancellationToken: cancellationToken).ConfigureAwait(false);

            int passClaimed = attemptResult.Claimed + emailResult.Claimed + enrollmentResult.Claimed + walletResult.Claimed;
            totalProcessed += attemptResult.Succeeded + emailResult.Succeeded + enrollmentResult.Succeeded + walletResult.Succeeded;

            bool moreWorkAvailable =
                attemptResult.Claimed >= batchSize ||
                emailResult.Claimed >= batchSize ||
                enrollmentResult.Claimed >= batchSize ||
                walletResult.Claimed >= batchSize;

            if (!moreWorkAvailable || passClaimed == 0)
                break;
        }

        return totalProcessed;
    }

    private async Task PumpSignalsAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var _ in _wakeupSignal.WaitForSignalsAsync("outbox", stoppingToken).ConfigureAwait(false))
            {
                if (_wakeGate.CurrentCount == 0)
                {
                    try { _wakeGate.Release(); } catch (SemaphoreFullException) { }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
