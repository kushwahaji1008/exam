using System.Diagnostics;
using System.Text;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Persistence;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using ExamPlatform.BuildingBlocks.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MongoDB.Driver;
using PlatformEngagementService.Contracts;
using PlatformEngagementService.Models;
using PlatformEngagementService.Services;

namespace PlatformEngagementService.Controllers.V1;

[ApiVersion("1.0")]
[ApiController]
[Route("api/v{version:apiVersion}/monitoring")]
[Authorize]
public sealed class TrafficAndHealthController : ControllerBase
{
    private readonly ITrafficTelemetryStore _traffic;
    private readonly ISystemHealthProvider _systemHealth;
    private readonly IDbContextFactory<PlatformRelationalDbContext> _dbFactory;
    private readonly IEngagementDirectoryAndCatalogPort _directory;
    private readonly IPlatformCache? _cache;
    private readonly MongoBackgroundJobQueue? _jobQueue;

    public TrafficAndHealthController(
        ITrafficTelemetryStore traffic,
        ISystemHealthProvider systemHealth,
        IDbContextFactory<PlatformRelationalDbContext> dbFactory,
        IEngagementDirectoryAndCatalogPort directory,
        IPlatformCache? cache = null,
        MongoBackgroundJobQueue? jobQueue = null)
    {
        _traffic = traffic;
        _systemHealth = systemHealth;
        _dbFactory = dbFactory;
        _directory = directory;
        _cache = cache;
        _jobQueue = jobQueue;
    }

    // ==========================================
    // 1. LIVE TRAFFIC & API PERFORMANCE
    // ==========================================

    [HttpGet("traffic/live")]
    [RequirePermission(PlatformPermissions.MonitoringTrafficView)]
    public IActionResult GetLiveTraffic([FromQuery] int topEndpoints = 20)
    {
        return Ok(_traffic.GetLiveSnapshot(Math.Clamp(topEndpoints, 1, 100)));
    }

    [HttpGet("traffic/endpoints")]
    [RequirePermission(PlatformPermissions.MonitoringApiView)]
    public IActionResult GetEndpointPerformance([FromQuery] int limit = 100, [FromQuery] string? search = null)
    {
        var list = _traffic.GetEndpointStats(Math.Clamp(limit, 1, 250));
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            list = list.Where(e =>
                e.Endpoint.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                e.Method.Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        return Ok(new { endpoints = list, generatedAtUtc = DateTime.UtcNow });
    }

    [HttpGet("traffic/history")]
    [RequirePermission(PlatformPermissions.MonitoringTrafficView)]
    public async Task<IActionResult> GetTrafficHistory(
        [FromQuery] DateTime? fromUtc = null,
        [FromQuery] DateTime? toUtc = null,
        [FromQuery] string? endpoint = null,
        CancellationToken ct = default)
    {
        var start = fromUtc ?? DateTime.UtcNow.AddHours(-24);
        var end = toUtc ?? DateTime.UtcNow;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var q = db.TrafficBuckets.AsNoTracking().Where(t => t.BucketStartUtc >= start && t.BucketStartUtc <= end);
        if (!string.IsNullOrWhiteSpace(endpoint))
            q = q.Where(t => t.Endpoint.Contains(endpoint.Trim()));

        var rows = await q.OrderBy(t => t.BucketStartUtc).Take(5000).ToListAsync(ct);
        var series = rows
            .GroupBy(r => new DateTime(r.BucketStartUtc.Year, r.BucketStartUtc.Month, r.BucketStartUtc.Day, r.BucketStartUtc.Hour, r.BucketStartUtc.Minute, 0, DateTimeKind.Utc))
            .OrderBy(g => g.Key)
            .Select(g => new
            {
                timestampUtc = g.Key,
                requests = g.Sum(x => x.RequestCount),
                errors4xx = g.Sum(x => x.Error4xxCount),
                errors5xx = g.Sum(x => x.Error5xxCount),
                rateLimited = g.Sum(x => x.RateLimitCount),
                slowRequests = g.Sum(x => x.SlowRequestCount),
                avgLatencyMs = g.Sum(x => x.RequestCount) > 0
                    ? Math.Round(g.Sum(x => x.TotalDurationMs) / g.Sum(x => x.RequestCount), 1)
                    : 0,
                maxLatencyMs = Math.Round(g.Max(x => x.MaxDurationMs), 1)
            }).ToList();

        return Ok(new { fromUtc = start, toUtc = end, totalBuckets = rows.Count, series });
    }

    [HttpGet("traffic/anomalies")]
    [RequirePermission(PlatformPermissions.MonitoringTrafficView)]
    public IActionResult GetTrafficAnomalies([FromQuery] int limit = 50)
    {
        return Ok(new
        {
            thresholds = _traffic.GetThresholds(),
            anomalies = _traffic.GetRecentAnomalies(Math.Clamp(limit, 1, 100))
        });
    }

    // ==========================================
    // 2. SYSTEM HEALTH & INFRASTRUCTURE
    // ==========================================

    [HttpGet("system-health")]
    [RequirePermission(PlatformPermissions.MonitoringHealthView)]
    public async Task<IActionResult> GetSystemHealth(CancellationToken ct = default)
    {
        var os = _systemHealth.CaptureMetrics();
        var mongoHealth = await _directory.GetMongoHealthSummaryAsync(ct);
        var traffic = _traffic.GetLiveSnapshot(1);

        var sqlSw = Stopwatch.StartNew();
        bool sqlOk;
        int activeSqlSessions = 0;
        long openAlerts = 0;
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            sqlOk = await db.Database.CanConnectAsync(ct);
            if (sqlOk)
            {
                activeSqlSessions = await db.UserSessions.CountAsync(s => s.IsActive && s.ExpiresAtUtc > DateTime.UtcNow, ct);
                openAlerts = await db.SecurityAlerts.CountAsync(a => a.Status == "Open", ct);
            }
        }
        catch
        {
            sqlOk = false;
        }
        sqlSw.Stop();

        var cacheStats = _cache?.GetStats();
        long pendingJobs = 0;
        long deadLetters = 0;
        if (_jobQueue != null)
        {
            try
            {
                var pendingFilter = Builders<OutboxMessage>.Filter.In(
                    j => j.Status,
                    new[] { OutboxMessageStatus.Pending, OutboxMessageStatus.Processing });
                pendingJobs = await _jobQueue.Jobs.CountDocumentsAsync(pendingFilter, cancellationToken: ct);
            }
            catch
            {
                // Ignore if collection unavailable
            }
            try
            {
                deadLetters = await _jobQueue.Database
                    .GetCollection<DeadLetterOutboxMessage>(MongoOutboxProcessor.DefaultDeadLetterCollection)
                    .CountDocumentsAsync(Builders<DeadLetterOutboxMessage>.Filter.Empty, cancellationToken: ct);
            }
            catch
            {
                // Ignore if collection unavailable
            }
        }

        int onlineUsers = 0;
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var threshold = DateTime.UtcNow.AddSeconds(-PresenceAndMonitoringService.DefaultHeartbeatWindowSeconds);
            onlineUsers = await db.UserLivePresences.CountAsync(p => p.IsTabActive && p.LastHeartbeatAtUtc >= threshold, ct);
        }
        catch
        {
            onlineUsers = 0;
        }

        return Ok(new
        {
            status = mongoHealth.Reachable && sqlOk ? "Healthy" : "Degraded",
            os,
            dependencies = new
            {
                mongodb = mongoHealth,
                relationalDatabase = new
                {
                    reachable = sqlOk,
                    pingLatencyMs = Math.Round(sqlSw.Elapsed.TotalMilliseconds, 2)
                },
                redis = cacheStats == null ? null : new
                {
                    configured = cacheStats.RedisConfigured,
                    available = cacheStats.RedisAvailable,
                    hits = cacheStats.Hits,
                    misses = cacheStats.Misses,
                    errors = cacheStats.RedisErrors,
                    fallbacks = cacheStats.FallbackServed
                }
            },
            queues = new { pendingJobs, deadLetters },
            realtime = new
            {
                onlineUsers,
                activeSessions = activeSqlSessions,
                activeHttpRequests = traffic.ActiveRequests,
                rps = traffic.RequestsPerSecond,
                avgLatencyMs = traffic.AvgResponseTimeMs,
                error5xxTotal = traffic.TotalFailed5xxSinceBoot,
                openAlerts
            }
        });
    }

    [HttpGet("system-health/history")]
    [RequirePermission(PlatformPermissions.MonitoringHealthView)]
    public async Task<IActionResult> GetSystemHealthHistory(
        [FromQuery] DateTime? fromUtc = null,
        [FromQuery] DateTime? toUtc = null,
        CancellationToken ct = default)
    {
        var start = fromUtc ?? DateTime.UtcNow.AddHours(-24);
        var end = toUtc ?? DateTime.UtcNow;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var samples = await db.SystemHealthSamples
            .AsNoTracking()
            .Where(s => s.CapturedAtUtc >= start && s.CapturedAtUtc <= end)
            .OrderBy(s => s.CapturedAtUtc)
            .Take(2000)
            .ToListAsync(ct);

        return Ok(new { fromUtc = start, toUtc = end, samples });
    }

    // ==========================================
    // 3. LIVE USERS, SESSIONS & ACTIVITY EVENTS
    // ==========================================

    [HttpGet("users")]
    [RequirePermission(PlatformPermissions.MonitoringUsersView)]
    public async Task<IActionResult> GetMonitoredUsers(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        [FromQuery] bool? onlineOnly = null,
        [FromQuery] string? role = null,
        [FromQuery] string? search = null,
        CancellationToken ct = default)
    {
        var safePage = Math.Max(1, page);
        var safeSize = Math.Clamp(pageSize, 1, 100);
        var activeThreshold = DateTime.UtcNow.AddSeconds(-PresenceAndMonitoringService.DefaultHeartbeatWindowSeconds);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var presMap = (await db.UserLivePresences.AsNoTracking().ToListAsync(ct))
            .ToDictionary(p => p.UserId, StringComparer.Ordinal);

        var usersQuery = db.UserDirectory.AsNoTracking().Where(u => !u.IsDeleted);
        if (!string.IsNullOrWhiteSpace(role))
            usersQuery = usersQuery.Where(u => u.Role == role.Trim());
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLowerInvariant();
            usersQuery = usersQuery.Where(u =>
                u.FullName.ToLower().Contains(term) ||
                u.EmailNormalized.Contains(term) ||
                u.UserId.Contains(term));
        }

        var allUsers = await usersQuery.OrderBy(u => u.FullName).ToListAsync(ct);
        var enriched = allUsers.Select(u =>
        {
            presMap.TryGetValue(u.UserId, out var pres);
            var isOnline = pres != null && pres.IsTabActive && pres.LastHeartbeatAtUtc >= activeThreshold;
            return new
            {
                u.UserId,
                u.FullName,
                email = u.EmailNormalized,
                u.Role,
                u.IsActive,
                u.ProfilePicture,
                isOnline,
                currentActivity = isOnline ? pres!.CurrentActivity : "Offline",
                lastActivityAtUtc = pres?.LastHeartbeatAtUtc,
                lastIpAddress = pres?.LastIpAddress,
                connectionCount = isOnline ? pres!.ConnectionCount : 0
            };
        });

        if (onlineOnly == true)
            enriched = enriched.Where(x => x.isOnline);
        else if (onlineOnly == false)
            enriched = enriched.Where(x => !x.isOnline);

        var list = enriched.OrderByDescending(x => x.isOnline).ThenByDescending(x => x.lastActivityAtUtc).ToList();
        var total = list.Count;

        return Ok(new
        {
            totalRecords = total,
            onlineCount = list.Count(x => x.isOnline),
            offlineCount = list.Count(x => !x.isOnline),
            page = safePage,
            pageSize = safeSize,
            totalPages = (int)Math.Ceiling(total / (double)safeSize),
            data = list.Skip((safePage - 1) * safeSize).Take(safeSize).ToList()
        });
    }

    [HttpGet("sessions")]
    [RequirePermission(PlatformPermissions.MonitoringSessionsView)]
    public async Task<IActionResult> GetSessionsHistory(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        [FromQuery] bool? activeOnly = true,
        [FromQuery] string? userId = null,
        CancellationToken ct = default)
    {
        var safePage = Math.Max(1, page);
        var safeSize = Math.Clamp(pageSize, 1, 100);
        var now = DateTime.UtcNow;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var q = db.UserSessions.AsNoTracking().AsQueryable();
        if (activeOnly == true) q = q.Where(s => s.IsActive && s.ExpiresAtUtc > now);
        else if (activeOnly == false) q = q.Where(s => !s.IsActive || s.ExpiresAtUtc <= now);
        if (!string.IsNullOrWhiteSpace(userId)) q = q.Where(s => s.UserId == userId.Trim());

        var total = await q.CountAsync(ct);
        var rows = await q.OrderByDescending(s => s.StartedAtUtc)
            .Skip((safePage - 1) * safeSize)
            .Take(safeSize)
            .ToListAsync(ct);

        var uids = rows.Select(r => r.UserId).Distinct().ToList();
        var userMap = uids.Count > 0 ? await _directory.GetUsersByIdsAsync(uids, ct) : new Dictionary<string, ConnectionUserSummaryDto>();

        var data = rows.Select(s =>
        {
            userMap.TryGetValue(s.UserId, out var u);
            var end = s.RevokedAtUtc ?? (s.IsActive ? now : s.LastActivityAtUtc);
            return new
            {
                s.SessionId,
                s.UserId,
                fullName = u?.FullName ?? s.UserId,
                email = u?.Email ?? "",
                role = u?.Role ?? "Student",
                s.IpAddress,
                s.DeviceInfo,
                s.StartedAtUtc,
                s.LastActivityAtUtc,
                s.ExpiresAtUtc,
                s.RevokedAtUtc,
                s.RevokedReason,
                s.IsActive,
                s.MfaVerified,
                durationSeconds = Math.Max(0, (long)(end - s.StartedAtUtc).TotalSeconds)
            };
        });

        return Ok(new { totalRecords = total, page = safePage, pageSize = safeSize, totalPages = (int)Math.Ceiling(total / (double)safeSize), data });
    }

    [HttpGet("activity-events")]
    [RequirePermission(PlatformPermissions.MonitoringActivityView)]
    public async Task<IActionResult> GetActivityEvents(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 30,
        [FromQuery] string? userId = null,
        [FromQuery] string? eventType = null,
        [FromQuery] DateTime? fromUtc = null,
        [FromQuery] DateTime? toUtc = null,
        CancellationToken ct = default)
    {
        var safePage = Math.Max(1, page);
        var safeSize = Math.Clamp(pageSize, 1, 100);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var q = db.ActivityEvents.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(userId)) q = q.Where(e => e.UserId == userId.Trim());
        if (!string.IsNullOrWhiteSpace(eventType)) q = q.Where(e => e.EventType.Contains(eventType.Trim()));
        if (fromUtc.HasValue) q = q.Where(e => e.OccurredAtUtc >= fromUtc.Value);
        if (toUtc.HasValue) q = q.Where(e => e.OccurredAtUtc <= toUtc.Value);

        var total = await q.CountAsync(ct);
        var data = await q.OrderByDescending(e => e.OccurredAtUtc)
            .Skip((safePage - 1) * safeSize)
            .Take(safeSize)
            .ToListAsync(ct);

        return Ok(new { totalRecords = total, page = safePage, pageSize = safeSize, totalPages = (int)Math.Ceiling(total / (double)safeSize), data });
    }

    // ==========================================
    // 4. MONITORING REPORTS & EXPORT
    // ==========================================

    [HttpGet("reports/summary")]
    [RequirePermission(PlatformPermissions.MonitoringReportsView)]
    public async Task<IActionResult> GetMonitoringSummaryReport(
        [FromQuery] DateTime? fromUtc = null,
        [FromQuery] DateTime? toUtc = null,
        CancellationToken ct = default)
    {
        var start = fromUtc ?? DateTime.UtcNow.AddDays(-7);
        var end = toUtc ?? DateTime.UtcNow;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var traffic = await db.TrafficBuckets.AsNoTracking()
            .Where(t => t.BucketStartUtc >= start && t.BucketStartUtc <= end)
            .ToListAsync(ct);

        var totalRequests = traffic.Sum(t => t.RequestCount);
        var total4xx = traffic.Sum(t => t.Error4xxCount);
        var total5xx = traffic.Sum(t => t.Error5xxCount);
        var totalSlow = traffic.Sum(t => t.SlowRequestCount);
        var totalRateLimited = traffic.Sum(t => t.RateLimitCount);
        var avgLatency = totalRequests > 0 ? Math.Round(traffic.Sum(t => t.TotalDurationMs) / totalRequests, 1) : 0;

        var activityCount = await db.ActivityEvents.CountAsync(e => e.OccurredAtUtc >= start && e.OccurredAtUtc <= end, ct);
        var alertsCount = await db.SecurityAlerts.CountAsync(a => a.LastSeenAtUtc >= start && a.LastSeenAtUtc <= end, ct);
        var openAlerts = await db.SecurityAlerts.CountAsync(a => a.Status == "Open", ct);
        var sessionsCount = await db.UserSessions.CountAsync(s => s.StartedAtUtc >= start && s.StartedAtUtc <= end, ct);

        return Ok(new
        {
            fromUtc = start,
            toUtc = end,
            totalRequests,
            total4xx,
            total5xx,
            totalRateLimited,
            totalSlow,
            avgLatencyMs = avgLatency,
            errorRatePct = totalRequests > 0 ? Math.Round((total4xx + total5xx) * 100.0 / totalRequests, 2) : 0,
            totalActivityEvents = activityCount,
            totalSessionsStarted = sessionsCount,
            alertsInPeriod = alertsCount,
            currentlyOpenAlerts = openAlerts
        });
    }

    [HttpGet("reports/export")]
    [RequirePermission(PlatformPermissions.ReportsExport)]
    public async Task<IActionResult> ExportTrafficReportCsv(
        [FromQuery] DateTime? fromUtc = null,
        [FromQuery] DateTime? toUtc = null,
        CancellationToken ct = default)
    {
        var start = fromUtc ?? DateTime.UtcNow.AddDays(-7);
        var end = toUtc ?? DateTime.UtcNow;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var rows = await db.TrafficBuckets.AsNoTracking()
            .Where(t => t.BucketStartUtc >= start && t.BucketStartUtc <= end)
            .OrderByDescending(t => t.BucketStartUtc)
            .Take(5000)
            .ToListAsync(ct);

        var sb = new StringBuilder();
        sb.AppendLine("BucketStartUtc,HttpMethod,Endpoint,RequestCount,Error4xxCount,Error5xxCount,RateLimitCount,SlowRequestCount,AvgDurationMs,MaxDurationMs,BytesIn,BytesOut");
        foreach (var r in rows)
        {
            var avg = r.RequestCount > 0 ? Math.Round(r.TotalDurationMs / r.RequestCount, 2) : 0;
            sb.AppendJoin(',',
                CsvSecuritySanitizer.EscapeCell(r.BucketStartUtc.ToString("O")),
                CsvSecuritySanitizer.EscapeCell(r.HttpMethod),
                CsvSecuritySanitizer.EscapeCell(r.Endpoint),
                r.RequestCount.ToString(),
                r.Error4xxCount.ToString(),
                r.Error5xxCount.ToString(),
                r.RateLimitCount.ToString(),
                r.SlowRequestCount.ToString(),
                avg.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Math.Round(r.MaxDurationMs, 2).ToString(System.Globalization.CultureInfo.InvariantCulture),
                r.BytesIn.ToString(),
                r.BytesOut.ToString());
            sb.AppendLine();
        }
        return File(Encoding.UTF8.GetBytes(sb.ToString()), "text/csv; charset=utf-8", $"traffic-report-{DateTime.UtcNow:yyyyMMdd-HHmmss}.csv");
    }
}
