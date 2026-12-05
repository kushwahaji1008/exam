-- =============================================================================
-- Rollback Script: V001__rollback.sql
-- Safe teardown in reverse dependency order
-- =============================================================================

BEGIN;

DROP VIEW IF EXISTS presence.v_live_online_users;
DROP VIEW IF EXISTS study.v_course_progress_summary;
DROP VIEW IF EXISTS leaderboard.v_top_weekly_rankings;
DROP TABLE IF EXISTS study.study_activity_archive;

DROP SCHEMA IF EXISTS series CASCADE;
DROP SCHEMA IF EXISTS presence CASCADE;
DROP SCHEMA IF EXISTS leaderboard CASCADE;
DROP SCHEMA IF EXISTS study CASCADE;
DROP SCHEMA IF EXISTS connections CASCADE;
DROP SCHEMA IF EXISTS auth_sec CASCADE;

COMMIT;
