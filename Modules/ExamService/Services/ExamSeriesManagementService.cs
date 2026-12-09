using System.Security.Cryptography;
using System.Text.RegularExpressions;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using Microsoft.EntityFrameworkCore;
using MongoDB.Bson;
using MongoDB.Driver;
using ExamService.Models;

namespace ExamService.Services
{
    public partial class ExamSeriesManagementService
    {
        private readonly MongoDbService _mongoDb;
        private readonly IExamSeriesAccessAndContentPort? _seriesPort;
        private readonly IStudyActivityRecorderPort? _studyRecorder;
        private readonly IDbContextFactory<PlatformRelationalDbContext>? _relationalDbFactory;
        private readonly IStaffScopeAuthorizationPort? _scopeAuth;

        public ExamSeriesManagementService(
            MongoDbService mongoDb,
            IExamSeriesAccessAndContentPort? seriesPort = null,
            IStudyActivityRecorderPort? studyRecorder = null,
            IDbContextFactory<PlatformRelationalDbContext>? relationalDbFactory = null,
            IStaffScopeAuthorizationPort? scopeAuth = null)
        {
            _mongoDb = mongoDb;
            _seriesPort = seriesPort;
            _studyRecorder = studyRecorder;
            _relationalDbFactory = relationalDbFactory;
            _scopeAuth = scopeAuth;
        }

        public async Task<ExamSeries> CreateSeriesAsync(CreateExamSeriesRequest request, string userId)
        {
            string seriesId = string.Empty;
            for (int i = 0; i < 15; i++)
            {
                var candidate = $"EXS-{RandomNumberGenerator.GetInt32(100_000, 1_000_000)}";
                if (!await _mongoDb.ExamSeries.Find(s => s.SeriesId == candidate).AnyAsync())
                {
                    seriesId = candidate;
                    break;
                }
            }
            if (string.IsNullOrEmpty(seriesId))
                seriesId = $"EXS-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";

            var series = new ExamSeries
            {
                SeriesId = seriesId,
                Title = request.Title.Trim(),
                Description = request.Description ?? string.Empty,
                ThumbnailUrl = request.ThumbnailUrl?.Trim() ?? string.Empty,
                Price = request.Price,
                DiscountPrice = request.DiscountPrice,
                IsPublished = request.IsPublished ?? false,
                ExamIds = (request.ExamIds ?? new List<string>()).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList(),
                AssignedQuestionCategoryIds = CleanScopeIds(request.AssignedQuestionCategoryIds),
                AssignedQuestionSubjectIds = CleanScopeIds(request.AssignedQuestionSubjectIds),
                CreatedBy = userId,
                CreatedAt = DateTime.UtcNow
            };

            await _mongoDb.ExamSeries.InsertOneAsync(series);
            if (_seriesPort != null)
                await _seriesPort.SyncSeriesCatalogSqlAsync(series);
            return series;
        }

        public async Task<List<ExamSeries>> GetAllSeriesAsync(bool publishedOnly = false, string? search = null)
        {
            var builder = Builders<ExamSeries>.Filter;
            var filter = publishedOnly
                ? builder.Eq(s => s.IsPublished, true)
                : builder.Ne(s => s.SeriesId, null);

            if (!string.IsNullOrWhiteSpace(search))
            {
                var escaped = Regex.Escape(search.Trim());
                var regex = new BsonRegularExpression(escaped, "i");
                filter &= builder.Or(
                    builder.Regex(s => s.SeriesId, regex),
                    builder.Regex(s => s.Id, regex),
                    builder.Regex(s => s.Title, regex),
                    builder.Regex(s => s.Description, regex)
                );
            }

            return await _mongoDb.ExamSeries
                .Find(filter)
                .SortByDescending(s => s.CreatedAt)
                .ToListAsync();
        }

        public async Task<ExamSeries?> GetSeriesByIdAsync(string seriesId)
        {
            return await _mongoDb.ExamSeries
                .Find(s => s.SeriesId == seriesId)
                .FirstOrDefaultAsync();
        }

        public async Task<bool> UpdateSeriesAsync(string seriesId, UpdateExamSeriesRequest request)
        {
            var update = Builders<ExamSeries>.Update
                .Set(s => s.Title, request.Title.Trim())
                .Set(s => s.Description, request.Description ?? string.Empty)
                .Set(s => s.ThumbnailUrl, request.ThumbnailUrl?.Trim() ?? string.Empty)
                .Set(s => s.Price, request.Price)
                .Set(s => s.DiscountPrice, request.DiscountPrice)
                .Set(s => s.IsPublished, request.IsPublished)
                .Set(s => s.UpdatedAt, DateTime.UtcNow);

            if (request.ExamIds != null)
            {
                var cleanExamIds = request.ExamIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList();
                update = update.Set(s => s.ExamIds, cleanExamIds);
            }
            if (request.AssignedQuestionCategoryIds != null)
            {
                update = update.Set(s => s.AssignedQuestionCategoryIds, CleanScopeIds(request.AssignedQuestionCategoryIds));
            }
            if (request.AssignedQuestionSubjectIds != null)
            {
                update = update.Set(s => s.AssignedQuestionSubjectIds, CleanScopeIds(request.AssignedQuestionSubjectIds));
            }

            var result = await _mongoDb.ExamSeries.UpdateOneAsync(s => s.SeriesId == seriesId, update);
            if (result.MatchedCount > 0 && _seriesPort != null)
            {
                var updated = await GetSeriesByIdAsync(seriesId);
                if (updated != null) await _seriesPort.SyncSeriesCatalogSqlAsync(updated);
            }
            return result.MatchedCount > 0;
        }

        private static List<string> CleanScopeIds(IEnumerable<string>? ids) =>
            (ids ?? Enumerable.Empty<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToList();

        public async Task<bool> UpdateSeriesQuestionScopeAsync(
            string seriesId,
            IEnumerable<string>? categoryIds,
            IEnumerable<string>? subjectIds,
            CancellationToken ct = default)
        {
            var update = Builders<ExamSeries>.Update
                .Set(s => s.AssignedQuestionCategoryIds, CleanScopeIds(categoryIds))
                .Set(s => s.AssignedQuestionSubjectIds, CleanScopeIds(subjectIds))
                .Set(s => s.UpdatedAt, DateTime.UtcNow);
            var result = await _mongoDb.ExamSeries.UpdateOneAsync(s => s.SeriesId == seriesId, update, cancellationToken: ct);
            return result.MatchedCount > 0;
        }

        public async Task<bool> SetPublishedStatusAsync(string seriesId, bool isPublished)
        {
            var update = Builders<ExamSeries>.Update
                .Set(s => s.IsPublished, isPublished)
                .Set(s => s.UpdatedAt, DateTime.UtcNow);
            var result = await _mongoDb.ExamSeries.UpdateOneAsync(s => s.SeriesId == seriesId, update);
            if (result.MatchedCount > 0 && _seriesPort != null)
            {
                var updated = await GetSeriesByIdAsync(seriesId);
                if (updated != null) await _seriesPort.SyncSeriesCatalogSqlAsync(updated);
            }
            return result.MatchedCount > 0;
        }

        public async Task<List<ExamSeries>> GetContainingSeriesAsync(string examId)
        {
            if (string.IsNullOrWhiteSpace(examId)) return new List<ExamSeries>();
            return await _mongoDb.ExamSeries
                .Find(Builders<ExamSeries>.Filter.AnyEq(s => s.ExamIds, examId))
                .ToListAsync();
        }

        public async Task<bool> DeleteSeriesAsync(string seriesId)
        {
            var result = await _mongoDb.ExamSeries.DeleteOneAsync(s => s.SeriesId == seriesId);
            if (result.DeletedCount <= 0)
                return false;

            var orphanedExams = await _mongoDb.Exams
                .Find(e => e.ExamSeriesId == seriesId)
                .Project(e => new { e.Id, e.ExamId })
                .ToListAsync();

            if (orphanedExams.Count > 0)
            {
                await _mongoDb.Exams.UpdateManyAsync(
                    e => e.ExamSeriesId == seriesId,
                    Builders<Exam>.Update
                        .Set(e => e.ExamSeriesId, string.Empty)
                        .Set(e => e.UpdatedAt, DateTime.UtcNow));

                if (_seriesPort != null)
                {
                    foreach (var ex in orphanedExams)
                    {
                        var canonical = string.IsNullOrWhiteSpace(ex.ExamId) ? ex.Id : ex.ExamId;
                        if (!string.IsNullOrWhiteSpace(canonical))
                            await _seriesPort.RemoveExamSeriesMappingSqlAsync(canonical);
                    }
                }
            }

            return true;
        }

        public async Task<(bool Success, string Message)> AddExamToSeriesAsync(string seriesId, string examId)
        {
            var series = await GetSeriesByIdAsync(seriesId);
            if (series == null) return (false, "Exam Series not found.");
            if (series.IsArchived) return (false, "Cannot add exams to an archived Exam Series.");

            var exam = await _mongoDb.Exams.Find(e => e.ExamId == examId || e.Id == examId).FirstOrDefaultAsync();
            if (exam == null) return (false, "Exam not found.");

            var canonicalExamId = string.IsNullOrWhiteSpace(exam.ExamId) ? exam.Id : exam.ExamId;

            if (!string.IsNullOrWhiteSpace(exam.ExamSeriesId) &&
                !string.Equals(exam.ExamSeriesId, series.SeriesId, StringComparison.Ordinal))
            {
                return (false, $"Exam '{canonicalExamId}' already belongs to Exam Series '{exam.ExamSeriesId}'. An exam must belong to exactly one Exam Series.");
            }

            var conflictingOtherSeries = await _mongoDb.ExamSeries
                .Find(s => s.SeriesId != series.SeriesId &&
                           (s.ExamIds.Contains(canonicalExamId) || s.ExamIds.Contains(exam.Id) || s.ExamIds.Contains(examId)))
                .Project(s => s.SeriesId)
                .FirstOrDefaultAsync();
            if (!string.IsNullOrWhiteSpace(conflictingOtherSeries))
            {
                return (false, $"Exam '{canonicalExamId}' is already linked to Exam Series '{conflictingOtherSeries}'.");
            }

            if (series.ExamIds.Contains(canonicalExamId) || series.ExamIds.Contains(examId))
                return (false, "Exam is already added to this series.");

            await _mongoDb.Exams.UpdateOneAsync(
                e => e.Id == exam.Id,
                Builders<Exam>.Update
                    .Set(e => e.ExamSeriesId, series.SeriesId)
                    .Set(e => e.UpdatedAt, DateTime.UtcNow));

            exam.ExamSeriesId = series.SeriesId;

            await _mongoDb.ExamSeries.UpdateOneAsync(
                s => s.Id == series.Id,
                Builders<ExamSeries>.Update
                    .AddToSet(s => s.ExamIds, canonicalExamId)
                    .Set(s => s.UpdatedAt, DateTime.UtcNow));

            if (_seriesPort != null)
                await _seriesPort.SyncExamSeriesMappingSqlAsync(exam);

            return (true, "Exam added to series successfully.");
        }

        public async Task<(bool Success, string Message)> RemoveExamFromSeriesAsync(string seriesId, string examId)
        {
            var update = Builders<ExamSeries>.Update
                .Pull(s => s.ExamIds, examId)
                .Set(s => s.UpdatedAt, DateTime.UtcNow);

            var result = await _mongoDb.ExamSeries.UpdateOneAsync(s => s.SeriesId == seriesId, update);
            if (result.MatchedCount == 0) return (false, "Exam Series not found.");
            return (result.ModifiedCount > 0, result.ModifiedCount > 0 ? "Exam removed from series." : "Exam was not in this series.");
        }
    }
}
