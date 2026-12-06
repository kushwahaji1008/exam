using ExamPlatform.BuildingBlocks.Persistence;
using MongoDB.Driver;
using ResultService.Models;

namespace ResultService.Services
{
    public class MongoDbService : IMongoIndexDefinitionProvider
    {
        private readonly IMongoDatabase _database;
        private readonly ILogger<MongoDbService>? _logger;

        public string ModuleName => "ResultService";

        public MongoDbService(
            IConfiguration configuration,
            IMongoClient? mongoClient = null,
            ILogger<MongoDbService>? logger = null)
        {
            _logger = logger;
            var connectionString = configuration["MongoDb:ConnectionString"] ?? "mongodb://localhost:27017";
            var databaseName = configuration["MongoDb:ResultDatabase"] ?? "exam_results_db";

            var client = mongoClient ?? new MongoClient(connectionString);
            _database = client.GetDatabase(databaseName);
        }

        public async Task EnsureIndexesAsync(CancellationToken cancellationToken = default)
        {
            await MongoIndexHelper.EnsureIndexAsync(Results, new CreateIndexModel<ExamResult>(
                Builders<ExamResult>.IndexKeys.Ascending(r => r.UserId),
                new CreateIndexOptions { Name = "idx_results_userId" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(Results, new CreateIndexModel<ExamResult>(
                Builders<ExamResult>.IndexKeys
                    .Ascending(r => r.ExamId)
                    .Ascending(r => r.Status)
                    .Descending(r => r.TotalScore)
                    .Ascending(r => r.CalculatedAt),
                new CreateIndexOptions { Name = "idx_results_exam_status_score" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(Results, new CreateIndexModel<ExamResult>(
                Builders<ExamResult>.IndexKeys.Ascending(r => r.AttemptId),
                new CreateIndexOptions { Unique = true, Name = "idx_results_attemptId" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(Certificates, new CreateIndexModel<Certificate>(
                Builders<Certificate>.IndexKeys.Ascending(c => c.ResultId),
                new CreateIndexOptions { Unique = true, Name = "idx_certificates_resultId" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(Certificates, new CreateIndexModel<Certificate>(
                Builders<Certificate>.IndexKeys.Ascending(c => c.VerificationCode),
                new CreateIndexOptions { Unique = true, Name = "idx_certificates_code" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(Certificates, new CreateIndexModel<Certificate>(
                Builders<Certificate>.IndexKeys.Ascending(c => c.UserId),
                new CreateIndexOptions { Name = "idx_certificates_userId" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(ResponseSheets, new CreateIndexModel<ExamResponseSheetSnapshot>(
                Builders<ExamResponseSheetSnapshot>.IndexKeys.Ascending(r => r.ResultId),
                new CreateIndexOptions { Unique = true, Name = "idx_responsesheets_resultId" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(ResponseSheets, new CreateIndexModel<ExamResponseSheetSnapshot>(
                Builders<ExamResponseSheetSnapshot>.IndexKeys.Ascending(r => r.AttemptId),
                new CreateIndexOptions { Unique = true, Name = "idx_responsesheets_attemptId" }), _logger, cancellationToken);
        }

        public IMongoCollection<ExamResult> Results => _database.GetCollection<ExamResult>("results");
        public IMongoCollection<Certificate> Certificates => _database.GetCollection<Certificate>("certificates");
        public IMongoCollection<ExamResponseSheetSnapshot> ResponseSheets => _database.GetCollection<ExamResponseSheetSnapshot>("response_sheets");
    }
}
