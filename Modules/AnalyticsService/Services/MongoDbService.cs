using AnalyticsService.Models;
using ExamPlatform.BuildingBlocks.Persistence;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;

namespace AnalyticsService.Services
{
    public class MongoDbService : IMongoIndexDefinitionProvider
    {
        private readonly IMongoDatabase _database;
        private readonly ILogger<MongoDbService>? _logger;

        public string ModuleName => "AnalyticsService";

        public MongoDbService(
            IConfiguration configuration,
            IMongoClient? mongoClient = null,
            ILogger<MongoDbService>? logger = null)
        {
            var connectionString = configuration["MongoDb:ConnectionString"] ?? "mongodb://localhost:27017";
            var databaseName = configuration["MongoDb:AnalyticsDatabase"] ?? "analytics_db";

            var client = mongoClient ?? new MongoClient(connectionString);
            _database = client.GetDatabase(databaseName);
            _logger = logger;
        }

        public async Task EnsureIndexesAsync(CancellationToken cancellationToken = default)
        {
            await MongoIndexHelper.EnsureIndexAsync(Reports, new CreateIndexModel<AnalyticsReport>(
                Builders<AnalyticsReport>.IndexKeys.Ascending(r => r.RequestedBy).Descending(r => r.CreatedAt),
                new CreateIndexOptions { Name = "idx_analytics_reports_user_ts" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(ExamProjections, new CreateIndexModel<ExamAnalyticsProjection>(
                Builders<ExamAnalyticsProjection>.IndexKeys.Ascending(p => p.ExamId),
                new CreateIndexOptions { Unique = true, Name = "idx_analytics_exam_proj_unique" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(StudentProjections, new CreateIndexModel<StudentAnalyticsProjection>(
                Builders<StudentAnalyticsProjection>.IndexKeys.Ascending(p => p.UserId),
                new CreateIndexOptions { Unique = true, Name = "idx_analytics_student_proj_unique" }), _logger, cancellationToken);
        }

        public IMongoCollection<AnalyticsReport> Reports => _database.GetCollection<AnalyticsReport>("reports");
        public IMongoCollection<ExamAnalyticsProjection> ExamProjections => _database.GetCollection<ExamAnalyticsProjection>("exam_analytics_projections");
        public IMongoCollection<StudentAnalyticsProjection> StudentProjections => _database.GetCollection<StudentAnalyticsProjection>("student_analytics_projections");
        public IMongoCollection<PlatformAnalyticsProjection> PlatformProjections => _database.GetCollection<PlatformAnalyticsProjection>("platform_analytics_projections");
    }
}
