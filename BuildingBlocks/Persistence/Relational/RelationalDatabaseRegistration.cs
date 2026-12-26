using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ExamPlatform.BuildingBlocks.Persistence.Relational;

public sealed class RelationalDatabaseOptions
{
    public string Provider { get; set; } = "SqliteFallback";
    public string ConnectionString { get; set; } = string.Empty;
    public bool IsPostgres => string.Equals(Provider, "PostgreSQL", StringComparison.OrdinalIgnoreCase);
}

public sealed class RelationalDatabaseReadinessState
{
    public volatile bool IsReady;
    public string Provider { get; set; } = "Uninitialized";
    public string? LastError { get; set; }
    public DateTime? InitializedAtUtc { get; set; }
}

public static class RelationalDatabaseExtensions
{
    public static IServiceCollection AddExamPlatformRelationalDatabase(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var pgConn = configuration["Postgres:ConnectionString"]
            ?? configuration.GetConnectionString("Postgres")
            ?? configuration["DATABASE_URL"];

        var usePostgres = !string.IsNullOrWhiteSpace(pgConn) &&
                          !pgConn.StartsWith("SET_VIA_ENV", StringComparison.OrdinalIgnoreCase);

        var optionsSnapshot = new RelationalDatabaseOptions();
        if (usePostgres)
        {
            optionsSnapshot.Provider = "PostgreSQL";
            optionsSnapshot.ConnectionString = pgConn!;
        }
        else
        {
            var sqlitePath = configuration["RelationalSql:SqlitePath"];
            if (string.IsNullOrWhiteSpace(sqlitePath))
            {
                var dbPrefix = configuration["MongoDb:AuthDatabase"] ?? "default";
                var safeName = new string(dbPrefix.Where(ch => char.IsLetterOrDigit(ch) || ch == '_' || ch == '-').ToArray());
                if (string.IsNullOrWhiteSpace(safeName)) safeName = "default";
                var dir = Path.Combine(Path.GetTempPath(), "examplatform_sql");
                Directory.CreateDirectory(dir);
                sqlitePath = Path.Combine(dir, $"{safeName}_relational.db");
            }
            else
            {
                var parent = Path.GetDirectoryName(sqlitePath);
                if (!string.IsNullOrWhiteSpace(parent))
                    Directory.CreateDirectory(parent);
            }

            var csb = new SqliteConnectionStringBuilder
            {
                DataSource = sqlitePath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Default,
                DefaultTimeout = 10,
                Pooling = true
            };
            optionsSnapshot.Provider = "SqliteFallback";
            optionsSnapshot.ConnectionString = csb.ToString();
        }

        services.AddSingleton(optionsSnapshot);
        services.AddSingleton<RelationalDatabaseReadinessState>();

        void ConfigureDb(DbContextOptionsBuilder builder)
        {
            if (optionsSnapshot.IsPostgres)
            {
                builder.UseNpgsql(optionsSnapshot.ConnectionString, npgsql =>
                {
                    npgsql.EnableRetryOnFailure(3, TimeSpan.FromSeconds(5), null);
                    npgsql.CommandTimeout(30);
                });
            }
            else
            {
                builder.UseSqlite(optionsSnapshot.ConnectionString, sqlite =>
                {
                    sqlite.CommandTimeout(30);
                });
                builder.AddInterceptors(SqlitePragmaConnectionInterceptor.Instance);
            }
        }

        services.AddDbContextFactory<PlatformRelationalDbContext>(ConfigureDb, ServiceLifetime.Singleton);
        services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<PlatformRelationalDbContext>>().CreateDbContext());
        services.AddHostedService<RelationalMigrationHostedService>();

        return services;
    }

    public static async Task SeedDefaultPointRulesAsync(
        PlatformRelationalDbContext db,
        CancellationToken cancellationToken = default)
    {
        var defaults = new[]
        {
            new SqlPointRule { RuleKey = "LESSON_COMPLETE", DisplayName = "Lesson Completed", Description = "Complete a course lesson or module item", Category = "ContentEngagement", Points = 15, DailyCap = 150, CooldownSeconds = 0 },
            new SqlPointRule { RuleKey = "CHAPTER_COMPLETE", DisplayName = "Chapter Completed", Description = "Complete all contents inside a course chapter", Category = "ContentEngagement", Points = 30, DailyCap = 180, CooldownSeconds = 0 },
            new SqlPointRule { RuleKey = "VIDEO_WATCH", DisplayName = "Video Lecture Watched", Description = "Watch an educational video lecture", Category = "ContentEngagement", Points = 10, DailyCap = 100, CooldownSeconds = 60 },
            new SqlPointRule { RuleKey = "MATERIAL_ACCESS", DisplayName = "Study Material Reviewed", Description = "Open/study course or series notes/PDF material", Category = "ContentEngagement", Points = 5, DailyCap = 50, CooldownSeconds = 60 },
            new SqlPointRule { RuleKey = "ACTIVE_STUDY_TIME", DisplayName = "Active Learning Time", Description = "Earn engagement points for every active verified study time block", Category = "ContentEngagement", Points = 5, DailyCap = 120, CooldownSeconds = 300 },
            new SqlPointRule { RuleKey = "COURSE_COMPLETE", DisplayName = "Course Completed", Description = "Complete 100% of a course curriculum", Category = "ContentEngagement", Points = 100, DailyCap = 200, CooldownSeconds = 0 },
            new SqlPointRule { RuleKey = "EXAM_ATTEMPT", DisplayName = "Examination Attempted", Description = "Submit a formal examination attempt", Category = "TestPerformance", Points = 25, DailyCap = 150, CooldownSeconds = 30 },
            new SqlPointRule { RuleKey = "EXAM_PASS", DisplayName = "Examination Milestone", Description = "Pass a published examination or earn performance score points", Category = "TestPerformance", Points = 50, DailyCap = 300, CooldownSeconds = 0 },
            new SqlPointRule { RuleKey = "PRACTICE_SUBMIT", DisplayName = "Topic Practice Quiz", Description = "Complete a topic/subject practice test", Category = "TestPerformance", Points = 10, DailyCap = 100, CooldownSeconds = 30 },
            new SqlPointRule { RuleKey = "UNIT_TEST_SUBMIT", DisplayName = "Course Unit Test", Description = "Complete a chapter unit test inside a course", Category = "TestPerformance", Points = 25, DailyCap = 150, CooldownSeconds = 30 },
            new SqlPointRule { RuleKey = "STUDY_GOAL_MET", DisplayName = "Daily Study Goal Met", Description = "Reach your daily target study minutes", Category = "BonusStreak", Points = 20, DailyCap = 20, CooldownSeconds = 0 },
            new SqlPointRule { RuleKey = "STREAK_MILESTONE", DisplayName = "Study Streak Milestone", Description = "Unlock a 3/7/14/30/60/100 day streak milestone", Category = "BonusStreak", Points = 30, DailyCap = 60, CooldownSeconds = 0 }
        };

        var existing = await db.PointRules.ToListAsync(cancellationToken);
        var existingByKey = existing.ToDictionary(r => r.RuleKey, StringComparer.OrdinalIgnoreCase);

        var dirty = false;
        foreach (var rule in defaults)
        {
            if (existingByKey.TryGetValue(rule.RuleKey, out var cur))
            {
                if (!string.Equals(cur.Category, rule.Category, StringComparison.Ordinal))
                {
                    cur.Category = rule.Category;
                    dirty = true;
                }
                continue;
            }
            db.PointRules.Add(rule);
            dirty = true;
        }

        // Seed default badges
        var defaultBadges = new[]
        {
            new SqlBadgeDefinition { BadgeKey = "FIRST_STEP", Name = "First Step", Description = "Completed your first learning activity on the platform.", IconKey = "sparkles", CriteriaType = "TotalActivities", ThresholdValue = 1, BonusPoints = 15, DisplayOrder = 1 },
            new SqlBadgeDefinition { BadgeKey = "CONSISTENT_LEARNER", Name = "Consistent Learner", Description = "Maintained a 7-day active study streak.", IconKey = "flame", CriteriaType = "StreakDays", ThresholdValue = 7, BonusPoints = 40, DisplayOrder = 2 },
            new SqlBadgeDefinition { BadgeKey = "DEDICATED_LEARNER", Name = "Dedicated Learner", Description = "Maintained a 30-day active study streak.", IconKey = "calendar-check", CriteriaType = "StreakDays", ThresholdValue = 30, BonusPoints = 100, DisplayOrder = 3 },
            new SqlBadgeDefinition { BadgeKey = "STUDY_CHAMPION", Name = "Study Champion", Description = "Maintained a remarkable 100-day active study streak.", IconKey = "trophy", CriteriaType = "StreakDays", ThresholdValue = 100, BonusPoints = 250, DisplayOrder = 4 },
            new SqlBadgeDefinition { BadgeKey = "TEST_STARTER", Name = "Test Starter", Description = "Completed your first examination or chapter practice test.", IconKey = "clipboard-check", CriteriaType = "TestsCompleted", ThresholdValue = 1, BonusPoints = 20, DisplayOrder = 5 },
            new SqlBadgeDefinition { BadgeKey = "ACCURACY_MASTER", Name = "Accuracy Master", Description = "Achieved at least 80% accuracy on an assessment.", IconKey = "target", CriteriaType = "MinAccuracy", ThresholdValue = 80, BonusPoints = 60, DisplayOrder = 6 },
            new SqlBadgeDefinition { BadgeKey = "TOP_PERFORMER", Name = "Top Performer", Description = "Scored 90% or higher in an examination or unit test.", IconKey = "medal", CriteriaType = "MinExamPercentage", ThresholdValue = 90, BonusPoints = 100, DisplayOrder = 7 },
            new SqlBadgeDefinition { BadgeKey = "KNOWLEDGE_EXPLORER", Name = "Knowledge Explorer", Description = "Completed 5 or more chapters or learning modules.", IconKey = "compass", CriteriaType = "ChaptersCompleted", ThresholdValue = 5, BonusPoints = 50, DisplayOrder = 8 }
        };

        var existingBadgeKeys = (await db.BadgeDefinitions.Select(b => b.BadgeKey).ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var badge in defaultBadges)
        {
            if (existingBadgeKeys.Contains(badge.BadgeKey)) continue;
            db.BadgeDefinitions.Add(badge);
            dirty = true;
        }

        // Seed default student levels
        var defaultLevels = new[]
        {
            new SqlLevelDefinition { LevelKey = "BEGINNER", Name = "Beginner", SortOrder = 1, MinPoints = 0, DemotionThresholdPoints = 0, MinBadgesRequired = 0, BadgeColor = "#64748B", Description = "Getting started on your structured study journey." },
            new SqlLevelDefinition { LevelKey = "LEARNER", Name = "Learner", SortOrder = 2, MinPoints = 100, DemotionThresholdPoints = 60, MinBadgesRequired = 1, BadgeColor = "#0EA5E9", Description = "Building regular study habits and finishing initial lessons." },
            new SqlLevelDefinition { LevelKey = "ACTIVE_LEARNER", Name = "Active Learner", SortOrder = 3, MinPoints = 300, DemotionThresholdPoints = 220, MinBadgesRequired = 2, BadgeColor = "#10B981", Description = "Demonstrating consistent study activity and regular practice tests." },
            new SqlLevelDefinition { LevelKey = "ADVANCED_LEARNER", Name = "Advanced Learner", SortOrder = 4, MinPoints = 700, DemotionThresholdPoints = 550, MinBadgesRequired = 3, BadgeColor = "#6366F1", Description = "Sustained momentum across chapters, notes, and assessments." },
            new SqlLevelDefinition { LevelKey = "EXPERT", Name = "Expert", SortOrder = 5, MinPoints = 1400, DemotionThresholdPoints = 1150, MinBadgesRequired = 4, BadgeColor = "#8B5CF6", Description = "High accuracy across tests with dedicated daily study habits." },
            new SqlLevelDefinition { LevelKey = "CHAMPION", Name = "Champion", SortOrder = 6, MinPoints = 2500, DemotionThresholdPoints = 2100, MinBadgesRequired = 6, BadgeColor = "#F59E0B", Description = "Top-tier mastery across coursework and competitive exams." },
            new SqlLevelDefinition { LevelKey = "MASTER", Name = "Master", SortOrder = 7, MinPoints = 4500, DemotionThresholdPoints = 3900, MinBadgesRequired = 7, BadgeColor = "#EF4444", Description = "Peak academic excellence and enduring study discipline." }
        };

        var existingLevelKeys = (await db.LevelDefinitions.Select(l => l.LevelKey).ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var level in defaultLevels)
        {
            if (existingLevelKeys.Contains(level.LevelKey)) continue;
            db.LevelDefinitions.Add(level);
            dirty = true;
        }

        if (!await db.GamificationConfigs.AnyAsync(c => c.ConfigKey == "DEFAULT", cancellationToken))
        {
            db.GamificationConfigs.Add(new SqlGamificationConfig());
            dirty = true;
        }

        if (!await db.SecurityPolicies.AnyAsync(p => p.PolicyKey == "DEFAULT", cancellationToken))
        {
            db.SecurityPolicies.Add(new SqlSecurityPolicy());
            dirty = true;
        }

        if (dirty)
            await db.SaveChangesAsync(cancellationToken);
    }
}

public sealed class RelationalMigrationHostedService : IHostedService
{
    private readonly IDbContextFactory<PlatformRelationalDbContext> _factory;
    private readonly RelationalDatabaseOptions _options;
    private readonly RelationalDatabaseReadinessState _state;
    private readonly ILogger<RelationalMigrationHostedService> _logger;

    public RelationalMigrationHostedService(
        IDbContextFactory<PlatformRelationalDbContext> factory,
        RelationalDatabaseOptions options,
        RelationalDatabaseReadinessState state,
        ILogger<RelationalMigrationHostedService> logger)
    {
        _factory = factory;
        _options = options;
        _state = state;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var db = await _factory.CreateDbContextAsync(cancellationToken);

            if (_options.IsPostgres)
            {
                // Ensure Postgres logical schemas exist before EnsureCreated/Migrate
                await db.Database.ExecuteSqlRawAsync(
                    """
                    CREATE SCHEMA IF NOT EXISTS "auth_sec";
                    CREATE SCHEMA IF NOT EXISTS "connections";
                    CREATE SCHEMA IF NOT EXISTS "study";
                    CREATE SCHEMA IF NOT EXISTS "leaderboard";
                    CREATE SCHEMA IF NOT EXISTS "presence";
                    CREATE SCHEMA IF NOT EXISTS "series";
                    CREATE SCHEMA IF NOT EXISTS "gamification";
                    CREATE SCHEMA IF NOT EXISTS "courses";
                    CREATE SCHEMA IF NOT EXISTS "qbank";
                    CREATE SCHEMA IF NOT EXISTS "results";
                    CREATE SCHEMA IF NOT EXISTS "monitoring";
                    """,
                    cancellationToken);
                var migrations = db.Database.GetMigrations();
                if (migrations.Any())
                    await db.Database.MigrateAsync(cancellationToken);
                else
                    await db.Database.EnsureCreatedAsync(cancellationToken);
            }
            else
            {
                await db.Database.EnsureCreatedAsync(cancellationToken);
                await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;", cancellationToken);
            }

            await RelationalSchemaUpdater.EnsureUpgradedSchemaAsync(db, _options.IsPostgres, cancellationToken);
            await RelationalDatabaseExtensions.SeedDefaultPointRulesAsync(db, cancellationToken);

            _state.Provider = _options.Provider;
            _state.IsReady = true;
            _state.LastError = null;
            _state.InitializedAtUtc = DateTime.UtcNow;
            _logger.LogInformation("Relational SQL database initialized cleanly using provider {Provider}.", _options.Provider);
        }
        catch (Exception ex)
        {
            _state.Provider = _options.Provider;
            _state.IsReady = false;
            _state.LastError = ex.Message;
            _logger.LogError(ex, "Failed initializing relational SQL database with provider {Provider}.", _options.Provider);
            throw;
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal sealed class SqlitePragmaConnectionInterceptor : DbConnectionInterceptor
{
    private const string ConnectionPragmas = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL;";
    public static readonly SqlitePragmaConnectionInterceptor Instance = new();

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = ConnectionPragmas;
        cmd.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = ConnectionPragmas;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
