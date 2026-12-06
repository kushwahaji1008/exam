using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using ExamPlatform.BuildingBlocks.Security;

namespace QuestionBankService.Models
{
    #region 1. Entities (Database Models)

    [BsonIgnoreExtraElements]
    public class Question : IOwnedResource
    {
        [BsonIgnore]
        string? IOwnedResource.OwnerId => CreatedBy;
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = Guid.NewGuid().ToString();

        // Core Content (Primary / English + Bilingual Translations)
        public string QuestionText { get; set; } = string.Empty;
        public string? QuestionTextHi { get; set; }
        public string? Instructions { get; set; }
        public string? InstructionsHi { get; set; }
        public QuestionType Type { get; set; } = QuestionType.MCQ;
        public List<QuestionOption> Options { get; set; } = new();
        public Dictionary<string, QuestionTranslationContent> Translations { get; set; } = new();

        // Practice-only reference answer (used for Course Practice Tests; formal Exams always use external Answer Key)
        public string? CorrectAnswer { get; set; }
        public List<string> CorrectOptions { get; set; } = new();
        public string? Explanation { get; set; }
        public string? ExplanationHi { get; set; }

        // Media & Formatting
        public string? ImageUrl { get; set; }
        public string? CodeSnippet { get; set; }

        // Metadata (Classification & Partitioning)
        public string DifficultyId { get; set; } = string.Empty; // Changed to support dynamic Difficulty CRUD
        public string? CategoryId { get; set; }
        public string? SubjectId { get; set; }
        public string? TopicId { get; set; }
        public string? SubtopicId { get; set; }
        public string? ChapterId { get; set; }
        public string? ExamSeriesId { get; set; }
        public string? CourseId { get; set; }
        public string Language { get; set; } = "en";
        public double DefaultMarks { get; set; } = 1.0;
        public double DefaultNegativeMarks { get; set; } = 0.0;
        public string? ContentHash { get; set; }
        public List<string> Tags { get; set; } = new();

        // Specialized Question-Type Payloads (English + Hindi)
        public List<MatchPair> MatchPairs { get; set; } = new();
        public string? AssertionText { get; set; }
        public string? AssertionTextHi { get; set; }
        public string? ReasonText { get; set; }
        public string? ReasonTextHi { get; set; }
        public double? NumericalAnswer { get; set; }
        public double? NumericalTolerance { get; set; }
        public string? NumericalUnit { get; set; }
        public string? PassageId { get; set; }
        public string? PassageText { get; set; }
        public string? PassageTextHi { get; set; }

        // Lifecycle, Review & Versioning
        public QuestionStatus Status { get; set; } = QuestionStatus.Draft;
        public int Version { get; set; } = 1;
        public string? ParentQuestionId { get; set; } // Used if this is a duplicated question
        public List<ReviewLog> ReviewHistory { get; set; } = new();

        // Audit & Scope (including Soft Deletion archival)
        public bool IsExamExclusive { get; set; } = false;
        public string? ExclusiveExamId { get; set; }
        public string CreatedBy { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public string? UpdatedBy { get; set; }
        public DateTime? UpdatedAt { get; set; }
        public bool IsActive { get; set; } = true;
        public bool IsDeleted { get; set; } = false;
        public DateTime? DeletedAt { get; set; }
        public string? DeletedBy { get; set; }
    }

    [BsonIgnoreExtraElements]
    public class QuestionTranslationContent
    {
        public string QuestionText { get; set; } = string.Empty;
        public string? Instructions { get; set; }
        public string? Explanation { get; set; }
        public string? PassageText { get; set; }
        public string? AssertionText { get; set; }
        public string? ReasonText { get; set; }
    }

    [BsonIgnoreExtraElements]
    public class QuestionVersion
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = Guid.NewGuid().ToString();
        
        [Required]
        public string OriginalQuestionId { get; set; } = string.Empty;
        public int VersionNumber { get; set; }
        public Question SnapshotData { get; set; } = new(); // Complete copy of the question at that time
        
        public string CreatedBy { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }

    public class QuestionOption
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string Text { get; set; } = string.Empty;
        public string? TextHi { get; set; }
        public string? ImageUrl { get; set; }
        public Dictionary<string, string> Translations { get; set; } = new();
    }

    public class MatchPair
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string LeftText { get; set; } = string.Empty;
        public string RightText { get; set; } = string.Empty;
        public string? LeftTextHi { get; set; }
        public string? RightTextHi { get; set; }
    }

    [BsonIgnoreExtraElements]
    public class QuestionBankMetadataPartition
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = string.Empty;
        public QuestionType Type { get; set; }
        public string PartitionCollection { get; set; } = "question_bank_mcq";
        public string? CategoryId { get; set; }
        public string? SubjectId { get; set; }
        public string? TopicId { get; set; }
        public string? SubtopicId { get; set; }
        public string? ChapterId { get; set; }
        public string? ExamSeriesId { get; set; }
        public string? CourseId { get; set; }
        public string DifficultyId { get; set; } = string.Empty;
        public string Language { get; set; } = "en";
        public double DefaultMarks { get; set; } = 1.0;
        public double DefaultNegativeMarks { get; set; } = 0.0;
        public string? ContentHash { get; set; }
        public List<string> Tags { get; set; } = new();
        public QuestionStatus Status { get; set; }
        public bool IsExamExclusive { get; set; }
        public string? ExclusiveExamId { get; set; }
        public string CreatedBy { get; set; } = string.Empty;
        public bool IsActive { get; set; } = true;
        public bool IsDeleted { get; set; } = false;
        public string? QuestionTextHi { get; set; }
        public List<string> AvailableLanguages { get; set; } = new() { "en" };
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }

    [BsonIgnoreExtraElements]
    public class QuestionTypePartitionDocument
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = string.Empty;
        public string QuestionText { get; set; } = string.Empty;
        public string? QuestionTextHi { get; set; }
        public string? Instructions { get; set; }
        public string? InstructionsHi { get; set; }
        public QuestionType Type { get; set; }
        public List<QuestionOption> Options { get; set; } = new();
        public List<MatchPair> MatchPairs { get; set; } = new();
        public string? AssertionText { get; set; }
        public string? AssertionTextHi { get; set; }
        public string? ReasonText { get; set; }
        public string? ReasonTextHi { get; set; }
        public double? NumericalAnswer { get; set; }
        public double? NumericalTolerance { get; set; }
        public string? NumericalUnit { get; set; }
        public string? PassageId { get; set; }
        public string? PassageText { get; set; }
        public string? PassageTextHi { get; set; }
        public string? CodeSnippet { get; set; }
        public string? ImageUrl { get; set; }
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }

    public class ReviewLog
    {
        public string ReviewerId { get; set; } = string.Empty;
        public QuestionStatus Action { get; set; } // e.g., Approved, Rejected, PendingReview
        public string Comment { get; set; } = string.Empty;
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    }

    // Dynamic Classifications (Supporting your Categories, Subjects, Topics, Tags, Difficulties endpoints)
    
    public class Category
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string Name { get; set; } = string.Empty;
        public string? Description { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }

    public class Subject
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string CategoryId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }

    public class Topic
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string SubjectId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }

    public class Subtopic
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string TopicId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }

    public class Chapter
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string SubjectId { get; set; } = string.Empty;
        public string? TopicId { get; set; }
        public string Name { get; set; } = string.Empty;
        public int OrderIndex { get; set; } = 0;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }

    public class Tag
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string Name { get; set; } = string.Empty;
    }

    public class Difficulty
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string Name { get; set; } = string.Empty; // e.g., "Easy", "Medium", "Hard", "Expert"
        public int Weight { get; set; } // Used for adaptive testing calculations
    }

    #endregion

    #region 2. Enums

    public enum QuestionType
    {
        MCQ,              // Multiple Choice - Single Answer
        MultipleCorrect,  // Multiple Choice - Multiple Answers
        TrueFalse,
        Subjective,       // Short Answer
        LongAnswer,       // Essay Type
        CodeEvaluation,   // Programming Questions
        FillInTheBlanks,
        MatchFollowing,
        AssertionReason,
        Numerical,
        PassageBased
    }

    // Note: Replaced your old static DifficultyLevel enum with dynamic Difficulty entity above, 
    // but kept this enum in case you want to use it for backwards compatibility.
    public enum DifficultyLevel
    {
        Easy,
        Medium,
        Hard,
        Expert
    }

    public enum QuestionStatus
    {
        Draft,
        PendingReview,
        Approved,
        Rejected,
        Published,
        Archived
    }

    #endregion

    #region 3. Request DTOs

    public class CreateQuestionRequest : IValidatableObject
    {
        public string QuestionText { get; set; } = string.Empty;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? QuestionTextHi { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Instructions { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? InstructionsHi { get; set; }
        public QuestionType Type { get; set; } = QuestionType.MCQ;
        public List<QuestionOption> Options { get; set; } = new();
        public Dictionary<string, QuestionTranslationContent>? Translations { get; set; }

        public string DifficultyId { get; set; } = string.Empty;
        public string? CategoryId { get; set; }
        public string? SubjectId { get; set; }
        public string? TopicId { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? SubtopicId { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ChapterId { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ExamSeriesId { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? CourseId { get; set; }
        public string Language { get; set; } = "en";
        public double DefaultMarks { get; set; } = 1.0;
        public double DefaultNegativeMarks { get; set; } = 0.0;
        public List<string> Tags { get; set; } = new();

        public string? ImageUrl { get; set; }
        public string? CodeSnippet { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? CorrectAnswer { get; set; }
        public List<string> CorrectOptions { get; set; } = new();
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Explanation { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ExplanationHi { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<MatchPair>? MatchPairs { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? AssertionText { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? AssertionTextHi { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ReasonText { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ReasonTextHi { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? NumericalAnswer { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? NumericalTolerance { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? NumericalUnit { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? PassageId { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? PassageText { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? PassageTextHi { get; set; }

        public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
        {
            var hasHi = Translations != null && Translations.TryGetValue("hi", out var hi) && !string.IsNullOrWhiteSpace(hi.QuestionText);
            var hasEn = Translations != null && Translations.TryGetValue("en", out var en) && !string.IsNullOrWhiteSpace(en.QuestionText);
            if (string.IsNullOrWhiteSpace(QuestionText) && string.IsNullOrWhiteSpace(QuestionTextHi) && !hasHi && !hasEn)
            {
                yield return new ValidationResult("At least QuestionText (English) or QuestionTextHi (Hindi) is required.", new[] { nameof(QuestionText) });
            }
        }
    }

    public class OptionRequest
    {
        [Required]
        public string Text { get; set; } = string.Empty;
        public string? TextHi { get; set; }
        public string? ImageUrl { get; set; }
    }

    public class ReviewCommentRequest
    {
        [Required]
        public string Comment { get; set; } = string.Empty;
    }

    public class ExportQuestionsRequest
    {
        public List<string>? CategoryIds { get; set; }
        public List<string>? SubjectIds { get; set; }
        public QuestionStatus? Status { get; set; }
        public string Format { get; set; } = "json"; // "json", "csv", "excel"
    }

    #endregion

    #region 4. Response DTOs

    public class QuestionDto
    {
        public string Id { get; set; } = string.Empty;
        public string QuestionText { get; set; } = string.Empty;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? QuestionTextHi { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Instructions { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? InstructionsHi { get; set; }
        public QuestionType Type { get; set; }
        public List<QuestionOption> Options { get; set; } = new();
        public Dictionary<string, QuestionTranslationContent> Translations { get; set; } = new();
        public List<string> AvailableLanguages { get; set; } = new() { "en" };

        public string DifficultyId { get; set; } = string.Empty;
        public string? CategoryId { get; set; }
        public string? SubjectId { get; set; }
        public string? TopicId { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? SubtopicId { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ChapterId { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ExamSeriesId { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? CourseId { get; set; }
        public string Language { get; set; } = "en";
        public double DefaultMarks { get; set; } = 1.0;
        public double DefaultNegativeMarks { get; set; } = 0.0;
        public List<string> Tags { get; set; } = new();

        public string? ImageUrl { get; set; }
        public string? CodeSnippet { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? CorrectAnswer { get; set; }
        public List<string> CorrectOptions { get; set; } = new();
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Explanation { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ExplanationHi { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<MatchPair>? MatchPairs { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? AssertionText { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? AssertionTextHi { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ReasonText { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ReasonTextHi { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? NumericalAnswer { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? NumericalTolerance { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? NumericalUnit { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? PassageId { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? PassageText { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? PassageTextHi { get; set; }

        public QuestionStatus Status { get; set; }
        public int Version { get; set; }
        public bool IsExamExclusive { get; set; }
        public string? ExclusiveExamId { get; set; }
        public bool IsDeleted { get; set; }
        public DateTime CreatedAt { get; set; }
    }

    public class CsvImportErrorDto
    {
        public int RowNumber { get; set; }
        public string QuestionPreview { get; set; } = string.Empty;
        public string Error { get; set; } = string.Empty;
        public string? Field { get; set; }
        public string Severity { get; set; } = "Error"; // Error | Warning
    }

    public class BulkQuestionImportResult
    {
        public string Message { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public string? JobId { get; set; }
        public int TotalRows { get; set; }
        public int TotalDetected => TotalRows;
        public int ImportedCount { get; set; }
        public int ValidCount => ImportedCount;
        public int FailedCount { get; set; }
        public int DuplicateCount { get; set; }
        public int MissingTranslationCount { get; set; }
        public List<CsvImportErrorDto> Errors { get; set; } = new();
        public List<CsvImportErrorDto> Warnings { get; set; } = new();
        public string? ErrorReportCsv { get; set; }
        public List<QuestionDto> Questions { get; set; } = new();
    }

    public class AdminQuestionDeletePreviewRequest
    {
        public string? QuestionId { get; set; }
        public string? CategoryId { get; set; }
        public string? SubjectId { get; set; }
        public string? TopicId { get; set; }
        public string? SubtopicId { get; set; }
        public List<string>? QuestionIds { get; set; }
    }

    public class AdminQuestionDeleteExecuteRequest : AdminQuestionDeletePreviewRequest
    {
        public bool ConfirmDeletion { get; set; }
        public string? ConfirmationText { get; set; }
        public string? Reason { get; set; }
    }

    public class AdminQuestionDeleteResult
    {
        public string ScopeDescription { get; set; } = string.Empty;
        public string? CategoryName { get; set; }
        public string? SubjectName { get; set; }
        public string? TopicName { get; set; }
        public string? SubtopicName { get; set; }
        public int TotalAffected { get; set; }
        public int SoftArchivedCount { get; set; }
        public int PreservedHistoricalCount { get; set; }
        public List<string> SampleQuestionIds { get; set; } = new();
        public string Message { get; set; } = string.Empty;
    }

    public class ExamCsvSectionQuestions
    {
        public string SectionTitle { get; set; } = string.Empty;
        public List<Question> Questions { get; set; } = new();
    }

    public class RandomBankQuestionRule
    {
        public string? SectionTitle { get; set; }
        public string? Category { get; set; }
        public string? Subject { get; set; }
        public string? Topic { get; set; }
        public string? Difficulty { get; set; }
        public int? QuestionType { get; set; }
        public int Count { get; set; } = 5;
    }

    public class RandomSelectionSectionResult
    {
        public string SectionTitle { get; set; } = string.Empty;
        public int RequestedCount { get; set; }
        public List<Question> Questions { get; set; } = new();
    }

    public class RandomSelectionResult
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public List<RandomSelectionSectionResult> Sections { get; set; } = new();
    }

    #endregion
}