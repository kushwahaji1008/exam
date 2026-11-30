using ExamAttemptService.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ExamPlatform.HostComposition.Workers;

/// <summary>
/// Periodically auto-submits or expires overdue active exam attempts on authoritative server UTC deadlines.
/// </summary>
public sealed class AttemptExpirationWorker : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(15);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<AttemptExpirationWorker> _logger;

    public AttemptExpirationWorker(
        IServiceScopeFactory scopeFactory,
        ILogger<AttemptExpirationWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(SweepInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var attempts = scope.ServiceProvider.GetRequiredService<AttemptManagementService>();
                var expired = await attempts.ProcessExpiredAttemptsAsync(stoppingToken).ConfigureAwait(false);
                if (expired > 0)
                {
                    _logger.LogInformation("AttemptExpirationWorker processed {Count} overdue attempt(s).", expired);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "AttemptExpirationWorker sweep failed.");
            }

            try
            {
                await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
