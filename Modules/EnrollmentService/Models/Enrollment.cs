using System.Security.Cryptography;
using ExamPlatform.BuildingBlocks.Security;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace EnrollmentService.Models
{
    public enum EnrollmentStatus
    {
        PendingPayment = 1,
        Active = 2,
        Expired = 3,
        Revoked = 4
    }

    [BsonIgnoreExtraElements]
    public class Enrollment : IOwnedResource
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = Guid.NewGuid().ToString();

        public string EnrollmentId { get; set; } = $"ENR-{RandomNumberGenerator.GetInt32(10_000_000, 100_000_000)}";
        public string UserId { get; set; } = string.Empty; // 9-digit ID
        public string CourseId { get; set; } = string.Empty;

        [BsonIgnore]
        string? IOwnedResource.OwnerId => UserId;

        public decimal CoinsPaid { get; set; }
        public string WalletTransactionId { get; set; } = string.Empty;

        public EnrollmentStatus Status { get; set; } = EnrollmentStatus.PendingPayment;
        public int PurchaseCount { get; set; } = 1;

        public DateTime EnrolledAt { get; set; } = DateTime.UtcNow;
        public DateTime? UpdatedAt { get; set; }
        public DateTime? ValidUntil { get; set; }
    }

    [BsonIgnoreExtraElements]
    public class ExamEnrollment : IOwnedResource
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = Guid.NewGuid().ToString();

        public string EnrollmentId { get; set; } = $"EXR-{RandomNumberGenerator.GetInt32(10_000_000, 100_000_000)}";
        public string UserId { get; set; } = string.Empty;
        public string ExamId { get; set; } = string.Empty;

        [BsonIgnore]
        string? IOwnedResource.OwnerId => UserId;

        public decimal CoinsPaid { get; set; }
        public string WalletTransactionId { get; set; } = string.Empty;

        public EnrollmentStatus Status { get; set; } = EnrollmentStatus.Active;
        public int PurchaseCount { get; set; } = 1;
        public DateTime EnrolledAt { get; set; } = DateTime.UtcNow;
        public DateTime? UpdatedAt { get; set; }
    }

    [BsonIgnoreExtraElements]
    public class ExamSeriesEnrollment : IOwnedResource
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = Guid.NewGuid().ToString();

        public string EnrollmentId { get; set; } = $"ESR-{RandomNumberGenerator.GetInt32(10_000_000, 100_000_000)}";
        public string UserId { get; set; } = string.Empty;
        public string SeriesId { get; set; } = string.Empty;

        [BsonIgnore]
        string? IOwnedResource.OwnerId => UserId;

        public decimal CoinsPaid { get; set; }
        public string WalletTransactionId { get; set; } = string.Empty;

        public EnrollmentStatus Status { get; set; } = EnrollmentStatus.Active;
        public int PurchaseCount { get; set; } = 1;
        public DateTime EnrolledAt { get; set; } = DateTime.UtcNow;
        public DateTime? UpdatedAt { get; set; }
    }
}
