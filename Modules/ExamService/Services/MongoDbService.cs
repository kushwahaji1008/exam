using ExamPlatform.BuildingBlocks.Persistence;
using ExamService.Models;
using MongoDB.Driver;

namespace ExamService.Services;

public class MongoDbService : IMongoIndexDefinitionProvider
{
    private readonly IMongoDatabase _database;
    private readonly ILogger<MongoDbService>? _logger;

    public string ModuleName => "Examination";

    public MongoDbService(
        IConfiguration configuration,
        IMongoClient? mongoClient = null,
        ILogger<MongoDbService>? logger = null)
    {
        var connectionString = configuration["MongoDb:ConnectionString"] ?? "mongodb://localhost:27017";
        var databaseName = configuration["MongoDb:ExamDatabase"] ?? "exam_exams_db";

        var client = mongoClient ?? new MongoClient(connectionString);
        _database = client.GetDatabase(databaseName);
        _logger = logger;
    }

    public async Task EnsureIndexesAsync(CancellationToken cancellationToken = default)
    {
        await MongoIndexHelper.EnsureIndexAsync(Exams, new CreateIndexModel<Exam>(
            Builders<Exam>.IndexKeys.Ascending(e => e.ExamId),
            new CreateIndexOptions { Unique = true, Name = "idx_exams_examId_unique" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Exams, new CreateIndexModel<Exam>(
            Builders<Exam>.IndexKeys.Ascending(e => e.CreatedBy).Descending(e => e.CreatedAt),
            new CreateIndexOptions { Name = "idx_exams_createdBy" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Exams, new CreateIndexModel<Exam>(
            Builders<Exam>.IndexKeys.Ascending(e => e.Status).Descending(e => e.CreatedAt),
            new CreateIndexOptions { Name = "idx_exams_status_created" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Exams, new CreateIndexModel<Exam>(
            Builders<Exam>.IndexKeys.Ascending(e => e.Status).Ascending(e => e.ScheduledStartTime),
            new CreateIndexOptions { Name = "idx_exams_status_start" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Exams, new CreateIndexModel<Exam>(
            Builders<Exam>.IndexKeys.Ascending(e => e.ParentExamId).Ascending(e => e.Version),
            new CreateIndexOptions { Sparse = true, Name = "idx_exams_parent_version" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Exams, new CreateIndexModel<Exam>(
            Builders<Exam>.IndexKeys.Descending(e => e.CreatedAt),
            new CreateIndexOptions { Name = "idx_exams_createdAt_desc" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Exams, new CreateIndexModel<Exam>(
            Builders<Exam>.IndexKeys.Ascending(e => e.CourseId),
            new CreateIndexOptions { Sparse = true, Name = "idx_exams_courseId" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Exams, new CreateIndexModel<Exam>(
            Builders<Exam>.IndexKeys.Ascending(e => e.CreatedBy),
            new CreateIndexOptions { Name = "idx_exams_createdBy" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Exams, new CreateIndexModel<Exam>(
            Builders<Exam>.IndexKeys.Ascending(e => e.AllowedStudents),
            new CreateIndexOptions { Sparse = true, Name = "idx_exams_allowedStudents" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Exams, new CreateIndexModel<Exam>(
            Builders<Exam>.IndexKeys.Ascending(e => e.ExamSeriesId).Descending(e => e.CreatedAt),
            new CreateIndexOptions { Sparse = true, Name = "idx_exams_seriesId" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(ExamSeries, new CreateIndexModel<ExamSeries>(
            Builders<ExamSeries>.IndexKeys.Ascending(s => s.SeriesId),
            new CreateIndexOptions { Unique = true, Name = "idx_exam_series_id_unique" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(ExamSeries, new CreateIndexModel<ExamSeries>(
            Builders<ExamSeries>.IndexKeys.Ascending(s => s.IsPublished).Descending(s => s.CreatedAt),
            new CreateIndexOptions { Name = "idx_exam_series_published" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(ExamSeries, new CreateIndexModel<ExamSeries>(
            Builders<ExamSeries>.IndexKeys.Ascending(s => s.ExamIds),
            new CreateIndexOptions { Name = "idx_exam_series_examIds" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(ExamSeries, new CreateIndexModel<ExamSeries>(
            Builders<ExamSeries>.IndexKeys.Ascending(s => s.AssignedTeacherIds),
            new CreateIndexOptions { Name = "idx_exam_series_assignedTeachers" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(ExamSeries, new CreateIndexModel<ExamSeries>(
            Builders<ExamSeries>.IndexKeys.Ascending(s => s.IsArchived).Descending(s => s.CreatedAt),
            new CreateIndexOptions { Name = "idx_exam_series_archived" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(SeriesPracticeTestSessions, new CreateIndexModel<ExamSeriesPracticeSession>(
            Builders<ExamSeriesPracticeSession>.IndexKeys
                .Ascending(s => s.SeriesId)
                .Ascending(s => s.UserId)
                .Descending(s => s.StartedAtUtc),
            new CreateIndexOptions { Name = "idx_series_practice_user_started" }), _logger, cancellationToken);
    }

    public IMongoCollection<Exam> Exams => _database.GetCollection<Exam>("exams");
    public IMongoCollection<ExamSeries> ExamSeries => _database.GetCollection<ExamSeries>("exam_series");
    public IMongoCollection<ExamSeriesPracticeSession> SeriesPracticeTestSessions =>
        _database.GetCollection<ExamSeriesPracticeSession>("exam_series_practice_tests");
}
