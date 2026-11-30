using System.Diagnostics;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Common;
using ExamPlatform.BuildingBlocks.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;

namespace ExamPlatform.BuildingBlocks.Observability;

/// <summary>
/// Periodically snapshots MongoDB latency/RS lag, active attempts, Redis cache stats, and outbox/job depths
/// into ExamPlatformTelemetry gauges. Runs only when Observability:CollectorIntervalSeconds > 0 (or non-Development hosts).
/// </summary>
public sealed class PlatformMetricsCollectorService : BackgroundService
{
    private readonly IMongoClient _mongoClient;
    private readonly IPlatformCache _cache;
    private readonly MongoBackgroundJobQueue _jobQueue;
    private readonly IConfiguration _configuration;
    private readonly ILogger<PlatformMetricsCollectorService> _logger;

    private readonly string _attemptDbName;
    private readonly string _notificationDbName;
    private readonly string _enrollmentDbName;
    private readonly string _walletDbName;
    private readonly int _intervalSeconds;

    public PlatformMetricsCollectorService(
        IMongoClient mongoClient,
        IPlatformCache cache,
        MongoBackgroundJobQueue jobQueue,
        IConfiguration configuration,
        IHostEnvironment environment,
        ILogger<PlatformMetricsCollectorService> logger)
    {
        _mongoClient = mongoClient;
        _cache = cache;
        _jobQueue = jobQueue;
        _configuration = configuration;
        _logger = logger;

        _attemptDbName = configuration["MongoDb:ExamAttemptDatabase"] ?? "exam_attempts_db";
        _notificationDbName = configuration["MongoDb:NotificationDatabase"] ?? "exam_notifications_db";
        _enrollmentDbName = configuration["MongoDb:EnrollmentDatabase"] ?? "enrollment_db";
        _walletDbName = configuration["MongoDb:WalletDatabase"] ?? "wallet_db";

        var configuredInterval = configuration.GetValue<int?>("Observability:CollectorIntervalSeconds");
        _intervalSeconds = configuredInterval ?? (environment.IsDevelopment() || environment.IsEnvironment("Testing") ? 0 : 15);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_intervalSeconds <= 0)
            return;

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Clamp(_intervalSeconds, 5, 300)));
        try
        {
            await CollectOnceAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Initial metrics collection sweep encountered a non-fatal error.");
        }

        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await CollectOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Platform metrics collection sweep failed.");
            }
        }
    }

    public async Task CollectOnceAsync(CancellationToken cancellationToken = default)
    {
        double mongoPingMs = 0;
        double replicaSetLagSeconds = 0;
        long activeAttempts = 0;

        var adminDb = _mongoClient.GetDatabase("admin");
        var sw = Stopwatch.StartNew();
        try
        {
            await adminDb.RunCommandAsync<BsonDocument>(
                new BsonDocument("ping", 1),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            sw.Stop();
            mongoPingMs = sw.Elapsed.TotalMilliseconds;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            _logger.LogDebug(ex, "MongoDB ping failed during metrics collection.");
        }

        replicaSetLagSeconds = await MeasureReplicaSetLagSecondsAsync(adminDb, cancellationToken).ConfigureAwait(false);

        try
        {
            var attemptsCollection = _mongoClient.GetDatabase(_attemptDbName).GetCollection<BsonDocument>("exam_attempts");
            var activeFilter = Builders<BsonDocument>.Filter.In("Status", new[] { 1, 2 }); // InProgress, Paused
            activeAttempts = await attemptsCollection.CountDocumentsAsync(activeFilter, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Active attempts gauge count failed.");
        }

        await UpdateOutboxDepthAsync("attempts", _attemptDbName, MongoOutboxProcessor.DefaultOutboxCollection, cancellationToken).ConfigureAwait(false);
        await UpdateOutboxDepthAsync("notifications", _notificationDbName, "notification_outbox", cancellationToken).ConfigureAwait(false);
        await UpdateOutboxDepthAsync("enrollment", _enrollmentDbName, "enrollment_outbox", cancellationToken).ConfigureAwait(false);
        await UpdateOutboxDepthAsync("wallet", _walletDbName, "wallet_outbox", cancellationToken).ConfigureAwait(false);
        await UpdateOutboxDepthAsync("background_jobs", _jobQueue.Database.DatabaseNamespace.DatabaseName, MongoBackgroundJobQueue.JobsCollectionName, cancellationToken).ConfigureAwait(false);

        var stats = _cache.GetStats();
        ExamPlatformTelemetry.UpdateInfrastructureSnapshot(
            activeAttempts,
            mongoPingMs,
            replicaSetLagSeconds,
            stats.RedisAvailable || !stats.RedisConfigured,
            stats.Hits,
            stats.Misses,
            stats.RedisErrors,
            stats.FallbackServed);
    }

    private async Task UpdateOutboxDepthAsync(
        string source,
        string databaseName,
        string outboxCollectionName,
        CancellationToken cancellationToken)
    {
        try
        {
            var db = _mongoClient.GetDatabase(databaseName);
            var outbox = db.GetCollection<OutboxMessage>(outboxCollectionName);
            var dlq = db.GetCollection<DeadLetterOutboxMessage>(MongoOutboxProcessor.DefaultDeadLetterCollection);

            var pendingFilter = Builders<OutboxMessage>.Filter.In(
                o => o.Status,
                new[] { OutboxMessageStatus.Pending, OutboxMessageStatus.Processing });

            var pendingTask = outbox.CountDocumentsAsync(pendingFilter, cancellationToken: cancellationToken);
            var dlqTask = dlq.CountDocumentsAsync(Builders<DeadLetterOutboxMessage>.Filter.Empty, cancellationToken: cancellationToken);
            await Task.WhenAll(pendingTask, dlqTask).ConfigureAwait(false);

            ExamPlatformTelemetry.SetOutboxDepth(source, pendingTask.Result, dlqTask.Result);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Outbox depth collection failed for {Source}.", source);
        }
    }

    private async Task<double> MeasureReplicaSetLagSecondsAsync(IMongoDatabase adminDb, CancellationToken cancellationToken)
    {
        try
        {
            var status = await adminDb.RunCommandAsync<BsonDocument>(
                new BsonDocument("replSetGetStatus", 1),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (!status.TryGetValue("members", out var membersVal) || membersVal is not BsonArray members)
                return 0;

            DateTime? primaryOptime = null;
            DateTime? oldestSecondaryOptime = null;

            foreach (var memberVal in members)
            {
                if (memberVal is not BsonDocument member)
                    continue;

                var stateStr = member.GetValue("stateStr", "").ToString();
                if (!member.TryGetValue("optimeDate", out var optimeVal) || !optimeVal.IsValidDateTime)
                    continue;

                var optime = optimeVal.ToUniversalTime();
                if (string.Equals(stateStr, "PRIMARY", StringComparison.OrdinalIgnoreCase))
                {
                    primaryOptime = optime;
                }
                else if (string.Equals(stateStr, "SECONDARY", StringComparison.OrdinalIgnoreCase))
                {
                    if (oldestSecondaryOptime == null || optime < oldestSecondaryOptime.Value)
                        oldestSecondaryOptime = optime;
                }
            }

            if (primaryOptime.HasValue && oldestSecondaryOptime.HasValue)
            {
                return Math.Max(0, (primaryOptime.Value - oldestSecondaryOptime.Value).TotalSeconds);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Expected on standalone local servers or Atlas shared tiers where replSetGetStatus requires clusterAdmin role.
            _logger.LogTrace(ex, "replSetGetStatus unavailable on current MongoDB deployment.");
        }

        return 0;
    }
}
