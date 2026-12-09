using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Common;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using ExamPlatform.BuildingBlocks.Security;
using Microsoft.EntityFrameworkCore;
using MongoDB.Bson;
using MongoDB.Driver;
using QuestionBankService.Domain;
using QuestionBankService.Models;
using Tag = QuestionBankService.Models.Tag;

namespace QuestionBankService.Services
{
    public sealed class CachedQuestionListEnvelope
    {
        public List<Question> Items { get; set; } = new();
    }

    public partial class QuestionService
    {
        private static readonly TimeSpan QuestionBundleCacheTtl = TimeSpan.FromMinutes(2);

        private readonly MongoDbService _mongoDb;
        private readonly IPlatformCache? _cache;
        private readonly IBackgroundJobQueue? _backgroundJobQueue;
        private readonly IDbContextFactory<PlatformRelationalDbContext>? _relationalDbFactory;

        public QuestionService(
            MongoDbService mongoDb,
            IPlatformCache? cache = null,
            IBackgroundJobQueue? backgroundJobQueue = null,
            IDbContextFactory<PlatformRelationalDbContext>? relationalDbFactory = null)
        {
            _mongoDb = mongoDb;
            _cache = cache;
            _backgroundJobQueue = backgroundJobQueue;
            _relationalDbFactory = relationalDbFactory;
        }

        private async Task InvalidateQuestionBundleCacheAsync()
        {
            if (_cache != null)
                await _cache.IncrementGenerationAsync("qb");
        }

        private static string ComputeIdsHash(IEnumerable<string> orderedUniqueIds)
        {
            var joined = string.Join('|', orderedUniqueIds);
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(joined));
            return Convert.ToHexString(hash)[..24].ToLowerInvariant();
        }

        #region 1. Questions (CRUD)

        private static (string? CorrectAnswer, List<string> CorrectOptions) NormalizeQuestionAnswerFields(
            string? rawCorrectAnswer,
            IEnumerable<string>? rawCorrectOptions)
        {
            var opts = (rawCorrectOptions ?? Enumerable.Empty<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var ans = string.IsNullOrWhiteSpace(rawCorrectAnswer) ? null : rawCorrectAnswer.Trim();

            if (ans == null && opts.Count == 1)
                ans = opts[0];
            else if (ans != null && opts.Count == 0 && !ans.Contains(','))
                opts.Add(ans);

            return (ans, opts);
        }

        public async Task<Question> CreateQuestionAsync(CreateQuestionRequest request, string createdBy)
        {
            var (normAns, normOpts) = NormalizeQuestionAnswerFields(request.CorrectAnswer, request.CorrectOptions);
            var question = new Question
            {
                QuestionText = request.QuestionText,
                QuestionTextHi = NullIfWhiteSpace(request.QuestionTextHi),
                Instructions = NullIfWhiteSpace(request.Instructions),
                InstructionsHi = NullIfWhiteSpace(request.InstructionsHi),
                Type = request.Type,
                Options = request.Options ?? new List<QuestionOption>(),
                Translations = request.Translations ?? new Dictionary<string, QuestionTranslationContent>(StringComparer.OrdinalIgnoreCase),
                CorrectAnswer = normAns,
                CorrectOptions = normOpts,
                Explanation = string.IsNullOrWhiteSpace(request.Explanation) ? null : request.Explanation.Trim(),
                ExplanationHi = NullIfWhiteSpace(request.ExplanationHi),
                DifficultyId = request.DifficultyId,
                CategoryId = request.CategoryId,
                SubjectId = request.SubjectId,
                TopicId = request.TopicId,
                SubtopicId = request.SubtopicId,
                ChapterId = request.ChapterId,
                ExamSeriesId = request.ExamSeriesId,
                CourseId = request.CourseId,
                Language = string.IsNullOrWhiteSpace(request.Language) ? "en" : request.Language.Trim(),
                DefaultMarks = request.DefaultMarks > 0 ? request.DefaultMarks : 1.0,
                DefaultNegativeMarks = Math.Max(0, request.DefaultNegativeMarks),
                Tags = request.Tags ?? new List<string>(),
                ImageUrl = request.ImageUrl,
                CodeSnippet = request.CodeSnippet,
                MatchPairs = request.MatchPairs ?? new List<MatchPair>(),
                AssertionText = request.AssertionText,
                AssertionTextHi = NullIfWhiteSpace(request.AssertionTextHi),
                ReasonText = request.ReasonText,
                ReasonTextHi = NullIfWhiteSpace(request.ReasonTextHi),
                NumericalAnswer = request.NumericalAnswer,
                NumericalTolerance = request.NumericalTolerance,
                NumericalUnit = request.NumericalUnit,
                PassageId = request.PassageId,
                PassageText = request.PassageText,
                PassageTextHi = NullIfWhiteSpace(request.PassageTextHi),
                CreatedBy = createdBy,
                CreatedAt = DateTime.UtcNow,
                Status = QuestionStatus.Draft,
                Version = 1,
                IsActive = true
            };
            NormalizeBilingualQuestion(question);
            question.ContentHash = ComputeContentHash(question);

            await _mongoDb.Questions.InsertOneAsync(question);
            await SyncPartitionDocumentsAsync(new[] { question });
            return question;
        }

        public async Task<List<Question>> GetAllQuestionsAsync(
            string? categoryId = null,
            string? difficultyId = null,
            string? subjectId = null,
            string? topicId = null,
            QuestionStatus? status = null,
            QuestionType? type = null,
            string? search = null,
            bool includeArchived = false,
            int? page = null,
            int? pageSize = null,
            string? ownerFilterUserId = null)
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
            if (!string.IsNullOrEmpty(categoryId))
                filters.Add(fb.Eq(q => q.CategoryId, categoryId));
            if (!string.IsNullOrEmpty(difficultyId))
                filters.Add(fb.Eq(q => q.DifficultyId, difficultyId));
            if (!string.IsNullOrEmpty(subjectId))
                filters.Add(fb.Eq(q => q.SubjectId, subjectId));
            if (!string.IsNullOrEmpty(topicId))
                filters.Add(fb.Eq(q => q.TopicId, topicId));
            if (status.HasValue)
                filters.Add(fb.Eq(q => q.Status, status.Value));
            if (type.HasValue)
                filters.Add(fb.Eq(q => q.Type, type.Value));
            if (!string.IsNullOrWhiteSpace(search))
            {
                var escaped = Regex.Escape(search.Trim());
                var rx = new BsonRegularExpression(escaped, "i");
                filters.Add(fb.Or(
                    fb.Regex(q => q.QuestionText, rx),
                    fb.Regex(q => q.QuestionTextHi, rx)));
            }

            var filter = filters.Count > 0 ? fb.And(filters) : fb.Empty;
            var query = _mongoDb.Questions.Find(filter).SortByDescending(q => q.CreatedAt);

            if (page.HasValue || pageSize.HasValue)
            {
                int p = Math.Max(1, page ?? 1);
                int ps = Math.Clamp(pageSize ?? 20, 1, 200);
                return await query.Skip((p - 1) * ps).Limit(ps).ToListAsync();
            }

            return await query.ToListAsync();
        }

        public async Task<Question?> GetQuestionByIdAsync(string questionId)
        {
            return await _mongoDb.Questions.Find(q => q.Id == questionId).FirstOrDefaultAsync();
        }

        public async Task<bool> UpdateQuestionAsync(string questionId, Question updatedQuestion, string? updatedBy = null)
        {
            var existing = await GetQuestionByIdAsync(questionId);
            if (existing == null) return false;

            updatedQuestion.Id = existing.Id;
            updatedQuestion.CreatedBy = existing.CreatedBy;
            updatedQuestion.CreatedAt = existing.CreatedAt;
            updatedQuestion.UpdatedBy = updatedBy ?? existing.UpdatedBy;
            updatedQuestion.UpdatedAt = DateTime.UtcNow;
            updatedQuestion.IsDeleted = existing.IsDeleted;
            updatedQuestion.DeletedAt = existing.DeletedAt;
            updatedQuestion.DeletedBy = existing.DeletedBy;
            NormalizeBilingualQuestion(updatedQuestion);
            updatedQuestion.ContentHash = ComputeContentHash(updatedQuestion);

            var result = await _mongoDb.Questions.ReplaceOneAsync(q => q.Id == questionId, updatedQuestion);
            if (result.MatchedCount > 0)
            {
                await SyncPartitionDocumentsAsync(new[] { updatedQuestion });
                await InvalidateQuestionBundleCacheAsync();
            }
            return result.MatchedCount > 0;
        }

        public async Task<bool> PatchQuestionAsync(string questionId, object patchData, string? updatedBy = null)
        {
            if (patchData == null) return false;
            var existing = await GetQuestionByIdAsync(questionId);
            if (existing == null) return false;

            try
            {
                var json = JsonSerializer.Serialize(patchData);
                var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);
                if (data == null || data.Count == 0) return false;

                var updates = new List<UpdateDefinition<Question>>();
                foreach (var kvp in data)
                {
                    var v = kvp.Value;
                    switch (kvp.Key.ToLowerInvariant())
                    {
                        case "questiontext" when v.ValueKind == JsonValueKind.String:
                            var qt = v.GetString();
                            if (!string.IsNullOrWhiteSpace(qt))
                                updates.Add(Builders<Question>.Update.Set(q => q.QuestionText, qt));
                            break;
                        case "questiontexthi":
                            updates.Add(Builders<Question>.Update.Set(q => q.QuestionTextHi, v.ValueKind == JsonValueKind.Null ? null : v.GetString()));
                            break;
                        case "instructions":
                            updates.Add(Builders<Question>.Update.Set(q => q.Instructions, v.ValueKind == JsonValueKind.Null ? null : v.GetString()));
                            break;
                        case "instructionshi":
                            updates.Add(Builders<Question>.Update.Set(q => q.InstructionsHi, v.ValueKind == JsonValueKind.Null ? null : v.GetString()));
                            break;
                        case "imageurl":
                            updates.Add(Builders<Question>.Update.Set(q => q.ImageUrl, v.ValueKind == JsonValueKind.Null ? null : v.GetString()));
                            break;
                        case "codesnippet":
                            updates.Add(Builders<Question>.Update.Set(q => q.CodeSnippet, v.ValueKind == JsonValueKind.Null ? null : v.GetString()));
                            break;
                        case "correctanswer":
                            updates.Add(Builders<Question>.Update.Set(q => q.CorrectAnswer, v.ValueKind == JsonValueKind.Null ? null : v.GetString()));
                            break;
                        case "correctoptions" when v.ValueKind == JsonValueKind.Array:
                            updates.Add(Builders<Question>.Update.Set(q => q.CorrectOptions,
                                v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()));
                            break;
                        case "explanation":
                            updates.Add(Builders<Question>.Update.Set(q => q.Explanation, v.ValueKind == JsonValueKind.Null ? null : v.GetString()));
                            break;
                        case "explanationhi":
                            updates.Add(Builders<Question>.Update.Set(q => q.ExplanationHi, v.ValueKind == JsonValueKind.Null ? null : v.GetString()));
                            break;
                        case "passagetext":
                            updates.Add(Builders<Question>.Update.Set(q => q.PassageText, v.ValueKind == JsonValueKind.Null ? null : v.GetString()));
                            break;
                        case "passagetexthi":
                            updates.Add(Builders<Question>.Update.Set(q => q.PassageTextHi, v.ValueKind == JsonValueKind.Null ? null : v.GetString()));
                            break;
                        case "assertiontext":
                            updates.Add(Builders<Question>.Update.Set(q => q.AssertionText, v.ValueKind == JsonValueKind.Null ? null : v.GetString()));
                            break;
                        case "assertiontexthi":
                            updates.Add(Builders<Question>.Update.Set(q => q.AssertionTextHi, v.ValueKind == JsonValueKind.Null ? null : v.GetString()));
                            break;
                        case "reasontext":
                            updates.Add(Builders<Question>.Update.Set(q => q.ReasonText, v.ValueKind == JsonValueKind.Null ? null : v.GetString()));
                            break;
                        case "reasontexthi":
                            updates.Add(Builders<Question>.Update.Set(q => q.ReasonTextHi, v.ValueKind == JsonValueKind.Null ? null : v.GetString()));
                            break;
                        case "numericalunit":
                            updates.Add(Builders<Question>.Update.Set(q => q.NumericalUnit, v.ValueKind == JsonValueKind.Null ? null : v.GetString()));
                            break;
                        case "numericalanswer":
                            updates.Add(Builders<Question>.Update.Set(q => q.NumericalAnswer, v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var na) ? na : null));
                            break;
                        case "numericaltolerance":
                            updates.Add(Builders<Question>.Update.Set(q => q.NumericalTolerance, v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var nt) ? nt : null));
                            break;
                        case "options" when v.ValueKind == JsonValueKind.Array:
                            var parsedOpts = JsonSerializer.Deserialize<List<QuestionOption>>(v.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new List<QuestionOption>();
                            updates.Add(Builders<Question>.Update.Set(q => q.Options, parsedOpts));
                            break;
                        case "matchpairs" when v.ValueKind == JsonValueKind.Array:
                            var parsedPairs = JsonSerializer.Deserialize<List<MatchPair>>(v.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new List<MatchPair>();
                            updates.Add(Builders<Question>.Update.Set(q => q.MatchPairs, parsedPairs));
                            break;
                        case "translations" when v.ValueKind == JsonValueKind.Object:
                            var parsedTranslations = JsonSerializer.Deserialize<Dictionary<string, QuestionTranslationContent>>(v.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
                            updates.Add(Builders<Question>.Update.Set(q => q.Translations, parsedTranslations));
                            break;
                        case "difficultyid" when v.ValueKind == JsonValueKind.String:
                            updates.Add(Builders<Question>.Update.Set(q => q.DifficultyId, v.GetString() ?? string.Empty));
                            break;
                        case "categoryid":
                            updates.Add(Builders<Question>.Update.Set(q => q.CategoryId, v.ValueKind == JsonValueKind.Null ? null : v.GetString()));
                            break;
                        case "subjectid":
                            updates.Add(Builders<Question>.Update.Set(q => q.SubjectId, v.ValueKind == JsonValueKind.Null ? null : v.GetString()));
                            break;
                        case "topicid":
                            updates.Add(Builders<Question>.Update.Set(q => q.TopicId, v.ValueKind == JsonValueKind.Null ? null : v.GetString()));
                            break;
                        case "subtopicid":
                            updates.Add(Builders<Question>.Update.Set(q => q.SubtopicId, v.ValueKind == JsonValueKind.Null ? null : v.GetString()));
                            break;
                        case "chapterid":
                            updates.Add(Builders<Question>.Update.Set(q => q.ChapterId, v.ValueKind == JsonValueKind.Null ? null : v.GetString()));
                            break;
                        case "examseriesid":
                            updates.Add(Builders<Question>.Update.Set(q => q.ExamSeriesId, v.ValueKind == JsonValueKind.Null ? null : v.GetString()));
                            break;
                        case "courseid":
                            updates.Add(Builders<Question>.Update.Set(q => q.CourseId, v.ValueKind == JsonValueKind.Null ? null : v.GetString()));
                            break;
                        case "language" when v.ValueKind == JsonValueKind.String:
                            updates.Add(Builders<Question>.Update.Set(q => q.Language, v.GetString() ?? "en"));
                            break;
                        case "defaultmarks" when v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var dm):
                            updates.Add(Builders<Question>.Update.Set(q => q.DefaultMarks, Math.Max(0.25, dm)));
                            break;
                        case "defaultnegativemarks" when v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var dnm):
                            updates.Add(Builders<Question>.Update.Set(q => q.DefaultNegativeMarks, Math.Max(0, dnm)));
                            break;
                        case "tags" when v.ValueKind == JsonValueKind.Array:
                            updates.Add(Builders<Question>.Update.Set(q => q.Tags,
                                v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()));
                            break;
                        case "type":
                            if (v.ValueKind == JsonValueKind.String && Enum.TryParse<QuestionType>(v.GetString(), true, out var tStr))
                                updates.Add(Builders<Question>.Update.Set(q => q.Type, tStr));
                            else if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var tInt) && Enum.IsDefined(typeof(QuestionType), tInt))
                                updates.Add(Builders<Question>.Update.Set(q => q.Type, (QuestionType)tInt));
                            break;
                        case "status":
                            if (v.ValueKind == JsonValueKind.String && Enum.TryParse<QuestionStatus>(v.GetString(), true, out var sStr))
                                updates.Add(Builders<Question>.Update.Set(q => q.Status, sStr));
                            else if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var sInt) && Enum.IsDefined(typeof(QuestionStatus), sInt))
                                updates.Add(Builders<Question>.Update.Set(q => q.Status, (QuestionStatus)sInt));
                            break;
                    }
                }

                if (updates.Count == 0) return false;
                updates.Add(Builders<Question>.Update.Set(q => q.UpdatedAt, DateTime.UtcNow));
                if (updatedBy != null)
                    updates.Add(Builders<Question>.Update.Set(q => q.UpdatedBy, updatedBy));

                var result = await _mongoDb.Questions.UpdateOneAsync(q => q.Id == questionId, Builders<Question>.Update.Combine(updates));
                if (result.MatchedCount > 0)
                {
                    var latest = await GetQuestionByIdAsync(questionId);
                    if (latest != null)
                    {
                        NormalizeBilingualQuestion(latest);
                        latest.ContentHash = ComputeContentHash(latest);
                        await _mongoDb.Questions.ReplaceOneAsync(q => q.Id == questionId, latest);
                        await SyncPartitionDocumentsAsync(new[] { latest });
                    }
                    await InvalidateQuestionBundleCacheAsync();
                }
                return result.MatchedCount > 0;
            }
            catch
            {
                return false;
            }
        }

        public async Task<bool> DeleteQuestionAsync(string questionId, string? deletedBy = null)
        {
            var now = DateTime.UtcNow;
            var update = Builders<Question>.Update
                .Set(q => q.IsActive, false)
                .Set(q => q.IsDeleted, true)
                .Set(q => q.Status, QuestionStatus.Archived)
                .Set(q => q.DeletedAt, now)
                .Set(q => q.DeletedBy, deletedBy)
                .Set(q => q.UpdatedAt, now);

            var result = await _mongoDb.Questions.UpdateOneAsync(q => q.Id == questionId, update);
            if (result.MatchedCount > 0)
            {
                var updated = await GetQuestionByIdAsync(questionId);
                if (updated != null)
                    await SyncPartitionDocumentsAsync(new[] { updated });
                await InvalidateQuestionBundleCacheAsync();
            }
            return result.MatchedCount > 0;
        }

        #endregion

        #region 2. Question Lifecycle

        public async Task<bool> UpdateQuestionStatusAsync(string questionId, QuestionStatus newStatus, string? updatedBy = null)
        {
            var existing = await GetQuestionByIdAsync(questionId);
            if (existing == null || !QuestionDomainRules.CanTransitionStatus(existing.Status, newStatus))
                return false;

            bool active = newStatus != QuestionStatus.Archived;
            var update = Builders<Question>.Update
                .Set(q => q.Status, newStatus)
                .Set(q => q.IsActive, active)
                .Set(q => q.UpdatedAt, DateTime.UtcNow);

            if (updatedBy != null)
                update = update.Set(q => q.UpdatedBy, updatedBy);

            var result = await _mongoDb.Questions.UpdateOneAsync(q => q.Id == questionId, update);
            if (result.MatchedCount > 0)
                await InvalidateQuestionBundleCacheAsync();
            return result.MatchedCount > 0;
        }

        public Task<bool> ArchiveQuestionAsync(string questionId, string? updatedBy = null) =>
            UpdateQuestionStatusAsync(questionId, QuestionStatus.Archived, updatedBy);

        public Task<bool> RestoreQuestionAsync(string questionId, string? updatedBy = null) =>
            UpdateQuestionStatusAsync(questionId, QuestionStatus.Draft, updatedBy);

        public async Task<Question?> DuplicateQuestionAsync(string questionId, string createdBy)
        {
            var existing = await GetQuestionByIdAsync(questionId);
            if (existing == null) return null;

            foreach (var opt in existing.Options)
            {
                opt.Id = Guid.NewGuid().ToString();
            }

            existing.Id = Guid.NewGuid().ToString();
            existing.ParentQuestionId = questionId;
            existing.Status = QuestionStatus.Draft;
            existing.IsActive = true;
            existing.IsExamExclusive = false;
            existing.ExclusiveExamId = null;
            existing.Version = 1;
            existing.CreatedBy = createdBy;
            existing.CreatedAt = DateTime.UtcNow;
            existing.UpdatedBy = null;
            existing.UpdatedAt = null;
            existing.ReviewHistory = new List<ReviewLog>();

            await _mongoDb.Questions.InsertOneAsync(existing);
            return existing;
        }

        #endregion

        #region 3. Question Versions

        public async Task<List<QuestionVersion>> GetQuestionVersionsAsync(string questionId)
        {
            return await _mongoDb.QuestionVersions
                .Find(v => v.OriginalQuestionId == questionId)
                .SortByDescending(v => v.VersionNumber)
                .ToListAsync();
        }

        public async Task<QuestionVersion?> GetQuestionVersionByIdAsync(string versionId)
        {
            return await _mongoDb.QuestionVersions.Find(v => v.Id == versionId).FirstOrDefaultAsync();
        }

        public async Task<QuestionVersion?> CreateQuestionVersionAsync(string questionId, string userId)
        {
            var question = await GetQuestionByIdAsync(questionId);
            if (question == null) return null;

            var snapshot = new QuestionVersion
            {
                OriginalQuestionId = question.Id,
                VersionNumber = question.Version,
                SnapshotData = question,
                CreatedBy = userId,
                CreatedAt = DateTime.UtcNow
            };

            await _mongoDb.QuestionVersions.InsertOneAsync(snapshot);

            var update = Builders<Question>.Update.Inc(q => q.Version, 1).Set(q => q.UpdatedAt, DateTime.UtcNow);
            await _mongoDb.Questions.UpdateOneAsync(q => q.Id == questionId, update);

            return snapshot;
        }

        public async Task<bool> RestoreQuestionVersionAsync(string questionId, string versionId, string userId)
        {
            var version = await GetQuestionVersionByIdAsync(versionId);
            if (version == null || version.OriginalQuestionId != questionId) return false;

            var restoredQuestion = version.SnapshotData;
            restoredQuestion.Id = questionId;
            restoredQuestion.UpdatedBy = userId;
            restoredQuestion.UpdatedAt = DateTime.UtcNow;

            var currentQuestion = await GetQuestionByIdAsync(questionId);
            if (currentQuestion != null) restoredQuestion.Version = currentQuestion.Version + 1;

            var result = await _mongoDb.Questions.ReplaceOneAsync(q => q.Id == questionId, restoredQuestion);
            if (result.MatchedCount > 0)
                await InvalidateQuestionBundleCacheAsync();
            return result.MatchedCount > 0;
        }

        #endregion

        #region 4. Question Options

        public async Task<QuestionOption?> AddQuestionOptionAsync(string questionId, OptionRequest optionRequest)
        {
            var question = await GetQuestionByIdAsync(questionId);
            if (question == null) return null;

            var newOption = new QuestionOption
            {
                Text = optionRequest.Text,
                TextHi = string.IsNullOrWhiteSpace(optionRequest.TextHi) ? null : optionRequest.TextHi.Trim(),
                ImageUrl = optionRequest.ImageUrl
            };
            if (!string.IsNullOrWhiteSpace(newOption.Text))
                newOption.Translations["en"] = newOption.Text.Trim();
            if (!string.IsNullOrWhiteSpace(newOption.TextHi))
                newOption.Translations["hi"] = newOption.TextHi;

            var update = Builders<Question>.Update
                .Push(q => q.Options, newOption)
                .Set(q => q.UpdatedAt, DateTime.UtcNow);

            var result = await _mongoDb.Questions.UpdateOneAsync(q => q.Id == questionId, update);
            if (result.MatchedCount > 0)
                await InvalidateQuestionBundleCacheAsync();
            return result.MatchedCount > 0 ? newOption : null;
        }

        public async Task<bool> UpdateQuestionOptionAsync(string questionId, string optionId, OptionRequest optionRequest)
        {
            var question = await GetQuestionByIdAsync(questionId);
            if (question == null) return false;
            var opt = question.Options.FirstOrDefault(o => o.Id == optionId);
            if (opt == null) return false;

            opt.Text = optionRequest.Text;
            opt.TextHi = string.IsNullOrWhiteSpace(optionRequest.TextHi) ? opt.TextHi : optionRequest.TextHi.Trim();
            opt.ImageUrl = optionRequest.ImageUrl;
            opt.Translations ??= new Dictionary<string, string>();
            if (!string.IsNullOrWhiteSpace(opt.Text)) opt.Translations["en"] = opt.Text.Trim();
            if (!string.IsNullOrWhiteSpace(opt.TextHi)) opt.Translations["hi"] = opt.TextHi;
            question.UpdatedAt = DateTime.UtcNow;

            var result = await _mongoDb.Questions.ReplaceOneAsync(q => q.Id == questionId, question);
            if (result.MatchedCount > 0)
                await InvalidateQuestionBundleCacheAsync();
            return result.MatchedCount > 0;
        }

        public async Task<bool> DeleteQuestionOptionAsync(string questionId, string optionId)
        {
            var question = await GetQuestionByIdAsync(questionId);
            if (question == null) return false;

            int removed = question.Options.RemoveAll(o => o.Id == optionId);
            if (removed == 0) return false;

            question.UpdatedAt = DateTime.UtcNow;

            var result = await _mongoDb.Questions.ReplaceOneAsync(q => q.Id == questionId, question);
            if (result.MatchedCount > 0)
                await InvalidateQuestionBundleCacheAsync();
            return result.MatchedCount > 0;
        }

        #endregion

        #region 5. Categories

        public async Task<List<Category>> GetCategoriesAsync() => await _mongoDb.Categories.Find(_ => true).ToListAsync();
        public async Task<Category?> GetCategoryByIdAsync(string id) => await _mongoDb.Categories.Find(c => c.Id == id).FirstOrDefaultAsync();
        public async Task<Category> CreateCategoryAsync(Category category) { await _mongoDb.Categories.InsertOneAsync(category); return category; }

        public async Task<bool> UpdateCategoryAsync(string id, Category category)
        {
            var existing = await GetCategoryByIdAsync(id);
            if (existing == null) return false;
            category.Id = id;
            category.CreatedAt = existing.CreatedAt;
            var res = await _mongoDb.Categories.ReplaceOneAsync(c => c.Id == id, category);
            return res.MatchedCount > 0;
        }

        public async Task<bool> DeleteCategoryAsync(string id) { var res = await _mongoDb.Categories.DeleteOneAsync(c => c.Id == id); return res.DeletedCount > 0; }

        #endregion

        #region 6. Subjects

        public async Task<List<Subject>> GetSubjectsAsync(string? categoryId = null)
        {
            if (string.IsNullOrWhiteSpace(categoryId) && _cache != null)
            {
                return await _cache.GetOrCreateAsync(
                    "qb:subjects:all",
                    ct => _mongoDb.Subjects.Find(_ => true).SortBy(s => s.Name).ToListAsync(ct),
                    TimeSpan.FromMinutes(5)) ?? new List<Subject>();
            }

            return string.IsNullOrWhiteSpace(categoryId)
                ? await _mongoDb.Subjects.Find(_ => true).SortBy(s => s.Name).ToListAsync()
                : await _mongoDb.Subjects.Find(s => s.CategoryId == categoryId).SortBy(s => s.Name).ToListAsync();
        }

        public async Task<Subject?> GetSubjectByIdAsync(string id) => await _mongoDb.Subjects.Find(s => s.Id == id).FirstOrDefaultAsync();
        public async Task<Subject> CreateSubjectAsync(Subject subject)
        {
            await _mongoDb.Subjects.InsertOneAsync(subject);
            if (_cache != null) await _cache.RemoveAsync("qb:subjects:all");
            return subject;
        }

        public async Task<bool> UpdateSubjectAsync(string id, Subject subject)
        {
            var existing = await GetSubjectByIdAsync(id);
            if (existing == null) return false;
            subject.Id = id;
            subject.CreatedAt = existing.CreatedAt;
            var res = await _mongoDb.Subjects.ReplaceOneAsync(s => s.Id == id, subject);
            if (res.MatchedCount > 0 && _cache != null) await _cache.RemoveAsync("qb:subjects:all");
            return res.MatchedCount > 0;
        }

        public async Task<bool> DeleteSubjectAsync(string id)
        {
            var res = await _mongoDb.Subjects.DeleteOneAsync(s => s.Id == id);
            if (res.DeletedCount > 0 && _cache != null) await _cache.RemoveAsync("qb:subjects:all");
            return res.DeletedCount > 0;
        }

        #endregion

        #region 7. Topics

        public async Task<List<Topic>> GetTopicsAsync(string? subjectId = null) =>
            string.IsNullOrWhiteSpace(subjectId)
                ? await _mongoDb.Topics.Find(_ => true).SortBy(t => t.Name).ToListAsync()
                : await _mongoDb.Topics.Find(t => t.SubjectId == subjectId).SortBy(t => t.Name).ToListAsync();
        public async Task<Topic?> GetTopicByIdAsync(string id) => await _mongoDb.Topics.Find(t => t.Id == id).FirstOrDefaultAsync();
        public async Task<Topic> CreateTopicAsync(Topic topic) { await _mongoDb.Topics.InsertOneAsync(topic); return topic; }

        public async Task<bool> UpdateTopicAsync(string id, Topic topic)
        {
            var existing = await GetTopicByIdAsync(id);
            if (existing == null) return false;
            topic.Id = id;
            topic.CreatedAt = existing.CreatedAt;
            var res = await _mongoDb.Topics.ReplaceOneAsync(t => t.Id == id, topic);
            return res.MatchedCount > 0;
        }

        public async Task<bool> DeleteTopicAsync(string id) { var res = await _mongoDb.Topics.DeleteOneAsync(t => t.Id == id); return res.DeletedCount > 0; }

        #endregion

        #region 8. Difficulty

        public async Task<List<Difficulty>> GetDifficultiesAsync() => await _mongoDb.Difficulties.Find(_ => true).ToListAsync();
        public async Task<Difficulty?> GetDifficultyByIdAsync(string id) => await _mongoDb.Difficulties.Find(d => d.Id == id).FirstOrDefaultAsync();
        public async Task<Difficulty> CreateDifficultyAsync(Difficulty difficulty) { await _mongoDb.Difficulties.InsertOneAsync(difficulty); return difficulty; }

        public async Task<bool> UpdateDifficultyAsync(string id, Difficulty diff)
        {
            diff.Id = id;
            var res = await _mongoDb.Difficulties.ReplaceOneAsync(d => d.Id == id, diff);
            return res.MatchedCount > 0;
        }

        public async Task<bool> DeleteDifficultyAsync(string id) { var res = await _mongoDb.Difficulties.DeleteOneAsync(d => d.Id == id); return res.DeletedCount > 0; }

        #endregion

        #region 9. Tags

        public async Task<List<Tag>> GetTagsAsync() => await _mongoDb.Tags.Find(_ => true).ToListAsync();
        public async Task<Tag?> GetTagByIdAsync(string id) => await _mongoDb.Tags.Find(t => t.Id == id).FirstOrDefaultAsync();
        public async Task<Tag> CreateTagAsync(Tag tag) { await _mongoDb.Tags.InsertOneAsync(tag); return tag; }

        public async Task<bool> UpdateTagAsync(string id, Tag tag)
        {
            tag.Id = id;
            var res = await _mongoDb.Tags.ReplaceOneAsync(t => t.Id == id, tag);
            return res.MatchedCount > 0;
        }

        public async Task<bool> DeleteTagAsync(string id) { var res = await _mongoDb.Tags.DeleteOneAsync(t => t.Id == id); return res.DeletedCount > 0; }

        #endregion

        #region 10. Bulk, Import & Export Operations

        public async Task<List<Question>> GetQuestionsByIdsAsync(List<string> questionIds)
        {
            if (questionIds == null || questionIds.Count == 0) return new List<Question>();

            var uniqueOrdered = questionIds
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToList();
            if (uniqueOrdered.Count == 0) return new List<Question>();

            if (_cache != null)
            {
                var gen = await _cache.GetGenerationAsync("qb");
                var key = $"qb:v{gen}:bundle:{ComputeIdsHash(uniqueOrdered)}";
                var envelope = await _cache.GetOrCreateAsync(
                    key,
                    async ct => new CachedQuestionListEnvelope
                    {
                        Items = await _mongoDb.Questions
                            .Find(Builders<Question>.Filter.In(q => q.Id, uniqueOrdered))
                            .ToListAsync(ct)
                    },
                    QuestionBundleCacheTtl);
                return envelope?.Items ?? new List<Question>();
            }

            var filter = Builders<Question>.Filter.In(q => q.Id, uniqueOrdered);
            return await _mongoDb.Questions.Find(filter).ToListAsync();
        }

        public async Task<long> BulkUpdateStatusAsync(List<string> questionIds, QuestionStatus status, string? ownerUserId = null)
        {
            if (questionIds == null || questionIds.Count == 0) return 0;
            var fb = Builders<Question>.Filter;
            var filter = fb.In(q => q.Id, questionIds);
            if (!string.IsNullOrWhiteSpace(ownerUserId))
                filter = fb.And(filter, fb.Eq(q => q.CreatedBy, ownerUserId));

            var update = Builders<Question>.Update
                .Set(q => q.Status, status)
                .Set(q => q.IsActive, status != QuestionStatus.Archived)
                .Set(q => q.UpdatedAt, DateTime.UtcNow);

            var result = await _mongoDb.Questions.UpdateManyAsync(filter, update);
            if (result.MatchedCount > 0)
                await InvalidateQuestionBundleCacheAsync();
            return result.MatchedCount;
        }

        public async Task<long> BulkDeleteAsync(List<string> questionIds)
        {
            if (questionIds == null || questionIds.Count == 0) return 0;
            var now = DateTime.UtcNow;
            var filter = Builders<Question>.Filter.In(q => q.Id, questionIds);
            var update = Builders<Question>.Update
                .Set(q => q.IsActive, false)
                .Set(q => q.IsDeleted, true)
                .Set(q => q.Status, QuestionStatus.Archived)
                .Set(q => q.DeletedAt, now)
                .Set(q => q.UpdatedAt, now);

            var result = await _mongoDb.Questions.UpdateManyAsync(filter, update);
            if (result.ModifiedCount > 0)
            {
                var updatedDocs = await _mongoDb.Questions.Find(filter).ToListAsync();
                await SyncPartitionDocumentsAsync(updatedDocs);
                await InvalidateQuestionBundleCacheAsync();
            }
            return result.ModifiedCount;
        }

        private const int MaxCsvDataRows = MaxBulkUploadRows;

        public async Task<(int ImportedCount, List<Question> Questions)> ImportQuestionsAsync(JsonElement importData, string createdBy)
        {
            var toInsert = new List<Question>();
            var serializerOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

            if (importData.ValueKind == JsonValueKind.Array)
            {
                var items = JsonSerializer.Deserialize<List<CreateQuestionRequest>>(importData.GetRawText(), serializerOptions) ?? new();
                foreach (var req in items.Where(r => !string.IsNullOrWhiteSpace(r.QuestionText)))
                    toInsert.Add(MapImportRequest(req, createdBy));
            }
            else if (importData.ValueKind == JsonValueKind.Object)
            {
                if (importData.TryGetProperty("questions", out var qArr) && qArr.ValueKind == JsonValueKind.Array)
                {
                    var items = JsonSerializer.Deserialize<List<CreateQuestionRequest>>(qArr.GetRawText(), serializerOptions) ?? new();
                    foreach (var req in items.Where(r => !string.IsNullOrWhiteSpace(r.QuestionText)))
                        toInsert.Add(MapImportRequest(req, createdBy));
                }
                else if (importData.TryGetProperty("csv", out var csvEl) && csvEl.ValueKind == JsonValueKind.String)
                {
                    var (_, entities, _) = await ImportQuestionsFromCsvInternalAsync(
                        csvEl.GetString() ?? string.Empty,
                        createdBy,
                        dryRun: false,
                        skipInvalidRows: true);
                    return (entities.Count, entities);
                }
            }

            if (toInsert.Count > 0)
            {
                foreach (var q in toInsert)
                {
                    NormalizeBilingualQuestion(q);
                    q.ContentHash ??= ComputeContentHash(q);
                }
                foreach (var batch in toInsert.Chunk(MongoBatchChunkSize))
                    await _mongoDb.Questions.InsertManyAsync(batch);
                await SyncPartitionDocumentsAsync(toInsert);
            }

            return (toInsert.Count, toInsert);
        }

        public static (byte[] Bytes, string ContentType, string FileName) GenerateCsvTemplate()
        {
            var sb = new StringBuilder();
            sb.AppendLine("QuestionText,Type,OptionA,OptionB,OptionC,OptionD,OptionE,OptionF,CorrectOption,Explanation,Difficulty,Category,Subject,Topic,CodeSnippet,Status");
            sb.AppendLine(string.Join(",",
                CsvEscape("What is the time complexity of binary search on a sorted array of n elements?"),
                CsvEscape("MCQ"),
                CsvEscape("O(n)"),
                CsvEscape("O(log n)"),
                CsvEscape("O(n log n)"),
                CsvEscape("O(1)"),
                string.Empty,
                string.Empty,
                CsvEscape("B"),
                CsvEscape("Binary search halves the search space on each comparison."),
                CsvEscape("Easy"),
                CsvEscape("Computer Science"),
                CsvEscape("Data Structures & Algorithms"),
                CsvEscape("Searching"),
                string.Empty,
                CsvEscape("Draft")));
            sb.AppendLine(string.Join(",",
                CsvEscape("Which of the following HTTP status codes indicate a client error?"),
                CsvEscape("MultipleCorrect"),
                CsvEscape("400 Bad Request"),
                CsvEscape("201 Created"),
                CsvEscape("404 Not Found"),
                CsvEscape("500 Internal Server Error"),
                string.Empty,
                string.Empty,
                CsvEscape("A|C"),
                CsvEscape("4xx status codes represent client errors."),
                CsvEscape("Medium"),
                CsvEscape("Web Development"),
                CsvEscape("Backend Systems"),
                CsvEscape("HTTP & REST"),
                string.Empty,
                CsvEscape("Published")));
            sb.AppendLine(string.Join(",",
                CsvEscape("In MongoDB, B-tree indexes speed up equality and range queries at the cost of slightly slower writes."),
                CsvEscape("TrueFalse"),
                CsvEscape("True"),
                CsvEscape("False"),
                string.Empty,
                string.Empty,
                string.Empty,
                string.Empty,
                CsvEscape("A"),
                CsvEscape("Indexes speed up reads while adding index-maintenance overhead on writes."),
                CsvEscape("Easy"),
                CsvEscape("Databases"),
                CsvEscape("NoSQL"),
                CsvEscape("Indexing"),
                string.Empty,
                CsvEscape("Published")));
            sb.AppendLine(string.Join(",",
                CsvEscape("The _______ keyword in C# ensures deterministic disposal of IDisposable resources."),
                CsvEscape("FillInTheBlanks"),
                string.Empty,
                string.Empty,
                string.Empty,
                string.Empty,
                string.Empty,
                string.Empty,
                CsvEscape("using"),
                CsvEscape("The using statement invokes Dispose automatically when exiting scope."),
                CsvEscape("Easy"),
                CsvEscape("Programming"),
                CsvEscape("C#"),
                CsvEscape("Resource Management"),
                string.Empty,
                CsvEscape("Draft")));
            sb.AppendLine(string.Join(",",
                CsvEscape("Analyze the function below and state its time complexity in Big-O notation."),
                CsvEscape("CodeEvaluation"),
                string.Empty,
                string.Empty,
                string.Empty,
                string.Empty,
                string.Empty,
                string.Empty,
                CsvEscape("O(n)"),
                CsvEscape("Single loop over n elements takes linear time."),
                CsvEscape("Hard"),
                CsvEscape("Computer Science"),
                CsvEscape("Algorithms"),
                CsvEscape("Complexity Analysis"),
                CsvEscape("int Sum(int[] arr)\n{\n    int total = 0;\n    foreach (var x in arr) total += x;\n    return total;\n}"),
                CsvEscape("Draft")));

            var payloadBytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
            return (payloadBytes, "text/csv; charset=utf-8", "questions_import_template.csv");
        }

        public static (byte[] Bytes, string ContentType, string FileName) GenerateExamSectionCsvTemplate()
        {
            var sb = new StringBuilder();
            sb.AppendLine("Section,QuestionText,Type,OptionA,OptionB,OptionC,OptionD,OptionE,OptionF,Difficulty,CodeSnippet");
            sb.AppendLine(string.Join(",",
                CsvEscape("Section A - Core Concepts"),
                CsvEscape("Which data structure provides O(1) average lookup time by key?"),
                CsvEscape("MCQ"),
                CsvEscape("Linked List"),
                CsvEscape("Hash Table"),
                CsvEscape("Binary Tree"),
                CsvEscape("Stack"),
                string.Empty,
                string.Empty,
                CsvEscape("Easy"),
                string.Empty));
            sb.AppendLine(string.Join(",",
                CsvEscape("Section A - Core Concepts"),
                CsvEscape("Select all valid HTTP idempotent methods."),
                CsvEscape("MultipleCorrect"),
                CsvEscape("GET"),
                CsvEscape("POST"),
                CsvEscape("PUT"),
                CsvEscape("DELETE"),
                string.Empty,
                string.Empty,
                CsvEscape("Medium"),
                string.Empty));
            sb.AppendLine(string.Join(",",
                CsvEscape("Section B - Aptitude & Code"),
                CsvEscape("Binary search requires the input array to be sorted."),
                CsvEscape("TrueFalse"),
                CsvEscape("True"),
                CsvEscape("False"),
                string.Empty,
                string.Empty,
                string.Empty,
                string.Empty,
                CsvEscape("Easy"),
                string.Empty));
            sb.AppendLine(string.Join(",",
                CsvEscape("Section B - Aptitude & Code"),
                CsvEscape("What does the following C# snippet output?"),
                CsvEscape("CodeEvaluation"),
                string.Empty,
                string.Empty,
                string.Empty,
                string.Empty,
                string.Empty,
                string.Empty,
                CsvEscape("Medium"),
                CsvEscape("int[] a = { 1, 2, 3 };\nConsole.WriteLine(a.Sum());")));

            var payloadBytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
            return (payloadBytes, "text/csv; charset=utf-8", "exam_section_questions_template.csv");
        }

        public async Task<(BulkQuestionImportResult Result, List<ExamCsvSectionQuestions> Sections)> ImportExamQuestionsFromCsvAsync(
            string csvContent,
            string createdBy,
            string? examId = null,
            string? targetSectionTitle = null,
            bool dryRun = false,
            bool skipInvalidRows = true)
        {
            var fallbackSection = string.IsNullOrWhiteSpace(targetSectionTitle) ? "Section 1" : targetSectionTitle.Trim();
            var (result, _, groupedSections) = await ImportQuestionsFromCsvInternalAsync(
                csvContent,
                createdBy,
                dryRun,
                skipInvalidRows,
                defaultCategoryId: null,
                defaultSubjectId: null,
                defaultTopicId: null,
                defaultStatus: QuestionStatus.Published,
                isExamExclusive: true,
                exclusiveExamId: examId,
                defaultSectionTitle: fallbackSection);

            return (result, groupedSections);
        }

        public async Task BindExamExclusiveQuestionsAsync(IEnumerable<string> questionIds, string examId)
        {
            var ids = questionIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList();
            if (ids.Count == 0 || string.IsNullOrWhiteSpace(examId)) return;

            var filter = Builders<Question>.Filter.And(
                Builders<Question>.Filter.In(q => q.Id, ids),
                Builders<Question>.Filter.Eq(q => q.IsExamExclusive, true));
            var update = Builders<Question>.Update.Set(q => q.ExclusiveExamId, examId);
            await _mongoDb.Questions.UpdateManyAsync(filter, update);
            await InvalidateQuestionBundleCacheAsync();
        }

        public async Task<RandomSelectionResult> SelectRandomBankQuestionsAsync(
            IReadOnlyList<RandomBankQuestionRule> rules,
            bool onlyPublished = false,
            bool allowPartial = false)
        {
            var response = new RandomSelectionResult { Success = true };
            if (rules == null || rules.Count == 0)
            {
                return new RandomSelectionResult
                {
                    Success = false,
                    Message = "At least one Subject/Topic rule is required."
                };
            }

            var categories = await _mongoDb.Categories.Find(_ => true).ToListAsync();
            var subjects = await _mongoDb.Subjects.Find(_ => true).ToListAsync();
            var topics = await _mongoDb.Topics.Find(_ => true).ToListAsync();
            var difficulties = await _mongoDb.Difficulties.Find(_ => true).ToListAsync();

            // Phase 1: Resolve matching Question Bank ID pools per rule before allocation
            var prepared = new List<(int Index, RandomBankQuestionRule Rule, string RuleLabel, List<string> CandidateIds)>(rules.Count);

            for (int i = 0; i < rules.Count; i++)
            {
                var rule = rules[i];
                if (rule.Count <= 0)
                {
                    return new RandomSelectionResult
                    {
                        Success = false,
                        Message = $"Rule #{i + 1}: Number of questions must be at least 1."
                    };
                }

                var fb = Builders<Question>.Filter;
                var filters = new List<FilterDefinition<Question>>
                {
                    fb.Eq(q => q.IsActive, true),
                    fb.Ne(q => q.IsDeleted, true),
                    fb.Ne(q => q.IsExamExclusive, true),
                    fb.Ne(q => q.Status, QuestionStatus.Archived)
                };

                if (onlyPublished)
                    filters.Add(fb.Eq(q => q.Status, QuestionStatus.Published));

                HashSet<string>? matchedCategoryIds = null;
                if (!string.IsNullOrWhiteSpace(rule.Category))
                {
                    var catQuery = rule.Category.Trim();
                    matchedCategoryIds = categories
                        .Where(c => c.Id.Equals(catQuery, StringComparison.OrdinalIgnoreCase) ||
                                    c.Name.Trim().Equals(catQuery, StringComparison.OrdinalIgnoreCase))
                        .Select(c => c.Id)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    if (matchedCategoryIds.Count == 0)
                    {
                        return new RandomSelectionResult
                        {
                            Success = false,
                            Message = $"No category matching '{catQuery}' found in Question Bank."
                        };
                    }

                    filters.Add(fb.In(q => q.CategoryId, matchedCategoryIds));
                }

                HashSet<string>? matchedSubjectIds = null;
                if (!string.IsNullOrWhiteSpace(rule.Subject))
                {
                    var subQuery = rule.Subject.Trim();
                    matchedSubjectIds = subjects
                        .Where(s =>
                            (matchedCategoryIds == null || matchedCategoryIds.Contains(s.CategoryId)) &&
                            (s.Id.Equals(subQuery, StringComparison.OrdinalIgnoreCase) ||
                             s.Name.Trim().Equals(subQuery, StringComparison.OrdinalIgnoreCase)))
                        .Select(s => s.Id)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    if (matchedSubjectIds.Count == 0 && matchedCategoryIds != null)
                    {
                        // Fallback if Subject exists under another or empty category
                        matchedSubjectIds = subjects
                            .Where(s => s.Id.Equals(subQuery, StringComparison.OrdinalIgnoreCase) ||
                                        s.Name.Trim().Equals(subQuery, StringComparison.OrdinalIgnoreCase))
                            .Select(s => s.Id)
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    }

                    if (matchedSubjectIds.Count == 0)
                    {
                        return new RandomSelectionResult
                        {
                            Success = false,
                            Message = $"No subject matching '{subQuery}' found in Question Bank."
                        };
                    }

                    filters.Add(fb.In(q => q.SubjectId, matchedSubjectIds));
                }

                if (!string.IsNullOrWhiteSpace(rule.Topic))
                {
                    var topQuery = rule.Topic.Trim();
                    var matchedTopicIds = topics
                        .Where(t =>
                            (matchedSubjectIds == null || matchedSubjectIds.Contains(t.SubjectId)) &&
                            (t.Id.Equals(topQuery, StringComparison.OrdinalIgnoreCase) ||
                             t.Name.Trim().Equals(topQuery, StringComparison.OrdinalIgnoreCase)))
                        .Select(t => t.Id)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    if (matchedTopicIds.Count == 0 && matchedSubjectIds != null)
                    {
                        matchedTopicIds = topics
                            .Where(t => t.Id.Equals(topQuery, StringComparison.OrdinalIgnoreCase) ||
                                        t.Name.Trim().Equals(topQuery, StringComparison.OrdinalIgnoreCase))
                            .Select(t => t.Id)
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    }

                    if (matchedTopicIds.Count == 0)
                    {
                        return new RandomSelectionResult
                        {
                            Success = false,
                            Message = $"No topic matching '{topQuery}' found in Question Bank."
                        };
                    }

                    filters.Add(fb.In(q => q.TopicId, matchedTopicIds));
                }

                if (!string.IsNullOrWhiteSpace(rule.Difficulty))
                {
                    var diffQuery = rule.Difficulty.Trim();
                    var diffMatches = difficulties
                        .Where(d => d.Id.Equals(diffQuery, StringComparison.OrdinalIgnoreCase) ||
                                    d.Name.Trim().Equals(diffQuery, StringComparison.OrdinalIgnoreCase))
                        .SelectMany(d => new[] { d.Id, d.Name })
                        .Append(diffQuery)
                        .Where(x => !string.IsNullOrWhiteSpace(x))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Select(m => fb.Regex(q => q.DifficultyId, new BsonRegularExpression($"^{Regex.Escape(m)}$", "i")))
                        .ToList();
                    filters.Add(fb.Or(diffMatches));
                }

                if (rule.QuestionType.HasValue && Enum.IsDefined(typeof(QuestionType), rule.QuestionType.Value))
                {
                    filters.Add(fb.Eq(q => q.Type, (QuestionType)rule.QuestionType.Value));
                }

                var candidateIds = await _mongoDb.Questions
                    .Find(fb.And(filters))
                    .Project(q => q.Id)
                    .ToListAsync();

                var labelParts = new[] { rule.Topic?.Trim(), rule.Subject?.Trim(), rule.Category?.Trim(), rule.Difficulty?.Trim() }
                    .Where(s => !string.IsNullOrEmpty(s))
                    .ToList();
                var ruleLabel = labelParts.Count > 0 ? string.Join(" / ", labelParts) : "Question Bank";

                if (candidateIds.Count == 0)
                {
                    return new RandomSelectionResult
                    {
                        Success = false,
                        Message = $"No matching questions found in Question Bank for '{ruleLabel}'."
                    };
                }

                prepared.Add((i, rule, ruleLabel, candidateIds));
            }

            // Phase 2: Allocate most-constrained rules first (fewest spare questions) so broad rules don't starve narrow topic rules
            var allocationOrder = prepared
                .OrderBy(p => p.CandidateIds.Count - p.Rule.Count)
                .ThenBy(p => p.CandidateIds.Count)
                .ThenBy(p => p.Index)
                .ToList();

            var usedIds = new HashSet<string>();
            var pickedBuckets = new (string SectionTitle, int RequestedCount, List<string> PickedIds)[rules.Count];

            foreach (var item in allocationOrder)
            {
                var remainingIds = item.CandidateIds.Where(id => !usedIds.Contains(id)).ToList();

                if (remainingIds.Count < item.Rule.Count && !allowPartial)
                {
                    return new RandomSelectionResult
                    {
                        Success = false,
                        Message = $"Requested {item.Rule.Count} question(s) for '{item.RuleLabel}', but only {remainingIds.Count} available in Question Bank."
                    };
                }

                var shuffled = remainingIds.ToArray();
                RandomNumberGenerator.Shuffle(shuffled.AsSpan());
                var pickedIds = shuffled.Take(Math.Min(item.Rule.Count, shuffled.Length)).ToList();

                foreach (var id in pickedIds)
                    usedIds.Add(id);

                var secTitle = !string.IsNullOrWhiteSpace(item.Rule.SectionTitle)
                    ? item.Rule.SectionTitle.Trim()
                    : (!string.IsNullOrWhiteSpace(item.Rule.Topic)
                        ? item.Rule.Topic.Trim()
                        : (!string.IsNullOrWhiteSpace(item.Rule.Subject)
                            ? item.Rule.Subject.Trim()
                            : $"Section {item.Index + 1}"));

                pickedBuckets[item.Index] = (secTitle, item.Rule.Count, pickedIds);
            }

            // Phase 3: Hydrate selected Question documents in one query preserving requested rule order
            var allSelectedIds = pickedBuckets.SelectMany(b => b.PickedIds).Distinct().ToList();
            var hydratedById = allSelectedIds.Count > 0
                ? (await _mongoDb.Questions.Find(Builders<Question>.Filter.In(q => q.Id, allSelectedIds)).ToListAsync())
                    .ToDictionary(q => q.Id, StringComparer.Ordinal)
                : new Dictionary<string, Question>();

            foreach (var bucket in pickedBuckets)
            {
                var pickedQuestions = bucket.PickedIds
                    .Select(id => hydratedById.TryGetValue(id, out var q) ? q : null)
                    .Where(q => q != null)
                    .Cast<Question>()
                    .ToList();

                response.Sections.Add(new RandomSelectionSectionResult
                {
                    SectionTitle = bucket.SectionTitle,
                    RequestedCount = bucket.RequestedCount,
                    Questions = pickedQuestions
                });
            }

            int totalPicked = response.Sections.Sum(s => s.Questions.Count);
            response.Message = $"Selected {totalPicked} random question(s) across {response.Sections.Count} section(s).";
            return response;
        }

        public async Task<BulkQuestionImportResult> ImportQuestionsFromCsvAsync(
            string csvContent,
            string createdBy,
            bool dryRun = false,
            bool skipInvalidRows = true,
            string? defaultCategoryId = null,
            string? defaultSubjectId = null,
            string? defaultTopicId = null,
            QuestionStatus? defaultStatus = null)
        {
            var (result, _, _) = await ImportQuestionsFromCsvInternalAsync(
                csvContent, createdBy, dryRun, skipInvalidRows, defaultCategoryId, defaultSubjectId, defaultTopicId, defaultStatus);
            return result;
        }

        private async Task<(BulkQuestionImportResult Result, List<Question> Entities, List<ExamCsvSectionQuestions> Sections)> ImportQuestionsFromCsvInternalAsync(
            string csvContent,
            string createdBy,
            bool dryRun,
            bool skipInvalidRows,
            string? defaultCategoryId = null,
            string? defaultSubjectId = null,
            string? defaultTopicId = null,
            QuestionStatus? defaultStatus = null,
            bool isExamExclusive = false,
            string? exclusiveExamId = null,
            string defaultSectionTitle = "Section 1")
        {
            var result = new BulkQuestionImportResult { DryRun = dryRun };

            int boundedRows = QuestionDomainRules.CountLogicalCsvDataRowsBounded(csvContent, MaxCsvDataRows, out bool exceededPrecheck);
            if (exceededPrecheck)
            {
                var limitMsg = $"CSV exceeds maximum limit of {MaxCsvDataRows} questions per upload.";
                result.TotalRows = boundedRows;
                result.FailedCount = 1;
                result.Errors.Add(new CsvImportErrorDto { RowNumber = 1, Error = limitMsg });
                result.Message = limitMsg;
                result.ErrorReportCsv = QuestionSpreadsheetReader.BuildErrorReportCsv(result.Errors);
                return (result, new List<Question>(), new List<ExamCsvSectionQuestions>());
            }

            List<List<string>> rows;
            try
            {
                rows = ParseCsvRecords(csvContent);
            }
            catch (InvalidOperationException ex)
            {
                result.TotalRows = 0;
                result.FailedCount = 1;
                result.Errors.Add(new CsvImportErrorDto { RowNumber = 1, Error = ex.Message });
                result.Message = ex.Message;
                result.ErrorReportCsv = QuestionSpreadsheetReader.BuildErrorReportCsv(result.Errors);
                return (result, new List<Question>(), new List<ExamCsvSectionQuestions>());
            }

            return await ImportParsedRowsInternalAsync(
                rows,
                "upload.csv",
                createdBy,
                dryRun,
                skipInvalidRows,
                defaultCategoryId,
                defaultSubjectId,
                defaultTopicId,
                defaultStatus,
                isExamExclusive,
                exclusiveExamId,
                defaultSectionTitle);
        }

        private async Task<(BulkQuestionImportResult Result, List<Question> Entities, List<ExamCsvSectionQuestions> Sections)> ImportParsedRowsInternalAsync(
            List<List<string>> rows,
            string fileName,
            string createdBy,
            bool dryRun,
            bool skipInvalidRows,
            string? defaultCategoryId = null,
            string? defaultSubjectId = null,
            string? defaultTopicId = null,
            QuestionStatus? defaultStatus = null,
            bool isExamExclusive = false,
            string? exclusiveExamId = null,
            string defaultSectionTitle = "Section 1",
            string? jobId = null)
        {
            var resolvedJobId = string.IsNullOrWhiteSpace(jobId) ? $"IMP-{Guid.NewGuid():N}"[..16] : jobId;
            var result = new BulkQuestionImportResult { DryRun = dryRun, JobId = resolvedJobId };

            if (rows.Count == 0)
            {
                result.Message = "Uploaded file contains no rows.";
                return (result, new List<Question>(), new List<ExamCsvSectionQuestions>());
            }

            bool hasHeader = LooksLikeCsvHeader(rows[0]);
            var colMap = hasHeader
                ? BuildCsvColumnMap(rows[0])
                : BuildLegacyColumnMap();

            int startRowIdx = hasHeader ? 1 : 0;
            int dataRowCount = rows.Count - startRowIdx;
            if (dataRowCount <= 0)
            {
                result.Message = "Uploaded file contains headers but no question rows.";
                return (result, new List<Question>(), new List<ExamCsvSectionQuestions>());
            }

            if (dataRowCount > MaxCsvDataRows)
            {
                var limitMsg = $"Upload exceeds maximum limit of {MaxCsvDataRows} questions per upload (found {dataRowCount}).";
                result.TotalRows = dataRowCount;
                result.FailedCount = 1;
                result.Errors.Add(new CsvImportErrorDto { RowNumber = 1, Error = limitMsg });
                result.Message = limitMsg;
                result.ErrorReportCsv = QuestionSpreadsheetReader.BuildErrorReportCsv(result.Errors);
                return (result, new List<Question>(), new List<ExamCsvSectionQuestions>());
            }

            if (hasHeader && !colMap.ContainsKey("questiontext") && !colMap.ContainsKey("questiontexten") && !colMap.ContainsKey("questiontexthi"))
            {
                const string missingColMsg = "Missing required 'QuestionText' / 'QuestionText_En' / 'QuestionText_Hi' column in header.";
                result.TotalRows = dataRowCount;
                result.FailedCount = 1;
                result.Errors.Add(new CsvImportErrorDto { RowNumber = 1, Error = missingColMsg });
                result.Message = missingColMsg;
                result.ErrorReportCsv = QuestionSpreadsheetReader.BuildErrorReportCsv(result.Errors);
                return (result, new List<Question>(), new List<ExamCsvSectionQuestions>());
            }

            // Preload taxonomy collections to prevent N+1 queries during bulk import (up to 5,000 rows).
            var existingCategoriesTask = _mongoDb.Categories.Find(_ => true).ToListAsync();
            var existingSubjectsTask = _mongoDb.Subjects.Find(_ => true).ToListAsync();
            var existingTopicsTask = _mongoDb.Topics.Find(_ => true).ToListAsync();
            var existingSubtopicsTask = _mongoDb.Subtopics.Find(_ => true).ToListAsync();
            var existingChaptersTask = _mongoDb.Chapters.Find(_ => true).ToListAsync();
            var existingDifficultiesTask = _mongoDb.Difficulties.Find(_ => true).ToListAsync();
            await Task.WhenAll(existingCategoriesTask, existingSubjectsTask, existingTopicsTask, existingSubtopicsTask, existingChaptersTask, existingDifficultiesTask);

            var existingCategories = await existingCategoriesTask;
            var existingSubjects = await existingSubjectsTask;
            var existingTopics = await existingTopicsTask;
            var existingSubtopics = await existingSubtopicsTask;
            var existingChapters = await existingChaptersTask;
            var existingDifficulties = await existingDifficultiesTask;

            var categoriesById = existingCategories.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
            var categoriesByName = existingCategories
                .GroupBy(c => c.Name.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var pendingCategories = new List<Category>();

            var subjectsById = existingSubjects.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
            var subjectsByName = existingSubjects
                .GroupBy(s => s.Name.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var subjectsByCategoryAndName = existingSubjects
                .GroupBy(s => $"{s.CategoryId ?? string.Empty}|{s.Name.Trim()}", StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var pendingSubjects = new List<Subject>();

            var topicsById = existingTopics.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);
            var topicsByName = existingTopics
                .GroupBy(t => t.Name.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var topicsBySubjectAndName = existingTopics
                .GroupBy(t => $"{t.SubjectId ?? string.Empty}|{t.Name.Trim()}", StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var pendingTopics = new List<Topic>();

            var subtopicsById = existingSubtopics.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
            var subtopicsByName = existingSubtopics
                .GroupBy(s => $"{s.TopicId}|{s.Name.Trim()}", StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var pendingSubtopics = new List<Subtopic>();

            var chaptersById = existingChapters.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
            var chaptersByName = existingChapters
                .GroupBy(c => $"{c.SubjectId ?? string.Empty}|{c.Name.Trim()}", StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var pendingChapters = new List<Chapter>();

            var difficultiesById = existingDifficulties.ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);
            var difficultiesByName = existingDifficulties
                .GroupBy(d => d.Name.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var validQuestions = new List<Question>();
            var rowNumbersForValid = new List<int>();
            var groupedSections = new List<ExamCsvSectionQuestions>();
            var sectionLookup = new Dictionary<string, ExamCsvSectionQuestions>(StringComparer.OrdinalIgnoreCase);

            for (int r = startRowIdx; r < rows.Count; r++)
            {
                int csvRowNumber = r + 1;
                var row = rows[r];
                var rawQuestionText = GetCsvField(row, colMap, "questiontext").Trim();
                if (string.IsNullOrEmpty(rawQuestionText))
                    rawQuestionText = GetCsvField(row, colMap, "questiontexten").Trim();
                if (string.IsNullOrEmpty(rawQuestionText))
                    rawQuestionText = GetCsvField(row, colMap, "questiontexthi").Trim();
                var preview = rawQuestionText.Length > 80
                    ? rawQuestionText[..80] + "..."
                    : rawQuestionText;

                var (question, error, newCategory, newSubject, newTopic, newSubtopic, newChapter) = ParseCsvQuestionRow(
                    row,
                    colMap,
                    createdBy,
                    defaultCategoryId,
                    defaultSubjectId,
                    defaultTopicId,
                    defaultStatus,
                    categoriesById,
                    categoriesByName,
                    subjectsById,
                    subjectsByName,
                    subjectsByCategoryAndName,
                    topicsById,
                    topicsByName,
                    topicsBySubjectAndName,
                    subtopicsById,
                    subtopicsByName,
                    chaptersById,
                    chaptersByName,
                    difficultiesById,
                    difficultiesByName);

                if (error != null || question == null)
                {
                    result.Errors.Add(new CsvImportErrorDto
                    {
                        RowNumber = csvRowNumber,
                        QuestionPreview = preview,
                        Error = error ?? "Invalid row.",
                        Severity = "Error"
                    });
                    continue;
                }

                NormalizeBilingualQuestion(question);
                question.ContentHash = ComputeContentHash(question);

                var availLangs = GetAvailableLanguages(question);
                if (availLangs.Count < 2)
                {
                    result.MissingTranslationCount++;
                    var missing = availLangs.Contains("hi") ? "English" : "Hindi";
                    if (result.Warnings.Count < 500)
                    {
                        result.Warnings.Add(new CsvImportErrorDto
                        {
                            RowNumber = csvRowNumber,
                            QuestionPreview = preview,
                            Field = $"Translation ({missing})",
                            Error = $"{missing} translation missing; controlled fallback will be used.",
                            Severity = "Warning"
                        });
                    }
                }

                if (isExamExclusive)
                {
                    question.IsExamExclusive = true;
                    question.ExclusiveExamId = exclusiveExamId;
                    question.CorrectAnswer = null;
                    question.CorrectOptions.Clear();
                }
                else
                {
                    if (newCategory != null)
                    {
                        categoriesById[newCategory.Id] = newCategory;
                        categoriesByName[newCategory.Name.Trim()] = newCategory;
                        pendingCategories.Add(newCategory);
                    }
                    if (newSubject != null)
                    {
                        subjectsById[newSubject.Id] = newSubject;
                        subjectsByName.TryAdd(newSubject.Name.Trim(), newSubject);
                        subjectsByCategoryAndName[$"{newSubject.CategoryId ?? string.Empty}|{newSubject.Name.Trim()}"] = newSubject;
                        pendingSubjects.Add(newSubject);
                    }
                    if (newTopic != null)
                    {
                        topicsById[newTopic.Id] = newTopic;
                        topicsByName.TryAdd(newTopic.Name.Trim(), newTopic);
                        topicsBySubjectAndName[$"{newTopic.SubjectId ?? string.Empty}|{newTopic.Name.Trim()}"] = newTopic;
                        pendingTopics.Add(newTopic);
                    }
                    if (newSubtopic != null)
                    {
                        subtopicsById[newSubtopic.Id] = newSubtopic;
                        subtopicsByName.TryAdd($"{newSubtopic.TopicId}|{newSubtopic.Name.Trim()}", newSubtopic);
                        pendingSubtopics.Add(newSubtopic);
                    }
                    if (newChapter != null)
                    {
                        chaptersById[newChapter.Id] = newChapter;
                        chaptersByName.TryAdd($"{newChapter.SubjectId ?? string.Empty}|{newChapter.Name.Trim()}", newChapter);
                        pendingChapters.Add(newChapter);
                    }
                }

                var rowSection = GetCsvField(row, colMap, "section").Trim();
                var resolvedSectionTitle = string.IsNullOrWhiteSpace(rowSection) ? defaultSectionTitle : rowSection;
                if (!sectionLookup.TryGetValue(resolvedSectionTitle, out var secGroup))
                {
                    secGroup = new ExamCsvSectionQuestions { SectionTitle = resolvedSectionTitle };
                    sectionLookup[resolvedSectionTitle] = secGroup;
                    groupedSections.Add(secGroup);
                }
                secGroup.Questions.Add(question);

                validQuestions.Add(question);
                rowNumbersForValid.Add(csvRowNumber);
            }

            // Batched duplicate detection (both intra-file and existing bank ContentHashes)
            if (validQuestions.Count > 0 && !isExamExclusive)
            {
                var seenHashes = new HashSet<string>(StringComparer.Ordinal);
                var uniqueHashes = validQuestions
                    .Select(q => q.ContentHash!)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                var dbExistingHashes = new HashSet<string>(StringComparer.Ordinal);
                var hashCheckTasks = uniqueHashes
                    .Chunk(MongoBatchChunkSize)
                    .Select(hashChunk => _mongoDb.Questions
                        .Find(Builders<Question>.Filter.And(
                            Builders<Question>.Filter.Eq(q => q.IsActive, true),
                            Builders<Question>.Filter.Ne(q => q.IsDeleted, true),
                            Builders<Question>.Filter.In(q => q.ContentHash, hashChunk)))
                        .Project(q => q.ContentHash)
                        .ToListAsync());
                var foundChunks = await Task.WhenAll(hashCheckTasks);
                foreach (var found in foundChunks)
                {
                    foreach (var h in found)
                    {
                        if (!string.IsNullOrWhiteSpace(h)) dbExistingHashes.Add(h);
                    }
                }

                for (int idx = 0; idx < validQuestions.Count; idx++)
                {
                    var q = validQuestions[idx];
                    var h = q.ContentHash!;
                    if (!seenHashes.Add(h) || dbExistingHashes.Contains(h))
                    {
                        result.DuplicateCount++;
                        if (result.Warnings.Count < 500)
                        {
                            var prev = q.QuestionText.Length > 70 ? q.QuestionText[..70] + "..." : q.QuestionText;
                            result.Warnings.Add(new CsvImportErrorDto
                            {
                                RowNumber = rowNumbersForValid[idx],
                                QuestionPreview = prev,
                                Field = "Duplicate",
                                Error = "Duplicate question detected (matches intra-file or existing Question Bank entry).",
                                Severity = "Warning"
                            });
                        }
                    }
                }
            }

            result.TotalRows = dataRowCount;
            result.FailedCount = result.Errors.Count;

            if (result.Errors.Count > 0 || result.Warnings.Count > 0)
            {
                result.ErrorReportCsv = QuestionSpreadsheetReader.BuildErrorReportCsv(result.Errors.Concat(result.Warnings));
            }

            if (!skipInvalidRows && result.Errors.Count > 0)
            {
                result.ImportedCount = 0;
                result.Message = $"Import aborted due to {result.Errors.Count} validation error(s). Fix errors or enable 'Skip Invalid Rows'.";
                return (result, new List<Question>(), new List<ExamCsvSectionQuestions>());
            }

            if (dryRun)
            {
                result.ImportedCount = validQuestions.Count;
                result.Questions = validQuestions.Take(50).Select(ToQuestionDto).ToList();
                result.Message = result.Errors.Count == 0
                    ? $"Validation passed for all {validQuestions.Count} question(s) ({result.DuplicateCount} duplicate(s), {result.MissingTranslationCount} missing translation(s))."
                    : $"Validation completed: {validQuestions.Count} valid, {result.Errors.Count} invalid, {result.DuplicateCount} duplicate(s).";
                return (result, validQuestions, groupedSections);
            }

            if (validQuestions.Count > 0)
            {
                async Task ExecuteBatchedWritesAsync(IClientSessionHandle? session)
                {
                    if (!isExamExclusive)
                    {
                        foreach (var chunk in pendingCategories.Chunk(MongoBatchChunkSize))
                        {
                            if (session != null) await _mongoDb.Categories.InsertManyAsync(session, chunk);
                            else await _mongoDb.Categories.InsertManyAsync(chunk);
                        }
                        foreach (var chunk in pendingSubjects.Chunk(MongoBatchChunkSize))
                        {
                            if (session != null) await _mongoDb.Subjects.InsertManyAsync(session, chunk);
                            else await _mongoDb.Subjects.InsertManyAsync(chunk);
                        }
                        foreach (var chunk in pendingTopics.Chunk(MongoBatchChunkSize))
                        {
                            if (session != null) await _mongoDb.Topics.InsertManyAsync(session, chunk);
                            else await _mongoDb.Topics.InsertManyAsync(chunk);
                        }
                        foreach (var chunk in pendingSubtopics.Chunk(MongoBatchChunkSize))
                        {
                            if (session != null) await _mongoDb.Subtopics.InsertManyAsync(session, chunk);
                            else await _mongoDb.Subtopics.InsertManyAsync(chunk);
                        }
                        foreach (var chunk in pendingChapters.Chunk(MongoBatchChunkSize))
                        {
                            if (session != null) await _mongoDb.Chapters.InsertManyAsync(session, chunk);
                            else await _mongoDb.Chapters.InsertManyAsync(chunk);
                        }
                    }

                    var qCol = session == null && validQuestions.Count > MongoBatchChunkSize
                        ? _mongoDb.Questions.WithWriteConcern(WriteConcern.W1)
                        : _mongoDb.Questions;
                    foreach (var chunk in validQuestions.Chunk(MongoBatchChunkSize))
                    {
                        if (session != null) await qCol.InsertManyAsync(session, chunk, new InsertManyOptions { IsOrdered = false });
                        else await qCol.InsertManyAsync(chunk, new InsertManyOptions { IsOrdered = false });
                    }
                }

                if (validQuestions.Count > MongoBatchChunkSize)
                {
                    await ExecuteBatchedWritesAsync(null);
                }
                else
                {
                    try
                    {
                        using var session = await _mongoDb.Questions.Database.Client.StartSessionAsync();
                        session.StartTransaction();
                        try
                        {
                            await ExecuteBatchedWritesAsync(session);
                            await session.CommitTransactionAsync();
                        }
                        catch (NotSupportedException)
                        {
                            await ExecuteBatchedWritesAsync(null);
                        }
                        catch (MongoCommandException mce) when (mce.Message.Contains("Transaction", StringComparison.OrdinalIgnoreCase) || mce.Code == 20)
                        {
                            await ExecuteBatchedWritesAsync(null);
                        }
                    }
                    catch (NotSupportedException)
                    {
                        await ExecuteBatchedWritesAsync(null);
                    }
                }
                if (validQuestions.Count <= 500)
                {
                    await SyncPartitionDocumentsAsync(validQuestions, isNewInsert: true);
                }
                await InvalidateQuestionBundleCacheAsync();
            }

            if (_relationalDbFactory != null && !isExamExclusive)
            {
                try
                {
                    await using var db = await _relationalDbFactory.CreateDbContextAsync();
                    db.QuestionImportJobLogs.Add(new SqlQuestionImportJobLog
                    {
                        JobId = resolvedJobId,
                        UploadedBy = createdBy,
                        FileName = fileName.Length > 250 ? fileName[..250] : fileName,
                        FileFormat = Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant(),
                        TotalDetected = result.TotalRows,
                        ValidCount = validQuestions.Count,
                        InvalidCount = result.FailedCount,
                        DuplicateCount = result.DuplicateCount,
                        MissingTranslationCount = result.MissingTranslationCount,
                        Status = "Completed",
                        CreatedAtUtc = DateTime.UtcNow,
                        CompletedAtUtc = DateTime.UtcNow
                    });
                    await db.SaveChangesAsync();
                }
                catch
                {
                    // Do not fail completed Mongo question import if telemetry log fails
                }
            }

            result.ImportedCount = validQuestions.Count;
            result.Questions = validQuestions.Take(200).Select(ToQuestionDto).ToList();
            result.Message = validQuestions.Count > 0
                ? (result.Errors.Count > 0
                    ? $"Imported {validQuestions.Count} question(s); skipped {result.Errors.Count} invalid row(s)."
                    : $"{validQuestions.Count} question(s) imported successfully.")
                : "No valid questions found in upload.";

            return (result, validQuestions, groupedSections);
        }

        private static (Question? Question, string? Error, Category? NewCategory, Subject? NewSubject, Topic? NewTopic, Subtopic? NewSubtopic, Chapter? NewChapter) ParseCsvQuestionRow(
            List<string> row,
            Dictionary<string, int> colMap,
            string createdBy,
            string? defaultCategoryId,
            string? defaultSubjectId,
            string? defaultTopicId,
            QuestionStatus? defaultStatus,
            Dictionary<string, Category> categoriesById,
            Dictionary<string, Category> categoriesByName,
            Dictionary<string, Subject> subjectsById,
            Dictionary<string, Subject> subjectsByName,
            Dictionary<string, Subject> subjectsByCategoryAndName,
            Dictionary<string, Topic> topicsById,
            Dictionary<string, Topic> topicsByName,
            Dictionary<string, Topic> topicsBySubjectAndName,
            Dictionary<string, Subtopic> subtopicsById,
            Dictionary<string, Subtopic> subtopicsByTopicAndName,
            Dictionary<string, Chapter> chaptersById,
            Dictionary<string, Chapter> chaptersBySubjectAndName,
            Dictionary<string, Difficulty> difficultiesById,
            Dictionary<string, Difficulty> difficultiesByName)
        {
            var questionTextEn = GetCsvField(row, colMap, "questiontexten").Trim();
            if (string.IsNullOrEmpty(questionTextEn))
                questionTextEn = GetCsvField(row, colMap, "questiontext").Trim();
            var questionTextHi = NullIfWhiteSpace(GetCsvField(row, colMap, "questiontexthi"));

            if (string.IsNullOrWhiteSpace(questionTextEn) && string.IsNullOrWhiteSpace(questionTextHi))
                return (null, "QuestionText (English or Hindi) is required.", null, null, null, null, null);
            var questionText = !string.IsNullOrWhiteSpace(questionTextEn) ? questionTextEn : questionTextHi!;
            if (questionText.Length > 20000 || (questionTextHi?.Length ?? 0) > 20000)
                return (null, "QuestionText exceeds maximum length of 20,000 characters.", null, null, null, null, null);

            var instructionsEn = NullIfWhiteSpace(GetCsvField(row, colMap, "instructionsen")) ?? NullIfWhiteSpace(GetCsvField(row, colMap, "instructions"));
            var instructionsHi = NullIfWhiteSpace(GetCsvField(row, colMap, "instructionshi"));

            var typeRaw = GetCsvField(row, colMap, "type").Trim();
            if (!TryParseQuestionType(typeRaw, out var questionType))
                return (null, $"Invalid Question Type '{typeRaw}'. Expected MCQ, MultipleCorrect, TrueFalse, Subjective, LongAnswer, CodeEvaluation, FillInTheBlanks, MatchFollowing, AssertionReason, Numerical, or PassageBased.", null, null, null, null, null);

            var statusRaw = GetCsvField(row, colMap, "status").Trim();
            var status = defaultStatus ?? QuestionStatus.Draft;
            if (!string.IsNullOrEmpty(statusRaw))
            {
                if (!Enum.TryParse<QuestionStatus>(statusRaw, ignoreCase: true, out status) || !Enum.IsDefined(typeof(QuestionStatus), status))
                {
                    return (null, $"Invalid Status '{statusRaw}'. Expected Draft, PendingReview, Approved, Rejected, Published, or Archived.", null, null, null, null, null);
                }
            }

            var imageUrl = NullIfWhiteSpace(GetCsvField(row, colMap, "imageurl"));
            if (imageUrl != null && !IsSafeUrlOrRelativePath(imageUrl))
            {
                return (null, $"ImageUrl '{imageUrl}' must start with http://, https://, or '/'.", null, null, null, null, null);
            }

            var (options, optionAliases) = ExtractOptionsFromRow(row, colMap);

            switch (questionType)
            {
                case QuestionType.MCQ:
                case QuestionType.MultipleCorrect:
                case QuestionType.AssertionReason:
                case QuestionType.PassageBased:
                {
                    if (options.Count < 2 && questionType is QuestionType.MCQ or QuestionType.MultipleCorrect)
                        return (null, $"{questionType} question requires at least 2 options (OptionA, OptionB, ...).", null, null, null, null, null);
                    break;
                }

                case QuestionType.TrueFalse:
                {
                    if (options.Count == 0)
                    {
                        options.Add(new QuestionOption { Id = Guid.NewGuid().ToString(), Text = "True", TextHi = "सत्य" });
                        options.Add(new QuestionOption { Id = Guid.NewGuid().ToString(), Text = "False", TextHi = "असत्य" });
                    }
                    else if (options.Count < 2)
                    {
                        return (null, "TrueFalse question must provide 2 options or omit options to auto-generate True/False.", null, null, null, null, null);
                    }
                    break;
                }

                default:
                {
                    options.Clear();
                    break;
                }
            }

            // Difficulty lookup/canonicalization
            var diffRaw = GetCsvField(row, colMap, "difficultyid");
            if (string.IsNullOrWhiteSpace(diffRaw))
                diffRaw = GetCsvField(row, colMap, "difficulty");
            var difficultyId = ResolveDifficulty(diffRaw, difficultiesById, difficultiesByName);

            // Category lookup/creation
            Category? createdCategory = null;
            var catIdRaw = NullIfWhiteSpace(GetCsvField(row, colMap, "categoryid"));
            var catNameRaw = NullIfWhiteSpace(GetCsvField(row, colMap, "category"));
            string? resolvedCategoryId = NullIfWhiteSpace(defaultCategoryId);
            if (catIdRaw != null)
            {
                if (categoriesById.TryGetValue(catIdRaw, out var catById))
                    resolvedCategoryId = catById.Id;
                else if (categoriesByName.TryGetValue(catIdRaw, out var catByName))
                    resolvedCategoryId = catByName.Id;
                else
                    resolvedCategoryId = catIdRaw;
            }
            else if (catNameRaw != null)
            {
                if (categoriesByName.TryGetValue(catNameRaw, out var existingCat))
                    resolvedCategoryId = existingCat.Id;
                else if (categoriesById.TryGetValue(catNameRaw, out var existingCatById))
                    resolvedCategoryId = existingCatById.Id;
                else
                {
                    createdCategory = new Category
                    {
                        Name = catNameRaw,
                        Description = "Created automatically during bulk question import",
                        CreatedAt = DateTime.UtcNow
                    };
                    resolvedCategoryId = createdCategory.Id;
                }
            }

            // Subject lookup/creation (scoped under resolved Category when specified)
            Subject? createdSubject = null;
            var subjectIdRaw = NullIfWhiteSpace(GetCsvField(row, colMap, "subjectid"));
            var subjectNameRaw = NullIfWhiteSpace(GetCsvField(row, colMap, "subject"));
            string? resolvedSubjectId = NullIfWhiteSpace(defaultSubjectId);
            if (subjectIdRaw != null)
            {
                if (subjectsById.TryGetValue(subjectIdRaw, out var subById))
                    resolvedSubjectId = subById.Id;
                else if (subjectsByName.TryGetValue(subjectIdRaw, out var subByName))
                    resolvedSubjectId = subByName.Id;
                else
                    resolvedSubjectId = subjectIdRaw;
            }
            else if (subjectNameRaw != null)
            {
                var catScopeKey = $"{resolvedCategoryId ?? string.Empty}|{subjectNameRaw}";
                if (subjectsByCategoryAndName.TryGetValue(catScopeKey, out var scopedSubject))
                    resolvedSubjectId = scopedSubject.Id;
                else if (subjectsById.TryGetValue(subjectNameRaw, out var existingSubById))
                    resolvedSubjectId = existingSubById.Id;
                else if (subjectsByName.TryGetValue(subjectNameRaw, out var existingSubByName) &&
                         (resolvedCategoryId == null || string.IsNullOrEmpty(existingSubByName.CategoryId) || existingSubByName.CategoryId == resolvedCategoryId))
                    resolvedSubjectId = existingSubByName.Id;
                else
                {
                    createdSubject = new Subject
                    {
                        Name = subjectNameRaw,
                        CategoryId = resolvedCategoryId ?? string.Empty,
                        CreatedAt = DateTime.UtcNow
                    };
                    resolvedSubjectId = createdSubject.Id;
                }
            }

            // Topic lookup/creation (scoped under resolved Subject when specified)
            Topic? createdTopic = null;
            var topicIdRaw = NullIfWhiteSpace(GetCsvField(row, colMap, "topicid"));
            var topicNameRaw = NullIfWhiteSpace(GetCsvField(row, colMap, "topic"));
            string? resolvedTopicId = NullIfWhiteSpace(defaultTopicId);
            if (topicIdRaw != null)
            {
                if (topicsById.TryGetValue(topicIdRaw, out var topById))
                    resolvedTopicId = topById.Id;
                else if (topicsByName.TryGetValue(topicIdRaw, out var topByName))
                    resolvedTopicId = topByName.Id;
                else
                    resolvedTopicId = topicIdRaw;
            }
            else if (topicNameRaw != null)
            {
                var subScopeKey = $"{resolvedSubjectId ?? string.Empty}|{topicNameRaw}";
                if (topicsBySubjectAndName.TryGetValue(subScopeKey, out var scopedTopic))
                    resolvedTopicId = scopedTopic.Id;
                else if (topicsById.TryGetValue(topicNameRaw, out var existingTopById))
                    resolvedTopicId = existingTopById.Id;
                else if (topicsByName.TryGetValue(topicNameRaw, out var existingTopByName) &&
                         (resolvedSubjectId == null || string.IsNullOrEmpty(existingTopByName.SubjectId) || existingTopByName.SubjectId == resolvedSubjectId))
                    resolvedTopicId = existingTopByName.Id;
                else
                {
                    createdTopic = new Topic
                    {
                        Name = topicNameRaw,
                        SubjectId = resolvedSubjectId ?? string.Empty,
                        CreatedAt = DateTime.UtcNow
                    };
                    resolvedTopicId = createdTopic.Id;
                }
            }

            // Subtopic lookup/creation
            Subtopic? createdSubtopic = null;
            var subtopicRaw = NullIfWhiteSpace(GetCsvField(row, colMap, "subtopicid")) ?? NullIfWhiteSpace(GetCsvField(row, colMap, "subtopic"));
            string? resolvedSubtopicId = null;
            if (subtopicRaw != null)
            {
                if (subtopicsById.TryGetValue(subtopicRaw, out var stById))
                    resolvedSubtopicId = stById.Id;
                else if (subtopicsByTopicAndName.TryGetValue($"{resolvedTopicId ?? string.Empty}|{subtopicRaw}", out var stByName))
                    resolvedSubtopicId = stByName.Id;
                else if (!string.IsNullOrWhiteSpace(resolvedTopicId))
                {
                    createdSubtopic = new Subtopic { Name = subtopicRaw, TopicId = resolvedTopicId, CreatedAt = DateTime.UtcNow };
                    resolvedSubtopicId = createdSubtopic.Id;
                }
            }

            // Chapter lookup/creation
            Chapter? createdChapter = null;
            var chapterRaw = NullIfWhiteSpace(GetCsvField(row, colMap, "chapterid")) ?? NullIfWhiteSpace(GetCsvField(row, colMap, "chapter"));
            string? resolvedChapterId = null;
            if (chapterRaw != null)
            {
                if (chaptersById.TryGetValue(chapterRaw, out var chById))
                    resolvedChapterId = chById.Id;
                else if (chaptersBySubjectAndName.TryGetValue($"{resolvedSubjectId ?? string.Empty}|{chapterRaw}", out var chByName))
                    resolvedChapterId = chByName.Id;
                else if (!string.IsNullOrWhiteSpace(resolvedSubjectId))
                {
                    createdChapter = new Chapter { Name = chapterRaw, SubjectId = resolvedSubjectId, TopicId = resolvedTopicId, CreatedAt = DateTime.UtcNow };
                    resolvedChapterId = createdChapter.Id;
                }
            }

            double defaultMarks = 1.0;
            var marksRaw = NullIfWhiteSpace(GetCsvField(row, colMap, "marks"));
            if (marksRaw != null && double.TryParse(marksRaw, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var parsedMarks) && parsedMarks > 0 && parsedMarks <= 1000)
                defaultMarks = parsedMarks;

            double defaultNeg = 0.0;
            var negRaw = NullIfWhiteSpace(GetCsvField(row, colMap, "negativemarks"));
            if (negRaw != null && double.TryParse(negRaw, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var parsedNeg) && parsedNeg >= 0 && parsedNeg <= defaultMarks)
                defaultNeg = parsedNeg;

            var tagsRaw = NullIfWhiteSpace(GetCsvField(row, colMap, "tags"));
            var tags = tagsRaw == null
                ? new List<string>()
                : tagsRaw.Split(new[] { ';', '|', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            var codeSnippet = NullIfWhiteSpace(GetCsvField(row, colMap, "codesnippet"));
            var explanation = NullIfWhiteSpace(GetCsvField(row, colMap, "explanationen")) ?? NullIfWhiteSpace(GetCsvField(row, colMap, "explanation"));
            var explanationHi = NullIfWhiteSpace(GetCsvField(row, colMap, "explanationhi"));

            var assertionEn = NullIfWhiteSpace(GetCsvField(row, colMap, "assertionen")) ?? NullIfWhiteSpace(GetCsvField(row, colMap, "assertion"));
            var assertionHi = NullIfWhiteSpace(GetCsvField(row, colMap, "assertionhi"));
            var reasonEn = NullIfWhiteSpace(GetCsvField(row, colMap, "reasonen")) ?? NullIfWhiteSpace(GetCsvField(row, colMap, "reason"));
            var reasonHi = NullIfWhiteSpace(GetCsvField(row, colMap, "reasonhi"));
            var passageEn = NullIfWhiteSpace(GetCsvField(row, colMap, "passageen")) ?? NullIfWhiteSpace(GetCsvField(row, colMap, "passage"));
            var passageHi = NullIfWhiteSpace(GetCsvField(row, colMap, "passagehi"));

            double? numericalAnswer = null;
            var numAnsRaw = NullIfWhiteSpace(GetCsvField(row, colMap, "numericalanswer"));
            if (numAnsRaw != null && double.TryParse(numAnsRaw, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var na))
                numericalAnswer = na;

            double? numericalTolerance = null;
            var numTolRaw = NullIfWhiteSpace(GetCsvField(row, colMap, "numericaltolerance"));
            if (numTolRaw != null && double.TryParse(numTolRaw, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var nt))
                numericalTolerance = nt;

            var numericalUnit = NullIfWhiteSpace(GetCsvField(row, colMap, "numericalunit"));

            var matchPairs = new List<MatchPair>();
            var rawMatchPairs = NullIfWhiteSpace(GetCsvField(row, colMap, "matchpairs"));
            if (rawMatchPairs != null)
            {
                foreach (var segment in rawMatchPairs.Split(new[] { '|', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var kv = segment.Split('=', 2, StringSplitOptions.TrimEntries);
                    if (kv.Length == 2 && !string.IsNullOrWhiteSpace(kv[0]) && !string.IsNullOrWhiteSpace(kv[1]))
                        matchPairs.Add(new MatchPair { LeftText = kv[0], RightText = kv[1] });
                }
            }

            var rawOptsAns = NullIfWhiteSpace(GetCsvField(row, colMap, "correctoptions"));
            var rawSingleAns = NullIfWhiteSpace(GetCsvField(row, colMap, "correctanswer"));
            var rawAnswerCell = rawOptsAns ?? rawSingleAns;
            string? resolvedCorrectAnswer = null;
            var resolvedCorrectOptions = new List<string>();

            if (!string.IsNullOrWhiteSpace(rawAnswerCell))
            {
                if (questionType is QuestionType.MCQ or QuestionType.MultipleCorrect or QuestionType.TrueFalse or QuestionType.AssertionReason or QuestionType.PassageBased &&
                    options.Count > 0)
                {
                    var tokens = rawAnswerCell.Split(new[] { '|', ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    foreach (var tok in tokens)
                    {
                        var normTok = NormalizeCsvHeader(tok);
                        if (optionAliases.TryGetValue(tok, out var byAlias) ||
                            (!string.IsNullOrEmpty(normTok) && optionAliases.TryGetValue(normTok, out byAlias)))
                        {
                            if (!resolvedCorrectOptions.Contains(byAlias.Id))
                                resolvedCorrectOptions.Add(byAlias.Id);
                        }
                        else
                        {
                            var byText = options.FirstOrDefault(o =>
                                o.Text.Trim().Equals(tok, StringComparison.OrdinalIgnoreCase) ||
                                (o.TextHi != null && o.TextHi.Trim().Equals(tok, StringComparison.OrdinalIgnoreCase)) ||
                                o.Id.Equals(tok, StringComparison.OrdinalIgnoreCase));
                            if (byText != null && !resolvedCorrectOptions.Contains(byText.Id))
                                resolvedCorrectOptions.Add(byText.Id);
                        }
                    }

                    if (questionType is QuestionType.MCQ or QuestionType.TrueFalse or QuestionType.AssertionReason && resolvedCorrectOptions.Count > 0)
                        resolvedCorrectAnswer = resolvedCorrectOptions[0];
                }
                else
                {
                    resolvedCorrectAnswer = rawAnswerCell;
                }
            }

            if (questionType == QuestionType.Numerical && !numericalAnswer.HasValue && !string.IsNullOrWhiteSpace(resolvedCorrectAnswer) &&
                double.TryParse(resolvedCorrectAnswer, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var parsedNumFallback))
            {
                numericalAnswer = parsedNumFallback;
            }

            var question = new Question
            {
                QuestionText = questionText,
                QuestionTextHi = questionTextHi,
                Instructions = instructionsEn,
                InstructionsHi = instructionsHi,
                Type = questionType,
                Options = options,
                CorrectAnswer = resolvedCorrectAnswer,
                CorrectOptions = resolvedCorrectOptions,
                Explanation = explanation,
                ExplanationHi = explanationHi,
                DifficultyId = difficultyId,
                CategoryId = resolvedCategoryId,
                SubjectId = resolvedSubjectId,
                TopicId = resolvedTopicId,
                SubtopicId = resolvedSubtopicId,
                ChapterId = resolvedChapterId,
                DefaultMarks = defaultMarks,
                DefaultNegativeMarks = defaultNeg,
                Tags = tags,
                ImageUrl = imageUrl,
                CodeSnippet = codeSnippet,
                MatchPairs = matchPairs,
                AssertionText = assertionEn,
                AssertionTextHi = assertionHi,
                ReasonText = reasonEn,
                ReasonTextHi = reasonHi,
                NumericalAnswer = numericalAnswer,
                NumericalTolerance = numericalTolerance,
                NumericalUnit = numericalUnit,
                PassageText = passageEn,
                PassageTextHi = passageHi,
                CreatedBy = createdBy,
                CreatedAt = DateTime.UtcNow,
                Status = status,
                Version = 1,
                IsActive = true,
                IsDeleted = false
            };

            return (question, null, createdCategory, createdSubject, createdTopic, createdSubtopic, createdChapter);
        }

        private static string ResolveDifficulty(
            string? raw,
            Dictionary<string, Difficulty> byId,
            Dictionary<string, Difficulty> byName)
        {
            var trimmed = (raw ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(trimmed)) return "Medium";
            if (byId.TryGetValue(trimmed, out var dById)) return dById.Name;
            if (byName.TryGetValue(trimmed, out var dByName)) return dByName.Name;

            return trimmed.ToLowerInvariant() switch
            {
                "easy" => "Easy",
                "medium" => "Medium",
                "hard" => "Hard",
                "expert" => "Expert",
                _ => trimmed
            };
        }

        private static bool TryParseQuestionType(string raw, out QuestionType result)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                result = QuestionType.MCQ;
                return true;
            }

            if (int.TryParse(raw, out var num) && Enum.IsDefined(typeof(QuestionType), num))
            {
                result = (QuestionType)num;
                return true;
            }

            if (Enum.TryParse<QuestionType>(raw, ignoreCase: true, out result) && Enum.IsDefined(typeof(QuestionType), result))
                return true;

            var normalized = NormalizeCsvHeader(raw);
            switch (normalized)
            {
                case "mcq":
                case "multiplechoice":
                case "singlechoice":
                case "single":
                    result = QuestionType.MCQ;
                    return true;
                case "multiplecorrect":
                case "multicorrect":
                case "multiselect":
                case "checkbox":
                case "multipleanswers":
                    result = QuestionType.MultipleCorrect;
                    return true;
                case "truefalse":
                case "tf":
                case "boolean":
                case "bool":
                    result = QuestionType.TrueFalse;
                    return true;
                case "subjective":
                case "shortanswer":
                case "short":
                    result = QuestionType.Subjective;
                    return true;
                case "longanswer":
                case "essay":
                case "long":
                    result = QuestionType.LongAnswer;
                    return true;
                case "codeevaluation":
                case "code":
                case "coding":
                case "programming":
                    result = QuestionType.CodeEvaluation;
                    return true;
                case "fillintheblanks":
                case "fillintheblank":
                case "fillblank":
                case "blank":
                case "fib":
                    result = QuestionType.FillInTheBlanks;
                    return true;
                case "matchfollowing":
                case "match":
                case "matching":
                    result = QuestionType.MatchFollowing;
                    return true;
                case "assertionreason":
                case "assertion":
                    result = QuestionType.AssertionReason;
                    return true;
                case "numerical":
                case "numeric":
                    result = QuestionType.Numerical;
                    return true;
                case "passagebased":
                case "passage":
                case "comprehension":
                    result = QuestionType.PassageBased;
                    return true;
                default:
                    result = QuestionType.MCQ;
                    return false;
            }
        }

        private static (List<QuestionOption> Options, Dictionary<string, QuestionOption> AliasMap) ExtractOptionsFromRow(
            List<string> row,
            Dictionary<string, int> colMap)
        {
            var options = new List<QuestionOption>();
            var aliases = new Dictionary<string, QuestionOption>(StringComparer.OrdinalIgnoreCase);

            var letterKeys = new[]
            {
                ("optiona", "optionaen", "option1", "optionahi", "option1hi", "A", "1"),
                ("optionb", "optionben", "option2", "optionbhi", "option2hi", "B", "2"),
                ("optionc", "optioncen", "option3", "optionchi", "option3hi", "C", "3"),
                ("optiond", "optionden", "option4", "optiondhi", "option4hi", "D", "4"),
                ("optione", "optioneen", "option5", "optionehi", "option5hi", "E", "5"),
                ("optionf", "optionfen", "option6", "optionfhi", "option6hi", "F", "6")
            };

            foreach (var (letterKey, enKey, numKey, letterHiKey, numHiKey, letterLabel, numLabel) in letterKeys)
            {
                var textEn = GetCsvField(row, colMap, enKey).Trim();
                if (string.IsNullOrEmpty(textEn))
                    textEn = GetCsvField(row, colMap, letterKey).Trim();
                if (string.IsNullOrEmpty(textEn))
                    textEn = GetCsvField(row, colMap, numKey).Trim();

                var textHi = NullIfWhiteSpace(GetCsvField(row, colMap, letterHiKey))
                    ?? NullIfWhiteSpace(GetCsvField(row, colMap, numHiKey));

                if (string.IsNullOrEmpty(textEn) && string.IsNullOrEmpty(textHi))
                    continue;

                var primary = !string.IsNullOrEmpty(textEn) ? textEn : textHi!;
                var opt = new QuestionOption { Id = Guid.NewGuid().ToString(), Text = primary, TextHi = textHi };
                options.Add(opt);
                aliases[letterLabel] = opt;
                aliases[$"OPTION{letterLabel}"] = opt;
                aliases[numLabel] = opt;
                aliases[$"OPTION{numLabel}"] = opt;
            }

            if (options.Count == 0 && colMap.ContainsKey("options"))
            {
                var rawOpts = GetCsvField(row, colMap, "options").Trim();
                if (!string.IsNullOrEmpty(rawOpts))
                {
                    IEnumerable<string> parsed = Array.Empty<string>();
                    if (rawOpts.StartsWith("[", StringComparison.Ordinal))
                    {
                        try
                        {
                            parsed = JsonSerializer.Deserialize<List<string>>(rawOpts) ?? new List<string>();
                        }
                        catch
                        {
                            parsed = rawOpts.Split(new[] { '|', ';' }, StringSplitOptions.RemoveEmptyEntries);
                        }
                    }
                    else
                    {
                        parsed = rawOpts.Split(new[] { '|', ';' }, StringSplitOptions.RemoveEmptyEntries);
                    }

                    int idx = 0;
                    foreach (var item in parsed.Select(s => s.Trim()).Where(s => !string.IsNullOrEmpty(s)))
                    {
                        var opt = new QuestionOption { Id = Guid.NewGuid().ToString(), Text = item };
                        options.Add(opt);
                        if (idx < 26)
                        {
                            var letter = ((char)('A' + idx)).ToString();
                            aliases[letter] = opt;
                            aliases[$"OPTION{letter}"] = opt;
                        }
                        var oneBased = (idx + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
                        aliases[oneBased] = opt;
                        aliases[$"OPTION{oneBased}"] = opt;
                        idx++;
                    }
                }
            }

            return (options, aliases);
        }

        private static bool LooksLikeCsvHeader(List<string> firstRow)
        {
            foreach (var cell in firstRow)
            {
                var norm = NormalizeCsvHeader(cell);
                if (norm is "section" or "sectiontitle" or "sectionname" or "questiontext" or "questiontexten" or "questiontexthi" or "question" or "optiona" or "optionaen" or "optionahi" or "option1" or "correctanswer" or "correctoptions" or "marks" or "difficulty" or "difficultyid" or "category" or "categoryid" or "explanation" or "explanationen" or "explanationhi" or "tags")
                    return true;
            }
            return false;
        }

        private static Dictionary<string, int> BuildCsvColumnMap(List<string> headerRow)
        {
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < headerRow.Count; i++)
            {
                var norm = NormalizeCsvHeader(headerRow[i]);
                if (string.IsNullOrEmpty(norm)) continue;

                var canonical = norm switch
                {
                    "section" or "sectiontitle" or "sectionname" => "section",
                    "questiontext" or "question" or "prompt" or "text" => "questiontext",
                    "questiontexten" or "questionen" or "englishquestion" => "questiontexten",
                    "questiontexthi" or "questionhi" or "hindiquestion" => "questiontexthi",
                    "instructions" or "instruction" => "instructions",
                    "instructionsen" or "instructionen" => "instructionsen",
                    "instructionshi" or "instructionhi" => "instructionshi",
                    "type" or "questiontype" => "type",
                    "optiona" => "optiona",
                    "optionb" => "optionb",
                    "optionc" => "optionc",
                    "optiond" => "optiond",
                    "optione" => "optione",
                    "optionf" => "optionf",
                    "optionaen" or "option1en" => "optionaen",
                    "optionben" or "option2en" => "optionben",
                    "optioncen" or "option3en" => "optioncen",
                    "optionden" or "option4en" => "optionden",
                    "optioneen" or "option5en" => "optioneen",
                    "optionfen" or "option6en" => "optionfen",
                    "optionahi" or "option1hi" => "optionahi",
                    "optionbhi" or "option2hi" => "optionbhi",
                    "optionchi" or "option3hi" => "optionchi",
                    "optiondhi" or "option4hi" => "optiondhi",
                    "optionehi" or "option5hi" => "optionehi",
                    "optionfhi" or "option6hi" => "optionfhi",
                    "option1" => "option1",
                    "option2" => "option2",
                    "option3" => "option3",
                    "option4" => "option4",
                    "option5" => "option5",
                    "option6" => "option6",
                    "options" => "options",
                    "correctanswer" or "answer" or "correct" => "correctanswer",
                    "correctoptions" or "correctoption" or "answers" => "correctoptions",
                    "marks" or "mark" or "points" or "score" => "marks",
                    "negativemarks" or "penalty" => "negativemarks",
                    "difficulty" or "difficultylevel" => "difficulty",
                    "difficultyid" => "difficultyid",
                    "category" => "category",
                    "categoryid" => "categoryid",
                    "subject" => "subject",
                    "subjectid" => "subjectid",
                    "topic" => "topic",
                    "topicid" => "topicid",
                    "subtopic" => "subtopic",
                    "subtopicid" => "subtopicid",
                    "chapter" => "chapter",
                    "chapterid" => "chapterid",
                    "tags" or "tag" => "tags",
                    "explanation" => "explanation",
                    "explanationen" => "explanationen",
                    "explanationhi" => "explanationhi",
                    "assertionen" or "assertiontext" or "assertiontexten" => "assertionen",
                    "assertionhi" or "assertiontexthi" => "assertionhi",
                    "reasonen" or "reasontext" or "reasontexten" => "reasonen",
                    "reasonhi" or "reasontexthi" => "reasonhi",
                    "passageen" or "passagetext" or "passagetexten" => "passageen",
                    "passagehi" or "passagetexthi" => "passagehi",
                    "numericalanswer" => "numericalanswer",
                    "numericaltolerance" => "numericaltolerance",
                    "numericalunit" => "numericalunit",
                    "matchpairs" => "matchpairs",
                    "codesnippet" or "code" => "codesnippet",
                    "imageurl" or "image" => "imageurl",
                    "status" => "status",
                    _ => norm
                };

                map.TryAdd(canonical, i);
            }
            return map;
        }

        private static Dictionary<string, int> BuildLegacyColumnMap() => new(StringComparer.OrdinalIgnoreCase)
        {
            ["questiontext"] = 0,
            ["type"] = 1,
            ["difficultyid"] = 2
        };

        private static string GetCsvField(List<string> row, Dictionary<string, int> colMap, string key)
        {
            if (colMap.TryGetValue(key, out int idx) && idx >= 0 && idx < row.Count)
                return row[idx];
            return string.Empty;
        }

        private static string NormalizeCsvHeader(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            var sb = new StringBuilder(raw.Length);
            foreach (var c in raw)
            {
                if (char.IsLetterOrDigit(c))
                    sb.Append(char.ToLowerInvariant(c));
            }
            return sb.ToString();
        }

        private static string? NullIfWhiteSpace(string? val) =>
            string.IsNullOrWhiteSpace(val) ? null : val.Trim();

        private static bool IsSafeUrlOrRelativePath(string url) =>
            url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || (url.StartsWith("/", StringComparison.Ordinal) && !url.StartsWith("//", StringComparison.Ordinal));

        /// <summary>
        /// Parses RFC 4180 CSV text including UTF-8 BOM stripping, escaped quotes, and multi-line quoted fields.
        /// </summary>
        public static List<List<string>> ParseCsvRecords(string csvText)
        {
            var records = new List<List<string>>();
            if (string.IsNullOrWhiteSpace(csvText)) return records;

            var text = csvText.TrimStart('\uFEFF');
            var currentRow = new List<string>();
            var currentField = new StringBuilder();
            bool inQuotes = false;
            bool fieldStarted = false;

            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];

                if (inQuotes)
                {
                    if (c == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"')
                        {
                            currentField.Append('"');
                            i++;
                        }
                        else
                        {
                            inQuotes = false;
                        }
                    }
                    else
                    {
                        currentField.Append(c);
                    }
                    continue;
                }

                if (c == '"' && !fieldStarted)
                {
                    inQuotes = true;
                    fieldStarted = true;
                }
                else if (c == ',')
                {
                    currentRow.Add(currentField.ToString());
                    currentField.Clear();
                    fieldStarted = false;
                }
                else if (c == '\r' || c == '\n')
                {
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                        i++;

                    currentRow.Add(currentField.ToString());
                    currentField.Clear();
                    fieldStarted = false;

                    if (currentRow.Any(cell => !string.IsNullOrWhiteSpace(cell)))
                        records.Add(currentRow);
                    currentRow = new List<string>();
                }
                else
                {
                    currentField.Append(c);
                    fieldStarted = true;
                }
            }

            if (inQuotes)
                throw new InvalidOperationException("Malformed CSV: unterminated quoted field.");

            if (currentField.Length > 0 || currentRow.Count > 0)
            {
                currentRow.Add(currentField.ToString());
                if (currentRow.Any(cell => !string.IsNullOrWhiteSpace(cell)))
                    records.Add(currentRow);
            }

            return records;
        }

        public async Task<(byte[] Bytes, string ContentType, string FileName)> ExportQuestionsAsync(
            ExportQuestionsRequest filterRequest,
            string? restrictToOwnerId = null)
        {
            var fb = Builders<Question>.Filter;
            var filters = new List<FilterDefinition<Question>> { fb.Eq(q => q.IsActive, true) };

            if (!string.IsNullOrWhiteSpace(restrictToOwnerId))
            {
                filters.Add(fb.Eq(q => q.CreatedBy, restrictToOwnerId));
                filters.Add(fb.Ne(q => q.IsExamExclusive, true));
            }

            if (filterRequest.CategoryIds != null && filterRequest.CategoryIds.Count > 0)
                filters.Add(fb.In(q => q.CategoryId, filterRequest.CategoryIds));
            if (filterRequest.SubjectIds != null && filterRequest.SubjectIds.Count > 0)
                filters.Add(fb.In(q => q.SubjectId, filterRequest.SubjectIds));
            if (filterRequest.Status.HasValue)
                filters.Add(fb.Eq(q => q.Status, filterRequest.Status.Value));

            var questions = await _mongoDb.Questions.Find(fb.And(filters)).ToListAsync();
            var dtos = questions.Select(ToQuestionDto).ToList();

            if (filterRequest.Format.Equals("csv", StringComparison.OrdinalIgnoreCase))
            {
                var sb = new StringBuilder();
                sb.AppendLine("Id,QuestionText,Type,DifficultyId,CategoryId,SubjectId,TopicId,Status");
                foreach (var q in dtos)
                {
                    sb.AppendLine(string.Join(",",
                        CsvSecuritySanitizer.EscapeCell(q.Id),
                        CsvSecuritySanitizer.EscapeCell(q.QuestionText),
                        CsvSecuritySanitizer.EscapeCell(q.Type.ToString()),
                        CsvSecuritySanitizer.EscapeCell(q.DifficultyId),
                        CsvSecuritySanitizer.EscapeCell(q.CategoryId),
                        CsvSecuritySanitizer.EscapeCell(q.SubjectId),
                        CsvSecuritySanitizer.EscapeCell(q.TopicId),
                        CsvSecuritySanitizer.EscapeCell(q.Status.ToString())));
                }
                return (Encoding.UTF8.GetBytes(sb.ToString()), "text/csv", $"questions_export_{DateTime.UtcNow:yyyyMMddHHmmss}.csv");
            }

            var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(dtos, new JsonSerializerOptions { WriteIndented = true });
            return (jsonBytes, "application/json", $"questions_export_{DateTime.UtcNow:yyyyMMddHHmmss}.json");
        }

        private static Question MapImportRequest(CreateQuestionRequest req, string createdBy)
        {
            var (normAns, normOpts) = NormalizeQuestionAnswerFields(req.CorrectAnswer, req.CorrectOptions);
            var q = new Question
            {
                QuestionText = req.QuestionText,
                QuestionTextHi = NullIfWhiteSpace(req.QuestionTextHi),
                Instructions = NullIfWhiteSpace(req.Instructions),
                InstructionsHi = NullIfWhiteSpace(req.InstructionsHi),
                Type = req.Type,
                Options = req.Options ?? new List<QuestionOption>(),
                Translations = req.Translations ?? new Dictionary<string, QuestionTranslationContent>(StringComparer.OrdinalIgnoreCase),
                CorrectAnswer = normAns,
                CorrectOptions = normOpts,
                Explanation = string.IsNullOrWhiteSpace(req.Explanation) ? null : req.Explanation.Trim(),
                ExplanationHi = NullIfWhiteSpace(req.ExplanationHi),
                DifficultyId = req.DifficultyId,
                CategoryId = req.CategoryId,
                SubjectId = req.SubjectId,
                TopicId = req.TopicId,
                SubtopicId = req.SubtopicId,
                ChapterId = req.ChapterId,
                DefaultMarks = req.DefaultMarks > 0 ? req.DefaultMarks : 1.0,
                DefaultNegativeMarks = Math.Max(0, req.DefaultNegativeMarks),
                Tags = req.Tags ?? new List<string>(),
                ImageUrl = req.ImageUrl,
                CodeSnippet = req.CodeSnippet,
                MatchPairs = req.MatchPairs ?? new List<MatchPair>(),
                AssertionText = req.AssertionText,
                AssertionTextHi = NullIfWhiteSpace(req.AssertionTextHi),
                ReasonText = req.ReasonText,
                ReasonTextHi = NullIfWhiteSpace(req.ReasonTextHi),
                NumericalAnswer = req.NumericalAnswer,
                NumericalTolerance = req.NumericalTolerance,
                NumericalUnit = req.NumericalUnit,
                PassageId = req.PassageId,
                PassageText = req.PassageText,
                PassageTextHi = NullIfWhiteSpace(req.PassageTextHi),
                CreatedBy = createdBy,
                CreatedAt = DateTime.UtcNow,
                Status = QuestionStatus.Draft,
                Version = 1,
                IsActive = true
            };
            NormalizeBilingualQuestion(q);
            return q;
        }

        private static string CsvEscape(string? val) => CsvSecuritySanitizer.EscapeCell(val);

        private static List<string> SplitCsvLine(string line) =>
            ParseCsvRecords(line).FirstOrDefault() ?? new List<string>();

        #endregion

        #region 11. Question Review Queue

        public async Task<List<Question>> GetReviewQueueAsync()
        {
            return await _mongoDb.Questions
                .Find(q => q.Status == QuestionStatus.PendingReview && q.IsActive)
                .SortBy(q => q.UpdatedAt)
                .ToListAsync();
        }

        public async Task<bool> AddReviewLogAsync(string questionId, string reviewerId, QuestionStatus action, string comment)
        {
            var existing = await GetQuestionByIdAsync(questionId);
            if (existing == null || !QuestionDomainRules.CanTransitionStatus(existing.Status, action))
                return false;

            var log = new ReviewLog
            {
                ReviewerId = reviewerId,
                Action = action,
                Comment = comment,
                Timestamp = DateTime.UtcNow
            };

            var update = Builders<Question>.Update
                .Set(q => q.Status, action)
                .Set(q => q.UpdatedAt, DateTime.UtcNow)
                .Push(q => q.ReviewHistory, log);

            var result = await _mongoDb.Questions.UpdateOneAsync(q => q.Id == questionId, update);
            if (result.MatchedCount > 0)
                await InvalidateQuestionBundleCacheAsync();
            return result.MatchedCount > 0;
        }

        public async Task<string?> EnqueueCsvImportJobAsync(
            string csvContent,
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

            var payload = JsonSerializer.Serialize(new AsyncCsvImportJobPayload(
                csvContent,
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

        public Task<BackgroundJobStatusDto?> GetCsvImportJobStatusAsync(string jobId) =>
            _backgroundJobQueue == null
                ? Task.FromResult<BackgroundJobStatusDto?>(null)
                : _backgroundJobQueue.GetStatusAsync(jobId);

        public async Task<BulkQuestionImportResult> ProcessCsvImportJobAsync(string payloadJson)
        {
            // Support both spreadsheet binary (xlsx/xls/csv base64) and legacy CSV string job payloads
            using var doc = JsonDocument.Parse(payloadJson);
            if (doc.RootElement.TryGetProperty("FileBase64", out _))
            {
                var spreadsheetPayload = JsonSerializer.Deserialize<AsyncSpreadsheetImportJobPayload>(payloadJson)
                    ?? throw new InvalidOperationException("Invalid spreadsheet import job payload.");
                var bytes = Convert.FromBase64String(spreadsheetPayload.FileBase64);
                var sResult = await ImportQuestionsFromSpreadsheetAsync(
                    bytes,
                    spreadsheetPayload.FileName,
                    spreadsheetPayload.CreatedBy,
                    spreadsheetPayload.DryRun,
                    spreadsheetPayload.SkipInvalidRows,
                    spreadsheetPayload.DefaultCategoryId,
                    spreadsheetPayload.DefaultSubjectId,
                    spreadsheetPayload.DefaultTopicId,
                    spreadsheetPayload.DefaultStatus);
                if (sResult.ImportedCount > 0)
                    await InvalidateQuestionBundleCacheAsync();
                return sResult;
            }

            var payload = JsonSerializer.Deserialize<AsyncCsvImportJobPayload>(payloadJson)
                ?? throw new InvalidOperationException("Invalid CSV import job payload.");

            var result = await ImportQuestionsFromCsvAsync(
                payload.CsvContent,
                payload.CreatedBy,
                payload.DryRun,
                payload.SkipInvalidRows,
                payload.DefaultCategoryId,
                payload.DefaultSubjectId,
                payload.DefaultTopicId,
                payload.DefaultStatus);

            if (result.ImportedCount > 0)
                await InvalidateQuestionBundleCacheAsync();

            return result;
        }

        public sealed record AsyncCsvImportJobPayload(
            string CsvContent,
            string CreatedBy,
            bool DryRun,
            bool SkipInvalidRows,
            string? DefaultCategoryId,
            string? DefaultSubjectId,
            string? DefaultTopicId,
            QuestionStatus? DefaultStatus);

        #endregion

        #region Mappers

        public static QuestionDto ToQuestionDto(Question question)
        {
            return new QuestionDto
            {
                Id = question.Id,
                QuestionText = question.QuestionText,
                QuestionTextHi = question.QuestionTextHi,
                Instructions = question.Instructions,
                InstructionsHi = question.InstructionsHi,
                Type = question.Type,
                Options = question.Options,
                Translations = question.Translations ?? new Dictionary<string, QuestionTranslationContent>(),
                AvailableLanguages = GetAvailableLanguages(question),
                CorrectAnswer = question.CorrectAnswer,
                CorrectOptions = question.CorrectOptions ?? new List<string>(),
                Explanation = question.Explanation,
                ExplanationHi = question.ExplanationHi,
                DifficultyId = question.DifficultyId,
                CategoryId = question.CategoryId,
                SubjectId = question.SubjectId,
                TopicId = question.TopicId,
                SubtopicId = question.SubtopicId,
                ChapterId = question.ChapterId,
                ExamSeriesId = question.ExamSeriesId,
                CourseId = question.CourseId,
                Language = string.IsNullOrWhiteSpace(question.Language) ? "en" : question.Language,
                DefaultMarks = question.DefaultMarks,
                DefaultNegativeMarks = question.DefaultNegativeMarks,
                Tags = question.Tags,
                ImageUrl = question.ImageUrl,
                CodeSnippet = question.CodeSnippet,
                MatchPairs = question.MatchPairs != null && question.MatchPairs.Count > 0 ? question.MatchPairs : null,
                AssertionText = question.AssertionText,
                AssertionTextHi = question.AssertionTextHi,
                ReasonText = question.ReasonText,
                ReasonTextHi = question.ReasonTextHi,
                NumericalAnswer = question.NumericalAnswer,
                NumericalTolerance = question.NumericalTolerance,
                NumericalUnit = question.NumericalUnit,
                PassageId = question.PassageId,
                PassageText = question.PassageText,
                PassageTextHi = question.PassageTextHi,
                Status = question.Status,
                Version = question.Version,
                IsExamExclusive = question.IsExamExclusive,
                ExclusiveExamId = question.ExclusiveExamId,
                IsDeleted = question.IsDeleted,
                CreatedAt = question.CreatedAt
            };
        }

        public async Task<(long TotalQuestions, List<object> Categories, List<object> Subjects, List<object> Topics)> GetHeadingsSummaryAsync(
            string? ownerFilterUserId = null,
            CancellationToken ct = default)
        {
            var categoriesTask = GetCategoriesAsync();
            var subjectsTask = GetSubjectsAsync();
            var topicsTask = GetTopicsAsync();

            var fb = Builders<Question>.Filter;
            var filters = new List<FilterDefinition<Question>>
            {
                fb.Eq(q => q.IsActive, true),
                fb.Ne(q => q.IsDeleted, true),
                fb.Ne(q => q.IsExamExclusive, true)
            };
            if (!string.IsNullOrWhiteSpace(ownerFilterUserId))
            {
                filters.Add(fb.Or(
                    fb.Eq(q => q.CreatedBy, ownerFilterUserId),
                    fb.Eq(q => q.Status, QuestionStatus.Published)));
            }

            var lightTask = _mongoDb.Questions
                .Find(fb.And(filters))
                .Project(q => new { q.CategoryId, q.SubjectId, q.TopicId })
                .ToListAsync(ct);

            await Task.WhenAll(categoriesTask, subjectsTask, lightTask);

            var catCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var subCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var topCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var rows = await lightTask;

            foreach (var r in rows)
            {
                if (!string.IsNullOrWhiteSpace(r.CategoryId))
                    catCounts[r.CategoryId] = catCounts.GetValueOrDefault(r.CategoryId) + 1;
                if (!string.IsNullOrWhiteSpace(r.SubjectId))
                    subCounts[r.SubjectId] = subCounts.GetValueOrDefault(r.SubjectId) + 1;
                if (!string.IsNullOrWhiteSpace(r.TopicId))
                    topCounts[r.TopicId] = topCounts.GetValueOrDefault(r.TopicId) + 1;
            }

            var catList = (await categoriesTask).Select(c => (object)new
            {
                id = c.Id,
                name = c.Name,
                description = c.Description,
                questionCount = catCounts.GetValueOrDefault(c.Id)
            }).ToList();

            var subList = (await subjectsTask).Select(s => (object)new
            {
                id = s.Id,
                name = s.Name,
                categoryId = s.CategoryId,
                questionCount = subCounts.GetValueOrDefault(s.Id)
            }).ToList();

            var topList = (await topicsTask).Select(t => (object)new
            {
                id = t.Id,
                name = t.Name,
                subjectId = t.SubjectId,
                questionCount = topCounts.GetValueOrDefault(t.Id)
            }).ToList();

            return (rows.Count, catList, subList, topList);
        }

        public Task<(List<Subject> Subjects, List<Topic> Topics, Dictionary<string, int> SubjectQuestionCounts, Dictionary<string, int> TopicQuestionCounts, int TotalPracticeQuestions)> GetPracticeBankMetadataAsync(CancellationToken ct = default) =>
            GetPracticeBankMetadataAsync(null, null, ct);

        private FilterDefinition<Question>? BuildAssignedScopeFilter(
            IReadOnlyCollection<string> allowedCatIds,
            IReadOnlyCollection<string> allowedSubIds,
            IReadOnlyCollection<Subject> allSubjects)
        {
            if (allowedCatIds.Count == 0 && allowedSubIds.Count == 0)
                return null;

            var fb = Builders<Question>.Filter;
            var scopeFilters = new List<FilterDefinition<Question>>();

            if (allowedSubIds.Count > 0)
                scopeFilters.Add(fb.In(q => q.SubjectId, allowedSubIds));

            if (allowedCatIds.Count > 0)
            {
                var catsWithExplicitSubjects = allSubjects
                    .Where(s => allowedSubIds.Contains(s.Id) && !string.IsNullOrWhiteSpace(s.CategoryId))
                    .Select(s => s.CategoryId!)
                    .ToHashSet(StringComparer.Ordinal);

                var wholeCats = allowedCatIds
                    .Where(cid => !catsWithExplicitSubjects.Contains(cid))
                    .ToList();

                if (wholeCats.Count > 0)
                    scopeFilters.Add(fb.In(q => q.CategoryId, wholeCats));
            }

            return scopeFilters.Count switch
            {
                0 => null,
                1 => scopeFilters[0],
                _ => fb.Or(scopeFilters)
            };
        }

        public async Task<(List<Subject> Subjects, List<Topic> Topics, Dictionary<string, int> SubjectQuestionCounts, Dictionary<string, int> TopicQuestionCounts, int TotalPracticeQuestions)> GetPracticeBankMetadataAsync(
            IEnumerable<string>? allowedCategoryIds,
            IEnumerable<string>? allowedSubjectIds,
            CancellationToken ct = default)
        {
            var subjectsTask = GetSubjectsAsync();
            var topicsTask = GetTopicsAsync();
            var allSubjects = await subjectsTask;

            var allowedCats = (allowedCategoryIds ?? Enumerable.Empty<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToHashSet(StringComparer.Ordinal);
            var allowedSubs = (allowedSubjectIds ?? Enumerable.Empty<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToHashSet(StringComparer.Ordinal);

            var fb = Builders<Question>.Filter;
            var filters = new List<FilterDefinition<Question>>
            {
                fb.Eq(q => q.IsActive, true),
                fb.Ne(q => q.IsDeleted, true),
                fb.Ne(q => q.IsExamExclusive, true),
                fb.Nin(q => q.Status, new[] { QuestionStatus.Archived, QuestionStatus.Rejected }),
                fb.In(q => q.Type, new[] { QuestionType.MCQ, QuestionType.MultipleCorrect, QuestionType.TrueFalse, QuestionType.FillInTheBlanks }),
                fb.Or(
                    fb.Ne(q => q.CorrectAnswer, null),
                    fb.SizeGt(q => q.CorrectOptions, 0))
            };

            var scopeFilter = BuildAssignedScopeFilter(allowedCats, allowedSubs, allSubjects);
            if (scopeFilter != null)
                filters.Add(scopeFilter);

            var practiceCountsTask = _mongoDb.Questions
                .Find(fb.And(filters))
                .Project(q => new { q.SubjectId, q.TopicId, q.CorrectAnswer, q.CorrectOptions })
                .ToListAsync(ct);

            await Task.WhenAll(topicsTask, practiceCountsTask);

            var subCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var topCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            int total = 0;

            foreach (var q in await practiceCountsTask)
            {
                bool hasKey = !string.IsNullOrWhiteSpace(q.CorrectAnswer) || (q.CorrectOptions != null && q.CorrectOptions.Count > 0);
                if (!hasKey) continue;

                total++;
                if (!string.IsNullOrWhiteSpace(q.SubjectId))
                    subCounts[q.SubjectId] = subCounts.GetValueOrDefault(q.SubjectId) + 1;
                if (!string.IsNullOrWhiteSpace(q.TopicId))
                    topCounts[q.TopicId] = topCounts.GetValueOrDefault(q.TopicId) + 1;
            }

            return (allSubjects, await topicsTask, subCounts, topCounts, total);
        }

        public Task<List<Question>> SelectPracticeQuestionsWithAnswersAsync(
            string? subjectId,
            string? topicId,
            string? difficultyId,
            int count,
            CancellationToken ct = default) =>
            SelectPracticeQuestionsWithAnswersAsync(
                allowedCategoryIds: null,
                allowedSubjectIds: null,
                subjectIds: string.IsNullOrWhiteSpace(subjectId) ? null : new[] { subjectId },
                topicIds: string.IsNullOrWhiteSpace(topicId) ? null : new[] { topicId },
                difficultyId: difficultyId,
                count: count,
                ct: ct);

        public async Task<List<Question>> SelectPracticeQuestionsWithAnswersAsync(
            IEnumerable<string>? allowedCategoryIds,
            IEnumerable<string>? allowedSubjectIds,
            IEnumerable<string>? subjectIds,
            IEnumerable<string>? topicIds,
            string? difficultyId,
            int count,
            CancellationToken ct = default)
        {
            var allSubjectsTask = GetSubjectsAsync();
            var allTopicsTask = GetTopicsAsync();
            await Task.WhenAll(allSubjectsTask, allTopicsTask);
            var allSubjects = await allSubjectsTask;
            var allTopics = await allTopicsTask;

            var allowedCats = (allowedCategoryIds ?? Enumerable.Empty<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToHashSet(StringComparer.Ordinal);
            var allowedSubs = (allowedSubjectIds ?? Enumerable.Empty<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToHashSet(StringComparer.Ordinal);

            var selectedSubs = (subjectIds ?? Enumerable.Empty<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToHashSet(StringComparer.Ordinal);
            var selectedTops = (topicIds ?? Enumerable.Empty<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToHashSet(StringComparer.Ordinal);

            var fb = Builders<Question>.Filter;
            var filters = new List<FilterDefinition<Question>>
            {
                fb.Eq(q => q.IsActive, true),
                fb.Ne(q => q.IsDeleted, true),
                fb.Ne(q => q.IsExamExclusive, true),
                fb.Nin(q => q.Status, new[] { QuestionStatus.Archived, QuestionStatus.Rejected }),
                fb.In(q => q.Type, new[] { QuestionType.MCQ, QuestionType.MultipleCorrect, QuestionType.TrueFalse, QuestionType.FillInTheBlanks }),
                fb.Or(
                    fb.Ne(q => q.CorrectAnswer, null),
                    fb.SizeGt(q => q.CorrectOptions, 0))
            };

            var scopeFilter = BuildAssignedScopeFilter(allowedCats, allowedSubs, allSubjects);
            if (scopeFilter != null)
                filters.Add(scopeFilter);

            if (selectedTops.Count > 0 || selectedSubs.Count > 0)
            {
                var subTopicFilters = new List<FilterDefinition<Question>>();
                if (selectedTops.Count > 0)
                    subTopicFilters.Add(fb.In(q => q.TopicId, selectedTops));

                if (selectedSubs.Count > 0)
                {
                    var subsWithExplicitTopics = allTopics
                        .Where(t => selectedTops.Contains(t.Id) && !string.IsNullOrWhiteSpace(t.SubjectId))
                        .Select(t => t.SubjectId)
                        .ToHashSet(StringComparer.Ordinal);

                    var wholeSubs = selectedSubs
                        .Where(sid => !subsWithExplicitTopics.Contains(sid))
                        .ToList();

                    if (wholeSubs.Count > 0)
                        subTopicFilters.Add(fb.In(q => q.SubjectId, wholeSubs));
                }

                if (subTopicFilters.Count == 1)
                    filters.Add(subTopicFilters[0]);
                else if (subTopicFilters.Count > 1)
                    filters.Add(fb.Or(subTopicFilters));
            }

            if (!string.IsNullOrWhiteSpace(difficultyId))
                filters.Add(fb.Eq(q => q.DifficultyId, difficultyId.Trim()));

            var candidates = await _mongoDb.Questions.Find(fb.And(filters)).ToListAsync(ct);
            var withKeys = candidates
                .Where(q => !string.IsNullOrWhiteSpace(q.CorrectAnswer) || (q.CorrectOptions != null && q.CorrectOptions.Count > 0))
                .ToArray();

            if (withKeys.Length > 1)
                RandomNumberGenerator.Shuffle(withKeys.AsSpan());

            int safeCount = Math.Clamp(count, 1, 50);
            return withKeys.Take(safeCount).ToList();
        }

        #endregion
    }
}
