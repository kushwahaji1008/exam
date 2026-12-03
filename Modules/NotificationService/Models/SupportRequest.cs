using System.ComponentModel.DataAnnotations;
using MongoDB.Bson.Serialization.Attributes;

namespace NotificationService.Models;

public enum SupportRequestType
{
    NeedHelp = 0,
    RequestCourse = 1,
    RequestExamSeries = 2,
    TechnicalIssue = 3,
    BillingAndCoins = 4,
    Other = 5
}

public enum SupportRequestStatus
{
    Open = 0,
    InReview = 1,
    Resolved = 2,
    Closed = 3
}

public class SupportRequest
{
    [BsonId]
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string ReferenceCode { get; set; } = string.Empty;
    public string? UserId { get; set; }
    public string FullName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string? Phone { get; set; }
    public SupportRequestType RequestType { get; set; } = SupportRequestType.NeedHelp;
    public string? RequestedItemTitle { get; set; }
    public string Subject { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public SupportRequestStatus Status { get; set; } = SupportRequestStatus.Open;
    public string? AdminNote { get; set; }
    public string? HandledBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }
}

public class CreateSupportRequestDto
{
    [Required]
    [MaxLength(120)]
    public string FullName { get; set; } = string.Empty;

    [Required]
    [EmailAddress]
    [MaxLength(160)]
    public string Email { get; set; } = string.Empty;

    [MaxLength(40)]
    public string? Phone { get; set; }

    public SupportRequestType RequestType { get; set; } = SupportRequestType.NeedHelp;

    [MaxLength(200)]
    public string? RequestedItemTitle { get; set; }

    [Required]
    [MaxLength(180)]
    public string Subject { get; set; } = string.Empty;

    [Required]
    [MaxLength(4000)]
    public string Message { get; set; } = string.Empty;
}

public class UpdateSupportRequestStatusDto
{
    public SupportRequestStatus Status { get; set; } = SupportRequestStatus.InReview;

    [MaxLength(1500)]
    public string? AdminNote { get; set; }
}
