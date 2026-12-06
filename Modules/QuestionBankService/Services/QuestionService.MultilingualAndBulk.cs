using System.Text;
using System.Text.Json;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Common;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using Microsoft.EntityFrameworkCore;
using MongoDB.Driver;
using QuestionBankService.Domain;
using QuestionBankService.Models;

namespace QuestionBankService.Services;

public sealed record LocalizedQuestionView(
    string ResolvedLanguage,
    bool TranslationUnavailable,
    string QuestionText,
    string? Instructions,
    string? Explanation,
    string? PassageText,
    string? AssertionText,
    string? ReasonText,
    List<LocalizedOptionView> Options,
    List<LocalizedMatchPairView> MatchPairs);

public sealed record LocalizedOptionView(string Id, string Text, string? ImageUrl);

public sealed record LocalizedMatchPairView(string Id, string LeftText, string RightText);

public partial class QuestionService
{
    public const int MaxBulkUploadRows = 5000;
    private const int MongoBatchChunkSize = 1000;

    public static List<string> GetAvailableLanguages(Question q)
    {
        var langs = new List<string>(2);
        var hasEn = !string.IsNullOrWhiteSpace(q.QuestionText)
            || (q.Translations != null && q.Translations.TryGetValue(LanguageNormalizer.English, out var en) && !string.IsNullOrWhiteSpace(en.QuestionText));
        var hasHi = !string.IsNullOrWhiteSpace(q.QuestionTextHi)
            || (q.Translations != null && q.Translations.TryGetValue(LanguageNormalizer.Hindi, out var hi) && !string.IsNullOrWhiteSpace(hi.QuestionText));

        if (hasEn) langs.Add(LanguageNormalizer.English);
        if (hasHi) langs.Add(LanguageNormalizer.Hindi);
        if (langs.Count == 0)
            langs.Add(LanguageNormalizer.Normalize(q.Language));
        return langs;
    }

    public static void NormalizeBilingualQuestion(Question q)
    {
        q.Translations ??= new Dictionary<string, QuestionTranslationContent>(StringComparer.OrdinalIgnoreCase);

        if (q.Translations.TryGetValue(LanguageNormalizer.English, out var enDict))
        {
            if (string.IsNullOrWhiteSpace(q.QuestionText) && !string.IsNullOrWhiteSpace(enDict.QuestionText))
                q.QuestionText = enDict.QuestionText.Trim();
            if (string.IsNullOrWhiteSpace(q.Instructions) && !string.IsNullOrWhiteSpace(enDict.Instructions))
                q.Instructions = enDict.Instructions.Trim();
            if (string.IsNullOrWhiteSpace(q.Explanation) && !string.IsNullOrWhiteSpace(enDict.Explanation))
                q.Explanation = enDict.Explanation.Trim();
            if (string.IsNullOrWhiteSpace(q.PassageText) && !string.IsNullOrWhiteSpace(enDict.PassageText))
                q.PassageText = enDict.PassageText.Trim();
            if (string.IsNullOrWhiteSpace(q.AssertionText) && !string.IsNullOrWhiteSpace(enDict.AssertionText))
                q.AssertionText = enDict.AssertionText.Trim();
            if (string.IsNullOrWhiteSpace(q.ReasonText) && !string.IsNullOrWhiteSpace(enDict.ReasonText))
                q.ReasonText = enDict.ReasonText.Trim();
        }

        if (q.Translations.TryGetValue(LanguageNormalizer.Hindi, out var hiDict))
        {
            if (string.IsNullOrWhiteSpace(q.QuestionTextHi) && !string.IsNullOrWhiteSpace(hiDict.QuestionText))
                q.QuestionTextHi = hiDict.QuestionText.Trim();
            if (string.IsNullOrWhiteSpace(q.InstructionsHi) && !string.IsNullOrWhiteSpace(hiDict.Instructions))
                q.InstructionsHi = hiDict.Instructions.Trim();
            if (string.IsNullOrWhiteSpace(q.ExplanationHi) && !string.IsNullOrWhiteSpace(hiDict.Explanation))
                q.ExplanationHi = hiDict.Explanation.Trim();
            if (string.IsNullOrWhiteSpace(q.PassageTextHi) && !string.IsNullOrWhiteSpace(hiDict.PassageText))
                q.PassageTextHi = hiDict.PassageText.Trim();
            if (string.IsNullOrWhiteSpace(q.AssertionTextHi) && !string.IsNullOrWhiteSpace(hiDict.AssertionText))
                q.AssertionTextHi = hiDict.AssertionText.Trim();
            if (string.IsNullOrWhiteSpace(q.ReasonTextHi) && !string.IsNullOrWhiteSpace(hiDict.ReasonText))
                q.ReasonTextHi = hiDict.ReasonText.Trim();
        }

        // If question was authored Hindi-only without English text, preserve non-empty QuestionText for compatibility
        if (string.IsNullOrWhiteSpace(q.QuestionText) && !string.IsNullOrWhiteSpace(q.QuestionTextHi))
        {
            q.QuestionText = q.QuestionTextHi.Trim();
            q.Language = LanguageNormalizer.Hindi;
        }
        else
        {
            q.Language = LanguageNormalizer.Normalize(q.Language);
        }

        if (!string.IsNullOrWhiteSpace(q.QuestionText))
        {
            q.Translations[LanguageNormalizer.English] = new QuestionTranslationContent
            {
                QuestionText = q.QuestionText.Trim(),
                Instructions = q.Instructions?.Trim(),
                Explanation = q.Explanation?.Trim(),
                PassageText = q.PassageText?.Trim(),
                AssertionText = q.AssertionText?.Trim(),
                ReasonText = q.ReasonText?.Trim()
            };
        }

        if (!string.IsNullOrWhiteSpace(q.QuestionTextHi))
        {
            q.Translations[LanguageNormalizer.Hindi] = new QuestionTranslationContent
            {
                QuestionText = q.QuestionTextHi.Trim(),
                Instructions = q.InstructionsHi?.Trim(),
                Explanation = q.ExplanationHi?.Trim(),
                PassageText = q.PassageTextHi?.Trim(),
                AssertionText = q.AssertionTextHi?.Trim(),
                ReasonText = q.ReasonTextHi?.Trim()
            };
        }

        if (q.Options != null)
        {
            foreach (var opt in q.Options)
            {
                opt.Id = string.IsNullOrWhiteSpace(opt.Id) ? Guid.NewGuid().ToString() : opt.Id;
                opt.Translations ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                if (string.IsNullOrWhiteSpace(opt.TextHi) && opt.Translations.TryGetValue(LanguageNormalizer.Hindi, out var hiOpt))
                    opt.TextHi = hiOpt?.Trim();
                if (string.IsNullOrWhiteSpace(opt.Text) && opt.Translations.TryGetValue(LanguageNormalizer.English, out var enOpt))
                    opt.Text = enOpt?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(opt.Text) && !string.IsNullOrWhiteSpace(opt.TextHi))
                    opt.Text = opt.TextHi.Trim();

                if (!string.IsNullOrWhiteSpace(opt.Text))
                    opt.Translations[LanguageNormalizer.English] = opt.Text.Trim();
                if (!string.IsNullOrWhiteSpace(opt.TextHi))
                    opt.Translations[LanguageNormalizer.Hindi] = opt.TextHi.Trim();
            }
        }
    }

    public static LocalizedQuestionView ResolveLocalizedContent(Question q, string? requestedLanguage)
    {
        var reqLang = LanguageNormalizer.Normalize(requestedLanguage);
        var hasHindi = !string.IsNullOrWhiteSpace(q.QuestionTextHi)
            || (q.Translations != null && q.Translations.TryGetValue(LanguageNormalizer.Hindi, out var hiT) && !string.IsNullOrWhiteSpace(hiT.QuestionText));
        var hasEnglish = !string.IsNullOrWhiteSpace(q.QuestionText);

        var useHindi = reqLang == LanguageNormalizer.Hindi && hasHindi;
        var translationUnavailable = (reqLang == LanguageNormalizer.Hindi && !hasHindi)
            || (reqLang == LanguageNormalizer.English && !hasEnglish && hasHindi);
        var resolvedLang = useHindi ? LanguageNormalizer.Hindi : (hasEnglish ? LanguageNormalizer.English : LanguageNormalizer.Hindi);

        string Pick(string? hi, string? en)
        {
            if (resolvedLang == LanguageNormalizer.Hindi)
                return !string.IsNullOrWhiteSpace(hi) ? hi.Trim() : (en?.Trim() ?? string.Empty);
            return !string.IsNullOrWhiteSpace(en) ? en.Trim() : (hi?.Trim() ?? string.Empty);
        }

        string? PickNullable(string? hi, string? en)
        {
            var val = resolvedLang == LanguageNormalizer.Hindi ? (hi ?? en) : (en ?? hi);
            return string.IsNullOrWhiteSpace(val) ? null : val.Trim();
        }

        var opts = (q.Options ?? new List<QuestionOption>())
            .Select(o =>
            {
                o.Translations ??= new Dictionary<string, string>();
                var hiVal = o.TextHi ?? (o.Translations.TryGetValue(LanguageNormalizer.Hindi, out var tHi) ? tHi : null);
                var enVal = o.Text;
                return new LocalizedOptionView(o.Id, Pick(hiVal, enVal), o.ImageUrl);
            })
            .ToList();

        var pairs = (q.MatchPairs ?? new List<MatchPair>())
            .Select(p => new LocalizedMatchPairView(
                p.Id,
                Pick(p.LeftTextHi, p.LeftText),
                Pick(p.RightTextHi, p.RightText)))
            .ToList();

        return new LocalizedQuestionView(
            resolvedLang,
            translationUnavailable,
            Pick(q.QuestionTextHi, q.QuestionText),
            PickNullable(q.InstructionsHi, q.Instructions),
            PickNullable(q.ExplanationHi, q.Explanation),
            PickNullable(q.PassageTextHi, q.PassageText),
            PickNullable(q.AssertionTextHi, q.AssertionText),
            PickNullable(q.ReasonTextHi, q.ReasonText),
            opts,
            pairs);
    }

    public async Task<BulkQuestionImportResult> ImportQuestionsFromSpreadsheetAsync(
        byte[] fileBytes,
        string fileName,
        string createdBy,
        bool dryRun = false,
        bool skipInvalidRows = true,
        string? defaultCategoryId = null,
        string? defaultSubjectId = null,
        string? defaultTopicId = null,
        QuestionStatus? defaultStatus = null,
        string? existingJobId = null)
    {
        List<List<string>> rows;
        try
        {
            rows = QuestionSpreadsheetReader.ParseSpreadsheetRows(fileBytes, fileName, ParseCsvRecords);
        }
        catch (Exception ex)
        {
            return new BulkQuestionImportResult
            {
                DryRun = dryRun,
                JobId = existingJobId,
                FailedCount = 1,
                Message = ex.Message,
                Errors = new List<CsvImportErrorDto> { new() { RowNumber = 1, Error = ex.Message, Severity = "Error" } }
            };
        }

        var (result, _, _) = await ImportParsedRowsInternalAsync(
            rows,
            fileName,
            createdBy,
            dryRun,
            skipInvalidRows,
            defaultCategoryId,
            defaultSubjectId,
            defaultTopicId,
            defaultStatus,
            isExamExclusive: false,
            exclusiveExamId: null,
            defaultSectionTitle: "Section 1",
            jobId: existingJobId);

        if (_cache != null && !string.IsNullOrWhiteSpace(result.JobId) && !string.IsNullOrWhiteSpace(result.ErrorReportCsv))
        {
            await _cache.SetAsync($"qbank:import-errors:{result.JobId}", result.ErrorReportCsv, TimeSpan.FromHours(12));
        }

        return result;
    }

    public async Task<string?> EnqueueSpreadsheetImportJobAsync(
        byte[] fileBytes,
        string fileName,
        string createdBy,
        bool dryRun,
        bool skipInvalidRows,
        string? defaultCategoryId,
        string? defaultSubjectId,
        string? defaultTopicId,
        QuestionStatus? defaultStatus)
    {
        if (_backgroundJobQueue == null)
            return null;

        var payload = JsonSerializer.Serialize(new AsyncSpreadsheetImportJobPayload(
            Convert.ToBase64String(fileBytes),
            fileName,
            createdBy,
            dryRun,
            skipInvalidRows,
            defaultCategoryId,
            defaultSubjectId,
            defaultTopicId,
            defaultStatus));

        return await _backgroundJobQueue.EnqueueAsync(
            BackgroundJobTypes.QuestionBankCsvImport,
            payload,
            correlationId: createdBy);
    }

    public async Task<string?> GetImportErrorReportCsvAsync(string jobId, CancellationToken ct = default)
    {
        if (_cache == null || string.IsNullOrWhiteSpace(jobId)) return null;
        return await _cache.GetAsync<string>($"qbank:import-errors:{jobId}", ct);
    }

    public sealed record AsyncSpreadsheetImportJobPayload(
        string FileBase64,
        string FileName,
        string CreatedBy,
        bool DryRun,
        bool SkipInvalidRows,
        string? DefaultCategoryId,
        string? DefaultSubjectId,
        string? DefaultTopicId,
        QuestionStatus? DefaultStatus);

    public async Task<AdminQuestionDeleteResult> PreviewAdminDeleteAsync(
        AdminQuestionDeletePreviewRequest request,
        CancellationToken ct = default)
    {
        var filter = BuildAdminDeleteFilter(request);
        var countTask = _mongoDb.Questions.CountDocumentsAsync(filter, cancellationToken: ct);
        var sampleTask = _mongoDb.Questions
            .Find(filter)
            .Project(q => q.Id)
            .Limit(20)
            .ToListAsync(ct);
        var namesTask = ResolveTaxonomyNamesAsync(request, ct);

        await Task.WhenAll(countTask, sampleTask, namesTask);

        int totalAffected = (int)Math.Min(int.MaxValue, await countTask);
        var sampleIds = await sampleTask;
        var (catName, subName, topName, subtopName) = await namesTask;

        return new AdminQuestionDeleteResult
        {
            ScopeDescription = BuildScopeLabel(request, catName, subName, topName, subtopName),
            CategoryName = catName,
            SubjectName = subName,
            TopicName = topName,
            SubtopicName = subtopName,
            TotalAffected = totalAffected,
            SoftArchivedCount = totalAffected,
            PreservedHistoricalCount = totalAffected,
            SampleQuestionIds = sampleIds,
            Message = totalAffected == 0
                ? "No active questions match the selected filter."
                : $"{totalAffected} active question(s) match and will be safely soft-archived (historical exam records & response sheets remain intact)."
        };
    }

    public async Task<(bool Success, AdminQuestionDeleteResult Result)> ExecuteAdminDeleteAsync(
        AdminQuestionDeleteExecuteRequest request,
        string adminUserId,
        CancellationToken ct = default)
    {
        var filter = BuildAdminDeleteFilter(request);
        var namesTask = ResolveTaxonomyNamesAsync(request, ct);

        if (!request.ConfirmDeletion)
        {
            var count = (int)Math.Min(int.MaxValue, await _mongoDb.Questions.CountDocumentsAsync(filter, cancellationToken: ct));
            var (catN, subN, topN, subtopN) = await namesTask;
            var previewScopeDesc = BuildScopeLabel(request, catN, subN, topN, subtopN);
            return (false, new AdminQuestionDeleteResult
            {
                ScopeDescription = previewScopeDesc,
                CategoryName = catN,
                SubjectName = subN,
                TopicName = topN,
                SubtopicName = subtopN,
                TotalAffected = count,
                Message = "Explicit confirmation (confirmDeletion = true) is required before bulk deleting questions."
            });
        }

        var matchedIds = await _mongoDb.Questions
            .Find(filter)
            .Project(q => q.Id)
            .ToListAsync(ct);
        var (catName, subName, topName, subtopName) = await namesTask;
        var scopeDesc = BuildScopeLabel(request, catName, subName, topName, subtopName);

        if (matchedIds.Count == 0)
        {
            return (true, new AdminQuestionDeleteResult
            {
                ScopeDescription = scopeDesc,
                CategoryName = catName,
                SubjectName = subName,
                TopicName = topName,
                SubtopicName = subtopName,
                TotalAffected = 0,
                Message = "No matching active questions found."
            });
        }

        var now = DateTime.UtcNow;
        var ids = matchedIds;

        foreach (var batchIds in ids.Chunk(MongoBatchChunkSize))
        {
            var batchFilter = Builders<Question>.Filter.In(q => q.Id, batchIds);
            var update = Builders<Question>.Update
                .Set(q => q.IsActive, false)
                .Set(q => q.IsDeleted, true)
                .Set(q => q.Status, QuestionStatus.Archived)
                .Set(q => q.DeletedAt, now)
                .Set(q => q.DeletedBy, adminUserId)
                .Set(q => q.UpdatedBy, adminUserId)
                .Set(q => q.UpdatedAt, now);
            await _mongoDb.Questions.UpdateManyAsync(batchFilter, update, cancellationToken: ct);
        }

        foreach (var batchIds in ids.Chunk(MongoBatchChunkSize))
        {
            var metaFilter = Builders<QuestionBankMetadataPartition>.Filter.In(m => m.Id, batchIds);
            var metaUpdate = Builders<QuestionBankMetadataPartition>.Update
                .Set(m => m.IsActive, false)
                .Set(m => m.IsDeleted, true)
                .Set(m => m.Status, QuestionStatus.Archived);
            await _mongoDb.MetadataPartition.UpdateManyAsync(metaFilter, metaUpdate, cancellationToken: ct);
        }
        await InvalidateQuestionBundleCacheAsync();

        if (_relationalDbFactory != null)
        {
            await using var db = await _relationalDbFactory.CreateDbContextAsync(ct);
            db.AuditEvents.Add(new SqlAuditEvent
            {
                UserId = adminUserId,
                Action = "AdminQuestionBulkSoftDelete",
                ResourceType = "QuestionBank",
                ResourceId = ids.FirstOrDefault() ?? scopeDesc,
                MetadataJson = JsonSerializer.Serialize(new
                {
                    scopeDesc,
                    request.CategoryId,
                    request.SubjectId,
                    request.TopicId,
                    request.SubtopicId,
                    softArchivedCount = ids.Count,
                    reason = request.Reason
                }),
                CreatedAtUtc = now
            });
            await db.SaveChangesAsync(ct);
        }

        return (true, new AdminQuestionDeleteResult
        {
            ScopeDescription = scopeDesc,
            CategoryName = catName,
            SubjectName = subName,
            TopicName = topName,
            SubtopicName = subtopName,
            TotalAffected = ids.Count,
            SoftArchivedCount = ids.Count,
            PreservedHistoricalCount = ids.Count,
            SampleQuestionIds = ids.Take(20).ToList(),
            Message = $"Safely soft-archived {ids.Count} question(s) under {scopeDesc}. Historical exam records and response sheets remain intact."
        });
    }

    private static FilterDefinition<Question> BuildAdminDeleteFilter(AdminQuestionDeletePreviewRequest req)
    {
        var fb = Builders<Question>.Filter;
        var filters = new List<FilterDefinition<Question>>
        {
            fb.Ne(q => q.IsDeleted, true)
        };

        var scopeFilters = new List<FilterDefinition<Question>>();
        if (!string.IsNullOrWhiteSpace(req.QuestionId))
            scopeFilters.Add(fb.Eq(q => q.Id, req.QuestionId.Trim()));
        if (req.QuestionIds != null && req.QuestionIds.Count > 0)
            scopeFilters.Add(fb.In(q => q.Id, req.QuestionIds.Where(x => !string.IsNullOrWhiteSpace(x))));

        if (scopeFilters.Count > 0)
        {
            filters.Add(fb.Or(scopeFilters));
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(req.CategoryId))
                filters.Add(fb.Eq(q => q.CategoryId, req.CategoryId.Trim()));
            if (!string.IsNullOrWhiteSpace(req.SubjectId))
                filters.Add(fb.Eq(q => q.SubjectId, req.SubjectId.Trim()));
            if (!string.IsNullOrWhiteSpace(req.TopicId))
                filters.Add(fb.Eq(q => q.TopicId, req.TopicId.Trim()));
            if (!string.IsNullOrWhiteSpace(req.SubtopicId))
                filters.Add(fb.Eq(q => q.SubtopicId, req.SubtopicId.Trim()));

            if (filters.Count == 1)
                throw new InvalidOperationException("Specify at least one deletion filter (QuestionId, CategoryId, SubjectId, TopicId, or SubtopicId).");
        }

        return fb.And(filters);
    }

    private async Task<(string? CategoryName, string? SubjectName, string? TopicName, string? SubtopicName)> ResolveTaxonomyNamesAsync(
        AdminQuestionDeletePreviewRequest req,
        CancellationToken ct)
    {
        string? cat = null, sub = null, top = null, subtop = null;
        if (!string.IsNullOrWhiteSpace(req.CategoryId))
            cat = (await _mongoDb.Categories.Find(c => c.Id == req.CategoryId).FirstOrDefaultAsync(ct))?.Name ?? req.CategoryId;
        if (!string.IsNullOrWhiteSpace(req.SubjectId))
            sub = (await _mongoDb.Subjects.Find(s => s.Id == req.SubjectId).FirstOrDefaultAsync(ct))?.Name ?? req.SubjectId;
        if (!string.IsNullOrWhiteSpace(req.TopicId))
            top = (await _mongoDb.Topics.Find(t => t.Id == req.TopicId).FirstOrDefaultAsync(ct))?.Name ?? req.TopicId;
        if (!string.IsNullOrWhiteSpace(req.SubtopicId))
            subtop = (await _mongoDb.Subtopics.Find(st => st.Id == req.SubtopicId).FirstOrDefaultAsync(ct))?.Name ?? req.SubtopicId;
        return (cat, sub, top, subtop);
    }

    private static string BuildScopeLabel(
        AdminQuestionDeletePreviewRequest req,
        string? catName,
        string? subName,
        string? topName,
        string? subtopName)
    {
        if (!string.IsNullOrWhiteSpace(req.QuestionId))
            return $"Question {req.QuestionId}";
        if (req.QuestionIds != null && req.QuestionIds.Count > 0)
            return $"{req.QuestionIds.Count} Selected Question(s)";
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(catName)) parts.Add($"Category: {catName}");
        if (!string.IsNullOrWhiteSpace(subName)) parts.Add($"Subject: {subName}");
        if (!string.IsNullOrWhiteSpace(topName)) parts.Add($"Topic: {topName}");
        if (!string.IsNullOrWhiteSpace(subtopName)) parts.Add($"Subtopic: {subtopName}");
        return parts.Count > 0 ? string.Join(" / ", parts) : "Filtered Questions";
    }

    public async Task<List<Question>> SelectQuestionsByIdsWithAnswersAsync(
        IEnumerable<string> questionIds,
        CancellationToken ct = default)
    {
        var ids = (questionIds ?? Array.Empty<string>())
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (ids.Count == 0) return new List<Question>();

        var docs = await _mongoDb.Questions
            .Find(q => ids.Contains(q.Id) && q.IsActive && !q.IsDeleted)
            .ToListAsync(ct);

        var byId = docs.ToDictionary(q => q.Id, StringComparer.Ordinal);
        var ordered = new List<Question>(ids.Count);
        foreach (var id in ids)
        {
            if (byId.TryGetValue(id, out var q))
            {
                NormalizeBilingualQuestion(q);
                ordered.Add(q);
            }
        }
        return ordered;
    }

    public async Task<List<Question>> QueryQuestionBankForAssessmentBuilderAsync(
        string? categoryId,
        string? subjectId,
        string? topicId,
        string? difficultyId,
        string? search,
        int limit = 60,
        CancellationToken ct = default)
    {
        var fb = Builders<Question>.Filter;
        var filters = new List<FilterDefinition<Question>>
        {
            fb.Eq(q => q.IsActive, true),
            fb.Ne(q => q.IsDeleted, true),
            fb.Ne(q => q.IsExamExclusive, true),
            fb.Nin(q => q.Status, new[] { QuestionStatus.Archived, QuestionStatus.Rejected })
        };

        if (!string.IsNullOrWhiteSpace(categoryId))
            filters.Add(fb.Eq(q => q.CategoryId, categoryId.Trim()));
        if (!string.IsNullOrWhiteSpace(subjectId))
            filters.Add(fb.Eq(q => q.SubjectId, subjectId.Trim()));
        if (!string.IsNullOrWhiteSpace(topicId))
            filters.Add(fb.Eq(q => q.TopicId, topicId.Trim()));
        if (!string.IsNullOrWhiteSpace(difficultyId))
            filters.Add(fb.Eq(q => q.DifficultyId, difficultyId.Trim()));
        if (!string.IsNullOrWhiteSpace(search))
        {
            var regex = new MongoDB.Bson.BsonRegularExpression(System.Text.RegularExpressions.Regex.Escape(search.Trim()), "i");
            filters.Add(fb.Or(
                fb.Regex(q => q.QuestionText, regex),
                fb.Regex(q => q.QuestionTextHi, regex)));
        }

        int safeLimit = Math.Clamp(limit, 1, 200);
        var list = await _mongoDb.Questions
            .Find(fb.And(filters))
            .SortByDescending(q => q.CreatedAt)
            .Limit(safeLimit)
            .ToListAsync(ct);

        foreach (var q in list)
            NormalizeBilingualQuestion(q);

        return list;
    }
}
