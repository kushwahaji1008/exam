using System.Diagnostics;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Persistence;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;

namespace ExamPlatform.HostComposition.Workers;

/// <summary>
/// Periodically persists real HTTP traffic buckets, anomaly security alerts, and OS/DB system health samples,
/// and enforces configurable retention policies from SecurityPolicy.
/// </summary>
public sealed class MonitoringAggregationWorker : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ITrafficTelemetryStore _traffic;
    private readonly ISystemHealthProvider _health;
    private readonly ILogger<MonitoringAggregationWorker> _logger;
    private DateTime _lastRetentionSweepUtc = DateTime.MinValue;

    public MonitoringAggregationWorker(
        IServiceProvider serviceProvider,
        ITrafficTelemetryStore traffic,
        ISystemHealthProvider health,
        ILogger<MonitoringAggregationWorker> logger)
    {
        _serviceProvider = serviceProvider;
        _traffic = traffic;
        _health = health;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Warm initial CPU sample safely
        _ = _health.CaptureMetrics();

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(60));
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await RunCycleAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Non-fatal error in MonitoringAggregationWorker cycle.");
            }
        }
    }

    public async Task RunCycleAsync(CancellationToken ct = default)
    {
        using var scope = _serviceProvider.CreateScope();
        var dbFactory = scope.ServiceProvider.GetService<IDbContextFactory<PlatformRelationalDbContext>>();
        var alertSink = scope.ServiceProvider.GetService<ISecurityAlertSink>();
        var mongoClient = scope.ServiceProvider.GetService<IMongoClient>();
        var cache = scope.ServiceProvider.GetService<IPlatformCache>();
        var jobQueue = scope.ServiceProvider.GetService<MongoBackgroundJobQueue>();
        var policyProvider = scope.ServiceProvider.GetService<ISecurityPolicyProvider>();

        // 1. Drain pending anomaly alerts
        var pendingAlerts = _traffic.DrainPendingAlerts();
        if (alertSink != null && pendingAlerts.Count > 0)
        {
            foreach (var alert in pendingAlerts)
                await alertSink.RaiseAlertAsync(alert, ct).ConfigureAwait(false);
        }

        if (dbFactory == null) return;
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        // 2. Flush pending 1-minute traffic buckets
        var buckets = _traffic.DrainPendingBuckets();
        if (buckets.Count > 0)
        {
            foreach (var b in buckets)
            {
                var existing = await db.TrafficBuckets.FirstOrDefaultAsync(t =>
                    t.BucketStartUtc == b.BucketStartUtc &&
                    t.HttpMethod == b.HttpMethod &&
                    t.Endpoint == b.Endpoint, ct).ConfigureAwait(false);

                if (existing == null)
                {
                    db.TrafficBuckets.Add(new SqlTrafficBucket
                    {
                        Id = Guid.NewGuid(),
                        BucketStartUtc = b.BucketStartUtc,
                        HttpMethod = b.HttpMethod,
                        Endpoint = b.Endpoint,
                        RequestCount = b.RequestCount,
                        Error4xxCount = b.Error4xxCount,
                        Error5xxCount = b.Error5xxCount,
                        RateLimitCount = b.RateLimitCount,
                        SlowRequestCount = b.SlowRequestCount,
                        TotalDurationMs = b.TotalDurationMs,
                        MaxDurationMs = b.MaxDurationMs,
                        BytesIn = b.BytesIn,
                        BytesOut = b.BytesOut
                    });
                }
                else
                {
                    existing.RequestCount += b.RequestCount;
                    existing.Error4xxCount += b.Error4xxCount;
                    existing.Error5xxCount += b.Error5xxCount;
                    existing.RateLimitCount += b.RateLimitCount;
                    existing.SlowRequestCount += b.SlowRequestCount;
                    existing.TotalDurationMs += b.TotalDurationMs;
                    existing.MaxDurationMs = Math.Max(existing.MaxDurationMs, b.MaxDurationMs);
                    existing.BytesIn += b.BytesIn;
                    existing.BytesOut += b.BytesOut;
                }
            }
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        // 3. Persist real system health sample
        var os = _health.CaptureMetrics();
        var liveSnap = _traffic.GetLiveSnapshot(1);

        bool mongoOk = false;
        double mongoPing = 0;
        if (mongoClient != null)
        {
            var msw = Stopwatch.StartNew();
            try
            {
                await mongoClient.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1), cancellationToken: ct).ConfigureAwait(false);
                mongoOk = true;
            }
            catch { mongoOk = false; }
            msw.Stop();
            mongoPing = Math.Round(msw.Elapsed.TotalMilliseconds, 2);
        }

        var ssw = Stopwatch.StartNew();
        bool sqlOk = await db.Database.CanConnectAsync(ct).ConfigureAwait(false);
        ssw.Stop();

        var activeThreshold = DateTime.UtcNow.AddSeconds(-90);
        var onlineUsers = await db.UserLivePresences.CountAsync(p => p.IsTabActive && p.LastHeartbeatAtUtc >= activeThreshold, ct).ConfigureAwait(false);
        var activeSessions = await db.UserSessions.CountAsync(s => s.IsActive && s.ExpiresAtUtc > DateTime.UtcNow, ct).ConfigureAwait(false);

        long pendingJobs = 0, deadLetters = 0;
        if (jobQueue != null)
        {
            try
            {
                var pendingFilter = Builders<OutboxMessage>.Filter.In(
                    j => j.Status,
                    new[] { OutboxMessageStatus.Pending, OutboxMessageStatus.Processing });
                pendingJobs = await jobQueue.Jobs.CountDocumentsAsync(pendingFilter, cancellationToken: ct).ConfigureAwait(false);
                deadLetters = await jobQueue.Database
                    .GetCollection<DeadLetterOutboxMessage>(MongoOutboxProcessor.DefaultDeadLetterCollection)
                    .CountDocumentsAsync(Builders<DeadLetterOutboxMessage>.Filter.Empty, cancellationToken: ct).ConfigureAwait(false);
            }
            catch { }
        }

        db.SystemHealthSamples.Add(new SqlSystemHealthSample
        {
            Id = Guid.NewGuid(),
            CapturedAtUtc = os.CapturedAtUtc,
            CpuUsagePct = os.CpuUsagePct,
            MemoryUsedMb = os.MemoryWorkingSetMb,
            MemoryTotalMb = os.MemoryTotalSystemMb,
            DiskUsedGb = os.DiskUsedGb,
            DiskTotalGb = os.DiskTotalGb,
            ActiveSessions = activeSessions,
            OnlineUsers = onlineUsers,
            Rps = liveSnap.RequestsPerSecond,
            AvgLatencyMs = liveSnap.AvgResponseTimeMs,
            MongoReachable = mongoOk,
            MongoPingMs = mongoPing,
            SqlReachable = sqlOk,
            SqlPingMs = Math.Round(ssw.Elapsed.TotalMilliseconds, 2),
            RedisConnected = cache?.GetStats().RedisAvailable ?? false,
            PendingJobs = pendingJobs,
            DeadLetterCount = deadLetters
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        // 4. Periodic retention sweep (once every 6 hours)
        if (DateTime.UtcNow - _lastRetentionSweepUtc > TimeSpan.FromHours(6))
        {
            _lastRetentionSweepUtc = DateTime.UtcNow;
            var policy = policyProvider != null ? await policyProvider.GetPolicyAsync(ct).ConfigureAwait(false) : null;
            var trafficCutoff = DateTime.UtcNow.AddDays(-(policy?.TrafficRetentionDays ?? 90));
            var activityCutoff = DateTime.UtcNow.AddDays(-(policy?.ActivityRetentionDays ?? 180));
            var healthCutoff = DateTime.UtcNow.AddDays(-Math.Min(30, policy?.TrafficRetentionDays ?? 30));

            await db.TrafficBuckets.Where(t => t.BucketStartUtc < trafficCutoff).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await db.ActivityEvents.Where(e => e.OccurredAtUtc < activityCutoff).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await db.SystemHealthSamples.Where(s => s.CapturedAtUtc < healthCutoff).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }
    }
}
