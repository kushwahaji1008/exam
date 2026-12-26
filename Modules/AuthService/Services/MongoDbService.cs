using AuthService.Models;
using ExamPlatform.BuildingBlocks.Persistence;
using MongoDB.Driver;

namespace AuthService.Services;

public class MongoDbService : IMongoIndexDefinitionProvider
{
    private readonly IMongoDatabase _database;
    private readonly ILogger<MongoDbService>? _logger;

    public string ModuleName => "Identity";

    public MongoDbService(
        IConfiguration configuration,
        IMongoClient? mongoClient = null,
        ILogger<MongoDbService>? logger = null)
    {
        var connectionString = configuration["MongoDb:ConnectionString"] ?? "mongodb://localhost:27017";
        var databaseName = configuration["MongoDb:AuthDatabase"] ?? "exam_auth_db";

        var client = mongoClient ?? new MongoClient(connectionString);
        _database = client.GetDatabase(databaseName);
        _logger = logger;
    }

    public async Task EnsureIndexesAsync(CancellationToken cancellationToken = default)
    {
        await MongoIndexHelper.EnsureIndexAsync(Users, new CreateIndexModel<User>(
            Builders<User>.IndexKeys.Ascending(u => u.Email),
            new CreateIndexOptions { Unique = true, Name = "idx_users_email" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Users, new CreateIndexModel<User>(
            Builders<User>.IndexKeys.Ascending(u => u.EmailNormalized),
            new CreateIndexOptions { Sparse = true, Name = "idx_users_email_norm" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Users, new CreateIndexModel<User>(
            Builders<User>.IndexKeys.Ascending(u => u.UserNameNormalized),
            new CreateIndexOptions { Sparse = true, Name = "idx_users_username_norm" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Users, new CreateIndexModel<User>(
            Builders<User>.IndexKeys.Ascending(u => u.UserId),
            new CreateIndexOptions { Unique = true, Name = "idx_users_userId" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Users, new CreateIndexModel<User>(
            Builders<User>.IndexKeys.Ascending(u => u.IsDeleted).Ascending(u => u.EmailNormalized),
            new CreateIndexOptions { Name = "idx_users_deleted_email_norm" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Users, new CreateIndexModel<User>(
            Builders<User>.IndexKeys.Ascending(u => u.IsDeleted).Ascending(u => u.PendingEmail),
            new CreateIndexOptions { Sparse = true, Name = "idx_users_deleted_pending_email" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Users, new CreateIndexModel<User>(
            Builders<User>.IndexKeys.Ascending(u => u.IsDeleted).Descending(u => u.CreatedAt),
            new CreateIndexOptions { Name = "idx_users_deleted_createdAt" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Users, new CreateIndexModel<User>(
            Builders<User>.IndexKeys.Ascending(u => u.IsDeleted).Ascending(u => u.Role).Ascending(u => u.IsActive).Descending(u => u.CreatedAt),
            new CreateIndexOptions { Name = "idx_users_deleted_role_active" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Users, new CreateIndexModel<User>(
            Builders<User>.IndexKeys.Ascending("Sessions.RefreshToken"),
            new CreateIndexOptions { Sparse = true, Name = "idx_users_session_refresh" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Users, new CreateIndexModel<User>(
            Builders<User>.IndexKeys.Ascending(u => u.Phone),
            new CreateIndexOptions { Sparse = true, Name = "idx_users_phone" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Users, new CreateIndexModel<User>(
            Builders<User>.IndexKeys.Ascending(u => u.ReferralCode),
            new CreateIndexOptions<User>
            {
                Unique = true,
                PartialFilterExpression = Builders<User>.Filter.Gt(u => u.ReferralCode, string.Empty),
                Name = "idx_users_referralCode"
            }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Roles, new CreateIndexModel<Role>(
            Builders<Role>.IndexKeys.Ascending(r => r.Name),
            new CreateIndexOptions { Name = "idx_roles_name" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Permissions, new CreateIndexModel<Permission>(
            Builders<Permission>.IndexKeys.Ascending(p => p.Name),
            new CreateIndexOptions { Name = "idx_permissions_name" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(AuditLogs, new CreateIndexModel<AuditLog>(
            Builders<AuditLog>.IndexKeys.Ascending(a => a.UserId).Descending(a => a.Timestamp),
            new CreateIndexOptions { Name = "idx_audit_user_ts" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(AuditLogs, new CreateIndexModel<AuditLog>(
            Builders<AuditLog>.IndexKeys.Descending(a => a.Timestamp),
            new CreateIndexOptions { Name = "idx_audit_ts" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(SecurityEvents, new CreateIndexModel<SecurityEvent>(
            Builders<SecurityEvent>.IndexKeys.Ascending(s => s.UserId).Descending(s => s.Timestamp),
            new CreateIndexOptions { Name = "idx_security_user_ts" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(SecurityEvents, new CreateIndexModel<SecurityEvent>(
            Builders<SecurityEvent>.IndexKeys.Descending(s => s.Timestamp),
            new CreateIndexOptions { Name = "idx_security_ts" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(MfaChallenges, new CreateIndexModel<MfaChallengeDocument>(
            Builders<MfaChallengeDocument>.IndexKeys.Ascending(c => c.TokenHash),
            new CreateIndexOptions { Unique = true, Name = "idx_mfa_challenges_hash" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(MfaChallenges, new CreateIndexModel<MfaChallengeDocument>(
            Builders<MfaChallengeDocument>.IndexKeys.Ascending(c => c.UserId).Ascending(c => c.Purpose).Descending(c => c.ExpiresAtUtc),
            new CreateIndexOptions { Name = "idx_mfa_challenges_user_purpose" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(MfaEmailOtps, new CreateIndexModel<MfaEmailOtpDocument>(
            Builders<MfaEmailOtpDocument>.IndexKeys.Ascending(o => o.ChallengeId).Descending(o => o.ExpiresAtUtc),
            new CreateIndexOptions { Name = "idx_mfa_email_otps_challenge" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(AuditLogs, new CreateIndexModel<AuditLog>(
            Builders<AuditLog>.IndexKeys.Descending(a => a.SequenceNumber),
            new CreateIndexOptions { Name = "idx_audit_seq" }), _logger, cancellationToken);
    }

    public IMongoCollection<User> Users => _database.GetCollection<User>("users");
    public IMongoCollection<Role> Roles => _database.GetCollection<Role>("roles");
    public IMongoCollection<Permission> Permissions => _database.GetCollection<Permission>("permissions");
    public IMongoCollection<AuditLog> AuditLogs => _database.GetCollection<AuditLog>("audit_logs");
    public IMongoCollection<SecurityEvent> SecurityEvents => _database.GetCollection<SecurityEvent>("security_events");
    public IMongoCollection<MfaChallengeDocument> MfaChallenges => _database.GetCollection<MfaChallengeDocument>("mfa_challenges");
    public IMongoCollection<MfaEmailOtpDocument> MfaEmailOtps => _database.GetCollection<MfaEmailOtpDocument>("mfa_email_otps");
    public IMongoCollection<SecurityPolicyDocument> SecurityPolicies => _database.GetCollection<SecurityPolicyDocument>("security_policies");
    public IMongoCollection<ApplicationSettingDocument> ApplicationSettings => _database.GetCollection<ApplicationSettingDocument>("application_settings");
}
