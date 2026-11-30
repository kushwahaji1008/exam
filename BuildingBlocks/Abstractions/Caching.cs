namespace ExamPlatform.BuildingBlocks.Abstractions;

public sealed record CacheStatsSnapshot(
    bool RedisConfigured,
    bool RedisAvailable,
    long Hits,
    long Misses,
    long RedisErrors,
    long FallbackServed);

/// <summary>
/// Stampede-protected distributed cache contract backed by Redis in production with
/// graceful local memory / database fallback when Redis is unavailable.
/// </summary>
public interface IPlatformCache
{
    bool IsRedisConfigured { get; }
    bool IsRedisAvailable { get; }

    Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default) where T : class;
    Task SetAsync<T>(string key, T value, TimeSpan ttl, CancellationToken cancellationToken = default) where T : class;
    Task<T?> GetOrCreateAsync<T>(string key, Func<CancellationToken, Task<T?>> factory, TimeSpan ttl, CancellationToken cancellationToken = default) where T : class;
    Task RemoveAsync(string key, CancellationToken cancellationToken = default);
    Task<long> IncrementGenerationAsync(string namespaceKey, CancellationToken cancellationToken = default);
    Task<long> GetGenerationAsync(string namespaceKey, CancellationToken cancellationToken = default);
    Task<long> IncrementCounterAsync(string key, TimeSpan window, CancellationToken cancellationToken = default);
    CacheStatsSnapshot GetStats();
}

/// <summary>
/// Non-blocking signal channel used by write-side command handlers to wake outbox/job workers immediately
/// without polling latency.
/// </summary>
public interface IOutboxWakeupSignal
{
    void Signal(string channel = "default");
    IAsyncEnumerable<string> WaitForSignalsAsync(string channel = "default", CancellationToken cancellationToken = default);
}

public static class BackgroundJobTypes
{
    public const string AnalyticsProjectExam = "analytics.project_exam";
    public const string CertificatePregenerate = "certificate.pregenerate";
    public const string QuestionBankCsvImport = "questionbank.csv_import";
    public const string BulkNotificationDispatch = "notifications.bulk_dispatch";
    public const string ProctoringRiskRollup = "proctoring.risk_rollup";
}

public sealed record BackgroundJobStatusDto(
    string JobId,
    string JobType,
    string Status,
    int RetryCount,
    DateTime OccurredOnUtc,
    DateTime? ProcessedAtUtc,
    string? LastError,
    string? ResultSummaryJson);

public interface IBackgroundJobQueue
{
    Task<string> EnqueueAsync(
        string jobType,
        string payloadJson,
        string? correlationId = null,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default);

    Task<BackgroundJobStatusDto?> GetStatusAsync(
        string jobId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Fast security stamp & revocation validator consulted on JWT authentication events.
/// </summary>
public interface ITokenSecurityValidator
{
    Task<bool> IsTokenValidAsync(
        string userId,
        string? securityStamp,
        string? jti,
        CancellationToken cancellationToken = default);
}
