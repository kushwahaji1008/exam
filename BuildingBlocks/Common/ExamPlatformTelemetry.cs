using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace ExamPlatform.BuildingBlocks.Common;

/// <summary>
/// Centralized zero-dependency .NET Meter and ActivitySource for domain, persistence, cache, outbox, and hub telemetry.
/// </summary>
public static class ExamPlatformTelemetry
{
    public const string ServiceName = "ExamPlatform";
    public const string ServiceVersion = "1.0.0";

    public static readonly ActivitySource ActivitySource = new(ServiceName, ServiceVersion);
    public static readonly Meter Meter = new(ServiceName, ServiceVersion);

    private static long _activeAttempts;
    private static double _mongoPingMs;
    private static double _mongoReplicaSetLagSeconds;
    private static long _redisAvailable;
    private static long _redisHits;
    private static long _redisMisses;
    private static long _redisErrors;
    private static long _redisFallbacks;
    private static readonly ConcurrentDictionary<string, long> OutboxPendingBySource = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, long> OutboxDeadLetterBySource = new(StringComparer.Ordinal);

    private static readonly Counter<long> AutosaveCounter = Meter.CreateCounter<long>(
        "exam_platform_autosave_total",
        unit: "{requests}",
        description: "Exam response autosave outcomes grouped by status.");

    private static readonly Histogram<double> AutosaveDurationMs = Meter.CreateHistogram<double>(
        "exam_platform_autosave_duration_ms",
        description: "End-to-end duration in milliseconds of exam response autosave handling.");

    private static readonly Counter<long> SubmitCounter = Meter.CreateCounter<long>(
        "exam_platform_submit_total",
        unit: "{requests}",
        description: "Exam attempt submission outcomes grouped by status.");

    private static readonly Histogram<double> SubmitDurationMs = Meter.CreateHistogram<double>(
        "exam_platform_submit_duration_ms",
        description: "End-to-end duration in milliseconds of exam submission handling.");

    private static readonly UpDownCounter<long> SignalRConnections = Meter.CreateUpDownCounter<long>(
        "exam_platform_signalr_connections",
        unit: "{connections}",
        description: "Active SignalR hub WebSocket/SSE connections on this host instance.");

    private static readonly Histogram<double> MongoWriteDurationMs = Meter.CreateHistogram<double>(
        "exam_platform_mongo_write_duration_ms",
        description: "MongoDB write command latency in milliseconds.");

    private static readonly Counter<long> MongoWriteErrors = Meter.CreateCounter<long>(
        "exam_platform_mongo_write_errors_total",
        unit: "{errors}",
        description: "Failed MongoDB write commands.");

    private static readonly Histogram<double> RedisLatencyMs = Meter.CreateHistogram<double>(
        "exam_platform_redis_latency_ms",
        description: "Redis cache/counter operation latency in milliseconds.");

    static ExamPlatformTelemetry()
    {
        Meter.CreateObservableGauge(
            "exam_platform_active_attempts",
            () => Interlocked.Read(ref _activeAttempts),
            unit: "{attempts}",
            description: "Current count of active InProgress/Paused exam attempts.");

        Meter.CreateObservableGauge(
            "exam_platform_mongodb_ping_ms",
            () => Volatile.Read(ref _mongoPingMs),
            description: "Latest measured MongoDB ping latency in milliseconds.");

        Meter.CreateObservableGauge(
            "exam_platform_mongodb_rs_lag_seconds",
            () => Volatile.Read(ref _mongoReplicaSetLagSeconds),
            description: "Maximum observed MongoDB Replica Set secondary oplog lag in seconds.");

        Meter.CreateObservableGauge(
            "exam_platform_redis_available",
            () => Interlocked.Read(ref _redisAvailable),
            unit: "{state}",
            description: "1 when Redis is connected and circuit breaker closed; 0 when degraded.");

        Meter.CreateObservableGauge(
            "exam_platform_redis_hits",
            () => Interlocked.Read(ref _redisHits),
            unit: "{ops}",
            description: "Cumulative platform cache hits.");

        Meter.CreateObservableGauge(
            "exam_platform_redis_misses",
            () => Interlocked.Read(ref _redisMisses),
            unit: "{ops}",
            description: "Cumulative platform cache misses.");

        Meter.CreateObservableGauge(
            "exam_platform_redis_errors",
            () => Interlocked.Read(ref _redisErrors),
            unit: "{errors}",
            description: "Cumulative Redis transient error count.");

        Meter.CreateObservableGauge(
            "exam_platform_redis_fallbacks",
            () => Interlocked.Read(ref _redisFallbacks),
            unit: "{ops}",
            description: "Operations served via local fallback during Redis degradation.");

        Meter.CreateObservableGauge(
            "exam_platform_outbox_pending",
            ObserveOutboxPending,
            unit: "{messages}",
            description: "Pending/processing outbox and background job queue depth by source.");

        Meter.CreateObservableGauge(
            "exam_platform_outbox_dead_letters",
            ObserveOutboxDeadLetters,
            unit: "{messages}",
            description: "Dead-letter outbox message count by source.");
    }

    public static void RecordAutosave(string status, double durationMs)
    {
        var tags = new TagList { { "status", status } };
        AutosaveCounter.Add(1, tags);
        AutosaveDurationMs.Record(Math.Max(0, durationMs), tags);
    }

    public static void RecordSubmit(string status, double durationMs)
    {
        var tags = new TagList { { "status", status } };
        SubmitCounter.Add(1, tags);
        SubmitDurationMs.Record(Math.Max(0, durationMs), tags);
    }

    public static void RecordSignalRConnectionDelta(string hub, int delta)
    {
        SignalRConnections.Add(delta, new TagList { { "hub", hub } });
    }

    public static void RecordMongoWrite(string command, double durationMs, bool succeeded)
    {
        var tags = new TagList { { "command", command } };
        MongoWriteDurationMs.Record(Math.Max(0, durationMs), tags);
        if (!succeeded)
        {
            MongoWriteErrors.Add(1, tags);
        }
    }

    public static void RecordRedisOperation(string operation, double durationMs)
    {
        RedisLatencyMs.Record(Math.Max(0, durationMs), new TagList { { "op", operation } });
    }

    public static void UpdateInfrastructureSnapshot(
        long activeAttempts,
        double mongoPingMs,
        double mongoReplicaSetLagSeconds,
        bool redisAvailable,
        long redisHits,
        long redisMisses,
        long redisErrors,
        long redisFallbacks)
    {
        Interlocked.Exchange(ref _activeAttempts, Math.Max(0, activeAttempts));
        Volatile.Write(ref _mongoPingMs, Math.Max(0, mongoPingMs));
        Volatile.Write(ref _mongoReplicaSetLagSeconds, Math.Max(0, mongoReplicaSetLagSeconds));
        Interlocked.Exchange(ref _redisAvailable, redisAvailable ? 1 : 0);
        Interlocked.Exchange(ref _redisHits, Math.Max(0, redisHits));
        Interlocked.Exchange(ref _redisMisses, Math.Max(0, redisMisses));
        Interlocked.Exchange(ref _redisErrors, Math.Max(0, redisErrors));
        Interlocked.Exchange(ref _redisFallbacks, Math.Max(0, redisFallbacks));
    }

    public static void SetOutboxDepth(string source, long pendingCount, long deadLetterCount)
    {
        OutboxPendingBySource[source] = Math.Max(0, pendingCount);
        OutboxDeadLetterBySource[source] = Math.Max(0, deadLetterCount);
    }

    private static IEnumerable<Measurement<long>> ObserveOutboxPending()
    {
        foreach (var kvp in OutboxPendingBySource)
            yield return new Measurement<long>(kvp.Value, new KeyValuePair<string, object?>("source", kvp.Key));
    }

    private static IEnumerable<Measurement<long>> ObserveOutboxDeadLetters()
    {
        foreach (var kvp in OutboxDeadLetterBySource)
            yield return new Measurement<long>(kvp.Value, new KeyValuePair<string, object?>("source", kvp.Key));
    }
}
