-- =============================================================================
-- ExamPlatform Hybrid Relational Schema - PostgreSQL 16+
-- Migration: V001__hybrid_relational_foundation.sql
-- Logical Schemas: auth_sec, connections, study, leaderboard, presence, series
-- =============================================================================

BEGIN;

CREATE SCHEMA IF NOT EXISTS auth_sec;
CREATE SCHEMA IF NOT EXISTS connections;
CREATE SCHEMA IF NOT EXISTS study;
CREATE SCHEMA IF NOT EXISTS leaderboard;
CREATE SCHEMA IF NOT EXISTS presence;
CREATE SCHEMA IF NOT EXISTS series;

-- -----------------------------------------------------------------------------
-- 1. auth_sec: Relational identity directory, JTI revocations, audit stream
-- -----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS auth_sec.user_directory (
    "UserId"           VARCHAR(64) PRIMARY KEY,
    "EmailNormalized"  VARCHAR(256) NOT NULL UNIQUE,
    "FullName"         VARCHAR(200) NOT NULL DEFAULT '',
    "Role"             VARCHAR(32)  NOT NULL DEFAULT 'Student'
                         CHECK ("Role" IN ('Student', 'Teacher', 'Admin', 'SuperAdmin', 'System')),
    "ProfilePicture"   VARCHAR(1024),
    "IsActive"         BOOLEAN      NOT NULL DEFAULT TRUE,
    "IsApproved"       BOOLEAN      NOT NULL DEFAULT TRUE,
    "IsDeleted"        BOOLEAN      NOT NULL DEFAULT FALSE,
    "UpdatedAtUtc"     TIMESTAMPTZ  NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS ix_user_directory_role_active
    ON auth_sec.user_directory ("Role", "IsDeleted", "IsActive");

CREATE TABLE IF NOT EXISTS auth_sec.revoked_tokens (
    "Jti"           VARCHAR(128) PRIMARY KEY,
    "UserId"        VARCHAR(64)  NOT NULL REFERENCES auth_sec.user_directory("UserId") ON DELETE CASCADE,
    "Reason"        VARCHAR(128) NOT NULL DEFAULT 'Revoked',
    "RevokedAtUtc"  TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    "ExpiresAtUtc"  TIMESTAMPTZ  NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_revoked_tokens_expires
    ON auth_sec.revoked_tokens ("ExpiresAtUtc");

CREATE TABLE IF NOT EXISTS auth_sec.audit_events (
    "Id"            UUID         PRIMARY KEY,
    "UserId"        VARCHAR(64)  NOT NULL,
    "Action"        VARCHAR(120) NOT NULL,
    "ResourceType"  VARCHAR(80)  NOT NULL DEFAULT '',
    "ResourceId"    VARCHAR(128) NOT NULL DEFAULT '',
    "IpAddress"     VARCHAR(64)  NOT NULL DEFAULT '',
    "CorrelationId" VARCHAR(128) NOT NULL DEFAULT '',
    "MetadataJson"  TEXT         NOT NULL DEFAULT '{}',
    "CreatedAtUtc"  TIMESTAMPTZ  NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS ix_audit_events_user_created ON auth_sec.audit_events ("UserId", "CreatedAtUtc" DESC);
CREATE INDEX IF NOT EXISTS ix_audit_events_action_created ON auth_sec.audit_events ("Action", "CreatedAtUtc" DESC);

-- -----------------------------------------------------------------------------
-- 2. connections: Teacher-Admin Approval & Strict Privacy Isolation
-- -----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS connections.teacher_admin_connections (
    "Id"               UUID        PRIMARY KEY,
    "TeacherUserId"    VARCHAR(64) NOT NULL REFERENCES auth_sec.user_directory("UserId") ON DELETE RESTRICT,
    "AdminUserId"      VARCHAR(64) NOT NULL REFERENCES auth_sec.user_directory("UserId") ON DELETE RESTRICT,
    "InitiatedBy"      VARCHAR(32) NOT NULL CHECK ("InitiatedBy" IN ('Teacher', 'Admin')),
    "Status"           VARCHAR(32) NOT NULL CHECK ("Status" IN ('Pending', 'Accepted', 'Rejected', 'Cancelled', 'Revoked')),
    "ActivePairGuard"  VARCHAR(160) UNIQUE,
    "RequestNote"      VARCHAR(500),
    "ResponseNote"     VARCHAR(500),
    "RequestedAtUtc"   TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    "RespondedAtUtc"   TIMESTAMPTZ,
    "RevokedAtUtc"     TIMESTAMPTZ,
    "RevokedByUserId"  VARCHAR(64),
    "Version"          BIGINT      NOT NULL DEFAULT 1,
    CONSTRAINT chk_teacher_admin_distinct CHECK ("TeacherUserId" <> "AdminUserId")
);

CREATE INDEX IF NOT EXISTS ix_conn_admin_status ON connections.teacher_admin_connections ("AdminUserId", "Status");
CREATE INDEX IF NOT EXISTS ix_conn_teacher_status ON connections.teacher_admin_connections ("TeacherUserId", "Status");

CREATE TABLE IF NOT EXISTS connections.connection_history (
    "Id"            UUID        PRIMARY KEY,
    "ConnectionId"  UUID        NOT NULL REFERENCES connections.teacher_admin_connections("Id") ON DELETE CASCADE,
    "TeacherUserId" VARCHAR(64) NOT NULL,
    "AdminUserId"   VARCHAR(64) NOT NULL,
    "ActorUserId"   VARCHAR(64) NOT NULL,
    "FromStatus"    VARCHAR(32) NOT NULL,
    "ToStatus"      VARCHAR(32) NOT NULL,
    "Note"          VARCHAR(500),
    "CreatedAtUtc"  TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS ix_conn_hist_conn ON connections.connection_history ("ConnectionId", "CreatedAtUtc" DESC);

-- -----------------------------------------------------------------------------
-- 3. study: Student Study Sessions, Daily Tracking, Goals, Streaks, Progress
-- -----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS study.student_study_profiles (
    "UserId"                 VARCHAR(64)  PRIMARY KEY REFERENCES auth_sec.user_directory("UserId") ON DELETE CASCADE,
    "TimeZoneId"             VARCHAR(100) NOT NULL DEFAULT 'UTC',
    "DailyGoalMinutes"       INT          NOT NULL DEFAULT 30 CHECK ("DailyGoalMinutes" BETWEEN 5 AND 720),
    "MinStreakMinutes"        INT          NOT NULL DEFAULT 15 CHECK ("MinStreakMinutes" BETWEEN 1 AND 360),
    "CurrentStreak"          INT          NOT NULL DEFAULT 0,
    "LongestStreak"          INT          NOT NULL DEFAULT 0,
    "TotalActiveDays"        INT          NOT NULL DEFAULT 0,
    "LastQualifiedLocalDate" VARCHAR(16),
    "TotalStudySeconds"      BIGINT       NOT NULL DEFAULT 0,
    "MilestonesUnlockedJson" TEXT         NOT NULL DEFAULT '[]',
    "UpdatedAtUtc"           TIMESTAMPTZ  NOT NULL DEFAULT NOW()
);

CREATE TABLE IF NOT EXISTS study.study_sessions (
    "Id"                 UUID         PRIMARY KEY,
    "UserId"             VARCHAR(64)  NOT NULL REFERENCES auth_sec.user_directory("UserId") ON DELETE CASCADE,
    "CourseId"           VARCHAR(64),
    "ExamSeriesId"       VARCHAR(64),
    "ContentType"        VARCHAR(48)  NOT NULL DEFAULT 'CourseLesson',
    "ResourceId"         VARCHAR(128),
    "ClientSessionNonce" VARCHAR(128),
    "TimeZoneId"         VARCHAR(100) NOT NULL DEFAULT 'UTC',
    "StartedAtUtc"       TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    "LastHeartbeatAtUtc" TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    "EndedAtUtc"         TIMESTAMPTZ,
    "ActiveSeconds"      INT          NOT NULL DEFAULT 0 CHECK ("ActiveSeconds" >= 0),
    "IsActive"           BOOLEAN      NOT NULL DEFAULT TRUE
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_study_sessions_nonce
    ON study.study_sessions ("UserId", "ClientSessionNonce") WHERE "ClientSessionNonce" IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_study_sessions_active
    ON study.study_sessions ("UserId", "IsActive", "LastHeartbeatAtUtc" DESC);

CREATE TABLE IF NOT EXISTS study.daily_study_summaries (
    "Id"                  UUID        PRIMARY KEY,
    "UserId"              VARCHAR(64) NOT NULL REFERENCES auth_sec.user_directory("UserId") ON DELETE CASCADE,
    "LocalDate"           VARCHAR(16) NOT NULL,
    "TotalStudySeconds"   INT         NOT NULL DEFAULT 0,
    "SessionCount"        INT         NOT NULL DEFAULT 0,
    "LessonsCompleted"    INT         NOT NULL DEFAULT 0,
    "VideosWatched"       INT         NOT NULL DEFAULT 0,
    "MaterialsAccessed"   INT         NOT NULL DEFAULT 0,
    "TestsAttempted"      INT         NOT NULL DEFAULT 0,
    "QuestionsPracticed"  INT         NOT NULL DEFAULT 0,
    "CoursesStudiedJson"  TEXT        NOT NULL DEFAULT '[]',
    "DailyGoalMinutes"    INT         NOT NULL DEFAULT 30,
    "GoalMet"             BOOLEAN     NOT NULL DEFAULT FALSE,
    "UpdatedAtUtc"        TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT ux_daily_study_user_date UNIQUE ("UserId", "LocalDate")
);

CREATE INDEX IF NOT EXISTS ix_daily_study_date ON study.daily_study_summaries ("LocalDate");

CREATE TABLE IF NOT EXISTS study.study_activity_events (
    "Id"              UUID         PRIMARY KEY,
    "UserId"          VARCHAR(64)  NOT NULL REFERENCES auth_sec.user_directory("UserId") ON DELETE CASCADE,
    "SessionId"       UUID,
    "EventType"       VARCHAR(64)  NOT NULL,
    "CourseId"        VARCHAR(64),
    "ExamSeriesId"    VARCHAR(64),
    "ResourceId"      VARCHAR(128),
    "DurationSeconds" INT          NOT NULL DEFAULT 0,
    "Quantity"        INT          NOT NULL DEFAULT 1,
    "LocalDate"       VARCHAR(16)  NOT NULL,
    "DedupeKey"       VARCHAR(160) UNIQUE,
    "OccurredAtUtc"   TIMESTAMPTZ  NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS ix_study_events_user_ts ON study.study_activity_events ("UserId", "OccurredAtUtc" DESC);
CREATE INDEX IF NOT EXISTS ix_study_events_course_ts ON study.study_activity_events ("CourseId", "OccurredAtUtc" DESC);
CREATE INDEX IF NOT EXISTS ix_study_events_series_ts ON study.study_activity_events ("ExamSeriesId", "OccurredAtUtc" DESC);

CREATE TABLE IF NOT EXISTS study.course_progress_entries (
    "Id"                 UUID         PRIMARY KEY,
    "UserId"             VARCHAR(64)  NOT NULL REFERENCES auth_sec.user_directory("UserId") ON DELETE CASCADE,
    "CourseId"           VARCHAR(64)  NOT NULL,
    "ItemId"             VARCHAR(128) NOT NULL,
    "ContentType"        VARCHAR(32)  NOT NULL DEFAULT 'Document',
    "WatchedSeconds"     INT          NOT NULL DEFAULT 0,
    "IsCompleted"        BOOLEAN      NOT NULL DEFAULT FALSE,
    "FirstAccessedAtUtc" TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    "LastAccessedAtUtc"  TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    "CompletedAtUtc"     TIMESTAMPTZ,
    CONSTRAINT ux_course_progress_user_course_item UNIQUE ("UserId", "CourseId", "ItemId")
);

CREATE INDEX IF NOT EXISTS ix_course_progress_course_completed
    ON study.course_progress_entries ("CourseId", "IsCompleted");

-- -----------------------------------------------------------------------------
-- 4. leaderboard: Configurable Rules, Append-Only Points Ledger & Snapshots
-- -----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS leaderboard.point_rules (
    "RuleKey"         VARCHAR(64)  PRIMARY KEY,
    "DisplayName"     VARCHAR(120) NOT NULL,
    "Description"     VARCHAR(500) NOT NULL DEFAULT '',
    "Points"          INT          NOT NULL CHECK ("Points" >= 0),
    "DailyCap"        INT          NOT NULL DEFAULT 0 CHECK ("DailyCap" >= 0),
    "CooldownSeconds" INT          NOT NULL DEFAULT 0 CHECK ("CooldownSeconds" >= 0),
    "IsActive"        BOOLEAN      NOT NULL DEFAULT TRUE,
    "UpdatedAtUtc"    TIMESTAMPTZ  NOT NULL DEFAULT NOW()
);

CREATE TABLE IF NOT EXISTS leaderboard.points_ledger (
    "Id"            UUID         PRIMARY KEY,
    "UserId"        VARCHAR(64)  NOT NULL REFERENCES auth_sec.user_directory("UserId") ON DELETE CASCADE,
    "RuleKey"       VARCHAR(64)  NOT NULL REFERENCES leaderboard.point_rules("RuleKey") ON DELETE RESTRICT,
    "Points"        INT          NOT NULL CHECK ("Points" > 0),
    "CourseId"      VARCHAR(64),
    "ExamSeriesId"  VARCHAR(64),
    "ReferenceType" VARCHAR(64)  NOT NULL DEFAULT '',
    "ReferenceId"   VARCHAR(128) NOT NULL DEFAULT '',
    "DedupeKey"     VARCHAR(200) UNIQUE,
    "WeekKey"       VARCHAR(16)  NOT NULL,
    "MonthKey"      VARCHAR(16)  NOT NULL,
    "AwardedAtUtc"  TIMESTAMPTZ  NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS ix_points_ledger_week_user ON leaderboard.points_ledger ("WeekKey", "UserId");
CREATE INDEX IF NOT EXISTS ix_points_ledger_month_user ON leaderboard.points_ledger ("MonthKey", "UserId");
CREATE INDEX IF NOT EXISTS ix_points_ledger_course_week ON leaderboard.points_ledger ("CourseId", "WeekKey");
CREATE INDEX IF NOT EXISTS ix_points_ledger_series_week ON leaderboard.points_ledger ("ExamSeriesId", "WeekKey");

CREATE TABLE IF NOT EXISTS leaderboard.leaderboard_snapshots (
    "Id"                UUID        PRIMARY KEY,
    "PeriodType"        VARCHAR(16) NOT NULL CHECK ("PeriodType" IN ('Weekly', 'Monthly', 'Overall')),
    "PeriodKey"         VARCHAR(16) NOT NULL,
    "ScopeType"         VARCHAR(24) NOT NULL CHECK ("ScopeType" IN ('Global', 'Course', 'ExamSeries')),
    "ScopeId"           VARCHAR(64) NOT NULL,
    "UserId"            VARCHAR(64) NOT NULL REFERENCES auth_sec.user_directory("UserId") ON DELETE CASCADE,
    "TotalPoints"       BIGINT      NOT NULL DEFAULT 0,
    "CurrentStreak"     INT         NOT NULL DEFAULT 0,
    "AchievementsCount" INT         NOT NULL DEFAULT 0,
    "Rank"              INT         NOT NULL DEFAULT 0,
    "UpdatedAtUtc"      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT ux_leaderboard_snapshot UNIQUE ("PeriodType", "PeriodKey", "ScopeType", "ScopeId", "UserId")
);

CREATE INDEX IF NOT EXISTS ix_leaderboard_rank_cover
    ON leaderboard.leaderboard_snapshots ("PeriodType", "PeriodKey", "ScopeType", "ScopeId", "TotalPoints" DESC, "CurrentStreak" DESC);

-- -----------------------------------------------------------------------------
-- 5. presence: Live Heartbeat Detection & DAU/WAU/MAU
-- -----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS presence.user_live_presence (
    "UserId"             VARCHAR(64) PRIMARY KEY REFERENCES auth_sec.user_directory("UserId") ON DELETE CASCADE,
    "Role"               VARCHAR(32) NOT NULL DEFAULT 'Student',
    "CurrentActivity"    VARCHAR(48) NOT NULL DEFAULT 'Online',
    "ActiveCourseId"     VARCHAR(64),
    "ActiveExamId"       VARCHAR(64),
    "ActiveSeriesId"     VARCHAR(64),
    "ConnectionCount"    INT         NOT NULL DEFAULT 1,
    "IsTabActive"        BOOLEAN     NOT NULL DEFAULT TRUE,
    "LastHeartbeatAtUtc" TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    "LastIpAddress"      VARCHAR(64),
    "UpdatedAtUtc"       TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS ix_live_presence_hb_role
    ON presence.user_live_presence ("LastHeartbeatAtUtc" DESC, "Role");

CREATE TABLE IF NOT EXISTS presence.daily_active_users (
    "Id"             UUID        PRIMARY KEY,
    "UserId"         VARCHAR(64) NOT NULL REFERENCES auth_sec.user_directory("UserId") ON DELETE CASCADE,
    "Role"           VARCHAR(32) NOT NULL DEFAULT 'Student',
    "ActiveDateUtc"  VARCHAR(16) NOT NULL,
    "FirstSeenAtUtc" TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    "LastSeenAtUtc"  TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT ux_dau_user_date UNIQUE ("UserId", "ActiveDateUtc")
);

CREATE INDEX IF NOT EXISTS ix_dau_date_role ON presence.daily_active_users ("ActiveDateUtc", "Role");

-- -----------------------------------------------------------------------------
-- 6. series: Exam Series Strict Single-Series Isolation Registry
-- -----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS series.exam_series_catalog (
    "SeriesId"      VARCHAR(64)  PRIMARY KEY,
    "Title"         VARCHAR(250) NOT NULL,
    "CreatedBy"     VARCHAR(64)  NOT NULL,
    "IsPublished"   BOOLEAN      NOT NULL DEFAULT FALSE,
    "Price"         NUMERIC(12,2) NOT NULL DEFAULT 0,
    "DiscountPrice" NUMERIC(12,2) NOT NULL DEFAULT 0,
    "CreatedAtUtc"  TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    "UpdatedAtUtc"  TIMESTAMPTZ  NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS ix_series_catalog_owner ON series.exam_series_catalog ("CreatedBy", "IsPublished");

CREATE TABLE IF NOT EXISTS series.exam_series_exam_map (
    "ExamId"       VARCHAR(64)  PRIMARY KEY,
    "SeriesId"     VARCHAR(64)  NOT NULL REFERENCES series.exam_series_catalog("SeriesId") ON DELETE CASCADE,
    "Title"        VARCHAR(250) NOT NULL,
    "CreatedBy"    VARCHAR(64)  NOT NULL,
    "Status"       VARCHAR(32)  NOT NULL DEFAULT 'Draft',
    "CreatedAtUtc" TIMESTAMPTZ  NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS ix_series_exam_map_series ON series.exam_series_exam_map ("SeriesId");

COMMIT;
