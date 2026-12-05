-- =============================================================================
-- Migration: V003__seed_default_point_rules.sql
-- Idempotent seed of configurable educational point rules
-- =============================================================================

INSERT INTO leaderboard.point_rules ("RuleKey", "DisplayName", "Description", "Points", "DailyCap", "CooldownSeconds", "IsActive", "UpdatedAtUtc")
VALUES
    ('LESSON_COMPLETE',  'Lesson Completed',        'Complete a course lesson or module item',                  15,  150, 0,  TRUE, NOW()),
    ('VIDEO_WATCH',      'Video Lecture Watched',   'Watch an educational video lecture',                       10,  100, 60, TRUE, NOW()),
    ('MATERIAL_ACCESS',  'Study Material Reviewed', 'Open/study course or exam-series notes/PDF material',      5,   50,  60, TRUE, NOW()),
    ('COURSE_COMPLETE',  'Course Completed',        'Complete 100% of a course curriculum',                     100, 200, 0,  TRUE, NOW()),
    ('EXAM_ATTEMPT',     'Examination Attempted',   'Submit a formal examination attempt',                      25,  150, 30, TRUE, NOW()),
    ('EXAM_PASS',        'Examination Milestone',   'Pass a published examination',                             50,  250, 0,  TRUE, NOW()),
    ('PRACTICE_SUBMIT',  'Topic Practice Quiz',     'Complete a topic/subject practice quiz',                   10,  100, 30, TRUE, NOW()),
    ('STUDY_GOAL_MET',   'Daily Study Goal Met',    'Reach your configured daily study target minutes',         20,  20,  0,  TRUE, NOW()),
    ('STREAK_MILESTONE', 'Study Streak Milestone',  'Unlock a 3, 7, 14, 30, 60, or 100 day streak milestone',   30,  60,  0,  TRUE, NOW())
ON CONFLICT ("RuleKey") DO NOTHING;
