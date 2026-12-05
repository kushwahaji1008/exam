using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ExamPlatform.BuildingBlocks.Persistence.Relational;

/// <summary>
/// Hybrid relational store targeting PostgreSQL (multi-schema ACID tables in production/Docker)
/// with seamless SQLite provider parity for offline development and integration test suites.
/// </summary>
public sealed class PlatformRelationalDbContext : DbContext
{
    public PlatformRelationalDbContext(DbContextOptions<PlatformRelationalDbContext> options)
        : base(options)
    {
    }

    public DbSet<SqlUserDirectory> UserDirectory => Set<SqlUserDirectory>();
    public DbSet<SqlRevokedToken> RevokedTokens => Set<SqlRevokedToken>();
    public DbSet<SqlAuditEvent> AuditEvents => Set<SqlAuditEvent>();
    public DbSet<SqlTeacherAdminConnection> TeacherAdminConnections => Set<SqlTeacherAdminConnection>();
    public DbSet<SqlConnectionHistory> ConnectionHistory => Set<SqlConnectionHistory>();
    public DbSet<SqlStudentStudyProfile> StudentStudyProfiles => Set<SqlStudentStudyProfile>();
    public DbSet<SqlStudySession> StudySessions => Set<SqlStudySession>();
    public DbSet<SqlDailyStudySummary> DailyStudySummaries => Set<SqlDailyStudySummary>();
    public DbSet<SqlStudyActivityEvent> StudyActivityEvents => Set<SqlStudyActivityEvent>();
    public DbSet<SqlCourseProgressEntry> CourseProgressEntries => Set<SqlCourseProgressEntry>();
    public DbSet<SqlPointRule> PointRules => Set<SqlPointRule>();
    public DbSet<SqlPointsLedgerTransaction> PointsLedger => Set<SqlPointsLedgerTransaction>();
    public DbSet<SqlLeaderboardSnapshot> LeaderboardSnapshots => Set<SqlLeaderboardSnapshot>();
    public DbSet<SqlUserLivePresence> UserLivePresences => Set<SqlUserLivePresence>();
    public DbSet<SqlDailyActiveUser> DailyActiveUsers => Set<SqlDailyActiveUser>();
    public DbSet<SqlExamSeriesCatalog> ExamSeriesCatalog => Set<SqlExamSeriesCatalog>();
    public DbSet<SqlExamSeriesExamMap> ExamSeriesExamMap => Set<SqlExamSeriesExamMap>();

    private bool IsPostgres => Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true;

    private EntityTypeBuilder<T> MapTable<T>(ModelBuilder modelBuilder, string schema, string tableName) where T : class
    {
        var builder = modelBuilder.Entity<T>();
        if (IsPostgres)
            builder.ToTable(tableName, schema);
        else
            builder.ToTable($"{schema}_{tableName}");
        return builder;
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // auth_sec
        var users = MapTable<SqlUserDirectory>(modelBuilder, "auth_sec", "user_directory");
        users.HasIndex(u => u.EmailNormalized).IsUnique();
        users.HasIndex(u => new { u.Role, u.IsDeleted, u.IsActive });

        var revoked = MapTable<SqlRevokedToken>(modelBuilder, "auth_sec", "revoked_tokens");
        revoked.HasOne<SqlUserDirectory>().WithMany().HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Cascade);
        revoked.HasIndex(r => r.ExpiresAtUtc);

        var audits = MapTable<SqlAuditEvent>(modelBuilder, "auth_sec", "audit_events");
        audits.HasIndex(a => new { a.UserId, a.CreatedAtUtc });
        audits.HasIndex(a => new { a.Action, a.CreatedAtUtc });

        // connections
        var conns = MapTable<SqlTeacherAdminConnection>(modelBuilder, "connections", "teacher_admin_connections");
        conns.HasOne<SqlUserDirectory>().WithMany().HasForeignKey(c => c.TeacherUserId).OnDelete(DeleteBehavior.Restrict);
        conns.HasOne<SqlUserDirectory>().WithMany().HasForeignKey(c => c.AdminUserId).OnDelete(DeleteBehavior.Restrict);
        conns.HasIndex(c => c.ActivePairGuard).IsUnique();
        conns.HasIndex(c => new { c.AdminUserId, c.Status });
        conns.HasIndex(c => new { c.TeacherUserId, c.Status });
        conns.Property(c => c.Version).IsConcurrencyToken();

        var connHistory = MapTable<SqlConnectionHistory>(modelBuilder, "connections", "connection_history");
        connHistory.HasOne<SqlTeacherAdminConnection>().WithMany().HasForeignKey(h => h.ConnectionId).OnDelete(DeleteBehavior.Cascade);
        connHistory.HasIndex(h => new { h.ConnectionId, h.CreatedAtUtc });

        // study
        var profile = MapTable<SqlStudentStudyProfile>(modelBuilder, "study", "student_study_profiles");
        profile.HasOne<SqlUserDirectory>().WithOne().HasForeignKey<SqlStudentStudyProfile>(p => p.UserId).OnDelete(DeleteBehavior.Cascade);

        var sessions = MapTable<SqlStudySession>(modelBuilder, "study", "study_sessions");
        sessions.HasOne<SqlUserDirectory>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
        sessions.HasIndex(s => new { s.UserId, s.ClientSessionNonce }).IsUnique();
        sessions.HasIndex(s => new { s.UserId, s.IsActive, s.LastHeartbeatAtUtc });

        var summaries = MapTable<SqlDailyStudySummary>(modelBuilder, "study", "daily_study_summaries");
        summaries.HasOne<SqlUserDirectory>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
        summaries.HasIndex(s => new { s.UserId, s.LocalDate }).IsUnique();
        summaries.HasIndex(s => s.LocalDate);

        var events = MapTable<SqlStudyActivityEvent>(modelBuilder, "study", "study_activity_events");
        events.HasOne<SqlUserDirectory>().WithMany().HasForeignKey(e => e.UserId).OnDelete(DeleteBehavior.Cascade);
        events.HasIndex(e => e.DedupeKey).IsUnique();
        events.HasIndex(e => new { e.UserId, e.OccurredAtUtc });
        events.HasIndex(e => new { e.CourseId, e.OccurredAtUtc });
        events.HasIndex(e => new { e.ExamSeriesId, e.OccurredAtUtc });

        var courseProg = MapTable<SqlCourseProgressEntry>(modelBuilder, "study", "course_progress_entries");
        courseProg.HasOne<SqlUserDirectory>().WithMany().HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Cascade);
        courseProg.HasIndex(p => new { p.UserId, p.CourseId, p.ItemId }).IsUnique();
        courseProg.HasIndex(p => new { p.CourseId, p.IsCompleted });

        // leaderboard
        MapTable<SqlPointRule>(modelBuilder, "leaderboard", "point_rules");

        var ledger = MapTable<SqlPointsLedgerTransaction>(modelBuilder, "leaderboard", "points_ledger");
        ledger.HasOne<SqlUserDirectory>().WithMany().HasForeignKey(l => l.UserId).OnDelete(DeleteBehavior.Cascade);
        ledger.HasOne<SqlPointRule>().WithMany().HasForeignKey(l => l.RuleKey).OnDelete(DeleteBehavior.Restrict);
        ledger.HasIndex(l => l.DedupeKey).IsUnique();
        ledger.HasIndex(l => new { l.WeekKey, l.UserId });
        ledger.HasIndex(l => new { l.MonthKey, l.UserId });
        ledger.HasIndex(l => new { l.CourseId, l.WeekKey });
        ledger.HasIndex(l => new { l.ExamSeriesId, l.WeekKey });

        var snaps = MapTable<SqlLeaderboardSnapshot>(modelBuilder, "leaderboard", "leaderboard_snapshots");
        snaps.HasOne<SqlUserDirectory>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
        snaps.HasIndex(s => new { s.PeriodType, s.PeriodKey, s.ScopeType, s.ScopeId, s.UserId }).IsUnique();
        snaps.HasIndex(s => new { s.PeriodType, s.PeriodKey, s.ScopeType, s.ScopeId, s.TotalPoints });

        // presence
        var pres = MapTable<SqlUserLivePresence>(modelBuilder, "presence", "user_live_presence");
        pres.HasOne<SqlUserDirectory>().WithOne().HasForeignKey<SqlUserLivePresence>(p => p.UserId).OnDelete(DeleteBehavior.Cascade);
        pres.HasIndex(p => new { p.LastHeartbeatAtUtc, p.Role });

        var dau = MapTable<SqlDailyActiveUser>(modelBuilder, "presence", "daily_active_users");
        dau.HasOne<SqlUserDirectory>().WithMany().HasForeignKey(d => d.UserId).OnDelete(DeleteBehavior.Cascade);
        dau.HasIndex(d => new { d.UserId, d.ActiveDateUtc }).IsUnique();
        dau.HasIndex(d => new { d.ActiveDateUtc, d.Role });

        // series isolation catalog
        var series = MapTable<SqlExamSeriesCatalog>(modelBuilder, "series", "exam_series_catalog");
        series.HasIndex(s => new { s.CreatedBy, s.IsPublished });

        var seriesMap = MapTable<SqlExamSeriesExamMap>(modelBuilder, "series", "exam_series_exam_map");
        seriesMap.HasOne<SqlExamSeriesCatalog>().WithMany().HasForeignKey(m => m.SeriesId).OnDelete(DeleteBehavior.Cascade);
        seriesMap.HasIndex(m => m.SeriesId);
    }
}

public sealed class PlatformRelationalDesignTimeDbContextFactory : IDesignTimeDbContextFactory<PlatformRelationalDbContext>
{
    public PlatformRelationalDbContext CreateDbContext(string[] args)
    {
        var opts = new DbContextOptionsBuilder<PlatformRelationalDbContext>()
            .UseNpgsql("Host=localhost;Port=5432;Database=examplatform_sql;Username=postgres;Password=postgres")
            .Options;
        return new PlatformRelationalDbContext(opts);
    }
}
