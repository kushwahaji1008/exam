using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace ExamPlatform.BuildingBlocks.Persistence.Relational;

/// <summary>
/// Ensures existing SQLite or PostgreSQL databases upgrade safely and idempotently
/// when new columns or tables are introduced after initial database creation.
/// </summary>
public static class RelationalSchemaUpdater
{
    public static async Task EnsureUpgradedSchemaAsync(
        PlatformRelationalDbContext db,
        bool isPostgres,
        CancellationToken cancellationToken = default)
    {
        if (isPostgres)
        {
            await EnsurePostgresUpgradesAsync(db, cancellationToken);
        }
        else
        {
            await EnsureSqliteUpgradesAsync(db, cancellationToken);
        }
    }

    private static async Task EnsurePostgresUpgradesAsync(
        PlatformRelationalDbContext db,
        CancellationToken cancellationToken)
    {
        var statements = new[]
        {
            // auth_sec.user_directory additions
            """ALTER TABLE "auth_sec"."user_directory" ADD COLUMN IF NOT EXISTS "RollNumber" character varying(64);""",
            """ALTER TABLE "auth_sec"."user_directory" ADD COLUMN IF NOT EXISTS "PreferredExamLanguage" character varying(8) NOT NULL DEFAULT 'en';""",
            """ALTER TABLE "auth_sec"."user_directory" ADD COLUMN IF NOT EXISTS "CreatedByUserId" character varying(64);""",

            // study.student_study_profiles additions
            """ALTER TABLE "study"."student_study_profiles" ADD COLUMN IF NOT EXISTS "TimeZoneUpdatedAtUtc" timestamp with time zone;""",
            """ALTER TABLE "study"."student_study_profiles" ADD COLUMN IF NOT EXISTS "ContentEngagementPoints" bigint NOT NULL DEFAULT 0;""",
            """ALTER TABLE "study"."student_study_profiles" ADD COLUMN IF NOT EXISTS "TestPerformancePoints" bigint NOT NULL DEFAULT 0;""",
            """ALTER TABLE "study"."student_study_profiles" ADD COLUMN IF NOT EXISTS "BonusPoints" bigint NOT NULL DEFAULT 0;""",
            """ALTER TABLE "study"."student_study_profiles" ADD COLUMN IF NOT EXISTS "TotalPoints" bigint NOT NULL DEFAULT 0;""",
            """ALTER TABLE "study"."student_study_profiles" ADD COLUMN IF NOT EXISTS "CurrentLevelKey" character varying(48) NOT NULL DEFAULT 'BEGINNER';""",
            """ALTER TABLE "study"."student_study_profiles" ADD COLUMN IF NOT EXISTS "CurrentLevelName" character varying(80) NOT NULL DEFAULT 'Beginner';""",
            """ALTER TABLE "study"."student_study_profiles" ADD COLUMN IF NOT EXISTS "LastLevelEvaluatedAtUtc" timestamp with time zone;""",

            // leaderboard additions
            """ALTER TABLE "leaderboard"."point_rules" ADD COLUMN IF NOT EXISTS "Category" character varying(32) NOT NULL DEFAULT 'ContentEngagement';""",
            """ALTER TABLE "leaderboard"."points_ledger" ADD COLUMN IF NOT EXISTS "Category" character varying(32) NOT NULL DEFAULT 'ContentEngagement';""",
            """ALTER TABLE "leaderboard"."leaderboard_snapshots" ADD COLUMN IF NOT EXISTS "ContentPoints" bigint NOT NULL DEFAULT 0;""",
            """ALTER TABLE "leaderboard"."leaderboard_snapshots" ADD COLUMN IF NOT EXISTS "TestPoints" bigint NOT NULL DEFAULT 0;"""
        };

        foreach (var sql in statements)
        {
            await db.Database.ExecuteSqlRawAsync(sql, cancellationToken);
        }
    }

    private static async Task EnsureSqliteUpgradesAsync(
        PlatformRelationalDbContext db,
        CancellationToken cancellationToken)
    {
        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await conn.OpenAsync(cancellationToken);

        await EnsureSqliteColumnAsync(conn, "auth_sec_user_directory", "RollNumber", "TEXT NULL", cancellationToken);
        await EnsureSqliteColumnAsync(conn, "auth_sec_user_directory", "PreferredExamLanguage", "TEXT NOT NULL DEFAULT 'en'", cancellationToken);
        await EnsureSqliteColumnAsync(conn, "auth_sec_user_directory", "CreatedByUserId", "TEXT NULL", cancellationToken);

        await EnsureSqliteColumnAsync(conn, "study_student_study_profiles", "TimeZoneUpdatedAtUtc", "TEXT NULL", cancellationToken);
        await EnsureSqliteColumnAsync(conn, "study_student_study_profiles", "ContentEngagementPoints", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await EnsureSqliteColumnAsync(conn, "study_student_study_profiles", "TestPerformancePoints", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await EnsureSqliteColumnAsync(conn, "study_student_study_profiles", "BonusPoints", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await EnsureSqliteColumnAsync(conn, "study_student_study_profiles", "TotalPoints", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await EnsureSqliteColumnAsync(conn, "study_student_study_profiles", "CurrentLevelKey", "TEXT NOT NULL DEFAULT 'BEGINNER'", cancellationToken);
        await EnsureSqliteColumnAsync(conn, "study_student_study_profiles", "CurrentLevelName", "TEXT NOT NULL DEFAULT 'Beginner'", cancellationToken);
        await EnsureSqliteColumnAsync(conn, "study_student_study_profiles", "LastLevelEvaluatedAtUtc", "TEXT NULL", cancellationToken);

        await EnsureSqliteColumnAsync(conn, "leaderboard_point_rules", "Category", "TEXT NOT NULL DEFAULT 'ContentEngagement'", cancellationToken);
        await EnsureSqliteColumnAsync(conn, "leaderboard_points_ledger", "Category", "TEXT NOT NULL DEFAULT 'ContentEngagement'", cancellationToken);
        await EnsureSqliteColumnAsync(conn, "leaderboard_leaderboard_snapshots", "ContentPoints", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await EnsureSqliteColumnAsync(conn, "leaderboard_leaderboard_snapshots", "TestPoints", "INTEGER NOT NULL DEFAULT 0", cancellationToken);

        var sqliteTables = new[]
        {
            """
            CREATE TABLE IF NOT EXISTS "gamification_badge_definitions" (
                "BadgeKey" TEXT NOT NULL CONSTRAINT "PK_gamification_badge_definitions" PRIMARY KEY,
                "Name" TEXT NOT NULL,
                "Description" TEXT NOT NULL,
                "IconKey" TEXT NOT NULL,
                "CriteriaType" TEXT NOT NULL,
                "ThresholdValue" REAL NOT NULL,
                "BonusPoints" INTEGER NOT NULL,
                "DisplayOrder" INTEGER NOT NULL,
                "IsActive" INTEGER NOT NULL,
                "CreatedAtUtc" TEXT NOT NULL,
                "UpdatedAtUtc" TEXT NOT NULL
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "gamification_student_badges" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_gamification_student_badges" PRIMARY KEY,
                "UserId" TEXT NOT NULL,
                "BadgeKey" TEXT NOT NULL,
                "ProgressValue" REAL NOT NULL,
                "ReferenceId" TEXT NULL,
                "EarnedAtUtc" TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_gamification_student_badges_UserId_BadgeKey" ON "gamification_student_badges" ("UserId", "BadgeKey");
            """,
            """
            CREATE TABLE IF NOT EXISTS "gamification_level_definitions" (
                "LevelKey" TEXT NOT NULL CONSTRAINT "PK_gamification_level_definitions" PRIMARY KEY,
                "Name" TEXT NOT NULL,
                "SortOrder" INTEGER NOT NULL,
                "MinPoints" INTEGER NOT NULL,
                "DemotionThresholdPoints" INTEGER NOT NULL,
                "MinBadgesRequired" INTEGER NOT NULL,
                "BadgeColor" TEXT NOT NULL,
                "Description" TEXT NOT NULL,
                "IsActive" INTEGER NOT NULL,
                "UpdatedAtUtc" TEXT NOT NULL
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "gamification_student_level_history" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_gamification_student_level_history" PRIMARY KEY,
                "UserId" TEXT NOT NULL,
                "FromLevelKey" TEXT NOT NULL,
                "FromLevelName" TEXT NOT NULL,
                "ToLevelKey" TEXT NOT NULL,
                "ToLevelName" TEXT NOT NULL,
                "Direction" TEXT NOT NULL,
                "PointsAtChange" INTEGER NOT NULL,
                "Reason" TEXT NOT NULL,
                "ChangedAtUtc" TEXT NOT NULL
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "gamification_progression_settings" (
                "ConfigKey" TEXT NOT NULL CONSTRAINT "PK_gamification_progression_settings" PRIMARY KEY,
                "EnableDemotion" INTEGER NOT NULL,
                "DemotionFloorLevelKey" TEXT NOT NULL,
                "PreserveBadgesOnDemotion" INTEGER NOT NULL,
                "ContentMinutesPerPointBlock" INTEGER NOT NULL,
                "PointsPerContentBlock" INTEGER NOT NULL,
                "ExamScorePointMultiplier" REAL NOT NULL,
                "MinPracticeScorePercentageForPoints" INTEGER NOT NULL,
                "UpdatedBy" TEXT NULL,
                "UpdatedAtUtc" TEXT NOT NULL
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "courses_course_catalog" (
                "CourseId" TEXT NOT NULL CONSTRAINT "PK_courses_course_catalog" PRIMARY KEY,
                "Title" TEXT NOT NULL,
                "CreatedBy" TEXT NOT NULL,
                "Status" TEXT NOT NULL,
                "CreatedAtUtc" TEXT NOT NULL,
                "UpdatedAtUtc" TEXT NOT NULL
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "courses_course_sections" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_courses_course_sections" PRIMARY KEY,
                "CourseId" TEXT NOT NULL,
                "Title" TEXT NOT NULL,
                "OrderIndex" INTEGER NOT NULL,
                "UpdatedAtUtc" TEXT NOT NULL
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "courses_course_chapters" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_courses_course_chapters" PRIMARY KEY,
                "CourseId" TEXT NOT NULL,
                "SectionId" TEXT NOT NULL,
                "Title" TEXT NOT NULL,
                "Description" TEXT NULL,
                "OrderIndex" INTEGER NOT NULL,
                "UpdatedAtUtc" TEXT NOT NULL
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "courses_course_contents" (
                "ItemId" TEXT NOT NULL CONSTRAINT "PK_courses_course_contents" PRIMARY KEY,
                "CourseId" TEXT NOT NULL,
                "SectionId" TEXT NOT NULL,
                "ChapterId" TEXT NOT NULL,
                "Title" TEXT NOT NULL,
                "ContentType" TEXT NOT NULL,
                "AssessmentId" TEXT NULL,
                "DurationSeconds" INTEGER NOT NULL,
                "OrderIndex" INTEGER NOT NULL,
                "IsDeleted" INTEGER NOT NULL,
                "UpdatedAtUtc" TEXT NOT NULL
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "courses_course_teacher_assignments" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_courses_course_teacher_assignments" PRIMARY KEY,
                "CourseId" TEXT NOT NULL,
                "TeacherUserId" TEXT NOT NULL,
                "AssignedByUserId" TEXT NOT NULL,
                "CanManageSections" INTEGER NOT NULL,
                "CanManageChapters" INTEGER NOT NULL,
                "CanManageContent" INTEGER NOT NULL,
                "CanManageAssessments" INTEGER NOT NULL,
                "CanEditSettings" INTEGER NOT NULL,
                "IsActive" INTEGER NOT NULL,
                "AssignedAtUtc" TEXT NOT NULL,
                "RevokedAtUtc" TEXT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_courses_course_teacher_assignments_CourseId_TeacherUserId" ON "courses_course_teacher_assignments" ("CourseId", "TeacherUserId");
            """,
            """
            CREATE TABLE IF NOT EXISTS "series_series_teacher_assignments" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_series_series_teacher_assignments" PRIMARY KEY,
                "SeriesId" TEXT NOT NULL,
                "TeacherUserId" TEXT NOT NULL,
                "AssignedByUserId" TEXT NOT NULL,
                "CanManageExams" INTEGER NOT NULL,
                "CanManageMaterials" INTEGER NOT NULL,
                "CanEditSettings" INTEGER NOT NULL,
                "IsActive" INTEGER NOT NULL,
                "AssignedAtUtc" TEXT NOT NULL,
                "RevokedAtUtc" TEXT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_series_series_teacher_assignments_SeriesId_TeacherUserId" ON "series_series_teacher_assignments" ("SeriesId", "TeacherUserId");
            """,
            """
            CREATE TABLE IF NOT EXISTS "connections_teacher_assignment_history" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_connections_teacher_assignment_history" PRIMARY KEY,
                "TargetType" TEXT NOT NULL,
                "TargetId" TEXT NOT NULL,
                "TeacherUserId" TEXT NOT NULL,
                "ActorUserId" TEXT NOT NULL,
                "Action" TEXT NOT NULL,
                "PermissionsJson" TEXT NOT NULL,
                "Note" TEXT NULL,
                "CreatedAtUtc" TEXT NOT NULL
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "qbank_import_job_logs" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_qbank_import_job_logs" PRIMARY KEY,
                "JobId" TEXT NOT NULL,
                "UploadedBy" TEXT NOT NULL,
                "FileName" TEXT NOT NULL,
                "FileFormat" TEXT NOT NULL,
                "TotalDetected" INTEGER NOT NULL,
                "ValidCount" INTEGER NOT NULL,
                "InvalidCount" INTEGER NOT NULL,
                "DuplicateCount" INTEGER NOT NULL,
                "MissingTranslationCount" INTEGER NOT NULL,
                "Status" TEXT NOT NULL,
                "CreatedAtUtc" TEXT NOT NULL,
                "CompletedAtUtc" TEXT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_qbank_import_job_logs_JobId" ON "qbank_import_job_logs" ("JobId");
            """,
            """
            CREATE TABLE IF NOT EXISTS "results_response_sheet_logs" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_results_response_sheet_logs" PRIMARY KEY,
                "ResultId" TEXT NOT NULL,
                "ExamId" TEXT NOT NULL,
                "UserId" TEXT NOT NULL,
                "IncludedExplanations" INTEGER NOT NULL,
                "DownloadedAtUtc" TEXT NOT NULL
            );
            """
        };

        foreach (var ddl in sqliteTables)
        {
            await db.Database.ExecuteSqlRawAsync(ddl, cancellationToken);
        }
    }

    private static async Task EnsureSqliteColumnAsync(
        DbConnection conn,
        string tableName,
        string columnName,
        string columnDefinition,
        CancellationToken cancellationToken)
    {
        await using var checkCmd = conn.CreateCommand();
        checkCmd.CommandText = $"PRAGMA table_info(\"{tableName}\");";
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var reader = await checkCmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                if (!reader.IsDBNull(1))
                    cols.Add(reader.GetString(1));
            }
        }

        if (cols.Count == 0 || cols.Contains(columnName))
            return;

        await using var alterCmd = conn.CreateCommand();
        alterCmd.CommandText = $"ALTER TABLE \"{tableName}\" ADD COLUMN \"{columnName}\" {columnDefinition};";
        await alterCmd.ExecuteNonQueryAsync(cancellationToken);
    }
}
