using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using MongoDB.Bson.Serialization.Attributes;

namespace NotificationService.Models;

public enum SupportRequestType
{
    NeedHelp = 0,
    RequestCourse = 1,
    RequestExamSeries = 2,
    TechnicalIssue = 3,
    BillingAndCoins = 4,
    Other = 5,
    Complaint = 6,
    Doubt = 7
}

[JsonConverter(typeof(SupportRequestStatusJsonConverter))]
public enum SupportRequestStatus
{
    Pending = 0,
    InProgress = 1,
    Resolved = 2,
    Rejected = 3
}

public sealed class SupportRequestStatusJsonConverter : JsonConverter<SupportRequestStatus>
{
    public override SupportRequestStatus Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var num))
        {
            return num switch
            {
                0 => SupportRequestStatus.Pending,
                1 => SupportRequestStatus.InProgress,
                2 => SupportRequestStatus.Resolved,
                3 or 4 => SupportRequestStatus.Rejected,
                _ => SupportRequestStatus.Pending
            };
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            var raw = (reader.GetString() ?? string.Empty).Trim().Replace(" ", string.Empty, StringComparison.Ordinal);
            if (int.TryParse(raw, out var parsedNum))
            {
                return parsedNum switch
                {
                    0 => SupportRequestStatus.Pending,
                    1 => SupportRequestStatus.InProgress,
                    2 => SupportRequestStatus.Resolved,
                    3 or 4 => SupportRequestStatus.Rejected,
                    _ => SupportRequestStatus.Pending
                };
            }

            return raw.ToLowerInvariant() switch
            {
                "pending" or "open" => SupportRequestStatus.Pending,
                "inprogress" or "inreview" or "in_progress" or "in_review" => SupportRequestStatus.InProgress,
                "resolved" => SupportRequestStatus.Resolved,
                "rejected" or "closed" => SupportRequestStatus.Rejected,
                _ => SupportRequestStatus.Pending
            };
        }

        return SupportRequestStatus.Pending;
    }

    public override void Write(Utf8JsonWriter writer, SupportRequestStatus value, JsonSerializerOptions options)
    {
        writer.WriteNumberValue((int)value);
    }
}

[BsonIgnoreExtraElements]
public class SupportRequestReply
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string? SenderUserId { get; set; }
    public string SenderName { get; set; } = string.Empty;
    public string SenderRole { get; set; } = "Student";
    public string Message { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

[BsonIgnoreExtraElements]
public class SupportRequest
{
    [BsonId]
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string ReferenceCode { get; set; } = string.Empty;
    public string? UserId { get; set; }
    public string RequesterRole { get; set; } = "Guest";
    public string FullName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string? Phone { get; set; }
    public SupportRequestType RequestType { get; set; } = SupportRequestType.NeedHelp;
    public string? RequestedItemTitle { get; set; }
    public string? CourseId { get; set; }
    public string? ExamSeriesId { get; set; }
    public string? ExamId { get; set; }
    public string? AssignedTeacherId { get; set; }
    public string Subject { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public SupportRequestStatus Status { get; set; } = SupportRequestStatus.Pending;
    public string? AdminNote { get; set; }
    public string? HandledBy { get; set; }
    public List<SupportRequestReply> Replies { get; set; } = new();
    public DateTime? LastRepliedAt { get; set; }
    public string? LastReplyBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }
}

public class CreateSupportRequestDto
{
    [MaxLength(120)]
    public string? FullName { get; set; }

    [MaxLength(160)]
    public string? Email { get; set; }

    [MaxLength(40)]
    public string? Phone { get; set; }

    public SupportRequestType RequestType { get; set; } = SupportRequestType.NeedHelp;

    [MaxLength(200)]
    public string? RequestedItemTitle { get; set; }

    [MaxLength(120)]
    public string? CourseId { get; set; }

    [MaxLength(120)]
    public string? ExamSeriesId { get; set; }

    [MaxLength(120)]
    public string? ExamId { get; set; }

    [MaxLength(120)]
    public string? AssignedTeacherId { get; set; }

    [Required]
    [MaxLength(180)]
    public string Subject { get; set; } = string.Empty;

    [Required]
    [MaxLength(4000)]
    public string Message { get; set; } = string.Empty;
}

public class AddSupportReplyDto
{
    [Required]
    [MaxLength(4000)]
    public string Message { get; set; } = string.Empty;

    public SupportRequestStatus? Status { get; set; }
}

public class UpdateSupportRequestStatusDto
{
    public SupportRequestStatus Status { get; set; } = SupportRequestStatus.InProgress;

    [MaxLength(1500)]
    public string? AdminNote { get; set; }

    public bool AppendReply { get; set; } = true;
}
