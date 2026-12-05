using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace ExamPlatform.BuildingBlocks.Persistence;

/// <summary>
/// High-throughput Redis Sorted-Set & Presence store with graceful in-memory fallback
/// when Redis is unavailable or unconfigured.
/// </summary>
public sealed class RedisFeatureStore
{
    private readonly IConnectionMultiplexer? _redis;
    private readonly ILogger<RedisFeatureStore> _logger;
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, double>> _memSortedSets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string Json, DateTime ExpiresAtUtc)> _memHashes = new(StringComparer.Ordinal);

    public RedisFeatureStore(ILogger<RedisFeatureStore> logger, IConnectionMultiplexer? redis = null)
    {
        _logger = logger;
        _redis = redis;
    }

    public bool IsRedisConnected => _redis?.IsConnected == true;

    public async Task UpsertSortedSetScoreAsync(string key, string member, double score, TimeSpan? ttl = null)
    {
        if (_redis?.IsConnected == true)
        {
            try
            {
                var db = _redis.GetDatabase();
                await db.SortedSetAddAsync(key, member, score);
                if (ttl.HasValue)
                    await db.KeyExpireAsync(key, ttl.Value);
                return;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Redis ZADD failed on key {Key}; using memory fallback.", key);
            }
        }

        var set = _memSortedSets.GetOrAdd(key, _ => new ConcurrentDictionary<string, double>(StringComparer.Ordinal));
        set[member] = score;
    }

    public async Task<long> IncrementSortedSetScoreAsync(string key, string member, double delta, TimeSpan? ttl = null)
    {
        if (_redis?.IsConnected == true)
        {
            try
            {
                var db = _redis.GetDatabase();
                var next = await db.SortedSetIncrementAsync(key, member, delta);
                if (ttl.HasValue)
                    await db.KeyExpireAsync(key, ttl.Value);
                return (long)Math.Round(next);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Redis ZINCRBY failed on key {Key}; using memory fallback.", key);
            }
        }

        var set = _memSortedSets.GetOrAdd(key, _ => new ConcurrentDictionary<string, double>(StringComparer.Ordinal));
        var updated = set.AddOrUpdate(member, delta, (_, cur) => cur + delta);
        return (long)Math.Round(updated);
    }

    public async Task<long> CountSortedSetRangeAsync(string key, double minScore, double maxScore)
    {
        if (_redis?.IsConnected == true)
        {
            try
            {
                var db = _redis.GetDatabase();
                await db.SortedSetRemoveRangeByScoreAsync(key, double.NegativeInfinity, minScore - 0.001);
                return await db.SortedSetLengthAsync(key, minScore, maxScore);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Redis ZCOUNT failed on key {Key}; using memory fallback.", key);
            }
        }

        if (!_memSortedSets.TryGetValue(key, out var set)) return 0;
        foreach (var kv in set.ToArray())
        {
            if (kv.Value < minScore)
                set.TryRemove(kv.Key, out _);
        }
        return set.Values.Count(v => v >= minScore && v <= maxScore);
    }

    public async Task RemoveSortedSetMemberAsync(string key, string member)
    {
        if (_redis?.IsConnected == true)
        {
            try
            {
                await _redis.GetDatabase().SortedSetRemoveAsync(key, member);
                return;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Redis ZREM failed on key {Key}.", key);
            }
        }

        if (_memSortedSets.TryGetValue(key, out var set))
            set.TryRemove(member, out _);
    }

    public async Task SetExpiringValueAsync(string key, string value, TimeSpan ttl)
    {
        if (_redis?.IsConnected == true)
        {
            try
            {
                await _redis.GetDatabase().StringSetAsync(key, value, ttl);
                return;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Redis SET failed on key {Key}.", key);
            }
        }

        _memHashes[key] = (value, DateTime.UtcNow.Add(ttl));
    }

    public async Task<string?> GetValueAsync(string key)
    {
        if (_redis?.IsConnected == true)
        {
            try
            {
                var v = await _redis.GetDatabase().StringGetAsync(key);
                return v.HasValue ? v.ToString() : null;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Redis GET failed on key {Key}.", key);
            }
        }

        if (_memHashes.TryGetValue(key, out var entry))
        {
            if (entry.ExpiresAtUtc > DateTime.UtcNow)
                return entry.Json;
            _memHashes.TryRemove(key, out _);
        }
        return null;
    }
}
