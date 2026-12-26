using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Security;
using ExamService.Models;
using MongoDB.Driver;

namespace ExamService.Services;

public partial class ExamSeriesManagementService
{
    private static readonly HashSet<string> AllowedMaterialTypes =
        new(StringComparer.OrdinalIgnoreCase) { "Note", "Pdf", "Video", "StudyMaterial" };

    public async Task<List<ExamSeries>> GetAllSeriesFilteredAsync(
        bool publishedOnly = false,
        bool includeArchived = false,
        string? search = null,
        CancellationToken ct = default)
    {
        var baseList = await GetAllSeriesAsync(publishedOnly, search);
        return includeArchived ? baseList : baseList.Where(s => !s.IsArchived).ToList();
    }

    public async Task<List<Exam>> GetSeriesExamsScopedAsync(ExamSeries series, CancellationToken ct = default)
    {
        var filterBuilder = Builders<Exam>.Filter;
        var ownedBySeries = filterBuilder.Eq(e => e.ExamSeriesId, series.SeriesId);

        FilterDefinition<Exam> filter;
        if (series.ExamIds != null && series.ExamIds.Count > 0)
        {
            var legacyUnassignedInList = filterBuilder.And(
                filterBuilder.Or(
                    filterBuilder.Eq(e => e.ExamSeriesId, null),
                    filterBuilder.Eq(e => e.ExamSeriesId, string.Empty)),
                filterBuilder.Or(
                    filterBuilder.In(e => e.ExamId, series.ExamIds),
                    filterBuilder.In(e => e.Id, series.ExamIds)));
            filter = filterBuilder.Or(ownedBySeries, legacyUnassignedInList);
        }
        else
        {
            filter = ownedBySeries;
        }

        return await _mongoDb.Exams.Find(filter).SortByDescending(e => e.CreatedAt).ToListAsync(ct);
    }

    public async Task<(bool Success, string Message)> ClearExamSeriesAssociationOnRemoveAsync(
        string seriesId,
        string examId,
        CancellationToken ct = default)
    {
        var (success, message) = await RemoveExamFromSeriesAsync(seriesId, examId);
        if (!success) return (false, message);

        var exam = await _mongoDb.Exams.Find(e => e.ExamId == examId || e.Id == examId).FirstOrDefaultAsync(ct);
        if (exam != null && string.Equals(exam.ExamSeriesId, seriesId, StringComparison.Ordinal))
        {
            await _mongoDb.Exams.UpdateOneAsync(
                e => e.Id == exam.Id,
                Builders<Exam>.Update
                    .Set(e => e.ExamSeriesId, string.Empty)
                    .Set(e => e.UpdatedAt, DateTime.UtcNow),
                cancellationToken: ct);
            if (_seriesPort != null)
                await _seriesPort.RemoveExamSeriesMappingSqlAsync(exam.ExamId, ct);
        }

        return (true, message);
    }

    public async Task<(bool Success, string Message)> SetArchivedStatusAsync(
        string seriesId,
        bool isArchived,
        CancellationToken ct = default)
    {
        var series = await GetSeriesByIdAsync(seriesId);
        if (series == null) return (false, "Exam Series not found.");

        var update = Builders<ExamSeries>.Update
            .Set(s => s.IsArchived, isArchived)
            .Set(s => s.IsPublished, isArchived ? false : series.IsPublished)
            .Set(s => s.UpdatedAt, DateTime.UtcNow);

        await _mongoDb.ExamSeries.UpdateOneAsync(s => s.Id == series.Id, update, cancellationToken: ct);
        series.IsArchived = isArchived;
        if (isArchived) series.IsPublished = false;
        if (_seriesPort != null) await _seriesPort.SyncSeriesCatalogSqlAsync(series, ct);

        return (true, isArchived ? "Exam Series archived." : "Exam Series restored from archive.");
    }

    public async Task<(bool Success, string Message, ExamSeries? Series)> UpdateSeriesRulesAsync(
        string seriesId,
        UpdateSeriesRulesRequest request,
        CancellationToken ct = default)
    {
        var series = await GetSeriesByIdAsync(seriesId);
        if (series == null) return (false, "Exam Series not found.", null);

        if (request.MaxEnrollments.HasValue && request.MaxEnrollments.Value < 0)
            return (false, "MaxEnrollments cannot be negative.", null);
        if (request.AccessStartUtc.HasValue && request.AccessEndUtc.HasValue &&
            request.AccessEndUtc.Value <= request.AccessStartUtc.Value)
            return (false, "AccessEndUtc must be after AccessStartUtc.", null);

        series.MaxEnrollments = request.MaxEnrollments is 0 ? null : (request.MaxEnrollments ?? series.MaxEnrollments);
        series.AccessStartUtc = request.AccessStartUtc ?? series.AccessStartUtc;
        series.AccessEndUtc = request.AccessEndUtc ?? series.AccessEndUtc;
        series.RequireEnrollment = request.RequireEnrollment ?? series.RequireEnrollment;
        if (request.IsArchived.HasValue)
        {
            series.IsArchived = request.IsArchived.Value;
            if (series.IsArchived) series.IsPublished = false;
        }
        series.UpdatedAt = DateTime.UtcNow;

        await _mongoDb.ExamSeries.ReplaceOneAsync(s => s.Id == series.Id, series, cancellationToken: ct);
        if (_seriesPort != null) await _seriesPort.SyncSeriesCatalogSqlAsync(series, ct);
        return (true, "Exam Series rules updated.", series);
    }

    public async Task<(bool Success, string Message, ExamSeriesMaterial? Material)> AddMaterialAsync(
        string seriesId,
        AddExamSeriesMaterialRequest request,
        CancellationToken ct = default)
    {
        var series = await GetSeriesByIdAsync(seriesId);
        if (series == null) return (false, "Exam Series not found.", null);
        if (series.IsArchived) return (false, "Cannot add materials to an archived Exam Series.", null);

        if (string.IsNullOrWhiteSpace(request.Title))
            return (false, "Material title is required.", null);

        var type = AllowedMaterialTypes.TryGetValue(request.Type?.Trim() ?? "Note", out var canonicalType)
            ? canonicalType
            : "Note";
        var contentUrl = request.ContentUrl?.Trim() ?? string.Empty;
        var contentHtml = request.ContentHtml?.Trim() ?? string.Empty;

        if (string.Equals(type, "Video", StringComparison.OrdinalIgnoreCase))
        {
            if (!YouTubeUrlHelper.TryNormalizeWatchUrl(contentUrl, out var canonicalVideoUrl))
                return (false, "Invalid YouTube video URL.", null);
            contentUrl = canonicalVideoUrl;
        }
        else if (string.Equals(type, "Note", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(contentHtml) && string.IsNullOrWhiteSpace(contentUrl))
                return (false, "Notes require note content or an attachment URL.", null);
        }
        else if (string.IsNullOrWhiteSpace(contentUrl))
        {
            return (false, $"{type} material requires a valid resource URL.", null);
        }

        var material = new ExamSeriesMaterial
        {
            Id = Guid.NewGuid().ToString(),
            Title = request.Title.Trim(),
            Description = request.Description?.Trim() ?? string.Empty,
            Type = type,
            ContentUrl = contentUrl,
            ContentHtml = contentHtml,
            DurationSeconds = Math.Max(0, request.DurationSeconds),
            OrderIndex = request.OrderIndex >= 0 ? request.OrderIndex : (series.Materials?.Count ?? 0),
            SectionId = string.IsNullOrWhiteSpace(request.SectionId) ? null : request.SectionId.Trim(),
            IsFreePreview = request.IsFreePreview,
            CreatedAt = DateTime.UtcNow
        };

        await _mongoDb.ExamSeries.UpdateOneAsync(
            s => s.Id == series.Id,
            Builders<ExamSeries>.Update
                .Push(s => s.Materials, material)
                .Set(s => s.UpdatedAt, DateTime.UtcNow),
            cancellationToken: ct);

        return (true, "Series material added.", material);
    }

    public async Task<(bool Success, string Message, ExamSeriesMaterial? Material)> UpdateMaterialAsync(
        string seriesId,
        string materialId,
        UpdateExamSeriesMaterialRequest request,
        CancellationToken ct = default)
    {
        var series = await GetSeriesByIdAsync(seriesId);
        if (series == null) return (false, "Exam Series not found.", null);

        var mat = (series.Materials ?? new List<ExamSeriesMaterial>()).FirstOrDefault(m => m.Id == materialId);
        if (mat == null) return (false, "Material not found.", null);

        if (!string.IsNullOrWhiteSpace(request.Title)) mat.Title = request.Title.Trim();
        if (request.Description != null) mat.Description = request.Description.Trim();
        if (!string.IsNullOrWhiteSpace(request.Type) && AllowedMaterialTypes.TryGetValue(request.Type.Trim(), out var cType))
            mat.Type = cType;
        if (request.ContentUrl != null) mat.ContentUrl = request.ContentUrl.Trim();
        if (request.ContentHtml != null) mat.ContentHtml = request.ContentHtml.Trim();
        if (request.DurationSeconds.HasValue) mat.DurationSeconds = Math.Max(0, request.DurationSeconds.Value);
        if (request.OrderIndex.HasValue) mat.OrderIndex = Math.Max(0, request.OrderIndex.Value);
        if (request.SectionId != null) mat.SectionId = string.IsNullOrWhiteSpace(request.SectionId) ? null : request.SectionId.Trim();
        if (request.IsFreePreview.HasValue) mat.IsFreePreview = request.IsFreePreview.Value;

        if (string.Equals(mat.Type, "Video", StringComparison.OrdinalIgnoreCase))
        {
            if (!YouTubeUrlHelper.TryNormalizeWatchUrl(mat.ContentUrl, out var canonicalVideoUrl))
                return (false, "Invalid YouTube video URL.", null);
            mat.ContentUrl = canonicalVideoUrl;
        }

        mat.UpdatedAt = DateTime.UtcNow;
        series.UpdatedAt = DateTime.UtcNow;
        await _mongoDb.ExamSeries.ReplaceOneAsync(s => s.Id == series.Id, series, cancellationToken: ct);
        return (true, "Series material updated.", mat);
    }

    public async Task<(bool Success, string Message)> DeleteMaterialAsync(
        string seriesId,
        string materialId,
        CancellationToken ct = default)
    {
        var series = await GetSeriesByIdAsync(seriesId);
        if (series == null) return (false, "Exam Series not found.");

        var removed = series.Materials?.RemoveAll(m => m.Id == materialId) ?? 0;
        if (removed == 0) return (false, "Material not found.");

        series.UpdatedAt = DateTime.UtcNow;
        await _mongoDb.ExamSeries.ReplaceOneAsync(s => s.Id == series.Id, series, cancellationToken: ct);
        return (true, "Series material removed.");
    }

    public async Task<bool> UserCanAccessSeriesContentAsync(
        ExamSeries series,
        string? userId,
        bool isStaff,
        CancellationToken ct = default)
    {
        if (isStaff) return true;
        if (series.IsArchived) return false;

        var now = DateTime.UtcNow;
        if (series.AccessStartUtc.HasValue && now < series.AccessStartUtc.Value) return false;
        if (series.AccessEndUtc.HasValue && now > series.AccessEndUtc.Value) return false;

        var effectivePrice = series.DiscountPrice > 0 && series.DiscountPrice < series.Price
            ? series.DiscountPrice
            : series.Price;

        if (!series.RequireEnrollment && effectivePrice <= 0m && series.IsPublished)
            return true;

        if (string.IsNullOrWhiteSpace(userId)) return false;
        if (_seriesPort != null && await _seriesPort.HasSeriesAccessAsync(userId, series.SeriesId, ct))
            return true;

        return series.IsPublished && effectivePrice <= 0m && !series.RequireEnrollment;
    }

    public Task<SeriesPracticeCatalogDto> GetPracticeCatalogAsync(CancellationToken ct = default) =>
        _seriesPort != null
            ? _seriesPort.GetPracticeCatalogAsync(ct)
            : Task.FromResult(new SeriesPracticeCatalogDto(0, new List<SeriesPracticeSubjectInfo>(), new List<SeriesPracticeTopicInfo>()));

    public Task<SeriesPracticeCatalogDto> GetPracticeCatalogAsync(ExamSeries series, CancellationToken ct = default) =>
        _seriesPort != null
            ? _seriesPort.GetPracticeCatalogAsync(series.AssignedQuestionCategoryIds, series.AssignedQuestionSubjectIds, ct)
            : Task.FromResult(new SeriesPracticeCatalogDto(0, new List<SeriesPracticeSubjectInfo>(), new List<SeriesPracticeTopicInfo>()));

    public async Task<(bool Success, string Message, object? Session)> StartSeriesPracticeTestAsync(
        string seriesId,
        string userId,
        StartSeriesPracticeRequest request,
        CancellationToken ct = default)
    {
        if (_seriesPort == null)
            return (false, "Practice Question Bank is not configured.", null);

        var series = await GetSeriesByIdAsync(seriesId);
        var allowedCats = series?.AssignedQuestionCategoryIds;
        var allowedSubs = series?.AssignedQuestionSubjectIds;

        var mergedSubjectIds = CleanScopeIds(
            (request.SubjectIds ?? Enumerable.Empty<string>())
            .Concat(string.IsNullOrWhiteSpace(request.SubjectId) ? Array.Empty<string>() : new[] { request.SubjectId }));
        var mergedTopicIds = CleanScopeIds(
            (request.TopicIds ?? Enumerable.Empty<string>())
            .Concat(string.IsNullOrWhiteSpace(request.TopicId) ? Array.Empty<string>() : new[] { request.TopicId }));

        var count = Math.Clamp(request.QuestionCount <= 0 ? 10 : request.QuestionCount, 1, 50);
        var catalog = await _seriesPort.GetPracticeCatalogAsync(allowedCats, allowedSubs, ct);
        var selected = await _seriesPort.SelectPracticeQuestionsAsync(
            allowedCats,
            allowedSubs,
            mergedSubjectIds,
            mergedTopicIds,
            request.DifficultyId,
            count,
            ct);

        if (selected.Count == 0)
            return (false, "No practice questions with uploaded correct options match the selected Subject/Topic.", null);

        var subjectNames = mergedSubjectIds
            .Select(id => catalog.Subjects.FirstOrDefault(s => s.Id == id)?.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var topicNames = mergedTopicIds
            .Select(id => catalog.Topics.FirstOrDefault(t => t.Id == id)?.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var session = new ExamSeriesPracticeSession
        {
            SeriesId = seriesId,
            UserId = userId,
            SubjectId = mergedSubjectIds.FirstOrDefault(),
            SubjectIds = mergedSubjectIds,
            SubjectName = subjectNames.Count > 0 ? string.Join(", ", subjectNames) : null,
            TopicId = mergedTopicIds.FirstOrDefault(),
            TopicIds = mergedTopicIds,
            TopicName = topicNames.Count > 0 ? string.Join(", ", topicNames) : null,
            DifficultyId = request.DifficultyId,
            TotalQuestions = selected.Count,
            MaxScore = selected.Count,
            Items = selected.Select((q, qIdx) => new ExamSeriesPracticeQuestionItem
            {
                QuestionId = q.QuestionId,
                QuestionNo = qIdx + 1,
                QuestionText = q.QuestionText,
                Type = q.Type,
                Options = q.Options.Select((o, oIdx) => new ExamSeriesPracticeOptionItem
                {
                    Id = o.Id,
                    OptionNo = oIdx + 1,
                    Text = o.Text
                }).ToList(),
                CodeSnippet = q.CodeSnippet,
                ImageUrl = q.ImageUrl,
                CorrectAnswer = q.CorrectAnswer,
                CorrectOptions = q.CorrectOptions,
                Explanation = q.Explanation
            }).ToList()
        };

        await _mongoDb.SeriesPracticeTestSessions.InsertOneAsync(session, cancellationToken: ct);
        return (true, "Series practice test started.", ToSeriesPracticeView(session, includeAnswers: false));
    }

    public async Task<object?> GetSeriesPracticeSessionAsync(
        string seriesId,
        string sessionId,
        string userId,
        CancellationToken ct = default)
    {
        var session = await _mongoDb.SeriesPracticeTestSessions
            .Find(s => (s.SessionId == sessionId || s.Id == sessionId) && s.SeriesId == seriesId && s.UserId == userId)
            .FirstOrDefaultAsync(ct);
        return session == null ? null : ToSeriesPracticeView(session, includeAnswers: session.Status == "Completed");
    }

    public async Task<(bool Found, bool Forbidden, object? GradedSession)> SubmitSeriesPracticeTestAsync(
        string seriesId,
        string sessionId,
        string userId,
        SubmitSeriesPracticeRequest request,
        CancellationToken ct = default)
    {
        var session = await _mongoDb.SeriesPracticeTestSessions
            .Find(s => (s.SessionId == sessionId || s.Id == sessionId) && s.SeriesId == seriesId)
            .FirstOrDefaultAsync(ct);

        if (session == null) return (false, false, null);
        if (session.UserId != userId) return (true, true, null);
        if (session.Status == "Completed")
            return (true, false, ToSeriesPracticeView(session, includeAnswers: true));

        var byQ = (request.Answers ?? new List<SubmitSeriesPracticeAnswerItem>())
            .Where(a => !string.IsNullOrWhiteSpace(a.QuestionId))
            .ToDictionary(a => a.QuestionId, a => a, StringComparer.Ordinal);

        int correctCount = 0;
        foreach (var item in session.Items)
        {
            if (byQ.TryGetValue(item.QuestionId, out var ans))
            {
                item.SelectedOption = ans.SelectedOption?.Trim();
                item.SelectedOptions = (ans.SelectedOptions ?? new List<string>())
                    .Where(o => !string.IsNullOrWhiteSpace(o))
                    .Select(o => o.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                item.TextAnswer = ans.TextAnswer?.Trim();
            }

            if (item.Type.Equals("MultipleChoice", StringComparison.OrdinalIgnoreCase) && item.CorrectOptions.Count > 0)
            {
                var expected = item.CorrectOptions.Select(NormalizeToken).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var actual = item.SelectedOptions.Count > 0
                    ? item.SelectedOptions.Select(NormalizeToken).ToHashSet(StringComparer.OrdinalIgnoreCase)
                    : (string.IsNullOrWhiteSpace(item.SelectedOption)
                        ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                        : new HashSet<string>(StringComparer.OrdinalIgnoreCase) { NormalizeToken(item.SelectedOption) });
                item.IsCorrect = expected.Count > 0 && expected.SetEquals(actual);
            }
            else if (!string.IsNullOrWhiteSpace(item.CorrectAnswer))
            {
                var candidate = !string.IsNullOrWhiteSpace(item.SelectedOption)
                    ? item.SelectedOption
                    : item.TextAnswer;
                item.IsCorrect = !string.IsNullOrWhiteSpace(candidate) &&
                    string.Equals(NormalizeToken(candidate), NormalizeToken(item.CorrectAnswer), StringComparison.OrdinalIgnoreCase);
            }

            if (item.IsCorrect) correctCount++;
        }

        session.CorrectCount = correctCount;
        session.Score = correctCount;
        session.MaxScore = session.Items.Count;
        session.Percentage = session.MaxScore > 0 ? Math.Round(correctCount * 100.0 / session.MaxScore, 2) : 0;
        session.Status = "Completed";
        session.SubmittedAtUtc = DateTime.UtcNow;

        await _mongoDb.SeriesPracticeTestSessions.ReplaceOneAsync(s => s.Id == session.Id, session, cancellationToken: ct);

        if (_studyRecorder != null)
        {
            await _studyRecorder.RecordPlatformActivityAsync(new RecordPlatformActivityCommand(
                UserId: userId,
                EventType: "PracticeTestCompleted",
                SourceModule: "ExamService",
                SourceEntityId: session.SessionId,
                SeriesId: seriesId,
                DurationSeconds: (int)Math.Clamp((session.SubmittedAtUtc.Value - session.StartedAtUtc).TotalSeconds, 30, 3600),
                QuestionsCount: session.TotalQuestions,
                CorrectCount: correctCount,
                DedupeKey: $"series_practice:{session.SessionId}"), ct);
        }

        return (true, false, ToSeriesPracticeView(session, includeAnswers: true));
    }

    public async Task<List<object>> GetUserSeriesPracticeHistoryAsync(
        string seriesId,
        string userId,
        CancellationToken ct = default)
    {
        var list = await _mongoDb.SeriesPracticeTestSessions
            .Find(s => s.SeriesId == seriesId && s.UserId == userId)
            .SortByDescending(s => s.StartedAtUtc)
            .Limit(30)
            .ToListAsync(ct);

        return list.Select(s => (object)new
        {
            s.Id,
            s.SessionId,
            s.SeriesId,
            s.SubjectId,
            s.SubjectName,
            s.TopicId,
            s.TopicName,
            s.Status,
            s.TotalQuestions,
            s.CorrectCount,
            s.Score,
            s.MaxScore,
            s.Percentage,
            s.StartedAtUtc,
            s.SubmittedAtUtc
        }).ToList();
    }

    public async Task<SeriesAnalyticsSummaryDto> GetSeriesAnalyticsAsync(ExamSeries series, CancellationToken ct = default)
    {
        var exams = await GetSeriesExamsScopedAsync(series, ct);
        if (_seriesPort != null)
            return await _seriesPort.GetSeriesAnalyticsAsync(series, exams, ct);

        return new SeriesAnalyticsSummaryDto(
            series.SeriesId,
            series.Title,
            exams.Count,
            exams.Count(e => e.Status is ExamStatus.Published or ExamStatus.Scheduled or ExamStatus.Active or ExamStatus.Completed),
            series.Materials?.Count ?? 0,
            0, 0, 0, 0, 0);
    }

    private static string NormalizeToken(string raw) => raw.Trim();

    // ==========================================
    // NESTED SERIES SECTIONS TREE
    // ==========================================
    public async Task<(bool Success, string Message, ExamSeriesSection? Section)> CreateSeriesSectionAsync(
        string seriesId,
        CreateSeriesSectionRequest request,
        CancellationToken ct = default)
    {
        var series = await GetSeriesByIdAsync(seriesId);
        if (series == null) return (false, "Exam Series not found.", null);
        if (series.IsArchived) return (false, "Cannot modify sections of an archived Exam Series.", null);

        var title = request.Title?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(title))
            return (false, "Section title is required.", null);

        series.Sections ??= new List<ExamSeriesSection>();
        var parentId = string.IsNullOrWhiteSpace(request.ParentSectionId) ? null : request.ParentSectionId.Trim();
        if (parentId != null && !series.Sections.Any(s => s.Id == parentId))
            return (false, "Parent section not found.", null);

        var siblingCount = series.Sections.Count(s => string.Equals(s.ParentSectionId, parentId, StringComparison.Ordinal));
        var section = new ExamSeriesSection
        {
            Title = title,
            ParentSectionId = parentId,
            OrderIndex = request.OrderIndex ?? siblingCount,
            CreatedAt = DateTime.UtcNow
        };

        await _mongoDb.ExamSeries.UpdateOneAsync(
            s => s.Id == series.Id,
            Builders<ExamSeries>.Update
                .Push(s => s.Sections, section)
                .Set(s => s.UpdatedAt, DateTime.UtcNow),
            cancellationToken: ct);

        return (true, "Section created.", section);
    }

    public async Task<(bool Success, string Message, ExamSeriesSection? Section)> UpdateSeriesSectionAsync(
        string seriesId,
        string sectionId,
        UpdateSeriesSectionRequest request,
        CancellationToken ct = default)
    {
        var series = await GetSeriesByIdAsync(seriesId);
        if (series == null) return (false, "Exam Series not found.", null);

        series.Sections ??= new List<ExamSeriesSection>();
        var section = series.Sections.FirstOrDefault(s => s.Id == sectionId);
        if (section == null) return (false, "Section not found.", null);

        if (!string.IsNullOrWhiteSpace(request.Title))
            section.Title = request.Title.Trim();
        if (request.OrderIndex.HasValue)
            section.OrderIndex = Math.Max(0, request.OrderIndex.Value);

        if (request.ParentSectionId != null)
        {
            var nextParent = string.IsNullOrWhiteSpace(request.ParentSectionId) ? null : request.ParentSectionId.Trim();
            if (nextParent == sectionId)
                return (false, "A section cannot be its own parent.", null);
            if (nextParent != null)
            {
                if (!series.Sections.Any(s => s.Id == nextParent))
                    return (false, "Destination parent section not found.", null);
                var cursor = nextParent;
                while (!string.IsNullOrWhiteSpace(cursor))
                {
                    if (cursor == sectionId)
                        return (false, "Cyclic section nesting is not allowed.", null);
                    cursor = series.Sections.FirstOrDefault(s => s.Id == cursor)?.ParentSectionId;
                }
            }
            section.ParentSectionId = nextParent;
        }

        series.UpdatedAt = DateTime.UtcNow;
        await _mongoDb.ExamSeries.ReplaceOneAsync(s => s.Id == series.Id, series, cancellationToken: ct);
        return (true, "Section updated.", section);
    }

    public async Task<(bool Success, string Message)> DeleteSeriesSectionAsync(
        string seriesId,
        string sectionId,
        CancellationToken ct = default)
    {
        var series = await GetSeriesByIdAsync(seriesId);
        if (series == null) return (false, "Exam Series not found.");

        series.Sections ??= new List<ExamSeriesSection>();
        if (!series.Sections.Any(s => s.Id == sectionId))
            return (false, "Section not found.");

        var toDelete = new HashSet<string>(StringComparer.Ordinal) { sectionId };
        bool added;
        do
        {
            added = false;
            foreach (var sec in series.Sections)
            {
                if (!string.IsNullOrWhiteSpace(sec.ParentSectionId) &&
                    toDelete.Contains(sec.ParentSectionId) &&
                    toDelete.Add(sec.Id))
                {
                    added = true;
                }
            }
        } while (added);

        series.Sections = series.Sections.Where(s => !toDelete.Contains(s.Id)).ToList();
        foreach (var mat in series.Materials ?? new List<ExamSeriesMaterial>())
        {
            if (!string.IsNullOrWhiteSpace(mat.SectionId) && toDelete.Contains(mat.SectionId))
                mat.SectionId = null;
        }
        series.UpdatedAt = DateTime.UtcNow;

        await _mongoDb.ExamSeries.ReplaceOneAsync(s => s.Id == series.Id, series, cancellationToken: ct);
        await _mongoDb.Exams.UpdateManyAsync(
            e => e.ExamSeriesId == series.SeriesId && e.ExamSeriesSectionId != null && toDelete.Contains(e.ExamSeriesSectionId),
            Builders<Exam>.Update.Set(e => e.ExamSeriesSectionId, null).Set(e => e.UpdatedAt, DateTime.UtcNow),
            cancellationToken: ct);

        return (true, "Section and nested subsections deleted.");
    }

    public async Task<(bool Success, string Message)> AssignExamToSeriesSectionAsync(
        string seriesId,
        string examId,
        string? sectionId,
        CancellationToken ct = default)
    {
        var series = await GetSeriesByIdAsync(seriesId);
        if (series == null) return (false, "Exam Series not found.");

        var cleanSectionId = string.IsNullOrWhiteSpace(sectionId) ? null : sectionId.Trim();
        if (cleanSectionId != null && !(series.Sections ?? new List<ExamSeriesSection>()).Any(s => s.Id == cleanSectionId))
            return (false, "Target section not found in this Exam Series.");

        var exam = await _mongoDb.Exams
            .Find(e => (e.ExamId == examId || e.Id == examId) &&
                       (e.ExamSeriesId == series.SeriesId || (series.ExamIds != null && series.ExamIds.Contains(e.ExamId))))
            .FirstOrDefaultAsync(ct);
        if (exam == null) return (false, "Exam not found in this Exam Series.");

        await _mongoDb.Exams.UpdateOneAsync(
            e => e.Id == exam.Id,
            Builders<Exam>.Update
                .Set(e => e.ExamSeriesSectionId, cleanSectionId)
                .Set(e => e.UpdatedAt, DateTime.UtcNow),
            cancellationToken: ct);

        return (true, "Exam section assignment updated.");
    }

    public async Task<(bool Success, string Message, bool IsFreePreview)> SetExamFreePreviewInSeriesAsync(
        string seriesId,
        string examId,
        bool isFreePreview,
        CancellationToken ct = default)
    {
        var series = await GetSeriesByIdAsync(seriesId);
        if (series == null) return (false, "Exam Series not found.", false);

        var exam = await _mongoDb.Exams
            .Find(e => (e.ExamId == examId || e.Id == examId) &&
                       (e.ExamSeriesId == series.SeriesId || (series.ExamIds != null && series.ExamIds.Contains(e.ExamId))))
            .FirstOrDefaultAsync(ct);
        if (exam == null) return (false, "Exam not found in this Exam Series.", false);

        await _mongoDb.Exams.UpdateOneAsync(
            e => e.Id == exam.Id,
            Builders<Exam>.Update
                .Set(e => e.IsFreePreview, isFreePreview)
                .Set(e => e.UpdatedAt, DateTime.UtcNow),
            cancellationToken: ct);

        return (true, isFreePreview ? "Exam marked as free preview." : "Free preview removed from exam.", isFreePreview);
    }

    public async Task<object> GetSeriesTreeAsync(
        ExamSeries series,
        IReadOnlyCollection<object> examDtos,
        string? userId,
        bool isStaff,
        bool hasAccess,
        CancellationToken ct = default)
    {
        var rawSections = (series.Sections ?? new List<ExamSeriesSection>()).OrderBy(s => s.OrderIndex).ToList();
        var sectionIds = rawSections.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);

        var childrenByParent = rawSections
            .GroupBy(s => !string.IsNullOrWhiteSpace(s.ParentSectionId) && sectionIds.Contains(s.ParentSectionId)
                ? s.ParentSectionId!
                : string.Empty, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderBy(s => s.OrderIndex).ToList(), StringComparer.Ordinal);

        var exams = examDtos.ToList();
        var materials = (series.Materials ?? new List<ExamSeriesMaterial>())
            .OrderBy(m => m.OrderIndex)
            .ThenBy(m => m.CreatedAt)
            .Select(m => new
            {
                m.Id,
                m.Title,
                m.Description,
                m.Type,
                m.SectionId,
                m.DurationSeconds,
                m.OrderIndex,
                m.IsFreePreview,
                m.CreatedAt,
                isLocked = !hasAccess && !m.IsFreePreview,
                contentHtml = (hasAccess || m.IsFreePreview) ? m.ContentHtml : string.Empty,
                hasResourceUrl = !string.IsNullOrWhiteSpace(m.ContentUrl)
            }).ToList();

        static string? ExtractSectionId(object dto)
        {
            var prop = dto.GetType().GetProperty("ExamSeriesSectionId");
            return prop?.GetValue(dto) as string;
        }

        object BuildNode(ExamSeriesSection sec, HashSet<string> visited)
        {
            var secExams = exams
                .Where(e => string.Equals(ExtractSectionId(e), sec.Id, StringComparison.Ordinal))
                .ToList();
            var secMaterials = materials
                .Where(m => string.Equals(m.SectionId, sec.Id, StringComparison.Ordinal))
                .ToList();
            var subs = new List<object>();
            if (childrenByParent.TryGetValue(sec.Id, out var kids))
            {
                foreach (var k in kids)
                {
                    if (visited.Add(k.Id))
                        subs.Add(BuildNode(k, visited));
                }
            }

            return new
            {
                id = sec.Id,
                title = sec.Title,
                parentSectionId = sec.ParentSectionId,
                orderIndex = sec.OrderIndex,
                exams = secExams,
                materials = secMaterials,
                subSections = subs
            };
        }

        var visited = new HashSet<string>(StringComparer.Ordinal);
        var rootSections = childrenByParent.TryGetValue(string.Empty, out var roots)
            ? roots.Select(r =>
            {
                visited.Add(r.Id);
                return BuildNode(r, visited);
            }).ToList()
            : new List<object>();

        var unsectionedExams = exams
            .Where(e =>
            {
                var sid = ExtractSectionId(e);
                return string.IsNullOrWhiteSpace(sid) || !sectionIds.Contains(sid);
            }).ToList();

        var unsectionedMaterials = materials
            .Where(m => string.IsNullOrWhiteSpace(m.SectionId) || !sectionIds.Contains(m.SectionId))
            .ToList();

        return new
        {
            seriesId = series.SeriesId,
            title = series.Title,
            hasAccess,
            sections = rootSections,
            unsectionedExams,
            unsectionedMaterials
        };
    }

    private static object ToSeriesPracticeView(ExamSeriesPracticeSession s, bool includeAnswers) => new
    {
        s.Id,
        s.SessionId,
        s.SeriesId,
        s.SubjectId,
        s.SubjectName,
        s.TopicId,
        s.TopicName,
        s.DifficultyId,
        s.Status,
        s.TotalQuestions,
        s.CorrectCount,
        s.Score,
        s.MaxScore,
        s.Percentage,
        s.StartedAtUtc,
        s.SubmittedAtUtc,
        items = s.Items.Select(q => new
        {
            q.QuestionId,
            q.QuestionNo,
            q.QuestionText,
            q.Type,
            q.Options,
            q.CodeSnippet,
            q.ImageUrl,
            q.SelectedOption,
            q.SelectedOptions,
            q.TextAnswer,
            isCorrect = includeAnswers ? q.IsCorrect : (bool?)null,
            correctAnswer = includeAnswers ? q.CorrectAnswer : null,
            correctOptions = includeAnswers ? q.CorrectOptions : null,
            explanation = includeAnswers ? q.Explanation : null
        }).ToList()
    };
}
