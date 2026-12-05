using System.Globalization;
using System.Text.Json;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Persistence;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using Microsoft.EntityFrameworkCore;
using PlatformEngagementService.Contracts;

namespace PlatformEngagementService.Services;

public sealed class LeaderboardAndPointsService
{
    private readonly IDbContextFactory<PlatformRelationalDbContext> _dbFactory;
    private readonly IEngagementDirectoryAndCatalogPort _directory;
    private readonly RedisFeatureStore _redis;

    public LeaderboardAndPointsService(
        IDbContextFactory<PlatformRelationalDbContext> dbFactory,
        IEngagementDirectoryAndCatalogPort directory,
        RedisFeatureStore redis)
    {
        _dbFactory = dbFactory;
        _directory = directory;
        _redis = redis;
    }

    public async Task<int> AwardPointsAsync(
        string userId,
        string ruleKey,
        string referenceType,
        string referenceId,
        string? courseId = null,
        string? examSeriesId = null,
        string? dedupeKey = null,
        string? timeZoneId = "UTC",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(ruleKey))
            return 0;

        var now = DateTime.UtcNow;
        var (_, _, _, weekKey, monthKey) = EngagementSqlHelper.GetCalendarKeys(now, timeZoneId);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var rule = await db.PointRules.FirstOrDefaultAsync(r => r.RuleKey == ruleKey && r.IsActive, ct);
        if (rule == null || rule.Points <= 0)
            return 0;

        if (!string.IsNullOrWhiteSpace(dedupeKey))
        {
            var alreadyAwarded = await db.PointsLedger.AnyAsync(l => l.DedupeKey == dedupeKey, ct);
            if (alreadyAwarded) return 0;
        }

        if (rule.CooldownSeconds > 0)
        {
            var cooldownCutoff = now.AddSeconds(-rule.CooldownSeconds);
            var recentSameRule = await db.PointsLedger
                .AnyAsync(l => l.UserId == userId && l.RuleKey == ruleKey && l.AwardedAtUtc >= cooldownCutoff, ct);
            if (recentSameRule) return 0;
        }

        int awardedPoints = rule.Points;
        if (rule.DailyCap > 0)
        {
            var utcDayStart = now.Date;
            var todayEarned = await db.PointsLedger
                .Where(l => l.UserId == userId && l.RuleKey == ruleKey && l.AwardedAtUtc >= utcDayStart)
                .SumAsync(l => (int?)l.Points, ct) ?? 0;

            var remaining = rule.DailyCap - todayEarned;
            if (remaining <= 0) return 0;
            awardedPoints = Math.Min(awardedPoints, remaining);
        }

        await EngagementSqlHelper.EnsureUsersExistAsync(db, _directory, new[] { userId }, ct);

        var tx = new SqlPointsLedgerTransaction
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            RuleKey = ruleKey,
            Points = awardedPoints,
            CourseId = string.IsNullOrWhiteSpace(courseId) ? null : courseId.Trim(),
            ExamSeriesId = string.IsNullOrWhiteSpace(examSeriesId) ? null : examSeriesId.Trim(),
            ReferenceType = referenceType,
            ReferenceId = referenceId,
            DedupeKey = string.IsNullOrWhiteSpace(dedupeKey) ? null : dedupeKey,
            WeekKey = weekKey,
            MonthKey = monthKey,
            AwardedAtUtc = now
        };

        db.PointsLedger.Add(tx);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Unique dedupe conflict on concurrent retry -> idempotent 0
            return 0;
        }

        var profile = await db.StudentStudyProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == userId, ct);
        int streak = profile?.CurrentStreak ?? 0;
        int achievementsCount = CountAchievements(profile?.MilestonesUnlockedJson);

        var scopes = new List<(string ScopeType, string ScopeId)> { ("Global", "GLOBAL") };
        if (!string.IsNullOrWhiteSpace(tx.CourseId)) scopes.Add(("Course", tx.CourseId));
        if (!string.IsNullOrWhiteSpace(tx.ExamSeriesId)) scopes.Add(("ExamSeries", tx.ExamSeriesId));

        var periods = new[]
        {
            ("Weekly", weekKey),
            ("Monthly", monthKey),
            ("Overall", "ALL")
        };

        foreach (var (scopeType, scopeId) in scopes)
        {
            foreach (var (periodType, periodKey) in periods)
            {
                await UpsertSnapshotDeltaAsync(db, userId, periodType, periodKey, scopeType, scopeId, awardedPoints, streak, achievementsCount, ct);
                await _redis.IncrementSortedSetScoreAsync(
                    $"lb:{periodType}:{periodKey}:{scopeType}:{scopeId}",
                    userId,
                    awardedPoints,
                    periodType == "Overall" ? TimeSpan.FromDays(90) : TimeSpan.FromDays(45));
            }
        }

        await db.SaveChangesAsync(ct);
        return awardedPoints;
    }

    public async Task SyncProfileStreakOnSnapshotsAsync(
        string userId,
        int currentStreak,
        int achievementsCount,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var rows = await db.LeaderboardSnapshots
            .Where(s => s.UserId == userId)
            .ToListAsync(ct);

        if (rows.Count == 0) return;
        foreach (var r in rows)
        {
            r.CurrentStreak = currentStreak;
            r.AchievementsCount = achievementsCount;
            r.UpdatedAtUtc = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task<Models.LeaderboardPageResponseDto> GetLeaderboardAsync(
        string currentUserId,
        string period = "Weekly",
        string scope = "Global",
        string? scopeId = null,
        int page = 1,
        int pageSize = 25,
        string? periodKeyOverride = null,
        CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var normalizedPeriod = NormalizePeriod(period);
        var normalizedScope = NormalizeScope(scope);
        var resolvedScopeId = normalizedScope == "Global" ? "GLOBAL" : (scopeId?.Trim() ?? "GLOBAL");

        var (_, _, _, curWeek, curMonth) = EngagementSqlHelper.GetCalendarKeys(DateTime.UtcNow, "UTC");
        var periodKey = !string.IsNullOrWhiteSpace(periodKeyOverride)
            ? periodKeyOverride.Trim()
            : normalizedPeriod switch
            {
                "Weekly" => curWeek,
                "Monthly" => curMonth,
                _ => "ALL"
            };

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var baseQuery = db.LeaderboardSnapshots
            .AsNoTracking()
            .Where(s => s.PeriodType == normalizedPeriod &&
                        s.PeriodKey == periodKey &&
                        s.ScopeType == normalizedScope &&
                        s.ScopeId == resolvedScopeId &&
                        s.TotalPoints > 0);

        int totalEntries = await baseQuery.CountAsync(ct);
        var pageRows = await baseQuery
            .OrderByDescending(s => s.TotalPoints)
            .ThenByDescending(s => s.CurrentStreak)
            .ThenBy(s => s.UpdatedAtUtc)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        var myRow = await db.LeaderboardSnapshots
            .AsNoTracking()
            .FirstOrDefaultAsync(s =>
                s.PeriodType == normalizedPeriod &&
                s.PeriodKey == periodKey &&
                s.ScopeType == normalizedScope &&
                s.ScopeId == resolvedScopeId &&
                s.UserId == currentUserId, ct);

        int? myRank = null;
        if (myRow != null && myRow.TotalPoints > 0)
        {
            myRank = await baseQuery.CountAsync(s => s.TotalPoints > myRow.TotalPoints, ct) + 1;
        }

        var userIds = pageRows.Select(r => r.UserId).Append(currentUserId).Distinct();
        var users = await _directory.GetUsersByIdsAsync(userIds, ct);

        int startRank = (page - 1) * pageSize + 1;
        var entries = pageRows.Select((r, idx) =>
        {
            users.TryGetValue(r.UserId, out var u);
            return new Models.LeaderboardEntryDto(
                Rank: startRank + idx,
                UserId: r.UserId,
                StudentName: !string.IsNullOrWhiteSpace(u?.FullName) ? u.FullName : r.UserId,
                ProfilePicture: u?.ProfilePicture,
                Points: r.TotalPoints,
                CurrentStreak: r.CurrentStreak,
                AchievementsCount: r.AchievementsCount,
                IsCurrentUser: string.Equals(r.UserId, currentUserId, StringComparison.Ordinal));
        }).ToList();

        Models.LeaderboardEntryDto? myStanding = null;
        if (myRow != null && myRank.HasValue)
        {
            users.TryGetValue(currentUserId, out var me);
            myStanding = new Models.LeaderboardEntryDto(
                myRank.Value,
                currentUserId,
                !string.IsNullOrWhiteSpace(me?.FullName) ? me.FullName : currentUserId,
                me?.ProfilePicture,
                myRow.TotalPoints,
                myRow.CurrentStreak,
                myRow.AchievementsCount,
                true);
        }

        return new Models.LeaderboardPageResponseDto(
            normalizedPeriod,
            periodKey,
            normalizedScope,
            resolvedScopeId,
            page,
            pageSize,
            totalEntries,
            myStanding,
            entries);
    }

    public async Task<object> GetMyPointsSummaryAsync(string userId, CancellationToken ct = default)
    {
        var (_, _, _, weekKey, monthKey) = EngagementSqlHelper.GetCalendarKeys(DateTime.UtcNow, "UTC");
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var mySnaps = await db.LeaderboardSnapshots
            .AsNoTracking()
            .Where(s => s.UserId == userId && s.ScopeType == "Global" &&
                        ((s.PeriodType == "Weekly" && s.PeriodKey == weekKey) ||
                         (s.PeriodType == "Monthly" && s.PeriodKey == monthKey) ||
                         (s.PeriodType == "Overall" && s.PeriodKey == "ALL")))
            .ToListAsync(ct);

        long weeklyPts = mySnaps.FirstOrDefault(s => s.PeriodType == "Weekly")?.TotalPoints ?? 0;
        long monthlyPts = mySnaps.FirstOrDefault(s => s.PeriodType == "Monthly")?.TotalPoints ?? 0;
        long overallPts = mySnaps.FirstOrDefault(s => s.PeriodType == "Overall")?.TotalPoints ?? 0;

        int? weeklyRank = weeklyPts > 0
            ? await db.LeaderboardSnapshots.CountAsync(s => s.PeriodType == "Weekly" && s.PeriodKey == weekKey && s.ScopeType == "Global" && s.TotalPoints > weeklyPts, ct) + 1
            : null;
        int? overallRank = overallPts > 0
            ? await db.LeaderboardSnapshots.CountAsync(s => s.PeriodType == "Overall" && s.PeriodKey == "ALL" && s.ScopeType == "Global" && s.TotalPoints > overallPts, ct) + 1
            : null;

        var transactions = await db.PointsLedger
            .AsNoTracking()
            .Where(t => t.UserId == userId)
            .OrderByDescending(t => t.AwardedAtUtc)
            .Take(30)
            .Select(t => new
            {
                t.Id,
                t.RuleKey,
                t.Points,
                t.CourseId,
                t.ExamSeriesId,
                t.ReferenceType,
                t.ReferenceId,
                t.AwardedAtUtc
            })
            .ToListAsync(ct);

        return new
        {
            weekKey,
            monthKey,
            weeklyPoints = weeklyPts,
            monthlyPoints = monthlyPts,
            overallPoints = overallPts,
            weeklyRank,
            overallRank,
            recentTransactions = transactions
        };
    }

    public async Task<List<SqlPointRule>> GetPointRulesAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.PointRules.AsNoTracking().OrderBy(r => r.RuleKey).ToListAsync(ct);
    }

    public async Task<(bool Found, SqlPointRule? Rule)> UpdatePointRuleAsync(
        string ruleKey,
        Models.UpdatePointRuleRequest request,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var rule = await db.PointRules.FirstOrDefaultAsync(r => r.RuleKey == ruleKey, ct);
        if (rule == null) return (false, null);

        rule.Points = request.Points;
        rule.DailyCap = request.DailyCap;
        rule.CooldownSeconds = request.CooldownSeconds;
        rule.IsActive = request.IsActive;
        rule.UpdatedAtUtc = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        return (true, rule);
    }

    private static async Task UpsertSnapshotDeltaAsync(
        PlatformRelationalDbContext db,
        string userId,
        string periodType,
        string periodKey,
        string scopeType,
        string scopeId,
        int pointsDelta,
        int currentStreak,
        int achievementsCount,
        CancellationToken ct)
    {
        var snap = await db.LeaderboardSnapshots.FirstOrDefaultAsync(s =>
            s.PeriodType == periodType &&
            s.PeriodKey == periodKey &&
            s.ScopeType == scopeType &&
            s.ScopeId == scopeId &&
            s.UserId == userId, ct);

        if (snap == null)
        {
            db.LeaderboardSnapshots.Add(new SqlLeaderboardSnapshot
            {
                Id = Guid.NewGuid(),
                PeriodType = periodType,
                PeriodKey = periodKey,
                ScopeType = scopeType,
                ScopeId = scopeId,
                UserId = userId,
                TotalPoints = pointsDelta,
                CurrentStreak = currentStreak,
                AchievementsCount = achievementsCount,
                UpdatedAtUtc = DateTime.UtcNow
            });
        }
        else
        {
            snap.TotalPoints += pointsDelta;
            snap.CurrentStreak = Math.Max(snap.CurrentStreak, currentStreak);
            snap.AchievementsCount = Math.Max(snap.AchievementsCount, achievementsCount);
            snap.UpdatedAtUtc = DateTime.UtcNow;
        }
    }

    private static int CountAchievements(string? milestonesJson)
    {
        if (string.IsNullOrWhiteSpace(milestonesJson)) return 0;
        try
        {
            return JsonSerializer.Deserialize<List<int>>(milestonesJson)?.Count ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    private static string NormalizePeriod(string? period) =>
        period?.Trim().ToLowerInvariant() switch
        {
            "monthly" or "month" => "Monthly",
            "overall" or "all" => "Overall",
            _ => "Weekly"
        };

    private static string NormalizeScope(string? scope) =>
        scope?.Trim().ToLowerInvariant() switch
        {
            "course" => "Course",
            "series" or "examseries" or "exam-series" => "ExamSeries",
            _ => "Global"
        };
}
