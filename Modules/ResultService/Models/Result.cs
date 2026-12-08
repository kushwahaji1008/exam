using ExamPlatform.BuildingBlocks.Common;
using ExamPlatform.BuildingBlocks.Security;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using System.ComponentModel.DataAnnotations;

namespace ResultService.Models
{
    // ==========================================
    // 1. DATABASE ENTITIES
    // ==========================================
    [BsonIgnoreExtraElements]
    public class ExamResult : IOwnedResource
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = Guid.NewGuid().ToString();

        [Required] public string AttemptId { get; set; } = string.Empty;
        [Required] public string ExamId { get; set; } = string.Empty;
        [Required] public string UserId { get; set; } = string.Empty;

        [BsonIgnore]
        string? IOwnedResource.OwnerId => UserId;

        public ResultStatus Status { get; set; } = ResultStatus.PendingCalculation;
        public bool IsAwaitingAnswerKey { get; set; } = false;

        public double TotalScore { get; set; }
        public double MaxScore { get; set; }
        public double PassingScore { get; set; }
        public bool IsPassed { get; set; }
        public double Percentage { get; set; }
        public long Version { get; set; } = 1;

        public List<QuestionGrade> Breakdown { get; set; } = new();
        public List<SectionGrade> SectionBreakdown { get; set; } = new();

        public DateTime? CalculatedAt { get; set; }
        public DateTime? FinalizedAt { get; set; }
        public DateTime? PublishedAt { get; set; }
    }

    [BsonIgnoreExtraElements]
    public class QuestionGrade
    {
        public string QuestionId { get; set; } = string.Empty;
        public string DisplayQuestionId { get; set; } = string.Empty;
        public string SectionId { get; set; } = string.Empty;
        public string SectionTitle { get; set; } = string.Empty;
        public int SectionOrderIndex { get; set; }
        public double MarksPerQuestion { get; set; }
        public double NegativeMarksPerQuestion { get; set; }
        public double Score { get; set; }
        public double MaxScore { get; set; }
        public bool IsCorrect { get; set; }
        public bool Attempted { get; set; }
        public bool NeedsManualGrading { get; set; } = false;
        public string? SubjectId { get; set; }
        public string? TopicId { get; set; }
        public string? ChapterId { get; set; }
        public int TimeSpentSeconds { get; set; } = 0;
        public string? EvaluatorId { get; set; }
        public string? OverrideReason { get; set; }
    }

    [BsonIgnoreExtraElements]
    public class SectionGrade
    {
        public string SectionId { get; set; } = string.Empty;
        public string SectionTitle { get; set; } = string.Empty;
        public int OrderIndex { get; set; }
        public double MarksPerQuestion { get; set; }
        public double NegativeMarksPerQuestion { get; set; }
        public int TotalQuestions { get; set; }
        public int AttemptedQuestions { get; set; }
        public int CorrectCount { get; set; }
        public int WrongCount { get; set; }
        public int UnattemptedCount { get; set; }
        public double PositiveScore { get; set; }
        public double NegativeDeduction { get; set; }
        public double TotalScore { get; set; }
        public double MaxScore { get; set; }
        public double Percentage { get; set; }
    }

    [BsonIgnoreExtraElements]
    public class Certificate : IOwnedResource
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = Guid.NewGuid().ToString();
        
        [Required] public string ResultId { get; set; } = string.Empty;
        [Required] public string UserId { get; set; } = string.Empty;
        [Required] public string ExamId { get; set; } = string.Empty;

        [BsonIgnore]
        string? IOwnedResource.OwnerId => UserId;

        public DateTime IssuedAt { get; set; } = DateTime.UtcNow;
        public string CertificateUrl { get; set; } = string.Empty;
        public string VerificationCode { get; set; } = Guid.NewGuid().ToString("N").Substring(0, 10).ToUpper();
    }

    [BsonIgnoreExtraElements]
    public class ExamResponseSheetSnapshot
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string ResultId { get; set; } = string.Empty;
        public string AttemptId { get; set; } = string.Empty;
        public string ExamId { get; set; } = string.Empty;
        public string ExamName { get; set; } = string.Empty;
        public string SubjectName { get; set; } = "General";
        public DateTime ExamDateUtc { get; set; } = DateTime.UtcNow;
        public DateTime? DeclaredAtUtc { get; set; }
        public string UserId { get; set; } = string.Empty;
        public string StudentName { get; set; } = string.Empty;
        public string RollNumber { get; set; } = string.Empty;
        public string DefaultLanguage { get; set; } = "en";
        public int TotalQuestions { get; set; }
        public int AttemptedQuestions { get; set; }
        public int UnattemptedQuestions { get; set; }
        public int CorrectAnswers { get; set; }
        public int IncorrectAnswers { get; set; }
        public double TotalScore { get; set; }
        public double MaxScore { get; set; }
        public double PassingScore { get; set; }
        public double Percentage { get; set; }
        public bool IsPassed { get; set; }
        public DateTime CapturedAtUtc { get; set; } = DateTime.UtcNow;
        public List<ResponseSheetQuestionSnapshot> Items { get; set; } = new();
    }

    [BsonIgnoreExtraElements]
    public class ResponseSheetQuestionSnapshot
    {
        public int QuestionNumber { get; set; }
        public string QuestionId { get; set; } = string.Empty;
        public string DisplayQuestionId { get; set; } = string.Empty;
        public string SectionTitle { get; set; } = "General";
        public string QuestionType { get; set; } = "MCQ";
        public string SelectedLanguage { get; set; } = "en";
        public List<string> AvailableLanguages { get; set; } = new() { "en" };
        public string QuestionText { get; set; } = string.Empty;
        public string? QuestionTextHi { get; set; }
        public string? Instructions { get; set; }
        public string? InstructionsHi { get; set; }
        public string? PassageText { get; set; }
        public string? PassageTextHi { get; set; }
        public string? AssertionText { get; set; }
        public string? AssertionTextHi { get; set; }
        public string? ReasonText { get; set; }
        public string? ReasonTextHi { get; set; }
        public string? Explanation { get; set; }
        public string? ExplanationHi { get; set; }
        public List<ResponseSheetOptionSnapshot> Options { get; set; } = new();
        public string SubmittedAnswerText { get; set; } = "Unattempted";
        public string CorrectAnswerText { get; set; } = string.Empty;
        public double MarksAwarded { get; set; }
        public double MaxScore { get; set; }
        public bool IsCorrect { get; set; }
        public bool Attempted { get; set; }
        public bool NeedsManualGrading { get; set; }
    }

    public class ResponseSheetOptionSnapshot
    {
        public string Id { get; set; } = string.Empty;
        public string OptionLabel { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
        public string? TextHi { get; set; }
        public bool IsSelected { get; set; }
        public bool IsCorrect { get; set; }
    }

    // ==========================================
    // 2. ENUMS
    // ==========================================
    public enum ResultStatus
    {
        PendingCalculation,
        AwaitingManualGrading,
        Calculated,
        Finalized,
        Published
    }

    // ==========================================
    // 3. REQUEST DTOs
    // ==========================================
    public class GradeQuestionRequest
    {
        [Required] public double Score { get; set; }
        public string? Comments { get; set; }
    }

    public class OverrideGradeRequest
    {
        [Required] public double NewScore { get; set; }
        [Required] public string Reason { get; set; } = string.Empty;
    }

    public class BulkPublishRequest
    {
        [Required] public List<string> ResultIds { get; set; } = new();
    }

    public class GenerateCertificateRequest
    {
        [Required] public string ResultId { get; set; } = string.Empty;
    }

    public class ExportFilterRequest
    {
        public string? ExamId { get; set; }
        public DateTime? StartDate { get; set; }
        public DateTime? EndDate { get; set; }
    }
}