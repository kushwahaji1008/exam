using System.Security.Claims;
using AuthService.Services;
using CourseService.Services;
using EnrollmentService.Services;
using ExamAttemptService.Models;
using ExamAttemptService.Services;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using ExamService.Models;
using ExamService.Services;
using Microsoft.EntityFrameworkCore;
using MongoDB.Driver;
using QuestionBankService.Services;
using ResultService.Models;
using ResultService.Services;
using StorageService.Services;

namespace ExamPlatform.HostComposition.Adapters;

public sealed class StaffScopeAuthorizationAdapter : IStaffScopeAuthorizationPort
{
    private readonly ExamService.Services.MongoDbService _examDb;
    private readonly IDbContextFactory<PlatformRelationalDbContext> _relationalDbFactory;

    public StaffScopeAuthorizationAdapter(
        ExamService.Services.MongoDbService examDb,
        IDbContextFactory<PlatformRelationalDbContext> relationalDbFactory)
    {
        _examDb = examDb;
        _relationalDbFactory = relationalDbFactory;
    }

    public async Task<bool> CanAccessExamAsync(
        string examId,
        string? callerUserId,
        string? callerRole,
        CancellationToken cancellationToken = default)
    {
        if (string.Equals(callerRole, "SuperAdmin", StringComparison.OrdinalIgnoreCase))
            return true;

        var exam = await _examDb.Exams
            .Find(e => e.ExamId == examId || e.Id == examId)
            .Project(e => new { e.CreatedBy })
            .FirstOrDefaultAsync(cancellationToken);

        // Preserve 404 behavior when exam does not exist
        if (exam == null) return true;

        return await CanAccessCreatorAsync(exam.CreatedBy, callerUserId, callerRole, cancellationToken);
    }

    public async Task<bool> CanAccessCreatorAsync(
        string? creatorUserId,
        string? callerUserId,
        string? callerRole,
        CancellationToken cancellationToken = default)
    {
        if (string.Equals(callerRole, "SuperAdmin", StringComparison.OrdinalIgnoreCase))
            return true;

        if (string.IsNullOrWhiteSpace(callerUserId))
            return false;

        if (!string.IsNullOrWhiteSpace(creatorUserId) &&
            string.Equals(creatorUserId, callerUserId, StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(callerRole, "Teacher", StringComparison.OrdinalIgnoreCase))
            return false;

        if (string.Equals(callerRole, "Admin", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(creatorUserId)) return false;

            await using var db = await _relationalDbFactory.CreateDbContextAsync(cancellationToken);
            return await db.TeacherAdminConnections
                .AsNoTracking()
                .AnyAsync(c =>
                    c.AdminUserId == callerUserId &&
                    c.TeacherUserId == creatorUserId &&
                    c.Status == "Accepted",
                    cancellationToken);
        }

        return false;
    }

    public async Task<HashSet<string>?> GetVisibleTeacherIdsForStaffAsync(
        string? callerUserId,
        string? callerRole,
        CancellationToken cancellationToken = default)
    {
        if (string.Equals(callerRole, "SuperAdmin", StringComparison.OrdinalIgnoreCase))
            return null; // Unrestricted

        var allowed = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(callerUserId))
            return allowed;

        allowed.Add(callerUserId);

        if (string.Equals(callerRole, "Admin", StringComparison.OrdinalIgnoreCase))
        {
            await using var db = await _relationalDbFactory.CreateDbContextAsync(cancellationToken);
            var connectedTeachers = await db.TeacherAdminConnections
                .AsNoTracking()
                .Where(c => c.AdminUserId == callerUserId && c.Status == "Accepted")
                .Select(c => c.TeacherUserId)
                .ToListAsync(cancellationToken);
            foreach (var tid in connectedTeachers)
                allowed.Add(tid);
        }

        return allowed;
    }
}

public sealed class ExamSeriesAccessAndContentAdapter : IExamSeriesAccessAndContentPort
{
    private readonly ExamService.Services.MongoDbService _examDb;
    private readonly EnrollmentService.Services.MongoDbService _enrollmentDb;
    private readonly MediaTicketService _ticketService;
    private readonly QuestionService _questionService;
    private readonly ExamAttemptService.Services.MongoDbService _attemptDb;
    private readonly ResultService.Services.MongoDbService _resultDb;
    private readonly IDbContextFactory<PlatformRelationalDbContext> _relationalDbFactory;

    public ExamSeriesAccessAndContentAdapter(
        ExamService.Services.MongoDbService examDb,
        EnrollmentService.Services.MongoDbService enrollmentDb,
        MediaTicketService ticketService,
        QuestionService questionService,
        ExamAttemptService.Services.MongoDbService attemptDb,
        ResultService.Services.MongoDbService resultDb,
        IDbContextFactory<PlatformRelationalDbContext> relationalDbFactory)
    {
        _examDb = examDb;
        _enrollmentDb = enrollmentDb;
        _ticketService = ticketService;
        _questionService = questionService;
        _attemptDb = attemptDb;
        _resultDb = resultDb;
        _relationalDbFactory = relationalDbFactory;
    }

    public Task<bool> HasSeriesAccessAsync(string userId, string seriesId, CancellationToken cancellationToken = default) =>
        _enrollmentDb.ExamSeriesEnrollments
            .Find(e => e.UserId == userId && e.SeriesId == seriesId && e.Status == EnrollmentService.Models.EnrollmentStatus.Active)
            .AnyAsync(cancellationToken);

    public async Task<int> GetSeriesEnrollmentCountAsync(string seriesId, CancellationToken cancellationToken = default) =>
        (int)await _enrollmentDb.ExamSeriesEnrollments
            .CountDocumentsAsync(e => e.SeriesId == seriesId && e.Status == EnrollmentService.Models.EnrollmentStatus.Active, cancellationToken: cancellationToken);

    public string SignMediaUrl(string rawUrl, string userId) =>
        _ticketService.CreateSignedStreamUrl(rawUrl, userId);

    public bool IsLocalPlatformMedia(string rawUrl) =>
        MediaTicketService.TryParseLocalDownloadPath(rawUrl, out _, out _);

    public async Task SyncSeriesCatalogSqlAsync(ExamSeries series, CancellationToken cancellationToken = default)
    {
        await using var db = await _relationalDbFactory.CreateDbContextAsync(cancellationToken);
        var existing = await db.ExamSeriesCatalog.FirstOrDefaultAsync(s => s.SeriesId == series.SeriesId, cancellationToken);
        if (existing == null)
        {
            db.ExamSeriesCatalog.Add(new SqlExamSeriesCatalog
            {
                SeriesId = series.SeriesId,
                Title = series.Title,
                CreatedBy = series.CreatedBy,
                IsPublished = series.IsPublished && !series.IsArchived,
                Price = series.Price,
                DiscountPrice = series.DiscountPrice,
                CreatedAtUtc = series.CreatedAt,
                UpdatedAtUtc = DateTime.UtcNow
            });
        }
        else
        {
            existing.Title = series.Title;
            existing.CreatedBy = series.CreatedBy;
            existing.IsPublished = series.IsPublished && !series.IsArchived;
            existing.Price = series.Price;
            existing.DiscountPrice = series.DiscountPrice;
            existing.UpdatedAtUtc = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task SyncExamSeriesMappingSqlAsync(Exam exam, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(exam.ExamSeriesId) || string.IsNullOrWhiteSpace(exam.ExamId))
            return;

        await using var db = await _relationalDbFactory.CreateDbContextAsync(cancellationToken);

        // Ensure parent SqlExamSeriesCatalog row exists before inserting/updating child FK mapping
        var catalogExists = await db.ExamSeriesCatalog.AnyAsync(s => s.SeriesId == exam.ExamSeriesId, cancellationToken);
        if (!catalogExists)
        {
            var series = await _examDb.ExamSeries
                .Find(s => s.SeriesId == exam.ExamSeriesId)
                .FirstOrDefaultAsync(cancellationToken);

            db.ExamSeriesCatalog.Add(new SqlExamSeriesCatalog
            {
                SeriesId = exam.ExamSeriesId,
                Title = series?.Title ?? exam.Title,
                CreatedBy = series?.CreatedBy ?? exam.CreatedBy,
                IsPublished = series != null ? (series.IsPublished && !series.IsArchived) : exam.Status == ExamStatus.Published,
                Price = series?.Price ?? 0m,
                DiscountPrice = series?.DiscountPrice ?? 0m,
                CreatedAtUtc = series?.CreatedAt ?? exam.CreatedAt,
                UpdatedAtUtc = DateTime.UtcNow
            });
        }

        var existing = await db.ExamSeriesExamMap.FirstOrDefaultAsync(m => m.ExamId == exam.ExamId, cancellationToken);
        if (existing == null)
        {
            db.ExamSeriesExamMap.Add(new SqlExamSeriesExamMap
            {
                ExamId = exam.ExamId,
                SeriesId = exam.ExamSeriesId,
                Title = exam.Title,
                CreatedBy = exam.CreatedBy,
                Status = exam.Status.ToString(),
                CreatedAtUtc = exam.CreatedAt
            });
        }
        else
        {
            existing.SeriesId = exam.ExamSeriesId;
            existing.Title = exam.Title;
            existing.Status = exam.Status.ToString();
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task RemoveExamSeriesMappingSqlAsync(string examId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(examId)) return;
        await using var db = await _relationalDbFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.ExamSeriesExamMap.FirstOrDefaultAsync(m => m.ExamId == examId, cancellationToken);
        if (row != null)
        {
            db.ExamSeriesExamMap.Remove(row);
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task<SeriesPracticeCatalogDto> GetPracticeCatalogAsync(CancellationToken cancellationToken = default)
    {
        var (subjects, topics, subCounts, topCounts, total) =
            await _questionService.GetPracticeBankMetadataAsync(cancellationToken);

        var subjectList = subjects
            .Select(s => new SeriesPracticeSubjectInfo(s.Id, s.Name, s.CategoryId, subCounts.GetValueOrDefault(s.Id)))
            .Where(s => s.QuestionCount > 0)
            .OrderBy(s => s.Name)
            .ToList();

        var topicList = topics
            .Select(t => new SeriesPracticeTopicInfo(t.Id, t.Name, t.SubjectId, topCounts.GetValueOrDefault(t.Id)))
            .Where(t => t.QuestionCount > 0)
            .OrderBy(t => t.Name)
            .ToList();

        return new SeriesPracticeCatalogDto(total, subjectList, topicList);
    }

    public async Task<List<SeriesPracticeSourceQuestion>> SelectPracticeQuestionsAsync(
        string? subjectId,
        string? topicId,
        string? difficultyId,
        int count,
        CancellationToken cancellationToken = default)
    {
        var selected = await _questionService.SelectPracticeQuestionsWithAnswersAsync(
            subjectId, topicId, difficultyId, count, cancellationToken);

        return selected.Select(q => new SeriesPracticeSourceQuestion(
            q.Id,
            q.QuestionText,
            q.Type.ToString(),
            q.Options.Select(o => new SeriesPracticeOptionSource(o.Id, o.Text)).ToList(),
            q.CodeSnippet,
            q.ImageUrl,
            q.CorrectAnswer,
            q.CorrectOptions ?? new List<string>(),
            q.Explanation)).ToList();
    }

    public async Task<SeriesAnalyticsSummaryDto> GetSeriesAnalyticsAsync(
        ExamSeries series,
        List<Exam> exams,
        CancellationToken cancellationToken = default)
    {
        var examIds = exams
            .SelectMany(e => new[] { e.ExamId, e.Id })
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        int enrolled = await GetSeriesEnrollmentCountAsync(series.SeriesId, cancellationToken);
        if (examIds.Count == 0)
        {
            return new SeriesAnalyticsSummaryDto(
                series.SeriesId,
                series.Title,
                0,
                0,
                series.Materials?.Count ?? 0,
                enrolled,
                0,
                0,
                0,
                0);
        }

        var attempts = await _attemptDb.ExamAttempts
            .Find(Builders<ExamAttempt>.Filter.In(a => a.ExamId, examIds))
            .Project(a => new { a.StudentId })
            .ToListAsync(cancellationToken);

        var results = await _resultDb.Results
            .Find(Builders<ExamResult>.Filter.And(
                Builders<ExamResult>.Filter.In(r => r.ExamId, examIds),
                Builders<ExamResult>.Filter.Eq(r => r.IsAwaitingAnswerKey, false)))
            .Project(r => new { r.Percentage })
            .ToListAsync(cancellationToken);

        int uniqueStudents = attempts.Select(a => a.StudentId).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().Count();
        double avgPct = results.Count > 0 ? Math.Round(results.Average(r => r.Percentage), 2) : 0;
        double participation = enrolled > 0 ? Math.Round(Math.Min(100.0, uniqueStudents * 100.0 / enrolled), 2) : 0;

        return new SeriesAnalyticsSummaryDto(
            series.SeriesId,
            series.Title,
            exams.Count,
            exams.Count(e => e.Status is ExamStatus.Published or ExamStatus.Scheduled or ExamStatus.Active or ExamStatus.Completed),
            series.Materials?.Count ?? 0,
            enrolled,
            attempts.Count,
            uniqueStudents,
            avgPct,
            participation);
    }
}
