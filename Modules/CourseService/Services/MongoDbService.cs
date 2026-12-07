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
                Builders<Course>.IndexKeys.Descending(c => c.CreatedAt),
                new CreateIndexOptions { Name = "idx_courses_createdAt_desc" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(Courses, new CreateIndexModel<Course>(
                Builders<Course>.IndexKeys.Ascending(c => c.CreatedBy),
                new CreateIndexOptions { Name = "idx_courses_createdBy" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(Courses, new CreateIndexModel<Course>(
                Builders<Course>.IndexKeys.Ascending(c => c.InstructorIds),
                new CreateIndexOptions { Name = "idx_courses_instructorIds" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(PracticeTestSessions, new CreateIndexModel<CoursePracticeTestSession>(
                Builders<CoursePracticeTestSession>.IndexKeys
                    .Ascending(s => s.CourseId)
                    .Ascending(s => s.UserId)
                    .Descending(s => s.StartedAtUtc),
                new CreateIndexOptions { Name = "idx_practice_course_user_started" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(CourseAssessments, new CreateIndexModel<CourseAssessment>(
                Builders<CourseAssessment>.IndexKeys.Ascending(a => a.AssessmentId),
                new CreateIndexOptions { Unique = true, Name = "idx_course_assessments_assessmentId" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(CourseAssessments, new CreateIndexModel<CourseAssessment>(
                Builders<CourseAssessment>.IndexKeys.Ascending(a => a.CourseId).Ascending(a => a.ChapterId),
                new CreateIndexOptions { Name = "idx_course_assessments_course_chapter" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(CourseAssessments, new CreateIndexModel<CourseAssessment>(
                Builders<CourseAssessment>.IndexKeys.Ascending(a => a.CourseId).Ascending(a => a.IsArchived).Ascending(a => a.IsPublished),
                new CreateIndexOptions { Name = "idx_course_assessments_course_pub" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(CourseAssessmentAttempts, new CreateIndexModel<CourseAssessmentAttempt>(
                Builders<CourseAssessmentAttempt>.IndexKeys.Ascending(a => a.AttemptId),
                new CreateIndexOptions { Unique = true, Name = "idx_course_assessment_attempts_attemptId" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(CourseAssessmentAttempts, new CreateIndexModel<CourseAssessmentAttempt>(
                Builders<CourseAssessmentAttempt>.IndexKeys.Ascending(a => a.AssessmentId).Ascending(a => a.UserId),
                new CreateIndexOptions { Name = "idx_course_assessment_attempts_user" }), _logger, cancellationToken);
        }

        public IMongoCollection<Course> Courses => _database.GetCollection<Course>("courses");
        public IMongoCollection<CoursePracticeTestSession> PracticeTestSessions =>
            _database.GetCollection<CoursePracticeTestSession>("course_practice_tests");
        public IMongoCollection<CourseAssessment> CourseAssessments =>
            _database.GetCollection<CourseAssessment>("course_assessments");
        public IMongoCollection<CourseAssessmentAttempt> CourseAssessmentAttempts =>
            _database.GetCollection<CourseAssessmentAttempt>("course_assessment_attempts");
    }
}
