using ExamPlatform.BuildingBlocks.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;

namespace ExamPlatform.BuildingBlocks.Persistence;

/// <summary>
/// MongoDB-backed durable background job queue reusing transactional outbox locking, inbox deduplication,
/// retry backoff, and dead-letter handling across API and Worker hosts.
/// </summary>
public sealed class MongoBackgroundJobQueue : IBackgroundJobQueue, IMongoIndexDefinitionProvider
{
    public const string JobsCollectionName = "background_jobs";
    public const string JobResultsCollectionName = "background_job_results";

    private readonly IMongoDatabase _database;
    private readonly IOutboxWakeupSignal? _wakeupSignal;
    private readonly ILogger<MongoBackgroundJobQueue>? _logger;

    public string ModuleName => "BackgroundWorkerQueue";

    public MongoBackgroundJobQueue(
        IConfiguration configuration,
        IMongoClient mongoClient,
        IOutboxWakeupSignal? wakeupSignal = null,
        ILogger<MongoBackgroundJobQueue>? logger = null)
    {
        var dbName = ResolveDatabaseName(configuration);
        _database = mongoClient.GetDatabase(dbName);
        _wakeupSignal = wakeupSignal;
        _logger = logger;
    }

    public IMongoDatabase Database => _database;
    public IMongoCollection<OutboxMessage> Jobs => _database.GetCollection<OutboxMessage>(JobsCollectionName);
    public IMongoCollection<BackgroundJobResult> JobResults => _database.GetCollection<BackgroundJobResult>(JobResultsCollectionName);

    public async Task EnsureIndexesAsync(CancellationToken cancellationToken = default)
    {
        await MongoOutboxProcessor.EnsureStandardIndexesAsync(
            _database, JobsCollectionName, _logger, cancellationToken).ConfigureAwait(false);

        await MongoIndexHelper.EnsureIndexAsync(JobResults, new CreateIndexModel<BackgroundJobResult>(
            Builders<BackgroundJobResult>.IndexKeys.Ascending(r => r.JobId),
            new CreateIndexOptions { Unique = true, Name = "idx_job_results_jobId_unique" }), _logger, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> EnqueueAsync(
        string jobType,
        string payloadJson,
        string? correlationId = null,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobType);

        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            var existing = await Jobs.Find(j =>
                    j.IdempotencyKey == idempotencyKey &&
                    (j.Status == OutboxMessageStatus.Pending ||
                     j.Status == OutboxMessageStatus.Processing ||
                     j.Status == OutboxMessageStatus.Processed))
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (existing != null)
                return existing.Id;
        }

        var now = DateTime.UtcNow;
        var doc = new OutboxMessage
        {
            EventType = jobType.Trim(),
            PayloadJson = string.IsNullOrWhiteSpace(payloadJson) ? "{}" : payloadJson,
            CorrelationId = correlationId,
            IdempotencyKey = string.IsNullOrWhiteSpace(idempotencyKey) ? string.Empty : idempotencyKey.Trim(),
            Status = OutboxMessageStatus.Pending,
            OccurredOnUtc = now,
            NextAttemptAtUtc = now
        };

        await Jobs.InsertOneAsync(doc, cancellationToken: cancellationToken).ConfigureAwait(false);
        _wakeupSignal?.Signal("jobs");
        return doc.Id;
    }

    public async Task<BackgroundJobStatusDto?> GetStatusAsync(
        string jobId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(jobId))
            return null;

        var doc = await Jobs.Find(j => j.Id == jobId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (doc == null)
            return null;

        var summary = await JobResults.Find(r => r.JobId == doc.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return new BackgroundJobStatusDto(
            doc.Id,
            doc.EventType,
            doc.Status.ToString(),
            doc.RetryCount,
            doc.OccurredOnUtc,
            doc.ProcessedAtUtc,
            doc.LastError,
            summary?.SummaryJson);
    }

    public async Task SaveResultSummaryAsync(
        string jobId,
        string jobType,
        string summaryJson,
        CancellationToken cancellationToken = default)
    {
        await JobResults.ReplaceOneAsync(
            r => r.JobId == jobId,
            new BackgroundJobResult
            {
                JobId = jobId,
                JobType = jobType,
                SummaryJson = summaryJson,
                UpdatedAtUtc = DateTime.UtcNow
            },
            new ReplaceOptions { IsUpsert = true },
            cancellationToken).ConfigureAwait(false);
    }

    private static string ResolveDatabaseName(IConfiguration configuration)
    {
        var explicitName = configuration["MongoDb:WorkerDatabase"];
        if (!string.IsNullOrWhiteSpace(explicitName))
            return explicitName.Trim();

        // Keep isolated integration test prefixes intact when AnalyticsDatabase uses "<prefix>_analytics".
        var analyticsDb = configuration["MongoDb:AnalyticsDatabase"];
        if (!string.IsNullOrWhiteSpace(analyticsDb) && analyticsDb.EndsWith("_analytics", StringComparison.Ordinal))
            return $"{analyticsDb[..^"_analytics".Length]}_worker";

        return "exam_worker_db";
    }
}
