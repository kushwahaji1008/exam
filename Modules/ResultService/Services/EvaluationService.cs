using System.Globalization;
using System.Text;
using System.Text.Json;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Common;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using ExamPlatform.BuildingBlocks.Security;
using Microsoft.EntityFrameworkCore;
using MongoDB.Driver;
using ResultService.Domain;
using ResultService.Models;

namespace ResultService.Services
{
    public class EvaluationInputData
    {
        public string AttemptId { get; set; } = string.Empty;
        public string ExamId { get; set; } = string.Empty;
        public string ExamTitle { get; set; } = string.Empty;
        public string? CourseId { get; set; }
        public string? ExamSeriesId { get; set; }
        public string SubjectName { get; set; } = "General";
        public DateTime ExamDateUtc { get; set; } = DateTime.UtcNow;
        public string UserId { get; set; } = string.Empty;
        public string StudentName { get; set; } = string.Empty;
        public string RollNumber { get; set; } = string.Empty;
        public string DefaultLanguage { get; set; } = "en";
        public double PassingMarks { get; set; }
        public bool HasExplicitPassingMarks { get; set; } = false;
        public double TotalMarks { get; set; }
        public bool EnableNegativeMarking { get; set; }
        public double NegativeMarkingPercentage { get; set; }
        public bool ShowResultsImmediately { get; set; }
        public bool IsAnswerKeyUploaded { get; set; }
        public List<EvaluationQuestionInput> Questions { get; set; } = new();
    }

    public class EvaluationOptionInput
    {
        public string Id { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
        public string? TextHi { get; set; }
    }

    public class EvaluationQuestionInput
    {
        public string QuestionId { get; set; } = string.Empty;
        public string DisplayQuestionId { get; set; } = string.Empty;
        public string SectionId { get; set; } = string.Empty;
        public string SectionTitle { get; set; } = "General";
        public int SectionOrderIndex { get; set; }
        public string QuestionType { get; set; } = "MCQ";
        public double Marks { get; set; } = 1.0;
        public double? NegativeMarks { get; set; }
        public string SelectedLanguage { get; set; } = "en";
        public List<string> AvailableLanguages { get; set; } = new() { "en" };
        public string QuestionText { get; set; } = string.Empty;
        public string? QuestionTextHi { get; set; }
        public string? Instructions { get; set; }
        public string? InstructionsHi { get; set; }
        public string? PassageText { get; set; }
        public string? PassageTextHi { get; set; }
        public string? AssertionText { get; set; }
        public string? AssertionTextHi { get; set; }
        public string? ReasonText { get; set; }
        public string? ReasonTextHi { get; set; }
        public string? Explanation { get; set; }
        public string? ExplanationHi { get; set; }
        public List<EvaluationOptionInput> Options { get; set; } = new();
        public string? CorrectAnswer { get; set; }
        public List<string> CorrectOptions { get; set; } = new();
        public string? SubjectId { get; set; }
        public string? TopicId { get; set; }
        public string? ChapterId { get; set; }
        public int TimeSpentSeconds { get; set; } = 0;
        public string? SelectedOption { get; set; }
        public List<string> SelectedOptions { get; set; } = new();
        public string? TextAnswer { get; set; }
        public string? CodeAnswer { get; set; }
    }

    public partial class EvaluationService
    {
        private readonly MongoDbService _mongoDb;
        private readonly IAttemptEvaluationSource? _evaluationSource;
        private readonly IBackgroundJobQueue? _backgroundJobQueue;
        private readonly IResultDisplayLookup? _displayLookup;
        private readonly IStudyActivityRecorderPort? _studyRecorder;
        private readonly IDbContextFactory<PlatformRelationalDbContext>? _relationalDbFactory;

        public EvaluationService(
            MongoDbService mongoDb,
            IAttemptEvaluationSource? evaluationSource = null,
            IBackgroundJobQueue? backgroundJobQueue = null,
            IResultDisplayLookup? displayLookup = null,
            IStudyActivityRecorderPort? studyRecorder = null,
            IDbContextFactory<PlatformRelationalDbContext>? relationalDbFactory = null)
        {
            _mongoDb = mongoDb;
            _evaluationSource = evaluationSource;
            _backgroundJobQueue = backgroundJobQueue;
            _displayLookup = displayLookup;
            _studyRecorder = studyRecorder;
            _relationalDbFactory = relationalDbFactory;
        }

        private async Task EnqueuePostEvaluationJobsAsync(
            string examId,
            string? resultId,
            string? correlationId,
            bool pregenerateCertificate)
        {
            if (_backgroundJobQueue == null)
                return;

            var bucket5s = DateTime.UtcNow.Ticks / TimeSpan.FromSeconds(5).Ticks;
            await _backgroundJobQueue.EnqueueAsync(
                BackgroundJobTypes.AnalyticsProjectExam,
                JsonSerializer.Serialize(new { examId }),
                correlationId: correlationId ?? examId,
                idempotencyKey: $"proj:{examId}:{bucket5s}");

            if (pregenerateCertificate && !string.IsNullOrWhiteSpace(resultId))
            {
                await _backgroundJobQueue.EnqueueAsync(
                    BackgroundJobTypes.CertificatePregenerate,
                    JsonSerializer.Serialize(new { resultId }),
                    correlationId: resultId,
                    idempotencyKey: $"cert:pre:{resultId}");
            }
        }

        // ==========================================
        // 1. AUTOMATIC ATTEMPT EVALUATION ENGINE
        // ==========================================
        public async Task<ExamResult?> EvaluateAttemptAsync(string attemptId, bool recalculate = false)
        {
            var existing = await GetResultByAttemptAsync(attemptId);
            if (existing != null && !recalculate && existing.Status != ResultStatus.PendingCalculation)
                return existing;

            if (_evaluationSource == null) return existing;

            var input = await _evaluationSource.LoadEvaluationDataAsync(attemptId);
            if (input == null) return null;

            bool hasObjectiveQuestions = input.Questions.Any(q =>
            {
                var qt = q.QuestionType?.Trim() ?? string.Empty;
                return !(qt.Equals("Subjective", StringComparison.OrdinalIgnoreCase)
                      || qt.Equals("LongAnswer", StringComparison.OrdinalIgnoreCase)
                      || qt.Equals("Essay", StringComparison.OrdinalIgnoreCase)
                      || qt.Equals("CodeEvaluation", StringComparison.OrdinalIgnoreCase)
                      || qt.Equals("Code", StringComparison.OrdinalIgnoreCase));
            });
            bool hasAnyKey = input.IsAnswerKeyUploaded || input.Questions.Any(q =>
                !string.IsNullOrWhiteSpace(q.CorrectAnswer) || (q.CorrectOptions?.Count ?? 0) > 0);
            bool awaitingAnswerKey = hasObjectiveQuestions && !hasAnyKey;

            var breakdown = new List<QuestionGrade>(input.Questions.Count);
            bool anyNeedsManual = false;

            foreach (var q in input.Questions)
            {
                var grade = EvaluateQuestion(q, input.EnableNegativeMarking, input.NegativeMarkingPercentage);
                if (awaitingAnswerKey)
                {
                    grade.Score = 0;
                    grade.IsCorrect = false;
                }
                if (grade.NeedsManualGrading) anyNeedsManual = true;
                breakdown.Add(grade);
            }

            var sectionBreakdown = ResultDomainRules.ComputeSectionBreakdown(breakdown);
            double totalScore = awaitingAnswerKey
                ? 0
                : Math.Round(Math.Max(0, breakdown.Sum(b => b.Score)), 2, MidpointRounding.AwayFromZero);
            double maxScore = Math.Round(input.TotalMarks > 0 ? input.TotalMarks : breakdown.Sum(b => b.MaxScore), 2, MidpointRounding.AwayFromZero);
            double passingScore = Math.Round(
                ResultDomainRules.ResolvePassingScore(maxScore, input.PassingMarks, input.HasExplicitPassingMarks),
                2,
                MidpointRounding.AwayFromZero);
            double percentage = awaitingAnswerKey ? 0 : ResultDomainRules.ComputePercentage(totalScore, maxScore);
            bool passed = !awaitingAnswerKey && !anyNeedsManual && totalScore >= passingScore;

            var status = awaitingAnswerKey
                ? ResultStatus.PendingCalculation
                : (anyNeedsManual
                    ? ResultStatus.AwaitingManualGrading
                    : (input.ShowResultsImmediately ? ResultStatus.Published : ResultStatus.Calculated));

            var now = DateTime.UtcNow;

            if (existing != null)
            {
                existing.Breakdown = breakdown;
                existing.SectionBreakdown = sectionBreakdown;
                existing.IsAwaitingAnswerKey = awaitingAnswerKey;
                existing.TotalScore = totalScore;
                existing.MaxScore = maxScore;
                existing.PassingScore = passingScore;
                existing.Percentage = percentage;
                existing.IsPassed = passed;
                existing.Status = status;
                existing.CalculatedAt = awaitingAnswerKey ? null : now;
                existing.FinalizedAt = null;
                existing.PublishedAt = status == ResultStatus.Published ? now : null;
                existing.Version++;

                await _mongoDb.Results.ReplaceOneAsync(r => r.Id == existing.Id, existing);
            }
            else
            {
                existing = new ExamResult
                {
                    AttemptId = attemptId,
                    ExamId = input.ExamId,
                    UserId = input.UserId,
                    Breakdown = breakdown,
                    SectionBreakdown = sectionBreakdown,
                    IsAwaitingAnswerKey = awaitingAnswerKey,
                    TotalScore = totalScore,
                    MaxScore = maxScore,
                    PassingScore = passingScore,
                    Percentage = percentage,
                    IsPassed = passed,
                    Status = status,
                    CalculatedAt = awaitingAnswerKey ? null : now,
                    PublishedAt = status == ResultStatus.Published ? now : null
                };

                try
                {
                    await _mongoDb.Results.InsertOneAsync(existing);
                }
                catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
                {
                    var winner = await GetResultByAttemptAsync(attemptId);
                    if (winner != null) return winner;
                    throw;
                }
            }

            if (!awaitingAnswerKey)
            {
                await SaveResponseSheetSnapshotAsync(existing, input);

                await _evaluationSource.UpdateEvaluatedAttemptAsync(
                    attemptId,
                    existing.TotalScore,
                    existing.Percentage,
                    existing.IsPassed,
                    breakdown);

                if (status == ResultStatus.Published)
                {
                    await _evaluationSource.NotifyResultPublishedAsync(
                        input.UserId,
                        input.ExamId,
                        existing.TotalScore,
                        existing.MaxScore,
                        existing.IsPassed);

                    await RecordPublishedExamPerformancePointsAsync(existing, input.ExamSeriesId, input.CourseId);
                }

                await EnqueuePostEvaluationJobsAsync(
                    input.ExamId,
                    existing.Id,
                    attemptId,
                    status == ResultStatus.Published && existing.IsPassed);
            }

            return existing;
        }

        public async Task<(int AttemptsFound, int EvaluatedCount, int PublishedCount, int AwaitingManualCount)> EvaluateExamAttemptsAsync(
            string examId,
            bool publishResults = false,
            CancellationToken cancellationToken = default)
        {
            if (_evaluationSource == null)
                return (0, 0, 0, 0);

            var attemptIds = await _evaluationSource.GetEvaluableAttemptIdsForExamAsync(examId, cancellationToken);
            int evaluated = 0;
            int published = 0;
            int awaitingManual = 0;

            foreach (var attemptId in attemptIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var res = await EvaluateAttemptAsync(attemptId, recalculate: true);
                if (res == null) continue;
                evaluated++;

                if (res.Status == ResultStatus.AwaitingManualGrading)
                    awaitingManual++;
                else if (res.Status == ResultStatus.Published)
                    published++;
                else if (publishResults && res.Status is ResultStatus.Calculated or ResultStatus.Finalized)
                {
                    if (await ChangeStatusAsync(res.Id, ResultStatus.Published))
                        published++;
                }
            }

            return (attemptIds.Count, evaluated, published, awaitingManual);
        }

        public async Task<bool> InvalidateResultByAttemptAsync(string attemptId)
        {
            var existing = await GetResultByAttemptAsync(attemptId);
            if (existing == null) return false;

            await _mongoDb.Certificates.DeleteManyAsync(c => c.ResultId == existing.Id);

            var update = Builders<ExamResult>.Update
                .Set(r => r.Status, ResultStatus.PendingCalculation)
                .Set(r => r.TotalScore, 0)
                .Set(r => r.Percentage, 0)
                .Set(r => r.IsPassed, false)
                .Set(r => r.Breakdown, new List<QuestionGrade>())
                .Set(r => r.CalculatedAt, null)
                .Set(r => r.FinalizedAt, null)
                .Set(r => r.PublishedAt, null)
                .Inc(r => r.Version, 1);

            var res = await _mongoDb.Results.UpdateOneAsync(r => r.Id == existing.Id, update);
            return res.ModifiedCount > 0;
        }

        public static QuestionGrade EvaluateQuestion(EvaluationQuestionInput q, bool examNegativeMarking, double examNegativePercentage) =>
            ResultDomainRules.EvaluateQuestion(q, examNegativeMarking, examNegativePercentage);

        // ==========================================
        // 2. RESULTS & GRADING
        // ==========================================
        public async Task<List<ExamResult>> GetAllResultsAsync() =>
            await _mongoDb.Results.Find(_ => true).SortByDescending(r => r.CalculatedAt).ToListAsync();

        public async Task<ExamResult?> GetResultByIdAsync(string resultId) =>
            await _mongoDb.Results.Find(r => r.Id == resultId).FirstOrDefaultAsync();

        public async Task<bool> ChangeStatusAsync(string resultId, ResultStatus status)
        {
            var result = await GetResultByIdAsync(resultId);
            if (result == null) return false;

            if (status == ResultStatus.Calculated && result.Status is ResultStatus.PendingCalculation or ResultStatus.Calculated)
            {
                var recalc = await EvaluateAttemptAsync(result.AttemptId, recalculate: true);
                return recalc != null;
            }

            bool hasPendingManual = result.Breakdown.Any(b => b.NeedsManualGrading);
            if (!ResultDomainRules.CanTransition(result.Status, status, hasPendingManual))
                return false;

            var now = DateTime.UtcNow;
            var update = Builders<ExamResult>.Update
                .Set(r => r.Status, status)
                .Inc(r => r.Version, 1);

            if (status == ResultStatus.Calculated)
            {
                update = update
                    .Set(r => r.CalculatedAt, now)
                    .Set(r => r.FinalizedAt, null)
                    .Set(r => r.PublishedAt, null);
            }
            else if (status == ResultStatus.Finalized)
            {
                update = update
                    .Set(r => r.FinalizedAt, now)
                    .Set(r => r.PublishedAt, null);
            }
            else if (status == ResultStatus.Published)
            {
                update = update.Set(r => r.PublishedAt, now);
            }

            var res = await _mongoDb.Results.UpdateOneAsync(
                r => r.Id == resultId && r.Version == result.Version,
                update);

            if (res.MatchedCount > 0 && status == ResultStatus.Published && result.Status != ResultStatus.Published)
            {
                await MarkResponseSheetDeclaredAsync(result.Id, now);

                if (_evaluationSource != null)
                    await _evaluationSource.NotifyResultPublishedAsync(result.UserId, result.ExamId, result.TotalScore, result.MaxScore, result.IsPassed);

                await EnqueuePostEvaluationJobsAsync(
                    result.ExamId,
                    result.Id,
                    result.AttemptId,
                    result.IsPassed);

                await RecordPublishedExamPerformancePointsAsync(result, null, null);
            }

            return res.MatchedCount > 0;
        }

        public async Task<bool> BulkPublishAsync(List<string> resultIds)
        {
            if (resultIds == null || resultIds.Count == 0) return false;

            var candidates = await _mongoDb.Results
                .Find(r => resultIds.Contains(r.Id)
                           && (r.Status == ResultStatus.Calculated || r.Status == ResultStatus.Finalized))
                .ToListAsync();

            var eligible = candidates
                .Where(r => !r.Breakdown.Any(b => b.NeedsManualGrading))
                .ToList();

            if (eligible.Count == 0) return false;

            var eligibleIds = eligible.Select(r => r.Id).ToList();
            var now = DateTime.UtcNow;
            var update = Builders<ExamResult>.Update
                .Set(r => r.Status, ResultStatus.Published)
                .Set(r => r.PublishedAt, now)
                .Inc(r => r.Version, 1);

            var res = await _mongoDb.Results.UpdateManyAsync(
                r => eligibleIds.Contains(r.Id) && r.Status != ResultStatus.Published,
                update);

            if (res.ModifiedCount > 0)
            {
                var wonTransition = res.ModifiedCount == eligible.Count
                    ? eligible
                    : eligible.Where(e =>
                        _mongoDb.Results.Find(r => r.Id == e.Id && r.PublishedAt == now).Any()).ToList();

                foreach (var r in wonTransition)
                {
                    await MarkResponseSheetDeclaredAsync(r.Id, now);
                }

                if (_evaluationSource != null)
                {
                    foreach (var r in wonTransition)
                    {
                        await _evaluationSource.NotifyResultPublishedAsync(r.UserId, r.ExamId, r.TotalScore, r.MaxScore, r.IsPassed);
                    }
                }

                foreach (var r in wonTransition)
                {
                    await EnqueuePostEvaluationJobsAsync(r.ExamId, r.Id, r.AttemptId, r.IsPassed);
                    await RecordPublishedExamPerformancePointsAsync(r, null, null);
                }
            }

            return res.MatchedCount > 0;
        }

        public async Task<bool> GradeQuestionAsync(string resultId, string questionId, double score, string evaluatorId, string? overrideReason = null)
        {
            var initial = await GetResultByIdAsync(resultId);
            if (initial == null) return false;

            var targetQuestion = initial.Breakdown.FirstOrDefault(b => b.QuestionId == questionId);
            if (targetQuestion == null) return false;

            double maxAllowed = Math.Max(0, targetQuestion.MaxScore);
            double clampedScore = Math.Round(Math.Clamp(score, -maxAllowed, maxAllowed), 2, MidpointRounding.AwayFromZero);

            var elemFilter = Builders<ExamResult>.Filter.And(
                Builders<ExamResult>.Filter.Eq(r => r.Id, resultId),
                Builders<ExamResult>.Filter.ElemMatch(r => r.Breakdown, b => b.QuestionId == questionId));

            var elemUpdate = Builders<ExamResult>.Update
                .Set("Breakdown.$.Score", clampedScore)
                .Set("Breakdown.$.IsCorrect", clampedScore > 0)
                .Set("Breakdown.$.NeedsManualGrading", false)
                .Set("Breakdown.$.EvaluatorId", evaluatorId);

            if (overrideReason != null)
                elemUpdate = elemUpdate.Set("Breakdown.$.OverrideReason", overrideReason);

            var elemRes = await _mongoDb.Results.UpdateOneAsync(elemFilter, elemUpdate);
            if (elemRes.MatchedCount == 0) return false;

            for (int attempt = 0; attempt < 5; attempt++)
            {
                var latest = await GetResultByIdAsync(resultId);
                if (latest == null) return false;

                double totalScore = Math.Round(Math.Max(0, latest.Breakdown.Sum(x => x.Score)), 2, MidpointRounding.AwayFromZero);
                double percentage = ResultDomainRules.ComputePercentage(totalScore, latest.MaxScore);
                var updatedSections = ResultDomainRules.ComputeSectionBreakdown(latest.Breakdown);
                bool hasPendingManual = latest.Breakdown.Any(b => b.NeedsManualGrading);
                bool isPassed = !hasPendingManual && totalScore >= latest.PassingScore;

                var update = Builders<ExamResult>.Update
                    .Set(r => r.TotalScore, totalScore)
                    .Set(r => r.Percentage, percentage)
                    .Set(r => r.IsPassed, isPassed)
                    .Set(r => r.SectionBreakdown, updatedSections)
                    .Inc(r => r.Version, 1);

                if (!hasPendingManual && latest.Status == ResultStatus.AwaitingManualGrading)
                {
                    update = update
                        .Set(r => r.Status, ResultStatus.Calculated)
                        .Set(r => r.CalculatedAt, DateTime.UtcNow);
                }

                var casRes = await _mongoDb.Results.UpdateOneAsync(
                    r => r.Id == resultId && r.Version == latest.Version,
                    update);

                if (casRes.ModifiedCount > 0)
                {
                    if (_evaluationSource != null)
                    {
                        await _evaluationSource.UpdateEvaluatedAttemptAsync(
                            latest.AttemptId,
                            totalScore,
                            percentage,
                            isPassed,
                            latest.Breakdown);
                    }
                    return true;
                }
            }

            return false;
        }

        public async Task<bool> FinalizeManualReviewAsync(string resultId)
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                var result = await GetResultByIdAsync(resultId);
                if (result == null) return false;

                if (result.Breakdown.Any(b => b.NeedsManualGrading))
                    return false;

                double totalScore = Math.Round(Math.Max(0, result.Breakdown.Sum(x => x.Score)), 2, MidpointRounding.AwayFromZero);
                double percentage = ResultDomainRules.ComputePercentage(totalScore, result.MaxScore);
                var updatedSections = ResultDomainRules.ComputeSectionBreakdown(result.Breakdown);
                bool isPassed = totalScore >= result.PassingScore;

                var update = Builders<ExamResult>.Update
                    .Set(r => r.TotalScore, totalScore)
                    .Set(r => r.Percentage, percentage)
                    .Set(r => r.IsPassed, isPassed)
                    .Set(r => r.SectionBreakdown, updatedSections)
                    .Set(r => r.Status, ResultStatus.Finalized)
                    .Set(r => r.FinalizedAt, DateTime.UtcNow)
                    .Inc(r => r.Version, 1);

                var res = await _mongoDb.Results.UpdateOneAsync(
                    r => r.Id == resultId && r.Version == result.Version,
                    update);

                if (res.ModifiedCount > 0)
                {
                    if (_evaluationSource != null)
                    {
                        await _evaluationSource.UpdateEvaluatedAttemptAsync(
                            result.AttemptId,
                            totalScore,
                            percentage,
                            isPassed,
                            result.Breakdown);
                    }
                    return true;
                }
            }

            return false;
        }

        // ==========================================
        // 3. CROSS-ENTITY QUERIES & RANKING
        // ==========================================
        public async Task<List<ExamResult>> GetResultsByUserAsync(string userId) =>
            await _mongoDb.Results.Find(r => r.UserId == userId).SortByDescending(r => r.CalculatedAt).ToListAsync();

        public async Task<List<ExamResult>> GetResultsByExamAsync(string examId) =>
            await _mongoDb.Results.Find(r => r.ExamId == examId).SortByDescending(r => r.TotalScore).ToListAsync();

        public async Task<ExamResult?> GetResultByAttemptAsync(string attemptId) =>
            await _mongoDb.Results.Find(r => r.AttemptId == attemptId).FirstOrDefaultAsync();

        public async Task<(int Rank, int TotalStudents, double Percentile)?> GetStudentRankAsync(string resultId)
        {
            var target = await GetResultByIdAsync(resultId);
            if (target == null) return null;

            var fb = Builders<ExamResult>.Filter;
            var statusFilter = target.Status == ResultStatus.Published
                ? fb.Eq(r => r.Status, ResultStatus.Published)
                : fb.Gte(r => r.Status, ResultStatus.Calculated);

            var peerFilter = fb.And(
                fb.Eq(r => r.ExamId, target.ExamId),
                statusFilter);

            long total = await _mongoDb.Results.CountDocumentsAsync(peerFilter);
            if (total == 0) return (1, 1, 100.0);

            long higherCount = await _mongoDb.Results.CountDocumentsAsync(
                fb.And(peerFilter, fb.Gt(r => r.TotalScore, target.TotalScore)));
            long belowOrEqual = await _mongoDb.Results.CountDocumentsAsync(
                fb.And(peerFilter, fb.Lte(r => r.TotalScore, target.TotalScore)));

            int rank = (int)higherCount + 1;
            double percentile = Math.Round((belowOrEqual / (double)total) * 100.0, 2, MidpointRounding.AwayFromZero);
            return (rank, (int)total, percentile);
        }

        public async Task<List<object>> GetExamLeaderboardAsync(string examId, int topN = 15, bool includeUnpublished = false)
        {
            var payload = await GetExamLeaderboardWithMyRankAsync(examId, null, topN, includeUnpublished);
            return payload.Leaderboard;
        }

        public async Task<(
            string ExamId,
            string ExamTitle,
            string ExamThumbnailUrl,
            int TotalParticipants,
            List<object> Leaderboard,
            object? MyRank)> GetExamLeaderboardWithMyRankAsync(
            string examId,
            string? callerUserId,
            int topN = 15,
            bool includeUnpublished = false)
        {
            var filter = includeUnpublished
                ? Builders<ExamResult>.Filter.Where(r => r.ExamId == examId &&
                    (r.Status == ResultStatus.Published || r.Status == ResultStatus.Finalized || r.Status == ResultStatus.Calculated))
                : Builders<ExamResult>.Filter.Where(r => r.ExamId == examId && r.Status == ResultStatus.Published);

            long totalParticipants = await _mongoDb.Results.CountDocumentsAsync(filter);

            var topResults = await _mongoDb.Results
                .Find(filter)
                .SortByDescending(r => r.TotalScore)
                .ThenBy(r => r.CalculatedAt)
                .Limit(Math.Clamp(topN, 1, 100))
                .ToListAsync();

            var userIds = topResults.Select(r => r.UserId).ToList();
            if (!string.IsNullOrWhiteSpace(callerUserId) && !userIds.Contains(callerUserId))
                userIds.Add(callerUserId);

            var userMap = _displayLookup != null
                ? await _displayLookup.GetUsersAsync(userIds)
                : new Dictionary<string, LeaderboardUserInfo>(StringComparer.Ordinal);
            var examMap = _displayLookup != null
                ? await _displayLookup.GetExamsAsync(new[] { examId })
                : new Dictionary<string, LeaderboardExamInfo>(StringComparer.Ordinal);

            examMap.TryGetValue(examId, out var examInfo);

            // Compute tie-consistent competition rank (1 + count of higher scores)
            var leaderboard = new List<object>(topResults.Count);
            double? prevScore = null;
            int prevRank = 0;
            for (int i = 0; i < topResults.Count; i++)
            {
                var r = topResults[i];
                int rank = (prevScore.HasValue && Math.Abs(r.TotalScore - prevScore.Value) < 1e-6)
                    ? prevRank
                    : (i + 1);
                prevScore = r.TotalScore;
                prevRank = rank;

                userMap.TryGetValue(r.UserId, out var uInfo);
                leaderboard.Add(new
                {
                    rank,
                    resultId = r.Id,
                    userId = r.UserId,
                    studentName = uInfo?.FullName ?? $"Student {r.UserId}",
                    profilePicture = uInfo?.ProfilePicture ?? string.Empty,
                    totalScore = r.TotalScore,
                    maxScore = r.MaxScore,
                    percentage = ResultDomainRules.ComputePercentage(r.TotalScore, r.MaxScore),
                    isPassed = r.IsPassed,
                    calculatedAt = r.CalculatedAt,
                    publishedAt = r.PublishedAt
                });
            }

            object? myRank = null;
            if (!string.IsNullOrWhiteSpace(callerUserId))
            {
                var myResult = await _mongoDb.Results
                    .Find(Builders<ExamResult>.Filter.And(filter, Builders<ExamResult>.Filter.Eq(r => r.UserId, callerUserId)))
                    .FirstOrDefaultAsync();

                if (myResult != null)
                {
                    var rankStats = await GetStudentRankAsync(myResult.Id);
                    userMap.TryGetValue(callerUserId, out var myUser);
                    myRank = new
                    {
                        rank = rankStats?.Rank ?? 1,
                        totalStudents = rankStats?.TotalStudents ?? (int)totalParticipants,
                        percentile = rankStats?.Percentile ?? 100.0,
                        resultId = myResult.Id,
                        userId = myResult.UserId,
                        studentName = myUser?.FullName ?? $"Student {myResult.UserId}",
                        profilePicture = myUser?.ProfilePicture ?? string.Empty,
                        totalScore = myResult.TotalScore,
                        maxScore = myResult.MaxScore,
                        percentage = ResultDomainRules.ComputePercentage(myResult.TotalScore, myResult.MaxScore),
                        isPassed = myResult.IsPassed,
                        publishedAt = myResult.PublishedAt
                    };
                }
            }

            return (
                examId,
                examInfo?.Title ?? examId,
                examInfo?.ThumbnailUrl ?? string.Empty,
                (int)totalParticipants,
                leaderboard,
                myRank);
        }

        public async Task<object> GetMyRanksOverviewAsync(string userId)
        {
            var myResults = await _mongoDb.Results
                .Find(r => r.UserId == userId)
                .SortByDescending(r => r.PublishedAt)
                .ThenByDescending(r => r.CalculatedAt)
                .ToListAsync();

            int awaitingReleaseCount = myResults.Count(r => r.Status != ResultStatus.Published || r.IsAwaitingAnswerKey);
            var myPublishedResults = myResults
                .Where(r => r.Status == ResultStatus.Published && !r.IsAwaitingAnswerKey)
                .ToList();

            var recentPublishedExamIds = await _mongoDb.Results
                .Aggregate()
                .Match(r => r.Status == ResultStatus.Published && !r.IsAwaitingAnswerKey)
                .Group(r => r.ExamId, g => new { ExamId = g.Key, LatestPub = g.Max(x => x.PublishedAt) })
                .SortByDescending(x => x.LatestPub)
                .Limit(50)
                .Project(x => x.ExamId)
                .ToListAsync();

            var targetExamIds = myPublishedResults
                .Select(r => r.ExamId)
                .Concat(recentPublishedExamIds)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var publishedAll = targetExamIds.Count > 0
                ? await _mongoDb.Results
                    .Find(r => targetExamIds.Contains(r.ExamId) && r.Status == ResultStatus.Published && !r.IsAwaitingAnswerKey)
                    .SortByDescending(r => r.PublishedAt)
                    .Project(r => new
                    {
                        r.Id,
                        r.ExamId,
                        r.UserId,
                        r.TotalScore,
                        r.MaxScore,
                        r.IsPassed,
                        r.PublishedAt,
                        r.CalculatedAt
                    })
                    .ToListAsync()
                : new();

            var groupedByExam = publishedAll
                .GroupBy(r => r.ExamId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

            var allExamIds = myPublishedResults.Select(r => r.ExamId)
                .Concat(groupedByExam.Keys)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var examMap = _displayLookup != null
                ? await _displayLookup.GetExamsAsync(allExamIds)
                : new Dictionary<string, LeaderboardExamInfo>(StringComparer.Ordinal);

            static (int Rank, int Total, double Percentile) ComputeRankFromPeers(double score, IReadOnlyCollection<double> peerScores)
            {
                int total = peerScores.Count;
                if (total == 0) return (1, 1, 100.0);
                int higher = peerScores.Count(s => s > score);
                int belowOrEqual = peerScores.Count(s => s <= score);
                return (
                    higher + 1,
                    total,
                    Math.Round((belowOrEqual / (double)total) * 100.0, 2, MidpointRounding.AwayFromZero)
                );
            }

            var myRanks = new List<object>(myPublishedResults.Count);
            foreach (var r in myPublishedResults)
            {
                var peers = groupedByExam.TryGetValue(r.ExamId, out var list)
                    ? list.Select(x => x.TotalScore).ToList()
                    : new List<double> { r.TotalScore };
                var (rank, totalStudents, percentile) = ComputeRankFromPeers(r.TotalScore, peers);
                examMap.TryGetValue(r.ExamId, out var info);

                myRanks.Add(new
                {
                    resultId = r.Id,
                    examId = r.ExamId,
                    examTitle = info?.Title ?? r.ExamId,
                    examThumbnailUrl = info?.ThumbnailUrl ?? string.Empty,
                    courseId = info?.CourseId ?? string.Empty,
                    totalScore = r.TotalScore,
                    maxScore = r.MaxScore,
                    percentage = ResultDomainRules.ComputePercentage(r.TotalScore, r.MaxScore),
                    isPassed = r.IsPassed,
                    rank,
                    totalStudents,
                    percentile,
                    publishedAt = r.PublishedAt ?? r.CalculatedAt
                });
            }

            var releasedExams = groupedByExam
                .Select(kvp =>
                {
                    var examId = kvp.Key;
                    var entries = kvp.Value;
                    var peerScores = entries.Select(e => e.TotalScore).ToList();
                    var mine = entries.FirstOrDefault(e => e.UserId == userId);
                    var myStats = mine != null ? ComputeRankFromPeers(mine.TotalScore, peerScores) : ((int Rank, int Total, double Percentile)?)null;
                    var top = entries.OrderByDescending(e => e.TotalScore).First();
                    examMap.TryGetValue(examId, out var info);

                    return new
                    {
                        examId,
                        examTitle = info?.Title ?? examId,
                        examThumbnailUrl = info?.ThumbnailUrl ?? string.Empty,
                        participantCount = entries.Count,
                        topScore = top.TotalScore,
                        maxScore = top.MaxScore,
                        latestPublishedAt = entries.Max(e => e.PublishedAt ?? e.CalculatedAt),
                        myResultId = mine?.Id,
                        myRank = myStats?.Rank,
                        myTotalStudents = entries.Count,
                        myPercentile = myStats?.Percentile,
                        myScore = mine?.TotalScore,
                        myPercentage = mine != null ? ResultDomainRules.ComputePercentage(mine.TotalScore, mine.MaxScore) : (double?)null,
                        myIsPassed = mine?.IsPassed
                    };
                })
                .OrderByDescending(x => x.myRank.HasValue)
                .ThenByDescending(x => x.latestPublishedAt)
                .Take(50)
                .ToList();

            return new
            {
                myRanks,
                releasedExams,
                awaitingReleaseCount
            };
        }

        // ==========================================
        // 4. EXPORTS & PDF GENERATION
        // ==========================================
        public async Task<List<ExamResult>> QueryFilteredResultsAsync(ExportFilterRequest req)
        {
            var fb = Builders<ExamResult>.Filter;
            var filters = new List<FilterDefinition<ExamResult>>();

            if (!string.IsNullOrWhiteSpace(req.ExamId))
                filters.Add(fb.Eq(r => r.ExamId, req.ExamId));
            if (req.StartDate.HasValue)
                filters.Add(fb.Gte(r => r.CalculatedAt, req.StartDate.Value));
            if (req.EndDate.HasValue)
                filters.Add(fb.Lte(r => r.CalculatedAt, req.EndDate.Value));

            var filter = filters.Count > 0 ? fb.And(filters) : fb.Empty;
            return await _mongoDb.Results.Find(filter).SortByDescending(r => r.TotalScore).ToListAsync();
        }

        public async Task<byte[]> ExportResultsCsvAsync(ExportFilterRequest req) =>
            FormatResultsCsv(await QueryFilteredResultsAsync(req));

        public static byte[] FormatResultsCsv(IEnumerable<ExamResult> results)
        {
            var sb = new StringBuilder();
            sb.AppendLine("ResultId,AttemptId,ExamId,UserId,TotalScore,MaxScore,Percentage,IsPassed,Status,CalculatedAt");
            foreach (var r in results)
            {
                double pct = ResultDomainRules.ComputePercentage(r.TotalScore, r.MaxScore);
                sb.AppendLine(string.Join(",",
                    CsvSecuritySanitizer.EscapeCell(r.Id),
                    CsvSecuritySanitizer.EscapeCell(r.AttemptId),
                    CsvSecuritySanitizer.EscapeCell(r.ExamId),
                    CsvSecuritySanitizer.EscapeCell(r.UserId),
                    CsvSecuritySanitizer.EscapeCell(r.TotalScore.ToString(CultureInfo.InvariantCulture)),
                    CsvSecuritySanitizer.EscapeCell(r.MaxScore.ToString(CultureInfo.InvariantCulture)),
                    CsvSecuritySanitizer.EscapeCell(pct.ToString(CultureInfo.InvariantCulture)),
                    CsvSecuritySanitizer.EscapeCell(r.IsPassed ? "true" : "false"),
                    CsvSecuritySanitizer.EscapeCell(r.Status.ToString()),
                    CsvSecuritySanitizer.EscapeCell(r.CalculatedAt?.ToString("O") ?? string.Empty)));
            }
            return Encoding.UTF8.GetBytes(sb.ToString());
        }

        public async Task<byte[]> ExportResultsPdfAsync(ExportFilterRequest req) =>
            FormatResultsPdf(await QueryFilteredResultsAsync(req), req.ExamId);

        public static byte[] FormatResultsPdf(IReadOnlyCollection<ExamResult> results, string? examIdFilter = null)
        {
            var lines = new List<string>
            {
                $"Generated At (UTC): {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}",
                $"Total Records: {results.Count}",
                $"Filter ExamId: {examIdFilter ?? "ALL"}",
                "----------------------------------------------------------------"
            };

            foreach (var r in results.Take(35))
            {
                lines.Add($"{r.UserId} | {r.ExamId} | Score: {r.TotalScore}/{r.MaxScore} ({Math.Round(r.Percentage, 1)}%) | {(r.IsPassed ? "PASS" : "FAIL")} | {r.Status}");
            }

            return PdfDocumentHelper.BuildDocument("Exam Results Export Report", lines);
        }

        public byte[] GenerateResultReportPdf(ExamResult result)
        {
            var lines = new List<string>
            {
                $"Result ID: {result.Id}",
                $"Attempt ID: {result.AttemptId}",
                $"Exam ID: {result.ExamId}",
                $"Candidate ID: {result.UserId}",
                $"Status: {result.Status}",
                $"Score: {result.TotalScore} / {result.MaxScore} ({Math.Round(result.Percentage, 2)}%)",
                $"Passing Score: {result.PassingScore}",
                $"Outcome: {(result.IsPassed ? "PASSED" : "FAILED")}",
                $"Calculated At: {result.CalculatedAt?.ToString("u") ?? "N/A"}",
                "----------------------------------------------------------------",
                "Question Breakdown:"
            };

            foreach (var b in result.Breakdown.Take(28))
            {
                lines.Add($"Q: {b.QuestionId} | Score: {b.Score}/{b.MaxScore} | {(b.NeedsManualGrading ? "PENDING MANUAL" : (b.IsCorrect ? "CORRECT" : "INCORRECT"))}");
            }

            return PdfDocumentHelper.BuildDocument("Official Exam Score Report", lines);
        }

        public byte[] GenerateCertificatePdf(Certificate cert, ExamResult? result)
        {
            var lines = new List<string>
            {
                "This is to certify that candidate:",
                $"  User ID: {cert.UserId}",
                $"has successfully passed the examination:",
                $"  Exam ID: {cert.ExamId}",
                $"  Score Achieved: {(result != null ? $"{result.TotalScore}/{result.MaxScore} ({Math.Round(result.Percentage, 2)}%)" : "Verified Passing Grade")}",
                $"Issued On (UTC): {cert.IssuedAt:yyyy-MM-dd HH:mm:ss}",
                $"Certificate ID: {cert.Id}",
                $"Verification Code: {cert.VerificationCode}"
            };

            return PdfDocumentHelper.BuildDocument("Certificate of Achievement", lines);
        }

        // ==========================================
        // 5. CERTIFICATES
        // ==========================================
        public async Task<Certificate> GenerateCertificateAsync(string resultId, bool allowCalculatedForStaff = false)
        {
            var existing = await _mongoDb.Certificates.Find(c => c.ResultId == resultId).FirstOrDefaultAsync();
            if (existing != null) return existing;

            var result = await GetResultByIdAsync(resultId);
            bool validStatus = result != null &&
                (result.Status is ResultStatus.Finalized or ResultStatus.Published ||
                 (allowCalculatedForStaff && result.Status == ResultStatus.Calculated));
            if (result == null || !result.IsPassed || !validStatus)
                throw new InvalidOperationException("Result not found, not eligible/published, or exam not passed.");

            var cert = new Certificate
            {
                ResultId = resultId,
                UserId = result.UserId,
                ExamId = result.ExamId
            };
            cert.CertificateUrl = $"/api/v1/certificates/{cert.Id}/download";

            try
            {
                await _mongoDb.Certificates.InsertOneAsync(cert);
                return cert;
            }
            catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
            {
                var winner = await _mongoDb.Certificates.Find(c => c.ResultId == resultId).FirstOrDefaultAsync();
                if (winner != null) return winner;
                throw;
            }
        }

        public async Task<List<Certificate>> GetAllCertificatesAsync() =>
            await _mongoDb.Certificates.Find(_ => true).SortByDescending(c => c.IssuedAt).ToListAsync();

        public async Task<Certificate?> GetCertificateByIdAsync(string certIdOrResultId) =>
            await _mongoDb.Certificates.Find(c => c.Id == certIdOrResultId || c.ResultId == certIdOrResultId).FirstOrDefaultAsync();

        public async Task<List<Certificate>> GetCertificatesByUserAsync(string userId) =>
            await _mongoDb.Certificates.Find(c => c.UserId == userId).SortByDescending(c => c.IssuedAt).ToListAsync();

        public async Task<Certificate?> VerifyCertificateAsync(string code) =>
            await _mongoDb.Certificates.Find(c => c.VerificationCode == code).FirstOrDefaultAsync();
    }
}
