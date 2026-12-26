using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Common;
using ExamPlatform.BuildingBlocks.Security;
using ExamService.Controllers.V1;
using ExamService.Domain;
using ExamService.Models;
using MongoDB.Driver;

namespace ExamService.Services
{
    public class ExamManagementService
    {
        private static readonly TimeSpan ExamCacheTtl = TimeSpan.FromMinutes(2);

        private readonly MongoDbService _mongoDb;
        private readonly IExamAnalyticsProvider? _analyticsProvider;
        private readonly IExamQuestionAutomation? _questionAutomation;
        private readonly IPlatformCache? _cache;
        private readonly IExamQuestionDetailResolver? _questionResolver;
        private readonly IExamAnswerKeyEvaluationPort? _answerKeyEvalPort;
        private readonly IExamSeriesAccessAndContentPort? _seriesPort;

        public ExamManagementService(
            MongoDbService mongoDb,
            IExamAnalyticsProvider? analyticsProvider = null,
            IExamQuestionAutomation? questionAutomation = null,
            IPlatformCache? cache = null,
            IExamQuestionDetailResolver? questionResolver = null,
            IExamAnswerKeyEvaluationPort? answerKeyEvalPort = null,
            IExamSeriesAccessAndContentPort? seriesPort = null)
        {
            _mongoDb = mongoDb;
            _analyticsProvider = analyticsProvider;
            _questionAutomation = questionAutomation;
            _cache = cache;
            _questionResolver = questionResolver;
            _answerKeyEvalPort = answerKeyEvalPort;
            _seriesPort = seriesPort;
        }

        private static string ExamCacheKey(string key) => $"exam:def:{key}";

        public async Task InvalidateExamCacheAsync(string keyOrId, Exam? knownExam = null)
        {
            if (_cache == null) return;

            var keys = new HashSet<string>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(keyOrId)) keys.Add(keyOrId);
            if (!string.IsNullOrWhiteSpace(knownExam?.Id)) keys.Add(knownExam.Id);
            if (!string.IsNullOrWhiteSpace(knownExam?.ExamId)) keys.Add(knownExam.ExamId);

            if (knownExam == null && !string.IsNullOrWhiteSpace(keyOrId))
            {
                var ids = await _mongoDb.Exams
                    .Find(ExamKeyFilter(keyOrId))
                    .Project(e => new { e.Id, e.ExamId })
                    .FirstOrDefaultAsync();
                if (ids != null)
                {
                    if (!string.IsNullOrWhiteSpace(ids.Id)) keys.Add(ids.Id);
                    if (!string.IsNullOrWhiteSpace(ids.ExamId)) keys.Add(ids.ExamId);
                }
            }

            foreach (var k in keys)
                await _cache.RemoveAsync(ExamCacheKey(k));
        }

        private async Task InvalidateExamFamilyCachesAsync(string rootId, string? extraKey = null)
        {
            if (_cache == null || string.IsNullOrWhiteSpace(rootId)) return;

            var siblingIds = await _mongoDb.Exams
                .Find(e => e.ExamId == rootId || e.ParentExamId == rootId)
                .Project(e => new { e.Id, e.ExamId })
                .ToListAsync();

            var keys = new HashSet<string>(StringComparer.Ordinal) { rootId };
            if (!string.IsNullOrWhiteSpace(extraKey)) keys.Add(extraKey);
            foreach (var s in siblingIds)
            {
                if (!string.IsNullOrWhiteSpace(s.Id)) keys.Add(s.Id);
                if (!string.IsNullOrWhiteSpace(s.ExamId)) keys.Add(s.ExamId);
            }

            foreach (var k in keys)
                await _cache.RemoveAsync(ExamCacheKey(k));
        }

        private static FilterDefinition<Exam> ExamKeyFilter(string examId) =>
            Builders<Exam>.Filter.Or(
                Builders<Exam>.Filter.Eq(e => e.ExamId, examId),
                Builders<Exam>.Filter.Eq(e => e.Id, examId));

        private async Task<string> GenerateUniqueExamIdAsync()
        {
            for (int i = 0; i < 15; i++)
            {
                var candidate = $"EXM-{RandomNumberGenerator.GetInt32(100_000, 1_000_000)}";
                if (!await _mongoDb.Exams.Find(e => e.ExamId == candidate).AnyAsync())
                    return candidate;
            }
            return $"EXM-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";
        }

        #region 1. CORE CRUD OPERATIONS

        private static List<ExamSection> NormalizeSections(IEnumerable<ExamSection>? sections, double fallbackMarksPerQuestion = 1.0)
        {
            double defaultMpq = fallbackMarksPerQuestion > 0 ? fallbackMarksPerQuestion : 1.0;
            return (sections ?? Enumerable.Empty<ExamSection>())
                .Select((s, idx) =>
                {
                    double mpq = s.MarksPerQuestion > 0 ? Math.Round(s.MarksPerQuestion, 2, MidpointRounding.AwayFromZero) : defaultMpq;
                    double nmpq = Math.Clamp(Math.Round(s.NegativeMarksPerQuestion, 2, MidpointRounding.AwayFromZero), 0, mpq);
                    return new ExamSection
                    {
                        Id = string.IsNullOrWhiteSpace(s.Id) ? Guid.NewGuid().ToString() : s.Id,
                        Title = string.IsNullOrWhiteSpace(s.Title) ? $"Section {idx + 1}" : s.Title.Trim(),
                        Description = s.Description ?? string.Empty,
                        OrderIndex = idx,
                        MarksPerQuestion = mpq,
                        NegativeMarksPerQuestion = nmpq,
                        QuestionIds = (s.QuestionIds ?? new List<string>()).Where(q => !string.IsNullOrWhiteSpace(q)).Distinct().ToList()
                    };
                })
                .ToList();
        }

        private static void SynchronizeScoringFromSections(Exam exam)
        {
            exam.DefaultMarksPerQuestion = exam.DefaultMarksPerQuestion > 0
                ? Math.Round(exam.DefaultMarksPerQuestion, 2, MidpointRounding.AwayFromZero)
                : 1.0;
            exam.DefaultNegativeMarksPerQuestion = Math.Clamp(
                Math.Round(exam.DefaultNegativeMarksPerQuestion, 2, MidpointRounding.AwayFromZero),
                0,
                exam.DefaultMarksPerQuestion);

            var computedTotal = ExamDomainRules.ComputeExamTotalMarks(exam);
            if (computedTotal > 0)
            {
                exam.TotalMarks = computedTotal;
                if (exam.PassingMarks > exam.TotalMarks)
                    exam.PassingMarks = Math.Round(exam.TotalMarks * 0.4, 2, MidpointRounding.AwayFromZero);
            }

            if (exam.Sections.Any(s => s.NegativeMarksPerQuestion > 0) || exam.DefaultNegativeMarksPerQuestion > 0)
            {
                exam.Grading ??= new ExamGrading();
                exam.Grading.EnableNegativeMarking = true;
            }
        }

        public async Task<Exam> CreateExamAsync(CreateExamRequest request, string userId)
        {
            double defaultMpq = request.DefaultMarksPerQuestion > 0 ? request.DefaultMarksPerQuestion : 1.0;
            var normalizedSections = NormalizeSections(request.Sections, defaultMpq);
            var cleanSeriesId = request.ExamSeriesId?.Trim() ?? string.Empty;
            // Course-to-exam linking has been removed; new exams are never bound to Courses.
            const string cleanCourseId = "";

            if (!string.IsNullOrWhiteSpace(cleanSeriesId))
            {
                var targetSeries = await _mongoDb.ExamSeries
                    .Find(s => (s.SeriesId == cleanSeriesId || s.Id == cleanSeriesId) && !s.IsArchived)
                    .FirstOrDefaultAsync();
                if (targetSeries == null)
                    throw new InvalidOperationException($"Exam Series '{cleanSeriesId}' was not found or is archived.");
                cleanSeriesId = targetSeries.SeriesId;
            }

            var exam = new Exam
            {
                ExamId = await GenerateUniqueExamIdAsync(),
                CourseId = cleanCourseId,
                ExamSeriesId = cleanSeriesId,
                ExamSeriesSectionId = string.IsNullOrWhiteSpace(request.ExamSeriesSectionId) ? null : request.ExamSeriesSectionId.Trim(),
                IsFreePreview = !string.IsNullOrWhiteSpace(cleanSeriesId) && request.IsFreePreview,
                Title = request.Title.Trim(),
                Description = request.Description ?? string.Empty,
                ThumbnailUrl = request.ThumbnailUrl?.Trim() ?? string.Empty,
                DurationMinutes = Math.Max(1, request.DurationMinutes),
                ScheduledStartTime = request.ScheduledStartTime,
                ScheduledEndTime = request.ScheduledEndTime,
                Type = request.Type,
                QuestionIds = (request.QuestionIds ?? new List<string>()).Where(q => !string.IsNullOrWhiteSpace(q)).Distinct().ToList(),
                Sections = normalizedSections,
                Settings = request.Settings ?? new ExamSettings(),
                Grading = request.Grading ?? new ExamGrading(),
                DefaultMarksPerQuestion = defaultMpq,
                DefaultNegativeMarksPerQuestion = Math.Clamp(request.DefaultNegativeMarksPerQuestion, 0, defaultMpq),
                TotalMarks = Math.Max(0, request.TotalMarks),
                PassingMarks = Math.Max(0, request.PassingMarks),
                AllowedStudents = (request.AllowedStudents ?? new List<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToList(),
                BlockedStudents = (request.BlockedStudents ?? new List<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToList(),
                InstructionsHtml = ExamDomainRules.SanitizeInstructionsHtml(request.InstructionsHtml),
                CreatedBy = userId,
                CreatedAt = DateTime.UtcNow,
                Status = request.Status ?? ExamStatus.Draft,
                Version = "1.0",
                IsLatestVersion = true
            };

            SynchronizeScoringFromSections(exam);

            await _mongoDb.Exams.InsertOneAsync(exam);
            await BindExamExclusiveQuestionsAsync(exam);
            if (!string.IsNullOrWhiteSpace(exam.ExamSeriesId))
            {
                await _mongoDb.ExamSeries.UpdateOneAsync(
                    s => s.SeriesId == exam.ExamSeriesId,
                    Builders<ExamSeries>.Update
                        .AddToSet(s => s.ExamIds, exam.ExamId)
                        .Set(s => s.UpdatedAt, DateTime.UtcNow));
                if (_seriesPort != null)
                    await _seriesPort.SyncExamSeriesMappingSqlAsync(exam);
            }
            return exam;
        }

        private async Task<List<string>> GetPublishedSeriesExamIdsAsync()
        {
            var seriesExamLists = await _mongoDb.ExamSeries
                .Find(s => s.IsPublished)
                .Project(s => s.ExamIds)
                .ToListAsync();

            return seriesExamLists
                .SelectMany(list => list ?? new List<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }

        private FilterDefinition<Exam> BuildStudentLinkedFilter(
            FilterDefinitionBuilder<Exam> builder,
            IReadOnlyCollection<string> seriesExamIds)
        {
            var hasCourse = builder.And(
                builder.Ne(e => e.CourseId, null),
                builder.Ne(e => e.CourseId, string.Empty));

            if (seriesExamIds.Count == 0)
                return hasCourse;

            return builder.Or(
                hasCourse,
                builder.In(e => e.ExamId, seriesExamIds),
                builder.In(e => e.Id, seriesExamIds));
        }

        public async Task<List<Exam>> GetAllExamsAsync(string? userId, string? role)
        {
            var builder = Builders<Exam>.Filter;
            var filter = builder.Empty;

            if (role is "Admin" or "SuperAdmin")
            {
                return await _mongoDb.Exams.Find(filter).SortByDescending(e => e.CreatedAt).ToListAsync();
            }

            if (role == "Teacher")
            {
                var managedSeriesIds = string.IsNullOrWhiteSpace(userId)
                    ? new List<string>()
                    : await _mongoDb.ExamSeries
                        .Find(s => s.CreatedBy == userId || s.AssignedTeacherIds.Contains(userId))
                        .Project(s => s.SeriesId)
                        .ToListAsync();

                filter = managedSeriesIds.Count > 0
                    ? builder.Or(
                        builder.Eq(e => e.CreatedBy, userId),
                        builder.In(e => e.ExamSeriesId, managedSeriesIds),
                        builder.Ne(e => e.Status, ExamStatus.Draft))
                    : builder.Or(
                        builder.Eq(e => e.CreatedBy, userId),
                        builder.Ne(e => e.Status, ExamStatus.Draft));
                return await _mongoDb.Exams.Find(filter).SortByDescending(e => e.CreatedAt).ToListAsync();
            }

            // Student view: only published/scheduled/active/completed exams linked to a Course or Published ExamSeries
            var seriesExamIds = await GetPublishedSeriesExamIdsAsync();
            filter = builder.And(
                builder.In(e => e.Status, new[] { ExamStatus.Published, ExamStatus.Scheduled, ExamStatus.Active, ExamStatus.Completed }),
                builder.Not(builder.AnyEq(e => e.BlockedStudents, userId ?? string.Empty)),
                builder.Or(
                    builder.Size(e => e.AllowedStudents, 0),
                    builder.AnyEq(e => e.AllowedStudents, userId ?? string.Empty)
                ),
                BuildStudentLinkedFilter(builder, seriesExamIds)
            );

            return await _mongoDb.Exams.Find(filter).SortByDescending(e => e.CreatedAt).ToListAsync();
        }

        public async Task<List<Exam>> GetExamsByCourseAsync(string courseId, string? userId, string? role)
        {
            if (string.IsNullOrWhiteSpace(courseId)) return new List<Exam>();

            var builder = Builders<Exam>.Filter;
            var filter = builder.And(
                builder.Eq(e => e.CourseId, courseId.Trim()),
                builder.Or(
                    builder.Eq(e => e.ExamSeriesId, null),
                    builder.Eq(e => e.ExamSeriesId, string.Empty)));

            if (role is "Admin" or "SuperAdmin")
            {
                return await _mongoDb.Exams.Find(filter).SortByDescending(e => e.CreatedAt).ToListAsync();
            }

            if (role == "Teacher")
            {
                filter &= builder.Or(
                    builder.Eq(e => e.CreatedBy, userId),
                    builder.Ne(e => e.Status, ExamStatus.Draft)
                );
                return await _mongoDb.Exams.Find(filter).SortByDescending(e => e.CreatedAt).ToListAsync();
            }

            filter &= builder.And(
                builder.In(e => e.Status, new[] { ExamStatus.Published, ExamStatus.Scheduled, ExamStatus.Active, ExamStatus.Completed }),
                builder.Not(builder.AnyEq(e => e.BlockedStudents, userId ?? string.Empty)),
                builder.Or(
                    builder.Size(e => e.AllowedStudents, 0),
                    builder.AnyEq(e => e.AllowedStudents, userId ?? string.Empty)
                )
            );

            return await _mongoDb.Exams.Find(filter).SortByDescending(e => e.CreatedAt).ToListAsync();
        }

        public async Task<List<Exam>> GetExamsByIdsAsync(IReadOnlyCollection<string> examIds)
        {
            var ids = examIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
            if (ids.Count == 0) return new List<Exam>();

            var builder = Builders<Exam>.Filter;
            var list = await _mongoDb.Exams
                .Find(builder.Or(builder.In(e => e.ExamId, ids), builder.In(e => e.Id, ids)))
                .ToListAsync();

            var order = ids.Select((id, idx) => (id, idx)).ToDictionary(x => x.id, x => x.idx, StringComparer.Ordinal);
            return list
                .OrderBy(e => order.TryGetValue(e.ExamId, out var i1) ? i1 : (order.TryGetValue(e.Id, out var i2) ? i2 : int.MaxValue))
                .ToList();
        }

        public async Task<bool> SetExamCourseAsync(string examId, string? courseId)
        {
            var existing = await GetExamByIdAsync(examId);
            if (existing == null) return false;

            var cleanCourseId = courseId?.Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(cleanCourseId) && !string.IsNullOrWhiteSpace(existing.ExamSeriesId))
                return false; // Series-bound exams remain isolated from courses

            var update = Builders<Exam>.Update
                .Set(e => e.CourseId, cleanCourseId)
                .Set(e => e.UpdatedAt, DateTime.UtcNow);
            var result = await _mongoDb.Exams.UpdateOneAsync(ExamKeyFilter(examId), update);
            if (result.MatchedCount > 0)
                await InvalidateExamCacheAsync(examId, existing);
            return result.MatchedCount > 0;
        }

        public async Task<Exam?> GetExamByIdAsync(string examId)
        {
            if (string.IsNullOrWhiteSpace(examId))
                return null;

            if (_cache != null)
            {
                return await _cache.GetOrCreateAsync(
                    ExamCacheKey(examId),
                    async ct => (Exam?)await _mongoDb.Exams.Find(e => e.ExamId == examId || e.Id == examId).FirstOrDefaultAsync(ct),
                    ExamCacheTtl);
            }

            return await _mongoDb.Exams.Find(e => e.ExamId == examId || e.Id == examId).FirstOrDefaultAsync();
        }

        public async Task<bool> UpdateExamAsync(string examId, Exam updatedExam)
        {
            var existing = await GetExamByIdAsync(examId);
            if (existing == null) return false;

            updatedExam.Id = existing.Id;
            updatedExam.ExamId = existing.ExamId;
            // Preserve legacy historical CourseId read-only if it already existed, but never create/change course links.
            updatedExam.CourseId = string.IsNullOrWhiteSpace(existing.ExamSeriesId)
                ? (existing.CourseId ?? string.Empty)
                : string.Empty;
            updatedExam.ExamSeriesId = existing.ExamSeriesId ?? string.Empty;
            updatedExam.ExamSeriesSectionId = existing.ExamSeriesSectionId;
            updatedExam.Title = string.IsNullOrWhiteSpace(updatedExam.Title) ? existing.Title : updatedExam.Title.Trim();
            updatedExam.Description ??= string.Empty;
            updatedExam.ThumbnailUrl = updatedExam.ThumbnailUrl?.Trim() ?? string.Empty;
            updatedExam.DurationMinutes = Math.Max(1, updatedExam.DurationMinutes);
            updatedExam.QuestionIds = (updatedExam.QuestionIds ?? new List<string>()).Where(q => !string.IsNullOrWhiteSpace(q)).Distinct().ToList();
            updatedExam.DefaultMarksPerQuestion = updatedExam.DefaultMarksPerQuestion > 0 ? updatedExam.DefaultMarksPerQuestion : 1.0;
            updatedExam.Sections = NormalizeSections(updatedExam.Sections, updatedExam.DefaultMarksPerQuestion);
            updatedExam.AllowedStudents = (updatedExam.AllowedStudents ?? new List<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToList();
            updatedExam.BlockedStudents = (updatedExam.BlockedStudents ?? new List<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToList();
            updatedExam.InstructionsHtml = ExamDomainRules.SanitizeInstructionsHtml(updatedExam.InstructionsHtml);
            // Preserve existing post-exam answer key unless updated explicitly via answer-key endpoints
            if (updatedExam.AnswerKey == null || updatedExam.AnswerKey.Count == 0)
            {
                updatedExam.AnswerKey = existing.AnswerKey ?? new List<ExamAnswerKeyItem>();
                updatedExam.AnswerKeyUploadedAt = existing.AnswerKeyUploadedAt;
                updatedExam.AnswerKeyUploadedBy = existing.AnswerKeyUploadedBy;
            }
            updatedExam.CreatedBy = existing.CreatedBy;
            updatedExam.CreatedAt = existing.CreatedAt;
            updatedExam.UpdatedAt = DateTime.UtcNow;

            SynchronizeScoringFromSections(updatedExam);

            var result = await _mongoDb.Exams.ReplaceOneAsync(e => e.Id == existing.Id, updatedExam);
            if (result.MatchedCount > 0)
            {
                await BindExamExclusiveQuestionsAsync(updatedExam);
                await InvalidateExamCacheAsync(examId, updatedExam);
                return true;
            }
            return false;
        }

        private async Task BindExamExclusiveQuestionsAsync(Exam exam)
        {
            if (_questionAutomation == null) return;
            var allIds = exam.QuestionIds
                .Concat(exam.Sections.SelectMany(s => s.QuestionIds))
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct()
                .ToList();
            if (allIds.Count > 0)
                await _questionAutomation.BindExclusiveQuestionsAsync(allIds, exam.ExamId);
        }

        public (byte[] Bytes, string ContentType, string FileName) GetExamSectionCsvTemplate()
        {
            if (_questionAutomation == null)
                throw new InvalidOperationException("Question bank automation service is not configured.");
            return _questionAutomation.GenerateExamSectionCsvTemplate();
        }

        public async Task<ExamCsvImportResponse> ImportExamCsvAsync(
            string csvContent,
            string createdBy,
            string? examId,
            string? targetSectionTitle,
            bool dryRun,
            bool skipInvalidRows,
            bool attachToExam)
        {
            if (_questionAutomation == null)
                throw new InvalidOperationException("Question bank automation service is not configured.");

            Exam? targetExam = null;
            if (attachToExam && !string.IsNullOrWhiteSpace(examId))
            {
                targetExam = await GetExamByIdAsync(examId);
                if (targetExam == null)
                {
                    return new ExamCsvImportResponse
                    {
                        Message = "Target exam not found.",
                        DryRun = dryRun,
                        FailedCount = 1,
                        Errors = new List<ExamCsvErrorDto>
                        {
                            new() { RowNumber = 0, Error = "Target exam does not exist." }
                        }
                    };
                }
            }

            var result = await _questionAutomation.ImportExamCsvAsync(
                csvContent,
                createdBy,
                targetExam?.ExamId ?? examId,
                targetSectionTitle,
                dryRun,
                skipInvalidRows);

            if (attachToExam && !dryRun && targetExam != null && result.Sections.Count > 0)
            {
                foreach (var importedSec in result.Sections)
                {
                    var existingSec = targetExam.Sections.FirstOrDefault(s =>
                        s.Title.Trim().Equals(importedSec.SectionTitle.Trim(), StringComparison.OrdinalIgnoreCase));
                    if (existingSec == null)
                    {
                        existingSec = new ExamSection
                        {
                            Title = importedSec.SectionTitle.Trim(),
                            OrderIndex = targetExam.Sections.Count,
                            QuestionIds = new List<string>()
                        };
                        targetExam.Sections.Add(existingSec);
                    }

                    foreach (var qId in importedSec.QuestionIds)
                    {
                        if (!existingSec.QuestionIds.Contains(qId))
                            existingSec.QuestionIds.Add(qId);
                    }
                }

                SynchronizeScoringFromSections(targetExam);
                targetExam.UpdatedAt = DateTime.UtcNow;
                await _mongoDb.Exams.ReplaceOneAsync(e => e.Id == targetExam.Id, targetExam);
                await BindExamExclusiveQuestionsAsync(targetExam);
                await InvalidateExamCacheAsync(targetExam.ExamId, targetExam);
            }

            return result;
        }

        public async Task<AutoGenerateExamQuestionsResponse> AutoGenerateQuestionsAsync(AutoGenerateExamQuestionsRequest request)
        {
            if (_questionAutomation == null)
                throw new InvalidOperationException("Question bank automation service is not configured.");

            return await _questionAutomation.SelectRandomBankQuestionsAsync(request);
        }

        public async Task<(bool Success, string Message, Exam? Exam, AutoGenerateExamQuestionsResponse Generation)> AutoCreateExamAsync(
            AutoCreateExamRequest request,
            string createdBy)
        {
            var cleanSeriesId = request.ExamSeriesId?.Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(cleanSeriesId))
            {
                var targetSeries = await _mongoDb.ExamSeries
                    .Find(s => (s.SeriesId == cleanSeriesId || s.Id == cleanSeriesId) && !s.IsArchived)
                    .FirstOrDefaultAsync();
                if (targetSeries == null)
                    return (false, $"Exam Series '{cleanSeriesId}' was not found or is archived.", null, new AutoGenerateExamQuestionsResponse { Success = false, Message = "Exam Series not found or archived." });
                cleanSeriesId = targetSeries.SeriesId;
            }

            var generation = await AutoGenerateQuestionsAsync(request);
            if (!generation.Success || generation.TotalQuestions == 0)
                return (false, generation.Message, null, generation);

            double defaultMpq = request.DefaultMarksPerQuestion > 0 ? request.DefaultMarksPerQuestion : 1.0;
            var sections = generation.Sections.Select((sec, idx) =>
            {
                var matchedRule = idx < request.Rules.Count ? request.Rules[idx] : null;
                double mpq = matchedRule != null && matchedRule.MarksPerQuestion > 0 ? matchedRule.MarksPerQuestion : (sec.MarksPerQuestion > 0 ? sec.MarksPerQuestion : defaultMpq);
                double nmpq = matchedRule != null ? Math.Clamp(matchedRule.NegativeMarksPerQuestion, 0, mpq) : Math.Clamp(sec.NegativeMarksPerQuestion, 0, mpq);
                return new ExamSection
                {
                    Title = string.IsNullOrWhiteSpace(sec.SectionTitle) ? $"Section {idx + 1}" : sec.SectionTitle,
                    OrderIndex = idx,
                    MarksPerQuestion = mpq,
                    NegativeMarksPerQuestion = nmpq,
                    QuestionIds = sec.QuestionIds.ToList()
                };
            }).ToList();

            var exam = new Exam
            {
                ExamId = await GenerateUniqueExamIdAsync(),
                CourseId = string.Empty,
                ExamSeriesId = cleanSeriesId,
                ExamSeriesSectionId = string.IsNullOrWhiteSpace(request.ExamSeriesSectionId) ? null : request.ExamSeriesSectionId.Trim(),
                IsFreePreview = !string.IsNullOrWhiteSpace(cleanSeriesId) && request.IsFreePreview,
                Title = request.Title.Trim(),
                Description = request.Description ?? string.Empty,
                ThumbnailUrl = request.ThumbnailUrl?.Trim() ?? string.Empty,
                DurationMinutes = Math.Max(1, request.DurationMinutes),
                ScheduledStartTime = request.ScheduledStartTime,
                ScheduledEndTime = request.ScheduledEndTime,
                Type = request.Type,
                Status = request.Status,
                Sections = sections,
                QuestionIds = new List<string>(),
                Settings = request.Settings ?? new ExamSettings(),
                Grading = request.Grading ?? new ExamGrading(),
                DefaultMarksPerQuestion = defaultMpq,
                DefaultNegativeMarksPerQuestion = Math.Clamp(request.DefaultNegativeMarksPerQuestion, 0, defaultMpq),
                InstructionsHtml = ExamDomainRules.SanitizeInstructionsHtml(request.InstructionsHtml),
                CreatedBy = createdBy,
                CreatedAt = DateTime.UtcNow,
                Version = "1.0",
                IsLatestVersion = true
            };

            SynchronizeScoringFromSections(exam);
            exam.PassingMarks = request.PassingMarks ?? Math.Round(exam.TotalMarks * 0.4, 2, MidpointRounding.AwayFromZero);

            var (validRules, ruleError) = ExamDomainRules.ValidateScheduleAndScoring(
                exam.ScheduledStartTime, exam.ScheduledEndTime, exam.TotalMarks, Math.Max(0, exam.PassingMarks), exam.Sections, exam.DefaultMarksPerQuestion, exam.DefaultNegativeMarksPerQuestion);
            if (!validRules)
                return (false, ruleError ?? "Invalid exam configuration.", null, generation);

            await _mongoDb.Exams.InsertOneAsync(exam);
            await BindExamExclusiveQuestionsAsync(exam);
            if (!string.IsNullOrWhiteSpace(exam.ExamSeriesId))
            {
                await _mongoDb.ExamSeries.UpdateOneAsync(
                    s => s.SeriesId == exam.ExamSeriesId,
                    Builders<ExamSeries>.Update
                        .AddToSet(s => s.ExamIds, exam.ExamId)
                        .Set(s => s.UpdatedAt, DateTime.UtcNow));
                if (_seriesPort != null)
                    await _seriesPort.SyncExamSeriesMappingSqlAsync(exam);
            }
            return (true, $"Exam '{exam.Title}' created automatically with {generation.TotalQuestions} random question(s).", exam, generation);
        }

        public async Task<bool> PatchExamAsync(string examId, object patchData)
        {
            var existing = await GetExamByIdAsync(examId);
            if (existing == null || patchData == null) return false;

            try
            {
                var json = JsonSerializer.Serialize(patchData);
                var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);
                if (data == null || data.Count == 0) return false;

                var updates = new List<UpdateDefinition<Exam>>();
                foreach (var kvp in data)
                {
                    var v = kvp.Value;
                    switch (kvp.Key.ToLowerInvariant())
                    {
                        case "title" when v.ValueKind == JsonValueKind.String:
                            var t = v.GetString();
                            if (!string.IsNullOrWhiteSpace(t))
                                updates.Add(Builders<Exam>.Update.Set(e => e.Title, t));
                            break;
                        case "description" when v.ValueKind == JsonValueKind.String:
                            updates.Add(Builders<Exam>.Update.Set(e => e.Description, v.GetString() ?? string.Empty));
                            break;
                        case "thumbnailurl" when v.ValueKind == JsonValueKind.String:
                            updates.Add(Builders<Exam>.Update.Set(e => e.ThumbnailUrl, (v.GetString() ?? string.Empty).Trim()));
                            break;
                        case "courseid" when v.ValueKind == JsonValueKind.String:
                            // Deprecated: course-to-exam linking has been removed; keep historical value immutable.
                            break;
                        case "durationminutes" when v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var dur) && dur > 0:
                            updates.Add(Builders<Exam>.Update.Set(e => e.DurationMinutes, dur));
                            break;
                        case "totalmarks" when v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var tm) && tm >= 0:
                            updates.Add(Builders<Exam>.Update.Set(e => e.TotalMarks, tm));
                            break;
                        case "passingmarks" when v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var pm) && pm >= 0:
                            updates.Add(Builders<Exam>.Update.Set(e => e.PassingMarks, pm));
                            break;
                        case "defaultmarksperquestion" when v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var dmpq) && dmpq > 0:
                            updates.Add(Builders<Exam>.Update.Set(e => e.DefaultMarksPerQuestion, dmpq));
                            break;
                        case "defaultnegativemarksperquestion" when v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var dnmpq) && dnmpq >= 0:
                            updates.Add(Builders<Exam>.Update.Set(e => e.DefaultNegativeMarksPerQuestion, dnmpq));
                            break;
                        case "instructionshtml":
                            updates.Add(Builders<Exam>.Update.Set(
                                e => e.InstructionsHtml,
                                v.ValueKind == JsonValueKind.Null ? null : ExamDomainRules.SanitizeInstructionsHtml(v.GetString())));
                            break;
                        case "scheduledstarttime":
                            if (v.ValueKind == JsonValueKind.Null)
                                updates.Add(Builders<Exam>.Update.Set(e => e.ScheduledStartTime, null));
                            else if (v.ValueKind == JsonValueKind.String && v.TryGetDateTime(out var sst))
                                updates.Add(Builders<Exam>.Update.Set(e => e.ScheduledStartTime, sst));
                            break;
                        case "scheduledendtime":
                            if (v.ValueKind == JsonValueKind.Null)
                                updates.Add(Builders<Exam>.Update.Set(e => e.ScheduledEndTime, null));
                            else if (v.ValueKind == JsonValueKind.String && v.TryGetDateTime(out var set))
                                updates.Add(Builders<Exam>.Update.Set(e => e.ScheduledEndTime, set));
                            break;
                        case "type":
                            if (v.ValueKind == JsonValueKind.String && Enum.TryParse<ExamType>(v.GetString(), true, out var etStr))
                                updates.Add(Builders<Exam>.Update.Set(e => e.Type, etStr));
                            else if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var etInt) && Enum.IsDefined(typeof(ExamType), etInt))
                                updates.Add(Builders<Exam>.Update.Set(e => e.Type, (ExamType)etInt));
                            break;
                        case "status":
                            if (v.ValueKind == JsonValueKind.String && Enum.TryParse<ExamStatus>(v.GetString(), true, out var esStr))
                                updates.Add(Builders<Exam>.Update.Set(e => e.Status, esStr));
                            else if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var esInt) && Enum.IsDefined(typeof(ExamStatus), esInt))
                                updates.Add(Builders<Exam>.Update.Set(e => e.Status, (ExamStatus)esInt));
                            break;
                    }
                }

                if (updates.Count == 0) return false;
                updates.Add(Builders<Exam>.Update.Set(e => e.UpdatedAt, DateTime.UtcNow));

                var result = await _mongoDb.Exams.UpdateOneAsync(e => e.Id == existing.Id, Builders<Exam>.Update.Combine(updates));
                if (result.MatchedCount > 0)
                    await InvalidateExamCacheAsync(examId, existing);
                return result.MatchedCount > 0;
            }
            catch
            {
                return false;
            }
        }

        public async Task<bool> DeleteExamAsync(string examId)
        {
            var deleted = await _mongoDb.Exams.FindOneAndDeleteAsync(e => e.ExamId == examId || e.Id == examId);
            if (deleted == null) return false;

            await _mongoDb.ExamSeries.UpdateManyAsync(
                Builders<ExamSeries>.Filter.Or(
                    Builders<ExamSeries>.Filter.AnyEq(s => s.ExamIds, deleted.ExamId),
                    Builders<ExamSeries>.Filter.AnyEq(s => s.ExamIds, deleted.Id)),
                Builders<ExamSeries>.Update
                    .PullAll(s => s.ExamIds, new[] { deleted.ExamId, deleted.Id })
                    .Set(s => s.UpdatedAt, DateTime.UtcNow));

            if (_seriesPort != null)
                await _seriesPort.RemoveExamSeriesMappingSqlAsync(deleted.ExamId);

            await InvalidateExamCacheAsync(examId, deleted);
            return true;
        }

        #endregion

        #region 2. EXAM LIFECYCLE (Status & Cloning)

        public async Task<bool> ChangeExamStatusAsync(string examId, ExamStatus newStatus)
        {
            var update = Builders<Exam>.Update
                .Set(e => e.Status, newStatus)
                .Set(e => e.UpdatedAt, DateTime.UtcNow);

            var result = await _mongoDb.Exams.UpdateOneAsync(e => e.ExamId == examId || e.Id == examId, update);
            if (result.MatchedCount > 0)
            {
                await InvalidateExamCacheAsync(examId);
                var updated = await GetExamByIdAsync(examId);
                if (updated != null && !string.IsNullOrWhiteSpace(updated.ExamSeriesId) && _seriesPort != null)
                    await _seriesPort.SyncExamSeriesMappingSqlAsync(updated);
            }
            return result.MatchedCount > 0;
        }

        public async Task<string?> CloneExamAsync(string examId, string userId)
        {
            var original = await GetExamByIdAsync(examId);
            if (original == null) return null;

            original.Id = Guid.NewGuid().ToString();
            original.ExamId = await GenerateUniqueExamIdAsync();
            original.Title = $"{original.Title} (Clone)";
            original.Status = ExamStatus.Draft;
            original.CreatedBy = userId;
            original.CreatedAt = DateTime.UtcNow;
            original.UpdatedAt = null;
            original.ParentExamId = null;
            original.Version = "1.0";
            original.IsLatestVersion = true;

            await _mongoDb.Exams.InsertOneAsync(original);
            return original.ExamId;
        }

        public async Task<bool> ScheduleExamAsync(string examId, DateTime startTime)
        {
            var update = Builders<Exam>.Update
                .Set(e => e.ScheduledStartTime, startTime)
                .Set(e => e.Status, ExamStatus.Scheduled)
                .Set(e => e.UpdatedAt, DateTime.UtcNow);

            var result = await _mongoDb.Exams.UpdateOneAsync(ExamKeyFilter(examId), update);
            if (result.MatchedCount > 0)
                await InvalidateExamCacheAsync(examId);
            return result.MatchedCount > 0;
        }

        public async Task<bool> ActivateExamAsync(string examId) =>
            await ChangeExamStatusAsync(examId, ExamStatus.Active);

        #endregion

        #region 3. EXAM CONFIGURATION

        public async Task<bool> UpdateExamSettingsAsync(string examId, ExamSettings settings)
        {
            var update = Builders<Exam>.Update.Set(e => e.Settings, settings).Set(e => e.UpdatedAt, DateTime.UtcNow);
            var result = await _mongoDb.Exams.UpdateOneAsync(ExamKeyFilter(examId), update);
            if (result.MatchedCount > 0)
                await InvalidateExamCacheAsync(examId);
            return result.MatchedCount > 0;
        }

        public async Task<bool> UpdateExamScheduleAsync(string examId, ScheduleRequest request)
        {
            if (request.EndTime.HasValue && request.EndTime.Value < request.StartTime)
                return false;

            var update = Builders<Exam>.Update
                .Set(e => e.ScheduledStartTime, request.StartTime)
                .Set(e => e.ScheduledEndTime, request.EndTime)
                .Set(e => e.Status, ExamStatus.Scheduled)
                .Set(e => e.UpdatedAt, DateTime.UtcNow);

            var result = await _mongoDb.Exams.UpdateOneAsync(ExamKeyFilter(examId), update);
            if (result.MatchedCount > 0)
                await InvalidateExamCacheAsync(examId);
            return result.MatchedCount > 0;
        }

        public async Task<bool> UpdateExamInstructionsAsync(string examId, string instructionsHtml)
        {
            var sanitized = ExamDomainRules.SanitizeInstructionsHtml(instructionsHtml) ?? string.Empty;
            var update = Builders<Exam>.Update.Set(e => e.InstructionsHtml, sanitized).Set(e => e.UpdatedAt, DateTime.UtcNow);
            var result = await _mongoDb.Exams.UpdateOneAsync(ExamKeyFilter(examId), update);
            if (result.MatchedCount > 0)
                await InvalidateExamCacheAsync(examId);
            return result.MatchedCount > 0;
        }

        public async Task<bool> UpdateExamGradingAsync(string examId, ExamGrading grading)
        {
            var update = Builders<Exam>.Update.Set(e => e.Grading, grading).Set(e => e.UpdatedAt, DateTime.UtcNow);
            var result = await _mongoDb.Exams.UpdateOneAsync(ExamKeyFilter(examId), update);
            if (result.MatchedCount > 0)
                await InvalidateExamCacheAsync(examId);
            return result.MatchedCount > 0;
        }

        #endregion

        #region 4. SECTIONS & QUESTIONS MANAGEMENT

        public async Task<bool> AddQuestionAsync(string examId, string questionId)
        {
            if (string.IsNullOrWhiteSpace(questionId)) return false;
            var update = Builders<Exam>.Update
                .AddToSet(e => e.QuestionIds, questionId)
                .Set(e => e.UpdatedAt, DateTime.UtcNow);
            var result = await _mongoDb.Exams.UpdateOneAsync(ExamKeyFilter(examId), update);
            if (result.MatchedCount > 0)
                await InvalidateExamCacheAsync(examId);
            return result.MatchedCount > 0;
        }

        public async Task<bool> RemoveQuestionAsync(string examId, string questionId)
        {
            var exam = await GetExamByIdAsync(examId);
            if (exam == null) return false;

            bool removed = exam.QuestionIds.RemoveAll(q => q == questionId) > 0;
            foreach (var sec in exam.Sections)
            {
                if (sec.QuestionIds.RemoveAll(q => q == questionId) > 0)
                    removed = true;
            }
            if (!removed) return false;

            exam.UpdatedAt = DateTime.UtcNow;
            var result = await _mongoDb.Exams.ReplaceOneAsync(e => e.Id == exam.Id, exam);
            if (result.MatchedCount > 0)
                await InvalidateExamCacheAsync(examId, exam);
            return result.MatchedCount > 0;
        }

        public async Task<bool> ReorderQuestionsAsync(string examId, List<string> orderedIds)
        {
            var deduplicated = (orderedIds ?? new List<string>()).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList();
            var update = Builders<Exam>.Update.Set(e => e.QuestionIds, deduplicated).Set(e => e.UpdatedAt, DateTime.UtcNow);
            var result = await _mongoDb.Exams.UpdateOneAsync(ExamKeyFilter(examId), update);
            if (result.MatchedCount > 0)
                await InvalidateExamCacheAsync(examId);
            return result.MatchedCount > 0;
        }

        public async Task<List<string>?> RandomizeQuestionsAsync(string examId)
        {
            var exam = await GetExamByIdAsync(examId);
            if (exam == null) return null;

            var list = exam.QuestionIds.ToArray();
            RandomNumberGenerator.Shuffle(list.AsSpan());
            exam.QuestionIds = list.ToList();
            exam.UpdatedAt = DateTime.UtcNow;

            await _mongoDb.Exams.ReplaceOneAsync(e => e.Id == exam.Id, exam);
            await InvalidateExamCacheAsync(examId, exam);
            return exam.QuestionIds;
        }

        public async Task<string?> AddSectionAsync(string examId, CreateSectionRequest request)
        {
            var exam = await GetExamByIdAsync(examId);
            if (exam == null) return null;

            double mpq = request.MarksPerQuestion > 0 ? Math.Round(request.MarksPerQuestion, 2, MidpointRounding.AwayFromZero) : exam.DefaultMarksPerQuestion;
            double nmpq = Math.Clamp(Math.Round(request.NegativeMarksPerQuestion, 2, MidpointRounding.AwayFromZero), 0, mpq);

            var newSection = new ExamSection
            {
                Title = request.Title,
                Description = request.Description,
                OrderIndex = exam.Sections.Count,
                MarksPerQuestion = mpq,
                NegativeMarksPerQuestion = nmpq
            };

            exam.Sections.Add(newSection);
            SynchronizeScoringFromSections(exam);
            exam.UpdatedAt = DateTime.UtcNow;

            await _mongoDb.Exams.ReplaceOneAsync(e => e.Id == exam.Id, exam);
            await InvalidateExamCacheAsync(examId, exam);
            return newSection.Id;
        }

        public async Task<bool> UpdateSectionAsync(string examId, string sectionId, UpdateSectionRequest request)
        {
            var exam = await GetExamByIdAsync(examId);
            if (exam == null) return false;

            var section = exam.Sections.FirstOrDefault(s => s.Id == sectionId);
            if (section == null) return false;

            double mpq = request.MarksPerQuestion > 0 ? Math.Round(request.MarksPerQuestion, 2, MidpointRounding.AwayFromZero) : 1.0;
            double nmpq = Math.Clamp(Math.Round(request.NegativeMarksPerQuestion, 2, MidpointRounding.AwayFromZero), 0, mpq);

            section.Title = request.Title;
            section.Description = request.Description;
            section.MarksPerQuestion = mpq;
            section.NegativeMarksPerQuestion = nmpq;
            section.QuestionIds = (request.QuestionIds ?? new List<string>()).Where(q => !string.IsNullOrWhiteSpace(q)).Distinct().ToList();
            SynchronizeScoringFromSections(exam);
            exam.UpdatedAt = DateTime.UtcNow;

            var result = await _mongoDb.Exams.ReplaceOneAsync(e => e.Id == exam.Id, exam);
            if (result.MatchedCount > 0)
                await InvalidateExamCacheAsync(examId, exam);
            return result.MatchedCount > 0;
        }

        public async Task<bool> DeleteSectionAsync(string examId, string sectionId)
        {
            var update = Builders<Exam>.Update.PullFilter(e => e.Sections, s => s.Id == sectionId).Set(e => e.UpdatedAt, DateTime.UtcNow);
            var result = await _mongoDb.Exams.UpdateOneAsync(ExamKeyFilter(examId), update);
            if (result.ModifiedCount > 0)
                await InvalidateExamCacheAsync(examId);
            return result.ModifiedCount > 0;
        }

        public async Task<bool> ReorderSectionsAsync(string examId, List<string> orderedIds)
        {
            var exam = await GetExamByIdAsync(examId);
            if (exam == null) return false;

            var distinctIds = (orderedIds ?? new List<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (distinctIds.Count != exam.Sections.Count) return false;

            var reordered = distinctIds
                .Select(id => exam.Sections.FirstOrDefault(s => s.Id == id))
                .Where(s => s != null)
                .ToList();

            if (reordered.Count != exam.Sections.Count) return false;
            for (int i = 0; i < reordered.Count; i++) reordered[i]!.OrderIndex = i;

            var update = Builders<Exam>.Update.Set(e => e.Sections, reordered!).Set(e => e.UpdatedAt, DateTime.UtcNow);
            var result = await _mongoDb.Exams.UpdateOneAsync(e => e.Id == exam.Id, update);
            if (result.MatchedCount > 0)
                await InvalidateExamCacheAsync(examId, exam);
            return result.MatchedCount > 0;
        }

        #endregion

        #region 5. CANDIDATES & ACCESS CONTROL

        public async Task<bool> AddCandidatesBulkAsync(string examId, List<string> userIds)
        {
            if (userIds == null || userIds.Count == 0) return false;
            var update = Builders<Exam>.Update.AddToSetEach(e => e.AllowedStudents, userIds).Set(e => e.UpdatedAt, DateTime.UtcNow);
            var result = await _mongoDb.Exams.UpdateOneAsync(ExamKeyFilter(examId), update);
            if (result.MatchedCount > 0)
                await InvalidateExamCacheAsync(examId);
            return result.MatchedCount > 0;
        }

        public async Task<bool> RemoveCandidateAsync(string examId, string userId)
        {
            var update = Builders<Exam>.Update.Pull(e => e.AllowedStudents, userId).Set(e => e.UpdatedAt, DateTime.UtcNow);
            var result = await _mongoDb.Exams.UpdateOneAsync(ExamKeyFilter(examId), update);
            if (result.MatchedCount > 0)
                await InvalidateExamCacheAsync(examId);
            return result.MatchedCount > 0;
        }

        public async Task<bool> BlockCandidateAsync(string examId, string userId)
        {
            var update = Builders<Exam>.Update
                .Pull(e => e.AllowedStudents, userId)
                .AddToSet(e => e.BlockedStudents, userId)
                .Set(e => e.UpdatedAt, DateTime.UtcNow);

            var result = await _mongoDb.Exams.UpdateOneAsync(ExamKeyFilter(examId), update);
            if (result.MatchedCount > 0)
                await InvalidateExamCacheAsync(examId);
            return result.MatchedCount > 0;
        }

        public async Task<bool> AllowCandidateAsync(string examId, string userId)
        {
            var update = Builders<Exam>.Update
                .Pull(e => e.BlockedStudents, userId)
                .AddToSet(e => e.AllowedStudents, userId)
                .Set(e => e.UpdatedAt, DateTime.UtcNow);

            var result = await _mongoDb.Exams.UpdateOneAsync(ExamKeyFilter(examId), update);
            if (result.MatchedCount > 0)
                await InvalidateExamCacheAsync(examId);
            return result.MatchedCount > 0;
        }

        #endregion

        #region 6. VERSIONING

        public async Task<List<ExamVersionDto>> GetExamVersionsAsync(string examId)
        {
            var current = await GetExamByIdAsync(examId);
            var rootId = current?.ParentExamId ?? current?.ExamId ?? examId;

            var versions = await _mongoDb.Exams
                .Find(e => e.ExamId == rootId || e.ParentExamId == rootId || e.ExamId == examId)
                .SortByDescending(e => e.CreatedAt)
                .ToListAsync();

            return versions.Select(v => new ExamVersionDto
            {
                VersionId = v.Version,
                ExamId = v.ExamId,
                CreatedAt = v.CreatedAt,
                CreatedBy = v.CreatedBy,
                IsActiveVersion = v.IsLatestVersion
            }).ToList();
        }

        public async Task<Exam?> GetVersionAsync(string examId, string versionId)
        {
            var versions = await _mongoDb.Exams
                .Find(e => (e.ExamId == examId || e.ParentExamId == examId) && (e.Version == versionId || e.ExamId == versionId))
                .FirstOrDefaultAsync();
            if (versions != null) return versions;

            var current = await GetExamByIdAsync(examId);
            if (current?.ParentExamId != null)
            {
                return await _mongoDb.Exams
                    .Find(e => (e.ExamId == current.ParentExamId || e.ParentExamId == current.ParentExamId) && (e.Version == versionId || e.ExamId == versionId))
                    .FirstOrDefaultAsync();
            }
            return null;
        }

        public async Task<string?> CreateNewVersionAsync(string examId, string userId)
        {
            var original = await GetExamByIdAsync(examId);
            if (original == null) return null;

            var rootId = original.ParentExamId ?? original.ExamId;

            var existingVersions = await _mongoDb.Exams
                .Find(e => e.ExamId == rootId || e.ParentExamId == rootId)
                .Project(e => new { e.Id, e.ExamId, e.Version })
                .ToListAsync();
            var existingVersionStrings = existingVersions.Select(v => v.Version).ToList();

            await _mongoDb.Exams.UpdateManyAsync(
                e => e.ExamId == rootId || e.ParentExamId == rootId,
                Builders<Exam>.Update.Set(e => e.IsLatestVersion, false));

            var newVersionValue = ExamDomainRules.ComputeNextMinorVersion(existingVersionStrings, original.Version);

            original.ParentExamId = rootId;
            original.Id = Guid.NewGuid().ToString();
            original.ExamId = await GenerateUniqueExamIdAsync();
            original.Version = newVersionValue;
            original.IsLatestVersion = true;
            original.Status = ExamStatus.Draft;
            original.CreatedBy = userId;
            original.CreatedAt = DateTime.UtcNow;
            original.UpdatedAt = null;
            original.InstructionsHtml = ExamDomainRules.SanitizeInstructionsHtml(original.InstructionsHtml);

            await _mongoDb.Exams.InsertOneAsync(original);
            if (_cache != null)
            {
                var keys = new HashSet<string>(StringComparer.Ordinal) { examId, rootId };
                foreach (var v in existingVersions)
                {
                    if (!string.IsNullOrWhiteSpace(v.Id)) keys.Add(v.Id);
                    if (!string.IsNullOrWhiteSpace(v.ExamId)) keys.Add(v.ExamId);
                }
                foreach (var k in keys)
                    await _cache.RemoveAsync(ExamCacheKey(k));
            }
            return original.ExamId;
        }

        public async Task<bool> PublishVersionAsync(string examId, string versionId)
        {
            var versionExam = await GetVersionAsync(examId, versionId);
            if (versionExam == null) return false;

            var rootId = versionExam.ParentExamId ?? versionExam.ExamId;
            await _mongoDb.Exams.UpdateManyAsync(
                e => e.ExamId == rootId || e.ParentExamId == rootId,
                Builders<Exam>.Update.Set(e => e.IsLatestVersion, false));

            var update = Builders<Exam>.Update
                .Set(e => e.IsLatestVersion, true)
                .Set(e => e.Status, ExamStatus.Published)
                .Set(e => e.UpdatedAt, DateTime.UtcNow);
            var result = await _mongoDb.Exams.UpdateOneAsync(e => e.Id == versionExam.Id, update);
            if (result.MatchedCount > 0)
                await InvalidateExamFamilyCachesAsync(rootId, examId);
            return result.MatchedCount > 0;
        }

        public async Task<bool> RestoreVersionAsync(string examId, string versionId)
        {
            var targetVersion = await GetVersionAsync(examId, versionId);
            var currentExam = await GetExamByIdAsync(examId);
            if (targetVersion == null || currentExam == null) return false;

            var update = Builders<Exam>.Update
                .Set(e => e.Title, targetVersion.Title)
                .Set(e => e.Description, targetVersion.Description)
                .Set(e => e.DurationMinutes, targetVersion.DurationMinutes)
                .Set(e => e.QuestionIds, targetVersion.QuestionIds)
                .Set(e => e.Sections, targetVersion.Sections)
                .Set(e => e.Settings, targetVersion.Settings)
                .Set(e => e.Grading, targetVersion.Grading)
                .Set(e => e.InstructionsHtml, targetVersion.InstructionsHtml)
                .Set(e => e.TotalMarks, targetVersion.TotalMarks)
                .Set(e => e.PassingMarks, targetVersion.PassingMarks)
                .Set(e => e.UpdatedAt, DateTime.UtcNow);

            var result = await _mongoDb.Exams.UpdateOneAsync(e => e.Id == currentExam.Id, update);
            if (result.MatchedCount > 0)
                await InvalidateExamCacheAsync(examId, currentExam);
            return result.MatchedCount > 0;
        }

        #endregion

        #region 7. ANALYTICS

        public async Task<ExamStatisticsDto?> GetExamStatisticsAsync(string examId)
        {
            var exam = await GetExamByIdAsync(examId);
            if (exam == null) return null;

            if (_analyticsProvider != null)
                return await _analyticsProvider.GetExamStatisticsAsync(exam);

            return new ExamStatisticsDto { ExamId = exam.ExamId };
        }

        public async Task<PerformanceMetricsDto?> GetPerformanceMetricsAsync(string examId)
        {
            var exam = await GetExamByIdAsync(examId);
            if (exam == null) return null;

            if (_analyticsProvider != null)
                return await _analyticsProvider.GetPerformanceMetricsAsync(exam);

            return new PerformanceMetricsDto();
        }

        public async Task<CompletionStatsDto?> GetCompletionStatsAsync(string examId)
        {
            var exam = await GetExamByIdAsync(examId);
            if (exam == null) return null;

            if (_analyticsProvider != null)
                return await _analyticsProvider.GetCompletionStatsAsync(exam);

            return new CompletionStatsDto { AverageTimeToComplete = "0m 0s" };
        }

        public async Task<QuestionAnalysisDto?> GetQuestionAnalysisAsync(string examId)
        {
            var exam = await GetExamByIdAsync(examId);
            if (exam == null) return null;

            if (_analyticsProvider != null)
                return await _analyticsProvider.GetQuestionAnalysisAsync(exam);

            return new QuestionAnalysisDto();
        }

        #endregion

        #region MAPPING UTILITIES

        public static ExamDto ToExamDto(Exam exam)
        {
            return new ExamDto
            {
                Id = exam.Id,
                ExamId = exam.ExamId,
                CourseId = exam.CourseId,
                ExamSeriesId = exam.ExamSeriesId ?? string.Empty,
                ExamSeriesSectionId = exam.ExamSeriesSectionId,
                IsFreePreview = exam.IsFreePreview,
                Title = exam.Title,
                Description = exam.Description,
                ThumbnailUrl = exam.ThumbnailUrl ?? string.Empty,
                DurationMinutes = exam.DurationMinutes,
                ScheduledStartTime = exam.ScheduledStartTime,
                ScheduledEndTime = exam.ScheduledEndTime,
                Type = exam.Type,
                Status = exam.Status,
                CreatedBy = exam.CreatedBy,
                CreatedAt = exam.CreatedAt,
                Version = exam.Version,
                QuestionCount = exam.QuestionIds.Count + exam.Sections.Sum(s => s.QuestionIds.Count),
                SectionCount = exam.Sections.Count,
                DefaultMarksPerQuestion = exam.DefaultMarksPerQuestion > 0 ? exam.DefaultMarksPerQuestion : 1.0,
                DefaultNegativeMarksPerQuestion = Math.Max(0, exam.DefaultNegativeMarksPerQuestion),
                TotalMarks = exam.TotalMarks,
                PassingMarks = exam.PassingMarks,
                HasAnswerKey = exam.AnswerKey != null && exam.AnswerKey.Count > 0,
                AnswerKeyUploadedAt = exam.AnswerKeyUploadedAt,
                Settings = exam.Settings,
                Grading = exam.Grading
            };
        }

        #endregion

        public async Task<bool> CompleteExamAsync(string examId) =>
            await ChangeExamStatusAsync(examId, ExamStatus.Completed);

        public async Task<List<Exam>> GetUpcomingExamsAsync(string? userId = null, string? role = null)
        {
            var builder = Builders<Exam>.Filter;
            var filter = builder.And(
                builder.In(e => e.Status, new[] { ExamStatus.Scheduled, ExamStatus.Published }),
                builder.Gt(e => e.ScheduledStartTime, DateTime.UtcNow)
            );

            if (role is not ("Teacher" or "Admin" or "SuperAdmin"))
            {
                var seriesExamIds = await GetPublishedSeriesExamIdsAsync();
                filter = builder.And(
                    filter,
                    builder.Not(builder.AnyEq(e => e.BlockedStudents, userId ?? string.Empty)),
                    builder.Or(
                        builder.Size(e => e.AllowedStudents, 0),
                        builder.AnyEq(e => e.AllowedStudents, userId ?? string.Empty)),
                    BuildStudentLinkedFilter(builder, seriesExamIds));
            }

            return await _mongoDb.Exams.Find(filter).SortBy(e => e.ScheduledStartTime).ToListAsync();
        }

        public async Task<List<Exam>> GetActiveExamsAsync(string? userId = null, string? role = null)
        {
            var builder = Builders<Exam>.Filter;
            var filter = builder.Eq(e => e.Status, ExamStatus.Active);

            if (role is not ("Teacher" or "Admin" or "SuperAdmin"))
            {
                var seriesExamIds = await GetPublishedSeriesExamIdsAsync();
                filter = builder.And(
                    filter,
                    builder.Not(builder.AnyEq(e => e.BlockedStudents, userId ?? string.Empty)),
                    builder.Or(
                        builder.Size(e => e.AllowedStudents, 0),
                        builder.AnyEq(e => e.AllowedStudents, userId ?? string.Empty)),
                    BuildStudentLinkedFilter(builder, seriesExamIds));
            }

            return await _mongoDb.Exams.Find(filter).SortByDescending(e => e.CreatedAt).ToListAsync();
        }

        #region 8. POST-EXAM ANSWER KEY & EVALUATION

        public async Task<object?> GetAnswerKeyWorkspaceAsync(string examId)
        {
            var exam = await GetExamByIdAsync(examId);
            if (exam == null) return null;

            var orderedIds = ExamDisplayIdHelper.BuildOrderedQuestionIds(
                exam.Sections.Select(s => (s.OrderIndex, (IEnumerable<string>)s.QuestionIds)),
                exam.QuestionIds);
            var displayIdMap = ExamDisplayIdHelper.BuildQuestionDisplayIdMap(
                exam.ExamId,
                exam.Sections.Select(s => (s.OrderIndex, (IEnumerable<string>)s.QuestionIds)),
                exam.QuestionIds);

            var details = _questionResolver != null && orderedIds.Count > 0
                ? await _questionResolver.ResolveQuestionDetailsAsync(orderedIds)
                : new List<ExamQuestionDetailDto>();
            var detailMap = details.ToDictionary(d => d.Id, StringComparer.Ordinal);
            var keyMap = (exam.AnswerKey ?? new List<ExamAnswerKeyItem>())
                .ToDictionary(k => k.QuestionId, StringComparer.Ordinal);

            var sectionsPayload = exam.Sections
                .OrderBy(s => s.OrderIndex)
                .Select(sec => new
                {
                    sec.Id,
                    sec.Title,
                    sec.OrderIndex,
                    sec.MarksPerQuestion,
                    sec.NegativeMarksPerQuestion,
                    questions = sec.QuestionIds
                        .Where(id => !string.IsNullOrWhiteSpace(id))
                        .Distinct(StringComparer.Ordinal)
                        .Select(qId => BuildAnswerKeyQuestionRow(
                            qId,
                            orderedIds.IndexOf(qId) + 1,
                            displayIdMap.GetValueOrDefault(qId, qId),
                            detailMap,
                            keyMap))
                        .ToList()
                })
                .ToList();

            var sectionAssigned = exam.Sections.SelectMany(s => s.QuestionIds).ToHashSet(StringComparer.Ordinal);
            var unsectionedPayload = exam.QuestionIds
                .Where(id => !string.IsNullOrWhiteSpace(id) && !sectionAssigned.Contains(id))
                .Distinct(StringComparer.Ordinal)
                .Select(qId => BuildAnswerKeyQuestionRow(
                    qId,
                    orderedIds.IndexOf(qId) + 1,
                    displayIdMap.GetValueOrDefault(qId, qId),
                    detailMap,
                    keyMap))
                .ToList();

            return new
            {
                examId = exam.ExamId,
                title = exam.Title,
                hasAnswerKey = (exam.AnswerKey?.Count ?? 0) > 0,
                answerKeyUploadedAt = exam.AnswerKeyUploadedAt,
                answerKeyUploadedBy = exam.AnswerKeyUploadedBy,
                sections = sectionsPayload,
                unsectionedQuestions = unsectionedPayload,
                answerKey = exam.AnswerKey ?? new List<ExamAnswerKeyItem>()
            };
        }

        private static object BuildAnswerKeyQuestionRow(
            string qId,
            int questionNo,
            string displayQuestionId,
            Dictionary<string, ExamQuestionDetailDto> detailMap,
            Dictionary<string, ExamAnswerKeyItem> keyMap)
        {
            detailMap.TryGetValue(qId, out var q);
            keyMap.TryGetValue(qId, out var ak);
            return new
            {
                questionId = qId,
                questionNo,
                displayQuestionId,
                questionText = q?.QuestionText ?? displayQuestionId,
                type = q?.Type ?? "MCQ",
                options = q?.Options.Select((o, idx) => new
                {
                    o.Id,
                    optionNo = idx + 1,
                    displayId = ExamDisplayIdHelper.FormatOptionDisplayId(displayQuestionId, idx + 1),
                    label = idx < 26 ? ((char)('A' + idx)).ToString() : (idx + 1).ToString(CultureInfo.InvariantCulture),
                    o.Text
                }).ToList() ?? [],
                correctAnswer = ak?.CorrectAnswer,
                correctOptions = ak?.CorrectOptions ?? new List<string>()
            };
        }

        public async Task<(bool Success, string Message, List<ExamAnswerKeyItem> SavedEntries, ExamAnswerKeyEvaluationSummary? Evaluation)> SaveAnswerKeyAsync(
            string examId,
            SaveExamAnswerKeyRequest request,
            string updatedBy,
            CancellationToken cancellationToken = default)
        {
            var exam = await GetExamByIdAsync(examId);
            if (exam == null)
                return (false, "Exam not found.", new List<ExamAnswerKeyItem>(), null);

            var orderedIds = ExamDisplayIdHelper.BuildOrderedQuestionIds(
                exam.Sections.Select(s => (s.OrderIndex, (IEnumerable<string>)s.QuestionIds)),
                exam.QuestionIds);
            var validQuestionIds = orderedIds.ToHashSet(StringComparer.Ordinal);
            var displayIdMap = ExamDisplayIdHelper.BuildQuestionDisplayIdMap(
                exam.ExamId,
                exam.Sections.Select(s => (s.OrderIndex, (IEnumerable<string>)s.QuestionIds)),
                exam.QuestionIds);
            var reverseDisplayIdMap = displayIdMap.ToDictionary(kvp => kvp.Value, kvp => kvp.Key, StringComparer.OrdinalIgnoreCase);

            var details = _questionResolver != null && orderedIds.Count > 0
                ? await _questionResolver.ResolveQuestionDetailsAsync(orderedIds)
                : new List<ExamQuestionDetailDto>();
            var detailById = details.ToDictionary(d => d.Id, StringComparer.Ordinal);

            var now = DateTime.UtcNow;
            var merged = (exam.AnswerKey ?? new List<ExamAnswerKeyItem>())
                .Where(k => validQuestionIds.Contains(k.QuestionId))
                .ToDictionary(k => k.QuestionId, StringComparer.Ordinal);

            foreach (var entry in request.Entries ?? new List<ExamAnswerKeyEntryRequest>())
            {
                var rawQId = entry.QuestionId?.Trim();
                if (string.IsNullOrWhiteSpace(rawQId))
                    continue;

                var qId = validQuestionIds.Contains(rawQId)
                    ? rawQId
                    : reverseDisplayIdMap.TryGetValue(rawQId, out var mappedQId)
                        ? mappedQId
                        : ExamDisplayIdHelper.TryResolveQuestionNumber(rawQId, exam.ExamId, out int qNum) &&
                          qNum >= 1 && qNum <= orderedIds.Count
                            ? orderedIds[qNum - 1]
                            : null;

                if (string.IsNullOrWhiteSpace(qId) || !validQuestionIds.Contains(qId))
                    continue;

                detailById.TryGetValue(qId, out var qDetail);
                var displayQId = displayIdMap.GetValueOrDefault(qId, qId);

                var cleanOpts = (entry.CorrectOptions ?? new List<string>())
                    .Where(o => !string.IsNullOrWhiteSpace(o))
                    .Select(o =>
                    {
                        var trimmed = o.Trim();
                        if (qDetail != null && qDetail.Options.Count > 0)
                        {
                            var matched = ResolveOptionToken(trimmed, qDetail.Options, displayQId);
                            if (matched != null) return matched.Id;
                        }
                        return trimmed;
                    })
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var cleanAns = string.IsNullOrWhiteSpace(entry.CorrectAnswer) ? null : entry.CorrectAnswer.Trim();
                if (cleanAns != null && qDetail != null && qDetail.Options.Count > 0)
                {
                    var matchedAns = ResolveOptionToken(cleanAns, qDetail.Options, displayQId);
                    if (matchedAns != null) cleanAns = matchedAns.Id;
                }

                if (cleanAns == null && cleanOpts.Count == 1)
                    cleanAns = cleanOpts[0];

                merged[qId] = new ExamAnswerKeyItem
                {
                    QuestionId = qId,
                    CorrectAnswer = cleanAns,
                    CorrectOptions = cleanOpts,
                    UpdatedBy = updatedBy,
                    UpdatedAt = now
                };
            }

            var savedList = validQuestionIds
                .Where(merged.ContainsKey)
                .Select(id => merged[id])
                .ToList();

            var update = Builders<Exam>.Update
                .Set(e => e.AnswerKey, savedList)
                .Set(e => e.AnswerKeyUploadedAt, now)
                .Set(e => e.AnswerKeyUploadedBy, updatedBy)
                .Set(e => e.UpdatedAt, now);

            await _mongoDb.Exams.UpdateOneAsync(e => e.Id == exam.Id, update, cancellationToken: cancellationToken);
            await InvalidateExamCacheAsync(examId, exam);

            ExamAnswerKeyEvaluationSummary? summary = null;
            if (request.AutoEvaluate && _answerKeyEvalPort != null)
            {
                summary = await _answerKeyEvalPort.EvaluateExamAttemptsAsync(exam.ExamId, request.PublishResults, cancellationToken);
            }

            return (true, $"Saved answer key for {savedList.Count} question(s).", savedList, summary);
        }

        public async Task<(byte[] Bytes, string ContentType, string FileName)?> GenerateAnswerKeyCsvTemplateAsync(string examId)
        {
            var exam = await GetExamByIdAsync(examId);
            if (exam == null) return null;

            var orderedIds = ExamDisplayIdHelper.BuildOrderedQuestionIds(
                exam.Sections.Select(s => (s.OrderIndex, (IEnumerable<string>)s.QuestionIds)),
                exam.QuestionIds);
            var displayIdMap = ExamDisplayIdHelper.BuildQuestionDisplayIdMap(
                exam.ExamId,
                exam.Sections.Select(s => (s.OrderIndex, (IEnumerable<string>)s.QuestionIds)),
                exam.QuestionIds);

            var details = _questionResolver != null && orderedIds.Count > 0
                ? await _questionResolver.ResolveQuestionDetailsAsync(orderedIds)
                : new List<ExamQuestionDetailDto>();
            var detailMap = details.ToDictionary(d => d.Id, StringComparer.Ordinal);
            var existingKeys = (exam.AnswerKey ?? new List<ExamAnswerKeyItem>())
                .ToDictionary(k => k.QuestionId, StringComparer.Ordinal);

            var sb = new StringBuilder();
            sb.AppendLine("QuestionNo,QuestionId,Section,Type,QuestionText,Options,CorrectAnswer,CorrectOptions");

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var sec in exam.Sections.OrderBy(s => s.OrderIndex))
            {
                foreach (var qId in sec.QuestionIds)
                {
                    if (!seen.Add(qId)) continue;
                    AppendAnswerKeyTemplateRow(sb, orderedIds.IndexOf(qId) + 1, sec.Title, qId, displayIdMap.GetValueOrDefault(qId, qId), detailMap, existingKeys);
                }
            }

            foreach (var qId in exam.QuestionIds)
            {
                if (!seen.Add(qId)) continue;
                AppendAnswerKeyTemplateRow(sb, orderedIds.IndexOf(qId) + 1, "General", qId, displayIdMap.GetValueOrDefault(qId, qId), detailMap, existingKeys);
            }

            var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
            return (bytes, "text/csv; charset=utf-8", $"answer_key_{exam.ExamId}.csv");
        }

        private static void AppendAnswerKeyTemplateRow(
            StringBuilder sb,
            int questionNo,
            string sectionTitle,
            string qId,
            string displayQuestionId,
            Dictionary<string, ExamQuestionDetailDto> detailMap,
            Dictionary<string, ExamAnswerKeyItem> existingKeys)
        {
            detailMap.TryGetValue(qId, out var q);
            existingKeys.TryGetValue(qId, out var key);

            var optionsHint = q?.Options != null && q.Options.Count > 0
                ? string.Join(" | ", q.Options.Select((o, i) =>
                    $"{i + 1} ({ExamDisplayIdHelper.FormatOptionDisplayId(displayQuestionId, i + 1)}): {o.Text}"))
                : string.Empty;

            string ansCell = key?.CorrectAnswer ?? string.Empty;
            string optsCell = string.Empty;
            if (q != null && q.Options.Count > 0 && key != null)
            {
                var optionNums = new List<string>();
                foreach (var optId in key.CorrectOptions)
                {
                    int idx = q.Options.FindIndex(o => o.Id == optId);
                    if (idx >= 0) optionNums.Add((idx + 1).ToString(CultureInfo.InvariantCulture));
                }
                if (optionNums.Count > 0)
                {
                    if (q.Type == "MultipleCorrect") optsCell = string.Join("|", optionNums);
                    else ansCell = optionNums[0];
                }
            }

            sb.AppendLine(string.Join(",",
                CsvSecuritySanitizer.EscapeCell(questionNo.ToString(CultureInfo.InvariantCulture)),
                CsvSecuritySanitizer.EscapeCell(displayQuestionId),
                CsvSecuritySanitizer.EscapeCell(sectionTitle),
                CsvSecuritySanitizer.EscapeCell(q?.Type ?? "MCQ"),
                CsvSecuritySanitizer.EscapeCell(q?.QuestionText ?? string.Empty),
                CsvSecuritySanitizer.EscapeCell(optionsHint),
                CsvSecuritySanitizer.EscapeCell(ansCell),
                CsvSecuritySanitizer.EscapeCell(optsCell)));
        }

        public async Task<ExamAnswerKeyCsvImportResult> ImportAnswerKeyCsvAsync(
            string examId,
            string csvContent,
            string updatedBy,
            bool autoEvaluate = true,
            bool publishResults = false,
            CancellationToken cancellationToken = default)
        {
            var result = new ExamAnswerKeyCsvImportResult();
            var exam = await GetExamByIdAsync(examId);
            if (exam == null)
            {
                result.Message = "Exam not found.";
                result.FailedCount = 1;
                result.Errors.Add(new ExamCsvErrorDto { RowNumber = 0, Error = "Exam not found." });
                return result;
            }

            var orderedIds = ExamDisplayIdHelper.BuildOrderedQuestionIds(
                exam.Sections.Select(s => (s.OrderIndex, (IEnumerable<string>)s.QuestionIds)),
                exam.QuestionIds);
            var displayIdMap = ExamDisplayIdHelper.BuildQuestionDisplayIdMap(
                exam.ExamId,
                exam.Sections.Select(s => (s.OrderIndex, (IEnumerable<string>)s.QuestionIds)),
                exam.QuestionIds);

            var details = _questionResolver != null && orderedIds.Count > 0
                ? await _questionResolver.ResolveQuestionDetailsAsync(orderedIds)
                : new List<ExamQuestionDetailDto>();
            var detailById = details.ToDictionary(d => d.Id, StringComparer.Ordinal);
            var detailByDisplayId = new Dictionary<string, ExamQuestionDetailDto>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in displayIdMap)
            {
                if (detailById.TryGetValue(kvp.Key, out var d))
                    detailByDisplayId[kvp.Value] = d;
            }
            var detailsByText = details
                .GroupBy(d => d.QuestionText.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            List<List<string>> rows;
            try
            {
                rows = ParseSimpleCsvRecords(csvContent);
            }
            catch (InvalidOperationException ex)
            {
                result.FailedCount = 1;
                result.Message = ex.Message;
                result.Errors.Add(new ExamCsvErrorDto { RowNumber = 1, Error = ex.Message });
                return result;
            }

            if (rows.Count == 0)
            {
                result.Message = "CSV must contain at least one answer key row.";
                return result;
            }

            var headerNorms = rows[0]
                .Select(c => new string(c.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant())
                .ToList();
            bool hasHeaderRow = headerNorms.Any(h =>
                h is "questionno" or "qno" or "questionnumber" or "qnum" or "no"
                    or "displayquestionid" or "questionid" or "id" or "question" or "questiontext"
                    or "correctanswer" or "correctoption" or "correctoptions" or "correctoptionno"
                    or "optionno" or "optno" or "answer" or "answers" or "correct");

            var colMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (hasHeaderRow)
            {
                for (int i = 0; i < headerNorms.Count; i++)
                {
                    if (!string.IsNullOrEmpty(headerNorms[i]))
                        colMap.TryAdd(headerNorms[i], i);
                }
            }
            else if (rows[0].Count >= 2)
            {
                // Support headerless minimal CSV: <QuestionNoOrId>,<OptionNoOrAnswer>
                colMap["questionno"] = 0;
                colMap["correctanswer"] = 1;
            }

            int startRow = hasHeaderRow ? 1 : 0;
            if (rows.Count <= startRow)
            {
                result.Message = "CSV must contain a header row and at least one answer key row.";
                return result;
            }

            string GetCell(List<string> row, params string[] keys)
            {
                foreach (var k in keys)
                {
                    if (colMap.TryGetValue(k, out int idx) && idx >= 0 && idx < row.Count)
                        return row[idx].Trim();
                }
                return string.Empty;
            }

            var entries = new List<ExamAnswerKeyEntryRequest>();
            result.TotalRows = rows.Count - startRow;

            for (int r = startRow; r < rows.Count; r++)
            {
                var row = rows[r];
                var qNoRaw = GetCell(row, "questionno", "qno", "questionnumber", "qnum", "no");
                var qIdRaw = GetCell(row, "displayquestionid", "questionid", "id");
                var qTextRaw = GetCell(row, "questiontext", "question");
                var qLookupToken = !string.IsNullOrEmpty(qIdRaw) ? qIdRaw : qNoRaw;
                ExamQuestionDetailDto? question = null;

                if (!string.IsNullOrEmpty(qLookupToken) && detailById.TryGetValue(qLookupToken, out var qById))
                    question = qById;
                else if (!string.IsNullOrEmpty(qLookupToken) && detailByDisplayId.TryGetValue(qLookupToken, out var qByDisplay))
                    question = qByDisplay;
                else if (ExamDisplayIdHelper.TryResolveQuestionNumber(qLookupToken, exam.ExamId, out int qNum) &&
                         qNum >= 1 && qNum <= orderedIds.Count &&
                         detailById.TryGetValue(orderedIds[qNum - 1], out var qByNumber))
                    question = qByNumber;
                else if (!string.IsNullOrEmpty(qTextRaw) && detailsByText.TryGetValue(qTextRaw, out var qByText))
                    question = qByText;

                if (question == null)
                {
                    result.Errors.Add(new ExamCsvErrorDto
                    {
                        RowNumber = r + 1,
                        QuestionPreview = !string.IsNullOrEmpty(qLookupToken) ? qLookupToken : qTextRaw,
                        Error = "Question not found in this exam."
                    });
                    continue;
                }

                var displayQId = displayIdMap.GetValueOrDefault(question.Id, question.Id);
                var ansRaw = GetCell(row, "correctoptionno", "optionno", "optno", "correctanswer", "answer", "correct");
                var optsRaw = GetCell(row, "correctoptions", "correctoption", "answers");

                if (question.Type is "MCQ" or "TrueFalse")
                {
                    var rawToken = !string.IsNullOrEmpty(ansRaw) ? ansRaw : optsRaw;
                    if (string.IsNullOrWhiteSpace(rawToken))
                    {
                        result.Errors.Add(new ExamCsvErrorDto { RowNumber = r + 1, QuestionPreview = question.QuestionText, Error = "Missing CorrectAnswer." });
                        continue;
                    }
                    var matched = ResolveOptionToken(rawToken, question.Options, displayQId);
                    if (matched == null)
                    {
                        result.Errors.Add(new ExamCsvErrorDto { RowNumber = r + 1, QuestionPreview = question.QuestionText, Error = $"Option '{rawToken}' did not match any option on this question." });
                        continue;
                    }
                    entries.Add(new ExamAnswerKeyEntryRequest
                    {
                        QuestionId = question.Id,
                        CorrectAnswer = matched.Id,
                        CorrectOptions = new List<string> { matched.Id }
                    });
                }
                else if (question.Type == "MultipleCorrect")
                {
                    var rawList = !string.IsNullOrEmpty(optsRaw) ? optsRaw : ansRaw;
                    var tokens = rawList.Split(new[] { '|', ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    var matchedIds = new List<string>();
                    string? badTok = null;
                    foreach (var tok in tokens)
                    {
                        var matched = ResolveOptionToken(tok, question.Options, displayQId);
                        if (matched == null) { badTok = tok; break; }
                        if (!matchedIds.Contains(matched.Id)) matchedIds.Add(matched.Id);
                    }
                    if (badTok != null || matchedIds.Count == 0)
                    {
                        result.Errors.Add(new ExamCsvErrorDto
                        {
                            RowNumber = r + 1,
                            QuestionPreview = question.QuestionText,
                            Error = badTok != null ? $"Option '{badTok}' did not match question options." : "Missing CorrectOptions."
                        });
                        continue;
                    }
                    entries.Add(new ExamAnswerKeyEntryRequest
                    {
                        QuestionId = question.Id,
                        CorrectOptions = matchedIds
                    });
                }
                else
                {
                    var textAns = !string.IsNullOrEmpty(ansRaw) ? ansRaw : optsRaw;
                    if (!string.IsNullOrWhiteSpace(textAns))
                    {
                        entries.Add(new ExamAnswerKeyEntryRequest
                        {
                            QuestionId = question.Id,
                            CorrectAnswer = textAns
                        });
                    }
                }
            }

            result.FailedCount = result.Errors.Count;
            result.MatchedCount = entries.Count;

            if (entries.Count == 0)
            {
                result.Message = "No valid answer key entries matched this exam.";
                return result;
            }

            var (ok, saveMsg, saved, evalSummary) = await SaveAnswerKeyAsync(
                examId,
                new SaveExamAnswerKeyRequest { Entries = entries, AutoEvaluate = autoEvaluate, PublishResults = publishResults },
                updatedBy,
                cancellationToken);

            result.SavedEntries = saved;
            result.Evaluation = evalSummary;
            result.Message = ok
                ? (evalSummary != null ? $"{saveMsg} {evalSummary.Message}" : saveMsg)
                : saveMsg;
            return result;
        }

        public async Task<ExamAnswerKeyEvaluationSummary?> EvaluateExamWithAnswerKeyAsync(
            string examId,
            bool publishResults = false,
            CancellationToken cancellationToken = default)
        {
            var exam = await GetExamByIdAsync(examId);
            if (exam == null || _answerKeyEvalPort == null) return null;
            return await _answerKeyEvalPort.EvaluateExamAttemptsAsync(exam.ExamId, publishResults, cancellationToken);
        }

        private static ExamQuestionOptionDetail? ResolveOptionToken(
            string rawToken,
            List<ExamQuestionOptionDetail> options,
            string? displayQuestionId = null)
        {
            var token = rawToken.Trim();
            if (string.IsNullOrEmpty(token) || options.Count == 0) return null;

            var byText = options.FirstOrDefault(o => o.Text.Trim().Equals(token, StringComparison.OrdinalIgnoreCase));
            if (byText != null) return byText;

            var byId = options.FirstOrDefault(o => o.Id.Equals(token, StringComparison.OrdinalIgnoreCase));
            if (byId != null) return byId;

            if (ExamDisplayIdHelper.TryResolveOptionNumber(token, displayQuestionId, out int resolvedOptNo) &&
                resolvedOptNo >= 1 && resolvedOptNo <= options.Count)
            {
                return options[resolvedOptNo - 1];
            }

            var upper = new string(token.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
            if (upper is "T" or "YES")
                return options.FirstOrDefault(o => o.Text.Equals("True", StringComparison.OrdinalIgnoreCase)) ?? options[0];
            if (upper is "F" or "NO" && options.Count > 1)
                return options.FirstOrDefault(o => o.Text.Equals("False", StringComparison.OrdinalIgnoreCase)) ?? options[1];

            return null;
        }

        private static List<List<string>> ParseSimpleCsvRecords(string csvText)
        {
            var records = new List<List<string>>();
            if (string.IsNullOrWhiteSpace(csvText)) return records;

            var text = csvText.TrimStart('\uFEFF');
            var row = new List<string>();
            var field = new StringBuilder();
            bool inQuotes = false;
            bool fieldStarted = false;

            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (inQuotes)
                {
                    if (c == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                        else inQuotes = false;
                    }
                    else field.Append(c);
                    continue;
                }

                if (c == '"' && !fieldStarted) { inQuotes = true; fieldStarted = true; }
                else if (c == ',') { row.Add(field.ToString()); field.Clear(); fieldStarted = false; }
                else if (c == '\r' || c == '\n')
                {
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                    row.Add(field.ToString());
                    field.Clear();
                    fieldStarted = false;
                    if (row.Any(cell => !string.IsNullOrWhiteSpace(cell))) records.Add(row);
                    row = new List<string>();
                }
                else { field.Append(c); fieldStarted = true; }
            }

            if (inQuotes) throw new InvalidOperationException("Malformed CSV: unterminated quoted field.");
            if (field.Length > 0 || row.Count > 0)
            {
                row.Add(field.ToString());
                if (row.Any(cell => !string.IsNullOrWhiteSpace(cell))) records.Add(row);
            }
            return records;
        }

        #endregion
    }
}
