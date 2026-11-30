using System.Text.Json;
using EnrollmentService.Models;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Persistence;
using MongoDB.Driver;

namespace EnrollmentService.Services
{
    public class EnrollmentManager
    {
        private readonly IMongoDatabase _database;
        private readonly IMongoCollection<Enrollment> _enrollments;
        private readonly IMongoCollection<ExamEnrollment> _examEnrollments;
        private readonly IMongoCollection<ExamSeriesEnrollment> _seriesEnrollments;
        private readonly IMongoCollection<OutboxMessage> _outbox;
        private readonly IWalletPaymentPort _walletPort;
        private readonly ICoursePurchaseCatalog _courseCatalog;
        private readonly IExamPurchaseCatalog? _examCatalog;
        private readonly IUnitOfWork? _unitOfWork;
        private readonly ILogger<EnrollmentManager>? _logger;
        private readonly IOutboxWakeupSignal? _wakeupSignal;
        private readonly IEventPublisher? _eventPublisher;

        public EnrollmentManager(
            MongoDbService mongoDb,
            IWalletPaymentPort walletPort,
            ICoursePurchaseCatalog courseCatalog,
            IExamPurchaseCatalog? examCatalog = null,
            IUnitOfWork? unitOfWork = null,
            ILogger<EnrollmentManager>? logger = null,
            IOutboxWakeupSignal? wakeupSignal = null,
            IEventPublisher? eventPublisher = null)
        {
            _database = mongoDb.Database;
            _enrollments = mongoDb.Enrollments;
            _examEnrollments = mongoDb.ExamEnrollments;
            _seriesEnrollments = mongoDb.ExamSeriesEnrollments;
            _outbox = mongoDb.EnrollmentOutbox;
            _walletPort = walletPort;
            _courseCatalog = courseCatalog;
            _examCatalog = examCatalog;
            _unitOfWork = unitOfWork;
            _logger = logger;
            _wakeupSignal = wakeupSignal;
            _eventPublisher = eventPublisher;
        }

        private async Task<TResult> ExecuteTransactionalPurchaseAsync<TResult>(
            Func<IClientSessionHandle?, CancellationToken, Task<TResult>> work,
            CancellationToken cancellationToken = default)
        {
            if (_unitOfWork != null && MongoUnitOfWork.CurrentSession == null)
            {
                try
                {
                    return await _unitOfWork.ExecuteInTransactionAsync(
                        async ct => await work(MongoUnitOfWork.CurrentSession, ct),
                        cancellationToken);
                }
                catch (Exception ex) when (ex is NotSupportedException ||
                    ex.Message.Contains("Transaction numbers are only allowed on a replica set", StringComparison.OrdinalIgnoreCase))
                {
                    _logger?.LogDebug(ex, "MongoDB standalone topology detected; executing enrollment purchase without replica-set session.");
                }
            }

            return await work(MongoUnitOfWork.CurrentSession, cancellationToken);
        }

        private static decimal RoundCoins(decimal amount) =>
            Math.Round(Math.Max(0m, amount), 2, MidpointRounding.AwayFromZero);

        public async Task<(bool Success, string Message)> PurchaseCourseAsync(
            string userId,
            string courseId,
            string? clientIdempotencyKey = null)
        {
            if (string.IsNullOrWhiteSpace(userId))
                return (false, "Authenticated user is required.");
            if (string.IsNullOrWhiteSpace(courseId))
                return (false, "Course ID is required.");

            var course = await _courseCatalog.GetCourseInfoAsync(courseId);
            if (course == null) return (false, "Course not found.");
            if (!course.IsPublished)
                return (false, "This course is not currently open for enrollment.");
            if (!course.HasValidPricing)
                return (false, "Course pricing configuration is invalid.");

            decimal truePrice = RoundCoins(course.EffectivePrice);

            var (purchaseSuccess, purchaseMessage) = await ExecuteTransactionalPurchaseAsync<(bool Success, string Message)>(async (session, ct) =>
            {
                var existing = session != null
                    ? await _enrollments.Find(session, e => e.UserId == userId && e.CourseId == courseId).FirstOrDefaultAsync(ct)
                    : await _enrollments.Find(e => e.UserId == userId && e.CourseId == courseId).FirstOrDefaultAsync(ct);

                if (existing != null && existing.Status == EnrollmentStatus.Active)
                    return (false, "You already have active access to this course.");

                int cycle = (existing?.PurchaseCount ?? 0) + 1;
                string idempotencyKey = !string.IsNullOrWhiteSpace(clientIdempotencyKey)
                    ? clientIdempotencyKey.Trim()
                    : $"ENR_BUY_{userId}_{courseId}_v{cycle}";

                if (truePrice > 0)
                {
                    var (walletSuccess, walletMessage) = await _walletPort.DebitAsync(
                        userId,
                        truePrice,
                        idempotencyKey,
                        courseId,
                        "CoursePurchase",
                        $"Purchased course: {course.Title} ({course.CourseId})");

                    if (!walletSuccess)
                        return (false, walletMessage);
                }

                var now = DateTime.UtcNow;
                string txRef = truePrice > 0 ? idempotencyKey : "FREE_ENROLLMENT";
                string enrollmentId;

                if (existing == null)
                {
                    var newEnrollment = new Enrollment
                    {
                        UserId = userId,
                        CourseId = courseId,
                        CoinsPaid = truePrice,
                        WalletTransactionId = txRef,
                        Status = EnrollmentStatus.Active,
                        PurchaseCount = cycle,
                        EnrolledAt = now,
                        UpdatedAt = now
                    };
                    enrollmentId = newEnrollment.EnrollmentId;

                    if (session != null)
                    {
                        await _enrollments.InsertOneAsync(session, newEnrollment, cancellationToken: ct);
                    }
                    else
                    {
                        try
                        {
                            await _enrollments.InsertOneAsync(newEnrollment, cancellationToken: ct);
                        }
                        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
                        {
                            if (truePrice > 0)
                                await _walletPort.CreditRefundAsync(userId, truePrice, $"REFUND_{idempotencyKey}", courseId, $"Refund duplicate course purchase {courseId}");
                            return (false, "You already have active access to this course.");
                        }
                    }
                }
                else
                {
                    enrollmentId = existing.EnrollmentId;
                    var renewFilter = Builders<Enrollment>.Filter.And(
                        Builders<Enrollment>.Filter.Eq(e => e.Id, existing.Id),
                        Builders<Enrollment>.Filter.Ne(e => e.Status, EnrollmentStatus.Active));
                    var update = Builders<Enrollment>.Update
                        .Set(e => e.Status, EnrollmentStatus.Active)
                        .Set(e => e.CoinsPaid, truePrice)
                        .Set(e => e.WalletTransactionId, txRef)
                        .Set(e => e.PurchaseCount, cycle)
                        .Set(e => e.EnrolledAt, now)
                        .Set(e => e.UpdatedAt, now);

                    var updRes = session != null
                        ? await _enrollments.UpdateOneAsync(session, renewFilter, update, cancellationToken: ct)
                        : await _enrollments.UpdateOneAsync(renewFilter, update, cancellationToken: ct);

                    if (updRes.ModifiedCount == 0)
                    {
                        if (session == null && truePrice > 0)
                            await _walletPort.CreditRefundAsync(userId, truePrice, $"REFUND_{idempotencyKey}", courseId, $"Refund duplicate course renewal {courseId}");
                        return (false, "You already have active access to this course.");
                    }
                }

                var outboxMsg = new OutboxMessage
                {
                    EventType = nameof(EnrollmentActivatedIntegrationEvent),
                    PayloadJson = JsonSerializer.Serialize(new EnrollmentActivatedIntegrationEvent(
                        enrollmentId, userId, "Course", courseId, truePrice, txRef, now)),
                    IdempotencyKey = $"ENR_OUTBOX_{txRef}",
                    Status = OutboxMessageStatus.Pending,
                    NextAttemptAtUtc = now,
                    OccurredOnUtc = now
                };

                if (session != null)
                    await _outbox.InsertOneAsync(session, outboxMsg, cancellationToken: ct);
                else
                    await _outbox.InsertOneAsync(outboxMsg, cancellationToken: ct);

                _wakeupSignal?.Signal("outbox");
                return (true, "Course purchased successfully! Start learning now.");
            });

            if (purchaseSuccess)
            {
                await _courseCatalog.IncrementEnrollmentCountAsync(courseId);
            }

            return (purchaseSuccess, purchaseMessage);
        }

        public async Task<(bool Success, string Message)> PurchaseExamAsync(
            string userId,
            string examId,
            string? clientIdempotencyKey = null)
        {
            if (string.IsNullOrWhiteSpace(userId))
                return (false, "Authenticated user is required.");
            if (string.IsNullOrWhiteSpace(examId))
                return (false, "Exam ID is required.");
            if (_examCatalog == null)
                return (false, "Exam purchase catalog is not configured.");

            var exam = await _examCatalog.GetExamInfoAsync(examId);
            if (exam == null) return (false, "Exam not found.");
            if (!exam.IsOpenForPurchase)
                return (false, "This exam is not currently open for enrollment.");
            if (!exam.HasValidPricing)
                return (false, "Exam pricing configuration is invalid.");
            if (exam.BlockedStudents.Contains(userId))
                return (false, "You are blocked from purchasing or taking this exam.");

            decimal truePrice = RoundCoins(exam.EffectivePrice);

            var (alreadyHasAccess, _, _, _, _) = await CheckExamAccessAsync(userId, exam.ExamId);
            if (alreadyHasAccess && truePrice > 0)
                return (false, "You already own access to this exam.");

            return await ExecuteTransactionalPurchaseAsync(async (session, ct) =>
            {
                var existing = session != null
                    ? await _examEnrollments.Find(session, e => e.UserId == userId && e.ExamId == exam.ExamId).FirstOrDefaultAsync(ct)
                    : await _examEnrollments.Find(e => e.UserId == userId && e.ExamId == exam.ExamId).FirstOrDefaultAsync(ct);

                if (existing != null && existing.Status == EnrollmentStatus.Active)
                    return (false, "You already own access to this exam.");

                int cycle = (existing?.PurchaseCount ?? 0) + 1;
                string idempotencyKey = !string.IsNullOrWhiteSpace(clientIdempotencyKey)
                    ? clientIdempotencyKey.Trim()
                    : $"EXM_BUY_{userId}_{exam.ExamId}_v{cycle}";

                if (truePrice > 0)
                {
                    var (walletSuccess, walletMessage) = await _walletPort.DebitAsync(
                        userId,
                        truePrice,
                        idempotencyKey,
                        exam.ExamId,
                        "ExamPurchase",
                        $"Purchased exam: {exam.Title} ({exam.ExamId})");

                    if (!walletSuccess)
                        return (false, walletMessage);
                }

                var now = DateTime.UtcNow;
                string txRef = truePrice > 0 ? idempotencyKey : "FREE_EXAM";
                string enrollmentId;

                if (existing == null)
                {
                    var entry = new ExamEnrollment
                    {
                        UserId = userId,
                        ExamId = exam.ExamId,
                        CoinsPaid = truePrice,
                        WalletTransactionId = txRef,
                        Status = EnrollmentStatus.Active,
                        PurchaseCount = cycle,
                        EnrolledAt = now,
                        UpdatedAt = now
                    };
                    enrollmentId = entry.EnrollmentId;

                    if (session != null)
                    {
                        await _examEnrollments.InsertOneAsync(session, entry, cancellationToken: ct);
                    }
                    else
                    {
                        try
                        {
                            await _examEnrollments.InsertOneAsync(entry, cancellationToken: ct);
                        }
                        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
                        {
                            if (truePrice > 0)
                                await _walletPort.CreditRefundAsync(userId, truePrice, $"REFUND_{idempotencyKey}", exam.ExamId, $"Refund duplicate exam purchase {exam.ExamId}");
                            return (false, "You already own access to this exam.");
                        }
                    }
                }
                else
                {
                    enrollmentId = existing.EnrollmentId;
                    var renewFilter = Builders<ExamEnrollment>.Filter.And(
                        Builders<ExamEnrollment>.Filter.Eq(e => e.Id, existing.Id),
                        Builders<ExamEnrollment>.Filter.Ne(e => e.Status, EnrollmentStatus.Active));
                    var update = Builders<ExamEnrollment>.Update
                        .Set(e => e.Status, EnrollmentStatus.Active)
                        .Set(e => e.CoinsPaid, truePrice)
                        .Set(e => e.WalletTransactionId, txRef)
                        .Set(e => e.PurchaseCount, cycle)
                        .Set(e => e.EnrolledAt, now)
                        .Set(e => e.UpdatedAt, now);

                    var updRes = session != null
                        ? await _examEnrollments.UpdateOneAsync(session, renewFilter, update, cancellationToken: ct)
                        : await _examEnrollments.UpdateOneAsync(renewFilter, update, cancellationToken: ct);

                    if (updRes.ModifiedCount == 0)
                    {
                        if (session == null && truePrice > 0)
                            await _walletPort.CreditRefundAsync(userId, truePrice, $"REFUND_{idempotencyKey}", exam.ExamId, $"Refund duplicate exam renewal {exam.ExamId}");
                        return (false, "You already own access to this exam.");
                    }
                }

                var outboxMsg = new OutboxMessage
                {
                    EventType = nameof(EnrollmentActivatedIntegrationEvent),
                    PayloadJson = JsonSerializer.Serialize(new EnrollmentActivatedIntegrationEvent(
                        enrollmentId, userId, "Exam", exam.ExamId, truePrice, txRef, now)),
                    IdempotencyKey = $"EXR_OUTBOX_{txRef}",
                    Status = OutboxMessageStatus.Pending,
                    NextAttemptAtUtc = now,
                    OccurredOnUtc = now
                };

                if (session != null)
                    await _outbox.InsertOneAsync(session, outboxMsg, cancellationToken: ct);
                else
                    await _outbox.InsertOneAsync(outboxMsg, cancellationToken: ct);

                _wakeupSignal?.Signal("outbox");
                return (true, truePrice > 0
                    ? $"Exam purchased for {truePrice} coins! You can start the exam now."
                    : "Enrolled in exam successfully.");
            });
        }

        public async Task<(bool Success, string Message)> PurchaseSeriesAsync(
            string userId,
            string seriesId,
            string? clientIdempotencyKey = null)
        {
            if (string.IsNullOrWhiteSpace(userId))
                return (false, "Authenticated user is required.");
            if (string.IsNullOrWhiteSpace(seriesId))
                return (false, "Series ID is required.");
            if (_examCatalog == null)
                return (false, "Exam purchase catalog is not configured.");

            var series = await _examCatalog.GetSeriesInfoAsync(seriesId);
            if (series == null) return (false, "Exam series not found.");
            if (!series.HasValidPricing)
                return (false, "Exam series pricing configuration is invalid.");

            decimal truePrice = RoundCoins(series.EffectivePrice);

            return await ExecuteTransactionalPurchaseAsync(async (session, ct) =>
            {
                var existing = session != null
                    ? await _seriesEnrollments.Find(session, e => e.UserId == userId && e.SeriesId == series.SeriesId).FirstOrDefaultAsync(ct)
                    : await _seriesEnrollments.Find(e => e.UserId == userId && e.SeriesId == series.SeriesId).FirstOrDefaultAsync(ct);

                if (existing != null && existing.Status == EnrollmentStatus.Active)
                    return (false, "You already own this exam series.");

                int cycle = (existing?.PurchaseCount ?? 0) + 1;
                string idempotencyKey = !string.IsNullOrWhiteSpace(clientIdempotencyKey)
                    ? clientIdempotencyKey.Trim()
                    : $"EXS_BUY_{userId}_{series.SeriesId}_v{cycle}";

                if (truePrice > 0)
                {
                    var (walletSuccess, walletMessage) = await _walletPort.DebitAsync(
                        userId,
                        truePrice,
                        idempotencyKey,
                        series.SeriesId,
                        "ExamSeriesPurchase",
                        $"Purchased exam series: {series.Title} ({series.SeriesId})");

                    if (!walletSuccess)
                        return (false, walletMessage);
                }

                var now = DateTime.UtcNow;
                string txRef = truePrice > 0 ? idempotencyKey : "FREE_SERIES";
                string enrollmentId;

                if (existing == null)
                {
                    var entry = new ExamSeriesEnrollment
                    {
                        UserId = userId,
                        SeriesId = series.SeriesId,
                        CoinsPaid = truePrice,
                        WalletTransactionId = txRef,
                        Status = EnrollmentStatus.Active,
                        PurchaseCount = cycle,
                        EnrolledAt = now,
                        UpdatedAt = now
                    };
                    enrollmentId = entry.EnrollmentId;

                    if (session != null)
                    {
                        await _seriesEnrollments.InsertOneAsync(session, entry, cancellationToken: ct);
                    }
                    else
                    {
                        try
                        {
                            await _seriesEnrollments.InsertOneAsync(entry, cancellationToken: ct);
                        }
                        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
                        {
                            if (truePrice > 0)
                                await _walletPort.CreditRefundAsync(userId, truePrice, $"REFUND_{idempotencyKey}", series.SeriesId, $"Refund duplicate series purchase {series.SeriesId}");
                            return (false, "You already own this exam series.");
                        }
                    }
                }
                else
                {
                    enrollmentId = existing.EnrollmentId;
                    var renewFilter = Builders<ExamSeriesEnrollment>.Filter.And(
                        Builders<ExamSeriesEnrollment>.Filter.Eq(e => e.Id, existing.Id),
                        Builders<ExamSeriesEnrollment>.Filter.Ne(e => e.Status, EnrollmentStatus.Active));
                    var update = Builders<ExamSeriesEnrollment>.Update
                        .Set(e => e.Status, EnrollmentStatus.Active)
                        .Set(e => e.CoinsPaid, truePrice)
                        .Set(e => e.WalletTransactionId, txRef)
                        .Set(e => e.PurchaseCount, cycle)
                        .Set(e => e.EnrolledAt, now)
                        .Set(e => e.UpdatedAt, now);

                    var updRes = session != null
                        ? await _seriesEnrollments.UpdateOneAsync(session, renewFilter, update, cancellationToken: ct)
                        : await _seriesEnrollments.UpdateOneAsync(renewFilter, update, cancellationToken: ct);

                    if (updRes.ModifiedCount == 0)
                    {
                        if (session == null && truePrice > 0)
                            await _walletPort.CreditRefundAsync(userId, truePrice, $"REFUND_{idempotencyKey}", series.SeriesId, $"Refund duplicate series renewal {series.SeriesId}");
                        return (false, "You already own this exam series.");
                    }
                }

                var outboxMsg = new OutboxMessage
                {
                    EventType = nameof(EnrollmentActivatedIntegrationEvent),
                    PayloadJson = JsonSerializer.Serialize(new EnrollmentActivatedIntegrationEvent(
                        enrollmentId, userId, "ExamSeries", series.SeriesId, truePrice, txRef, now)),
                    IdempotencyKey = $"ESR_OUTBOX_{txRef}",
                    Status = OutboxMessageStatus.Pending,
                    NextAttemptAtUtc = now,
                    OccurredOnUtc = now
                };

                if (session != null)
                    await _outbox.InsertOneAsync(session, outboxMsg, cancellationToken: ct);
                else
                    await _outbox.InsertOneAsync(outboxMsg, cancellationToken: ct);

                _wakeupSignal?.Signal("outbox");
                return (true, truePrice > 0
                    ? $"Exam series purchased for {truePrice} coins! All linked exams are unlocked."
                    : "Enrolled in exam series successfully.");
            });
        }

        public async Task<List<Enrollment>> GetMyCoursesAsync(string userId)
        {
            return await _enrollments
                .Find(e => e.UserId == userId && e.Status == EnrollmentStatus.Active)
                .SortByDescending(e => e.EnrolledAt)
                .ToListAsync();
        }

        public async Task<List<ExamEnrollment>> GetMyExamsAsync(string userId)
        {
            return await _examEnrollments
                .Find(e => e.UserId == userId && e.Status == EnrollmentStatus.Active)
                .SortByDescending(e => e.EnrolledAt)
                .ToListAsync();
        }

        public async Task<List<ExamSeriesEnrollment>> GetMySeriesAsync(string userId)
        {
            return await _seriesEnrollments
                .Find(e => e.UserId == userId && e.Status == EnrollmentStatus.Active)
                .SortByDescending(e => e.EnrolledAt)
                .ToListAsync();
        }

        public async Task<bool> IsCourseEnrolledAsync(string userId, string courseId)
        {
            return await _enrollments
                .Find(e => e.UserId == userId && e.CourseId == courseId && e.Status == EnrollmentStatus.Active)
                .AnyAsync();
        }

        /// <summary>
        /// Unified course access check aligned with CoursesController:
        /// returns true for active enrollments, course creators/instructors, or published free courses.
        /// </summary>
        public async Task<bool> HasAccessAsync(string userId, string courseId, bool isAdminOrStaff = false)
        {
            if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(courseId))
                return false;

            if (isAdminOrStaff)
                return true;

            if (await IsCourseEnrolledAsync(userId, courseId))
                return true;

            var course = await _courseCatalog.GetCourseInfoAsync(courseId);
            if (course == null) return false;

            if (course.IsInstructor(userId))
                return true;

            return course.IsPublished && course.EffectivePrice <= 0m;
        }

        public async Task<(bool HasAccess, bool IsPurchased, decimal Price, decimal DiscountPrice, decimal EffectivePrice)> CheckExamAccessAsync(string userId, string examId)
        {
            var direct = await _examEnrollments
                .Find(e => e.UserId == userId && e.ExamId == examId && e.Status == EnrollmentStatus.Active)
                .AnyAsync();

            var info = _examCatalog != null ? await _examCatalog.GetExamInfoAsync(examId) : null;
            decimal price = info?.Price ?? 0m;
            decimal discountPrice = info?.DiscountPrice ?? 0m;
            decimal effectivePrice = info?.EffectivePrice ?? 0m;
            var canonicalExamId = info?.ExamId ?? examId;

            if (!direct && canonicalExamId != examId)
            {
                direct = await _examEnrollments
                    .Find(e => e.UserId == userId && e.ExamId == canonicalExamId && e.Status == EnrollmentStatus.Active)
                    .AnyAsync();
            }

            if (direct)
                return (true, true, price, discountPrice, effectivePrice);

            if (_examCatalog != null)
            {
                var mySeriesIds = await _seriesEnrollments
                    .Find(e => e.UserId == userId && e.Status == EnrollmentStatus.Active)
                    .Project(e => e.SeriesId)
                    .ToListAsync();
                if (mySeriesIds.Count > 0)
                {
                    var unlockedIds = await _examCatalog.GetSeriesExamIdsAsync(mySeriesIds);
                    if (unlockedIds.Contains(canonicalExamId))
                        return (true, true, price, discountPrice, effectivePrice);
                }
            }

            bool freeAccess = effectivePrice <= 0;
            return (freeAccess, false, price, discountPrice, effectivePrice);
        }

        public async Task<bool> HasSeriesAccessAsync(string userId, string seriesId)
        {
            return await _seriesEnrollments
                .Find(e => e.UserId == userId && e.SeriesId == seriesId && e.Status == EnrollmentStatus.Active)
                .AnyAsync();
        }

        public async Task<List<string>> GetEnrolledCourseIdsAsync(string userId)
        {
            return await _enrollments
                .Find(e => e.UserId == userId && e.Status == EnrollmentStatus.Active)
                .Project(e => e.CourseId)
                .ToListAsync();
        }

        public Task<OutboxProcessResult> ProcessOutboxAsync(
            int batchSize = 20,
            TimeSpan? baseRetryDelay = null,
            CancellationToken cancellationToken = default)
        {
            return MongoOutboxProcessor.ProcessBatchAsync(
                _database,
                "enrollment_outbox",
                "EnrollmentOutboxWorker",
                async (msg, ct) =>
                {
                    var evt = JsonSerializer.Deserialize<EnrollmentActivatedIntegrationEvent>(msg.PayloadJson)
                        ?? throw new InvalidOperationException($"Invalid EnrollmentActivatedIntegrationEvent payload for {msg.Id}.");

                    if (_eventPublisher != null)
                        await _eventPublisher.PublishAsync(evt, ct);
                },
                batchSize: batchSize,
                lockSeconds: 60,
                maxRetries: 5,
                baseRetryDelay: baseRetryDelay,
                logger: _logger,
                cancellationToken: cancellationToken);
        }
    }
}
