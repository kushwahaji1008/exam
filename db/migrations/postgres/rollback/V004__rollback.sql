BEGIN;

DROP TABLE IF EXISTS results.response_sheet_logs;
DROP TABLE IF EXISTS qbank.import_job_logs;
DROP TABLE IF EXISTS connections.teacher_assignment_history;
DROP TABLE IF EXISTS series.series_teacher_assignments;
DROP TABLE IF EXISTS courses.course_teacher_assignments;
DROP TABLE IF EXISTS courses.course_contents;
DROP TABLE IF EXISTS courses.course_chapters;
DROP TABLE IF EXISTS courses.course_sections;
DROP TABLE IF EXISTS courses.course_catalog;
DROP TABLE IF EXISTS gamification.progression_settings;
DROP TABLE IF EXISTS gamification.student_level_history;
DROP TABLE IF EXISTS gamification.level_definitions;
DROP TABLE IF EXISTS gamification.student_badges;
DROP TABLE IF EXISTS gamification.badge_definitions;

DROP SCHEMA IF EXISTS results;
DROP SCHEMA IF EXISTS qbank;
DROP SCHEMA IF EXISTS courses;
DROP SCHEMA IF EXISTS gamification;

COMMIT;
