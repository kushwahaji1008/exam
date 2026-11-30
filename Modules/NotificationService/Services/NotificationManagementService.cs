using System.Text.Json;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Persistence;
using Microsoft.AspNetCore.SignalR;
using MongoDB.Driver;
using NotificationService.Hubs;
using NotificationService.Models;

namespace NotificationService.Services
{
    public sealed record EmailDispatchOutboxPayload(
        string NotificationId,
        string UserId,
        string Email,
        string Title,
        string Message);

    public class NotificationManagementService
    {
        private readonly MongoDbService _mongoDb;
        private readonly EmailService _emailService;
        private readonly IHubContext<NotificationHub> _hubContext;
        private readonly ILogger<NotificationManagementService> _logger;
        private readonly INotificationRecipientDirectory? _recipientDirectory;
        private readonly IOutboxWakeupSignal? _wakeupSignal;
        private readonly IBackgroundJobQueue? _backgroundJobQueue;

        public NotificationManagementService(
            MongoDbService mongoDb,
            EmailService emailService,
            ILogger<NotificationManagementService> logger,
            IHubContext<NotificationHub>? hubContext = null,
            INotificationRecipientDirectory? recipientDirectory = null,
            IOutboxWakeupSignal? wakeupSignal = null,
            IBackgroundJobQueue? backgroundJobQueue = null)
        {
            _mongoDb = mongoDb;
            _emailService = emailService;
            _logger = logger;
            _hubContext = hubContext!;
            _recipientDirectory = recipientDirectory;
            _wakeupSignal = wakeupSignal;
            _backgroundJobQueue = backgroundJobQueue;
        }

        public async Task<Notification> SendNotificationAsync(SendNotificationRequest request)
        {
            var requestedChannels = request.Channels is { Count: > 0 }
                ? request.Channels.Distinct().ToList()
                : new List<NotificationChannel> { NotificationChannel.InApp };

            var normalizedData = new Dictionary<string, string>(StringComparer.Ordinal);
            if (request.Data != null)
            {
                foreach (var kvp in request.Data)
                {
                    normalizedData[kvp.Key] = kvp.Value?.ToString() ?? string.Empty;
                }
            }

            var notification = new Notification
            {
                UserId = request.UserId ?? string.Empty,
                Title = request.Title,
                Message = request.Message,
                Type = request.Type,
                Category = request.Category,
                Priority = request.Priority,
                Channels = requestedChannels,
                Data = normalizedData,
                ActionUrl = request.ActionUrl,
                ImageUrl = request.ImageUrl,
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddDays(90)
            };

            if (!string.IsNullOrEmpty(request.UserId))
            {
                var preferences = await GetUserPreferencesAsync(request.UserId);
                var allowedChannels = ResolveAllowedChannels(preferences, notification);
                if (allowedChannels.Count == 0)
                {
                    _logger.LogInformation("Notification blocked by user preferences for {UserId}", request.UserId);
                    return notification;
                }
                notification.Channels = allowedChannels;
            }

            string? queuedEmailAddress = null;
            if (notification.Channels.Contains(NotificationChannel.Email) && !string.IsNullOrWhiteSpace(request.UserId))
            {
                queuedEmailAddress = await ResolveUserEmailAsync(request.UserId);
                notification.EmailStatus = string.IsNullOrEmpty(queuedEmailAddress)
                    ? DeliveryStatus.Failed
                    : DeliveryStatus.Pending;
            }

            await _mongoDb.Notifications.InsertOneAsync(notification);

            if (!string.IsNullOrEmpty(queuedEmailAddress))
            {
                var now = DateTime.UtcNow;
                var emailOutbox = new OutboxMessage
                {
                    EventType = nameof(EmailDispatchOutboxPayload),
                    PayloadJson = JsonSerializer.Serialize(new EmailDispatchOutboxPayload(
                        notification.Id,
                        notification.UserId,
                        queuedEmailAddress,
                        notification.Title,
                        notification.Message)),
                    CorrelationId = notification.Id,
                    IdempotencyKey = $"NOTIF_EMAIL_{notification.Id}",
                    Status = OutboxMessageStatus.Pending,
                    OccurredOnUtc = now,
                    NextAttemptAtUtc = now
                };
                await _mongoDb.NotificationOutbox.InsertOneAsync(emailOutbox);
                _wakeupSignal?.Signal("outbox");
            }

            if (_hubContext != null && !string.IsNullOrEmpty(notification.UserId) && notification.Channels.Contains(NotificationChannel.InApp))
            {
                try
                {
                    await _hubContext.Clients.Group($"user_{notification.UserId}").SendAsync("ReceiveNotification", notification);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "SignalR push failed for user {UserId}", notification.UserId);
                }
            }

            return notification;
        }

        private async Task<string?> ResolveUserEmailAsync(string userIdOrEmail)
        {
            if (userIdOrEmail.Contains('@')) return userIdOrEmail;

            var cached = await _mongoDb.Recipients
                .Find(r => r.UserId == userIdOrEmail && !r.IsDeleted)
                .FirstOrDefaultAsync();
            if (cached != null && !string.IsNullOrWhiteSpace(cached.Email))
                return cached.Email;

            if (_recipientDirectory != null)
            {
                try
                {
                    var info = await _recipientDirectory.ResolveByUserIdAsync(userIdOrEmail);
                    if (info != null && !info.IsDeleted && !string.IsNullOrWhiteSpace(info.Email))
                    {
                        await UpsertRecipientAsync(info);
                        return info.Email;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed resolving recipient email via directory for {UserId}", userIdOrEmail);
                }
            }

            return null;
        }

        private async Task UpsertRecipientAsync(NotificationRecipientInfo info)
        {
            var update = Builders<NotificationRecipient>.Update
                .SetOnInsert(r => r.Id, Guid.NewGuid().ToString())
                .Set(r => r.UserId, info.UserId)
                .Set(r => r.Email, info.Email)
                .Set(r => r.Role, info.Role)
                .Set(r => r.IsDeleted, info.IsDeleted)
                .Set(r => r.SyncedAt, DateTime.UtcNow);

            await _mongoDb.Recipients.UpdateOneAsync(
                r => r.UserId == info.UserId,
                update,
                new UpdateOptions { IsUpsert = true });
        }

        public Task<BulkNotificationResult> SendBulkNotificationAsync(SendNotificationRequest request) =>
            SendBulkNotificationAsync(request, asyncMode: false);

        public async Task<(BulkNotificationResult Result, string? QueuedJobId)> SendBulkNotificationWithJobAsync(
            SendNotificationRequest request,
            bool asyncMode = false)
        {
            var userIds = await ResolveBulkRecipientUserIdsAsync(request);
            if ((asyncMode || userIds.Count > 50) && _backgroundJobQueue != null)
            {
                var jobId = await _backgroundJobQueue.EnqueueAsync(
                    BackgroundJobTypes.BulkNotificationDispatch,
                    JsonSerializer.Serialize(request));
                return (new BulkNotificationResult { TotalSent = 0 }, jobId);
            }

            var syncResult = await DispatchBulkUsersAsync(userIds, request);
            return (syncResult, null);
        }

        public async Task<BulkNotificationResult> SendBulkNotificationAsync(SendNotificationRequest request, bool asyncMode)
        {
            var (res, _) = await SendBulkNotificationWithJobAsync(request, asyncMode);
            return res;
        }

        public async Task<BulkNotificationResult> ProcessBulkNotificationJobAsync(string payloadJson)
        {
            var request = JsonSerializer.Deserialize<SendNotificationRequest>(payloadJson)
                ?? throw new InvalidOperationException("Invalid bulk notification payload.");
            var userIds = await ResolveBulkRecipientUserIdsAsync(request);
            return await DispatchBulkUsersAsync(userIds, request);
        }

        private async Task<List<string>> ResolveBulkRecipientUserIdsAsync(SendNotificationRequest request)
        {
            if (request.UserIds != null && request.UserIds.Any())
                return request.UserIds.Distinct().ToList();

            if (!string.IsNullOrEmpty(request.Role))
            {
                if (_recipientDirectory != null)
                {
                    var resolved = await _recipientDirectory.ResolveByRoleAsync(request.Role);
                    foreach (var recipient in resolved)
                    {
                        await UpsertRecipientAsync(recipient);
                    }
                    return resolved.Select(r => r.UserId).Distinct().ToList();
                }

                var cached = await _mongoDb.Recipients
                    .Find(r => r.Role == request.Role && !r.IsDeleted)
                    .ToListAsync();
                return cached.Select(r => r.UserId).Distinct().ToList();
            }

            return !string.IsNullOrEmpty(request.UserId)
                ? new List<string> { request.UserId }
                : new List<string>();
        }

        private async Task<BulkNotificationResult> DispatchBulkUsersAsync(List<string> userIds, SendNotificationRequest request)
        {
            var result = new BulkNotificationResult();
            foreach (var userId in userIds)
            {
                try
                {
                    var userRequest = new SendNotificationRequest
                    {
                        UserId = userId,
                        Title = request.Title,
                        Message = request.Message,
                        Type = request.Type,
                        Category = request.Category,
                        Priority = request.Priority,
                        Channels = request.Channels,
                        Data = request.Data,
                        ActionUrl = request.ActionUrl,
                        ImageUrl = request.ImageUrl
                    };

                    var notification = await SendNotificationAsync(userRequest);
                    result.SentNotificationIds.Add(notification.Id);
                    result.TotalSent++;
                }
                catch (Exception ex)
                {
                    result.TotalFailed++;
                    result.Errors.Add($"User {userId}: {ex.Message}");
                    _logger.LogError(ex, "Failed to send notification to user {UserId}", userId);
                }
            }

            return result;
        }

        public Task<OutboxProcessResult> ProcessEmailOutboxAsync(
            int batchSize = 20,
            TimeSpan? baseRetryDelay = null,
            CancellationToken cancellationToken = default)
        {
            return MongoOutboxProcessor.ProcessBatchAsync(
                _mongoDb.Database,
                "notification_outbox",
                "NotificationEmailWorker",
                DispatchEmailOutboxMessageAsync,
                batchSize: batchSize,
                lockSeconds: 60,
                maxRetries: 5,
                baseRetryDelay: baseRetryDelay,
                logger: _logger,
                cancellationToken: cancellationToken);
        }

        private async Task DispatchEmailOutboxMessageAsync(OutboxMessage message, CancellationToken cancellationToken)
        {
            var payload = JsonSerializer.Deserialize<EmailDispatchOutboxPayload>(message.PayloadJson)
                ?? throw new InvalidOperationException($"Invalid EmailDispatchOutboxPayload for outbox message {message.Id}.");

            var sent = await _emailService.SendEmailAsync(payload.Email, payload.Title, payload.Message, cancellationToken);
            var targetStatus = sent ? DeliveryStatus.Sent : DeliveryStatus.Failed;

            await _mongoDb.Notifications.UpdateOneAsync(
                n => n.Id == payload.NotificationId,
                Builders<Notification>.Update.Set(n => n.EmailStatus, targetStatus),
                cancellationToken: cancellationToken);

            if (!sent)
                throw new InvalidOperationException($"SMTP delivery failed for notification {payload.NotificationId} ({payload.Email}).");
        }

        public async Task<List<Notification>> GetUserNotificationsAsync(string userId, bool unreadOnly = false, int limit = 50)
        {
            var safeLimit = Math.Clamp(limit, 1, 200);
            var fb = Builders<Notification>.Filter;
            var filters = new List<FilterDefinition<Notification>> { fb.Eq(n => n.UserId, userId) };
            if (unreadOnly) filters.Add(fb.Eq(n => n.IsRead, false));

            return await _mongoDb.Notifications
                .Find(fb.And(filters))
                .SortByDescending(n => n.CreatedAt)
                .Limit(safeLimit)
                .ToListAsync();
        }

        public async Task<Notification?> GetNotificationByIdAsync(string notificationId) =>
            await _mongoDb.Notifications.Find(n => n.Id == notificationId).FirstOrDefaultAsync();

        public async Task<bool> MarkAsReadAsync(string notificationId, string? userId = null)
        {
            var fb = Builders<Notification>.Filter;
            var filter = string.IsNullOrEmpty(userId)
                ? fb.Eq(n => n.Id, notificationId)
                : fb.And(fb.Eq(n => n.Id, notificationId), fb.Eq(n => n.UserId, userId));

            var update = Builders<Notification>.Update
                .Set(n => n.IsRead, true)
                .Set(n => n.ReadAt, DateTime.UtcNow);

            var result = await _mongoDb.Notifications.UpdateOneAsync(filter, update);
            return result.MatchedCount > 0;
        }

        public async Task<bool> MarkAllAsReadAsync(string userId)
        {
            var update = Builders<Notification>.Update
                .Set(n => n.IsRead, true)
                .Set(n => n.ReadAt, DateTime.UtcNow);

            var filter = Builders<Notification>.Filter.And(
                Builders<Notification>.Filter.Eq(n => n.UserId, userId),
                Builders<Notification>.Filter.Eq(n => n.IsRead, false)
            );

            var result = await _mongoDb.Notifications.UpdateManyAsync(filter, update);
            return result.MatchedCount > 0 || result.ModifiedCount >= 0;
        }

        public async Task<int> GetUnreadCountAsync(string userId)
        {
            var filter = Builders<Notification>.Filter.And(
                Builders<Notification>.Filter.Eq(n => n.UserId, userId),
                Builders<Notification>.Filter.Eq(n => n.IsRead, false)
            );

            return (int)await _mongoDb.Notifications.CountDocumentsAsync(filter);
        }

        public async Task<bool> DeleteNotificationAsync(string notificationId, string? userId = null)
        {
            var fb = Builders<Notification>.Filter;
            var filter = string.IsNullOrEmpty(userId)
                ? fb.Eq(n => n.Id, notificationId)
                : fb.And(fb.Eq(n => n.Id, notificationId), fb.Eq(n => n.UserId, userId));

            var result = await _mongoDb.Notifications.DeleteOneAsync(filter);
            return result.DeletedCount > 0;
        }

        public async Task<bool> DeleteAllNotificationsAsync(string userId)
        {
            var result = await _mongoDb.Notifications.DeleteManyAsync(n => n.UserId == userId);
            return result.DeletedCount >= 0;
        }

        public async Task<UserNotificationPreferences> GetUserPreferencesAsync(string userId)
        {
            var preferences = await _mongoDb.Preferences.Find(p => p.UserId == userId).FirstOrDefaultAsync();
            if (preferences == null)
            {
                preferences = new UserNotificationPreferences { UserId = userId };
                await _mongoDb.Preferences.InsertOneAsync(preferences);
            }
            return preferences;
        }

        public async Task<bool> UpdateUserPreferencesAsync(string userId, UserNotificationPreferences preferences)
        {
            var update = Builders<UserNotificationPreferences>.Update
                .SetOnInsert(p => p.Id, Guid.NewGuid().ToString())
                .SetOnInsert(p => p.UserId, userId)
                .Set(p => p.EmailEnabled, preferences.EmailEnabled)
                .Set(p => p.SMSEnabled, preferences.SMSEnabled)
                .Set(p => p.PushEnabled, preferences.PushEnabled)
                .Set(p => p.InAppEnabled, preferences.InAppEnabled)
                .Set(p => p.CategoryPreferences, preferences.CategoryPreferences ?? new Dictionary<NotificationCategory, bool>())
                .Set(p => p.MutedCategories, preferences.MutedCategories ?? new List<string>())
                .Set(p => p.QuietHoursEnabled, preferences.QuietHoursEnabled)
                .Set(p => p.QuietHoursStart, preferences.QuietHoursStart)
                .Set(p => p.QuietHoursEnd, preferences.QuietHoursEnd)
                .Set(p => p.TimeZoneId, string.IsNullOrWhiteSpace(preferences.TimeZoneId) ? "UTC" : preferences.TimeZoneId)
                .Set(p => p.UpdatedAt, DateTime.UtcNow);

            var result = await _mongoDb.Preferences.UpdateOneAsync(
                p => p.UserId == userId,
                update,
                new UpdateOptions { IsUpsert = true });

            return result.MatchedCount > 0 || result.UpsertedId != null;
        }

        private static List<NotificationChannel> ResolveAllowedChannels(UserNotificationPreferences preferences, Notification notification)
        {
            if (preferences.MutedCategories.Contains(notification.Category.ToString()))
                return new List<NotificationChannel>();

            if (preferences.CategoryPreferences.TryGetValue(notification.Category, out var catEnabled) && !catEnabled)
                return new List<NotificationChannel>();

            if (preferences.QuietHoursEnabled && notification.Priority != NotificationPriority.Urgent)
            {
                try
                {
                    var tz = TimeZoneInfo.FindSystemTimeZoneById(preferences.TimeZoneId ?? "UTC");
                    var now = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz).TimeOfDay;
                    if (IsInQuietHours(now, preferences.QuietHoursStart, preferences.QuietHoursEnd))
                        return new List<NotificationChannel>();
                }
                catch
                {
                    var now = DateTime.UtcNow.TimeOfDay;
                    if (IsInQuietHours(now, preferences.QuietHoursStart, preferences.QuietHoursEnd))
                        return new List<NotificationChannel>();
                }
            }

            var allowed = new List<NotificationChannel>();
            foreach (var channel in notification.Channels)
            {
                bool enabled = channel switch
                {
                    NotificationChannel.InApp => preferences.InAppEnabled,
                    NotificationChannel.Email => preferences.EmailEnabled,
                    NotificationChannel.SMS => preferences.SMSEnabled,
                    NotificationChannel.Push => preferences.PushEnabled,
                    _ => false
                };
                if (enabled) allowed.Add(channel);
            }

            return allowed;
        }

        private static bool IsInQuietHours(TimeSpan current, TimeSpan start, TimeSpan end) =>
            start < end ? (current >= start && current <= end) : (current >= start || current <= end);

        public Task SendExamReminderAsync(string studentId, string examTitle, DateTime examTime) =>
            SendNotificationAsync(new SendNotificationRequest
            {
                UserId = studentId,
                Title = "Exam Reminder",
                Message = $"Your exam '{examTitle}' is scheduled for {examTime:MMM dd, yyyy hh:mm tt}",
                Type = NotificationType.Reminder,
                Category = NotificationCategory.ExamScheduled,
                Priority = NotificationPriority.High,
                Channels = new List<NotificationChannel> { NotificationChannel.InApp, NotificationChannel.Email }
            });

        public Task SendResultPublishedAsync(string studentId, string examTitle, double percentage, string result) =>
            SendNotificationAsync(new SendNotificationRequest
            {
                UserId = studentId,
                Title = "Exam Results Published",
                Message = $"Your results for '{examTitle}' are now available. Score: {percentage:F1}% - {result}",
                Type = result == "Pass" ? NotificationType.Success : NotificationType.Info,
                Category = NotificationCategory.ResultPublished,
                Priority = NotificationPriority.Normal,
                Channels = new List<NotificationChannel> { NotificationChannel.InApp, NotificationChannel.Email }
            });

        public Task SendLiveClassReminderAsync(string studentId, string className, DateTime startTime) =>
            SendNotificationAsync(new SendNotificationRequest
            {
                UserId = studentId,
                Title = "Live Class Starting Soon",
                Message = $"'{className}' will start in 15 minutes at {startTime:hh:mm tt}",
                Type = NotificationType.Reminder,
                Category = NotificationCategory.LiveClassStarting,
                Priority = NotificationPriority.High,
                Channels = new List<NotificationChannel> { NotificationChannel.InApp, NotificationChannel.Push }
            });
    }
}
