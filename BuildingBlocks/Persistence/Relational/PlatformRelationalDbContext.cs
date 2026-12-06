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
    public DbSet<SqlBadgeDefinition> BadgeDefinitions => Set<SqlBadgeDefinition>();
    public DbSet<SqlStudentBadge> StudentBadges => Set<SqlStudentBadge>();
    public DbSet<SqlLevelDefinition> LevelDefinitions => Set<SqlLevelDefinition>();
    public DbSet<SqlStudentLevelHistory> StudentLevelHistory => Set<SqlStudentLevelHistory>();
    public DbSet<SqlGamificationConfig> GamificationConfigs => Set<SqlGamificationConfig>();
    public DbSet<SqlCourseCatalog> CourseCatalog => Set<SqlCourseCatalog>();
    public DbSet<SqlCourseSectionNode> CourseSections => Set<SqlCourseSectionNode>();
    public DbSet<SqlCourseChapterNode> CourseChapters => Set<SqlCourseChapterNode>();
    public DbSet<SqlCourseContentNode> CourseContents => Set<SqlCourseContentNode>();
    public DbSet<SqlCourseTeacherAssignment> CourseTeacherAssignments => Set<SqlCourseTeacherAssignment>();
    public DbSet<SqlSeriesTeacherAssignment> SeriesTeacherAssignments => Set<SqlSeriesTeacherAssignment>();
    public DbSet<SqlTeacherAssignmentHistory> TeacherAssignmentHistory => Set<SqlTeacherAssignmentHistory>();
    public DbSet<SqlQuestionImportJobLog> QuestionImportJobLogs => Set<SqlQuestionImportJobLog>();
    public DbSet<SqlResponseSheetDownloadLog> ResponseSheetDownloadLogs => Set<SqlResponseSheetDownloadLog>();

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

        // gamification
        var badgeDefs = MapTable<SqlBadgeDefinition>(modelBuilder, "gamification", "badge_definitions");
        badgeDefs.HasIndex(b => new { b.IsActive, b.DisplayOrder });

        var studentBadges = MapTable<SqlStudentBadge>(modelBuilder, "gamification", "student_badges");
        studentBadges.HasOne<SqlUserDirectory>().WithMany().HasForeignKey(b => b.UserId).OnDelete(DeleteBehavior.Cascade);
        studentBadges.HasOne<SqlBadgeDefinition>().WithMany().HasForeignKey(b => b.BadgeKey).OnDelete(DeleteBehavior.Restrict);
        studentBadges.HasIndex(b => new { b.UserId, b.BadgeKey }).IsUnique();
        studentBadges.HasIndex(b => new { b.UserId, b.EarnedAtUtc });

        var levelDefs = MapTable<SqlLevelDefinition>(modelBuilder, "gamification", "level_definitions");
        levelDefs.HasIndex(l => new { l.IsActive, l.SortOrder });
        levelDefs.HasIndex(l => l.MinPoints);

        var levelHist = MapTable<SqlStudentLevelHistory>(modelBuilder, "gamification", "student_level_history");
        levelHist.HasOne<SqlUserDirectory>().WithMany().HasForeignKey(h => h.UserId).OnDelete(DeleteBehavior.Cascade);
        levelHist.HasIndex(h => new { h.UserId, h.ChangedAtUtc });

        MapTable<SqlGamificationConfig>(modelBuilder, "gamification", "progression_settings");

        // courses hierarchy & collaborative assignments
        var courses = MapTable<SqlCourseCatalog>(modelBuilder, "courses", "course_catalog");
        courses.HasIndex(c => new { c.CreatedBy, c.Status });

        var courseSecs = MapTable<SqlCourseSectionNode>(modelBuilder, "courses", "course_sections");
        courseSecs.HasOne<SqlCourseCatalog>().WithMany().HasForeignKey(s => s.CourseId).OnDelete(DeleteBehavior.Cascade);
        courseSecs.HasIndex(s => new { s.CourseId, s.OrderIndex });

        var courseChaps = MapTable<SqlCourseChapterNode>(modelBuilder, "courses", "course_chapters");
        courseChaps.HasOne<SqlCourseSectionNode>().WithMany().HasForeignKey(c => c.SectionId).OnDelete(DeleteBehavior.Cascade);
        courseChaps.HasIndex(c => new { c.CourseId, c.SectionId, c.OrderIndex });

        var courseContents = MapTable<SqlCourseContentNode>(modelBuilder, "courses", "course_contents");
        courseContents.HasOne<SqlCourseChapterNode>().WithMany().HasForeignKey(c => c.ChapterId).OnDelete(DeleteBehavior.Cascade);
        courseContents.HasIndex(c => new { c.CourseId, c.ChapterId, c.OrderIndex });
        courseContents.HasIndex(c => c.AssessmentId);

        var courseAssign = MapTable<SqlCourseTeacherAssignment>(modelBuilder, "courses", "course_teacher_assignments");
        courseAssign.HasOne<SqlCourseCatalog>().WithMany().HasForeignKey(a => a.CourseId).OnDelete(DeleteBehavior.Cascade);
        courseAssign.HasOne<SqlUserDirectory>().WithMany().HasForeignKey(a => a.TeacherUserId).OnDelete(DeleteBehavior.Cascade);
        courseAssign.HasIndex(a => new { a.CourseId, a.TeacherUserId }).IsUnique();
        courseAssign.HasIndex(a => new { a.TeacherUserId, a.IsActive });

        var seriesAssign = MapTable<SqlSeriesTeacherAssignment>(modelBuilder, "series", "series_teacher_assignments");
        seriesAssign.HasOne<SqlExamSeriesCatalog>().WithMany().HasForeignKey(a => a.SeriesId).OnDelete(DeleteBehavior.Cascade);
        seriesAssign.HasOne<SqlUserDirectory>().WithMany().HasForeignKey(a => a.TeacherUserId).OnDelete(DeleteBehavior.Cascade);
        seriesAssign.HasIndex(a => new { a.SeriesId, a.TeacherUserId }).IsUnique();
        seriesAssign.HasIndex(a => new { a.TeacherUserId, a.IsActive });

        var assignHist = MapTable<SqlTeacherAssignmentHistory>(modelBuilder, "connections", "teacher_assignment_history");
        assignHist.HasIndex(h => new { h.TargetType, h.TargetId, h.CreatedAtUtc });
        assignHist.HasIndex(h => new { h.TeacherUserId, h.CreatedAtUtc });

        var importLogs = MapTable<SqlQuestionImportJobLog>(modelBuilder, "qbank", "import_job_logs");
        importLogs.HasIndex(l => l.JobId).IsUnique();
        importLogs.HasIndex(l => new { l.UploadedBy, l.CreatedAtUtc });

        var sheetLogs = MapTable<SqlResponseSheetDownloadLog>(modelBuilder, "results", "response_sheet_logs");
        sheetLogs.HasIndex(l => new { l.ResultId, l.UserId, l.DownloadedAtUtc });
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
