-- =============================================================================
-- Migration: V002__indexes_partitioning_and_views.sql
-- Analytical Views, BRIN/Covering Indexes & Monthly Partitioning Helpers
-- =============================================================================

BEGIN;

-- High-volume time-series BRIN indexes for multi-million row scale
CREATE INDEX IF NOT EXISTS brin_study_activity_events_ts
    ON study.study_activity_events USING BRIN ("OccurredAtUtc");

CREATE INDEX IF NOT EXISTS brin_points_ledger_ts
    ON leaderboard.points_ledger USING BRIN ("AwardedAtUtc");

CREATE INDEX IF NOT EXISTS brin_audit_events_ts
    ON auth_sec.audit_events USING BRIN ("CreatedAtUtc");

-- Partitioned archive tables for long-term compliance & fast rollups
CREATE TABLE IF NOT EXISTS study.study_activity_archive (
    "Id"              UUID        NOT NULL,
    "UserId"          VARCHAR(64) NOT NULL,
    "EventType"       VARCHAR(64) NOT NULL,
    "CourseId"        VARCHAR(64),
    "ExamSeriesId"    VARCHAR(64),
    "DurationSeconds" INT         NOT NULL DEFAULT 0,
    "OccurredAtUtc"   TIMESTAMPTZ NOT NULL,
    PRIMARY KEY ("Id", "OccurredAtUtc")
) PARTITION BY RANGE ("OccurredAtUtc");

CREATE TABLE IF NOT EXISTS study.study_activity_archive_2026_12
    PARTITION OF study.study_activity_archive
    FOR VALUES FROM ('2026-12-01T00:00:00Z') TO ('2027-01-01T00:00:00Z');

CREATE TABLE IF NOT EXISTS study.study_activity_archive_default
    PARTITION OF study.study_activity_archive DEFAULT;

-- Read-optimized SQL analytics views
CREATE OR REPLACE VIEW leaderboard.v_top_weekly_rankings AS
SELECT
    ls."PeriodKey",
    ls."ScopeType",
    ls."ScopeId",
    ls."UserId",
    ud."FullName",
    ud."ProfilePicture",
    ls."TotalPoints",
    ls."CurrentStreak",
    ls."AchievementsCount",
    DENSE_RANK() OVER (
        PARTITION BY ls."PeriodKey", ls."ScopeType", ls."ScopeId"
        ORDER BY ls."TotalPoints" DESC, ls."CurrentStreak" DESC, ls."UpdatedAtUtc" ASC
    ) AS "ComputedRank"
FROM leaderboard.leaderboard_snapshots ls
JOIN auth_sec.user_directory ud ON ud."UserId" = ls."UserId"
WHERE ls."PeriodType" = 'Weekly' AND ud."IsDeleted" = FALSE;

CREATE OR REPLACE VIEW study.v_course_progress_summary AS
SELECT
    "CourseId",
    "UserId",
    COUNT(*) FILTER (WHERE "IsCompleted" = TRUE) AS "CompletedItems",
    COUNT(*) AS "TouchedItems",
    SUM("WatchedSeconds") AS "TotalWatchedSeconds",
    MAX("LastAccessedAtUtc") AS "LastActivityAtUtc"
FROM study.course_progress_entries
GROUP BY "CourseId", "UserId";

CREATE OR REPLACE VIEW presence.v_live_online_users AS
SELECT
    p."UserId",
    ud."FullName",
    p."Role",
    p."CurrentActivity",
    p."ActiveCourseId",
    p."ActiveExamId",
    p."ActiveSeriesId",
    p."LastHeartbeatAtUtc"
FROM presence.user_live_presence p
JOIN auth_sec.user_directory ud ON ud."UserId" = p."UserId"
WHERE ud."IsDeleted" = FALSE
  AND ud."IsActive" = TRUE
  AND p."IsTabActive" = TRUE
  AND p."LastHeartbeatAtUtc" >= (NOW() - INTERVAL '90 seconds');

COMMIT;
