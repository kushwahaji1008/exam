using EnrollmentService.Models;
using ExamPlatform.BuildingBlocks.Persistence;
using MongoDB.Driver;

namespace EnrollmentService.Services
{
    public class MongoDbService : IMongoIndexDefinitionProvider
    {
        private readonly IMongoDatabase _database;
        private readonly ILogger<MongoDbService>? _logger;

        public string ModuleName => "EnrollmentService";

        public MongoDbService(
            IConfiguration configuration,
            IMongoClient? mongoClient = null,
            ILogger<MongoDbService>? logger = null)
        {
            _logger = logger;
            var connectionString = configuration["MongoDb:ConnectionString"] ?? "mongodb://localhost:27017";
            var databaseName = configuration["MongoDb:EnrollmentDatabase"] ?? "enrollment_db";

            var client = mongoClient ?? new MongoClient(connectionString);
            _database = client.GetDatabase(databaseName);
        }

        public async Task EnsureIndexesAsync(CancellationToken cancellationToken = default)
        {
            await MongoIndexHelper.EnsureIndexAsync(Enrollments, new CreateIndexModel<Enrollment>(
                Builders<Enrollment>.IndexKeys.Ascending(e => e.UserId).Ascending(e => e.CourseId),
                new CreateIndexOptions { Unique = true, Name = "idx_enrollments_user_course_unique" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(Enrollments, new CreateIndexModel<Enrollment>(
                Builders<Enrollment>.IndexKeys.Ascending(e => e.CourseId).Ascending(e => e.Status),
                new CreateIndexOptions { Name = "idx_enrollments_course_status" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(ExamEnrollments, new CreateIndexModel<ExamEnrollment>(
                Builders<ExamEnrollment>.IndexKeys.Ascending(e => e.UserId).Ascending(e => e.ExamId),
                new CreateIndexOptions { Unique = true, Name = "idx_exam_enrollments_user_exam_unique" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(ExamSeriesEnrollments, new CreateIndexModel<ExamSeriesEnrollment>(
                Builders<ExamSeriesEnrollment>.IndexKeys.Ascending(e => e.UserId).Ascending(e => e.SeriesId),
                new CreateIndexOptions { Unique = true, Name = "idx_series_enrollments_user_series_unique" }), _logger, cancellationToken);

            await MongoOutboxProcessor.EnsureStandardIndexesAsync(
                _database, "enrollment_outbox", _logger, cancellationToken);
        }

        public IMongoDatabase Database => _database;
        public IMongoCollection<Enrollment> Enrollments => _database.GetCollection<Enrollment>("enrollments");
        public IMongoCollection<ExamEnrollment> ExamEnrollments => _database.GetCollection<ExamEnrollment>("exam_enrollments");
        public IMongoCollection<ExamSeriesEnrollment> ExamSeriesEnrollments => _database.GetCollection<ExamSeriesEnrollment>("exam_series_enrollments");
        public IMongoCollection<OutboxMessage> EnrollmentOutbox => _database.GetCollection<OutboxMessage>("enrollment_outbox");
    }
}
