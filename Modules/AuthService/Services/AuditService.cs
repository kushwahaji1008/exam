using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AuthService.Models;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using ExamPlatform.BuildingBlocks.Security;
using Microsoft.EntityFrameworkCore;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AuthService.Services;

/// <summary>
/// Append-only, tamper-evident SHA-256 hash-chained audit logging & security event service.
/// Mirrors immutable audit entries to PostgreSQL/SQLite (auth_sec.audit_logs_immutable).
/// </summary>
public class AuditService : IPlatformAuditLogger
{
    private const string GenesisHash = "0000000000000000000000000000000000000000000000000000000000000000";
    private static readonly SemaphoreSlim ChainLock = new(1, 1);

    private readonly MongoDbService _mongoDb;
    private readonly IDbContextFactory<PlatformRelationalDbContext>? _dbFactory;
    private readonly ILogger<AuditService>? _logger;

    public AuditService(
        MongoDbService mongoDb,
        ILogger<AuditService>? logger = null,
        IDbContextFactory<PlatformRelationalDbContext>? dbFactory = null)
    {
        _mongoDb = mongoDb;
        _logger = logger;
        _dbFactory = dbFactory;
    }

    // ==========================================
    // 1. TAMPER-EVIDENT AUDIT LOGGING
    // ==========================================

    public async Task LogAsync(AuditLogEntry entry, CancellationToken cancellationToken = default)
    {
        var rawNow = DateTime.UtcNow;
        var now = new DateTime(rawNow.Ticks - (rawNow.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
        await ChainLock.WaitAsync(cancellationToken);
        try
        {
            long nextSeq = 1;
            string prevHash = GenesisHash;

            if (_dbFactory != null)
            {
                await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
                var latest = await db.ImmutableAuditLogs
                    .AsNoTracking()
                    .OrderByDescending(a => a.SequenceNumber)
                    .Select(a => new { a.SequenceNumber, a.RecordHash })
                    .FirstOrDefaultAsync(cancellationToken);
                if (latest != null)
                {
                    nextSeq = latest.SequenceNumber + 1;
                    prevHash = latest.RecordHash;
                }
            }
            else
            {
                var latestMongo = await _mongoDb.AuditLogs
                    .Find(_ => true)
                    .SortByDescending(a => a.SequenceNumber)
                    .Limit(1)
                    .FirstOrDefaultAsync(cancellationToken);
                if (latestMongo != null && latestMongo.SequenceNumber > 0)
                {
                    nextSeq = latestMongo.SequenceNumber + 1;
                    prevHash = string.IsNullOrWhiteSpace(latestMongo.RecordHash) ? GenesisHash : latestMongo.RecordHash;
                }
            }

            var safeDetails = SensitiveDataMasker.RedactText(entry.Details);
            var safeBefore = entry.BeforeJson == null ? null : SensitiveDataMasker.RedactText(entry.BeforeJson);
            var safeAfter = entry.AfterJson == null ? null : SensitiveDataMasker.RedactText(entry.AfterJson);
            var outcome = string.IsNullOrWhiteSpace(entry.Outcome) ? "Success" : entry.Outcome;
            var actorRole = string.IsNullOrWhiteSpace(entry.ActorRole) ? "System" : entry.ActorRole;
            var recordHash = ComputeChainHash(nextSeq, prevHash, entry.ActorUserId, actorRole, entry.Action,
                entry.ResourceType, entry.ResourceId, outcome, safeDetails, safeBefore, safeAfter, now);

            var mongoDoc = new AuditLog
            {
                Id = Guid.NewGuid().ToString(),
                SequenceNumber = nextSeq,
                UserId = entry.ActorUserId,
                ActorUserId = entry.ActorUserId,
                ActorRole = actorRole,
                ActionType = entry.Action,
                ResourceType = entry.ResourceType,
                ResourceId = entry.ResourceId,
                Outcome = outcome,
                Details = safeDetails,
                BeforeJson = safeBefore,
                AfterJson = safeAfter,
                IpAddress = entry.IpAddress,
                UserAgent = entry.UserAgent,
                CorrelationId = entry.CorrelationId,
                PreviousHash = prevHash,
                RecordHash = recordHash,
                Timestamp = now
            };

            await _mongoDb.AuditLogs.WithWriteConcern(WriteConcern.W1).InsertOneAsync(mongoDoc, cancellationToken: cancellationToken);

            if (_dbFactory != null)
            {
                await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
                db.ImmutableAuditLogs.Add(new SqlImmutableAuditLog
                {
                    Id = Guid.NewGuid(),
                    SequenceNumber = nextSeq,
                    ActorUserId = entry.ActorUserId,
                    ActorRole = actorRole,
                    Action = entry.Action,
                    ResourceType = entry.ResourceType,
                    ResourceId = entry.ResourceId,
                    Outcome = outcome,
                    Details = safeDetails.Length > 2000 ? safeDetails[..2000] : safeDetails,
                    BeforeJson = safeBefore,
                    AfterJson = safeAfter,
                    IpAddress = entry.IpAddress,
                    UserAgent = entry.UserAgent,
                    CorrelationId = entry.CorrelationId,
                    PreviousHash = prevHash,
                    RecordHash = recordHash,
                    CreatedAtUtc = now
                });
                await db.SaveChangesAsync(cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Non-fatal tamper-evident audit write failure for {Action} ({Actor}).",
                entry.Action, entry.ActorUserId);
        }
        finally
        {
            ChainLock.Release();
        }
    }

    public Task LogAuditAsync(
        string userId,
        string actionType,
        string details,
        string? ipAddress = null,
        string? userAgent = null,
        string actorRole = "System",
        string resourceType = "Auth",
        string resourceId = "",
        string outcome = "Success",
        string? beforeJson = null,
        string? afterJson = null,
        string? correlationId = null) =>
        LogAsync(new AuditLogEntry(
            userId, actorRole, actionType, resourceType,
            string.IsNullOrEmpty(resourceId) ? userId : resourceId,
            outcome, details, beforeJson, afterJson, ipAddress, userAgent, correlationId));

    public async Task<object> VerifyIntegrityAsync(int maxRecords = 5000, CancellationToken ct = default)
    {
        if (_dbFactory == null)
            return new { verified = true, checkedCount = 0, source = "MongoOnly", message = "SQL immutable ledger not configured." };

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var rows = await db.ImmutableAuditLogs
            .AsNoTracking()
            .OrderBy(a => a.SequenceNumber)
            .Take(Math.Clamp(maxRecords, 1, 20000))
            .ToListAsync(ct);

        string expectedPrev = GenesisHash;
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (!string.Equals(r.PreviousHash, expectedPrev, StringComparison.Ordinal))
            {
                return new
                {
                    verified = false,
                    checkedCount = i + 1,
                    totalRows = rows.Count,
                    brokenSequence = r.SequenceNumber,
                    reason = "PreviousHash chain link mismatch detected."
                };
            }

            var recomputed = ComputeChainHash(
                r.SequenceNumber, r.PreviousHash, r.ActorUserId, r.ActorRole, r.Action,
                r.ResourceType, r.ResourceId, r.Outcome, r.Details, r.BeforeJson, r.AfterJson,
                DateTime.SpecifyKind(r.CreatedAtUtc, DateTimeKind.Utc));
            if (!string.Equals(recomputed, r.RecordHash, StringComparison.Ordinal))
            {
                return new
                {
                    verified = false,
                    checkedCount = i + 1,
                    totalRows = rows.Count,
                    brokenSequence = r.SequenceNumber,
                    reason = "RecordHash integrity digest mismatch detected."
                };
            }

            expectedPrev = r.RecordHash;
        }

        return new
        {
            verified = true,
            checkedCount = rows.Count,
            latestSequence = rows.LastOrDefault()?.SequenceNumber ?? 0,
            latestHash = expectedPrev,
            verifiedAtUtc = DateTime.UtcNow
        };
    }

    public async Task<object> GetAllAuditLogsAsync(AuditFilterRequest filter)
    {
        var page = Math.Max(1, filter.Page);
        var pageSize = Math.Clamp(filter.PageSize, 1, 100);

        var builder = Builders<AuditLog>.Filter;
        var mongoFilter = builder.Empty;

        if (!string.IsNullOrWhiteSpace(filter.UserId))
        {
            var uid = filter.UserId.Trim();
            mongoFilter &= builder.Or(builder.Eq(a => a.UserId, uid), builder.Eq(a => a.ActorUserId, uid), builder.Eq(a => a.ResourceId, uid));
        }

        if (!string.IsNullOrWhiteSpace(filter.ActionType))
            mongoFilter &= builder.Regex(a => a.ActionType, new BsonRegularExpression(Regex.Escape(filter.ActionType.Trim()), "i"));

        if (!string.IsNullOrWhiteSpace(filter.ActorRole))
            mongoFilter &= builder.Eq(a => a.ActorRole, filter.ActorRole.Trim());

        if (!string.IsNullOrWhiteSpace(filter.ResourceType))
            mongoFilter &= builder.Regex(a => a.ResourceType, new BsonRegularExpression(Regex.Escape(filter.ResourceType.Trim()), "i"));

        if (!string.IsNullOrWhiteSpace(filter.Outcome))
            mongoFilter &= builder.Eq(a => a.Outcome, filter.Outcome.Trim());

        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            var rx = new BsonRegularExpression(Regex.Escape(filter.Search.Trim()), "i");
            mongoFilter &= builder.Or(
                builder.Regex(a => a.ActionType, rx),
                builder.Regex(a => a.Details, rx),
                builder.Regex(a => a.UserId, rx),
                builder.Regex(a => a.ActorUserId, rx),
                builder.Regex(a => a.ResourceId, rx));
        }

        if (filter.StartDate.HasValue)
            mongoFilter &= builder.Gte(a => a.Timestamp, filter.StartDate.Value);

        if (filter.EndDate.HasValue)
            mongoFilter &= builder.Lte(a => a.Timestamp, filter.EndDate.Value);

        var totalRecords = await _mongoDb.AuditLogs.CountDocumentsAsync(mongoFilter);

        var logs = await _mongoDb.AuditLogs.Find(mongoFilter)
            .SortByDescending(a => a.Timestamp)
            .Skip((page - 1) * pageSize)
            .Limit(pageSize)
            .ToListAsync();

        return new
        {
            TotalRecords = totalRecords,
            Page = page,
            PageSize = pageSize,
            TotalPages = (int)Math.Ceiling(totalRecords / (double)pageSize),
            Data = logs
        };
    }

    public async Task<string> ExportAuditLogsCsvAsync(AuditFilterRequest filter)
    {
        filter.Page = 1;
        filter.PageSize = 1000;
        var sb = new StringBuilder();
        sb.AppendLine("Sequence,TimestampUtc,ActorUserId,ActorRole,ActionType,ResourceType,ResourceId,Outcome,IpAddress,Details,RecordHash");

        var builder = Builders<AuditLog>.Filter;
        var mongoFilter = builder.Empty;
        if (!string.IsNullOrWhiteSpace(filter.ActionType))
            mongoFilter &= builder.Regex(a => a.ActionType, new BsonRegularExpression(Regex.Escape(filter.ActionType.Trim()), "i"));
        if (!string.IsNullOrWhiteSpace(filter.UserId))
            mongoFilter &= builder.Eq(a => a.UserId, filter.UserId.Trim());
        if (filter.StartDate.HasValue)
            mongoFilter &= builder.Gte(a => a.Timestamp, filter.StartDate.Value);
        if (filter.EndDate.HasValue)
            mongoFilter &= builder.Lte(a => a.Timestamp, filter.EndDate.Value);

        var rows = await _mongoDb.AuditLogs.Find(mongoFilter)
            .SortByDescending(a => a.Timestamp)
            .Limit(2000)
            .ToListAsync();

        foreach (var r in rows)
        {
            sb.AppendJoin(',',
                r.SequenceNumber.ToString(),
                CsvSecuritySanitizer.EscapeCell(r.Timestamp.ToString("O")),
                CsvSecuritySanitizer.EscapeCell(r.ActorUserId.Length > 0 ? r.ActorUserId : r.UserId),
                CsvSecuritySanitizer.EscapeCell(r.ActorRole),
                CsvSecuritySanitizer.EscapeCell(r.ActionType),
                CsvSecuritySanitizer.EscapeCell(r.ResourceType),
                CsvSecuritySanitizer.EscapeCell(r.ResourceId),
                CsvSecuritySanitizer.EscapeCell(r.Outcome),
                CsvSecuritySanitizer.EscapeCell(r.IpAddress),
                CsvSecuritySanitizer.EscapeCell(r.Details),
                CsvSecuritySanitizer.EscapeCell(r.RecordHash));
            sb.AppendLine();
        }
        return sb.ToString();
    }

    public async Task<AuditLog?> GetAuditLogByIdAsync(string auditId) =>
        await _mongoDb.AuditLogs.Find(a => a.Id == auditId).FirstOrDefaultAsync();

    public async Task<object?> GetUserAuditLogsAsync(string userId, AuditFilterRequest filter)
    {
        filter.UserId = userId;
        return await GetAllAuditLogsAsync(filter);
    }

    // ==========================================
    // 2. SECURITY EVENTS
    // ==========================================

    public async Task<object> GetAllSecurityEventsAsync(SecurityEventFilterRequest filter)
    {
        var page = Math.Max(1, filter.Page);
        var pageSize = Math.Clamp(filter.PageSize, 1, 100);

        var builder = Builders<SecurityEvent>.Filter;
        var mongoFilter = builder.Empty;

        if (!string.IsNullOrWhiteSpace(filter.UserId))
            mongoFilter &= builder.Eq(s => s.UserId, filter.UserId.Trim());

        if (!string.IsNullOrWhiteSpace(filter.ActionType))
            mongoFilter &= builder.Regex(s => s.EventType, new BsonRegularExpression(Regex.Escape(filter.ActionType.Trim()), "i"));

        if (!string.IsNullOrWhiteSpace(filter.EventLevel))
            mongoFilter &= builder.Eq(s => s.EventLevel, filter.EventLevel.Trim());

        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            var rx = new BsonRegularExpression(Regex.Escape(filter.Search.Trim()), "i");
            mongoFilter &= builder.Or(
                builder.Regex(s => s.EventType, rx),
                builder.Regex(s => s.Details, rx),
                builder.Regex(s => s.UserId, rx));
        }

        if (filter.StartDate.HasValue)
            mongoFilter &= builder.Gte(s => s.Timestamp, filter.StartDate.Value);

        if (filter.EndDate.HasValue)
            mongoFilter &= builder.Lte(s => s.Timestamp, filter.EndDate.Value);

        var totalRecords = await _mongoDb.SecurityEvents.CountDocumentsAsync(mongoFilter);

        var events = await _mongoDb.SecurityEvents.Find(mongoFilter)
            .SortByDescending(s => s.Timestamp)
            .Skip((page - 1) * pageSize)
            .Limit(pageSize)
            .ToListAsync();

        return new
        {
            TotalRecords = totalRecords,
            Page = page,
            PageSize = pageSize,
            TotalPages = (int)Math.Ceiling(totalRecords / (double)pageSize),
            Data = events
        };
    }

    public async Task<SecurityEvent?> GetSecurityEventByIdAsync(string eventId) =>
        await _mongoDb.SecurityEvents.Find(s => s.Id == eventId).FirstOrDefaultAsync();

    public async Task LogSecurityEventAsync(
        string userId,
        string eventType,
        string eventLevel,
        string details,
        string? ipAddress = null,
        string? endpoint = null,
        string? correlationId = null)
    {
        var securityEvent = new SecurityEvent
        {
            UserId = userId,
            EventType = eventType,
            EventLevel = eventLevel,
            Details = SensitiveDataMasker.RedactText(details),
            IpAddress = ipAddress,
            Endpoint = endpoint,
            CorrelationId = correlationId
        };
        try
        {
            await _mongoDb.SecurityEvents.WithWriteConcern(WriteConcern.W1).InsertOneAsync(securityEvent);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Non-fatal security event log write failure for user {UserId} ({EventType}).", userId, eventType);
        }
    }

    private static string ComputeChainHash(
        long seq,
        string prevHash,
        string actorUserId,
        string actorRole,
        string action,
        string resourceType,
        string resourceId,
        string outcome,
        string details,
        string? beforeJson,
        string? afterJson,
        DateTime timestampUtc)
    {
        var utc = timestampUtc.Kind == DateTimeKind.Utc
            ? timestampUtc
            : DateTime.SpecifyKind(timestampUtc, DateTimeKind.Utc);
        var canonical = $"{seq}|{prevHash}|{actorUserId}|{actorRole}|{action}|{resourceType}|{resourceId}|{outcome}|{details}|{beforeJson ?? ""}|{afterJson ?? ""}|{utc:yyyy-MM-ddTHH:mm:ss.fffZ}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }
}
