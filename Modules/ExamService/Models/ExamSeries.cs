using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using System.ComponentModel.DataAnnotations;
using ExamPlatform.BuildingBlocks.Security;

namespace ExamService.Models
{
    [BsonIgnoreExtraElements]
    public class ExamSeries : IOwnedResource
    {
        [BsonIgnore]
        string? IOwnedResource.OwnerId => CreatedBy;
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = Guid.NewGuid().ToString();

        [Required]
        public string SeriesId { get; set; } = string.Empty; // Backend generated e.g. EXS-123456

        [Required]
        public string Title { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string ThumbnailUrl { get; set; } = string.Empty;

        [Range(0, 1000000)]
        public decimal Price { get; set; } = 0.0m;

        [Range(0, 1000000)]
        public decimal DiscountPrice { get; set; } = 0.0m;

        public bool IsPublished { get; set; } = false;
        public bool IsArchived { get; set; } = false;

        public int? MaxEnrollments { get; set; }
        public DateTime? AccessStartUtc { get; set; }
        public DateTime? AccessEndUtc { get; set; }
        public bool RequireEnrollment { get; set; } = true;

        public List<string> ExamIds { get; set; } = new(); // Linked Exams (Tests)
        public List<ExamSeriesSection> Sections { get; set; } = new();
        public List<ExamSeriesMaterial> Materials { get; set; } = new();
        public List<string> AssignedTeacherIds { get; set; } = new();
        public List<string> AssignedQuestionCategoryIds { get; set; } = new();
        public List<string> AssignedQuestionSubjectIds { get; set; } = new();

        [Required]
        public string CreatedBy { get; set; } = string.Empty;

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime? UpdatedAt { get; set; }
    }

    // --- DTOs ---
    public class SeriesTeacherPermissionInput
    {
        [Required] public string TeacherUserId { get; set; } = string.Empty;
        public bool CanManageExams { get; set; } = true;
        public bool CanManageMaterials { get; set; } = true;
        public bool CanEditSettings { get; set; } = false;
    }

    public class AssignSeriesTeacherRequest : SeriesTeacherPermissionInput
    {
        public string? Note { get; set; }
    }

    public class UpdateSeriesTeacherPermissionsRequest
    {
        public bool CanManageExams { get; set; } = true;
        public bool CanManageMaterials { get; set; } = true;
        public bool CanEditSettings { get; set; } = false;
        public string? Note { get; set; }
    }

    public sealed record EligibleTeacherSummaryDto(
        string UserId,
        string Name,
        string Email,
        string? Username,
        string? CreatedByUserId,
        bool IsConnectedWithAdmin,
        bool IsCreatedByAdmin);

    public sealed record SeriesTeacherAssignmentDto(
        string SeriesId,
        string TeacherUserId,
        string TeacherName,
        string TeacherEmail,
        string AssignedByUserId,
        bool CanManageExams,
        bool CanManageMaterials,
        bool CanEditSettings,
        bool IsActive,
        DateTime AssignedAtUtc);

    public sealed record SeriesTeacherHistoryDto(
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

    public class CreateExamSeriesRequest
    {
        [Required] public string Title { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string ThumbnailUrl { get; set; } = string.Empty;
        [Range(0, 1000000)] public decimal Price { get; set; }
        [Range(0, 1000000)] public decimal DiscountPrice { get; set; }
        public bool? IsPublished { get; set; }
        public List<string>? ExamIds { get; set; }
        public List<string>? AssignedTeacherIds { get; set; }
        public List<SeriesTeacherPermissionInput>? TeacherAssignments { get; set; }
        public List<string>? AssignedQuestionCategoryIds { get; set; }
        public List<string>? AssignedQuestionSubjectIds { get; set; }
    }

    public class UpdateExamSeriesRequest
    {
        [Required] public string Title { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string ThumbnailUrl { get; set; } = string.Empty;
        [Range(0, 1000000)] public decimal Price { get; set; }
        [Range(0, 1000000)] public decimal DiscountPrice { get; set; }
        public bool IsPublished { get; set; }
        public List<string>? ExamIds { get; set; }
        public List<string>? AssignedTeacherIds { get; set; }
        public List<SeriesTeacherPermissionInput>? TeacherAssignments { get; set; }
        public List<string>? AssignedQuestionCategoryIds { get; set; }
        public List<string>? AssignedQuestionSubjectIds { get; set; }
    }

    public class UpdateSeriesQuestionScopeRequest
    {
        public List<string>? CategoryIds { get; set; }
        public List<string>? SubjectIds { get; set; }
    }

    public class AddExamToSeriesRequest
    {
        [Required] public string ExamId { get; set; } = string.Empty;
    }

    public class ExamSeriesSection
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = Guid.NewGuid().ToString();

        [Required] public string Title { get; set; } = string.Empty;
        public string? ParentSectionId { get; set; }
        public int OrderIndex { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }

    public class CreateSeriesSectionRequest
    {
        [Required] public string Title { get; set; } = string.Empty;
        public string? ParentSectionId { get; set; }
        public int? OrderIndex { get; set; }
    }

    public class UpdateSeriesSectionRequest
    {
        public string? Title { get; set; }
        public string? ParentSectionId { get; set; }
        public int? OrderIndex { get; set; }
    }

    public class AssignSeriesExamSectionRequest
    {
        public string? SectionId { get; set; }
    }
}