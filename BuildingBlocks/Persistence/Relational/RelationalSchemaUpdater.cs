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
            """ALTER TABLE "leaderboard"."leaderboard_snapshots" ADD COLUMN IF NOT EXISTS "TestPoints" bigint NOT NULL DEFAULT 0;""",

            // V005 security & monitoring schema safety
            """CREATE SCHEMA IF NOT EXISTS "monitoring";""",
            """
            CREATE TABLE IF NOT EXISTS "auth_sec"."role_definitions" (
                "Id" character varying(64) NOT NULL PRIMARY KEY,
                "Name" character varying(120) NOT NULL,
                "Description" character varying(500) NULL,
                "IsSystem" boolean NOT NULL DEFAULT false,
                "RequireMfa" boolean NOT NULL DEFAULT false,
                "IsDefault" boolean NOT NULL DEFAULT false,
                "CreatedByUserId" character varying(64) NULL,
                "CreatedAtUtc" timestamp with time zone NOT NULL DEFAULT now(),
                "UpdatedAtUtc" timestamp with time zone NOT NULL DEFAULT now()
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "auth_sec"."permission_definitions" (
                "Id" character varying(64) NOT NULL PRIMARY KEY,
                "Name" character varying(120) NOT NULL,
                "Category" character varying(80) NOT NULL DEFAULT 'General',
                "Description" character varying(500) NULL,
                "IsSystem" boolean NOT NULL DEFAULT false,
                "CreatedAtUtc" timestamp with time zone NOT NULL DEFAULT now()
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "auth_sec"."role_permissions" (
                "RoleId" character varying(64) NOT NULL,
                "PermissionId" character varying(64) NOT NULL,
                PRIMARY KEY ("RoleId", "PermissionId")
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "auth_sec"."user_role_assignments" (
                "UserId" character varying(64) NOT NULL,
                "RoleId" character varying(64) NOT NULL,
                "AssignedByUserId" character varying(64) NULL,
                "AssignedAtUtc" timestamp with time zone NOT NULL DEFAULT now(),
                PRIMARY KEY ("UserId", "RoleId")
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "auth_sec"."user_permission_overrides" (
                "Id" uuid NOT NULL PRIMARY KEY,
                "UserId" character varying(64) NOT NULL,
                "PermissionName" character varying(120) NOT NULL,
                "Effect" character varying(16) NOT NULL DEFAULT 'Allow',
                "Reason" character varying(500) NULL,
                "GrantedByUserId" character varying(64) NULL,
                "ExpiresAtUtc" timestamp with time zone NULL,
                "CreatedAtUtc" timestamp with time zone NOT NULL DEFAULT now()
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "auth_sec"."user_sessions" (
                "SessionId" character varying(64) NOT NULL PRIMARY KEY,
                "UserId" character varying(64) NOT NULL,
                "RefreshTokenHash" character varying(128) NOT NULL,
                "IpAddress" character varying(64) NULL,
                "DeviceInfo" character varying(256) NULL,
                "UserAgent" character varying(512) NULL,
                "StartedAtUtc" timestamp with time zone NOT NULL DEFAULT now(),
                "LastActivityAtUtc" timestamp with time zone NOT NULL DEFAULT now(),
                "ExpiresAtUtc" timestamp with time zone NOT NULL,
                "RevokedAtUtc" timestamp with time zone NULL,
                "RevokedReason" character varying(128) NULL,
                "IsActive" boolean NOT NULL DEFAULT true,
                "MfaVerified" boolean NOT NULL DEFAULT false
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "auth_sec"."mfa_challenges" (
                "ChallengeId" character varying(64) NOT NULL PRIMARY KEY,
                "TokenHash" character varying(128) NOT NULL,
                "UserId" character varying(64) NOT NULL,
                "Purpose" character varying(32) NOT NULL,
                "Method" character varying(32) NOT NULL DEFAULT 'TOTP',
                "FailedAttempts" integer NOT NULL DEFAULT 0,
                "MaxAttempts" integer NOT NULL DEFAULT 5,
                "ExpiresAtUtc" timestamp with time zone NOT NULL,
                "ConsumedAtUtc" timestamp with time zone NULL,
                "CreatedIp" character varying(64) NULL,
                "CreatedAtUtc" timestamp with time zone NOT NULL DEFAULT now()
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "auth_sec"."mfa_email_otps" (
                "Id" uuid NOT NULL PRIMARY KEY,
                "ChallengeId" character varying(64) NOT NULL,
                "UserId" character varying(64) NOT NULL,
                "CodeHash" character varying(128) NOT NULL,
                "FailedAttempts" integer NOT NULL DEFAULT 0,
                "ExpiresAtUtc" timestamp with time zone NOT NULL,
                "ConsumedAtUtc" timestamp with time zone NULL,
                "CreatedAtUtc" timestamp with time zone NOT NULL DEFAULT now()
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "auth_sec"."security_policies" (
                "PolicyKey" character varying(32) NOT NULL PRIMARY KEY,
                "EnforceAdminMfa" boolean NOT NULL DEFAULT true,
                "EnforceSuperAdminMfa" boolean NOT NULL DEFAULT true,
                "PasswordMinLength" integer NOT NULL DEFAULT 8,
                "PasswordRequireUppercase" boolean NOT NULL DEFAULT true,
                "PasswordRequireLowercase" boolean NOT NULL DEFAULT true,
                "PasswordRequireDigit" boolean NOT NULL DEFAULT true,
                "PasswordRequireSymbol" boolean NOT NULL DEFAULT false,
                "MaxFailedLoginAttempts" integer NOT NULL DEFAULT 5,
                "LockoutDurationMinutes" integer NOT NULL DEFAULT 15,
                "SessionTimeoutMinutes" integer NOT NULL DEFAULT 10080,
                "AccessTokenLifetimeMinutes" integer NOT NULL DEFAULT 120,
                "ReauthTokenLifetimeMinutes" integer NOT NULL DEFAULT 5,
                "AuditRetentionDays" integer NOT NULL DEFAULT 365,
                "TrafficRetentionDays" integer NOT NULL DEFAULT 90,
                "ActivityRetentionDays" integer NOT NULL DEFAULT 180,
                "SpikeRpmThreshold" integer NOT NULL DEFAULT 600,
                "FailedBurstThreshold" integer NOT NULL DEFAULT 25,
                "Error5xxBurstThreshold" integer NOT NULL DEFAULT 15,
                "SlowRequestThresholdMs" integer NOT NULL DEFAULT 1500,
                "UpdatedByUserId" character varying(64) NULL,
                "UpdatedAtUtc" timestamp with time zone NOT NULL DEFAULT now()
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "auth_sec"."application_settings" (
                "SettingKey" character varying(120) NOT NULL PRIMARY KEY,
                "Category" character varying(80) NOT NULL DEFAULT 'General',
                "ValueJson" text NOT NULL DEFAULT '{}',
                "Description" character varying(500) NULL,
                "IsSecret" boolean NOT NULL DEFAULT false,
                "UpdatedByUserId" character varying(64) NULL,
                "UpdatedAtUtc" timestamp with time zone NOT NULL DEFAULT now()
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "auth_sec"."audit_logs_immutable" (
                "Id" uuid NOT NULL PRIMARY KEY,
                "SequenceNumber" bigint NOT NULL,
                "ActorUserId" character varying(64) NOT NULL,
                "ActorRole" character varying(64) NOT NULL DEFAULT 'System',
                "Action" character varying(120) NOT NULL,
                "ResourceType" character varying(80) NOT NULL DEFAULT 'System',
                "ResourceId" character varying(128) NOT NULL DEFAULT '',
                "Outcome" character varying(24) NOT NULL DEFAULT 'Success',
                "Details" character varying(2000) NOT NULL DEFAULT '',
                "BeforeJson" text NULL,
                "AfterJson" text NULL,
                "IpAddress" character varying(64) NULL,
                "UserAgent" character varying(512) NULL,
                "CorrelationId" character varying(128) NULL,
                "PreviousHash" character varying(64) NOT NULL,
                "RecordHash" character varying(64) NOT NULL,
                "CreatedAtUtc" timestamp with time zone NOT NULL DEFAULT now()
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "monitoring"."security_alerts" (
                "Id" uuid NOT NULL PRIMARY KEY,
                "AlertType" character varying(80) NOT NULL,
                "Severity" character varying(24) NOT NULL DEFAULT 'Medium',
                "Status" character varying(24) NOT NULL DEFAULT 'Open',
                "Title" character varying(200) NOT NULL,
                "Description" character varying(2000) NOT NULL,
                "SourceIp" character varying(64) NULL,
                "UserId" character varying(64) NULL,
                "Endpoint" character varying(256) NULL,
                "MetadataJson" text NULL,
                "OccurrenceCount" integer NOT NULL DEFAULT 1,
                "FirstSeenAtUtc" timestamp with time zone NOT NULL DEFAULT now(),
                "LastSeenAtUtc" timestamp with time zone NOT NULL DEFAULT now(),
                "ResolvedByUserId" character varying(64) NULL,
                "ResolvedAtUtc" timestamp with time zone NULL,
                "ResolutionNote" character varying(1000) NULL
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "monitoring"."traffic_buckets" (
                "Id" uuid NOT NULL PRIMARY KEY,
                "BucketStartUtc" timestamp with time zone NOT NULL,
                "HttpMethod" character varying(16) NOT NULL,
                "Endpoint" character varying(256) NOT NULL,
                "RequestCount" bigint NOT NULL DEFAULT 0,
                "Error4xxCount" bigint NOT NULL DEFAULT 0,
                "Error5xxCount" bigint NOT NULL DEFAULT 0,
                "RateLimitCount" bigint NOT NULL DEFAULT 0,
                "SlowRequestCount" bigint NOT NULL DEFAULT 0,
                "TotalDurationMs" double precision NOT NULL DEFAULT 0,
                "MaxDurationMs" double precision NOT NULL DEFAULT 0,
                "BytesIn" bigint NOT NULL DEFAULT 0,
                "BytesOut" bigint NOT NULL DEFAULT 0
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "monitoring"."activity_events" (
                "Id" uuid NOT NULL PRIMARY KEY,
                "UserId" character varying(64) NOT NULL,
                "SessionId" character varying(64) NULL,
                "Role" character varying(48) NOT NULL DEFAULT 'Student',
                "EventType" character varying(80) NOT NULL,
                "Route" character varying(256) NULL,
                "Description" character varying(500) NULL,
                "IpAddress" character varying(64) NULL,
                "MetadataJson" text NULL,
                "OccurredAtUtc" timestamp with time zone NOT NULL DEFAULT now()
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "monitoring"."system_health_samples" (
                "Id" uuid NOT NULL PRIMARY KEY,
                "CapturedAtUtc" timestamp with time zone NOT NULL DEFAULT now(),
                "CpuUsagePct" double precision NULL,
                "MemoryUsedMb" double precision NOT NULL DEFAULT 0,
                "MemoryTotalMb" double precision NULL,
                "DiskUsedGb" double precision NULL,
                "DiskTotalGb" double precision NULL,
                "ActiveSessions" integer NOT NULL DEFAULT 0,
                "OnlineUsers" integer NOT NULL DEFAULT 0,
                "Rps" double precision NOT NULL DEFAULT 0,
                "AvgLatencyMs" double precision NOT NULL DEFAULT 0,
                "MongoReachable" boolean NOT NULL DEFAULT false,
                "MongoPingMs" double precision NOT NULL DEFAULT 0,
                "SqlReachable" boolean NOT NULL DEFAULT false,
                "SqlPingMs" double precision NOT NULL DEFAULT 0,
                "RedisConnected" boolean NOT NULL DEFAULT false,
                "PendingJobs" bigint NOT NULL DEFAULT 0,
                "DeadLetterCount" bigint NOT NULL DEFAULT 0
            );
            """
        };

        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await conn.OpenAsync(cancellationToken);

        foreach (var sql in statements)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync(cancellationToken);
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
            """,
            """
            CREATE TABLE IF NOT EXISTS "auth_sec_role_definitions" (
                "Id" TEXT NOT NULL PRIMARY KEY,
                "Name" TEXT NOT NULL,
                "Description" TEXT NULL,
                "IsSystem" INTEGER NOT NULL DEFAULT 0,
                "RequireMfa" INTEGER NOT NULL DEFAULT 0,
                "IsDefault" INTEGER NOT NULL DEFAULT 0,
                "CreatedByUserId" TEXT NULL,
                "CreatedAtUtc" TEXT NOT NULL,
                "UpdatedAtUtc" TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_auth_sec_role_definitions_Name" ON "auth_sec_role_definitions" ("Name");
            """,
            """
            CREATE TABLE IF NOT EXISTS "auth_sec_permission_definitions" (
                "Id" TEXT NOT NULL PRIMARY KEY,
                "Name" TEXT NOT NULL,
                "Category" TEXT NOT NULL DEFAULT 'General',
                "Description" TEXT NULL,
                "IsSystem" INTEGER NOT NULL DEFAULT 0,
                "CreatedAtUtc" TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_auth_sec_permission_definitions_Name" ON "auth_sec_permission_definitions" ("Name");
            """,
            """
            CREATE TABLE IF NOT EXISTS "auth_sec_role_permissions" (
                "RoleId" TEXT NOT NULL,
                "PermissionId" TEXT NOT NULL,
                PRIMARY KEY ("RoleId", "PermissionId")
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "auth_sec_user_role_assignments" (
                "UserId" TEXT NOT NULL,
                "RoleId" TEXT NOT NULL,
                "AssignedByUserId" TEXT NULL,
                "AssignedAtUtc" TEXT NOT NULL,
                PRIMARY KEY ("UserId", "RoleId")
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "auth_sec_user_permission_overrides" (
                "Id" TEXT NOT NULL PRIMARY KEY,
                "UserId" TEXT NOT NULL,
                "PermissionName" TEXT NOT NULL,
                "Effect" TEXT NOT NULL DEFAULT 'Allow',
                "Reason" TEXT NULL,
                "GrantedByUserId" TEXT NULL,
                "ExpiresAtUtc" TEXT NULL,
                "CreatedAtUtc" TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_auth_sec_user_permission_overrides_UserId_PermissionName" ON "auth_sec_user_permission_overrides" ("UserId", "PermissionName");
            """,
            """
            CREATE TABLE IF NOT EXISTS "auth_sec_user_sessions" (
                "SessionId" TEXT NOT NULL PRIMARY KEY,
                "UserId" TEXT NOT NULL,
                "RefreshTokenHash" TEXT NOT NULL,
                "IpAddress" TEXT NULL,
                "DeviceInfo" TEXT NULL,
                "UserAgent" TEXT NULL,
                "StartedAtUtc" TEXT NOT NULL,
                "LastActivityAtUtc" TEXT NOT NULL,
                "ExpiresAtUtc" TEXT NOT NULL,
                "RevokedAtUtc" TEXT NULL,
                "RevokedReason" TEXT NULL,
                "IsActive" INTEGER NOT NULL DEFAULT 1,
                "MfaVerified" INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS "IX_auth_sec_user_sessions_UserId_IsActive_ExpiresAtUtc" ON "auth_sec_user_sessions" ("UserId", "IsActive", "ExpiresAtUtc");
            """,
            """
            CREATE TABLE IF NOT EXISTS "auth_sec_mfa_challenges" (
                "ChallengeId" TEXT NOT NULL PRIMARY KEY,
                "TokenHash" TEXT NOT NULL,
                "UserId" TEXT NOT NULL,
                "Purpose" TEXT NOT NULL,
                "Method" TEXT NOT NULL DEFAULT 'TOTP',
                "FailedAttempts" INTEGER NOT NULL DEFAULT 0,
                "MaxAttempts" INTEGER NOT NULL DEFAULT 5,
                "ExpiresAtUtc" TEXT NOT NULL,
                "ConsumedAtUtc" TEXT NULL,
                "CreatedIp" TEXT NULL,
                "CreatedAtUtc" TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_auth_sec_mfa_challenges_TokenHash" ON "auth_sec_mfa_challenges" ("TokenHash");
            """,
            """
            CREATE TABLE IF NOT EXISTS "auth_sec_mfa_email_otps" (
                "Id" TEXT NOT NULL PRIMARY KEY,
                "ChallengeId" TEXT NOT NULL,
                "UserId" TEXT NOT NULL,
                "CodeHash" TEXT NOT NULL,
                "FailedAttempts" INTEGER NOT NULL DEFAULT 0,
                "ExpiresAtUtc" TEXT NOT NULL,
                "ConsumedAtUtc" TEXT NULL,
                "CreatedAtUtc" TEXT NOT NULL
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "auth_sec_security_policies" (
                "PolicyKey" TEXT NOT NULL PRIMARY KEY,
                "EnforceAdminMfa" INTEGER NOT NULL DEFAULT 1,
                "EnforceSuperAdminMfa" INTEGER NOT NULL DEFAULT 1,
                "PasswordMinLength" INTEGER NOT NULL DEFAULT 8,
                "PasswordRequireUppercase" INTEGER NOT NULL DEFAULT 1,
                "PasswordRequireLowercase" INTEGER NOT NULL DEFAULT 1,
                "PasswordRequireDigit" INTEGER NOT NULL DEFAULT 1,
                "PasswordRequireSymbol" INTEGER NOT NULL DEFAULT 0,
                "MaxFailedLoginAttempts" INTEGER NOT NULL DEFAULT 5,
                "LockoutDurationMinutes" INTEGER NOT NULL DEFAULT 15,
                "SessionTimeoutMinutes" INTEGER NOT NULL DEFAULT 10080,
                "AccessTokenLifetimeMinutes" INTEGER NOT NULL DEFAULT 120,
                "ReauthTokenLifetimeMinutes" INTEGER NOT NULL DEFAULT 5,
                "AuditRetentionDays" INTEGER NOT NULL DEFAULT 365,
                "TrafficRetentionDays" INTEGER NOT NULL DEFAULT 90,
                "ActivityRetentionDays" INTEGER NOT NULL DEFAULT 180,
                "SpikeRpmThreshold" INTEGER NOT NULL DEFAULT 600,
                "FailedBurstThreshold" INTEGER NOT NULL DEFAULT 25,
                "Error5xxBurstThreshold" INTEGER NOT NULL DEFAULT 15,
                "SlowRequestThresholdMs" INTEGER NOT NULL DEFAULT 1500,
                "UpdatedByUserId" TEXT NULL,
                "UpdatedAtUtc" TEXT NOT NULL
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "auth_sec_application_settings" (
                "SettingKey" TEXT NOT NULL PRIMARY KEY,
                "Category" TEXT NOT NULL DEFAULT 'General',
                "ValueJson" TEXT NOT NULL DEFAULT '{}',
                "Description" TEXT NULL,
                "IsSecret" INTEGER NOT NULL DEFAULT 0,
                "UpdatedByUserId" TEXT NULL,
                "UpdatedAtUtc" TEXT NOT NULL
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "auth_sec_audit_logs_immutable" (
                "Id" TEXT NOT NULL PRIMARY KEY,
                "SequenceNumber" INTEGER NOT NULL,
                "ActorUserId" TEXT NOT NULL,
                "ActorRole" TEXT NOT NULL DEFAULT 'System',
                "Action" TEXT NOT NULL,
                "ResourceType" TEXT NOT NULL DEFAULT 'System',
                "ResourceId" TEXT NOT NULL DEFAULT '',
                "Outcome" TEXT NOT NULL DEFAULT 'Success',
                "Details" TEXT NOT NULL DEFAULT '',
                "BeforeJson" TEXT NULL,
                "AfterJson" TEXT NULL,
                "IpAddress" TEXT NULL,
                "UserAgent" TEXT NULL,
                "CorrelationId" TEXT NULL,
                "PreviousHash" TEXT NOT NULL,
                "RecordHash" TEXT NOT NULL,
                "CreatedAtUtc" TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_auth_sec_audit_logs_immutable_Seq" ON "auth_sec_audit_logs_immutable" ("SequenceNumber");
            """,
            """
            CREATE TABLE IF NOT EXISTS "monitoring_security_alerts" (
                "Id" TEXT NOT NULL PRIMARY KEY,
                "AlertType" TEXT NOT NULL,
                "Severity" TEXT NOT NULL DEFAULT 'Medium',
                "Status" TEXT NOT NULL DEFAULT 'Open',
                "Title" TEXT NOT NULL,
                "Description" TEXT NOT NULL,
                "SourceIp" TEXT NULL,
                "UserId" TEXT NULL,
                "Endpoint" TEXT NULL,
                "MetadataJson" TEXT NULL,
                "OccurrenceCount" INTEGER NOT NULL DEFAULT 1,
                "FirstSeenAtUtc" TEXT NOT NULL,
                "LastSeenAtUtc" TEXT NOT NULL,
                "ResolvedByUserId" TEXT NULL,
                "ResolvedAtUtc" TEXT NULL,
                "ResolutionNote" TEXT NULL
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "monitoring_traffic_buckets" (
                "Id" TEXT NOT NULL PRIMARY KEY,
                "BucketStartUtc" TEXT NOT NULL,
                "HttpMethod" TEXT NOT NULL,
                "Endpoint" TEXT NOT NULL,
                "RequestCount" INTEGER NOT NULL DEFAULT 0,
                "Error4xxCount" INTEGER NOT NULL DEFAULT 0,
                "Error5xxCount" INTEGER NOT NULL DEFAULT 0,
                "RateLimitCount" INTEGER NOT NULL DEFAULT 0,
                "SlowRequestCount" INTEGER NOT NULL DEFAULT 0,
                "TotalDurationMs" REAL NOT NULL DEFAULT 0,
                "MaxDurationMs" REAL NOT NULL DEFAULT 0,
                "BytesIn" INTEGER NOT NULL DEFAULT 0,
                "BytesOut" INTEGER NOT NULL DEFAULT 0
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_monitoring_traffic_buckets_Window" ON "monitoring_traffic_buckets" ("BucketStartUtc", "HttpMethod", "Endpoint");
            """,
            """
            CREATE TABLE IF NOT EXISTS "monitoring_activity_events" (
                "Id" TEXT NOT NULL PRIMARY KEY,
                "UserId" TEXT NOT NULL,
                "SessionId" TEXT NULL,
                "Role" TEXT NOT NULL DEFAULT 'Student',
                "EventType" TEXT NOT NULL,
                "Route" TEXT NULL,
                "Description" TEXT NULL,
                "IpAddress" TEXT NULL,
                "MetadataJson" TEXT NULL,
                "OccurredAtUtc" TEXT NOT NULL
            );
            """,
            """
            CREATE TABLE IF NOT EXISTS "monitoring_system_health_samples" (
                "Id" TEXT NOT NULL PRIMARY KEY,
                "CapturedAtUtc" TEXT NOT NULL,
                "CpuUsagePct" REAL NULL,
                "MemoryUsedMb" REAL NOT NULL DEFAULT 0,
                "MemoryTotalMb" REAL NULL,
                "DiskUsedGb" REAL NULL,
                "DiskTotalGb" REAL NULL,
                "ActiveSessions" INTEGER NOT NULL DEFAULT 0,
                "OnlineUsers" INTEGER NOT NULL DEFAULT 0,
                "Rps" REAL NOT NULL DEFAULT 0,
                "AvgLatencyMs" REAL NOT NULL DEFAULT 0,
                "MongoReachable" INTEGER NOT NULL DEFAULT 0,
                "MongoPingMs" REAL NOT NULL DEFAULT 0,
                "SqlReachable" INTEGER NOT NULL DEFAULT 0,
                "SqlPingMs" REAL NOT NULL DEFAULT 0,
                "RedisConnected" INTEGER NOT NULL DEFAULT 0,
                "PendingJobs" INTEGER NOT NULL DEFAULT 0,
                "DeadLetterCount" INTEGER NOT NULL DEFAULT 0
            );
            """
        };

        foreach (var ddl in sqliteTables)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = ddl;
            await cmd.ExecuteNonQueryAsync(cancellationToken);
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
