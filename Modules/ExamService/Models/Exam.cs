using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using System.ComponentModel.DataAnnotations;
using ExamPlatform.BuildingBlocks.Security;

namespace ExamService.Models
{
    // ==========================================
    // 1. CORE DATABASE ENTITIES
    // ==========================================

    [BsonIgnoreExtraElements]
    public class Exam : IOwnedResource
    {
        [BsonIgnore]
        string? IOwnedResource.OwnerId => CreatedBy;
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string ExamId { get; set; } = string.Empty;

        public string CourseId { get; set; } = string.Empty;
        public string ExamSeriesId { get; set; } = string.Empty;
        public string? ExamSeriesSectionId { get; set; }
        public bool IsFreePreview { get; set; } = false;

        [Required]
        public string Title { get; set; } = string.Empty;

        public string Description { get; set; } = string.Empty;
        public string ThumbnailUrl { get; set; } = string.Empty;

        [Required]
        public int DurationMinutes { get; set; }

        public DateTime? ScheduledStartTime { get; set; }
        public DateTime? ScheduledEndTime { get; set; }

        public ExamType Type { get; set; } = ExamType.MCQ;
        public ExamStatus Status { get; set; } = ExamStatus.Draft;

        public string CreatedBy { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime? UpdatedAt { get; set; }

        // Question & Section Management
        public List<string> QuestionIds { get; set; } = new();
        public List<ExamSection> Sections { get; set; } = new();

        // Post-exam Answer Key (uploaded by Teacher/Admin/SuperAdmin after the exam)
        public List<ExamAnswerKeyItem> AnswerKey { get; set; } = new();
        public DateTime? AnswerKeyUploadedAt { get; set; }
        public string? AnswerKeyUploadedBy { get; set; }

        // Exam Configuration
        public ExamSettings Settings { get; set; } = new();
        public ExamGrading Grading { get; set; } = new();
        public string? InstructionsHtml { get; set; }

        public double DefaultMarksPerQuestion { get; set; } = 1.0;
        public double DefaultNegativeMarksPerQuestion { get; set; } = 0.0;
        public double TotalMarks { get; set; }
        public double PassingMarks { get; set; }

        // Access Management
        public List<string> AllowedStudents { get; set; } = new(); // Empty = Public/All
        public List<string> BlockedStudents { get; set; } = new(); // Explicitly banned

        // Version Control
        public string Version { get; set; } = "1.0";
        public string? ParentExamId { get; set; }
        public bool IsLatestVersion { get; set; } = true;
    }

    [BsonIgnoreExtraElements]
    public class ExamSection
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = Guid.NewGuid().ToString();

        public string Title { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public int OrderIndex { get; set; } = 0;
        public double MarksPerQuestion { get; set; } = 1.0;
        public double NegativeMarksPerQuestion { get; set; } = 0.0;
        public List<string> QuestionIds { get; set; } = new();
    }

    [BsonIgnoreExtraElements]
    public class ExamAnswerKeyItem
    {
        public string QuestionId { get; set; } = string.Empty;
        public string? CorrectAnswer { get; set; }
        public List<string> CorrectOptions { get; set; } = new();
        public string UpdatedBy { get; set; } = string.Empty;
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }

    [BsonIgnoreExtraElements]
    public class ExamSettings
    {
        public bool RandomizeQuestions { get; set; } = false;
        public bool RandomizeSections { get; set; } = false;
        public bool AllowReview { get; set; } = false;
        public bool ShowResultsImmediately { get; set; } = false;
        public bool RequireProctoring { get; set; } = false;
        public bool PreventTabSwitch { get; set; } = false;
        public bool EnableAutoSubmit { get; set; } = true;
        public int? GracePeriodMinutes { get; set; } = 5;
    }

    [BsonIgnoreExtraElements]
    public class ExamGrading
    {
        public bool EnableNegativeMarking { get; set; } = false;
        public double NegativeMarkingPercentage { get; set; } = 0.25; 
        public bool SectionalPassMarksEnabled { get; set; } = false; 
    }

    // ==========================================
    // 2. ENUMS
    // ==========================================

    public enum ExamType
    {
        MCQ,
        Subjective,
        Mixed,
        CodeEvaluation
    }

    public enum ExamStatus
    {
        Draft,
        Published,
        Scheduled,
        Active,
        Completed,
        Cancelled,
        Archived
    }

    // ==========================================
    // 3. REQUEST DTOs (Incoming Data)
    // ==========================================

    public class CreateExamRequest
    {
        public string CourseId { get; set; } = string.Empty;
        public string? ExamSeriesId { get; set; }
        public string? ExamSeriesSectionId { get; set; }
        public bool IsFreePreview { get; set; } = false;

        [Required]
        public string Title { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string ThumbnailUrl { get; set; } = string.Empty;

        [Required]
        [Range(1, 1440)]
        public int DurationMinutes { get; set; } = 60;
        public DateTime? ScheduledStartTime { get; set; }
        public DateTime? ScheduledEndTime { get; set; }

        public ExamType Type { get; set; } = ExamType.MCQ;
        public ExamStatus? Status { get; set; }

        public List<string> QuestionIds { get; set; } = new();
        public List<ExamSection> Sections { get; set; } = new();
        public ExamSettings Settings { get; set; } = new();
        public ExamGrading Grading { get; set; } = new();

        public double DefaultMarksPerQuestion { get; set; } = 1.0;
        public double DefaultNegativeMarksPerQuestion { get; set; } = 0.0;
        public double TotalMarks { get; set; }
        public double PassingMarks { get; set; }

        public List<string> AllowedStudents { get; set; } = new();
        public List<string> BlockedStudents { get; set; } = new();
        public string? InstructionsHtml { get; set; }
    }

    public class ExamAnswerKeyEntryRequest
    {
        [Required] public string QuestionId { get; set; } = string.Empty;
        public string? CorrectAnswer { get; set; }
        public List<string> CorrectOptions { get; set; } = new();
    }

    public class SaveExamAnswerKeyRequest
    {
        [Required] public List<ExamAnswerKeyEntryRequest> Entries { get; set; } = new();
        public bool AutoEvaluate { get; set; } = true;
        public bool PublishResults { get; set; } = false;
    }

    public class EvaluateExamWithAnswerKeyRequest
    {
        public bool PublishResults { get; set; } = false;
    }

    public class UpdateInstructionsRequest
    {
        [Required] public string InstructionsHtml { get; set; } = string.Empty;
    }

    public class ReorderRequest
    {
        [Required] public List<string> OrderedIds { get; set; } = new();
    }

    public class CreateSectionRequest
    {
        [Required] public string Title { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        [Range(0.01, 1000)]
        public double MarksPerQuestion { get; set; } = 1.0;
        [Range(0, 1000)]
        public double NegativeMarksPerQuestion { get; set; } = 0.0;
    }

    public class UpdateSectionRequest : CreateSectionRequest
    {
        public List<string> QuestionIds { get; set; } = new();
    }

    public class BulkCandidatesRequest
    {
        [Required] public List<string> UserIds { get; set; } = new();
    }
    public class ScheduleRequest
    {
        [Required] 
        public DateTime StartTime { get; set; }
        
        public DateTime? EndTime { get; set; }
    }

    // ==========================================
    // 4. RESPONSE DTOs (Outgoing Data)
    // ==========================================

    public class ExamDto
    {
        public string Id { get; set; } = string.Empty;
        public string ExamId { get; set; } = string.Empty;
        public string CourseId { get; set; } = string.Empty;
        public string ExamSeriesId { get; set; } = string.Empty;
        public string? ExamSeriesSectionId { get; set; }
        public bool IsFreePreview { get; set; } = false;
        public string Title { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string ThumbnailUrl { get; set; } = string.Empty;
        public int DurationMinutes { get; set; }
        public DateTime? ScheduledStartTime { get; set; }
        public DateTime? ScheduledEndTime { get; set; }
        public ExamType Type { get; set; }
        public ExamStatus Status { get; set; }
        public string CreatedBy { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; }
        public string Version { get; set; } = "1.0";
        public int QuestionCount { get; set; }
        public int SectionCount { get; set; }
        public double DefaultMarksPerQuestion { get; set; } = 1.0;
        public double DefaultNegativeMarksPerQuestion { get; set; } = 0.0;
        public double TotalMarks { get; set; }
        public double PassingMarks { get; set; }
        public bool HasAnswerKey { get; set; }
        public DateTime? AnswerKeyUploadedAt { get; set; }
        public ExamSettings Settings { get; set; } = new();
        public ExamGrading Grading { get; set; } = new();
    }

    public class SectionDto
    {
        public string Id { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public int OrderIndex { get; set; }
        public double MarksPerQuestion { get; set; }
        public double NegativeMarksPerQuestion { get; set; }
        public int QuestionCount { get; set; }
        public double TotalMarks { get; set; }
    }

    public class ExamAnswerKeyEvaluationSummary
    {
        public string ExamId { get; set; } = string.Empty;
        public int AttemptsFound { get; set; }
        public int EvaluatedCount { get; set; }
        public int PublishedCount { get; set; }
        public int AwaitingManualCount { get; set; }
        public int AnswerKeyCount { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    public class ExamAnswerKeyCsvImportResult
    {
        public string Message { get; set; } = string.Empty;
        public int TotalRows { get; set; }
        public int MatchedCount { get; set; }
        public int FailedCount { get; set; }
        public List<ExamCsvErrorDto> Errors { get; set; } = new();
        public List<ExamAnswerKeyItem> SavedEntries { get; set; } = new();
        public ExamAnswerKeyEvaluationSummary? Evaluation { get; set; }
    }

    public class ExamVersionDto
    {
        public string VersionId { get; set; } = string.Empty; // E.g., v1.1
        public string ExamId { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; }
        public string CreatedBy { get; set; } = string.Empty;
        public bool IsActiveVersion { get; set; }
    }

    // ==========================================
    // 5. ANALYTICS & STATISTICS DTOs
    // ==========================================

    public class ExamStatisticsDto
    {
        public string ExamId { get; set; } = string.Empty;
        public int TotalAttempts { get; set; }
        public int TotalCompleted { get; set; }
        public double AverageScore { get; set; }
        public double HighestScore { get; set; }
        public double LowestScore { get; set; }
        public double PassRatePercentage { get; set; }
    }

    public class PerformanceMetricsDto
    {
        public Dictionary<string, double> AverageScoreBySection { get; set; } = new();
        public double AverageCompletionTimeMinutes { get; set; }
        public int TopPercentileThreshold { get; set; }
    }

    public class ExamCsvErrorDto
    {
        public int RowNumber { get; set; }
        public string QuestionPreview { get; set; } = string.Empty;
        public string Error { get; set; } = string.Empty;
    }

    public class ExamCsvImportedSectionDto
    {
        public string SectionTitle { get; set; } = string.Empty;
        public int QuestionCount { get; set; }
        public double TotalMarks { get; set; }
        public List<string> QuestionIds { get; set; } = new();
        public List<object> Questions { get; set; } = new();
    }

    public class ExamCsvImportResponse
    {
        public string Message { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public int TotalRows { get; set; }
        public int ImportedCount { get; set; }
        public int FailedCount { get; set; }
        public List<ExamCsvErrorDto> Errors { get; set; } = new();
        public List<ExamCsvImportedSectionDto> Sections { get; set; } = new();
    }

    public class AutoQuestionRuleRequest
    {
        public string? SectionTitle { get; set; }
        public string? Category { get; set; }
        public string? Subject { get; set; }
        public string? Topic { get; set; }
        public string? Difficulty { get; set; }
        public int? QuestionType { get; set; }
        [Range(1, 500)]
        public int Count { get; set; } = 5;
        [Range(0.01, 1000)]
        public double MarksPerQuestion { get; set; } = 1.0;
        [Range(0, 1000)]
        public double NegativeMarksPerQuestion { get; set; } = 0.0;
    }

    public class AutoGenerateExamQuestionsRequest
    {
        public bool OnlyPublished { get; set; } = false;
        public bool AllowPartial { get; set; } = false;
        [Required]
        public List<AutoQuestionRuleRequest> Rules { get; set; } = new();
    }

    public class AutoCreateExamRequest : AutoGenerateExamQuestionsRequest
    {
        public string CourseId { get; set; } = string.Empty;
        public string? ExamSeriesId { get; set; }
        public string? ExamSeriesSectionId { get; set; }
        public bool IsFreePreview { get; set; } = false;
        [Required]
        public string Title { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string ThumbnailUrl { get; set; } = string.Empty;
        [Range(1, 1440)]
        public int DurationMinutes { get; set; } = 60;
        public DateTime? ScheduledStartTime { get; set; }
        public DateTime? ScheduledEndTime { get; set; }
        public ExamType Type { get; set; } = ExamType.MCQ;
        public ExamStatus Status { get; set; } = ExamStatus.Draft;
        public double? PassingMarks { get; set; }
        public double DefaultMarksPerQuestion { get; set; } = 1.0;
        public double DefaultNegativeMarksPerQuestion { get; set; } = 0.0;
        public ExamSettings Settings { get; set; } = new();
        public ExamGrading Grading { get; set; } = new();
        public string? InstructionsHtml { get; set; }
    }

    public class AutoGeneratedSectionDto
    {
        public string SectionTitle { get; set; } = string.Empty;
        public int RequestedCount { get; set; }
        public int SelectedCount { get; set; }
        public double MarksPerQuestion { get; set; } = 1.0;
        public double NegativeMarksPerQuestion { get; set; } = 0.0;
        public double TotalMarks { get; set; }
        public List<string> QuestionIds { get; set; } = new();
        public List<object> Questions { get; set; } = new();
    }

    public class AutoGenerateExamQuestionsResponse
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public int TotalQuestions { get; set; }
        public double TotalMarks { get; set; }
        public List<AutoGeneratedSectionDto> Sections { get; set; } = new();
    }

    public class CompletionStatsDto
    {
        public double CompletionRatePercentage { get; set; }
        public double DropoutRatePercentage { get; set; }
        public string AverageTimeToComplete { get; set; } = string.Empty; // e.g., "45m 30s"
    }

    public class QuestionAnalysisDto
    {
        public List<QuestionMetricDto> ToughestQuestions { get; set; } = new();
        public List<QuestionMetricDto> EasiestQuestions { get; set; } = new();
    }

    public class QuestionMetricDto
    {
        public string QuestionId { get; set; } = string.Empty;
        public int AttemptCount { get; set; }
        public int CorrectCount { get; set; }
        public double SuccessRatePercentage { get; set; } 
    }
}