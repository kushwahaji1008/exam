using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using System.ComponentModel.DataAnnotations;
using AnalyticsService.Services;

namespace AnalyticsService.Models
{
    // ==========================================
    // 1. DATABASE ENTITIES (Reports & Projections)
    // ==========================================
    [BsonIgnoreExtraElements]
    public class AnalyticsReport
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = Guid.NewGuid().ToString();

        [Required] public string Name { get; set; } = string.Empty;
        public string Type { get; set; } = string.Empty;

        public ReportStatus Status { get; set; } = ReportStatus.Pending;

        public string RequestedBy { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime? GeneratedAt { get; set; }

        public string? DownloadUrl { get; set; }
        public string? ErrorMessage { get; set; }

        public Dictionary<string, string> Filters { get; set; } = new();
    }

    [BsonIgnoreExtraElements]
    public class ExamAnalyticsProjection
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = string.Empty; // examId
        public string ExamId { get; set; } = string.Empty;
        public ExamAnalyticsSnapshot Snapshot { get; set; } = default!;
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }

    [BsonIgnoreExtraElements]
    public class StudentAnalyticsProjection
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = string.Empty; // userId
        public string UserId { get; set; } = string.Empty;
        public StudentAnalyticsSnapshot Snapshot { get; set; } = default!;
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }

    [BsonIgnoreExtraElements]
    public class PlatformAnalyticsProjection
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = "global";
        public AdminDashboardSnapshot? AdminDashboard { get; set; }
        public PlatformOverviewSnapshot? Overview { get; set; }
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }

    public enum ReportStatus
    {
        Pending,
        Processing,
        Completed,
        Failed
    }

    // ==========================================
    // 2. REQUEST DTOs
    // ==========================================
    public class CreateReportRequest
    {
        [Required] public string Name { get; set; } = string.Empty;
        [Required] public string Type { get; set; } = string.Empty;
        public Dictionary<string, string> Filters { get; set; } = new();
    }
}
