using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace ExamPlatform.BuildingBlocks.Persistence;

/// <summary>
/// Idempotent inbox ledger recording every (MessageId, ConsumerName) pair processed by workers.
/// Prevents duplicate side effects if a worker crashes after handler completion or during retries/replays.
/// </summary>
[BsonIgnoreExtraElements]
public sealed class ProcessedMessage
{
    [BsonId]
    [BsonRepresentation(BsonType.ObjectId)]
    public string Id { get; set; } = ObjectId.GenerateNewId().ToString();

    public string MessageId { get; set; } = string.Empty;
    public string ConsumerName { get; set; } = string.Empty;
    public string SourceCollection { get; set; } = string.Empty;
    public string EventType { get; set; } = string.Empty;
    public string? CorrelationId { get; set; }
    public DateTime ProcessedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Dead-letter archive storing outbox messages or background jobs that exhausted max retry attempts.
/// </summary>
[BsonIgnoreExtraElements]
public sealed class DeadLetterOutboxMessage
{
    [BsonId]
    [BsonRepresentation(BsonType.ObjectId)]
    public string Id { get; set; } = ObjectId.GenerateNewId().ToString();

    public string OriginalMessageId { get; set; } = string.Empty;
    public string SourceCollection { get; set; } = string.Empty;
    public string ConsumerName { get; set; } = string.Empty;
    public string EventType { get; set; } = string.Empty;
    public string PayloadJson { get; set; } = "{}";
    public string? CorrelationId { get; set; }
    public string? IdempotencyKey { get; set; }
    public int RetryCount { get; set; }
    public string LastError { get; set; } = string.Empty;
    public DateTime OccurredOnUtc { get; set; }
    public DateTime MovedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Result summary produced by background job executions (e.g. bulk CSV import stats, projection counts).
/// </summary>
[BsonIgnoreExtraElements]
public sealed class BackgroundJobResult
{
    [BsonId]
    [BsonRepresentation(BsonType.ObjectId)]
    public string Id { get; set; } = ObjectId.GenerateNewId().ToString();

    public string JobId { get; set; } = string.Empty;
    public string JobType { get; set; } = string.Empty;
    public string SummaryJson { get; set; } = "{}";
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
