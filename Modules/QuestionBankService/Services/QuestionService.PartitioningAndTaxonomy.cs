using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MongoDB.Bson;
using MongoDB.Driver;
using QuestionBankService.Models;

namespace QuestionBankService.Services;

public partial class QuestionService
{
    public static string GetPartitionCollectionName(QuestionType type) => type switch
    {
        QuestionType.MCQ or QuestionType.TrueFalse => "question_bank_mcq",
        QuestionType.MultipleCorrect => "question_bank_multiple_choice",
        QuestionType.Numerical or QuestionType.FillInTheBlanks => "question_bank_numerical",
        QuestionType.PassageBased => "question_bank_passage",
        QuestionType.MatchFollowing or QuestionType.AssertionReason => "question_bank_matching",
        _ => "question_bank_mcq"
    };

    private IMongoCollection<QuestionTypePartitionDocument> GetTypePartitionCollection(QuestionType type) => type switch
    {
        QuestionType.MCQ or QuestionType.TrueFalse => _mongoDb.McqPartition,
        QuestionType.MultipleCorrect => _mongoDb.MultiChoicePartition,
        QuestionType.Numerical or QuestionType.FillInTheBlanks => _mongoDb.NumericalPartition,
        QuestionType.PassageBased => _mongoDb.PassagePartition,
        QuestionType.MatchFollowing or QuestionType.AssertionReason => _mongoDb.MatchingPartition,
        _ => _mongoDb.McqPartition
    };

    public static string ComputeContentHash(Question q)
    {
        var sb = new StringBuilder();
        sb.Append((int)q.Type).Append('|');
        sb.Append((q.QuestionText ?? string.Empty).Trim().ToLowerInvariant()).Append('|');
        sb.Append((q.Language ?? "en").Trim().ToLowerInvariant()).Append('|');
        if (q.Options != null)
        {
            foreach (var opt in q.Options.OrderBy(o => o.Text, StringComparer.OrdinalIgnoreCase))
                sb.Append((opt.Text ?? string.Empty).Trim().ToLowerInvariant()).Append('|');
        }
        if (q.MatchPairs != null)
        {
            foreach (var p in q.MatchPairs.OrderBy(x => x.LeftText, StringComparer.OrdinalIgnoreCase))
                sb.Append(p.LeftText.Trim().ToLowerInvariant()).Append('=').Append(p.RightText.Trim().ToLowerInvariant()).Append('|');
        }
        if (!string.IsNullOrWhiteSpace(q.AssertionText))
            sb.Append(q.AssertionText.Trim().ToLowerInvariant()).Append('|').Append((q.ReasonText ?? string.Empty).Trim().ToLowerInvariant());
        if (q.NumericalAnswer.HasValue)
            sb.Append(q.NumericalAnswer.Value.ToString("G", CultureInfo.InvariantCulture));

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public async Task SyncPartitionDocumentsAsync(
        IEnumerable<Question> questions,
        CancellationToken ct = default,
        bool isNewInsert = false)
    {
        var list = questions.Where(q => q != null && !string.IsNullOrWhiteSpace(q.Id)).ToList();
        if (list.Count == 0) return;

        var metaDocs = new List<QuestionBankMetadataPartition>(list.Count);
        var metaWrites = new List<WriteModel<QuestionBankMetadataPartition>>(list.Count);
        var payloadsByCollection = new Dictionary<IMongoCollection<QuestionTypePartitionDocument>, List<QuestionTypePartitionDocument>>();
        var byCollection = new Dictionary<IMongoCollection<QuestionTypePartitionDocument>, List<WriteModel<QuestionTypePartitionDocument>>>();

        foreach (var q in list)
        {
            q.ContentHash ??= ComputeContentHash(q);
            var partitionName = GetPartitionCollectionName(q.Type);

            var meta = new QuestionBankMetadataPartition
            {
                Id = q.Id,
                Type = q.Type,
                PartitionCollection = partitionName,
                CategoryId = q.CategoryId,
                SubjectId = q.SubjectId,
                TopicId = q.TopicId,
                SubtopicId = q.SubtopicId,
                ChapterId = q.ChapterId,
                ExamSeriesId = q.ExamSeriesId,
                CourseId = q.CourseId,
                DifficultyId = q.DifficultyId,
                Language = string.IsNullOrWhiteSpace(q.Language) ? "en" : q.Language.Trim(),
                DefaultMarks = q.DefaultMarks > 0 ? q.DefaultMarks : 1.0,
                DefaultNegativeMarks = Math.Max(0, q.DefaultNegativeMarks),
                ContentHash = q.ContentHash,
                Tags = q.Tags ?? new List<string>(),
                Status = q.Status,
                IsExamExclusive = q.IsExamExclusive,
                ExclusiveExamId = q.ExclusiveExamId,
                CreatedBy = q.CreatedBy,
                IsActive = q.IsActive,
                IsDeleted = q.IsDeleted,
                QuestionTextHi = q.QuestionTextHi,
                AvailableLanguages = QuestionService.GetAvailableLanguages(q),
                CreatedAt = q.CreatedAt
            };
            metaDocs.Add(meta);
            if (!isNewInsert)
            {
                metaWrites.Add(new ReplaceOneModel<QuestionBankMetadataPartition>(
                    Builders<QuestionBankMetadataPartition>.Filter.Eq(m => m.Id, q.Id),
                    meta) { IsUpsert = true });
            }

            var payload = new QuestionTypePartitionDocument
            {
                Id = q.Id,
                QuestionText = q.QuestionText,
                QuestionTextHi = q.QuestionTextHi,
                Instructions = q.Instructions,
                InstructionsHi = q.InstructionsHi,
                Type = q.Type,
                Options = q.Options ?? new List<QuestionOption>(),
                MatchPairs = q.MatchPairs ?? new List<MatchPair>(),
                AssertionText = q.AssertionText,
                AssertionTextHi = q.AssertionTextHi,
                ReasonText = q.ReasonText,
                ReasonTextHi = q.ReasonTextHi,
                NumericalAnswer = q.NumericalAnswer,
                NumericalTolerance = q.NumericalTolerance,
                NumericalUnit = q.NumericalUnit,
                PassageId = q.PassageId,
                PassageText = q.PassageText,
                PassageTextHi = q.PassageTextHi,
                CodeSnippet = q.CodeSnippet,
                ImageUrl = q.ImageUrl,
                UpdatedAt = DateTime.UtcNow
            };
            var targetCol = GetTypePartitionCollection(q.Type);
            if (!payloadsByCollection.TryGetValue(targetCol, out var docList))
            {
                docList = new List<QuestionTypePartitionDocument>();
                payloadsByCollection[targetCol] = docList;
            }
            docList.Add(payload);

            if (!isNewInsert)
            {
                if (!byCollection.TryGetValue(targetCol, out var ops))
                {
                    ops = new List<WriteModel<QuestionTypePartitionDocument>>();
                    byCollection[targetCol] = ops;
                }
                ops.Add(new ReplaceOneModel<QuestionTypePartitionDocument>(
                    Builders<QuestionTypePartitionDocument>.Filter.Eq(d => d.Id, q.Id),
                    payload) { IsUpsert = true });
            }
        }

        if (isNewInsert)
        {
            var metaCol = _mongoDb.MetadataPartition.WithWriteConcern(WriteConcern.W1);
            var metaTask = Task.Run(async () =>
            {
                foreach (var chunk in metaDocs.Chunk(MongoBatchChunkSize))
                {
                    try
                    {
                        await metaCol.InsertManyAsync(chunk, new InsertManyOptions { IsOrdered = false }, ct);
                    }
                    catch (MongoBulkWriteException)
                    {
                        var upsertChunk = chunk.Select(m => new ReplaceOneModel<QuestionBankMetadataPartition>(
                            Builders<QuestionBankMetadataPartition>.Filter.Eq(x => x.Id, m.Id), m) { IsUpsert = true });
                        await metaCol.BulkWriteAsync(upsertChunk, new BulkWriteOptions { IsOrdered = false }, ct);
                    }
                }
            }, ct);

            var payloadTask = Task.Run(async () =>
            {
                foreach (var kvp in payloadsByCollection)
                {
                    var typeCol = kvp.Key.WithWriteConcern(WriteConcern.W1);
                    foreach (var chunk in kvp.Value.Chunk(MongoBatchChunkSize))
                    {
                        try
                        {
                            await typeCol.InsertManyAsync(chunk, new InsertManyOptions { IsOrdered = false }, ct);
                        }
                        catch (MongoBulkWriteException)
                        {
                            var upsertChunk = chunk.Select(d => new ReplaceOneModel<QuestionTypePartitionDocument>(
                                Builders<QuestionTypePartitionDocument>.Filter.Eq(x => x.Id, d.Id), d) { IsUpsert = true });
                            await typeCol.BulkWriteAsync(upsertChunk, new BulkWriteOptions { IsOrdered = false }, ct);
                        }
                    }
                }
            }, ct);

            await Task.WhenAll(metaTask, payloadTask);
            return;
        }

        foreach (var chunk in metaWrites.Chunk(MongoBatchChunkSize))
        {
            await _mongoDb.MetadataPartition.BulkWriteAsync(chunk, new BulkWriteOptions { IsOrdered = false }, ct);
        }
        foreach (var kvp in byCollection)
        {
            foreach (var chunk in kvp.Value.Chunk(MongoBatchChunkSize))
            {
                await kvp.Key.BulkWriteAsync(chunk, new BulkWriteOptions { IsOrdered = false }, ct);
            }
        }
    }

    public async Task<(bool IsDuplicate, List<string> MatchingQuestionIds, string ContentHash)> CheckDuplicateQuestionAsync(
        Question candidate,
        CancellationToken ct = default)
    {
        var hash = ComputeContentHash(candidate);
        var matches = await _mongoDb.Questions
            .Find(q => q.IsActive && q.ContentHash == hash && q.Id != candidate.Id)
            .Project(q => q.Id)
            .Limit(10)
            .ToListAsync(ct);

        if (matches.Count == 0 && !string.IsNullOrWhiteSpace(candidate.QuestionText))
        {
            var exactTextRegex = new BsonRegularExpression($"^{Regex.Escape(candidate.QuestionText.Trim())}$", "i");
            var fb = Builders<Question>.Filter;
            var filters = new List<FilterDefinition<Question>>
            {
                fb.Eq(q => q.IsActive, true),
                fb.Regex(q => q.QuestionText, exactTextRegex)
            };
            if (!string.IsNullOrWhiteSpace(candidate.Id))
                filters.Add(fb.Ne(q => q.Id, candidate.Id));

            matches = await _mongoDb.Questions
                .Find(fb.And(filters))
                .Project(q => q.Id)
                .Limit(10)
                .ToListAsync(ct);
        }

        return (matches.Count > 0, matches, hash);
    }

    public async Task<(List<Question> Items, long TotalCount, int Page, int PageSize)> GetQuestionsPagedAsync(
        string? categoryId = null,
        string? difficultyId = null,
        string? subjectId = null,
        string? topicId = null,
        string? subtopicId = null,
        string? chapterId = null,
        string? examSeriesId = null,
        string? courseId = null,
        string? language = null,
        QuestionStatus? status = null,
        QuestionType? type = null,
        string? search = null,
        bool includeArchived = false,
        int page = 1,
        int pageSize = 25,
        string? ownerFilterUserId = null,
        CancellationToken ct = default)
    {
        var fb = Builders<Question>.Filter;
        var filters = new List<FilterDefinition<Question>>();

        if (!includeArchived)
        {
            filters.Add(fb.Eq(q => q.IsActive, true));
            filters.Add(fb.Ne(q => q.IsDeleted, true));
        }
        filters.Add(fb.Ne(q => q.IsExamExclusive, true));
        if (!string.IsNullOrWhiteSpace(ownerFilterUserId))
        {
            filters.Add(fb.Or(
                fb.Eq(q => q.CreatedBy, ownerFilterUserId),
                fb.Eq(q => q.Status, QuestionStatus.Published)));
        }
        if (!string.IsNullOrWhiteSpace(categoryId)) filters.Add(fb.Eq(q => q.CategoryId, categoryId));
        if (!string.IsNullOrWhiteSpace(difficultyId)) filters.Add(fb.Eq(q => q.DifficultyId, difficultyId));
        if (!string.IsNullOrWhiteSpace(subjectId)) filters.Add(fb.Eq(q => q.SubjectId, subjectId));
        if (!string.IsNullOrWhiteSpace(topicId)) filters.Add(fb.Eq(q => q.TopicId, topicId));
        if (!string.IsNullOrWhiteSpace(subtopicId)) filters.Add(fb.Eq(q => q.SubtopicId, subtopicId));
        if (!string.IsNullOrWhiteSpace(chapterId)) filters.Add(fb.Eq(q => q.ChapterId, chapterId));
        if (!string.IsNullOrWhiteSpace(examSeriesId)) filters.Add(fb.Eq(q => q.ExamSeriesId, examSeriesId));
        if (!string.IsNullOrWhiteSpace(courseId)) filters.Add(fb.Eq(q => q.CourseId, courseId));
        if (!string.IsNullOrWhiteSpace(language)) filters.Add(fb.Eq(q => q.Language, language.Trim()));
        if (status.HasValue) filters.Add(fb.Eq(q => q.Status, status.Value));
        if (type.HasValue) filters.Add(fb.Eq(q => q.Type, type.Value));
        if (!string.IsNullOrWhiteSpace(search))
        {
            var escaped = Regex.Escape(search.Trim());
            filters.Add(fb.Regex(q => q.QuestionText, new BsonRegularExpression(escaped, "i")));
        }

        var filter = filters.Count > 0 ? fb.And(filters) : fb.Empty;
        int safePage = Math.Max(1, page);
        int safeSize = Math.Clamp(pageSize, 1, 100);

        var countTask = _mongoDb.Questions.CountDocumentsAsync(filter, cancellationToken: ct);
        var itemsTask = _mongoDb.Questions
            .Find(filter)
            .SortByDescending(q => q.CreatedAt)
            .Skip((safePage - 1) * safeSize)
            .Limit(safeSize)
            .ToListAsync(ct);

        await Task.WhenAll(countTask, itemsTask);
        return (await itemsTask, await countTask, safePage, safeSize);
    }

    public async Task<object> GetPartitionStatisticsAsync(CancellationToken ct = default)
    {
        var metaCountTask = _mongoDb.MetadataPartition.CountDocumentsAsync(FilterDefinition<QuestionBankMetadataPartition>.Empty, cancellationToken: ct);
        var mcqTask = _mongoDb.McqPartition.CountDocumentsAsync(FilterDefinition<QuestionTypePartitionDocument>.Empty, cancellationToken: ct);
        var multiTask = _mongoDb.MultiChoicePartition.CountDocumentsAsync(FilterDefinition<QuestionTypePartitionDocument>.Empty, cancellationToken: ct);
        var numTask = _mongoDb.NumericalPartition.CountDocumentsAsync(FilterDefinition<QuestionTypePartitionDocument>.Empty, cancellationToken: ct);
        var passTask = _mongoDb.PassagePartition.CountDocumentsAsync(FilterDefinition<QuestionTypePartitionDocument>.Empty, cancellationToken: ct);
        var matchTask = _mongoDb.MatchingPartition.CountDocumentsAsync(FilterDefinition<QuestionTypePartitionDocument>.Empty, cancellationToken: ct);

        await Task.WhenAll(metaCountTask, mcqTask, multiTask, numTask, passTask, matchTask);
        var metaCount = await metaCountTask;
        return new
        {
            shardKey = "{ SubjectId: \"hashed\" }",
            metadataTotal = metaCount,
            partitions = new
            {
                question_bank_metadata = metaCount,
                question_bank_mcq = await mcqTask,
                question_bank_multiple_choice = await multiTask,
                question_bank_numerical = await numTask,
                question_bank_passage = await passTask,
                question_bank_matching = await matchTask
            }
        };
    }

    // Subtopics CRUD
    public async Task<List<Subtopic>> GetSubtopicsAsync(string? topicId = null)
    {
        var filter = string.IsNullOrWhiteSpace(topicId)
            ? Builders<Subtopic>.Filter.Empty
            : Builders<Subtopic>.Filter.Eq(s => s.TopicId, topicId);
        return await _mongoDb.Subtopics.Find(filter).SortBy(s => s.Name).ToListAsync();
    }

    public async Task<Subtopic> CreateSubtopicAsync(Subtopic subtopic)
    {
        subtopic.Id = string.IsNullOrWhiteSpace(subtopic.Id) ? Guid.NewGuid().ToString() : subtopic.Id;
        subtopic.CreatedAt = DateTime.UtcNow;
        await _mongoDb.Subtopics.InsertOneAsync(subtopic);
        return subtopic;
    }

    public async Task<bool> DeleteSubtopicAsync(string id)
    {
        var res = await _mongoDb.Subtopics.DeleteOneAsync(s => s.Id == id);
        return res.DeletedCount > 0;
    }

    // Chapters CRUD
    public async Task<List<Chapter>> GetChaptersAsync(string? subjectId = null, string? topicId = null)
    {
        var fb = Builders<Chapter>.Filter;
        var filters = new List<FilterDefinition<Chapter>>();
        if (!string.IsNullOrWhiteSpace(subjectId)) filters.Add(fb.Eq(c => c.SubjectId, subjectId));
        if (!string.IsNullOrWhiteSpace(topicId)) filters.Add(fb.Eq(c => c.TopicId, topicId));
        var f = filters.Count > 0 ? fb.And(filters) : fb.Empty;
        return await _mongoDb.Chapters.Find(f).SortBy(c => c.OrderIndex).ThenBy(c => c.Name).ToListAsync();
    }

    public async Task<Chapter> CreateChapterAsync(Chapter chapter)
    {
        chapter.Id = string.IsNullOrWhiteSpace(chapter.Id) ? Guid.NewGuid().ToString() : chapter.Id;
        chapter.CreatedAt = DateTime.UtcNow;
        await _mongoDb.Chapters.InsertOneAsync(chapter);
        return chapter;
    }

    public async Task<bool> DeleteChapterAsync(string id)
    {
        var res = await _mongoDb.Chapters.DeleteOneAsync(c => c.Id == id);
        return res.DeletedCount > 0;
    }
}
