using System.Security.Cryptography;
using System.Text.Json;
using ExamAttemptService.Domain;
using ExamAttemptService.Models;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Common;
using ExamPlatform.BuildingBlocks.Persistence;
using MongoDB.Driver;

namespace ExamAttemptService.Services
{
    public class AttemptManagementService
    {
        private readonly MongoDbService _mongoDb;
        private readonly IAttemptExamProvider? _examProvider;
        private readonly IAttemptSubmittedHandler? _submittedHandler;
        private readonly IAttemptReopenedHandler? _reopenedHandler;
        private readonly IDateTimeProvider _dateTimeProvider;
        private readonly IUnitOfWork? _unitOfWork;
        private readonly ILogger<AttemptManagementService>? _logger;
        private readonly IOutboxWakeupSignal? _wakeupSignal;
        private readonly IStudyActivityRecorderPort? _studyRecorder;

        public AttemptManagementService(
            MongoDbService mongoDb,
            IAttemptExamProvider? examProvider = null,
            IAttemptSubmittedHandler? submittedHandler = null,
            IDateTimeProvider? dateTimeProvider = null,
            IUnitOfWork? unitOfWork = null,
            ILogger<AttemptManagementService>? logger = null,
            IAttemptReopenedHandler? reopenedHandler = null,
            IOutboxWakeupSignal? wakeupSignal = null,
            IStudyActivityRecorderPort? studyRecorder = null)
        {
            _mongoDb = mongoDb;
            _examProvider = examProvider;
            _submittedHandler = submittedHandler;
            _reopenedHandler = reopenedHandler;
            _dateTimeProvider = dateTimeProvider ?? new SystemDateTimeProvider();
            _unitOfWork = unitOfWork;
            _logger = logger;
            _wakeupSignal = wakeupSignal;
            _studyRecorder = studyRecorder;
        }

        #region 1. Attempts (CRUD & Validation)

        public async Task<List<ExamAttempt>> GetAllAttemptsAsync()
        {
            return await _mongoDb.ExamAttempts.Find(_ => true).SortByDescending(a => a.StartedAt).ToListAsync();
        }

        public async Task<(bool Success, string Message, ExamAttempt? Attempt)> CreateAndValidateAttemptAsync(
            string examId, string studentId, string studentName, bool skipPurchaseCheck = false)
        {
            var utcNow = _dateTimeProvider.UtcNow;
            AttemptExamMetadata? exam = _examProvider != null
                ? await _examProvider.GetExamMetadataAsync(examId)
                : null;

            var canonicalExamId = exam != null && !string.IsNullOrWhiteSpace(exam.ExamId)
                ? exam.ExamId
                : examId;

            // Single query checks both active attempt resume and single-attempt enforcement via idx_attempts_exam_student
            var existingAttempts = await _mongoDb.ExamAttempts
                .Find(a => a.ExamId == canonicalExamId && a.StudentId == studentId)
                .ToListAsync();

            var existingActive = existingAttempts.FirstOrDefault(a =>
                a.Status == AttemptStatus.NotStarted ||
                a.Status == AttemptStatus.InProgress ||
                a.Status == AttemptStatus.Paused ||
                a.Status == AttemptStatus.Submitting);

            if (existingActive != null)
            {
                await HydrateAnswersFromResponsesAsync(existingActive);
                return (true, "Resuming existing active attempt.", existingActive);
            }

            // Single-attempt policy: a user can take a given exam only once (no re-exam allowed)
            if (existingAttempts.Count > 0)
            {
                return (false, "Re-exam is not allowed. You can take each exam only once.", null);
            }

            if (_examProvider != null)
            {
                if (exam == null)
                    return (false, "Exam not found.", null);

                var validStatuses = new[] { "Published", "Scheduled", "Active" };
                if (!validStatuses.Contains(exam.Status, StringComparer.OrdinalIgnoreCase))
                    return (false, $"Exam is currently {exam.Status} and cannot be started.", null);

                if (exam.BlockedStudents.Contains(studentId))
                    return (false, "You are blocked from taking this exam.", null);

                if (exam.AllowedStudents.Count > 0 && !exam.AllowedStudents.Contains(studentId))
                    return (false, "You are not registered for this exam.", null);

                if (!skipPurchaseCheck)
                {
                    var purchased = await _examProvider.HasExamPurchaseAccessAsync(exam.ExamId, studentId);
                    if (!purchased)
                        return (false, "This exam requires active enrollment in its parent Course or Exam Series before starting.", null);
                }

                if (exam.ScheduledStartTime.HasValue &&
                    utcNow < DateTime.SpecifyKind(exam.ScheduledStartTime.Value, DateTimeKind.Utc))
                    return (false, $"Exam has not started yet. Scheduled for {exam.ScheduledStartTime.Value:u}.", null);
            }

            var frozenQuestionIds = BuildFrozenQuestionIds(exam);

            int baseDuration = Math.Max(1, exam?.DurationMinutes ?? 60);
            int graceMinutes = Math.Max(0, exam?.GracePeriodMinutes ?? 0);
            DateTime expiresAt = AttemptDomainRules.ComputeEffectiveDeadlineUtc(
                utcNow, baseDuration, 0, 0, exam?.ScheduledEndTime, graceMinutes);

            var defaultLanguage = _examProvider != null
                ? ExamPlatform.BuildingBlocks.Common.LanguageNormalizer.Normalize(
                    await _examProvider.GetStudentPreferredLanguageAsync(studentId))
                : "en";

            var attempt = new ExamAttempt
            {
                ExamId = canonicalExamId,
                StudentId = studentId,
                StudentName = studentName,
                StartedAt = utcNow,
                ExpiresAt = expiresAt,
                ScheduledEndTime = exam?.ScheduledEndTime,
                BaseDurationMinutes = baseDuration,
                GracePeriodMinutes = graceMinutes,
                AutoSubmitOnExpiry = exam?.EnableAutoSubmit ?? true,
                AllowedQuestionIds = frozenQuestionIds,
                DefaultLanguage = defaultLanguage,
                QuestionLanguagePreferences = new Dictionary<string, string>(),
                Status = AttemptStatus.InProgress
            };

            try
            {
                await _mongoDb.ExamAttempts.InsertOneAsync(attempt);
            }
            catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
            {
                var concurrent = await _mongoDb.ExamAttempts
                    .Find(a => a.ExamId == canonicalExamId && a.StudentId == studentId &&
                               (a.Status == AttemptStatus.NotStarted ||
                                a.Status == AttemptStatus.InProgress ||
                                a.Status == AttemptStatus.Paused ||
                                a.Status == AttemptStatus.Submitting))
                    .FirstOrDefaultAsync();
                if (concurrent != null)
                {
                    await HydrateAnswersFromResponsesAsync(concurrent);
                    return (true, "Resuming existing active attempt.", concurrent);
                }
                throw;
            }

            await LogActivityEventAsync(attempt.Id, EventType.Started, "Exam attempt initialized", null, attempt.ExamId, attempt.StudentId);
            return (true, "Attempt created.", attempt);
        }

        public async Task<ExamAttempt> StartExamAsync(string examId, string studentId, string studentName)
        {
            var (success, message, attempt) = await CreateAndValidateAttemptAsync(examId, studentId, studentName);
            if (!success || attempt == null)
                throw new InvalidOperationException(message);
            return attempt;
        }

        private static List<string> BuildFrozenQuestionIds(AttemptExamMetadata? exam)
        {
            if (exam == null) return new List<string>();

            var frozen = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            bool randomize = exam.RandomizeQuestions;

            if (exam.Sections != null && exam.Sections.Count > 0)
            {
                foreach (var section in exam.Sections.OrderBy(s => s.OrderIndex))
                {
                    var secIds = (section.QuestionIds ?? new List<string>())
                        .Where(id => !string.IsNullOrWhiteSpace(id) && seen.Add(id))
                        .ToList();

                    if (randomize && secIds.Count > 1)
                    {
                        var arr = secIds.ToArray();
                        RandomNumberGenerator.Shuffle(arr.AsSpan());
                        secIds = arr.ToList();
                    }

                    frozen.AddRange(secIds);
                }
            }

            var unsectioned = (exam.QuestionIds ?? new List<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id) && seen.Add(id))
                .ToList();

            if (randomize && unsectioned.Count > 1)
            {
                var arr = unsectioned.ToArray();
                RandomNumberGenerator.Shuffle(arr.AsSpan());
                unsectioned = arr.ToList();
            }

            frozen.AddRange(unsectioned);
            return frozen;
        }

        public async Task<bool> MarkAttemptStartedAsync(string attemptId)
        {
            var attempt = await GetAttemptMetadataOnlyAsync(attemptId);
            if (attempt == null) return false;
            if (attempt.Status == AttemptStatus.NotStarted)
            {
                var utcNow = _dateTimeProvider.UtcNow;
                var expiresAt = AttemptDomainRules.ComputeEffectiveDeadlineUtc(
                    utcNow,
                    attempt.BaseDurationMinutes > 0 ? attempt.BaseDurationMinutes : 60,
                    attempt.ExtraTimeGrantedMinutes,
                    attempt.TotalPausedSeconds,
                    attempt.ScheduledEndTime,
                    attempt.GracePeriodMinutes);

                var filter = Builders<ExamAttempt>.Filter.And(
                    Builders<ExamAttempt>.Filter.Eq(a => a.Id, attemptId),
                    Builders<ExamAttempt>.Filter.Eq(a => a.Status, AttemptStatus.NotStarted));
                var update = Builders<ExamAttempt>.Update
                    .Set(a => a.Status, AttemptStatus.InProgress)
                    .Set(a => a.StartedAt, utcNow)
                    .Set(a => a.ExpiresAt, expiresAt);
                var result = await _mongoDb.ExamAttempts.UpdateOneAsync(filter, update);
                if (result.MatchedCount > 0)
                    await LogActivityEventAsync(attemptId, EventType.Started, "Exam timer started", null, attempt.ExamId, attempt.StudentId);
                return result.MatchedCount > 0;
            }
            return attempt.Status is AttemptStatus.InProgress or AttemptStatus.Paused;
        }

        public async Task<ExamAttempt?> GetAttemptMetadataOnlyAsync(string attemptId)
        {
            return await _mongoDb.ExamAttempts.Find(a => a.Id == attemptId).FirstOrDefaultAsync();
        }

        public async Task<ExamAttempt?> GetAttemptByIdAsync(string attemptId)
        {
            var attempt = await GetAttemptMetadataOnlyAsync(attemptId);
            if (attempt != null)
                await HydrateAnswersFromResponsesAsync(attempt);
            return attempt;
        }

        public async Task<bool> DeleteAttemptAsync(string attemptId)
        {
            await _mongoDb.AttemptResponses.DeleteManyAsync(r => r.AttemptId == attemptId);
            await _mongoDb.AttemptActivityLogs.DeleteManyAsync(l => l.AttemptId == attemptId);
            var result = await _mongoDb.ExamAttempts.DeleteOneAsync(a => a.Id == attemptId);
            return result.DeletedCount > 0;
        }

        #endregion

        #region 2. Start/End Lifecycle

        public async Task<bool> PauseAttemptAsync(string attemptId)
        {
            var utcNow = _dateTimeProvider.UtcNow;
            var filter = Builders<ExamAttempt>.Filter.And(
                Builders<ExamAttempt>.Filter.Eq(a => a.Id, attemptId),
                Builders<ExamAttempt>.Filter.Eq(a => a.Status, AttemptStatus.InProgress));
            var update = Builders<ExamAttempt>.Update
                .Set(a => a.Status, AttemptStatus.Paused)
                .Set(a => a.LastPausedAt, utcNow);

            var updated = await _mongoDb.ExamAttempts.FindOneAndUpdateAsync(
                filter, update, new FindOneAndUpdateOptions<ExamAttempt> { ReturnDocument = ReturnDocument.After });
            if (updated == null) return false;

            await LogActivityEventAsync(attemptId, EventType.Paused, "Exam paused", null, updated.ExamId, updated.StudentId);
            return true;
        }

        public async Task<bool> ResumeAttemptAsync(string attemptId)
        {
            var attempt = await GetAttemptMetadataOnlyAsync(attemptId);
            if (attempt == null) return false;
            if (attempt.Status == AttemptStatus.InProgress) return true;
            if (attempt.Status != AttemptStatus.Paused) return false;

            var utcNow = _dateTimeProvider.UtcNow;
            var pauseDurationSeconds = attempt.LastPausedAt.HasValue
                ? Math.Max(0, (int)(utcNow - attempt.LastPausedAt.Value).TotalSeconds)
                : 0;
            var nextTotalPaused = attempt.TotalPausedSeconds + pauseDurationSeconds;
            var nextDeadline = AttemptDomainRules.ComputeEffectiveDeadlineUtc(
                attempt.StartedAt,
                attempt.BaseDurationMinutes > 0 ? attempt.BaseDurationMinutes : 60,
                attempt.ExtraTimeGrantedMinutes,
                nextTotalPaused,
                attempt.ScheduledEndTime,
                attempt.GracePeriodMinutes);

            var filter = Builders<ExamAttempt>.Filter.And(
                Builders<ExamAttempt>.Filter.Eq(a => a.Id, attemptId),
                Builders<ExamAttempt>.Filter.Eq(a => a.Status, AttemptStatus.Paused));
            var update = Builders<ExamAttempt>.Update
                .Set(a => a.Status, AttemptStatus.InProgress)
                .Set(a => a.LastPausedAt, null)
                .Inc(a => a.TotalPausedSeconds, pauseDurationSeconds)
                .Set(a => a.ExpiresAt, nextDeadline);

            var result = await _mongoDb.ExamAttempts.UpdateOneAsync(filter, update);
            if (result.ModifiedCount > 0)
            {
                await LogActivityEventAsync(attemptId, EventType.Resumed, $"Exam resumed after {pauseDurationSeconds}s pause", null, attempt.ExamId, attempt.StudentId);
                return true;
            }

            var current = await GetAttemptMetadataOnlyAsync(attemptId);
            return current?.Status == AttemptStatus.InProgress;
        }

        public async Task<bool> SubmitExamAsync(string attemptId, bool autoSubmit = false)
        {
            var (succeeded, _) = await SubmitExamDetailedAsync(attemptId, autoSubmit);
            return succeeded;
        }

        public async Task<(bool Succeeded, bool AlreadySubmitted)> SubmitExamDetailedAsync(string attemptId, bool autoSubmit = false)
        {
            var startTs = System.Diagnostics.Stopwatch.GetTimestamp();
            var result = await SubmitExamDetailedCoreAsync(attemptId, autoSubmit);
            var elapsedMs = System.Diagnostics.Stopwatch.GetElapsedTime(startTs).TotalMilliseconds;
            var status = result.AlreadySubmitted
                ? "already_submitted"
                : result.Succeeded
                    ? (autoSubmit ? "auto_submitted" : "succeeded")
                    : "failed";
            ExamPlatformTelemetry.RecordSubmit(status, elapsedMs);
            return result;
        }

        private async Task<(bool Succeeded, bool AlreadySubmitted)> SubmitExamDetailedCoreAsync(string attemptId, bool autoSubmit = false)
        {
            var existing = await GetAttemptMetadataOnlyAsync(attemptId);
            if (existing == null) return (false, false);

            if (existing.Status is AttemptStatus.Submitted or AttemptStatus.Evaluated)
                return (false, true);

            if (existing.Status is AttemptStatus.Terminated or AttemptStatus.Invalidated or AttemptStatus.Expired)
                return (false, false);

            var utcNow = _dateTimeProvider.UtcNow;
            var claimFilter = Builders<ExamAttempt>.Filter.And(
                Builders<ExamAttempt>.Filter.Eq(a => a.Id, attemptId),
                Builders<ExamAttempt>.Filter.In(a => a.Status, new[] { AttemptStatus.NotStarted, AttemptStatus.InProgress, AttemptStatus.Paused }));
            var claimUpdate = Builders<ExamAttempt>.Update.Set(a => a.Status, AttemptStatus.Submitting);

            var claimed = await _mongoDb.ExamAttempts.FindOneAndUpdateAsync(
                claimFilter, claimUpdate, new FindOneAndUpdateOptions<ExamAttempt> { ReturnDocument = ReturnDocument.After });
            if (claimed == null)
            {
                var reread = await GetAttemptMetadataOnlyAsync(attemptId);
                return (false, reread?.Status is AttemptStatus.Submitted or AttemptStatus.Evaluated);
            }

            await HydrateAnswersFromResponsesAsync(claimed);
            var timeSpent = CalculateTimeSpentMinutes(claimed, utcNow);
            var evt = new AttemptSubmittedIntegrationEvent(claimed.Id, claimed.ExamId, claimed.StudentId, autoSubmit, utcNow);
            var outbox = new OutboxMessage
            {
                EventType = evt.EventType,
                PayloadJson = JsonSerializer.Serialize(evt),
                IdempotencyKey = $"attempt-submit:{claimed.Id}",
                Status = OutboxMessageStatus.Pending,
                OccurredOnUtc = utcNow,
                NextAttemptAtUtc = utcNow
            };

            var commitUpdate = Builders<ExamAttempt>.Update
                .Set(a => a.Status, AttemptStatus.Submitted)
                .Set(a => a.SubmittedAt, utcNow)
                .Set(a => a.ActualEndTime, utcNow)
                .Set(a => a.AutoSubmitted, autoSubmit)
                .Set(a => a.TimeSpentMinutes, timeSpent)
                .Set(a => a.Answers, claimed.Answers);

            await ExecuteAttemptAndOutboxAsync(attemptId, commitUpdate, outbox);

            var eventType = autoSubmit ? EventType.ForceSubmitted : EventType.Submitted;
            await LogActivityEventAsync(attemptId, eventType, autoSubmit ? "Exam force/auto submitted" : "Exam submitted", null, claimed.ExamId, claimed.StudentId);

            if (_studyRecorder != null && !string.IsNullOrWhiteSpace(claimed.StudentId))
            {
                await _studyRecorder.RecordPlatformActivityAsync(new RecordPlatformActivityCommand(
                    UserId: claimed.StudentId,
                    EventType: "ExamAttempted",
                    SourceModule: "ExamAttemptService",
                    SourceEntityId: claimed.ExamId,
                    DurationSeconds: (int)Math.Clamp(timeSpent * 60, 60, 10800),
                    QuestionsCount: Math.Max(1, claimed.Answers?.Count ?? 0),
                    CorrectCount: 0,
                    DedupeKey: $"exam_attempt:{claimed.Id}"));
            }

            if (_submittedHandler != null)
            {
                try
                {
                    await _submittedHandler.OnAttemptSubmittedAsync(attemptId);
                    var processedAt = _dateTimeProvider.UtcNow;
                    try
                    {
                        await _mongoDb.Database
                            .GetCollection<ProcessedMessage>(MongoOutboxProcessor.DefaultProcessedCollection)
                            .InsertOneAsync(new ProcessedMessage
                            {
                                MessageId = outbox.Id,
                                ConsumerName = "AttemptSubmittedWorker",
                                SourceCollection = "outbox_messages",
                                EventType = outbox.EventType,
                                CorrelationId = outbox.CorrelationId,
                                ProcessedAtUtc = processedAt
                            });
                    }
                    catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
                    {
                    }

                    await _mongoDb.AttemptOutbox.UpdateOneAsync(
                        o => o.Id == outbox.Id,
                        Builders<OutboxMessage>.Update
                            .Set(o => o.Status, OutboxMessageStatus.Processed)
                            .Set(o => o.ProcessedAtUtc, processedAt));
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "Inline post-submission evaluation failed for attempt {AttemptId}; outbox message {OutboxId} stays Pending for background retry.", attemptId, outbox.Id);
                    _wakeupSignal?.Signal("outbox");
                }
            }
            else
            {
                _wakeupSignal?.Signal("outbox");
            }

            return (true, false);
        }

        private async Task ExecuteAttemptAndOutboxAsync(
            string attemptId,
            UpdateDefinition<ExamAttempt> attemptUpdate,
            OutboxMessage outbox)
        {
            if (_unitOfWork != null)
            {
                try
                {
                    await _unitOfWork.ExecuteInTransactionAsync(async ct =>
                    {
                        var session = MongoUnitOfWork.CurrentSession;
                        if (session != null)
                        {
                            await _mongoDb.ExamAttempts.UpdateOneAsync(session, a => a.Id == attemptId, attemptUpdate, cancellationToken: ct);
                            await _mongoDb.AttemptOutbox.InsertOneAsync(session, outbox, cancellationToken: ct);
                        }
                        else
                        {
                            await _mongoDb.ExamAttempts.UpdateOneAsync(a => a.Id == attemptId, attemptUpdate, cancellationToken: ct);
                            await _mongoDb.AttemptOutbox.InsertOneAsync(outbox, cancellationToken: ct);
                        }
                    });
                    return;
                }
                catch (NotSupportedException ex)
                {
                    _logger?.LogDebug(ex, "Standalone MongoDB instance detected; falling back to non-transactional submit + outbox write.");
                }
                catch (MongoCommandException ex) when (ex.Code is 20 or 263)
                {
                    _logger?.LogDebug(ex, "MongoDB topology does not support multi-document transactions; falling back to direct writes.");
                }
            }

            await _mongoDb.ExamAttempts.UpdateOneAsync(a => a.Id == attemptId, attemptUpdate);
            await _mongoDb.AttemptOutbox.InsertOneAsync(outbox);
        }

        public async Task<bool> TerminateAttemptAsync(string attemptId, string reason)
        {
            var utcNow = _dateTimeProvider.UtcNow;
            var filter = Builders<ExamAttempt>.Filter.And(
                Builders<ExamAttempt>.Filter.Eq(a => a.Id, attemptId),
                Builders<ExamAttempt>.Filter.In(a => a.Status, new[] { AttemptStatus.NotStarted, AttemptStatus.InProgress, AttemptStatus.Paused }));
            var update = Builders<ExamAttempt>.Update
                .Set(a => a.Status, AttemptStatus.Terminated)
                .Set(a => a.TerminationReason, reason)
                .Set(a => a.ActualEndTime, utcNow);

            var updated = await _mongoDb.ExamAttempts.FindOneAndUpdateAsync(
                filter, update, new FindOneAndUpdateOptions<ExamAttempt> { ReturnDocument = ReturnDocument.After });
            if (updated == null) return false;

            await LogActivityEventAsync(attemptId, EventType.Terminated, $"Exam terminated: {reason}", null, updated.ExamId, updated.StudentId);
            return true;
        }

        #endregion

        #region 3. Questions & Atomic CAS Responses

        public async Task<(bool Found, List<AttemptQuestionDto> Questions)> GetAttemptQuestionsAsync(string attemptId)
        {
            var attempt = await GetAttemptMetadataOnlyAsync(attemptId);
            if (attempt == null) return (false, new List<AttemptQuestionDto>());
            if (_examProvider == null) return (true, new List<AttemptQuestionDto>());

            var questionOrder = attempt.AllowedQuestionIds != null && attempt.AllowedQuestionIds.Count > 0
                ? attempt.AllowedQuestionIds
                : (await _examProvider.GetExamMetadataAsync(attempt.ExamId))?.QuestionIds ?? new List<string>();

            if (questionOrder.Count == 0)
                return (true, new List<AttemptQuestionDto>());

            var questions = await _examProvider.GetSanitizedQuestionsForExamAsync(attempt.ExamId, questionOrder);
            var defaultLang = ExamPlatform.BuildingBlocks.Common.LanguageNormalizer.Normalize(attempt.DefaultLanguage);
            var langPrefs = attempt.QuestionLanguagePreferences ?? new Dictionary<string, string>();
            foreach (var q in questions)
            {
                var desiredLang = langPrefs.TryGetValue(q.Id, out var qLang)
                    ? ExamPlatform.BuildingBlocks.Common.LanguageNormalizer.Normalize(qLang, defaultLang)
                    : defaultLang;
                ApplyQuestionLanguageState(q, desiredLang);
            }

            var byId = questions.ToDictionary(q => q.Id, StringComparer.Ordinal);
            var ordered = questionOrder.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
            return (true, ordered);
        }

        private static void ApplyQuestionLanguageState(AttemptQuestionDto q, string desiredLang)
        {
            var avail = q.AvailableLanguages ?? new List<string> { "en" };
            var hasHindi = avail.Contains("hi", StringComparer.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(q.QuestionTextHi);
            var hasEnglish = avail.Contains("en", StringComparer.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(q.QuestionText);

            if (desiredLang == "hi")
            {
                q.ActiveLanguage = hasHindi ? "hi" : "en";
                q.TranslationUnavailable = !hasHindi;
            }
            else
            {
                q.ActiveLanguage = hasEnglish ? "en" : (hasHindi ? "hi" : "en");
                q.TranslationUnavailable = !hasEnglish && hasHindi;
            }
        }

        public async Task<(bool Success, string NormalizedLanguage)> SetQuestionLanguagePreferenceAsync(
            string attemptId,
            string questionId,
            string language)
        {
            var attempt = await GetAttemptMetadataOnlyAsync(attemptId);
            if (attempt == null)
                return (false, "en");
            if (AttemptDomainRules.IsTerminalStatus(attempt.Status))
                return (false, ExamPlatform.BuildingBlocks.Common.LanguageNormalizer.Normalize(attempt.DefaultLanguage));

            var normalized = ExamPlatform.BuildingBlocks.Common.LanguageNormalizer.Normalize(language, attempt.DefaultLanguage);
            UpdateResult result;
            if (!questionId.Contains('.') && !questionId.Contains('$'))
            {
                var atomicUpdate = Builders<ExamAttempt>.Update.Set($"QuestionLanguagePreferences.{questionId}", normalized);
                result = await _mongoDb.ExamAttempts.UpdateOneAsync(a => a.Id == attemptId, atomicUpdate);
            }
            else
            {
                attempt.QuestionLanguagePreferences ??= new Dictionary<string, string>();
                attempt.QuestionLanguagePreferences[questionId] = normalized;
                result = await _mongoDb.ExamAttempts.UpdateOneAsync(
                    a => a.Id == attemptId,
                    Builders<ExamAttempt>.Update.Set(a => a.QuestionLanguagePreferences, attempt.QuestionLanguagePreferences));
            }
            return (result.MatchedCount > 0, normalized);
        }

        public async Task<(bool Success, string NormalizedLanguage)> SetDefaultLanguageAsync(string attemptId, string language)
        {
            var attempt = await GetAttemptMetadataOnlyAsync(attemptId);
            if (attempt == null || AttemptDomainRules.IsTerminalStatus(attempt.Status))
                return (false, "en");
            var normalized = ExamPlatform.BuildingBlocks.Common.LanguageNormalizer.Normalize(language);
            var res = await _mongoDb.ExamAttempts.UpdateOneAsync(
                a => a.Id == attemptId,
                Builders<ExamAttempt>.Update.Set(a => a.DefaultLanguage, normalized));
            return (res.MatchedCount > 0, normalized);
        }

        public async Task<AttemptQuestionDto?> GetAttemptQuestionAsync(string attemptId, string questionId)
        {
            var (found, questions) = await GetAttemptQuestionsAsync(attemptId);
            if (!found) return null;
            await RecordNavigationAsync(attemptId, questionId);
            return questions.FirstOrDefault(q => q.Id == questionId);
        }

        public async Task<string?> NavigateQuestionAsync(string attemptId, string currentQuestionId, int stepOffset)
        {
            await RecordNavigationAsync(attemptId, currentQuestionId);
            var attempt = await GetAttemptMetadataOnlyAsync(attemptId);
            if (attempt == null) return null;

            var questionIds = attempt.AllowedQuestionIds != null && attempt.AllowedQuestionIds.Count > 0
                ? attempt.AllowedQuestionIds
                : _examProvider != null
                    ? (await _examProvider.GetExamMetadataAsync(attempt.ExamId))?.QuestionIds ?? new List<string>()
                    : new List<string>();

            if (questionIds.Count == 0) return null;

            int idx = questionIds.IndexOf(currentQuestionId);
            if (idx < 0) return questionIds.FirstOrDefault();

            int targetIdx = idx + stepOffset;
            if (targetIdx < 0 || targetIdx >= questionIds.Count) return null;

            var nextId = questionIds[targetIdx];
            await RecordNavigationAsync(attemptId, nextId);
            return nextId;
        }

        public async Task<SaveResponseResult> SaveResponseAsync(
            string attemptId,
            string callerStudentId,
            string questionId,
            SaveResponseRequest request)
        {
            var startTs = System.Diagnostics.Stopwatch.GetTimestamp();
            var result = await SaveResponseCoreAsync(attemptId, callerStudentId, questionId, request);
            var elapsedMs = System.Diagnostics.Stopwatch.GetElapsedTime(startTs).TotalMilliseconds;
            var metricStatus = result.IdempotentReplay
                ? "idempotent_replay"
                : result.Conflict
                    ? "stale_conflict"
                    : result.Success
                        ? "ack"
                        : "rejected";
            ExamPlatformTelemetry.RecordAutosave(metricStatus, elapsedMs);
            return result;
        }

        private async Task<SaveResponseResult> SaveResponseCoreAsync(
            string attemptId,
            string callerStudentId,
            string questionId,
            SaveResponseRequest request)
        {
            var utcNow = _dateTimeProvider.UtcNow;
            var attempt = await GetAttemptMetadataOnlyAsync(attemptId);
            if (attempt == null)
            {
                return new SaveResponseResult { Success = false, Status = "NOT_FOUND", Message = "Attempt not found.", QuestionId = questionId };
            }

            if (!string.Equals(attempt.StudentId, callerStudentId, StringComparison.Ordinal))
            {
                return new SaveResponseResult { Success = false, Status = "FORBIDDEN", Message = "Attempt does not belong to caller.", QuestionId = questionId };
            }

            if (attempt.Status != AttemptStatus.InProgress)
            {
                return new SaveResponseResult { Success = false, Status = "ATTEMPT_INACTIVE", Message = "Cannot modify answers when attempt is not in progress.", QuestionId = questionId };
            }

            var remainingSeconds = await CalculateTimeRemainingSecondsAsync(attempt);
            if (remainingSeconds <= 0)
            {
                return new SaveResponseResult { Success = false, Status = "DEADLINE_EXPIRED", Message = "Exam time has expired.", QuestionId = questionId, TimeRemainingSeconds = 0 };
            }

            // Ensure legacy attempts missing AllowedQuestionIds still verify membership against exam metadata
            if ((attempt.AllowedQuestionIds == null || attempt.AllowedQuestionIds.Count == 0) && _examProvider != null)
            {
                var examMeta = await _examProvider.GetExamMetadataAsync(attempt.ExamId);
                if (examMeta != null && examMeta.QuestionIds.Count > 0 &&
                    !examMeta.QuestionIds.Contains(questionId, StringComparer.Ordinal))
                {
                    return new SaveResponseResult { Success = false, Status = "INVALID_QUESTION", Message = "Question does not belong to this exam.", QuestionId = questionId, TimeRemainingSeconds = remainingSeconds };
                }
            }
            else if (!AttemptDomainRules.IsQuestionAllowed(attempt, questionId))
            {
                return new SaveResponseResult { Success = false, Status = "INVALID_QUESTION", Message = "Question does not belong to this exam attempt.", QuestionId = questionId, TimeRemainingSeconds = remainingSeconds };
            }

            var clientReqId = string.IsNullOrWhiteSpace(request.ClientRequestId) ? null : request.ClientRequestId.Trim();
            if (clientReqId != null)
            {
                var existingByClientKey = await _mongoDb.AttemptResponses
                    .Find(r => r.AttemptId == attemptId && r.ClientRequestId == clientReqId)
                    .FirstOrDefaultAsync();
                if (existingByClientKey != null)
                {
                    return new SaveResponseResult
                    {
                        Success = true,
                        IdempotentReplay = true,
                        Status = "IdempotentReplay",
                        Message = "Response already saved for this request key.",
                        QuestionId = existingByClientKey.QuestionId,
                        Revision = existingByClientKey.Revision,
                        SavedAtUtc = existingByClientKey.UpdatedAt,
                        TimeRemainingSeconds = remainingSeconds
                    };
                }
            }

            var selectedOptions = (request.SelectedOptions ?? new List<string>())
                .Where(o => !string.IsNullOrWhiteSpace(o))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            long savedRevision = 0;
            for (int retry = 0; retry < 3; retry++)
            {
                var existing = await _mongoDb.AttemptResponses
                    .Find(r => r.AttemptId == attemptId && r.QuestionId == questionId)
                    .FirstOrDefaultAsync();

                if (existing == null)
                {
                    long initialRev = request.Revision.HasValue && request.Revision.Value > 0
                        ? request.Revision.Value
                        : 1;
                    var doc = new AttemptResponse
                    {
                        AttemptId = attemptId,
                        StudentId = attempt.StudentId,
                        ExamId = attempt.ExamId,
                        QuestionId = questionId,
                        SelectedOption = request.SelectedOption,
                        SelectedOptions = selectedOptions,
                        TextAnswer = request.TextAnswer,
                        CodeAnswer = request.CodeAnswer,
                        Revision = initialRev,
                        ClientRequestId = clientReqId,
                        CreatedAt = utcNow,
                        UpdatedAt = utcNow
                    };

                    try
                    {
                        await _mongoDb.AttemptResponses.InsertOneAsync(doc);
                        savedRevision = initialRev;
                        break;
                    }
                    catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
                    {
                        // Concurrent write inserted either same ClientRequestId or same (AttemptId, QuestionId)
                        if (clientReqId != null)
                        {
                            var replay = await _mongoDb.AttemptResponses
                                .Find(r => r.AttemptId == attemptId && r.ClientRequestId == clientReqId)
                                .FirstOrDefaultAsync();
                            if (replay != null)
                            {
                                return new SaveResponseResult
                                {
                                    Success = true,
                                    IdempotentReplay = true,
                                    Status = "IdempotentReplay",
                                    Message = "Response already saved for this request key.",
                                    QuestionId = replay.QuestionId,
                                    Revision = replay.Revision,
                                    SavedAtUtc = replay.UpdatedAt,
                                    TimeRemainingSeconds = remainingSeconds
                                };
                            }
                        }
                        continue;
                    }
                }

                if (request.Revision.HasValue && request.Revision.Value <= existing.Revision)
                {
                    return new SaveResponseResult
                    {
                        Success = false,
                        Conflict = true,
                        Status = "STALE_REVISION",
                        Message = $"Stale revision {request.Revision.Value}; current saved revision is {existing.Revision}.",
                        QuestionId = questionId,
                        Revision = existing.Revision,
                        SavedAtUtc = existing.UpdatedAt,
                        TimeRemainingSeconds = remainingSeconds
                    };
                }

                long targetRevision = request.Revision ?? (existing.Revision + 1);
                var casFilter = Builders<AttemptResponse>.Filter.And(
                    Builders<AttemptResponse>.Filter.Eq(r => r.AttemptId, attemptId),
                    Builders<AttemptResponse>.Filter.Eq(r => r.QuestionId, questionId),
                    Builders<AttemptResponse>.Filter.Lt(r => r.Revision, targetRevision));

                var casUpdate = Builders<AttemptResponse>.Update
                    .Set(r => r.SelectedOption, request.SelectedOption)
                    .Set(r => r.SelectedOptions, selectedOptions)
                    .Set(r => r.TextAnswer, request.TextAnswer)
                    .Set(r => r.CodeAnswer, request.CodeAnswer)
                    .Set(r => r.Revision, targetRevision)
                    .Set(r => r.ClientRequestId, clientReqId)
                    .Set(r => r.UpdatedAt, utcNow);

                try
                {
                    var updated = await _mongoDb.AttemptResponses.FindOneAndUpdateAsync(
                        casFilter, casUpdate, new FindOneAndUpdateOptions<AttemptResponse> { ReturnDocument = ReturnDocument.After });
                    if (updated != null)
                    {
                        savedRevision = updated.Revision;
                        break;
                    }
                }
                catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey && clientReqId != null)
                {
                    var replay = await _mongoDb.AttemptResponses
                        .Find(r => r.AttemptId == attemptId && r.ClientRequestId == clientReqId)
                        .FirstOrDefaultAsync();
                    if (replay != null)
                    {
                        return new SaveResponseResult
                        {
                            Success = true,
                            IdempotentReplay = true,
                            Status = "IdempotentReplay",
                            Message = "Response already saved for this request key.",
                            QuestionId = replay.QuestionId,
                            Revision = replay.Revision,
                            SavedAtUtc = replay.UpdatedAt,
                            TimeRemainingSeconds = remainingSeconds
                        };
                    }
                }

                if (request.Revision.HasValue || retry == 2)
                {
                    var currentDoc = await _mongoDb.AttemptResponses
                        .Find(r => r.AttemptId == attemptId && r.QuestionId == questionId)
                        .FirstOrDefaultAsync();
                    return new SaveResponseResult
                    {
                        Success = false,
                        Conflict = true,
                        Status = "STALE_REVISION",
                        Message = $"Concurrent write superseded revision {targetRevision}.",
                        QuestionId = questionId,
                        Revision = currentDoc?.Revision ?? targetRevision,
                        SavedAtUtc = currentDoc?.UpdatedAt ?? utcNow,
                        TimeRemainingSeconds = remainingSeconds
                    };
                }
            }

            var updates = new List<UpdateDefinition<ExamAttempt>>();
            if (!attempt.VisitedQuestions.Contains(questionId))
            {
                updates.Add(Builders<ExamAttempt>.Update
                    .AddToSet(a => a.VisitedQuestions, questionId)
                    .Set(a => a.LastSyncedAt, utcNow));
            }
            else if (!attempt.LastSyncedAt.HasValue || (utcNow - attempt.LastSyncedAt.Value).TotalSeconds >= 20)
            {
                updates.Add(Builders<ExamAttempt>.Update.Set(a => a.LastSyncedAt, utcNow));
            }

            if (request.TimeSpentSecondsDelta is > 0)
            {
                int clampedDelta = Math.Clamp(request.TimeSpentSecondsDelta.Value, 1, 3600);
                if (!questionId.Contains('.') && !questionId.Contains('$'))
                {
                    updates.Add(Builders<ExamAttempt>.Update.Inc($"QuestionTimeSpentSeconds.{questionId}", clampedDelta));
                }
                else
                {
                    var timeMap = attempt.QuestionTimeSpentSeconds != null
                        ? new Dictionary<string, int>(attempt.QuestionTimeSpentSeconds, StringComparer.Ordinal)
                        : new Dictionary<string, int>(StringComparer.Ordinal);
                    timeMap[questionId] = timeMap.GetValueOrDefault(questionId) + clampedDelta;
                    updates.Add(Builders<ExamAttempt>.Update.Set(a => a.QuestionTimeSpentSeconds, timeMap));
                }
            }

            if (updates.Count > 0)
            {
                await _mongoDb.ExamAttempts.UpdateOneAsync(
                    a => a.Id == attemptId,
                    Builders<ExamAttempt>.Update.Combine(updates));
            }

            return new SaveResponseResult
            {
                Success = true,
                Status = "Saved",
                Message = "Response saved durably.",
                QuestionId = questionId,
                Revision = savedRevision,
                SavedAtUtc = utcNow,
                TimeRemainingSeconds = remainingSeconds
            };
        }

        public async Task<bool> SaveAnswerAsync(string attemptId, Answer answer)
        {
            var attempt = await GetAttemptMetadataOnlyAsync(attemptId);
            if (attempt == null) return false;

            var result = await SaveResponseAsync(attemptId, attempt.StudentId, answer.QuestionId, new SaveResponseRequest
            {
                SelectedOption = answer.SelectedOption,
                SelectedOptions = answer.SelectedOptions ?? new List<string>(),
                TextAnswer = answer.TextAnswer,
                CodeAnswer = answer.CodeAnswer
            });
            return result.Success;
        }

        public async Task<bool> SyncAnswersBulkAsync(string attemptId, List<SyncAnswerItem> items, string? currentQuestionId = null)
        {
            var attempt = await GetAttemptMetadataOnlyAsync(attemptId);
            if (attempt == null || attempt.Status != AttemptStatus.InProgress) return false;
            if (await CalculateTimeRemainingSecondsAsync(attempt) <= 0) return false;

            bool anySavedOrUnchanged = true;
            foreach (var item in items)
            {
                var res = await SaveResponseAsync(attemptId, attempt.StudentId, item.QuestionId, new SaveResponseRequest
                {
                    SelectedOption = item.SelectedOption,
                    SelectedOptions = item.SelectedOptions ?? new List<string>(),
                    TextAnswer = item.TextAnswer,
                    CodeAnswer = item.CodeAnswer,
                    TimeSpentSecondsDelta = item.TimeSpentSecondsDelta
                });
                if (!res.Success && !res.Conflict)
                    anySavedOrUnchanged = false;
            }

            if (!string.IsNullOrEmpty(currentQuestionId))
                await RecordNavigationAsync(attemptId, currentQuestionId);

            return anySavedOrUnchanged;
        }

        public async Task<bool> ClearAnswerAsync(string attemptId, string questionId)
        {
            var attempt = await GetAttemptMetadataOnlyAsync(attemptId);
            if (attempt == null || attempt.Status != AttemptStatus.InProgress) return false;
            if (await CalculateTimeRemainingSecondsAsync(attempt) <= 0) return false;

            await _mongoDb.AttemptResponses.DeleteOneAsync(r => r.AttemptId == attemptId && r.QuestionId == questionId);
            var pullLegacy = Builders<ExamAttempt>.Update.PullFilter(a => a.Answers, ans => ans.QuestionId == questionId);
            var result = await _mongoDb.ExamAttempts.UpdateOneAsync(a => a.Id == attemptId && a.Status == AttemptStatus.InProgress, pullLegacy);
            if (result.MatchedCount > 0)
            {
                await LogActivityEventAsync(attemptId, EventType.AnswerSaved, "Answer cleared", questionId, attempt.ExamId, attempt.StudentId);
                return true;
            }
            return false;
        }

        #endregion

        #region 4. Navigation & Authoritative Server Timer

        public async Task<bool> ToggleFlagAsync(string attemptId, string questionId, bool flagged)
        {
            var attempt = await GetAttemptMetadataOnlyAsync(attemptId);
            if (attempt == null || AttemptDomainRules.IsTerminalStatus(attempt.Status)) return false;

            UpdateResult result;
            if (!questionId.Contains('.') && !questionId.Contains('$'))
            {
                var atomicFlagUpdate = Builders<ExamAttempt>.Update.Set($"QuestionFlags.{questionId}", flagged);
                result = await _mongoDb.ExamAttempts.UpdateOneAsync(a => a.Id == attemptId, atomicFlagUpdate);
            }
            else
            {
                attempt.QuestionFlags[questionId] = flagged;
                result = await _mongoDb.ExamAttempts.UpdateOneAsync(
                    a => a.Id == attemptId,
                    Builders<ExamAttempt>.Update.Set(a => a.QuestionFlags, attempt.QuestionFlags));
            }

            return result.MatchedCount > 0;
        }

        public async Task<bool> RecordNavigationAsync(string attemptId, string questionId)
        {
            if (string.IsNullOrWhiteSpace(questionId)) return false;
            var update = Builders<ExamAttempt>.Update.AddToSet(a => a.VisitedQuestions, questionId);
            var result = await _mongoDb.ExamAttempts.UpdateOneAsync(a => a.Id == attemptId, update);
            return result.MatchedCount > 0;
        }

        public async Task<int> CalculateTimeRemainingSecondsAsync(ExamAttempt attempt)
        {
            if (AttemptDomainRules.IsTerminalStatus(attempt.Status))
                return 0;

            int fallbackDuration = 60;
            if (attempt.BaseDurationMinutes <= 0 && _examProvider != null)
            {
                var exam = await _examProvider.GetExamMetadataAsync(attempt.ExamId);
                if (exam != null && exam.DurationMinutes > 0)
                    fallbackDuration = exam.DurationMinutes;
            }

            return AttemptDomainRules.ComputeRemainingSeconds(attempt, _dateTimeProvider.UtcNow, fallbackDuration);
        }

        public async Task<NavigationStateDto?> GetNavigationStateAsync(string attemptId)
        {
            var attempt = await GetAttemptByIdAsync(attemptId);
            if (attempt == null) return null;

            var examQuestionIds = attempt.AllowedQuestionIds != null && attempt.AllowedQuestionIds.Count > 0
                ? attempt.AllowedQuestionIds
                : (_examProvider != null
                    ? (await _examProvider.GetExamMetadataAsync(attempt.ExamId))?.QuestionIds ?? new List<string>()
                    : new List<string>());

            var remainingSeconds = await CalculateTimeRemainingSecondsAsync(attempt);
            var dto = new NavigationStateDto
            {
                AttemptId = attemptId,
                TotalTimeRemainingSeconds = remainingSeconds
            };

            var answeredSet = attempt.Answers
                .Where(a => AttemptDomainRules.HasAnswerContent(a.SelectedOption, a.SelectedOptions, a.TextAnswer, a.CodeAnswer))
                .Select(a => a.QuestionId)
                .ToHashSet(StringComparer.Ordinal);

            var allQuestionIds = examQuestionIds
                .Concat(attempt.VisitedQuestions)
                .Concat(attempt.Answers.Select(a => a.QuestionId))
                .Concat(attempt.QuestionFlags.Keys)
                .Distinct();

            foreach (var qId in allQuestionIds)
            {
                dto.Questions.Add(new QuestionNavigationInfo
                {
                    QuestionId = qId,
                    IsVisited = attempt.VisitedQuestions.Contains(qId),
                    IsAnswered = answeredSet.Contains(qId),
                    IsFlagged = attempt.QuestionFlags.TryGetValue(qId, out bool flagged) && flagged
                });
            }

            return dto;
        }

        public async Task<bool> SyncTimerAsync(string attemptId, int clientRemainingSeconds, string? currentQuestionId, int? timeSpentSecondsDelta = null)
        {
            var update = Builders<ExamAttempt>.Update.Set(a => a.LastSyncedAt, _dateTimeProvider.UtcNow);
            if (!string.IsNullOrWhiteSpace(currentQuestionId))
            {
                update = update.AddToSet(a => a.VisitedQuestions, currentQuestionId);
                if (timeSpentSecondsDelta is > 0 && !currentQuestionId.Contains('.') && !currentQuestionId.Contains('$'))
                {
                    int clampedDelta = Math.Clamp(timeSpentSecondsDelta.Value, 1, 3600);
                    update = update.Inc($"QuestionTimeSpentSeconds.{currentQuestionId}", clampedDelta);
                }
            }

            var result = await _mongoDb.ExamAttempts.UpdateOneAsync(a => a.Id == attemptId, update);
            return result.MatchedCount > 0;
        }

        public async Task<bool> ExtendTimeAsync(string attemptId, int extraMinutes, string reason)
        {
            var attempt = await GetAttemptMetadataOnlyAsync(attemptId);
            if (attempt == null || AttemptDomainRules.IsTerminalStatus(attempt.Status))
                return false;

            var nextExtra = attempt.ExtraTimeGrantedMinutes + extraMinutes;
            var nextExpiresAt = AttemptDomainRules.ComputeEffectiveDeadlineUtc(
                attempt.StartedAt,
                attempt.BaseDurationMinutes > 0 ? attempt.BaseDurationMinutes : 60,
                nextExtra,
                attempt.TotalPausedSeconds,
                attempt.ScheduledEndTime,
                attempt.GracePeriodMinutes);

            var filter = Builders<ExamAttempt>.Filter.And(
                Builders<ExamAttempt>.Filter.Eq(a => a.Id, attemptId),
                Builders<ExamAttempt>.Filter.In(a => a.Status, new[] { AttemptStatus.NotStarted, AttemptStatus.InProgress, AttemptStatus.Paused }));
            var update = Builders<ExamAttempt>.Update
                .Inc(a => a.ExtraTimeGrantedMinutes, extraMinutes)
                .Set(a => a.ExpiresAt, nextExpiresAt);

            var result = await _mongoDb.ExamAttempts.UpdateOneAsync(filter, update);
            if (result.ModifiedCount > 0)
            {
                await LogActivityEventAsync(attemptId, EventType.TimeExtended, $"Granted {extraMinutes} mins extra. Reason: {reason}", null, attempt.ExamId, attempt.StudentId);
                return true;
            }
            return false;
        }

        #endregion

        #region 5. Candidate Attempts & Append-Only Activity Logs

        public async Task<ExamAttempt?> GetActiveAttemptAsync(string examId, string studentId)
        {
            return await _mongoDb.ExamAttempts
                .Find(a => a.ExamId == examId && a.StudentId == studentId &&
                           (a.Status == AttemptStatus.InProgress || a.Status == AttemptStatus.Paused))
                .FirstOrDefaultAsync();
        }

        public async Task<List<ExamAttempt>> GetStudentAttemptsAsync(string studentId)
        {
            return await _mongoDb.ExamAttempts
                .Find(a => a.StudentId == studentId)
                .SortByDescending(a => a.StartedAt)
                .ToListAsync();
        }

        public async Task<List<ExamAttempt>> GetExamAttemptsAsync(string examId)
        {
            return await _mongoDb.ExamAttempts
                .Find(a => a.ExamId == examId)
                .SortByDescending(a => a.StartedAt)
                .ToListAsync();
        }

        public async Task<List<AttemptEvent>?> GetAttemptEventsAsync(string attemptId)
        {
            var attempt = await GetAttemptMetadataOnlyAsync(attemptId);
            if (attempt == null) return null;

            var logs = await _mongoDb.AttemptActivityLogs
                .Find(l => l.AttemptId == attemptId)
                .SortBy(l => l.Timestamp)
                .ToListAsync();

            var mapped = logs.Select(l => new AttemptEvent
            {
                Type = l.Type,
                Description = l.Description,
                Timestamp = l.Timestamp,
                QuestionId = l.QuestionId
            });

            return attempt.ActivityLog.Concat(mapped).OrderBy(e => e.Timestamp).ToList();
        }

        public Task<bool> LogActivityAsync(string attemptId, string activity, EventType? eventType = null, string? questionId = null) =>
            LogActivityEventAsync(attemptId, eventType ?? EventType.WindowBlurred, activity, questionId);

        public async Task<bool> LogActivityEventAsync(
            string attemptId,
            EventType type,
            string description,
            string? questionId = null,
            string? examId = null,
            string? studentId = null)
        {
            var logEntry = new AttemptActivityLog
            {
                AttemptId = attemptId,
                ExamId = examId ?? string.Empty,
                StudentId = studentId ?? string.Empty,
                Type = type,
                Description = description,
                QuestionId = questionId,
                Timestamp = _dateTimeProvider.UtcNow
            };

            await _mongoDb.AttemptActivityLogs
                .WithWriteConcern(WriteConcern.W1)
                .InsertOneAsync(logEntry);
            return true;
        }

        #endregion

        #region 6. Admin Interventions & Background Sweepers

        public async Task<bool> InvalidateAttemptAsync(string attemptId, string reason)
        {
            var update = Builders<ExamAttempt>.Update
                .Set(a => a.Status, AttemptStatus.Invalidated)
                .Set(a => a.InvalidationReason, reason);

            var updated = await _mongoDb.ExamAttempts.FindOneAndUpdateAsync(
                a => a.Id == attemptId, update, new FindOneAndUpdateOptions<ExamAttempt> { ReturnDocument = ReturnDocument.After });
            if (updated != null)
            {
                await LogActivityEventAsync(attemptId, EventType.Invalidated, $"Attempt invalidated: {reason}", null, updated.ExamId, updated.StudentId);
                return true;
            }
            return false;
        }

        public async Task<bool> RestoreAttemptAsync(string attemptId)
        {
            var filter = Builders<ExamAttempt>.Filter.And(
                Builders<ExamAttempt>.Filter.Eq(a => a.Id, attemptId),
                Builders<ExamAttempt>.Filter.Eq(a => a.Status, AttemptStatus.Invalidated));
            var update = Builders<ExamAttempt>.Update
                .Set(a => a.Status, AttemptStatus.Submitted)
                .Set(a => a.InvalidationReason, null);

            var updated = await _mongoDb.ExamAttempts.FindOneAndUpdateAsync(
                filter, update, new FindOneAndUpdateOptions<ExamAttempt> { ReturnDocument = ReturnDocument.After });
            if (updated != null)
            {
                await LogActivityEventAsync(attemptId, EventType.Restored, "Attempt restored from invalidation", null, updated.ExamId, updated.StudentId);
                return true;
            }
            return false;
        }

        public async Task<bool> ReopenAttemptAsync(string attemptId)
        {
            var attempt = await GetAttemptMetadataOnlyAsync(attemptId);
            if (attempt == null) return false;

            var utcNow = _dateTimeProvider.UtcNow;
            var extendedDeadline = AttemptDomainRules.ComputeEffectiveDeadlineUtc(
                utcNow,
                attempt.BaseDurationMinutes > 0 ? attempt.BaseDurationMinutes : 60,
                attempt.ExtraTimeGrantedMinutes,
                0,
                attempt.ScheduledEndTime,
                attempt.GracePeriodMinutes);

            var update = Builders<ExamAttempt>.Update
                .Set(a => a.Status, AttemptStatus.InProgress)
                .Set(a => a.SubmittedAt, null)
                .Set(a => a.ActualEndTime, null)
                .Set(a => a.ExpiresAt, extendedDeadline)
                .Set(a => a.AutoSubmitted, false)
                .Set(a => a.Score, null)
                .Set(a => a.Percentage, null)
                .Set(a => a.Result, null);

            var result = await _mongoDb.ExamAttempts.UpdateOneAsync(a => a.Id == attemptId, update);
            if (result.ModifiedCount > 0)
            {
                await LogActivityEventAsync(attemptId, EventType.Resumed, "Admin reopened exam for modifications", null, attempt.ExamId, attempt.StudentId);
                if (_reopenedHandler != null)
                {
                    await _reopenedHandler.OnAttemptReopenedAsync(attemptId);
                }
                return true;
            }
            return false;
        }

        public async Task<int> ProcessExpiredAttemptsAsync(CancellationToken cancellationToken = default)
        {
            var utcNow = _dateTimeProvider.UtcNow;
            var dueFilter = Builders<ExamAttempt>.Filter.And(
                Builders<ExamAttempt>.Filter.In(a => a.Status, new[] { AttemptStatus.NotStarted, AttemptStatus.InProgress }),
                Builders<ExamAttempt>.Filter.Lte(a => a.ExpiresAt, utcNow));

            var dueAttempts = await _mongoDb.ExamAttempts.Find(dueFilter).Limit(100).ToListAsync(cancellationToken);
            int processed = 0;

            foreach (var attempt in dueAttempts)
            {
                if (attempt.AutoSubmitOnExpiry)
                {
                    var (ok, _) = await SubmitExamDetailedAsync(attempt.Id, autoSubmit: true);
                    if (ok) processed++;
                }
                else
                {
                    var expireFilter = Builders<ExamAttempt>.Filter.And(
                        Builders<ExamAttempt>.Filter.Eq(a => a.Id, attempt.Id),
                        Builders<ExamAttempt>.Filter.In(a => a.Status, new[] { AttemptStatus.NotStarted, AttemptStatus.InProgress }));
                    var expireUpdate = Builders<ExamAttempt>.Update
                        .Set(a => a.Status, AttemptStatus.Expired)
                        .Set(a => a.ActualEndTime, utcNow);
                    var res = await _mongoDb.ExamAttempts.UpdateOneAsync(expireFilter, expireUpdate, cancellationToken: cancellationToken);
                    if (res.ModifiedCount > 0)
                    {
                        await LogActivityEventAsync(attempt.Id, EventType.ForceSubmitted, "Attempt marked Expired after server deadline elapsed.", null, attempt.ExamId, attempt.StudentId);
                        processed++;
                    }
                }
            }

            return processed;
        }

        public async Task<int> ProcessPendingOutboxAsync(CancellationToken cancellationToken = default)
        {
            var res = await ProcessOutboxDetailedAsync(25, null, cancellationToken);
            return res.Succeeded + res.Deduplicated;
        }

        public Task<OutboxProcessResult> ProcessOutboxDetailedAsync(
            int batchSize = 25,
            TimeSpan? baseRetryDelay = null,
            CancellationToken cancellationToken = default)
        {
            if (_submittedHandler == null)
                return Task.FromResult(new OutboxProcessResult(0, 0, 0, 0, 0));

            return MongoOutboxProcessor.ProcessBatchAsync(
                _mongoDb.Database,
                "outbox_messages",
                "AttemptSubmittedWorker",
                async (msg, ct) =>
                {
                    var payload = JsonSerializer.Deserialize<AttemptSubmittedIntegrationEvent>(msg.PayloadJson)
                        ?? throw new InvalidOperationException($"Invalid AttemptSubmittedIntegrationEvent payload for {msg.Id}.");
                    await _submittedHandler.OnAttemptSubmittedAsync(payload.AttemptId);
                },
                batchSize: batchSize,
                lockSeconds: 60,
                maxRetries: 5,
                baseRetryDelay: baseRetryDelay,
                logger: _logger,
                cancellationToken: cancellationToken);
        }

        #endregion

        #region Helper Methods & Batched DTO Mapping

        private async Task HydrateAnswersFromResponsesAsync(ExamAttempt attempt)
        {
            var responses = await _mongoDb.AttemptResponses
                .Find(r => r.AttemptId == attempt.Id)
                .ToListAsync();

            if (responses.Count == 0) return;

            var merged = attempt.Answers.ToDictionary(a => a.QuestionId, StringComparer.Ordinal);
            foreach (var r in responses)
            {
                merged.TryGetValue(r.QuestionId, out var existing);
                merged[r.QuestionId] = new Answer
                {
                    QuestionId = r.QuestionId,
                    SelectedOption = r.SelectedOption,
                    SelectedOptions = r.SelectedOptions ?? new List<string>(),
                    TextAnswer = r.TextAnswer,
                    CodeAnswer = r.CodeAnswer,
                    AnsweredAt = existing?.AnsweredAt ?? r.CreatedAt,
                    LastModifiedAt = r.UpdatedAt,
                    IsCorrect = existing?.IsCorrect ?? false,
                    MarksAwarded = existing?.MarksAwarded ?? 0
                };
            }

            attempt.Answers = merged.Values.ToList();
        }

        public async Task<List<AttemptDto>> ToAttemptDtosAsync(IReadOnlyList<ExamAttempt> attempts)
        {
            if (attempts.Count == 0) return new List<AttemptDto>();
            var ids = attempts.Select(a => a.Id).ToList();

            var responseSummaries = await _mongoDb.AttemptResponses
                .Find(Builders<AttemptResponse>.Filter.In(r => r.AttemptId, ids))
                .Project(r => new { r.AttemptId, r.SelectedOption, r.SelectedOptions, r.TextAnswer, r.CodeAnswer })
                .ToListAsync();

            var answeredCountsByAttempt = responseSummaries
                .Where(r => AttemptDomainRules.HasAnswerContent(r.SelectedOption, r.SelectedOptions, r.TextAnswer, r.CodeAnswer))
                .GroupBy(r => r.AttemptId)
                .ToDictionary(g => g.Key, g => g.Count());

            return attempts.Select(attempt =>
            {
                var dto = ToAttemptDto(attempt);
                if (answeredCountsByAttempt.TryGetValue(attempt.Id, out var cnt) && cnt > dto.AnsweredQuestions)
                    dto.AnsweredQuestions = cnt;
                return dto;
            }).ToList();
        }

        private static int CalculateTimeSpentMinutes(ExamAttempt attempt, DateTime endTimeUtc)
        {
            var totalTimeSpan = endTimeUtc - attempt.StartedAt;
            var actualActiveSeconds = totalTimeSpan.TotalSeconds - attempt.TotalPausedSeconds;
            return (int)TimeSpan.FromSeconds(Math.Max(0, actualActiveSeconds)).TotalMinutes;
        }

        public static AttemptDto ToAttemptDto(ExamAttempt attempt)
        {
            int answered = attempt.Answers.Count(a =>
                AttemptDomainRules.HasAnswerContent(a.SelectedOption, a.SelectedOptions, a.TextAnswer, a.CodeAnswer));

            return new AttemptDto
            {
                Id = attempt.Id,
                ExamId = attempt.ExamId,
                StudentId = attempt.StudentId,
                StudentName = attempt.StudentName,
                StartedAt = attempt.StartedAt,
                SubmittedAt = attempt.SubmittedAt,
                Status = attempt.Status,
                TimeSpentMinutes = attempt.TimeSpentMinutes,
                ExtraTimeGrantedMinutes = attempt.ExtraTimeGrantedMinutes,
                Score = attempt.Score,
                Percentage = attempt.Percentage,
                Result = attempt.Result,
                TotalQuestions = attempt.AllowedQuestionIds.Count > 0 ? attempt.AllowedQuestionIds.Count : attempt.Answers.Count,
                FlaggedQuestions = attempt.QuestionFlags.Count(f => f.Value),
                AnsweredQuestions = answered,
                DefaultLanguage = ExamPlatform.BuildingBlocks.Common.LanguageNormalizer.Normalize(attempt.DefaultLanguage),
                QuestionLanguagePreferences = attempt.QuestionLanguagePreferences ?? new Dictionary<string, string>()
            };
        }

        #endregion
    }
}
