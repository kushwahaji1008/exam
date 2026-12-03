using System.Security.Cryptography;
using System.Text.RegularExpressions;
using MongoDB.Bson;
using MongoDB.Driver;
using ExamService.Models;

namespace ExamService.Services
{
    public class ExamSeriesManagementService
    {
        private readonly MongoDbService _mongoDb;

        public ExamSeriesManagementService(MongoDbService mongoDb)
        {
            _mongoDb = mongoDb;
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
                CreatedBy = userId,
                CreatedAt = DateTime.UtcNow
            };

            await _mongoDb.ExamSeries.InsertOneAsync(series);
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

            var result = await _mongoDb.ExamSeries.UpdateOneAsync(s => s.SeriesId == seriesId, update);
            return result.MatchedCount > 0;
        }

        public async Task<bool> SetPublishedStatusAsync(string seriesId, bool isPublished)
        {
            var update = Builders<ExamSeries>.Update
                .Set(s => s.IsPublished, isPublished)
                .Set(s => s.UpdatedAt, DateTime.UtcNow);
            var result = await _mongoDb.ExamSeries.UpdateOneAsync(s => s.SeriesId == seriesId, update);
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
            return result.DeletedCount > 0;
        }

        public async Task<(bool Success, string Message)> AddExamToSeriesAsync(string seriesId, string examId)
        {
            var series = await GetSeriesByIdAsync(seriesId);
            if (series == null) return (false, "Exam Series not found.");

            var exam = await _mongoDb.Exams.Find(e => e.ExamId == examId || e.Id == examId).FirstOrDefaultAsync();
            if (exam == null) return (false, "Exam not found.");

            var canonicalExamId = string.IsNullOrWhiteSpace(exam.ExamId) ? exam.Id : exam.ExamId;
            if (series.ExamIds.Contains(canonicalExamId) || series.ExamIds.Contains(examId))
                return (false, "Exam is already added to this series.");

            var update = Builders<ExamSeries>.Update
                .AddToSet(s => s.ExamIds, canonicalExamId)
                .Set(s => s.UpdatedAt, DateTime.UtcNow);

            var result = await _mongoDb.ExamSeries.UpdateOneAsync(s => s.SeriesId == seriesId, update);
            return (result.MatchedCount > 0, result.MatchedCount > 0 ? "Exam added successfully." : "Failed to add exam.");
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
