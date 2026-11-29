using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ExamAttemptService.Services
{
    /// <summary>
    /// Periodically enforces authoritative server deadlines on overdue active attempts
    /// and retries any pending AttemptSubmitted Outbox messages.
    /// </summary>
    public sealed class AttemptExpirationHostedService : BackgroundService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<AttemptExpirationHostedService> _logger;
        private readonly TimeSpan _pollInterval;

        public AttemptExpirationHostedService(
            IServiceScopeFactory scopeFactory,
            ILogger<AttemptExpirationHostedService> logger,
            TimeSpan? pollInterval = null)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
            _pollInterval = pollInterval ?? TimeSpan.FromSeconds(15);
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            using var timer = new PeriodicTimer(_pollInterval);
            while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var attemptService = scope.ServiceProvider.GetRequiredService<AttemptManagementService>();
                    var expired = await attemptService.ProcessExpiredAttemptsAsync(stoppingToken);
                    var retried = await attemptService.ProcessPendingOutboxAsync(stoppingToken);
                    if (expired > 0 || retried > 0)
                    {
                        _logger.LogInformation(
                            "Attempt background sweep processed {ExpiredCount} overdue attempts and {OutboxCount} outbox events.",
                            expired,
                            retried);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "AttemptExpirationHostedService sweep encountered an error.");
                }
            }
        }
    }
}
