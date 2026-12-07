using Microsoft.Extensions.Logging;
using MongoDB.Driver;

namespace ExamPlatform.BuildingBlocks.Persistence;

public sealed record OutboxProcessResult(
    int Claimed,
    int Succeeded,
    int Retried,
    int DeadLettered,
    int Deduplicated);

/// <summary>
/// Shared MongoDB transactional outbox dispatcher featuring:
/// - Atomic FindOneAndUpdate lease acquisition (Status=Pending || expired Processing lease)
/// - Inbox idempotency via processed_messages unique (MessageId, ConsumerName) key
/// - Exponential backoff + jitter retries
/// - Dead-letter queue archival in dead_letter_outbox after max retries
/// - Clean lease release on graceful shutdown cancellation
/// </summary>
public static class MongoOutboxProcessor
{
    public const string DefaultOutboxCollection = "outbox_messages";
    public const string DefaultProcessedCollection = "processed_messages";
    public const string DefaultDeadLetterCollection = "dead_letter_outbox";

    public static async Task EnsureStandardIndexesAsync(
        IMongoDatabase database,
        string outboxCollectionName = DefaultOutboxCollection,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        var outbox = database.GetCollection<OutboxMessage>(outboxCollectionName);
        var processed = database.GetCollection<ProcessedMessage>(DefaultProcessedCollection);
        var dlq = database.GetCollection<DeadLetterOutboxMessage>(DefaultDeadLetterCollection);

        await MongoIndexHelper.EnsureIndexAsync(outbox, new CreateIndexModel<OutboxMessage>(
            Builders<OutboxMessage>.IndexKeys.Ascending(o => o.Status).Ascending(o => o.NextAttemptAtUtc),
            new CreateIndexOptions { Name = $"idx_{outboxCollectionName}_status_next" }), logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(outbox, new CreateIndexModel<OutboxMessage>(
            Builders<OutboxMessage>.IndexKeys.Ascending(o => o.Status).Ascending(o => o.LockedUntilUtc),
            new CreateIndexOptions { Name = $"idx_{outboxCollectionName}_status_lock" }), logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(outbox, new CreateIndexModel<OutboxMessage>(
            Builders<OutboxMessage>.IndexKeys.Ascending(o => o.IdempotencyKey),
            new CreateIndexOptions { Sparse = true, Name = $"idx_{outboxCollectionName}_idemp" }), logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(processed, new CreateIndexModel<ProcessedMessage>(
            Builders<ProcessedMessage>.IndexKeys.Ascending(p => p.MessageId).Ascending(p => p.ConsumerName),
            new CreateIndexOptions { Unique = true, Name = "idx_processed_msg_consumer_unique" }), logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(dlq, new CreateIndexModel<DeadLetterOutboxMessage>(
            Builders<DeadLetterOutboxMessage>.IndexKeys.Descending(d => d.MovedAtUtc),
            new CreateIndexOptions { Name = "idx_dlq_moved_ts" }), logger, cancellationToken);
    }

    public static async Task<OutboxProcessResult> ProcessBatchAsync(
        IMongoDatabase database,
        string outboxCollectionName,
        string consumerName,
        Func<OutboxMessage, CancellationToken, Task> handler,
        int batchSize = 20,
        int lockSeconds = 60,
        int maxRetries = 5,
        TimeSpan? baseRetryDelay = null,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(outboxCollectionName);
        ArgumentException.ThrowIfNullOrWhiteSpace(consumerName);
        ArgumentNullException.ThrowIfNull(handler);

        var outbox = database.GetCollection<OutboxMessage>(outboxCollectionName);
        var processed = database.GetCollection<ProcessedMessage>(DefaultProcessedCollection);
        var dlq = database.GetCollection<DeadLetterOutboxMessage>(DefaultDeadLetterCollection);

        int claimed = 0, succeeded = 0, retried = 0, deadLettered = 0, deduplicated = 0;
        var effectiveBaseDelay = baseRetryDelay ?? TimeSpan.FromSeconds(5);

        for (int i = 0; i < batchSize && !cancellationToken.IsCancellationRequested; i++)
        {
            var utcNow = DateTime.UtcNow;
            var lockUntil = utcNow.AddSeconds(Math.Max(5, lockSeconds));

            // Claim either due Pending items OR expired Processing leases from crashed workers.
            var claimFilter = Builders<OutboxMessage>.Filter.Or(
                Builders<OutboxMessage>.Filter.And(
                    Builders<OutboxMessage>.Filter.Eq(o => o.Status, OutboxMessageStatus.Pending),
                    Builders<OutboxMessage>.Filter.Lte(o => o.NextAttemptAtUtc, utcNow)),
                Builders<OutboxMessage>.Filter.And(
                    Builders<OutboxMessage>.Filter.Eq(o => o.Status, OutboxMessageStatus.Processing),
                    Builders<OutboxMessage>.Filter.Gt(o => o.LockedUntilUtc, DateTime.MinValue),
                    Builders<OutboxMessage>.Filter.Lte(o => o.LockedUntilUtc, utcNow)));

            var claimUpdate = Builders<OutboxMessage>.Update
                .Set(o => o.Status, OutboxMessageStatus.Processing)
                .Set(o => o.LockedUntilUtc, lockUntil);

            var msg = await outbox.FindOneAndUpdateAsync(
                claimFilter,
                claimUpdate,
                new FindOneAndUpdateOptions<OutboxMessage>
                {
                    ReturnDocument = ReturnDocument.After,
                    Sort = Builders<OutboxMessage>.Sort.Ascending(o => o.OccurredOnUtc)
                },
                cancellationToken).ConfigureAwait(false);

            if (msg == null)
                break;

            claimed++;

            try
            {
                // Inbox check: skip if this consumer already recorded completion for MessageId.
                var alreadyHandled = await processed.Find(
                    p => p.MessageId == msg.Id && p.ConsumerName == consumerName)
                    .AnyAsync(cancellationToken).ConfigureAwait(false);

                if (alreadyHandled)
                {
                    await MarkProcessedAsync(outbox, msg.Id, DateTime.UtcNow, cancellationToken).ConfigureAwait(false);
                    deduplicated++;
                    continue;
                }

                await handler(msg, cancellationToken).ConfigureAwait(false);

                var completedAt = DateTime.UtcNow;
                await RecordInboxAsync(processed, msg, consumerName, outboxCollectionName, completedAt).ConfigureAwait(false);
                await MarkProcessedAsync(outbox, msg.Id, completedAt, cancellationToken).ConfigureAwait(false);
                succeeded++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Graceful worker shutdown: release claim immediately so the next host picks it up without waiting for lease timeout.
                await outbox.UpdateOneAsync(
                    o => o.Id == msg.Id,
                    Builders<OutboxMessage>.Update
                        .Set(o => o.Status, OutboxMessageStatus.Pending)
                        .Set(o => o.LockedUntilUtc, default),
                    cancellationToken: CancellationToken.None).ConfigureAwait(false);
                break;
            }
            catch (Exception ex)
            {
                try
                {
                    var nextRetry = msg.RetryCount + 1;
                    var shouldDeadLetter = nextRetry >= Math.Max(1, maxRetries);

                    if (shouldDeadLetter)
                    {
                        await dlq.InsertOneAsync(new DeadLetterOutboxMessage
                        {
                            OriginalMessageId = msg.Id,
                            SourceCollection = outboxCollectionName,
                            ConsumerName = consumerName,
                            EventType = msg.EventType,
                            PayloadJson = msg.PayloadJson,
                            CorrelationId = msg.CorrelationId,
                            IdempotencyKey = msg.IdempotencyKey,
                            RetryCount = nextRetry,
                            LastError = ex.Message,
                            OccurredOnUtc = msg.OccurredOnUtc,
                            MovedAtUtc = DateTime.UtcNow
                        }, cancellationToken: CancellationToken.None).ConfigureAwait(false);

                        await outbox.UpdateOneAsync(
                            o => o.Id == msg.Id,
                            Builders<OutboxMessage>.Update
                                .Set(o => o.Status, OutboxMessageStatus.DeadLettered)
                                .Set(o => o.RetryCount, nextRetry)
                                .Set(o => o.LockedUntilUtc, default)
                                .Set(o => o.LastError, ex.Message),
                            cancellationToken: CancellationToken.None).ConfigureAwait(false);

                        deadLettered++;
                        logger?.LogError(
                            ex,
                            "Outbox message {MessageId} ({EventType}) from {Collection} moved to dead_letter_outbox after {Retries} retries.",
                            msg.Id, msg.EventType, outboxCollectionName, nextRetry);
                    }
                    else
                    {
                        var multiplier = 1 << Math.Min(6, nextRetry - 1);
                        var baseMs = effectiveBaseDelay.TotalMilliseconds * multiplier;
                        var jitterMs = Random.Shared.Next(0, Math.Max(1, (int)(effectiveBaseDelay.TotalMilliseconds * 0.4)));
                        var cappedDelay = TimeSpan.FromMilliseconds(Math.Min(TimeSpan.FromMinutes(5).TotalMilliseconds, baseMs + jitterMs));

                        await outbox.UpdateOneAsync(
                            o => o.Id == msg.Id,
                            Builders<OutboxMessage>.Update
                                .Set(o => o.Status, OutboxMessageStatus.Pending)
                                .Set(o => o.RetryCount, nextRetry)
                                .Set(o => o.LockedUntilUtc, default)
                                .Set(o => o.NextAttemptAtUtc, DateTime.UtcNow.Add(cappedDelay))
                                .Set(o => o.LastError, ex.Message),
                            cancellationToken: CancellationToken.None).ConfigureAwait(false);

                        retried++;
                        logger?.LogWarning(
                            ex,
                            "Outbox message {MessageId} ({EventType}) failed (attempt {Retry}/{MaxRetries}); rescheduled in {DelayMs}ms.",
                            msg.Id, msg.EventType, nextRetry, maxRetries, (int)cappedDelay.TotalMilliseconds);
                    }
                }
                catch (Exception retryEx)
                {
                    logger?.LogError(
                        retryEx,
                        "Failed to persist retry/DLQ state for outbox message {MessageId} ({EventType}) from {Collection}.",
                        msg.Id, msg.EventType, outboxCollectionName);
                }
            }
        }

        return new OutboxProcessResult(claimed, succeeded, retried, deadLettered, deduplicated);
    }

    private static async Task RecordInboxAsync(
        IMongoCollection<ProcessedMessage> processed,
        OutboxMessage msg,
        string consumerName,
        string sourceCollection,
        DateTime completedAt)
    {
        try
        {
            await processed.InsertOneAsync(new ProcessedMessage
            {
                MessageId = msg.Id,
                ConsumerName = consumerName,
                SourceCollection = sourceCollection,
                EventType = msg.EventType,
                CorrelationId = msg.CorrelationId,
                ProcessedAtUtc = completedAt
            }, cancellationToken: CancellationToken.None).ConfigureAwait(false);
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            // Already recorded concurrently or on earlier run.
        }
    }

    private static Task MarkProcessedAsync(
        IMongoCollection<OutboxMessage> outbox,
        string messageId,
        DateTime completedAt,
        CancellationToken cancellationToken) =>
        outbox.UpdateOneAsync(
            o => o.Id == messageId,
            Builders<OutboxMessage>.Update
                .Set(o => o.Status, OutboxMessageStatus.Processed)
                .Set(o => o.ProcessedAtUtc, completedAt)
                .Set(o => o.LockedUntilUtc, default)
                .Set(o => o.LastError, null),
            cancellationToken: cancellationToken);
}
