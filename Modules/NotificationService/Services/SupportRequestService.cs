using System.Security.Cryptography;
using System.Text.RegularExpressions;
using MongoDB.Bson;
using MongoDB.Driver;
using NotificationService.Models;

namespace NotificationService.Services;

public class SupportRequestService
{
    private readonly MongoDbService _mongoDb;
    private readonly NotificationManagementService _notificationService;
    private readonly ILogger<SupportRequestService> _logger;

    public SupportRequestService(
        MongoDbService mongoDb,
        NotificationManagementService notificationService,
        ILogger<SupportRequestService> logger)
    {
        _mongoDb = mongoDb;
        _notificationService = notificationService;
        _logger = logger;
    }

    private async Task<string> GenerateReferenceCodeAsync()
    {
        for (int i = 0; i < 10; i++)
        {
            var candidate = $"REQ-{RandomNumberGenerator.GetInt32(100_000, 1_000_000)}";
            if (!await _mongoDb.SupportRequests.Find(s => s.ReferenceCode == candidate).AnyAsync())
                return candidate;
        }
        return $"REQ-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";
    }

    private static string DescribeType(SupportRequestType type) => type switch
    {
        SupportRequestType.RequestCourse => "Course Request",
        SupportRequestType.RequestExamSeries => "Exam Series Request",
        SupportRequestType.TechnicalIssue => "Technical Issue",
        SupportRequestType.BillingAndCoins => "Billing & Wallet",
        SupportRequestType.Other => "General Inquiry",
        _ => "Need Help"
    };

    public async Task<SupportRequest> CreateAsync(CreateSupportRequestDto dto, string? userId)
    {
        var refCode = await GenerateReferenceCodeAsync();
        var item = new SupportRequest
        {
            ReferenceCode = refCode,
            UserId = string.IsNullOrWhiteSpace(userId) ? null : userId.Trim(),
            FullName = dto.FullName.Trim(),
            Email = dto.Email.Trim(),
            Phone = string.IsNullOrWhiteSpace(dto.Phone) ? null : dto.Phone.Trim(),
            RequestType = dto.RequestType,
            RequestedItemTitle = string.IsNullOrWhiteSpace(dto.RequestedItemTitle) ? null : dto.RequestedItemTitle.Trim(),
            Subject = dto.Subject.Trim(),
            Message = dto.Message.Trim(),
            Status = SupportRequestStatus.Open,
            CreatedAt = DateTime.UtcNow
        };

        await _mongoDb.SupportRequests.InsertOneAsync(item);

        // Best-effort in-app notification to SuperAdmin & Admin roles + requester confirmation
        try
        {
            var typeLabel = DescribeType(item.RequestType);
            var itemSnippet = string.IsNullOrWhiteSpace(item.RequestedItemTitle)
                ? item.Subject
                : $"{item.Subject} ({item.RequestedItemTitle})";

            await _notificationService.SendBulkNotificationAsync(new SendNotificationRequest
            {
                Role = "SuperAdmin",
                Title = $"New {typeLabel}: {item.ReferenceCode}",
                Message = $"{item.FullName} ({item.Email}): {itemSnippet}",
                Type = NotificationType.Info,
                Category = NotificationCategory.System,
                Priority = NotificationPriority.Normal,
                Channels = new List<NotificationChannel> { NotificationChannel.InApp },
                ActionUrl = "/contact"
            });

            await _notificationService.SendBulkNotificationAsync(new SendNotificationRequest
            {
                Role = "Admin",
                Title = $"New {typeLabel}: {item.ReferenceCode}",
                Message = $"{item.FullName} ({item.Email}): {itemSnippet}",
                Type = NotificationType.Info,
                Category = NotificationCategory.System,
                Priority = NotificationPriority.Normal,
                Channels = new List<NotificationChannel> { NotificationChannel.InApp },
                ActionUrl = "/contact"
            });

            if (!string.IsNullOrWhiteSpace(item.UserId))
            {
                await _notificationService.SendNotificationAsync(new SendNotificationRequest
                {
                    UserId = item.UserId,
                    Title = $"Request Received ({item.ReferenceCode})",
                    Message = $"We logged your {typeLabel}: \"{item.Subject}\". Our team will respond shortly.",
                    Type = NotificationType.Success,
                    Category = NotificationCategory.System,
                    Channels = new List<NotificationChannel> { NotificationChannel.InApp },
                    ActionUrl = "/contact"
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Non-blocking notification error while dispatching notifications for support request {Ref}", item.ReferenceCode);
        }

        return item;
    }

    public async Task<List<SupportRequest>> GetMyRequestsAsync(string userId)
    {
        return await _mongoDb.SupportRequests
            .Find(s => s.UserId == userId)
            .SortByDescending(s => s.CreatedAt)
            .Limit(100)
            .ToListAsync();
    }

    public async Task<(List<SupportRequest> Items, long Total)> GetAllAsync(
        SupportRequestType? type = null,
        SupportRequestStatus? status = null,
        string? search = null,
        int page = 1,
        int pageSize = 25)
    {
        var safePage = Math.Max(1, page);
        var safeSize = Math.Clamp(pageSize, 1, 100);
        var builder = Builders<SupportRequest>.Filter;
        var filter = builder.Empty;

        if (type.HasValue) filter &= builder.Eq(s => s.RequestType, type.Value);
        if (status.HasValue) filter &= builder.Eq(s => s.Status, status.Value);

        if (!string.IsNullOrWhiteSpace(search))
        {
            var regex = new BsonRegularExpression(Regex.Escape(search.Trim()), "i");
            filter &= builder.Or(
                builder.Regex(s => s.ReferenceCode, regex),
                builder.Regex(s => s.FullName, regex),
                builder.Regex(s => s.Email, regex),
                builder.Regex(s => s.Subject, regex),
                builder.Regex(s => s.RequestedItemTitle, regex)
            );
        }

        var total = await _mongoDb.SupportRequests.CountDocumentsAsync(filter);
        var items = await _mongoDb.SupportRequests.Find(filter)
            .SortByDescending(s => s.CreatedAt)
            .Skip((safePage - 1) * safeSize)
            .Limit(safeSize)
            .ToListAsync();

        return (items, total);
    }

    public async Task<SupportRequest?> UpdateStatusAsync(
        string idOrRef,
        SupportRequestStatus status,
        string? adminNote,
        string adminUserId)
    {
        var existing = await _mongoDb.SupportRequests
            .Find(s => s.Id == idOrRef || s.ReferenceCode == idOrRef)
            .FirstOrDefaultAsync();
        if (existing == null) return null;

        existing.Status = status;
        existing.AdminNote = string.IsNullOrWhiteSpace(adminNote) ? existing.AdminNote : adminNote.Trim();
        existing.HandledBy = adminUserId;
        existing.UpdatedAt = DateTime.UtcNow;

        await _mongoDb.SupportRequests.ReplaceOneAsync(s => s.Id == existing.Id, existing);

        if (!string.IsNullOrWhiteSpace(existing.UserId))
        {
            try
            {
                await _notificationService.SendNotificationAsync(new SendNotificationRequest
                {
                    UserId = existing.UserId,
                    Title = $"Request {existing.ReferenceCode} Updated ({status})",
                    Message = string.IsNullOrWhiteSpace(existing.AdminNote)
                        ? $"Your request \"{existing.Subject}\" is now marked as {status}."
                        : $"Status: {status}. Note: {existing.AdminNote}",
                    Type = status == SupportRequestStatus.Resolved ? NotificationType.Success : NotificationType.Info,
                    Category = NotificationCategory.System,
                    Channels = new List<NotificationChannel> { NotificationChannel.InApp },
                    ActionUrl = "/contact"
                });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Non-blocking notification error while notifying requester {Ref}", existing.ReferenceCode);
            }
        }

        return existing;
    }
}
