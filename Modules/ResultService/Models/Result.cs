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