using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace CourseService.Models.V1;

[BsonIgnoreExtraElements]
public class CourseChapter
{
    [BsonId]
    [BsonRepresentation(BsonType.String)]
    public string Id { get; set; } = Guid.NewGuid().ToString();

    [Required]
    public string Title { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;
    public int OrderIndex { get; set; }
    public List<CurriculumItem> Contents { get; set; } = new();
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }
}

public class CourseTeacherPermissionInput
{
    [Required] public string TeacherUserId { get; set; } = string.Empty;
    public bool CanManageSections { get; set; } = true;
    public bool CanManageChapters { get; set; } = true;
    public bool CanManageContent { get; set; } = true;
    public bool CanManageAssessments { get; set; } = true;
    public bool CanEditSettings { get; set; } = false;
}

public class AssignCourseTeacherRequest : CourseTeacherPermissionInput
{
    public string? Note { get; set; }
}

public class UpdateCourseTeacherPermissionsRequest
{
    public bool CanManageSections { get; set; } = true;
    public bool CanManageChapters { get; set; } = true;
    public bool CanManageContent { get; set; } = true;
    public bool CanManageAssessments { get; set; } = true;
    public bool CanEditSettings { get; set; } = false;
    public string? Note { get; set; }
}

public sealed record EligibleCourseTeacherDto(
    string UserId,
    string Name,
    string Email,
    string? Username,
    string? CreatedByUserId,
    bool IsConnectedWithAdmin,
    bool IsCreatedByAdmin);

public sealed record CourseTeacherAssignmentDto(
    string CourseId,
    string TeacherUserId,
    string TeacherName,
    string TeacherEmail,
    string AssignedByUserId,
    bool CanManageSections,
    bool CanManageChapters,
    bool CanManageContent,
    bool CanManageAssessments,
    bool CanEditSettings,
    bool IsActive,
    DateTime AssignedAtUtc);

public sealed record CourseTeacherHistoryDto(
    Guid Id,
    string TargetType,
    string TargetId,
    string TeacherUserId,
    string TeacherName,
    string ActorUserId,
    string Action,
    string PermissionsJson,
    string? Note,
    DateTime CreatedAtUtc);

public class CreateChapterRequest
{
    [Required] public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public int? OrderIndex { get; set; }
}

public class UpdateChapterRequest
{
    public string? Title { get; set; }
    public string? Description { get; set; }
    public int? OrderIndex { get; set; }
}

public class MoveChapterRequest
{
    [Required] public string TargetSectionId { get; set; } = string.Empty;
    public int? TargetOrderIndex { get; set; }
}

public class MoveContentItemRequest
{
    [Required] public string TargetSectionId { get; set; } = string.Empty;
    [Required] public string TargetChapterId { get; set; } = string.Empty;
    public int? TargetOrderIndex { get; set; }
}

public class ChapterContentRequest
{
    [Required] public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    [Required] public CurriculumType Type { get; set; } = CurriculumType.Video;
    public string? ContentUrl { get; set; }
    public string? LocalStoragePath { get; set; }
    public string? AssessmentId { get; set; }
    public bool IsFreePreview { get; set; }
    public int DurationSeconds { get; set; }
    public int? OrderIndex { get; set; }
}

[BsonIgnoreExtraElements]
public class CourseAssessment
{
    [BsonId]
    [BsonRepresentation(BsonType.String)]
    public string Id { get; set; } = Guid.NewGuid().ToString();

    public string AssessmentId { get; set; } = $"CAT-{RandomNumberGenerator.GetInt32(100_000, 1_000_000)}";
    public string CourseId { get; set; } = string.Empty;
    public string SectionId { get; set; } = string.Empty;
    public string ChapterId { get; set; } = string.Empty;
    public string ContentItemId { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string AssessmentType { get; set; } = "UnitTest"; // UnitTest | PracticeTest | Test

    public string? SubjectId { get; set; }
    public string? TopicId { get; set; }
    public string? DifficultyId { get; set; }

    public List<string> QuestionIds { get; set; } = new();
    public int DurationMinutes { get; set; } = 20;
    public double MarksPerQuestion { get; set; } = 1.0;
    public double NegativeMarksPerQuestion { get; set; } = 0.0;
    public double TotalMarks { get; set; }
    public double PassingMarks { get; set; }
    public bool ShuffleQuestions { get; set; }
    public bool ShowExplanations { get; set; } = true;
    public int MaxAttempts { get; set; } // 0 = unlimited
    public bool IsFreePreview { get; set; }
    public bool IsPublished { get; set; } = true;
    public bool IsArchived { get; set; }

    public string? Instructions { get; set; }
    public string? InstructionsHi { get; set; }

    public string CreatedBy { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAtUtc { get; set; }
}

[BsonIgnoreExtraElements]
public class CourseAssessmentAttempt
{
    [BsonId]
    [BsonRepresentation(BsonType.String)]
    public string Id { get; set; } = Guid.NewGuid().ToString();

    public string AttemptId { get; set; } = $"CAA-{RandomNumberGenerator.GetInt32(100_000, 1_000_000)}";
    public string AssessmentId { get; set; } = string.Empty;
    public string CourseId { get; set; } = string.Empty;
    public string SectionId { get; set; } = string.Empty;
    public string ChapterId { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string AssessmentType { get; set; } = "UnitTest";

    public string DefaultLanguage { get; set; } = "en";
    public Dictionary<string, string> QuestionLanguagePreferences { get; set; } = new();

    public string Status { get; set; } = "InProgress"; // InProgress | Submitted
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAtUtc { get; set; } = DateTime.UtcNow.AddMinutes(20);
    public DateTime? SubmittedAtUtc { get; set; }

    public int TotalQuestions { get; set; }
    public int CorrectCount { get; set; }
    public int WrongCount { get; set; }
    public int SkippedCount { get; set; }
    public double Score { get; set; }
    public double MaxScore { get; set; }
    public double PassingMarks { get; set; }
    public bool Passed { get; set; }
    public double Percentage { get; set; }

    public List<CoursePracticeQuestionItem> Items { get; set; } = new();
}

public class CreateCourseAssessmentRequest
{
    [Required] public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string AssessmentType { get; set; } = "UnitTest"; // UnitTest | PracticeTest | Test
    public string? SubjectId { get; set; }
    public string? TopicId { get; set; }
    public string? DifficultyId { get; set; }
    public List<string>? QuestionIds { get; set; }
    [Range(0, 100)] public int AutoGenerateCount { get; set; }
    [Range(1, 300)] public int DurationMinutes { get; set; } = 20;
    [Range(0.25, 100)] public double MarksPerQuestion { get; set; } = 1.0;
    [Range(0, 50)] public double NegativeMarksPerQuestion { get; set; } = 0.0;
    [Range(0, 10000)] public double PassingMarks { get; set; } = 0.0;
    public bool ShuffleQuestions { get; set; }
    public bool ShowExplanations { get; set; } = true;
    [Range(0, 100)] public int MaxAttempts { get; set; }
    public bool IsFreePreview { get; set; }
    public bool IsPublished { get; set; } = true;
    public string? Instructions { get; set; }
    public string? InstructionsHi { get; set; }
}

public class UpdateCourseAssessmentRequest
{
    public string? Title { get; set; }
    public string? Description { get; set; }
    public string? AssessmentType { get; set; }
    public List<string>? QuestionIds { get; set; }
    public int? DurationMinutes { get; set; }
    public double? MarksPerQuestion { get; set; }
    public double? NegativeMarksPerQuestion { get; set; }
    public double? PassingMarks { get; set; }
    public bool? ShuffleQuestions { get; set; }
    public bool? ShowExplanations { get; set; }
    public int? MaxAttempts { get; set; }
    public bool? IsFreePreview { get; set; }
    public bool? IsPublished { get; set; }
    public string? Instructions { get; set; }
    public string? InstructionsHi { get; set; }
}

public class StartCourseAssessmentRequest
{
    public string? Language { get; set; }
}

public class UpdateCourseQuestionLanguageRequest
{
    [Required] public string Language { get; set; } = "en";
}

public class SubmitCourseAssessmentRequest
{
    public List<SubmitCoursePracticeAnswerItem> Answers { get; set; } = new();
}
