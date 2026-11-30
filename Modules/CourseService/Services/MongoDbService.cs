using CourseService.Models.V1;
using ExamPlatform.BuildingBlocks.Persistence;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;

namespace CourseService.Services
{
    public class MongoDbService : IMongoIndexDefinitionProvider
    {
        private readonly IMongoDatabase _database;
        private readonly ILogger<MongoDbService>? _logger;

        public string ModuleName => "CourseService";

        public MongoDbService(
            IConfiguration configuration,
            IMongoClient? mongoClient = null,
            ILogger<MongoDbService>? logger = null)
        {
            var connectionString = configuration["MongoDb:ConnectionString"] ?? "mongodb://localhost:27017";
            var databaseName = configuration["MongoDb:CourseDatabase"] ?? "course_db";

            var client = mongoClient ?? new MongoClient(connectionString);
            _database = client.GetDatabase(databaseName);
            _logger = logger;
        }

        public async Task EnsureIndexesAsync(CancellationToken cancellationToken = default)
        {
            await MongoIndexHelper.EnsureIndexAsync(Courses, new CreateIndexModel<Course>(
                Builders<Course>.IndexKeys.Ascending(c => c.CourseId),
                new CreateIndexOptions { Unique = true, Name = "idx_courses_courseId" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(Courses, new CreateIndexModel<Course>(
                Builders<Course>.IndexKeys.Ascending(c => c.Status).Descending(c => c.EnrollmentCount),
                new CreateIndexOptions { Name = "idx_courses_status_popular" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(Courses, new CreateIndexModel<Course>(
                Builders<Course>.IndexKeys.Ascending(c => c.CreatedBy),
                new CreateIndexOptions { Name = "idx_courses_createdBy" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(Courses, new CreateIndexModel<Course>(
                Builders<Course>.IndexKeys.Ascending(c => c.InstructorIds),
                new CreateIndexOptions { Name = "idx_courses_instructorIds" }), _logger, cancellationToken);
        }

        public IMongoCollection<Course> Courses => _database.GetCollection<Course>("courses");
    }
}
