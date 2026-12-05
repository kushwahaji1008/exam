using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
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
                Cache = SqliteCacheMode.Shared,
                DefaultTimeout = 10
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
            new SqlPointRule { RuleKey = "LESSON_COMPLETE", DisplayName = "Lesson Completed", Description = "Complete a course lesson or module item", Points = 15, DailyCap = 150, CooldownSeconds = 0 },
            new SqlPointRule { RuleKey = "VIDEO_WATCH", DisplayName = "Video Lecture Watched", Description = "Watch an educational video lecture", Points = 10, DailyCap = 100, CooldownSeconds = 60 },
            new SqlPointRule { RuleKey = "MATERIAL_ACCESS", DisplayName = "Study Material Reviewed", Description = "Open/study course or series notes/PDF material", Points = 5, DailyCap = 50, CooldownSeconds = 60 },
            new SqlPointRule { RuleKey = "COURSE_COMPLETE", DisplayName = "Course Completed", Description = "Complete 100% of a course curriculum", Points = 100, DailyCap = 200, CooldownSeconds = 0 },
            new SqlPointRule { RuleKey = "EXAM_ATTEMPT", DisplayName = "Examination Attempted", Description = "Submit a formal examination attempt", Points = 25, DailyCap = 150, CooldownSeconds = 30 },
            new SqlPointRule { RuleKey = "EXAM_PASS", DisplayName = "Examination Milestone", Description = "Pass a published examination", Points = 50, DailyCap = 250, CooldownSeconds = 0 },
            new SqlPointRule { RuleKey = "PRACTICE_SUBMIT", DisplayName = "Topic Practice Quiz", Description = "Complete a topic/subject practice test", Points = 10, DailyCap = 100, CooldownSeconds = 30 },
            new SqlPointRule { RuleKey = "STUDY_GOAL_MET", DisplayName = "Daily Study Goal Met", Description = "Reach your daily target study minutes", Points = 20, DailyCap = 20, CooldownSeconds = 0 },
            new SqlPointRule { RuleKey = "STREAK_MILESTONE", DisplayName = "Study Streak Milestone", Description = "Unlock a 3/7/14/30/60/100 day streak milestone", Points = 30, DailyCap = 60, CooldownSeconds = 0 }
        };

        var existingKeys = await db.PointRules.Select(r => r.RuleKey).ToListAsync(cancellationToken);
        var existingSet = existingKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);

        var added = false;
        foreach (var rule in defaults)
        {
            if (existingSet.Contains(rule.RuleKey)) continue;
            db.PointRules.Add(rule);
            added = true;
        }

        if (added)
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
