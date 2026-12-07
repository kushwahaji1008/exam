using ExamAttemptService.Models;
using ExamPlatform.BuildingBlocks.Persistence;
using MongoDB.Driver;

namespace ExamAttemptService.Services
{
    public class MongoDbService : IMongoIndexDefinitionProvider
    {
        private readonly IMongoDatabase _database;
        private readonly ILogger<MongoDbService>? _logger;

        public string ModuleName => "ExamAttempt";

        public MongoDbService(
            IConfiguration configuration,
            IMongoClient? mongoClient = null,
            ILogger<MongoDbService>? logger = null)
        {
            var connectionString = configuration["MongoDb:ConnectionString"] ?? "mongodb://localhost:27017";
            var databaseName = configuration["MongoDb:ExamAttemptDatabase"] ?? "exam_attempts_db";

            var client = mongoClient ?? new MongoClient(connectionString);
            _database = client.GetDatabase(databaseName);
            _logger = logger;
        }

        public async Task EnsureIndexesAsync(CancellationToken cancellationToken = default)
        {
            // Unique partial index guarantees at most 1 active attempt per (ExamId, StudentId) under race conditions
            await MongoIndexHelper.EnsureIndexAsync(ExamAttempts, new CreateIndexModel<ExamAttempt>(
                Builders<ExamAttempt>.IndexKeys.Ascending(a => a.ExamId).Ascending(a => a.StudentId),
                new CreateIndexOptions<ExamAttempt>
                {
                    Unique = true,
                    PartialFilterExpression = Builders<ExamAttempt>.Filter.In(
                        a => a.Status,
                        new[] { AttemptStatus.NotStarted, AttemptStatus.InProgress, AttemptStatus.Paused, AttemptStatus.Submitting }),
                    Name = "idx_attempts_active_unique"
                }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(ExamAttempts, new CreateIndexModel<ExamAttempt>(
                Builders<ExamAttempt>.IndexKeys.Ascending(a => a.ExamId).Ascending(a => a.StudentId),
                new CreateIndexOptions { Name = "idx_attempts_exam_student" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(ExamAttempts, new CreateIndexModel<ExamAttempt>(
                Builders<ExamAttempt>.IndexKeys.Ascending(a => a.ExamId).Ascending(a => a.Status),
                new CreateIndexOptions { Name = "idx_attempts_exam_status" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(ExamAttempts, new CreateIndexModel<ExamAttempt>(
                Builders<ExamAttempt>.IndexKeys.Descending(a => a.StartedAt),
                new CreateIndexOptions { Name = "idx_attempts_startedAt_desc" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(ExamAttempts, new CreateIndexModel<ExamAttempt>(
                Builders<ExamAttempt>.IndexKeys.Ascending(a => a.Status).Ascending(a => a.ExpiresAt),
                new CreateIndexOptions { Name = "idx_attempts_status_expires" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(ExamAttempts, new CreateIndexModel<ExamAttempt>(
                Builders<ExamAttempt>.IndexKeys.Ascending(a => a.StudentId).Descending(a => a.StartedAt),
                new CreateIndexOptions { Name = "idx_attempts_studentId" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(ExamAttempts, new CreateIndexModel<ExamAttempt>(
                Builders<ExamAttempt>.IndexKeys.Ascending(a => a.ExamId).Descending(a => a.StartedAt),
                new CreateIndexOptions { Name = "idx_attempts_examId" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(AttemptResponses, new CreateIndexModel<AttemptResponse>(
                Builders<AttemptResponse>.IndexKeys.Ascending(r => r.AttemptId).Ascending(r => r.QuestionId),
                new CreateIndexOptions { Unique = true, Name = "idx_attempt_responses_attempt_question_unique" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(AttemptResponses, new CreateIndexModel<AttemptResponse>(
                Builders<AttemptResponse>.IndexKeys.Ascending(r => r.AttemptId).Ascending(r => r.ClientRequestId),
                new CreateIndexOptions<AttemptResponse>
                {
                    Unique = true,
                    PartialFilterExpression = Builders<AttemptResponse>.Filter.Gt(r => r.ClientRequestId, string.Empty),
                    Name = "idx_attempt_responses_clientreq_unique"
                }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(AttemptActivityLogs, new CreateIndexModel<AttemptActivityLog>(
                Builders<AttemptActivityLog>.IndexKeys.Ascending(l => l.AttemptId).Descending(l => l.Timestamp),
                new CreateIndexOptions { Name = "idx_attempt_activity_logs_attempt_ts" }), _logger, cancellationToken);

            await MongoOutboxProcessor.EnsureStandardIndexesAsync(
                _database, "outbox_messages", _logger, cancellationToken);
        }

        public IMongoDatabase Database => _database;
        public IMongoCollection<ExamAttempt> ExamAttempts => _database.GetCollection<ExamAttempt>("exam_attempts");
        public IMongoCollection<AttemptResponse> AttemptResponses => _database.GetCollection<AttemptResponse>("attempt_responses");
        public IMongoCollection<AttemptActivityLog> AttemptActivityLogs => _database.GetCollection<AttemptActivityLog>("attempt_activity_logs");
        public IMongoCollection<OutboxMessage> AttemptOutbox => _database.GetCollection<OutboxMessage>("outbox_messages");
    }
}
