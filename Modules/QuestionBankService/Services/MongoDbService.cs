using ExamPlatform.BuildingBlocks.Persistence;
using MongoDB.Driver;
using QuestionBankService.Models;

namespace QuestionBankService.Services;

public class MongoDbService : IMongoIndexDefinitionProvider
{
    private readonly IMongoDatabase _database;
    private readonly ILogger<MongoDbService>? _logger;

    public string ModuleName => "QuestionBank";

    public MongoDbService(
        IConfiguration configuration,
        IMongoClient? mongoClient = null,
        ILogger<MongoDbService>? logger = null)
    {
        var connectionString = configuration["MongoDb:ConnectionString"] ?? "mongodb://localhost:27017";
        var databaseName = configuration["MongoDb:QuestionBankDatabase"] ?? "exam_questions_db";

        var client = mongoClient ?? new MongoClient(connectionString);
        _database = client.GetDatabase(databaseName);
        _logger = logger;
    }

    public async Task EnsureIndexesAsync(CancellationToken cancellationToken = default)
    {
        await MongoIndexHelper.EnsureIndexAsync(Questions, new CreateIndexModel<Question>(
            Builders<Question>.IndexKeys.Ascending(q => q.IsActive).Ascending(q => q.IsExamExclusive).Ascending(q => q.Status).Descending(q => q.CreatedAt),
            new CreateIndexOptions { Name = "idx_questions_bank_list" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Questions, new CreateIndexModel<Question>(
            Builders<Question>.IndexKeys
                .Ascending(q => q.IsDeleted)
                .Ascending(q => q.IsActive)
                .Ascending(q => q.IsExamExclusive)
                .Ascending(q => q.Status)
                .Descending(q => q.CreatedAt),
            new CreateIndexOptions { Name = "idx_questions_active_deleted_list" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Questions, new CreateIndexModel<Question>(
            Builders<Question>.IndexKeys
                .Ascending(q => q.SubtopicId)
                .Ascending(q => q.ChapterId)
                .Ascending(q => q.CourseId),
            new CreateIndexOptions { Sparse = true, Name = "idx_questions_extended_taxonomy" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Questions, new CreateIndexModel<Question>(
            Builders<Question>.IndexKeys.Ascending(q => q.CategoryId).Ascending(q => q.SubjectId).Ascending(q => q.TopicId),
            new CreateIndexOptions { Name = "idx_questions_cat_subj_topic" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Questions, new CreateIndexModel<Question>(
            Builders<Question>.IndexKeys.Ascending(q => q.SubjectId).Ascending(q => q.TopicId).Ascending(q => q.DifficultyId),
            new CreateIndexOptions { Name = "idx_questions_subject_topic_difficulty" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Questions, new CreateIndexModel<Question>(
            Builders<Question>.IndexKeys.Ascending(q => q.IsExamExclusive).Ascending(q => q.ExclusiveExamId),
            new CreateIndexOptions { Sparse = true, Name = "idx_questions_exclusive_exam" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Questions, new CreateIndexModel<Question>(
            Builders<Question>.IndexKeys.Ascending(q => q.CreatedBy).Descending(q => q.CreatedAt),
            new CreateIndexOptions { Name = "idx_questions_createdBy" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Questions, new CreateIndexModel<Question>(
            Builders<Question>.IndexKeys.Text(q => q.QuestionText),
            new CreateIndexOptions { Name = "idx_questions_text_search" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(QuestionVersions, new CreateIndexModel<QuestionVersion>(
            Builders<QuestionVersion>.IndexKeys.Ascending(v => v.OriginalQuestionId).Descending(v => v.VersionNumber),
            new CreateIndexOptions { Name = "idx_question_versions_orig" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Categories, new CreateIndexModel<Category>(
            Builders<Category>.IndexKeys.Ascending(c => c.Name),
            new CreateIndexOptions { Name = "idx_qb_categories_name" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Subjects, new CreateIndexModel<Subject>(
            Builders<Subject>.IndexKeys.Ascending(s => s.CategoryId).Ascending(s => s.Name),
            new CreateIndexOptions { Name = "idx_qb_subjects_cat_name" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Topics, new CreateIndexModel<Topic>(
            Builders<Topic>.IndexKeys.Ascending(t => t.SubjectId).Ascending(t => t.Name),
            new CreateIndexOptions { Name = "idx_qb_topics_subj_name" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Subtopics, new CreateIndexModel<Subtopic>(
            Builders<Subtopic>.IndexKeys.Ascending(st => st.TopicId).Ascending(st => st.Name),
            new CreateIndexOptions { Name = "idx_qb_subtopics_topic_name" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Chapters, new CreateIndexModel<Chapter>(
            Builders<Chapter>.IndexKeys.Ascending(ch => ch.SubjectId).Ascending(ch => ch.OrderIndex),
            new CreateIndexOptions { Name = "idx_qb_chapters_subj_order" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Questions, new CreateIndexModel<Question>(
            Builders<Question>.IndexKeys.Ascending(q => q.ContentHash),
            new CreateIndexOptions { Sparse = true, Name = "idx_questions_content_hash" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(Questions, new CreateIndexModel<Question>(
            Builders<Question>.IndexKeys.Ascending(q => q.ExamSeriesId).Ascending(q => q.Status),
            new CreateIndexOptions { Sparse = true, Name = "idx_questions_series_status" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(MetadataPartition, new CreateIndexModel<QuestionBankMetadataPartition>(
            Builders<QuestionBankMetadataPartition>.IndexKeys
                .Ascending(m => m.SubjectId)
                .Ascending(m => m.TopicId)
                .Ascending(m => m.SubtopicId)
                .Ascending(m => m.ChapterId)
                .Ascending(m => m.DifficultyId),
            new CreateIndexOptions { Name = "idx_qb_meta_taxonomy" }), _logger, cancellationToken);

        await MongoIndexHelper.EnsureIndexAsync(MetadataPartition, new CreateIndexModel<QuestionBankMetadataPartition>(
            Builders<QuestionBankMetadataPartition>.IndexKeys.Ascending(m => m.ContentHash),
            new CreateIndexOptions { Sparse = true, Name = "idx_qb_meta_hash" }), _logger, cancellationToken);
    }

    public IMongoCollection<Question> Questions => _database.GetCollection<Question>("questions");
    public IMongoCollection<QuestionBankMetadataPartition> MetadataPartition => _database.GetCollection<QuestionBankMetadataPartition>("question_bank_metadata");
    public IMongoCollection<QuestionTypePartitionDocument> McqPartition => _database.GetCollection<QuestionTypePartitionDocument>("question_bank_mcq");
    public IMongoCollection<QuestionTypePartitionDocument> MultiChoicePartition => _database.GetCollection<QuestionTypePartitionDocument>("question_bank_multiple_choice");
    public IMongoCollection<QuestionTypePartitionDocument> NumericalPartition => _database.GetCollection<QuestionTypePartitionDocument>("question_bank_numerical");
    public IMongoCollection<QuestionTypePartitionDocument> PassagePartition => _database.GetCollection<QuestionTypePartitionDocument>("question_bank_passage");
    public IMongoCollection<QuestionTypePartitionDocument> MatchingPartition => _database.GetCollection<QuestionTypePartitionDocument>("question_bank_matching");
    public IMongoCollection<QuestionVersion> QuestionVersions => _database.GetCollection<QuestionVersion>("question_versions");
    public IMongoCollection<Category> Categories => _database.GetCollection<Category>("categories");
    public IMongoCollection<Subject> Subjects => _database.GetCollection<Subject>("subjects");
    public IMongoCollection<Topic> Topics => _database.GetCollection<Topic>("topics");
    public IMongoCollection<Subtopic> Subtopics => _database.GetCollection<Subtopic>("subtopics");
    public IMongoCollection<Chapter> Chapters => _database.GetCollection<Chapter>("chapters");
    public IMongoCollection<Difficulty> Difficulties => _database.GetCollection<Difficulty>("difficulties");
    public IMongoCollection<QuestionBankService.Models.Tag> Tags => _database.GetCollection<QuestionBankService.Models.Tag>("tags");
}
