-- =========================================================================
-- ExamPlatform PostgreSQL 16 Migration V004
-- Purpose: Multilingual preferences, Roll Numbers, Teacher creator tracking,
--          Gamification (Badges, Levels, Progression Config, Content vs Test Points),
--          Course Hierarchy (Course -> Sections -> Chapters -> Contents),
--          Collaborative Course & Series Teacher Assignments, Bulk Import & Response Sheet Logs.
-- Safe for existing production data (additive ALTER TABLE / CREATE IF NOT EXISTS).
-- =========================================================================

BEGIN;

CREATE SCHEMA IF NOT EXISTS gamification;
CREATE SCHEMA IF NOT EXISTS courses;
CREATE SCHEMA IF NOT EXISTS qbank;
CREATE SCHEMA IF NOT EXISTS results;

-- -------------------------------------------------------------------------
-- 1. User Directory Extensions
-- -------------------------------------------------------------------------
ALTER TABLE auth_sec.user_directory
    ADD COLUMN IF NOT EXISTS "RollNumber" VARCHAR(64),
    ADD COLUMN IF NOT EXISTS "PreferredExamLanguage" VARCHAR(8) NOT NULL DEFAULT 'en',
    ADD COLUMN IF NOT EXISTS "CreatedByUserId" VARCHAR(64);

CREATE INDEX IF NOT EXISTS "IX_auth_sec_user_directory_CreatedByUserId"
    ON auth_sec.user_directory ("CreatedByUserId");

-- -------------------------------------------------------------------------
-- 2. Study Profile & Leaderboard Bucket Extensions
-- -------------------------------------------------------------------------
ALTER TABLE study.student_study_profiles
    ADD COLUMN IF NOT EXISTS "TimeZoneUpdatedAtUtc" TIMESTAMPTZ,
    ADD COLUMN IF NOT EXISTS "ContentEngagementPoints" BIGINT NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS "TestPerformancePoints" BIGINT NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS "BonusPoints" BIGINT NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS "TotalPoints" BIGINT NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS "CurrentLevelKey" VARCHAR(48) NOT NULL DEFAULT 'BEGINNER',
    ADD COLUMN IF NOT EXISTS "CurrentLevelName" VARCHAR(80) NOT NULL DEFAULT 'Beginner',
    ADD COLUMN IF NOT EXISTS "LastLevelEvaluatedAtUtc" TIMESTAMPTZ;

ALTER TABLE leaderboard.point_rules
    ADD COLUMN IF NOT EXISTS "Category" VARCHAR(32) NOT NULL DEFAULT 'ContentEngagement';

ALTER TABLE leaderboard.points_ledger
    ADD COLUMN IF NOT EXISTS "Category" VARCHAR(32) NOT NULL DEFAULT 'ContentEngagement';

ALTER TABLE leaderboard.leaderboard_snapshots
    ADD COLUMN IF NOT EXISTS "ContentPoints" BIGINT NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS "TestPoints" BIGINT NOT NULL DEFAULT 0;

-- -------------------------------------------------------------------------
-- 3. Gamification: Badges, Levels & Configurable Progression Rules
-- -------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS gamification.badge_definitions (
    "BadgeKey"        VARCHAR(64) PRIMARY KEY,
    "Name"            VARCHAR(120) NOT NULL,
    "Description"     VARCHAR(500) NOT NULL DEFAULT '',
    "IconKey"         VARCHAR(48) NOT NULL DEFAULT 'award',
    "CriteriaType"    VARCHAR(48) NOT NULL DEFAULT 'TotalActivities',
    "ThresholdValue"  DOUBLE PRECISION NOT NULL DEFAULT 1,
    "BonusPoints"     INT NOT NULL DEFAULT 25,
    "DisplayOrder"    INT NOT NULL DEFAULT 1,
    "IsActive"        BOOLEAN NOT NULL DEFAULT TRUE,
    "CreatedAtUtc"    TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    "UpdatedAtUtc"    TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS "IX_gamification_badge_definitions_ActiveOrder"
    ON gamification.badge_definitions ("IsActive", "DisplayOrder");

CREATE TABLE IF NOT EXISTS gamification.student_badges (
    "Id"             UUID PRIMARY KEY,
    "UserId"         VARCHAR(64) NOT NULL REFERENCES auth_sec.user_directory("UserId") ON DELETE CASCADE,
    "BadgeKey"       VARCHAR(64) NOT NULL REFERENCES gamification.badge_definitions("BadgeKey") ON DELETE RESTRICT,
    "ProgressValue"  DOUBLE PRECISION NOT NULL DEFAULT 0,
    "ReferenceId"    VARCHAR(128),
    "EarnedAtUtc"    TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT "UQ_student_badges_user_badge" UNIQUE ("UserId", "BadgeKey")
);

CREATE INDEX IF NOT EXISTS "IX_gamification_student_badges_UserEarned"
    ON gamification.student_badges ("UserId", "EarnedAtUtc");

CREATE TABLE IF NOT EXISTS gamification.level_definitions (
    "LevelKey"                 VARCHAR(48) PRIMARY KEY,
    "Name"                     VARCHAR(80) NOT NULL,
    "SortOrder"                INT NOT NULL,
    "MinPoints"                BIGINT NOT NULL DEFAULT 0,
    "DemotionThresholdPoints"  BIGINT NOT NULL DEFAULT 0,
    "MinBadgesRequired"        INT NOT NULL DEFAULT 0,
    "BadgeColor"               VARCHAR(24) NOT NULL DEFAULT '#4F46E5',
    "Description"              VARCHAR(300) NOT NULL DEFAULT '',
    "IsActive"                 BOOLEAN NOT NULL DEFAULT TRUE,
    "UpdatedAtUtc"             TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS "IX_gamification_level_definitions_ActiveOrder"
    ON gamification.level_definitions ("IsActive", "SortOrder");

CREATE TABLE IF NOT EXISTS gamification.student_level_history (
    "Id"              UUID PRIMARY KEY,
    "UserId"          VARCHAR(64) NOT NULL REFERENCES auth_sec.user_directory("UserId") ON DELETE CASCADE,
    "FromLevelKey"    VARCHAR(48) NOT NULL,
    "FromLevelName"   VARCHAR(80) NOT NULL,
    "ToLevelKey"      VARCHAR(48) NOT NULL,
    "ToLevelName"     VARCHAR(80) NOT NULL,
    "Direction"       VARCHAR(24) NOT NULL CHECK ("Direction" IN ('Promoted', 'Demoted', 'Initial')),
    "PointsAtChange"  BIGINT NOT NULL DEFAULT 0,
    "Reason"          VARCHAR(500) NOT NULL DEFAULT '',
    "ChangedAtUtc"    TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS "IX_gamification_student_level_history_UserDate"
    ON gamification.student_level_history ("UserId", "ChangedAtUtc");

CREATE TABLE IF NOT EXISTS gamification.progression_settings (
    "ConfigKey"                           VARCHAR(32) PRIMARY KEY DEFAULT 'DEFAULT',
    "EnableDemotion"                      BOOLEAN NOT NULL DEFAULT FALSE,
    "DemotionFloorLevelKey"               VARCHAR(48) NOT NULL DEFAULT 'BEGINNER',
    "PreserveBadgesOnDemotion"            BOOLEAN NOT NULL DEFAULT TRUE,
    "ContentMinutesPerPointBlock"         INT NOT NULL DEFAULT 10,
    "PointsPerContentBlock"               INT NOT NULL DEFAULT 5,
    "ExamScorePointMultiplier"            DOUBLE PRECISION NOT NULL DEFAULT 0.5,
    "MinPracticeScorePercentageForPoints" INT NOT NULL DEFAULT 30,
    "UpdatedBy"                           VARCHAR(64),
    "UpdatedAtUtc"                        TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

-- -------------------------------------------------------------------------
-- 4. Course Hierarchy & Collaborative Teacher Assignments
-- -------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS courses.course_catalog (
    "CourseId"      VARCHAR(64) PRIMARY KEY,
    "Title"         VARCHAR(250) NOT NULL,
    "CreatedBy"     VARCHAR(64) NOT NULL,
    "Status"        VARCHAR(32) NOT NULL DEFAULT 'Draft',
    "CreatedAtUtc"  TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    "UpdatedAtUtc"  TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS "IX_courses_course_catalog_CreatorStatus"
    ON courses.course_catalog ("CreatedBy", "Status");

CREATE TABLE IF NOT EXISTS courses.course_sections (
    "Id"            VARCHAR(64) PRIMARY KEY,
    "CourseId"      VARCHAR(64) NOT NULL REFERENCES courses.course_catalog("CourseId") ON DELETE CASCADE,
    "Title"         VARCHAR(250) NOT NULL,
    "OrderIndex"    INT NOT NULL DEFAULT 0,
    "UpdatedAtUtc"  TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS "IX_courses_course_sections_CourseOrder"
    ON courses.course_sections ("CourseId", "OrderIndex");

CREATE TABLE IF NOT EXISTS courses.course_chapters (
    "Id"            VARCHAR(64) PRIMARY KEY,
    "CourseId"      VARCHAR(64) NOT NULL,
    "SectionId"     VARCHAR(64) NOT NULL REFERENCES courses.course_sections("Id") ON DELETE CASCADE,
    "Title"         VARCHAR(250) NOT NULL,
    "Description"   VARCHAR(1000),
    "OrderIndex"    INT NOT NULL DEFAULT 0,
    "UpdatedAtUtc"  TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS "IX_courses_course_chapters_CourseSectionOrder"
    ON courses.course_chapters ("CourseId", "SectionId", "OrderIndex");

CREATE TABLE IF NOT EXISTS courses.course_contents (
    "ItemId"           VARCHAR(128) PRIMARY KEY,
    "CourseId"         VARCHAR(64) NOT NULL,
    "SectionId"        VARCHAR(64) NOT NULL,
    "ChapterId"        VARCHAR(64) NOT NULL REFERENCES courses.course_chapters("Id") ON DELETE CASCADE,
    "Title"            VARCHAR(250) NOT NULL,
    "ContentType"      VARCHAR(32) NOT NULL DEFAULT 'Document',
    "AssessmentId"     VARCHAR(64),
    "DurationSeconds"  INT NOT NULL DEFAULT 0,
    "OrderIndex"       INT NOT NULL DEFAULT 0,
    "IsDeleted"        BOOLEAN NOT NULL DEFAULT FALSE,
    "UpdatedAtUtc"     TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS "IX_courses_course_contents_ChapterOrder"
    ON courses.course_contents ("CourseId", "ChapterId", "OrderIndex");

CREATE TABLE IF NOT EXISTS courses.course_teacher_assignments (
    "Id"                   UUID PRIMARY KEY,
    "CourseId"             VARCHAR(64) NOT NULL REFERENCES courses.course_catalog("CourseId") ON DELETE CASCADE,
    "TeacherUserId"        VARCHAR(64) NOT NULL REFERENCES auth_sec.user_directory("UserId") ON DELETE CASCADE,
    "AssignedByUserId"     VARCHAR(64) NOT NULL,
    "CanManageSections"    BOOLEAN NOT NULL DEFAULT TRUE,
    "CanManageChapters"    BOOLEAN NOT NULL DEFAULT TRUE,
    "CanManageContent"     BOOLEAN NOT NULL DEFAULT TRUE,
    "CanManageAssessments" BOOLEAN NOT NULL DEFAULT TRUE,
    "CanEditSettings"      BOOLEAN NOT NULL DEFAULT FALSE,
    "IsActive"             BOOLEAN NOT NULL DEFAULT TRUE,
    "AssignedAtUtc"        TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    "RevokedAtUtc"         TIMESTAMPTZ,
    CONSTRAINT "UQ_course_teacher_assignment" UNIQUE ("CourseId", "TeacherUserId")
);

CREATE INDEX IF NOT EXISTS "IX_courses_teacher_assignments_TeacherActive"
    ON courses.course_teacher_assignments ("TeacherUserId", "IsActive");

CREATE TABLE IF NOT EXISTS series.series_teacher_assignments (
    "Id"                 UUID PRIMARY KEY,
    "SeriesId"           VARCHAR(64) NOT NULL REFERENCES series.exam_series_catalog("SeriesId") ON DELETE CASCADE,
    "TeacherUserId"      VARCHAR(64) NOT NULL REFERENCES auth_sec.user_directory("UserId") ON DELETE CASCADE,
    "AssignedByUserId"   VARCHAR(64) NOT NULL,
    "CanManageExams"     BOOLEAN NOT NULL DEFAULT TRUE,
    "CanManageMaterials" BOOLEAN NOT NULL DEFAULT TRUE,
    "CanEditSettings"    BOOLEAN NOT NULL DEFAULT FALSE,
    "IsActive"           BOOLEAN NOT NULL DEFAULT TRUE,
    "AssignedAtUtc"      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    "RevokedAtUtc"       TIMESTAMPTZ,
    CONSTRAINT "UQ_series_teacher_assignment" UNIQUE ("SeriesId", "TeacherUserId")
);

CREATE INDEX IF NOT EXISTS "IX_series_teacher_assignments_TeacherActive"
    ON series.series_teacher_assignments ("TeacherUserId", "IsActive");

CREATE TABLE IF NOT EXISTS connections.teacher_assignment_history (
    "Id"               UUID PRIMARY KEY,
    "TargetType"       VARCHAR(24) NOT NULL,
    "TargetId"         VARCHAR(64) NOT NULL,
    "TeacherUserId"    VARCHAR(64) NOT NULL,
    "ActorUserId"      VARCHAR(64) NOT NULL,
    "Action"           VARCHAR(32) NOT NULL,
    "PermissionsJson"  TEXT NOT NULL DEFAULT '{}',
    "Note"             VARCHAR(500),
    "CreatedAtUtc"     TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

-- -------------------------------------------------------------------------
-- 5. Question Bank Import Jobs & Response Sheet Logs
-- -------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS qbank.import_job_logs (
    "Id"                       UUID PRIMARY KEY,
    "JobId"                    VARCHAR(80) NOT NULL UNIQUE,
    "UploadedBy"               VARCHAR(64) NOT NULL,
    "FileName"                 VARCHAR(260) NOT NULL,
    "FileFormat"               VARCHAR(16) NOT NULL,
    "TotalDetected"            INT NOT NULL DEFAULT 0,
    "ValidCount"               INT NOT NULL DEFAULT 0,
    "InvalidCount"             INT NOT NULL DEFAULT 0,
    "DuplicateCount"           INT NOT NULL DEFAULT 0,
    "MissingTranslationCount"  INT NOT NULL DEFAULT 0,
    "Status"                   VARCHAR(32) NOT NULL DEFAULT 'Queued',
    "CreatedAtUtc"             TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    "CompletedAtUtc"           TIMESTAMPTZ
);

CREATE TABLE IF NOT EXISTS results.response_sheet_logs (
    "Id"                    UUID PRIMARY KEY,
    "ResultId"              VARCHAR(80) NOT NULL,
    "ExamId"                VARCHAR(64) NOT NULL,
    "UserId"                VARCHAR(64) NOT NULL,
    "IncludedExplanations"  BOOLEAN NOT NULL DEFAULT TRUE,
    "DownloadedAtUtc"       TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

-- Seed Point Rules updates + new rules
INSERT INTO leaderboard.point_rules ("RuleKey", "DisplayName", "Description", "Category", "Points", "DailyCap", "CooldownSeconds", "IsActive")
VALUES
    ('CHAPTER_COMPLETE',  'Chapter Completed',      'Complete all contents inside a course chapter',                      'ContentEngagement', 30,  180, 0,   TRUE),
    ('ACTIVE_STUDY_TIME', 'Active Learning Time',   'Earn engagement points per active verified study time block',        'ContentEngagement', 5,   120, 300, TRUE),
    ('UNIT_TEST_SUBMIT',  'Course Unit Test',       'Complete a chapter unit test inside a course',                       'TestPerformance',   25,  150, 30,  TRUE)
ON CONFLICT ("RuleKey") DO NOTHING;

UPDATE leaderboard.point_rules SET "Category" = 'TestPerformance' WHERE "RuleKey" IN ('EXAM_ATTEMPT', 'EXAM_PASS', 'PRACTICE_SUBMIT');
UPDATE leaderboard.point_rules SET "Category" = 'BonusStreak' WHERE "RuleKey" IN ('STUDY_GOAL_MET', 'STREAK_MILESTONE');

-- Seed Default Badges
INSERT INTO gamification.badge_definitions ("BadgeKey", "Name", "Description", "IconKey", "CriteriaType", "ThresholdValue", "BonusPoints", "DisplayOrder", "IsActive")
VALUES
    ('FIRST_STEP',         'First Step',         'Completed your first learning activity on the platform.',           'sparkles',        'TotalActivities',   1,   15,  1, TRUE),
    ('CONSISTENT_LEARNER', 'Consistent Learner', 'Maintained a 7-day active study streak.',                           'flame',           'StreakDays',        7,   40,  2, TRUE),
    ('DEDICATED_LEARNER',  'Dedicated Learner',  'Maintained a 30-day active study streak.',                          'calendar-check',  'StreakDays',        30,  100, 3, TRUE),
    ('STUDY_CHAMPION',     'Study Champion',     'Maintained a remarkable 100-day active study streak.',              'trophy',          'StreakDays',        100, 250, 4, TRUE),
    ('TEST_STARTER',       'Test Starter',       'Completed your first examination or chapter practice test.',        'clipboard-check', 'TestsCompleted',    1,   20,  5, TRUE),
    ('ACCURACY_MASTER',    'Accuracy Master',    'Achieved at least 80% accuracy on an assessment.',                  'target',          'MinAccuracy',       80,  60,  6, TRUE),
    ('TOP_PERFORMER',      'Top Performer',      'Scored 90% or higher in an examination or unit test.',              'medal',           'MinExamPercentage', 90,  100, 7, TRUE),
    ('KNOWLEDGE_EXPLORER', 'Knowledge Explorer', 'Completed 5 or more chapters or learning modules.',                 'compass',         'ChaptersCompleted', 5,   50,  8, TRUE)
ON CONFLICT ("BadgeKey") DO NOTHING;

-- Seed Default Progression Levels
INSERT INTO gamification.level_definitions ("LevelKey", "Name", "SortOrder", "MinPoints", "DemotionThresholdPoints", "MinBadgesRequired", "BadgeColor", "Description", "IsActive")
VALUES
    ('BEGINNER',         'Beginner',         1, 0,    0,    0, '#64748B', 'Getting started on your structured study journey.', TRUE),
    ('LEARNER',          'Learner',          2, 100,  60,   1, '#0EA5E9', 'Building regular study habits and finishing initial lessons.', TRUE),
    ('ACTIVE_LEARNER',   'Active Learner',   3, 300,  220,  2, '#10B981', 'Demonstrating consistent study activity and regular practice tests.', TRUE),
    ('ADVANCED_LEARNER', 'Advanced Learner', 4, 700,  550,  3, '#6366F1', 'Sustained momentum across chapters, notes, and assessments.', TRUE),
    ('EXPERT',           'Expert',           5, 1400, 1150, 4, '#8B5CF6', 'High accuracy across tests with dedicated daily study habits.', TRUE),
    ('CHAMPION',         'Champion',         6, 2500, 2100, 6, '#F59E0B', 'Top-tier mastery across coursework and competitive exams.', TRUE),
    ('MASTER',           'Master',           7, 4500, 3900, 7, '#EF4444', 'Peak academic excellence and enduring study discipline.', TRUE)
ON CONFLICT ("LevelKey") DO NOTHING;

INSERT INTO gamification.progression_settings ("ConfigKey") VALUES ('DEFAULT')
ON CONFLICT ("ConfigKey") DO NOTHING;

COMMIT;
