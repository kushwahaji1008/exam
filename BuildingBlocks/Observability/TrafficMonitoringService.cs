using System.Collections.Concurrent;
using System.Threading.Channels;
using ExamPlatform.BuildingBlocks.Abstractions;

namespace ExamPlatform.BuildingBlocks.Observability;

/// <summary>
/// Thread-safe, bounded, zero-PII HTTP traffic telemetry store with rolling 60s/60m windows,
/// per-endpoint latency percentiles (avg/p95/max), SQL flush buckets, and cooldown-throttled anomaly detection.
/// </summary>
public sealed class TrafficMonitoringService : ITrafficTelemetryStore
{
    private const int SecondSlots = 60;
    private const int MinuteSlots = 60;
    private const int MaxTrackedEndpoints = 250;
    private const int MaxLatencySamplesPerEndpoint = 200;
    private const int MaxGlobalLatencySamples = 500;
    private const int MaxAnomalies = 100;
    private static readonly TimeSpan AlertCooldown = TimeSpan.FromMinutes(3);

    private readonly object _timeLock = new();
    private readonly SecondBucket[] _seconds = new SecondBucket[SecondSlots];
    private readonly MinuteBucket[] _minutes = new MinuteBucket[MinuteSlots];
    private readonly double[] _globalLatencies = new double[MaxGlobalLatencySamples];
    private int _globalLatencyIdx;
    private int _globalLatencyCount;

    private readonly ConcurrentDictionary<string, EndpointAccumulator> _endpoints = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, TrafficBucketDelta> _pendingBuckets = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IpWindowCounter> _ipFailedWindows = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTime> _alertCooldowns = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<TrafficAnomalyEvent> _recentAnomalies = new();
    private readonly Channel<PendingSecurityAlert> _pendingAlerts =
        Channel.CreateBounded<PendingSecurityAlert>(new BoundedChannelOptions(500)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = false,
            SingleWriter = false
        });

    private long _totalRequests;
    private long _total4xx;
    private long _total5xx;
    private long _total429;
    private long _totalSlow;
    private long _totalBytesIn;
    private long _totalBytesOut;
    private int _activeRequests;
    private readonly ConcurrentDictionary<int, long> _statusCodes = new();

    private volatile TrafficAlertThresholds _thresholds = new();

    public void UpdateThresholds(TrafficAlertThresholds thresholds)
    {
        _thresholds = thresholds ?? new TrafficAlertThresholds();
    }

    public TrafficAlertThresholds GetThresholds() => _thresholds;

    public void AdjustActiveRequests(int delta)
    {
        var updated = Interlocked.Add(ref _activeRequests, delta);
        if (updated < 0)
            Interlocked.Exchange(ref _activeRequests, 0);
    }

    public void RecordRequest(TrafficSample sample)
    {
        var now = sample.TimestampUtc == default ? DateTime.UtcNow : sample.TimestampUtc;
        var thresholds = _thresholds;
        var is4xx = sample.StatusCode >= 400 && sample.StatusCode < 500;
        var is5xx = sample.StatusCode >= 500;
        var is429 = sample.RateLimited || sample.StatusCode == 429;
        var isSlow = sample.DurationMs >= thresholds.SlowRequestThresholdMs;

        Interlocked.Increment(ref _totalRequests);
        if (is4xx) Interlocked.Increment(ref _total4xx);
        if (is5xx) Interlocked.Increment(ref _total5xx);
        if (is429) Interlocked.Increment(ref _total429);
        if (isSlow) Interlocked.Increment(ref _totalSlow);
        if (sample.BytesIn > 0) Interlocked.Add(ref _totalBytesIn, sample.BytesIn);
        if (sample.BytesOut > 0) Interlocked.Add(ref _totalBytesOut, sample.BytesOut);

        _statusCodes.AddOrUpdate(sample.StatusCode, 1, (_, c) => c + 1);

        var secEpoch = new DateTimeOffset(now).ToUnixTimeSeconds();
        var minEpoch = secEpoch / 60;
        var secIdx = (int)(secEpoch % SecondSlots);
        var minIdx = (int)(minEpoch % MinuteSlots);

        long currentRpm;
        long currentMinute5xx;
        long currentMinute429;

        lock (_timeLock)
        {
            ref var sb = ref _seconds[secIdx];
            if (sb.Epoch != secEpoch)
            {
                sb = new SecondBucket { Epoch = secEpoch };
            }
            sb.Requests++;
            if (is4xx) sb.Errors4xx++;
            if (is5xx) sb.Errors5xx++;
            sb.TotalDurationMs += sample.DurationMs;

            ref var mb = ref _minutes[minIdx];
            if (mb.Epoch != minEpoch)
            {
                mb = new MinuteBucket { Epoch = minEpoch };
            }
            mb.Requests++;
            if (is4xx) mb.Errors4xx++;
            if (is5xx) mb.Errors5xx++;
            if (is429) mb.RateLimited++;
            mb.TotalDurationMs += sample.DurationMs;

            currentRpm = mb.Requests;
            currentMinute5xx = mb.Errors5xx;
            currentMinute429 = mb.RateLimited;

            _globalLatencies[_globalLatencyIdx] = sample.DurationMs;
            _globalLatencyIdx = (_globalLatencyIdx + 1) % MaxGlobalLatencySamples;
            if (_globalLatencyCount < MaxGlobalLatencySamples) _globalLatencyCount++;
        }

        // Endpoint accumulator (bounded cardinality)
        var method = string.IsNullOrWhiteSpace(sample.Method) ? "GET" : sample.Method.ToUpperInvariant();
        var endpoint = string.IsNullOrWhiteSpace(sample.EndpointTemplate) ? "/unknown" : sample.EndpointTemplate;
        var epKey = $"{method} {endpoint}";

        if (_endpoints.Count < MaxTrackedEndpoints || _endpoints.ContainsKey(epKey))
        {
            var acc = _endpoints.GetOrAdd(epKey, _ => new EndpointAccumulator(method, endpoint));
            acc.Record(sample.DurationMs, is4xx, is5xx, isSlow, now);
        }

        // SQL flush bucket (1-minute UTC granularity)
        var bucketStart = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc);
        var bKey = $"{bucketStart:O}|{method}|{endpoint}";
        if (_pendingBuckets.Count < 1000 || _pendingBuckets.ContainsKey(bKey))
        {
            _pendingBuckets.AddOrUpdate(
                bKey,
                _ => new TrafficBucketDelta(
                    bucketStart, method, endpoint, 1,
                    is4xx ? 1 : 0, is5xx ? 1 : 0, is429 ? 1 : 0, isSlow ? 1 : 0,
                    sample.DurationMs, sample.DurationMs,
                    Math.Max(0, sample.BytesIn), Math.Max(0, sample.BytesOut)),
                (_, prev) => prev with
                {
                    RequestCount = prev.RequestCount + 1,
                    Error4xxCount = prev.Error4xxCount + (is4xx ? 1 : 0),
                    Error5xxCount = prev.Error5xxCount + (is5xx ? 1 : 0),
                    RateLimitCount = prev.RateLimitCount + (is429 ? 1 : 0),
                    SlowRequestCount = prev.SlowRequestCount + (isSlow ? 1 : 0),
                    TotalDurationMs = prev.TotalDurationMs + sample.DurationMs,
                    MaxDurationMs = Math.Max(prev.MaxDurationMs, sample.DurationMs),
                    BytesIn = prev.BytesIn + Math.Max(0, sample.BytesIn),
                    BytesOut = prev.BytesOut + Math.Max(0, sample.BytesOut)
                });
        }

        // Anomaly evaluations (cooldown-throttled)
        if (currentRpm >= thresholds.SpikeRpmThreshold)
        {
            EmitAnomaly(
                "TrafficSpike",
                "High",
                "Traffic Spike Detected",
                $"Request volume reached {currentRpm} requests/min (threshold: {thresholds.SpikeRpmThreshold}/min).",
                null,
                null,
                now);
        }

        if (currentMinute5xx >= thresholds.Error5xxBurstThreshold)
        {
            EmitAnomaly(
                "ServerErrorSpike",
                "Critical",
                "5xx Server Error Spike",
                $"Detected {currentMinute5xx} HTTP 5xx errors in the current minute (threshold: {thresholds.Error5xxBurstThreshold}).",
                sample.SourceIp,
                endpoint,
                now);
        }

        if (currentMinute429 >= thresholds.RateLimitBurstThreshold)
        {
            EmitAnomaly(
                "RateLimitAbuse",
                "Medium",
                "Repeated Rate-Limit Violations",
                $"Detected {currentMinute429} HTTP 429 rate-limit blocks in the current minute.",
                sample.SourceIp,
                endpoint,
                now);
        }

        if ((sample.StatusCode == 401 || sample.StatusCode == 403) && !string.IsNullOrWhiteSpace(sample.SourceIp))
        {
            var ipKey = sample.SourceIp!;
            if (_ipFailedWindows.Count > 5000)
                CleanupStaleIpWindows(now);

            var counter = _ipFailedWindows.GetOrAdd(ipKey, _ => new IpWindowCounter(now));
            var count = counter.Increment(now, TimeSpan.FromMinutes(2));
            if (count >= thresholds.FailedBurstThreshold)
            {
                EmitAnomaly(
                    "FailedAuthBurst",
                    "High",
                    "Repeated Unauthorized Requests",
                    $"Source IP {ipKey} triggered {count} HTTP 401/403 responses within 2 minutes (latest: {method} {endpoint}).",
                    ipKey,
                    endpoint,
                    now,
                    cooldownKeySuffix: ipKey);
            }
        }
    }

    public LiveTrafficSnapshot GetLiveSnapshot(int topEndpointsLimit = 25)
    {
        var now = DateTime.UtcNow;
        var nowSec = new DateTimeOffset(now).ToUnixTimeSeconds();
        var nowMin = nowSec / 60;

        var secPoints = new List<TrafficTimePoint>(SecondSlots);
        var minPoints = new List<TrafficTimePoint>(MinuteSlots);
        double[] latencyCopy;
        long rps = 0;
        long rpm = 0;

        lock (_timeLock)
        {
            var secMap = new Dictionary<long, SecondBucket>();
            foreach (var sb in _seconds)
                if (sb.Epoch > 0) secMap[sb.Epoch] = sb;

            for (int i = SecondSlots - 1; i >= 0; i--)
            {
                var epoch = nowSec - i;
                var ts = DateTimeOffset.FromUnixTimeSeconds(epoch).UtcDateTime;
                if (secMap.TryGetValue(epoch, out var sb))
                {
                    secPoints.Add(new TrafficTimePoint(ts, sb.Requests, sb.Errors4xx, sb.Errors5xx,
                        sb.Requests > 0 ? Math.Round(sb.TotalDurationMs / sb.Requests, 1) : 0));
                    if (i <= 4) rps += sb.Requests; // 5-second smoothed RPS
                }
                else
                {
                    secPoints.Add(new TrafficTimePoint(ts, 0, 0, 0, 0));
                }
            }

            var minMap = new Dictionary<long, MinuteBucket>();
            foreach (var mb in _minutes)
                if (mb.Epoch > 0) minMap[mb.Epoch] = mb;

            for (int i = MinuteSlots - 1; i >= 0; i--)
            {
                var epoch = nowMin - i;
                var ts = DateTimeOffset.FromUnixTimeSeconds(epoch * 60).UtcDateTime;
                if (minMap.TryGetValue(epoch, out var mb))
                {
                    minPoints.Add(new TrafficTimePoint(ts, mb.Requests, mb.Errors4xx, mb.Errors5xx,
                        mb.Requests > 0 ? Math.Round(mb.TotalDurationMs / mb.Requests, 1) : 0));
                    if (i == 0) rpm = mb.Requests;
                }
                else
                {
                    minPoints.Add(new TrafficTimePoint(ts, 0, 0, 0, 0));
                }
            }

            latencyCopy = new double[_globalLatencyCount];
            Array.Copy(_globalLatencies, latencyCopy, _globalLatencyCount);
        }

        double avgLatency = 0, p95Latency = 0;
        if (latencyCopy.Length > 0)
        {
            Array.Sort(latencyCopy);
            avgLatency = Math.Round(latencyCopy.Average(), 1);
            var p95Idx = Math.Clamp((int)Math.Ceiling(latencyCopy.Length * 0.95) - 1, 0, latencyCopy.Length - 1);
            p95Latency = Math.Round(latencyCopy[p95Idx], 1);
        }

        var statusDist = _statusCodes.ToDictionary(k => k.Key.ToString(), v => v.Value);

        return new LiveTrafficSnapshot(
            GeneratedAtUtc: now,
            TotalRequestsSinceBoot: Interlocked.Read(ref _totalRequests),
            TotalFailed4xxSinceBoot: Interlocked.Read(ref _total4xx),
            TotalFailed5xxSinceBoot: Interlocked.Read(ref _total5xx),
            TotalRateLimitedSinceBoot: Interlocked.Read(ref _total429),
            TotalSlowRequestsSinceBoot: Interlocked.Read(ref _totalSlow),
            TotalBytesIn: Interlocked.Read(ref _totalBytesIn),
            TotalBytesOut: Interlocked.Read(ref _totalBytesOut),
            ActiveRequests: Math.Max(0, Volatile.Read(ref _activeRequests)),
            RequestsPerSecond: Math.Round(rps / 5.0, 2),
            RequestsPerMinute: rpm,
            AvgResponseTimeMs: avgLatency,
            P95ResponseTimeMs: p95Latency,
            StatusCodeDistribution: statusDist,
            Last60Seconds: secPoints,
            Last60Minutes: minPoints,
            TopEndpoints: GetEndpointStats(topEndpointsLimit));
    }

    public IReadOnlyList<EndpointPerformanceSnapshot> GetEndpointStats(int limit = 100)
    {
        return _endpoints.Values
            .Select(e => e.ToSnapshot())
            .OrderByDescending(e => e.TotalRequests)
            .Take(Math.Clamp(limit, 1, 250))
            .ToList();
    }

    public IReadOnlyList<TrafficAnomalyEvent> GetRecentAnomalies(int limit = 50)
    {
        return _recentAnomalies
            .Reverse()
            .Take(Math.Clamp(limit, 1, MaxAnomalies))
            .ToList();
    }

    public IReadOnlyList<TrafficBucketDelta> DrainPendingBuckets()
    {
        var keys = _pendingBuckets.Keys.ToList();
        var drained = new List<TrafficBucketDelta>(keys.Count);
        foreach (var key in keys)
        {
            if (_pendingBuckets.TryRemove(key, out var delta))
                drained.Add(delta);
        }
        return drained;
    }

    public IReadOnlyList<PendingSecurityAlert> DrainPendingAlerts()
    {
        var list = new List<PendingSecurityAlert>();
        while (_pendingAlerts.Reader.TryRead(out var alert))
            list.Add(alert);
        return list;
    }

    private void EmitAnomaly(
        string alertType,
        string severity,
        string title,
        string description,
        string? sourceIp,
        string? endpoint,
        DateTime now,
        string? cooldownKeySuffix = null)
    {
        var key = cooldownKeySuffix == null ? alertType : $"{alertType}:{cooldownKeySuffix}";
        if (_alertCooldowns.TryGetValue(key, out var last) && now - last < AlertCooldown)
            return;

        _alertCooldowns[key] = now;
        var ev = new TrafficAnomalyEvent(Guid.NewGuid().ToString("N"), alertType, severity, title, description, sourceIp, endpoint, now);
        _recentAnomalies.Enqueue(ev);
        while (_recentAnomalies.Count > MaxAnomalies)
            _recentAnomalies.TryDequeue(out _);

        _pendingAlerts.Writer.TryWrite(new PendingSecurityAlert(alertType, severity, title, description, sourceIp, null, endpoint));
    }

    private void CleanupStaleIpWindows(DateTime now)
    {
        foreach (var kv in _ipFailedWindows)
        {
            if (now - kv.Value.WindowStartUtc > TimeSpan.FromMinutes(5))
                _ipFailedWindows.TryRemove(kv.Key, out _);
        }
    }

    private struct SecondBucket
    {
        public long Epoch;
        public long Requests;
        public long Errors4xx;
        public long Errors5xx;
        public double TotalDurationMs;
    }

    private struct MinuteBucket
    {
        public long Epoch;
        public long Requests;
        public long Errors4xx;
        public long Errors5xx;
        public long RateLimited;
        public double TotalDurationMs;
    }

    private sealed class IpWindowCounter
    {
        private readonly object _lock = new();
        public DateTime WindowStartUtc { get; private set; }
        private int _count;

        public IpWindowCounter(DateTime now) => WindowStartUtc = now;

        public int Increment(DateTime now, TimeSpan window)
        {
            lock (_lock)
            {
                if (now - WindowStartUtc > window)
                {
                    WindowStartUtc = now;
                    _count = 0;
                }
                return ++_count;
            }
        }
    }

    private sealed class EndpointAccumulator
    {
        private readonly object _lock = new();
        private readonly string _method;
        private readonly string _endpoint;
        private long _total;
        private long _e4xx;
        private long _e5xx;
        private long _slow;
        private double _sumMs;
        private double _maxMs;
        private DateTime _lastSeen;
        private readonly double[] _samples = new double[MaxLatencySamplesPerEndpoint];
        private int _sampleIdx;
        private int _sampleCount;

        public EndpointAccumulator(string method, string endpoint)
        {
            _method = method;
            _endpoint = endpoint;
            _lastSeen = DateTime.UtcNow;
        }

        public void Record(double durationMs, bool is4xx, bool is5xx, bool isSlow, DateTime now)
        {
            lock (_lock)
            {
                _total++;
                if (is4xx) _e4xx++;
                if (is5xx) _e5xx++;
                if (isSlow) _slow++;
                _sumMs += durationMs;
                if (durationMs > _maxMs) _maxMs = durationMs;
                _lastSeen = now;
                _samples[_sampleIdx] = durationMs;
                _sampleIdx = (_sampleIdx + 1) % MaxLatencySamplesPerEndpoint;
                if (_sampleCount < MaxLatencySamplesPerEndpoint) _sampleCount++;
            }
        }

        public EndpointPerformanceSnapshot ToSnapshot()
        {
            lock (_lock)
            {
                double p95 = 0;
                if (_sampleCount > 0)
                {
                    var arr = new double[_sampleCount];
                    Array.Copy(_samples, arr, _sampleCount);
                    Array.Sort(arr);
                    var idx = Math.Clamp((int)Math.Ceiling(_sampleCount * 0.95) - 1, 0, _sampleCount - 1);
                    p95 = Math.Round(arr[idx], 1);
                }

                var avg = _total > 0 ? Math.Round(_sumMs / _total, 1) : 0;
                var errRate = _total > 0 ? Math.Round((_e4xx + _e5xx) * 100.0 / _total, 2) : 0;
                return new EndpointPerformanceSnapshot(
                    _method, _endpoint, _total, _e4xx, _e5xx, _slow,
                    avg, p95, Math.Round(_maxMs, 1), errRate, _lastSeen);
            }
        }
    }
}
