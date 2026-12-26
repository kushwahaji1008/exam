using System.Text.Json;
using AuthService.Models;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using Microsoft.EntityFrameworkCore;
using MongoDB.Driver;

namespace AuthService.Services;

public sealed class SecurityPolicyAndAlertsService : ISecurityPolicyProvider, ISecurityAlertSink
{
    private const string DefaultPolicyKey = "DEFAULT";
    private readonly MongoDbService _mongoDb;
    private readonly IDbContextFactory<PlatformRelationalDbContext>? _dbFactory;
    private readonly ITrafficTelemetryStore? _trafficStore;
    private readonly IRealtimeNotificationDispatcher? _dispatcher;
    private readonly IPlatformCache? _cache;
    private readonly ILogger<SecurityPolicyAndAlertsService>? _logger;

    public SecurityPolicyAndAlertsService(
        MongoDbService mongoDb,
        IDbContextFactory<PlatformRelationalDbContext>? dbFactory = null,
        ITrafficTelemetryStore? trafficStore = null,
        IRealtimeNotificationDispatcher? dispatcher = null,
        IPlatformCache? cache = null,
        ILogger<SecurityPolicyAndAlertsService>? logger = null)
    {
        _mongoDb = mongoDb;
        _dbFactory = dbFactory;
        _trafficStore = trafficStore;
        _dispatcher = dispatcher;
        _cache = cache;
        _logger = logger;
    }

    public async Task<SecurityPolicyDocument> GetPolicyDocumentAsync(CancellationToken ct = default)
    {
        var doc = await _mongoDb.SecurityPolicies
            .Find(p => p.PolicyKey == DefaultPolicyKey)
            .FirstOrDefaultAsync(ct);

        if (doc != null)
            return doc;

        doc = new SecurityPolicyDocument { PolicyKey = DefaultPolicyKey };
        try
        {
            await _mongoDb.SecurityPolicies.ReplaceOneAsync(
                p => p.PolicyKey == DefaultPolicyKey,
                doc,
                new ReplaceOptions { IsUpsert = true },
                ct);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Non-fatal upsert race creating default security policy.");
        }
        return doc;
    }

    public async Task<SecurityPolicySnapshot> GetPolicyAsync(CancellationToken cancellationToken = default)
    {
        const string cacheKey = "security:policy:default";
        if (_cache != null)
        {
            var cached = await _cache.GetOrCreateAsync(
                cacheKey,
                async ct => ToSnapshot(await GetPolicyDocumentAsync(ct)),
                TimeSpan.FromSeconds(30),
                cancellationToken);
            if (cached != null) return cached;
        }

        return ToSnapshot(await GetPolicyDocumentAsync(cancellationToken));
    }

    public async Task<SecurityPolicyDocument> UpdatePolicyAsync(
        UpdateSecurityPolicyRequest req,
        string actorUserId,
        CancellationToken ct = default)
    {
        var doc = new SecurityPolicyDocument
        {
            PolicyKey = DefaultPolicyKey,
            EnforceAdminMfa = req.EnforceAdminMfa,
            EnforceSuperAdminMfa = true, // SuperAdmin mandatory 2FA can NEVER be turned off
            PasswordMinLength = Math.Clamp(req.PasswordMinLength, 6, 64),
            PasswordRequireUppercase = req.PasswordRequireUppercase,
            PasswordRequireLowercase = req.PasswordRequireLowercase,
            PasswordRequireDigit = req.PasswordRequireDigit,
            PasswordRequireSymbol = req.PasswordRequireSymbol,
            MaxFailedLoginAttempts = Math.Clamp(req.MaxFailedLoginAttempts, 3, 50),
            LockoutDurationMinutes = Math.Clamp(req.LockoutDurationMinutes, 1, 1440),
            SessionTimeoutMinutes = Math.Clamp(req.SessionTimeoutMinutes, 15, 43200),
            AccessTokenLifetimeMinutes = Math.Clamp(req.AccessTokenLifetimeMinutes, 5, 1440),
            ReauthTokenLifetimeMinutes = Math.Clamp(req.ReauthTokenLifetimeMinutes, 1, 30),
            AuditRetentionDays = Math.Clamp(req.AuditRetentionDays, 7, 3650),
            TrafficRetentionDays = Math.Clamp(req.TrafficRetentionDays, 7, 730),
            ActivityRetentionDays = Math.Clamp(req.ActivityRetentionDays, 7, 730),
            SpikeRpmThreshold = Math.Clamp(req.SpikeRpmThreshold, 20, 100000),
            FailedBurstThreshold = Math.Clamp(req.FailedBurstThreshold, 5, 5000),
            Error5xxBurstThreshold = Math.Clamp(req.Error5xxBurstThreshold, 3, 1000),
            SlowRequestThresholdMs = Math.Clamp(req.SlowRequestThresholdMs, 100, 60000),
            UpdatedByUserId = actorUserId,
            UpdatedAtUtc = DateTime.UtcNow
        };

        await _mongoDb.SecurityPolicies.ReplaceOneAsync(
            p => p.PolicyKey == DefaultPolicyKey,
            doc,
            new ReplaceOptions { IsUpsert = true },
            ct);

        if (_dbFactory != null)
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var sql = await db.SecurityPolicies.FirstOrDefaultAsync(p => p.PolicyKey == DefaultPolicyKey, ct);
            if (sql == null)
            {
                sql = new SqlSecurityPolicy { PolicyKey = DefaultPolicyKey };
                db.SecurityPolicies.Add(sql);
            }
            sql.EnforceAdminMfa = doc.EnforceAdminMfa;
            sql.EnforceSuperAdminMfa = true;
            sql.PasswordMinLength = doc.PasswordMinLength;
            sql.PasswordRequireUppercase = doc.PasswordRequireUppercase;
            sql.PasswordRequireLowercase = doc.PasswordRequireLowercase;
            sql.PasswordRequireDigit = doc.PasswordRequireDigit;
            sql.PasswordRequireSymbol = doc.PasswordRequireSymbol;
            sql.MaxFailedLoginAttempts = doc.MaxFailedLoginAttempts;
            sql.LockoutDurationMinutes = doc.LockoutDurationMinutes;
            sql.SessionTimeoutMinutes = doc.SessionTimeoutMinutes;
            sql.AccessTokenLifetimeMinutes = doc.AccessTokenLifetimeMinutes;
            sql.ReauthTokenLifetimeMinutes = doc.ReauthTokenLifetimeMinutes;
            sql.AuditRetentionDays = doc.AuditRetentionDays;
            sql.TrafficRetentionDays = doc.TrafficRetentionDays;
            sql.ActivityRetentionDays = doc.ActivityRetentionDays;
            sql.SpikeRpmThreshold = doc.SpikeRpmThreshold;
            sql.FailedBurstThreshold = doc.FailedBurstThreshold;
            sql.Error5xxBurstThreshold = doc.Error5xxBurstThreshold;
            sql.SlowRequestThresholdMs = doc.SlowRequestThresholdMs;
            sql.UpdatedByUserId = actorUserId;
            sql.UpdatedAtUtc = doc.UpdatedAtUtc;
            await db.SaveChangesAsync(ct);
        }

        _trafficStore?.UpdateThresholds(new TrafficAlertThresholds(
            doc.SpikeRpmThreshold,
            doc.FailedBurstThreshold,
            doc.Error5xxBurstThreshold,
            Math.Max(5, doc.FailedBurstThreshold / 2),
            doc.SlowRequestThresholdMs));

        if (_cache != null)
            await _cache.RemoveAsync("security:policy:default", ct);

        return doc;
    }

    public async Task RaiseAlertAsync(PendingSecurityAlert alert, CancellationToken cancellationToken = default)
    {
        if (_dbFactory == null) return;
        try
        {
            var now = DateTime.UtcNow;
            var dedupeWindow = now.AddMinutes(-10);

            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            var existing = await db.SecurityAlerts
                .FirstOrDefaultAsync(a =>
                    a.Status == "Open" &&
                    a.AlertType == alert.AlertType &&
                    a.SourceIp == alert.SourceIp &&
                    a.Endpoint == alert.Endpoint &&
                    a.LastSeenAtUtc >= dedupeWindow,
                    cancellationToken);

            if (existing != null)
            {
                existing.OccurrenceCount += 1;
                existing.LastSeenAtUtc = now;
                existing.Description = alert.Description;
                await db.SaveChangesAsync(cancellationToken);
            }
            else
            {
                existing = new SqlSecurityAlert
                {
                    Id = Guid.NewGuid(),
                    AlertType = alert.AlertType,
                    Severity = string.IsNullOrWhiteSpace(alert.Severity) ? "Medium" : alert.Severity,
                    Status = "Open",
                    Title = alert.Title,
                    Description = alert.Description,
                    SourceIp = alert.SourceIp,
                    UserId = alert.UserId,
                    Endpoint = alert.Endpoint,
                    MetadataJson = alert.MetadataJson,
                    OccurrenceCount = 1,
                    FirstSeenAtUtc = now,
                    LastSeenAtUtc = now
                };
                db.SecurityAlerts.Add(existing);
                await db.SaveChangesAsync(cancellationToken);
            }

            if (_dispatcher != null)
            {
                await _dispatcher.BroadcastPresenceEventAsync("SecurityAlertRaised", new
                {
                    id = existing.Id,
                    alertType = existing.AlertType,
                    severity = existing.Severity,
                    title = existing.Title,
                    occurrenceCount = existing.OccurrenceCount,
                    lastSeenAtUtc = existing.LastSeenAtUtc
                }, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Non-fatal failure persisting security alert {AlertType}.", alert.AlertType);
        }
    }

    public async Task<object> GetAlertsAsync(
        int page = 1,
        int pageSize = 25,
        string? status = null,
        string? severity = null,
        string? alertType = null,
        CancellationToken ct = default)
    {
        if (_dbFactory == null)
            return new { totalRecords = 0, page = 1, pageSize, totalPages = 0, data = Array.Empty<object>() };

        var safePage = Math.Max(1, page);
        var safeSize = Math.Clamp(pageSize, 1, 100);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var query = db.SecurityAlerts.AsNoTracking().AsQueryable();

        if (!string.IsNullOrWhiteSpace(status))
            query = query.Where(a => a.Status == status);
        if (!string.IsNullOrWhiteSpace(severity))
            query = query.Where(a => a.Severity == severity);
        if (!string.IsNullOrWhiteSpace(alertType))
            query = query.Where(a => a.AlertType == alertType);

        var total = await query.CountAsync(ct);
        var items = await query
            .OrderByDescending(a => a.LastSeenAtUtc)
            .Skip((safePage - 1) * safeSize)
            .Take(safeSize)
            .ToListAsync(ct);

        return new
        {
            totalRecords = total,
            page = safePage,
            pageSize = safeSize,
            totalPages = (int)Math.Ceiling(total / (double)safeSize),
            data = items
        };
    }

    public async Task<SqlSecurityAlert?> AcknowledgeAlertAsync(Guid alertId, string actorUserId, CancellationToken ct = default)
    {
        if (_dbFactory == null) return null;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var alert = await db.SecurityAlerts.FirstOrDefaultAsync(a => a.Id == alertId, ct);
        if (alert == null) return null;
        alert.Status = "Acknowledged";
        alert.ResolvedByUserId = actorUserId;
        await db.SaveChangesAsync(ct);
        return alert;
    }

    public async Task<SqlSecurityAlert?> ResolveAlertAsync(Guid alertId, string status, string? note, string actorUserId, CancellationToken ct = default)
    {
        if (_dbFactory == null) return null;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var alert = await db.SecurityAlerts.FirstOrDefaultAsync(a => a.Id == alertId, ct);
        if (alert == null) return null;
        alert.Status = status is "Dismissed" ? "Dismissed" : "Resolved";
        alert.ResolvedByUserId = actorUserId;
        alert.ResolvedAtUtc = DateTime.UtcNow;
        alert.ResolutionNote = note;
        await db.SaveChangesAsync(ct);
        return alert;
    }

    public async Task<List<object>> GetApplicationSettingsAsync(CancellationToken ct = default)
    {
        var docs = await _mongoDb.ApplicationSettings.Find(_ => true)
            .SortBy(s => s.Category)
            .ThenBy(s => s.SettingKey)
            .ToListAsync(ct);

        return docs.Select(d => (object)new
        {
            d.SettingKey,
            d.Category,
            ValueJson = d.IsSecret ? "\"[REDACTED]\"" : d.ValueJson,
            d.Description,
            d.IsSecret,
            d.UpdatedByUserId,
            d.UpdatedAtUtc
        }).ToList();
    }

    public async Task<ApplicationSettingDocument> UpsertApplicationSettingAsync(
        string key,
        UpsertApplicationSettingRequest req,
        string actorUserId,
        CancellationToken ct = default)
    {
        // Validate JSON syntax
        using (JsonDocument.Parse(req.ValueJson)) { }

        var doc = new ApplicationSettingDocument
        {
            SettingKey = key.Trim(),
            Category = string.IsNullOrWhiteSpace(req.Category) ? "General" : req.Category.Trim(),
            ValueJson = req.ValueJson,
            Description = req.Description,
            IsSecret = req.IsSecret,
            UpdatedByUserId = actorUserId,
            UpdatedAtUtc = DateTime.UtcNow
        };

        await _mongoDb.ApplicationSettings.ReplaceOneAsync(
            s => s.SettingKey == doc.SettingKey,
            doc,
            new ReplaceOptions { IsUpsert = true },
            ct);

        if (_dbFactory != null)
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var sql = await db.ApplicationSettings.FirstOrDefaultAsync(s => s.SettingKey == doc.SettingKey, ct);
            if (sql == null)
            {
                sql = new SqlApplicationSetting { SettingKey = doc.SettingKey };
                db.ApplicationSettings.Add(sql);
            }
            sql.Category = doc.Category;
            sql.ValueJson = doc.ValueJson;
            sql.Description = doc.Description;
            sql.IsSecret = doc.IsSecret;
            sql.UpdatedByUserId = actorUserId;
            sql.UpdatedAtUtc = doc.UpdatedAtUtc;
            await db.SaveChangesAsync(ct);
        }

        return doc;
    }

    private static SecurityPolicySnapshot ToSnapshot(SecurityPolicyDocument d) => new(
        d.EnforceAdminMfa,
        true,
        d.PasswordMinLength,
        d.PasswordRequireUppercase,
        d.PasswordRequireLowercase,
        d.PasswordRequireDigit,
        d.PasswordRequireSymbol,
        d.MaxFailedLoginAttempts,
        d.LockoutDurationMinutes,
        d.SessionTimeoutMinutes,
        d.AccessTokenLifetimeMinutes,
        d.ReauthTokenLifetimeMinutes,
        d.AuditRetentionDays,
        d.TrafficRetentionDays,
        d.ActivityRetentionDays,
        d.SpikeRpmThreshold,
        d.FailedBurstThreshold,
        d.Error5xxBurstThreshold,
        d.SlowRequestThresholdMs);
}
