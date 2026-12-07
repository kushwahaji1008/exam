using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using Microsoft.EntityFrameworkCore;
using PlatformEngagementService.Contracts;
using PlatformEngagementService.Models;

namespace PlatformEngagementService.Services;

public sealed class GamificationService
{
    private const string ConfigCacheKey = "gamif:config:default";
    private const string LevelsCacheKey = "gamif:levels:active";
    private const string BadgesCacheKey = "gamif:badges:active";
    private static readonly TimeSpan ConfigCacheTtl = TimeSpan.FromMinutes(10);

    private readonly IDbContextFactory<PlatformRelationalDbContext> _dbFactory;
    private readonly IEngagementDirectoryAndCatalogPort _directory;
    private readonly IRealtimeNotificationDispatcher? _notifier;
    private readonly IPlatformCache? _cache;

    public GamificationService(
        IDbContextFactory<PlatformRelationalDbContext> dbFactory,
        IEngagementDirectoryAndCatalogPort directory,
        IRealtimeNotificationDispatcher? notifier = null,
        IPlatformCache? cache = null)
    {
        _dbFactory = dbFactory;
        _directory = directory;
        _notifier = notifier;
        _cache = cache;
    }

    private async Task<SqlGamificationConfig> GetCachedConfigAsync(PlatformRelationalDbContext db, CancellationToken ct)
    {
        if (_cache != null)
        {
            var cached = await _cache.GetOrCreateAsync(
                ConfigCacheKey,
                async c => await db.GamificationConfigs.AsNoTracking().FirstOrDefaultAsync(x => x.ConfigKey == "DEFAULT", c) ?? new SqlGamificationConfig(),
                ConfigCacheTtl,
                ct);
            if (cached != null) return cached;
        }
        return await db.GamificationConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.ConfigKey == "DEFAULT", ct)
            ?? new SqlGamificationConfig();
    }

    private async Task<List<SqlLevelDefinition>> GetCachedActiveLevelsAsync(PlatformRelationalDbContext db, CancellationToken ct)
    {
        if (_cache != null)
        {
            var cached = await _cache.GetOrCreateAsync(
                LevelsCacheKey,
                async c => await db.LevelDefinitions.AsNoTracking().Where(l => l.IsActive).OrderBy(l => l.SortOrder).ThenBy(l => l.MinPoints).ToListAsync(c),
                ConfigCacheTtl,
                ct);
            if (cached != null) return cached;
        }
        return await db.LevelDefinitions.AsNoTracking().Where(l => l.IsActive).OrderBy(l => l.SortOrder).ThenBy(l => l.MinPoints).ToListAsync(ct);
    }

    private async Task<List<SqlBadgeDefinition>> GetCachedActiveBadgesAsync(PlatformRelationalDbContext db, CancellationToken ct)
    {
        if (_cache != null)
        {
            var cached = await _cache.GetOrCreateAsync(
                BadgesCacheKey,
                async c => await db.BadgeDefinitions.AsNoTracking().Where(b => b.IsActive).OrderBy(b => b.DisplayOrder).ToListAsync(c),
                ConfigCacheTtl,
                ct);
            if (cached != null) return cached;
        }
        return await db.BadgeDefinitions.AsNoTracking().Where(b => b.IsActive).OrderBy(b => b.DisplayOrder).ToListAsync(ct);
    }

    private async Task InvalidateMetadataCacheAsync(CancellationToken ct)
    {
        if (_cache == null) return;
        await Task.WhenAll(
            _cache.RemoveAsync(ConfigCacheKey, ct),
            _cache.RemoveAsync(LevelsCacheKey, ct),
            _cache.RemoveAsync(BadgesCacheKey, ct));
    }

    public async Task<object> GetStudentGamificationSummaryAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var profile = await db.StudentStudyProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == userId, ct)
            ?? new SqlStudentStudyProfile { UserId = userId };

        var config = await GetCachedConfigAsync(db, ct);

        var levels = await GetCachedActiveLevelsAsync(db, ct);

        var badgeDefs = await GetCachedActiveBadgesAsync(db, ct);

        var earnedBadges = await db.StudentBadges.AsNoTracking()
            .Where(b => b.UserId == userId)
            .OrderByDescending(b => b.EarnedAtUtc)
            .ToListAsync(ct);

        var levelHistory = await db.StudentLevelHistory.AsNoTracking()
            .Where(h => h.UserId == userId)
            .OrderByDescending(h => h.ChangedAtUtc)
            .Take(25)
            .ToListAsync(ct);

        var earnedMap = earnedBadges.ToDictionary(b => b.BadgeKey, StringComparer.OrdinalIgnoreCase);

        var currentLevel = levels.FirstOrDefault(l => string.Equals(l.LevelKey, profile.CurrentLevelKey, StringComparison.OrdinalIgnoreCase))
            ?? levels.FirstOrDefault();

        var nextLevel = currentLevel != null
            ? levels.FirstOrDefault(l => l.SortOrder > currentLevel.SortOrder)
            : levels.Skip(1).FirstOrDefault();

        long pointsToNext = nextLevel != null ? Math.Max(0, nextLevel.MinPoints - profile.TotalPoints) : 0;
        double progressPct = 100.0;
        if (nextLevel != null && currentLevel != null)
        {
            long span = Math.Max(1, nextLevel.MinPoints - currentLevel.MinPoints);
            long covered = Math.Max(0, profile.TotalPoints - currentLevel.MinPoints);
            progressPct = Math.Round(Math.Clamp(covered * 100.0 / span, 0, 100), 1);
        }

        return new
        {
            points = new
            {
                contentEngagementPoints = profile.ContentEngagementPoints,
                testPerformancePoints = profile.TestPerformancePoints,
                bonusPoints = profile.BonusPoints,
                totalPoints = profile.TotalPoints
            },
            level = new
            {
                currentLevelKey = currentLevel?.LevelKey ?? profile.CurrentLevelKey,
                currentLevelName = currentLevel?.Name ?? profile.CurrentLevelName,
                badgeColor = currentLevel?.BadgeColor ?? "#4F46E5",
                description = currentLevel?.Description ?? string.Empty,
                sortOrder = currentLevel?.SortOrder ?? 1,
                nextLevelKey = nextLevel?.LevelKey,
                nextLevelName = nextLevel?.Name,
                nextLevelMinPoints = nextLevel?.MinPoints,
                nextLevelMinBadgesRequired = nextLevel?.MinBadgesRequired ?? 0,
                pointsRequiredForNextPromotion = pointsToNext,
                progressPercentage = progressPct,
                demotionEnabled = config.EnableDemotion,
                demotionThresholdPoints = currentLevel?.DemotionThresholdPoints ?? 0
            },
            badges = badgeDefs.Select(def =>
            {
                earnedMap.TryGetValue(def.BadgeKey, out var earned);
                return new
                {
                    def.BadgeKey,
                    def.Name,
                    def.Description,
                    def.IconKey,
                    def.CriteriaType,
                    def.ThresholdValue,
                    def.BonusPoints,
                    earned = earned != null,
                    earnedAtUtc = earned?.EarnedAtUtc,
                    progressValue = earned?.ProgressValue ?? 0
                };
            }).ToList(),
            earnedCount = earnedBadges.Count,
            totalBadgesCount = badgeDefs.Count,
            levelHistory = levelHistory.Select(h => new
            {
                h.Id,
                h.FromLevelKey,
                h.FromLevelName,
                h.ToLevelKey,
                h.ToLevelName,
                h.Direction,
                h.PointsAtChange,
                h.Reason,
                h.ChangedAtUtc
            }).ToList(),
            progressionRules = config
        };
    }

    public async Task<(int NewlyAwardedBadges, string? LevelChangeDirection, string CurrentLevelKey, string CurrentLevelName)> EvaluateBadgesAndLevelAsync(
        string userId,
        double? latestAccuracyPct = null,
        bool evaluateDemotionFromPointDrop = false,
        string? referenceId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return (0, null, "BEGINNER", "Beginner");

        var now = DateTime.UtcNow;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var profile = await db.StudentStudyProfiles.FirstOrDefaultAsync(p => p.UserId == userId, ct);
        if (profile == null)
            return (0, null, "BEGINNER", "Beginner");

        var badgeDefs = await GetCachedActiveBadgesAsync(db, ct);
        var earnedSet = (await db.StudentBadges
            .Where(b => b.UserId == userId)
            .Select(b => b.BadgeKey)
            .ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var summaryTotals = await db.DailyStudySummaries
            .AsNoTracking()
            .Where(d => d.UserId == userId)
            .GroupBy(_ => 1)
            .Select(g => new
            {
                TotalLessons = g.Sum(x => x.LessonsCompleted + x.VideosWatched + x.MaterialsAccessed),
                TotalTests = g.Sum(x => x.TestsAttempted)
            })
            .FirstOrDefaultAsync(ct);

        int totalActivitiesCount = await db.StudyActivityEvents.CountAsync(e => e.UserId == userId, ct);
        int completedCourseItems = await db.CourseProgressEntries.CountAsync(c => c.UserId == userId && c.IsCompleted, ct);
        int totalChaptersCompleted = Math.Max(completedCourseItems, summaryTotals?.TotalLessons ?? 0);
        int testsCompleted = summaryTotals?.TotalTests ?? 0;
        int bestStreak = Math.Max(profile.CurrentStreak, profile.LongestStreak);

        int newlyAwarded = 0;
        int totalBonusFromBadges = 0;

        foreach (var def in badgeDefs)
        {
            if (earnedSet.Contains(def.BadgeKey)) continue;

            (bool met, double val) = def.CriteriaType switch
            {
                "TotalActivities" => (totalActivitiesCount >= def.ThresholdValue, totalActivitiesCount),
                "StreakDays" => (bestStreak >= def.ThresholdValue, bestStreak),
                "TestsCompleted" => (testsCompleted >= def.ThresholdValue, testsCompleted),
                "MinAccuracy" or "MinExamPercentage" => (latestAccuracyPct.HasValue && latestAccuracyPct.Value >= def.ThresholdValue, latestAccuracyPct ?? 0),
                "ChaptersCompleted" => (totalChaptersCompleted >= def.ThresholdValue, totalChaptersCompleted),
                "MinPoints" => (profile.TotalPoints >= def.ThresholdValue, profile.TotalPoints),
                _ => (false, 0)
            };

            if (!met) continue;

            db.StudentBadges.Add(new SqlStudentBadge
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                BadgeKey = def.BadgeKey,
                ProgressValue = val,
                ReferenceId = referenceId,
                EarnedAtUtc = now
            });
            earnedSet.Add(def.BadgeKey);
            newlyAwarded++;

            if (def.BonusPoints > 0)
                totalBonusFromBadges += def.BonusPoints;
        }

        if (newlyAwarded > 0)
        {
            if (totalBonusFromBadges > 0)
            {
                profile.BonusPoints += totalBonusFromBadges;
                profile.TotalPoints += totalBonusFromBadges;
            }
            profile.UpdatedAtUtc = now;

            try
            {
                await db.SaveChangesAsync(ct);

                var snaps = await db.LeaderboardSnapshots.Where(s => s.UserId == userId).ToListAsync(ct);
                foreach (var s in snaps)
                {
                    s.AchievementsCount = Math.Max(s.AchievementsCount, earnedSet.Count);
                    if (totalBonusFromBadges > 0) s.TotalPoints += totalBonusFromBadges;
                    s.UpdatedAtUtc = now;
                }
                if (snaps.Count > 0) await db.SaveChangesAsync(ct);

                if (_notifier != null)
                {
                    await _notifier.SendNotificationAsync(
                        userId,
                        newlyAwarded == 1 ? "New Badge Unlocked!" : $"{newlyAwarded} New Badges Unlocked!",
                        "Congratulations! Visit your Study & Gamification dashboard to view your new badge(s).",
                        "Achievement",
                        "/student/study",
                        ct);
                }
            }
            catch (DbUpdateException)
            {
                foreach (var entry in db.ChangeTracker.Entries<SqlStudentBadge>().Where(e => e.State == EntityState.Added).ToList())
                    entry.State = EntityState.Detached;
            }
        }

        // Level Progression Evaluation (Promotions & Configurable Non-Inactivity Demotions)
        var config = await GetCachedConfigAsync(db, ct);
        var levels = await GetCachedActiveLevelsAsync(db, ct);

        if (levels.Count == 0)
            return (newlyAwarded, null, profile.CurrentLevelKey, profile.CurrentLevelName);

        var currentLevel = levels.FirstOrDefault(l => string.Equals(l.LevelKey, profile.CurrentLevelKey, StringComparison.OrdinalIgnoreCase))
            ?? levels[0];
        var qualifiedHighest = levels
            .Where(l => profile.TotalPoints >= l.MinPoints && earnedSet.Count >= l.MinBadgesRequired)
            .OrderByDescending(l => l.SortOrder)
            .FirstOrDefault() ?? levels[0];

        string? direction = null;
        if (qualifiedHighest.SortOrder > currentLevel.SortOrder)
        {
            // Promotion!
            db.StudentLevelHistory.Add(new SqlStudentLevelHistory
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                FromLevelKey = currentLevel.LevelKey,
                FromLevelName = currentLevel.Name,
                ToLevelKey = qualifiedHighest.LevelKey,
                ToLevelName = qualifiedHighest.Name,
                Direction = "Promoted",
                PointsAtChange = profile.TotalPoints,
                Reason = $"Reached {profile.TotalPoints} total points and {earnedSet.Count} badge(s).",
                ChangedAtUtc = now
            });
            profile.CurrentLevelKey = qualifiedHighest.LevelKey;
            profile.CurrentLevelName = qualifiedHighest.Name;
            profile.LastLevelEvaluatedAtUtc = now;
            await db.SaveChangesAsync(ct);
            direction = "Promoted";

            if (_notifier != null)
            {
                await _notifier.SendNotificationAsync(
                    userId,
                    $"Level Up: {qualifiedHighest.Name}!",
                    $"You have been promoted from {currentLevel.Name} to {qualifiedHighest.Name} with {profile.TotalPoints} points.",
                    "Achievement",
                    "/student/study",
                    ct);
            }
        }
        else if (evaluateDemotionFromPointDrop && config.EnableDemotion && currentLevel.SortOrder > 1 && profile.TotalPoints < currentLevel.DemotionThresholdPoints)
        {
            // Demotion only happens when points explicitly dropped below DemotionThresholdPoints (never from pure inactivity)
            var floorOrder = levels.FirstOrDefault(l => string.Equals(l.LevelKey, config.DemotionFloorLevelKey, StringComparison.OrdinalIgnoreCase))?.SortOrder ?? 1;
            var targetLevel = levels
                .Where(l => l.SortOrder < currentLevel.SortOrder && l.SortOrder >= floorOrder)
                .OrderByDescending(l => l.SortOrder)
                .FirstOrDefault(l => profile.TotalPoints >= l.DemotionThresholdPoints)
                ?? levels.FirstOrDefault(l => l.SortOrder == floorOrder)
                ?? levels[0];

            if (targetLevel.SortOrder < currentLevel.SortOrder)
            {
                db.StudentLevelHistory.Add(new SqlStudentLevelHistory
                {
                    Id = Guid.NewGuid(),
                    UserId = userId,
                    FromLevelKey = currentLevel.LevelKey,
                    FromLevelName = currentLevel.Name,
                    ToLevelKey = targetLevel.LevelKey,
                    ToLevelName = targetLevel.Name,
                    Direction = "Demoted",
                    PointsAtChange = profile.TotalPoints,
                    Reason = $"Points ({profile.TotalPoints}) fell below {currentLevel.Name} threshold ({currentLevel.DemotionThresholdPoints}). Badges preserved.",
                    ChangedAtUtc = now
                });
                profile.CurrentLevelKey = targetLevel.LevelKey;
                profile.CurrentLevelName = targetLevel.Name;
                profile.LastLevelEvaluatedAtUtc = now;
                await db.SaveChangesAsync(ct);
                direction = "Demoted";

                if (_notifier != null)
                {
                    await _notifier.SendNotificationAsync(
                        userId,
                        $"Level Updated: {targetLevel.Name}",
                        $"Your progression level moved from {currentLevel.Name} to {targetLevel.Name}. Previously earned badges remain intact.",
                        "System",
                        "/student/study",
                        ct);
                }
            }
        }

        return (newlyAwarded, direction, profile.CurrentLevelKey, profile.CurrentLevelName);
    }

    public async Task<object> AdjustStudentPointsAsync(
        string userId,
        AdminAdjustStudentPointsRequest request,
        string actorAdminId,
        CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await EngagementSqlHelper.EnsureUsersExistAsync(db, _directory, new[] { userId }, ct);

        var profile = await db.StudentStudyProfiles.FirstOrDefaultAsync(p => p.UserId == userId, ct);
        if (profile == null)
        {
            profile = new SqlStudentStudyProfile { UserId = userId, UpdatedAtUtc = now };
            db.StudentStudyProfiles.Add(profile);
        }

        var cat = request.Category?.Trim() ?? "BonusStreak";
        if (cat == "ContentEngagement")
            profile.ContentEngagementPoints = Math.Max(0, profile.ContentEngagementPoints + request.PointsDelta);
        else if (cat == "TestPerformance")
            profile.TestPerformancePoints = Math.Max(0, profile.TestPerformancePoints + request.PointsDelta);
        else
            profile.BonusPoints = Math.Max(0, profile.BonusPoints + request.PointsDelta);

        profile.TotalPoints = Math.Max(0, profile.ContentEngagementPoints + profile.TestPerformancePoints + profile.BonusPoints);
        profile.UpdatedAtUtc = now;

        db.AuditEvents.Add(new SqlAuditEvent
        {
            UserId = actorAdminId,
            Action = "GamificationPointsAdjusted",
            ResourceType = "StudentStudyProfile",
            ResourceId = userId,
            MetadataJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                targetStudentId = userId,
                request.PointsDelta,
                category = cat,
                request.Reason,
                newTotalPoints = profile.TotalPoints
            }),
            CreatedAtUtc = now
        });

        var (_, _, _, weekKey, monthKey) = EngagementSqlHelper.GetCalendarKeys(now, profile.TimeZoneId);
        var snaps = await db.LeaderboardSnapshots
            .Where(s => s.UserId == userId && s.ScopeType == "Global" &&
                        ((s.PeriodType == "Weekly" && s.PeriodKey == weekKey) ||
                         (s.PeriodType == "Monthly" && s.PeriodKey == monthKey) ||
                         (s.PeriodType == "Overall" && s.PeriodKey == "ALL")))
            .ToListAsync(ct);
        foreach (var s in snaps)
        {
            s.TotalPoints = Math.Max(0, s.TotalPoints + request.PointsDelta);
            s.UpdatedAtUtc = now;
        }

        await db.SaveChangesAsync(ct);

        var (badgesAdded, direction, levelKey, levelName) = await EvaluateBadgesAndLevelAsync(
            userId,
            latestAccuracyPct: null,
            evaluateDemotionFromPointDrop: request.PointsDelta < 0,
            referenceId: actorAdminId,
            ct);

        return new
        {
            userId,
            totalPoints = profile.TotalPoints,
            contentEngagementPoints = profile.ContentEngagementPoints,
            testPerformancePoints = profile.TestPerformancePoints,
            bonusPoints = profile.BonusPoints,
            newlyAwardedBadges = badgesAdded,
            levelChangeDirection = direction,
            currentLevelKey = levelKey,
            currentLevelName = levelName
        };
    }

    public async Task<List<SqlBadgeDefinition>> GetAllBadgeDefinitionsAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.BadgeDefinitions.AsNoTracking().OrderBy(b => b.DisplayOrder).ToListAsync(ct);
    }

    public async Task<SqlBadgeDefinition> UpsertBadgeAsync(UpsertBadgeDefinitionRequest request, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var key = request.BadgeKey.Trim().ToUpperInvariant();
        var existing = await db.BadgeDefinitions.FirstOrDefaultAsync(b => b.BadgeKey == key, ct);
        if (existing == null)
        {
            existing = new SqlBadgeDefinition { BadgeKey = key, CreatedAtUtc = DateTime.UtcNow };
            db.BadgeDefinitions.Add(existing);
        }

        existing.Name = request.Name.Trim();
        existing.Description = request.Description.Trim();
        existing.IconKey = string.IsNullOrWhiteSpace(request.IconKey) ? "award" : request.IconKey.Trim();
        existing.CriteriaType = request.CriteriaType.Trim();
        existing.ThresholdValue = request.ThresholdValue;
        existing.BonusPoints = request.BonusPoints;
        existing.DisplayOrder = request.DisplayOrder;
        existing.IsActive = request.IsActive;
        existing.UpdatedAtUtc = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        await InvalidateMetadataCacheAsync(ct);
        return existing;
    }

    public async Task<bool> DeleteBadgeAsync(string badgeKey, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var key = badgeKey.Trim().ToUpperInvariant();
        var existing = await db.BadgeDefinitions.FirstOrDefaultAsync(b => b.BadgeKey == key, ct);
        if (existing == null) return false;
        existing.IsActive = false;
        existing.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await InvalidateMetadataCacheAsync(ct);
        return true;
    }

    public async Task<List<SqlLevelDefinition>> GetLevelDefinitionsAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.LevelDefinitions.AsNoTracking().OrderBy(l => l.SortOrder).ToListAsync(ct);
    }

    public async Task<(bool Found, SqlLevelDefinition? Level)> UpdateLevelDefinitionAsync(
        string levelKey,
        UpdateLevelDefinitionRequest request,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var key = levelKey.Trim().ToUpperInvariant();
        var existing = await db.LevelDefinitions.FirstOrDefaultAsync(l => l.LevelKey == key, ct);
        if (existing == null) return (false, null);

        existing.Name = request.Name.Trim();
        existing.MinPoints = request.MinPoints;
        existing.DemotionThresholdPoints = Math.Min(request.DemotionThresholdPoints, request.MinPoints);
        existing.MinBadgesRequired = request.MinBadgesRequired;
        existing.BadgeColor = request.BadgeColor.Trim();
        existing.Description = request.Description.Trim();
        existing.IsActive = request.IsActive;
        existing.UpdatedAtUtc = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        await InvalidateMetadataCacheAsync(ct);
        return (true, existing);
    }

    public async Task<SqlGamificationConfig> GetSettingsAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await GetCachedConfigAsync(db, ct);
    }

    public async Task<SqlGamificationConfig> UpdateSettingsAsync(
        UpdateGamificationSettingsRequest request,
        string adminUserId,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var existing = await db.GamificationConfigs.FirstOrDefaultAsync(c => c.ConfigKey == "DEFAULT", ct);
        if (existing == null)
        {
            existing = new SqlGamificationConfig { ConfigKey = "DEFAULT" };
            db.GamificationConfigs.Add(existing);
        }

        existing.EnableDemotion = request.EnableDemotion;
        existing.DemotionFloorLevelKey = string.IsNullOrWhiteSpace(request.DemotionFloorLevelKey) ? "BEGINNER" : request.DemotionFloorLevelKey.Trim().ToUpperInvariant();
        existing.PreserveBadgesOnDemotion = request.PreserveBadgesOnDemotion;
        existing.ContentMinutesPerPointBlock = request.ContentMinutesPerPointBlock;
        existing.PointsPerContentBlock = request.PointsPerContentBlock;
        existing.ExamScorePointMultiplier = request.ExamScorePointMultiplier;
        existing.MinPracticeScorePercentageForPoints = request.MinPracticeScorePercentageForPoints;
        existing.UpdatedBy = adminUserId;
        existing.UpdatedAtUtc = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        await InvalidateMetadataCacheAsync(ct);
        return existing;
    }
}
