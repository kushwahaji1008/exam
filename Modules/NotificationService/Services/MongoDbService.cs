using ExamPlatform.BuildingBlocks.Persistence;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using NotificationService.Models;

namespace NotificationService.Services
{
    public class MongoDbService : IMongoIndexDefinitionProvider
    {
        private readonly IMongoDatabase _database;
        private readonly ILogger<MongoDbService>? _logger;

        public string ModuleName => "NotificationService";

        public MongoDbService(
            IConfiguration configuration,
            IMongoClient? mongoClient = null,
            ILogger<MongoDbService>? logger = null)
        {
            var connectionString = configuration["MongoDb:ConnectionString"] ?? "mongodb://localhost:27017";
            var databaseName = configuration["MongoDb:NotificationDatabase"] ?? "exam_notifications_db";

            var client = mongoClient ?? new MongoClient(connectionString);
            _database = client.GetDatabase(databaseName);
            _logger = logger;
        }

        public async Task EnsureIndexesAsync(CancellationToken cancellationToken = default)
        {
            await MongoIndexHelper.EnsureIndexAsync(Notifications, new CreateIndexModel<Notification>(
                Builders<Notification>.IndexKeys
                    .Ascending(n => n.UserId)
                    .Ascending(n => n.IsRead)
                    .Descending(n => n.CreatedAt),
                new CreateIndexOptions { Name = "idx_notifications_user_unread_ts" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(Notifications, new CreateIndexModel<Notification>(
                Builders<Notification>.IndexKeys.Ascending(n => n.ExpiresAt),
                new CreateIndexOptions { ExpireAfter = TimeSpan.Zero, Name = "idx_notifications_expires_ttl" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(Preferences, new CreateIndexModel<UserNotificationPreferences>(
                Builders<UserNotificationPreferences>.IndexKeys.Ascending(p => p.UserId),
                new CreateIndexOptions { Unique = true, Name = "idx_notif_prefs_userId_unique" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(Recipients, new CreateIndexModel<NotificationRecipient>(
                Builders<NotificationRecipient>.IndexKeys.Ascending(r => r.UserId),
                new CreateIndexOptions { Unique = true, Name = "idx_notif_recipients_userId" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(Recipients, new CreateIndexModel<NotificationRecipient>(
                Builders<NotificationRecipient>.IndexKeys.Ascending(r => r.Role).Ascending(r => r.IsDeleted),
                new CreateIndexOptions { Name = "idx_notif_recipients_role" }), _logger, cancellationToken);

            await MongoOutboxProcessor.EnsureStandardIndexesAsync(
                _database, "notification_outbox", _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(SupportRequests, new CreateIndexModel<SupportRequest>(
                Builders<SupportRequest>.IndexKeys.Ascending(s => s.ReferenceCode),
                new CreateIndexOptions { Unique = true, Name = "idx_support_req_ref_unique" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(SupportRequests, new CreateIndexModel<SupportRequest>(
                Builders<SupportRequest>.IndexKeys.Ascending(s => s.UserId).Descending(s => s.CreatedAt),
                new CreateIndexOptions { Name = "idx_support_req_user_ts" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(SupportRequests, new CreateIndexModel<SupportRequest>(
                Builders<SupportRequest>.IndexKeys.Ascending(s => s.Status).Descending(s => s.CreatedAt),
                new CreateIndexOptions { Name = "idx_support_req_status_ts" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(SupportRequests, new CreateIndexModel<SupportRequest>(
                Builders<SupportRequest>.IndexKeys.Ascending(s => s.CourseId).Descending(s => s.CreatedAt),
                new CreateIndexOptions { Sparse = true, Name = "idx_support_req_course_ts" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(SupportRequests, new CreateIndexModel<SupportRequest>(
                Builders<SupportRequest>.IndexKeys.Ascending(s => s.ExamSeriesId).Descending(s => s.CreatedAt),
                new CreateIndexOptions { Sparse = true, Name = "idx_support_req_series_ts" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(SupportRequests, new CreateIndexModel<SupportRequest>(
                Builders<SupportRequest>.IndexKeys.Ascending(s => s.AssignedTeacherId).Descending(s => s.CreatedAt),
                new CreateIndexOptions { Sparse = true, Name = "idx_support_req_teacher_ts" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(SupportRequests, new CreateIndexModel<SupportRequest>(
                Builders<SupportRequest>.IndexKeys.Descending(s => s.UpdatedAt),
                new CreateIndexOptions { Sparse = true, Name = "idx_support_req_updated_ts" }), _logger, cancellationToken);
        }

        public IMongoDatabase Database => _database;
        public IMongoCollection<Notification> Notifications => _database.GetCollection<Notification>("notifications");
        public IMongoCollection<NotificationTemplate> Templates => _database.GetCollection<NotificationTemplate>("templates");
        public IMongoCollection<UserNotificationPreferences> Preferences => _database.GetCollection<UserNotificationPreferences>("preferences");
        public IMongoCollection<NotificationRecipient> Recipients => _database.GetCollection<NotificationRecipient>("notification_recipients");
        public IMongoCollection<OutboxMessage> NotificationOutbox => _database.GetCollection<OutboxMessage>("notification_outbox");
        public IMongoCollection<SupportRequest> SupportRequests => _database.GetCollection<SupportRequest>("support_requests");
    }
}
