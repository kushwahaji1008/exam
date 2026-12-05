using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace PlatformEngagementService.Services;

public sealed class PresenceAndLeaderboardWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<PresenceAndLeaderboardWorker> _logger;

    public PresenceAndLeaderboardWorker(
        IServiceScopeFactory scopeFactory,
        ILogger<PresenceAndLeaderboardWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var monitoring = scope.ServiceProvider.GetRequiredService<PresenceAndMonitoringService>();
                var cleaned = await monitoring.CleanupExpiredPresenceAndIdleStudySessionsAsync(stoppingToken);
                if (cleaned > 0)
                {
                    _logger.LogDebug("Expired {Count} inactive presence/study sessions", cleaned);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "PresenceAndLeaderboardWorker iteration failed");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
