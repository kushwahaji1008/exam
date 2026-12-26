using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using Microsoft.EntityFrameworkCore;

namespace PlatformEngagementService.Services;

/// <summary>
/// Persists legitimate authenticated application activity events for live monitoring & audit reporting.
/// </summary>
public sealed class ActivityEventRecorderService : IActivityEventRecorder
{
    private readonly IDbContextFactory<PlatformRelationalDbContext> _dbFactory;
    private readonly ILogger<ActivityEventRecorderService>? _logger;

    public ActivityEventRecorderService(
        IDbContextFactory<PlatformRelationalDbContext> dbFactory,
        ILogger<ActivityEventRecorderService>? logger = null)
    {
        _dbFactory = dbFactory;
        _logger = logger;
    }

    public async Task RecordAsync(
        string userId,
        string role,
        string eventType,
        string? route = null,
        string? description = null,
        string? sessionId = null,
        string? ipAddress = null,
        string? metadataJson = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(eventType))
            return;

        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            db.ActivityEvents.Add(new SqlActivityEvent
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                SessionId = sessionId,
                Role = string.IsNullOrWhiteSpace(role) ? "Student" : role,
                EventType = eventType,
                Route = route,
                Description = description,
                IpAddress = ipAddress,
                MetadataJson = metadataJson,
                OccurredAtUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Non-fatal activity event persistence failure for {UserId} ({EventType}).", userId, eventType);
        }
    }
}
