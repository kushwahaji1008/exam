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
    private readonly ISupportRequestScopePort? _scopePort;

    public SupportRequestService(
        MongoDbService mongoDb,
        NotificationManagementService notificationService,
        ILogger<SupportRequestService> logger,
        ISupportRequestScopePort? scopePort = null)
    {
        _mongoDb = mongoDb;
        _notificationService = notificationService;
        _logger = logger;
        _scopePort = scopePort;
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
        SupportRequestType.Complaint => "Complaint",
        SupportRequestType.Doubt => "Academic Doubt",
        SupportRequestType.Other => "General Inquiry",
        _ => "Need Help"
    };

    private static string DescribeStatus(SupportRequestStatus status) => status switch
    {
        SupportRequestStatus.Pending => "Pending",
        SupportRequestStatus.InProgress => "In Progress",
        SupportRequestStatus.Resolved => "Resolved",
        SupportRequestStatus.Rejected => "Rejected",
        _ => "Pending"
    };

    private async Task DispatchSafeAsync(SendNotificationRequest req, string refCode)
    {
        try
        {
            await _notificationService.SendNotificationAsync(req);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Non-blocking notification error for ticket {Ref}", refCode);
        }
    }

    private static FilterDefinition<SupportRequest> BuildStaffScopeFilter(
        string callerUserId,
        string callerRole,
        SupportScopeResolution scope)
    {
        var builder = Builders<SupportRequest>.Filter;
        if (scope.IsUnrestricted || string.Equals(callerRole, "SuperAdmin", StringComparison.OrdinalIgnoreCase))
            return builder.Empty;

        var ors = new List<FilterDefinition<SupportRequest>>
        {
            builder.Eq(s => s.AssignedTeacherId, callerUserId)
        };

        if (scope.VisibleStudentIds.Count > 0)
            ors.Add(builder.In(s => s.UserId, scope.VisibleStudentIds));
        if (scope.OwnedCourseIds.Count > 0)
            ors.Add(builder.In(s => s.CourseId, scope.OwnedCourseIds));
        if (scope.OwnedSeriesIds.Count > 0)
            ors.Add(builder.In(s => s.ExamSeriesId, scope.OwnedSeriesIds));
        if (scope.OwnedExamIds.Count > 0)
            ors.Add(builder.In(s => s.ExamId, scope.OwnedExamIds));

        if (string.Equals(callerRole, "Admin", StringComparison.OrdinalIgnoreCase))
        {
            ors.Add(builder.Eq(s => s.UserId, callerUserId));
            if (scope.VisibleTeacherIds.Count > 0)
            {
                ors.Add(builder.In(s => s.UserId, scope.VisibleTeacherIds));
                ors.Add(builder.In(s => s.AssignedTeacherId, scope.VisibleTeacherIds));
            }
            // Admins also review untargeted platform/catalog inquiries that are not directed to a specific course, series, exam, or teacher
            ors.Add(builder.And(
                builder.Or(builder.Eq(s => s.AssignedTeacherId, null), builder.Eq(s => s.AssignedTeacherId, string.Empty)),
                builder.Or(builder.Eq(s => s.CourseId, null), builder.Eq(s => s.CourseId, string.Empty)),
                builder.Or(builder.Eq(s => s.ExamSeriesId, null), builder.Eq(s => s.ExamSeriesId, string.Empty)),
                builder.Or(builder.Eq(s => s.ExamId, null), builder.Eq(s => s.ExamId, string.Empty))));
        }

        return builder.Or(ors);
    }

    public async Task<bool> CanCallerAccessTicketAsync(
        SupportRequest ticket,
        string callerUserId,
        string? callerRole,
        bool requireReplyPermission = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(callerUserId))
            return false;

        if (string.Equals(callerRole, "SuperAdmin", StringComparison.OrdinalIgnoreCase))
            return true;

        if (!requireReplyPermission &&
            !string.IsNullOrWhiteSpace(ticket.UserId) &&
            string.Equals(ticket.UserId, callerUserId, StringComparison.Ordinal))
        {
            return true;
        }

        // Ticket creator can also reply on their own ticket
        if (!string.IsNullOrWhiteSpace(ticket.UserId) &&
            string.Equals(ticket.UserId, callerUserId, StringComparison.Ordinal))
        {
            return true;
        }

        if (callerRole is not ("Teacher" or "Admin"))
            return false;

        if (_scopePort == null)
            return string.Equals(callerRole, "Admin", StringComparison.OrdinalIgnoreCase);

        var scope = await _scopePort.GetStaffScopeAsync(callerUserId, callerRole, cancellationToken);
        if (!scope.CanReply && requireReplyPermission)
            return false;

        if (string.Equals(callerRole, "Teacher", StringComparison.OrdinalIgnoreCase))
        {
            bool inScope =
                string.Equals(ticket.AssignedTeacherId, callerUserId, StringComparison.Ordinal) ||
                (!string.IsNullOrWhiteSpace(ticket.UserId) && scope.VisibleStudentIds.Contains(ticket.UserId)) ||
                (!string.IsNullOrWhiteSpace(ticket.CourseId) && scope.OwnedCourseIds.Contains(ticket.CourseId)) ||
                (!string.IsNullOrWhiteSpace(ticket.ExamSeriesId) && scope.OwnedSeriesIds.Contains(ticket.ExamSeriesId)) ||
                (!string.IsNullOrWhiteSpace(ticket.ExamId) && scope.OwnedExamIds.Contains(ticket.ExamId));

            if (!inScope) return false;
            if (requireReplyPermission)
                return await _scopePort.CanTeacherReplyAsync(callerUserId, ticket.CourseId, ticket.ExamSeriesId, cancellationToken);
            return true;
        }

        // Admin
        bool adminInScope =
            string.Equals(ticket.UserId, callerUserId, StringComparison.Ordinal) ||
            (!string.IsNullOrWhiteSpace(ticket.UserId) &&
             (scope.VisibleStudentIds.Contains(ticket.UserId) || scope.VisibleTeacherIds.Contains(ticket.UserId))) ||
            (!string.IsNullOrWhiteSpace(ticket.AssignedTeacherId) && scope.VisibleTeacherIds.Contains(ticket.AssignedTeacherId)) ||
            (!string.IsNullOrWhiteSpace(ticket.CourseId) && scope.OwnedCourseIds.Contains(ticket.CourseId)) ||
            (!string.IsNullOrWhiteSpace(ticket.ExamSeriesId) && scope.OwnedSeriesIds.Contains(ticket.ExamSeriesId)) ||
            (!string.IsNullOrWhiteSpace(ticket.ExamId) && scope.OwnedExamIds.Contains(ticket.ExamId)) ||
            (string.IsNullOrWhiteSpace(ticket.AssignedTeacherId) &&
             string.IsNullOrWhiteSpace(ticket.CourseId) &&
             string.IsNullOrWhiteSpace(ticket.ExamSeriesId) &&
             string.IsNullOrWhiteSpace(ticket.ExamId));

        return adminInScope;
    }

    public async Task<SupportRequest> CreateAsync(CreateSupportRequestDto dto, string? userId, string? callerRole = null)
    {
        var refCode = await GenerateReferenceCodeAsync();
        string? normalizedUserId = string.IsNullOrWhiteSpace(userId) ? null : userId.Trim();

        SupportUserProfileInfo? profile = null;
        if (!string.IsNullOrWhiteSpace(normalizedUserId) && _scopePort != null)
        {
            profile = await _scopePort.ResolveUserProfileAsync(normalizedUserId);
        }

        var fullName = !string.IsNullOrWhiteSpace(dto.FullName)
            ? dto.FullName.Trim()
            : (!string.IsNullOrWhiteSpace(profile?.FullName) ? profile.FullName : "Platform User");
        var email = !string.IsNullOrWhiteSpace(dto.Email)
            ? dto.Email.Trim()
            : (profile?.Email ?? string.Empty);
        var resolvedRole = !string.IsNullOrWhiteSpace(profile?.Role)
            ? profile.Role
            : (!string.IsNullOrWhiteSpace(callerRole) ? callerRole : (normalizedUserId == null ? "Guest" : "Student"));

        var item = new SupportRequest
        {
            ReferenceCode = refCode,
            UserId = normalizedUserId,
            RequesterRole = resolvedRole,
            FullName = fullName,
            Email = email,
            Phone = string.IsNullOrWhiteSpace(dto.Phone) ? null : dto.Phone.Trim(),
            RequestType = dto.RequestType,
            RequestedItemTitle = string.IsNullOrWhiteSpace(dto.RequestedItemTitle) ? null : dto.RequestedItemTitle.Trim(),
            CourseId = string.IsNullOrWhiteSpace(dto.CourseId) ? null : dto.CourseId.Trim(),
            ExamSeriesId = string.IsNullOrWhiteSpace(dto.ExamSeriesId) ? null : dto.ExamSeriesId.Trim(),
            ExamId = string.IsNullOrWhiteSpace(dto.ExamId) ? null : dto.ExamId.Trim(),
            AssignedTeacherId = string.IsNullOrWhiteSpace(dto.AssignedTeacherId) ? null : dto.AssignedTeacherId.Trim(),
            Subject = dto.Subject.Trim(),
            Message = dto.Message.Trim(),
            Status = SupportRequestStatus.Pending,
            CreatedAt = DateTime.UtcNow
        };

        await _mongoDb.SupportRequests.InsertOneAsync(item);

        // Dispatch notifications to assigned teachers, scoped admins, SuperAdmins, and requester
        try
        {
            var typeLabel = DescribeType(item.RequestType);
            var itemSnippet = string.IsNullOrWhiteSpace(item.RequestedItemTitle)
                ? item.Subject
                : $"{item.Subject} ({item.RequestedItemTitle})";
            var ticketUrl = $"/contact?ticketId={item.Id}";

            await _notificationService.SendBulkNotificationAsync(new SendNotificationRequest
            {
                Role = "SuperAdmin",
                Title = $"New {typeLabel}: {item.ReferenceCode}",
                Message = $"{item.FullName} ({item.Email}): {itemSnippet}",
                Type = NotificationType.Info,
                Category = NotificationCategory.System,
                Priority = NotificationPriority.Normal,
                Channels = new List<NotificationChannel> { NotificationChannel.InApp },
                ActionUrl = ticketUrl
            });

            if (_scopePort != null)
            {
                var (teacherIds, adminIds) = await _scopePort.ResolveTicketRecipientsAsync(
                    item.UserId,
                    item.CourseId,
                    item.ExamSeriesId,
                    item.ExamId,
                    item.AssignedTeacherId);

                if (teacherIds.Count > 0)
                {
                    await _notificationService.SendBulkNotificationAsync(new SendNotificationRequest
                    {
                        UserIds = teacherIds,
                        Title = $"New Student {typeLabel}: {item.ReferenceCode}",
                        Message = $"{item.FullName}: {itemSnippet}",
                        Type = NotificationType.Info,
                        Category = NotificationCategory.System,
                        Priority = NotificationPriority.High,
                        Channels = new List<NotificationChannel> { NotificationChannel.InApp },
                        ActionUrl = ticketUrl
                    });
                }

                if (adminIds.Count > 0)
                {
                    await _notificationService.SendBulkNotificationAsync(new SendNotificationRequest
                    {
                        UserIds = adminIds,
                        Title = $"New {typeLabel}: {item.ReferenceCode}",
                        Message = $"{item.FullName} ({item.Email}): {itemSnippet}",
                        Type = NotificationType.Info,
                        Category = NotificationCategory.System,
                        Priority = NotificationPriority.Normal,
                        Channels = new List<NotificationChannel> { NotificationChannel.InApp },
                        ActionUrl = ticketUrl
                    });
                }
                else
                {
                    await _notificationService.SendBulkNotificationAsync(new SendNotificationRequest
                    {
                        Role = "Admin",
                        Title = $"New {typeLabel}: {item.ReferenceCode}",
                        Message = $"{item.FullName} ({item.Email}): {itemSnippet}",
                        Type = NotificationType.Info,
                        Category = NotificationCategory.System,
                        Priority = NotificationPriority.Normal,
                        Channels = new List<NotificationChannel> { NotificationChannel.InApp },
                        ActionUrl = ticketUrl
                    });
                }
            }
            else
            {
                await _notificationService.SendBulkNotificationAsync(new SendNotificationRequest
                {
                    Role = "Admin",
                    Title = $"New {typeLabel}: {item.ReferenceCode}",
                    Message = $"{item.FullName} ({item.Email}): {itemSnippet}",
                    Type = NotificationType.Info,
                    Category = NotificationCategory.System,
                    Priority = NotificationPriority.Normal,
                    Channels = new List<NotificationChannel> { NotificationChannel.InApp },
                    ActionUrl = ticketUrl
                });
            }

            if (!string.IsNullOrWhiteSpace(item.UserId))
            {
                await DispatchSafeAsync(new SendNotificationRequest
                {
                    UserId = item.UserId,
                    Title = $"Request Received ({item.ReferenceCode})",
                    Message = $"We logged your {typeLabel}: \"{item.Subject}\". Status: Pending.",
                    Type = NotificationType.Success,
                    Category = NotificationCategory.System,
                    Channels = new List<NotificationChannel> { NotificationChannel.InApp, NotificationChannel.Email },
                    ActionUrl = ticketUrl
                }, item.ReferenceCode);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Non-blocking notification error while dispatching notifications for support request {Ref}", item.ReferenceCode);
        }

        return item;
    }

    public async Task<SupportRequest?> GetByIdOrRefAsync(string idOrRef)
    {
        return await _mongoDb.SupportRequests
            .Find(s => s.Id == idOrRef || s.ReferenceCode == idOrRef)
            .FirstOrDefaultAsync();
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
        string? callerUserId,
        string? callerRole,
        SupportRequestType? type = null,
        SupportRequestStatus? status = null,
        string? search = null,
        string? courseId = null,
        string? studentId = null,
        int page = 1,
        int pageSize = 25)
    {
        var safePage = Math.Max(1, page);
        var safeSize = Math.Clamp(pageSize, 1, 100);
        var builder = Builders<SupportRequest>.Filter;
        var filter = builder.Empty;

        if (!string.Equals(callerRole, "SuperAdmin", StringComparison.OrdinalIgnoreCase) && _scopePort != null && !string.IsNullOrWhiteSpace(callerUserId))
        {
            var scope = await _scopePort.GetStaffScopeAsync(callerUserId, callerRole ?? "Teacher");
            filter &= BuildStaffScopeFilter(callerUserId, callerRole ?? "Teacher", scope);
        }

        if (type.HasValue) filter &= builder.Eq(s => s.RequestType, type.Value);
        if (status.HasValue) filter &= builder.Eq(s => s.Status, status.Value);
        if (!string.IsNullOrWhiteSpace(courseId)) filter &= builder.Eq(s => s.CourseId, courseId.Trim());
        if (!string.IsNullOrWhiteSpace(studentId)) filter &= builder.Eq(s => s.UserId, studentId.Trim());

        if (!string.IsNullOrWhiteSpace(search))
        {
            var regex = new BsonRegularExpression(Regex.Escape(search.Trim()), "i");
            filter &= builder.Or(
                builder.Regex(s => s.ReferenceCode, regex),
                builder.Regex(s => s.FullName, regex),
                builder.Regex(s => s.Email, regex),
                builder.Regex(s => s.Subject, regex),
                builder.Regex(s => s.Message, regex),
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

    public async Task<SupportRequest?> AddReplyAsync(
        SupportRequest existing,
        AddSupportReplyDto dto,
        string senderUserId,
        string senderRole)
    {
        SupportUserProfileInfo? profile = _scopePort != null
            ? await _scopePort.ResolveUserProfileAsync(senderUserId)
            : null;
        var senderName = !string.IsNullOrWhiteSpace(profile?.FullName)
            ? profile.FullName
            : (string.Equals(existing.UserId, senderUserId, StringComparison.Ordinal) ? existing.FullName : senderRole);

        var now = DateTime.UtcNow;
        var reply = new SupportRequestReply
        {
            Id = Guid.NewGuid().ToString("N"),
            SenderUserId = senderUserId,
            SenderName = senderName,
            SenderRole = !string.IsNullOrWhiteSpace(profile?.Role) ? profile.Role : senderRole,
            Message = dto.Message.Trim(),
            CreatedAtUtc = now
        };

        existing.Replies ??= new List<SupportRequestReply>();
        existing.Replies.Add(reply);
        existing.LastRepliedAt = now;
        existing.LastReplyBy = senderName;
        existing.UpdatedAt = now;

        bool isStaffSender = senderRole is "Teacher" or "Admin" or "SuperAdmin" &&
                             !string.Equals(existing.UserId, senderUserId, StringComparison.Ordinal);

        if (isStaffSender)
        {
            existing.AdminNote = reply.Message;
            existing.HandledBy = senderUserId;
            if (dto.Status.HasValue)
                existing.Status = dto.Status.Value;
            else if (existing.Status == SupportRequestStatus.Pending)
                existing.Status = SupportRequestStatus.InProgress;
        }
        else if (existing.Status == SupportRequestStatus.Resolved)
        {
            // Student followed up on resolved ticket -> reopen to InProgress so staff notices
            existing.Status = SupportRequestStatus.InProgress;
        }

        await _mongoDb.SupportRequests.ReplaceOneAsync(s => s.Id == existing.Id, existing);

        try
        {
            var ticketUrl = $"/contact?ticketId={existing.Id}";
            if (isStaffSender && !string.IsNullOrWhiteSpace(existing.UserId))
            {
                await DispatchSafeAsync(new SendNotificationRequest
                {
                    UserId = existing.UserId,
                    Title = $"Reply on {existing.ReferenceCode} ({DescribeStatus(existing.Status)})",
                    Message = $"{senderName} ({reply.SenderRole}): {reply.Message}",
                    Type = existing.Status == SupportRequestStatus.Resolved ? NotificationType.Success : NotificationType.Info,
                    Category = NotificationCategory.System,
                    Priority = NotificationPriority.High,
                    Channels = new List<NotificationChannel> { NotificationChannel.InApp, NotificationChannel.Email },
                    ActionUrl = ticketUrl
                }, existing.ReferenceCode);
            }
            else if (!isStaffSender)
            {
                // Notify responders & assigned staff on student follow-up
                var notifyUserIds = new HashSet<string>(StringComparer.Ordinal);
                if (!string.IsNullOrWhiteSpace(existing.HandledBy) && existing.HandledBy != senderUserId)
                    notifyUserIds.Add(existing.HandledBy);
                if (!string.IsNullOrWhiteSpace(existing.AssignedTeacherId) && existing.AssignedTeacherId != senderUserId)
                    notifyUserIds.Add(existing.AssignedTeacherId);
                foreach (var r in existing.Replies)
                {
                    if (!string.IsNullOrWhiteSpace(r.SenderUserId) && r.SenderUserId != senderUserId)
                        notifyUserIds.Add(r.SenderUserId);
                }

                if (_scopePort != null)
                {
                    var (teacherIds, adminIds) = await _scopePort.ResolveTicketRecipientsAsync(
                        existing.UserId, existing.CourseId, existing.ExamSeriesId, existing.ExamId, existing.AssignedTeacherId);
                    foreach (var t in teacherIds) notifyUserIds.Add(t);
                    foreach (var a in adminIds) notifyUserIds.Add(a);
                }

                if (notifyUserIds.Count > 0)
                {
                    await _notificationService.SendBulkNotificationAsync(new SendNotificationRequest
                    {
                        UserIds = notifyUserIds.ToList(),
                        Title = $"New Student Reply on {existing.ReferenceCode}",
                        Message = $"{senderName}: {reply.Message}",
                        Type = NotificationType.Info,
                        Category = NotificationCategory.System,
                        Priority = NotificationPriority.High,
                        Channels = new List<NotificationChannel> { NotificationChannel.InApp },
                        ActionUrl = ticketUrl
                    });
                }

                await _notificationService.SendBulkNotificationAsync(new SendNotificationRequest
                {
                    Role = "SuperAdmin",
                    Title = $"Student Reply on {existing.ReferenceCode}",
                    Message = $"{senderName}: {reply.Message}",
                    Type = NotificationType.Info,
                    Category = NotificationCategory.System,
                    Channels = new List<NotificationChannel> { NotificationChannel.InApp },
                    ActionUrl = ticketUrl
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Non-blocking notification error while dispatching reply notification for {Ref}", existing.ReferenceCode);
        }

        return existing;
    }

    public async Task<SupportRequest?> UpdateStatusAsync(
        SupportRequest existing,
        SupportRequestStatus status,
        string? adminNote,
        string staffUserId,
        string staffRole,
        bool appendReply = true)
    {
        var now = DateTime.UtcNow;
        var cleanNote = string.IsNullOrWhiteSpace(adminNote) ? null : adminNote.Trim();
        bool noteChanged = !string.IsNullOrWhiteSpace(cleanNote) &&
                           !string.Equals(cleanNote, existing.AdminNote, StringComparison.Ordinal);

        existing.Status = status;
        existing.AdminNote = cleanNote ?? existing.AdminNote;
        existing.HandledBy = staffUserId;
        existing.UpdatedAt = now;

        if (appendReply && noteChanged && cleanNote != null)
        {
            SupportUserProfileInfo? profile = _scopePort != null
                ? await _scopePort.ResolveUserProfileAsync(staffUserId)
                : null;
            var senderName = !string.IsNullOrWhiteSpace(profile?.FullName) ? profile.FullName : staffRole;
            existing.Replies ??= new List<SupportRequestReply>();
            existing.Replies.Add(new SupportRequestReply
            {
                Id = Guid.NewGuid().ToString("N"),
                SenderUserId = staffUserId,
                SenderName = senderName,
                SenderRole = !string.IsNullOrWhiteSpace(profile?.Role) ? profile.Role : staffRole,
                Message = cleanNote,
                CreatedAtUtc = now
            });
            existing.LastRepliedAt = now;
            existing.LastReplyBy = senderName;
        }

        await _mongoDb.SupportRequests.ReplaceOneAsync(s => s.Id == existing.Id, existing);

        if (!string.IsNullOrWhiteSpace(existing.UserId))
        {
            var statusLabel = DescribeStatus(status);
            await DispatchSafeAsync(new SendNotificationRequest
            {
                UserId = existing.UserId,
                Title = $"Request {existing.ReferenceCode} Updated ({statusLabel})",
                Message = string.IsNullOrWhiteSpace(existing.AdminNote)
                    ? $"Your request \"{existing.Subject}\" is now marked as {statusLabel}."
                    : $"Status: {statusLabel}. Response: {existing.AdminNote}",
                Type = status == SupportRequestStatus.Resolved
                    ? NotificationType.Success
                    : (status == SupportRequestStatus.Rejected ? NotificationType.Warning : NotificationType.Info),
                Category = NotificationCategory.System,
                Channels = new List<NotificationChannel> { NotificationChannel.InApp, NotificationChannel.Email },
                ActionUrl = $"/contact?ticketId={existing.Id}"
            }, existing.ReferenceCode);
        }

        return existing;
    }

    public Task<SupportContextOptionsDto> GetContextOptionsAsync(
        string? userId,
        string? role,
        CancellationToken cancellationToken = default)
    {
        if (_scopePort == null)
            return Task.FromResult(new SupportContextOptionsDto(new(), new(), new()));
        return _scopePort.GetContextOptionsAsync(userId, role, cancellationToken);
    }
}
