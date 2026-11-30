using ExamPlatform.BuildingBlocks.Persistence;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using VideoClassesService.Models;

namespace VideoClassesService.Services
{
    public class MongoDbService : IMongoIndexDefinitionProvider
    {
        private readonly IMongoDatabase _database;
        private readonly ILogger<MongoDbService>? _logger;

        public string ModuleName => "VideoClassesService";

        public MongoDbService(
            IConfiguration configuration,
            IMongoClient? mongoClient = null,
            ILogger<MongoDbService>? logger = null)
        {
            var connectionString = configuration["MongoDb:ConnectionString"] ?? "mongodb://localhost:27017";
            var databaseName = configuration["MongoDb:VideoClassesDatabase"] ?? "exam_videos_db";

            var client = mongoClient ?? new MongoClient(connectionString);
            _database = client.GetDatabase(databaseName);
            _logger = logger;
        }

        public async Task EnsureIndexesAsync(CancellationToken cancellationToken = default)
        {
            await MongoIndexHelper.EnsureIndexAsync(Courses, new CreateIndexModel<Course>(
                Builders<Course>.IndexKeys.Ascending(c => c.InstructorId).Descending(c => c.CreatedAt),
                new CreateIndexOptions { Name = "idx_vc_courses_instructor" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(Courses, new CreateIndexModel<Course>(
                Builders<Course>.IndexKeys.Ascending(c => c.Status).Ascending(c => c.Category),
                new CreateIndexOptions { Name = "idx_vc_courses_status_category" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(Chapters, new CreateIndexModel<Chapter>(
                Builders<Chapter>.IndexKeys.Ascending(c => c.CourseId).Ascending(c => c.OrderIndex),
                new CreateIndexOptions { Name = "idx_vc_chapters_course" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(Lessons, new CreateIndexModel<Lesson>(
                Builders<Lesson>.IndexKeys.Ascending(l => l.ChapterId).Ascending(l => l.OrderIndex),
                new CreateIndexOptions { Name = "idx_vc_lessons_chapter" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(StudentProgress, new CreateIndexModel<StudentProgress>(
                Builders<StudentProgress>.IndexKeys.Ascending(p => p.StudentId).Ascending(p => p.CourseId),
                new CreateIndexOptions { Unique = true, Name = "idx_vc_progress_student_course_unique" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(Comments, new CreateIndexModel<VideoComment>(
                Builders<VideoComment>.IndexKeys.Ascending(c => c.LessonId).Descending(c => c.CreatedAt),
                new CreateIndexOptions { Name = "idx_vc_comments_lesson" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(LiveClasses, new CreateIndexModel<LiveClass>(
                Builders<LiveClass>.IndexKeys.Ascending(lc => lc.Status).Descending(lc => lc.ScheduledStartTime),
                new CreateIndexOptions { Name = "idx_vc_liveclasses_status_schedule" }), _logger, cancellationToken);

            await MongoIndexHelper.EnsureIndexAsync(LiveClassMessages, new CreateIndexModel<LiveClassChatRecord>(
                Builders<LiveClassChatRecord>.IndexKeys.Ascending(m => m.LiveClassId).Descending(m => m.Timestamp),
                new CreateIndexOptions { Name = "idx_vc_liveclass_messages" }), _logger, cancellationToken);
        }

        public IMongoCollection<Course> Courses => _database.GetCollection<Course>("courses");
        public IMongoCollection<Chapter> Chapters => _database.GetCollection<Chapter>("chapters");
        public IMongoCollection<Lesson> Lessons => _database.GetCollection<Lesson>("lessons");
        public IMongoCollection<StudentProgress> StudentProgress => _database.GetCollection<StudentProgress>("student_progress");
        public IMongoCollection<VideoComment> Comments => _database.GetCollection<VideoComment>("comments");
        public IMongoCollection<LiveClass> LiveClasses => _database.GetCollection<LiveClass>("live_classes");
        public IMongoCollection<LiveClassChatRecord> LiveClassMessages => _database.GetCollection<LiveClassChatRecord>("live_class_messages");
    }
}
