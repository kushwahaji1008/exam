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
    private const string AtomicZAddWithTtlLua =
        "redis.call('ZADD', KEYS[1], ARGV[1], ARGV[2]); redis.call('PEXPIRE', KEYS[1], ARGV[3]); return 1;";
    private const string AtomicZIncrByWithTtlLua =
        "local n = redis.call('ZINCRBY', KEYS[1], ARGV[1], ARGV[2]); redis.call('PEXPIRE', KEYS[1], ARGV[3]); return n;";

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
                if (ttl.HasValue)
                {
                    await db.ScriptEvaluateAsync(
                        AtomicZAddWithTtlLua,
                        new RedisKey[] { key },
                        new RedisValue[] { score, member, Math.Max(1000, (long)ttl.Value.TotalMilliseconds) });
                }
                else
                {
                    await db.SortedSetAddAsync(key, member, score);
                }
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
                if (ttl.HasValue)
                {
                    var res = await db.ScriptEvaluateAsync(
                        AtomicZIncrByWithTtlLua,
                        new RedisKey[] { key },
                        new RedisValue[] { delta, member, Math.Max(1000, (long)ttl.Value.TotalMilliseconds) });
                    var parsed = double.TryParse(res.ToString(), System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : delta;
                    return (long)Math.Round(parsed);
                }
                var next = await db.SortedSetIncrementAsync(key, member, delta);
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
