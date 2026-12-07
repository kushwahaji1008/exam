using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Common;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace ExamPlatform.BuildingBlocks.Persistence;

/// <summary>
/// Distributed Redis cache with single-flight stampede protection, atomic fixed-window rate counters,
/// JSON isolation (prevents shared mutable in-memory references), and circuit-breaker fallback to IMemoryCache.
/// </summary>
public sealed class ResilientRedisCache : IPlatformCache
{
    private const string AtomicIncrementLua =
        "local current = redis.call('INCR', KEYS[1]); if current == 1 then redis.call('PEXPIRE', KEYS[1], ARGV[1]); end; return current;";

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    private const int LockStripeCount = 1024;
    private readonly IMemoryCache _localCache;
    private readonly ILogger<ResilientRedisCache> _logger;
    private readonly IConnectionMultiplexer? _redis;
    private readonly string _prefix;
    private readonly SemaphoreSlim[] _lockStripes = Enumerable.Range(0, LockStripeCount).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly ConcurrentDictionary<string, (long Count, DateTime ExpiresAtUtc)> _localCounters = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _localGenerations = new(StringComparer.Ordinal);

    private long _hits;
    private long _misses;
    private long _redisErrors;
    private long _fallbackServed;
    private long _degradedUntilTicks;

    public ResilientRedisCache(
        IMemoryCache localCache,
        ILogger<ResilientRedisCache> logger,
        IConnectionMultiplexer? redis = null,
        string prefix = "examsln:")
    {
        _localCache = localCache;
        _logger = logger;
        _redis = redis;
        _prefix = prefix;
    }

    public bool IsRedisConfigured => _redis != null;

    public bool IsRedisAvailable
    {
        get
        {
            if (_redis == null || !_redis.IsConnected)
                return false;
            var until = Interlocked.Read(ref _degradedUntilTicks);
            return until == 0 || DateTime.UtcNow.Ticks >= until;
        }
    }

    private string FullKey(string key) => $"{_prefix}{key}";

    private bool TryGetHealthyDatabase(out IDatabase db)
    {
        if (IsRedisAvailable && _redis != null)
        {
            try
            {
                db = _redis.GetDatabase();
                return true;
            }
            catch (Exception ex) when (IsTransientRedisException(ex))
            {
                TripCircuitBreaker(ex, "GetDatabase");
            }
        }

        db = null!;
        return false;
    }

    private void TripCircuitBreaker(Exception ex, string operation)
    {
        Interlocked.Increment(ref _redisErrors);
        Interlocked.Exchange(ref _degradedUntilTicks, DateTime.UtcNow.AddSeconds(5).Ticks);
        _logger.LogWarning(ex, "Redis {Operation} failed; degrading gracefully to local cache/MongoDB for 5s.", operation);
    }

    private static bool IsTransientRedisException(Exception ex) =>
        ex is RedisException or RedisConnectionException or RedisTimeoutException or TimeoutException or ObjectDisposedException;

    public async Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default) where T : class
    {
        var fullKey = FullKey(key);
        if (TryGetHealthyDatabase(out var db))
        {
            var startTs = Stopwatch.GetTimestamp();
            try
            {
                var raw = await db.StringGetAsync(fullKey).ConfigureAwait(false);
                ExamPlatformTelemetry.RecordRedisOperation("get", Stopwatch.GetElapsedTime(startTs).TotalMilliseconds);
                if (raw.HasValue)
                {
                    Interlocked.Increment(ref _hits);
                    return JsonSerializer.Deserialize<T>(raw.ToString(), SerializerOptions);
                }

                Interlocked.Increment(ref _misses);
                return null;
            }
            catch (Exception ex) when (IsTransientRedisException(ex))
            {
                TripCircuitBreaker(ex, "StringGet");
            }
        }

        Interlocked.Increment(ref _fallbackServed);
        if (_localCache.TryGetValue<string>(fullKey, out var cachedJson) && cachedJson != null)
        {
            Interlocked.Increment(ref _hits);
            return JsonSerializer.Deserialize<T>(cachedJson, SerializerOptions);
        }

        Interlocked.Increment(ref _misses);
        return null;
    }

    public async Task SetAsync<T>(string key, T value, TimeSpan ttl, CancellationToken cancellationToken = default) where T : class
    {
        ArgumentNullException.ThrowIfNull(value);
        if (ttl <= TimeSpan.Zero) return;

        var fullKey = FullKey(key);
        var json = JsonSerializer.Serialize(value, SerializerOptions);

        if (TryGetHealthyDatabase(out var db))
        {
            var startTs = Stopwatch.GetTimestamp();
            try
            {
                await db.StringSetAsync(fullKey, json, ttl).ConfigureAwait(false);
                ExamPlatformTelemetry.RecordRedisOperation("set", Stopwatch.GetElapsedTime(startTs).TotalMilliseconds);
                return;
            }
            catch (Exception ex) when (IsTransientRedisException(ex))
            {
                TripCircuitBreaker(ex, "StringSet");
            }
        }

        Interlocked.Increment(ref _fallbackServed);
        _localCache.Set(fullKey, json, ttl);
    }

    public async Task<T?> GetOrCreateAsync<T>(
        string key,
        Func<CancellationToken, Task<T?>> factory,
        TimeSpan ttl,
        CancellationToken cancellationToken = default) where T : class
    {
        ArgumentNullException.ThrowIfNull(factory);

        var existing = await GetAsync<T>(key, cancellationToken).ConfigureAwait(false);
        if (existing != null)
            return existing;

        var fullKey = FullKey(key);
        var stripeIndex = (uint)StringComparer.Ordinal.GetHashCode(fullKey) % LockStripeCount;
        var gate = _lockStripes[stripeIndex];
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            existing = await GetAsync<T>(key, cancellationToken).ConfigureAwait(false);
            if (existing != null)
                return existing;

            var value = await factory(cancellationToken).ConfigureAwait(false);
            if (value != null && ttl > TimeSpan.Zero)
            {
                await SetAsync(key, value, ttl, cancellationToken).ConfigureAwait(false);
            }

            return value;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        var fullKey = FullKey(key);
        _localCache.Remove(fullKey);

        if (TryGetHealthyDatabase(out var db))
        {
            try
            {
                await db.KeyDeleteAsync(fullKey).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsTransientRedisException(ex))
            {
                TripCircuitBreaker(ex, "KeyDelete");
            }
        }
    }

    public async Task<long> IncrementGenerationAsync(string namespaceKey, CancellationToken cancellationToken = default)
    {
        var fullKey = FullKey($"gen:{namespaceKey}");
        var localNext = _localGenerations.AddOrUpdate(fullKey, 2, (_, cur) => cur + 1);

        if (TryGetHealthyDatabase(out var db))
        {
            try
            {
                var val = await db.StringIncrementAsync(fullKey).ConfigureAwait(false);
                _localGenerations[fullKey] = val;
                return val;
            }
            catch (Exception ex) when (IsTransientRedisException(ex))
            {
                TripCircuitBreaker(ex, "StringIncrementGeneration");
            }
        }

        Interlocked.Increment(ref _fallbackServed);
        return localNext;
    }

    public async Task<long> GetGenerationAsync(string namespaceKey, CancellationToken cancellationToken = default)
    {
        var fullKey = FullKey($"gen:{namespaceKey}");
        if (TryGetHealthyDatabase(out var db))
        {
            try
            {
                var raw = await db.StringGetAsync(fullKey).ConfigureAwait(false);
                if (raw.HasValue && raw.TryParse(out long parsed))
                {
                    _localGenerations[fullKey] = parsed;
                    return parsed;
                }

                return 1;
            }
            catch (Exception ex) when (IsTransientRedisException(ex))
            {
                TripCircuitBreaker(ex, "StringGetGeneration");
            }
        }

        return _localGenerations.GetValueOrDefault(fullKey, 1);
    }

    public async Task<long> IncrementCounterAsync(string key, TimeSpan window, CancellationToken cancellationToken = default)
    {
        var fullKey = FullKey($"rl:{key}");
        long ttlMs = Math.Max(1000, (long)window.TotalMilliseconds);

        if (TryGetHealthyDatabase(out var db))
        {
            var startTs = Stopwatch.GetTimestamp();
            try
            {
                var res = await db.ScriptEvaluateAsync(
                    AtomicIncrementLua,
                    new RedisKey[] { fullKey },
                    new RedisValue[] { ttlMs }).ConfigureAwait(false);
                ExamPlatformTelemetry.RecordRedisOperation("incr", Stopwatch.GetElapsedTime(startTs).TotalMilliseconds);
                return (long)res;
            }
            catch (Exception ex) when (IsTransientRedisException(ex))
            {
                TripCircuitBreaker(ex, "RateLimitIncr");
            }
        }

        Interlocked.Increment(ref _fallbackServed);
        var now = DateTime.UtcNow;
        if (_localCounters.Count > 2048)
        {
            foreach (var kv in _localCounters)
            {
                if (kv.Value.ExpiresAtUtc <= now)
                    _localCounters.TryRemove(kv.Key, out _);
            }
        }
        var entry = _localCounters.AddOrUpdate(
            fullKey,
            _ => (1L, now.Add(window)),
            (_, existing) => existing.ExpiresAtUtc <= now
                ? (1L, now.Add(window))
                : (existing.Count + 1, existing.ExpiresAtUtc));
        return entry.Count;
    }

    public CacheStatsSnapshot GetStats() => new(
        IsRedisConfigured,
        IsRedisAvailable,
        Interlocked.Read(ref _hits),
        Interlocked.Read(ref _misses),
        Interlocked.Read(ref _redisErrors),
        Interlocked.Read(ref _fallbackServed));
}
