using ExamPlatform.BuildingBlocks.Persistence;
using MongoDB.Driver;
using ProctoringService.Models;

namespace ProctoringService.Services
{
    public class MongoDbService : IMongoIndexDefinitionProvider
    {
        private readonly IMongoDatabase _database;
        private readonly ILogger<MongoDbService>? _logger;

        public string ModuleName => "ProctoringService";

        public MongoDbService(
            IConfiguration configuration,
            IMongoClient? mongoClient = null,
            ILogger<MongoDbService>? logger = null)
        {
            _logger = logger;
            var connectionString = configuration["MongoDb:ConnectionString"] ?? "mongodb://localhost:27017";
            var databaseName = configuration["MongoDb:ProctoringDatabase"] ?? "exam_proctoring_db";

            var client = mongoClient ?? new MongoClient(connectionString);
            _database = client.GetDatabase(databaseName);
        }

        public async Task EnsureIndexesAsync(CancellationToken cancellationToken = default)
        {
            await MongoIndexHelper.EnsureIndexAsync(ProctoringSessions, new CreateIndexModel<ProctoringSession>(
                Builders<ProctoringSession>.IndexKeys.Ascending(s => s.AttemptId),
                new CreateIndexOptions<ProctoringSession>
                {
                    Name = "idx_proctoring_active_attempt_unique",
                    Unique = true,
                    PartialFilterExpression = Builders<ProctoringSession>.Filter.In(
                        s => s.Status,
                        new[] { SessionStatus.Active, SessionStatus.Flagged })
                }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(ProctoringSessions, new CreateIndexModel<ProctoringSession>(
                Builders<ProctoringSession>.IndexKeys.Ascending(s => s.AttemptId).Ascending(s => s.Status),
                new CreateIndexOptions { Name = "idx_proctoring_attemptId_status" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(ProctoringSessions, new CreateIndexModel<ProctoringSession>(
                Builders<ProctoringSession>.IndexKeys.Ascending(s => s.ExamId).Descending(s => s.StartedAt),
                new CreateIndexOptions { Name = "idx_proctoring_exam_startedAt" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(ProctoringSessions, new CreateIndexModel<ProctoringSession>(
                Builders<ProctoringSession>.IndexKeys.Ascending(s => s.StudentId),
                new CreateIndexOptions { Name = "idx_proctoring_studentId" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(ViolationLogs, new CreateIndexModel<ProctoringViolationLog>(
                Builders<ProctoringViolationLog>.IndexKeys.Ascending(v => v.SessionId).Descending(v => v.Timestamp),
                new CreateIndexOptions { Name = "idx_proctoring_logs_session_ts" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(ViolationLogs, new CreateIndexModel<ProctoringViolationLog>(
                Builders<ProctoringViolationLog>.IndexKeys.Ascending(v => v.AttemptId).Descending(v => v.Timestamp),
                new CreateIndexOptions { Name = "idx_proctoring_logs_attempt_ts" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(SnapshotRecords, new CreateIndexModel<ProctoringSnapshotRecord>(
                Builders<ProctoringSnapshotRecord>.IndexKeys.Ascending(s => s.SessionId).Descending(s => s.Timestamp),
                new CreateIndexOptions { Name = "idx_proctoring_snapshots_session_ts" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(SnapshotRecords, new CreateIndexModel<ProctoringSnapshotRecord>(
                Builders<ProctoringSnapshotRecord>.IndexKeys.Ascending(s => s.AttemptId).Descending(s => s.Timestamp),
                new CreateIndexOptions { Name = "idx_proctoring_snapshots_attempt_ts" }), _logger, cancellationToken);
        }

        public IMongoCollection<ProctoringSession> ProctoringSessions => _database.GetCollection<ProctoringSession>("proctoring_sessions");
        public IMongoCollection<ProctoringViolationLog> ViolationLogs => _database.GetCollection<ProctoringViolationLog>("proctoring_logs");
        public IMongoCollection<ProctoringSnapshotRecord> SnapshotRecords => _database.GetCollection<ProctoringSnapshotRecord>("proctoring_snapshots");
    }
}
