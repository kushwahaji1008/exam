using AuthService.Services;
using CourseService.Services;
using EnrollmentService.Services;
using ExamAttemptService.Models;
using ExamAttemptService.Services;
using ExamService.Controllers.V1;
using ExamService.Models;
using ExamService.Services;
using MongoDB.Driver;
using NotificationService.Services;
using ProctoringService.Services;
using QuestionBankService.Services;
using ResultService.Models;
using ResultService.Services;
using StorageService.Services;
using VideoClassesService.Services;
using WalletService.Services;

namespace ExamPlatform.HostComposition.Adapters;

public sealed class ExamQuestionDetailResolver : IExamQuestionDetailResolver
{
    private readonly QuestionService _questionService;

    public ExamQuestionDetailResolver(QuestionService questionService)
    {
        _questionService = questionService;
    }

    public async Task<List<object>> ResolveQuestionsByIdsAsync(IReadOnlyList<string> questionIds)
    {
        var questions = await _questionService.GetQuestionsByIdsAsync(questionIds.ToList());
        return questions.Select(q => (object)QuestionService.ToQuestionWithAnswer(q)).ToList();
    }
}

public sealed class AttemptExamProviderAdapter : IAttemptExamProvider
{
    private readonly ExamManagementService _examService;
    private readonly QuestionService _questionService;
    private readonly EnrollmentManager _enrollmentManager;

    public AttemptExamProviderAdapter(
        ExamManagementService examService,
        QuestionService questionService,
        EnrollmentManager enrollmentManager)
    {
        _examService = examService;
        _questionService = questionService;
        _enrollmentManager = enrollmentManager;
    }

    public async Task<AttemptExamMetadata?> GetExamMetadataAsync(string examId)
    {
        var exam = await _examService.GetExamByIdAsync(examId);
        if (exam == null) return null;

        var questionIds = exam.QuestionIds
            .Concat(exam.Sections.OrderBy(s => s.OrderIndex).SelectMany(s => s.QuestionIds))
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct()
            .ToList();

        return new AttemptExamMetadata
        {
            ExamId = exam.ExamId,
            DurationMinutes = exam.DurationMinutes,
            Status = exam.Status.ToString(),
            ScheduledStartTime = exam.ScheduledStartTime,
            ScheduledEndTime = exam.ScheduledEndTime,
            QuestionIds = questionIds,
            AllowedStudents = exam.AllowedStudents ?? new List<string>(),
            BlockedStudents = exam.BlockedStudents ?? new List<string>(),
            RandomizeQuestions = exam.Settings?.RandomizeQuestions ?? false,
            EnableAutoSubmit = exam.Settings?.EnableAutoSubmit ?? true,
            GracePeriodMinutes = exam.Settings?.GracePeriodMinutes ?? 0,
            EffectivePrice = exam.GetEffectivePrice()
        };
    }

    public async Task<bool> HasExamPurchaseAccessAsync(string examId, string studentId)
    {
        var (hasAccess, _, _, _, _) = await _enrollmentManager.CheckExamAccessAsync(studentId, examId);
        return hasAccess;
    }

    public async Task<List<AttemptQuestionDto>> GetSanitizedQuestionsAsync(IReadOnlyList<string> questionIds)
    {
        var questions = await _questionService.GetQuestionsByIdsAsync(questionIds.ToList());
        return questions.Select(q => new AttemptQuestionDto
        {
            Id = q.Id,
            QuestionText = q.QuestionText,
            Type = q.Type.ToString(),
            Marks = q.Marks,
            NegativeMarks = q.NegativeMarks,
            ImageUrl = q.ImageUrl,
            CodeSnippet = q.CodeSnippet,
            Options = q.Options.Select(o => new AttemptQuestionOptionDto
            {
                Id = o.Id,
                Text = o.Text,
                ImageUrl = o.ImageUrl
            }).ToList()
        }).ToList();
    }
}

public sealed class AttemptEvaluationSourceAdapter : IAttemptEvaluationSource
{
    private readonly ExamAttemptService.Services.MongoDbService _attemptDb;
    private readonly ExamManagementService _examService;
    private readonly QuestionService _questionService;
    private readonly NotificationManagementService _notificationService;

    public AttemptEvaluationSourceAdapter(
        ExamAttemptService.Services.MongoDbService attemptDb,
        ExamManagementService examService,
        QuestionService questionService,
        NotificationManagementService notificationService)
    {
        _attemptDb = attemptDb;
        _examService = examService;
        _questionService = questionService;
        _notificationService = notificationService;
    }

    public async Task<EvaluationInputData?> LoadEvaluationDataAsync(string attemptId)
    {
        var attempt = await _attemptDb.ExamAttempts.Find(a => a.Id == attemptId).FirstOrDefaultAsync();
        if (attempt == null) return null;

        var exam = await _examService.GetExamByIdAsync(attempt.ExamId);
        var questionIds = new HashSet<string>(attempt.AllowedQuestionIds ?? new List<string>(), StringComparer.Ordinal);
        if (exam != null)
        {
            foreach (var qId in exam.QuestionIds) questionIds.Add(qId);
            foreach (var sec in exam.Sections)
            foreach (var qId in sec.QuestionIds) questionIds.Add(qId);
        }

        var questions = await _questionService.GetQuestionsByIdsAsync(questionIds.ToList());

        var answerMap = attempt.Answers.ToDictionary(a => a.QuestionId, StringComparer.Ordinal);
        var savedResponses = await _attemptDb.AttemptResponses
            .Find(r => r.AttemptId == attemptId)
            .ToListAsync();
        foreach (var resp in savedResponses)
        {
            if (!questionIds.Contains(resp.QuestionId)) continue;
            answerMap.TryGetValue(resp.QuestionId, out var prev);
            answerMap[resp.QuestionId] = new Answer
            {
                QuestionId = resp.QuestionId,
                SelectedOption = resp.SelectedOption,
                SelectedOptions = resp.SelectedOptions ?? new List<string>(),
                TextAnswer = resp.TextAnswer,
                CodeAnswer = resp.CodeAnswer,
                AnsweredAt = prev?.AnsweredAt ?? resp.CreatedAt,
                LastModifiedAt = resp.UpdatedAt
            };
        }

        var input = new EvaluationInputData
        {
            AttemptId = attempt.Id,
            ExamId = attempt.ExamId,
            ExamTitle = exam?.Title ?? attempt.ExamId,
            UserId = attempt.StudentId,
            StudentName = attempt.StudentName,
            TotalMarks = exam?.TotalMarks ?? 0,
            PassingMarks = exam?.PassingMarks ?? 0,
            EnableNegativeMarking = exam?.Grading?.EnableNegativeMarking ?? false,
            NegativeMarkingPercentage = exam?.Grading?.NegativeMarkingPercentage ?? 0,
            ShowResultsImmediately = exam?.Settings?.ShowResultsImmediately ?? false,
            Questions = new List<EvaluationQuestionInput>()
        };

        foreach (var q in questions)
        {
            answerMap.TryGetValue(q.Id, out var ans);
            input.Questions.Add(new EvaluationQuestionInput
            {
                QuestionId = q.Id,
                QuestionType = q.Type.ToString(),
                Marks = q.Marks,
                NegativeMarks = q.NegativeMarks,
                CorrectAnswer = q.CorrectAnswer,
                CorrectOptions = q.CorrectOptions ?? new List<string>(),
                SelectedOption = ans?.SelectedOption,
                SelectedOptions = ans?.SelectedOptions ?? new List<string>(),
                TextAnswer = ans?.TextAnswer,
                CodeAnswer = ans?.CodeAnswer
            });
        }

        return input;
    }

    public async Task UpdateEvaluatedAttemptAsync(
        string attemptId,
        double score,
        double percentage,
        bool passed,
        IReadOnlyList<QuestionGrade> breakdown)
    {
        var attempt = await _attemptDb.ExamAttempts.Find(a => a.Id == attemptId).FirstOrDefaultAsync();
        if (attempt == null) return;

        var savedResponses = await _attemptDb.AttemptResponses.Find(r => r.AttemptId == attemptId).ToListAsync();
        if (savedResponses.Count > 0)
        {
            var merged = attempt.Answers.ToDictionary(a => a.QuestionId, StringComparer.Ordinal);
            foreach (var resp in savedResponses)
            {
                merged[resp.QuestionId] = new Answer
                {
                    QuestionId = resp.QuestionId,
                    SelectedOption = resp.SelectedOption,
                    SelectedOptions = resp.SelectedOptions ?? new List<string>(),
                    TextAnswer = resp.TextAnswer,
                    CodeAnswer = resp.CodeAnswer,
                    AnsweredAt = resp.CreatedAt,
                    LastModifiedAt = resp.UpdatedAt
                };
            }
            attempt.Answers = merged.Values.ToList();
        }

        var gradeMap = breakdown.ToDictionary(b => b.QuestionId);
        foreach (var ans in attempt.Answers)
        {
            if (gradeMap.TryGetValue(ans.QuestionId, out var g))
            {
                ans.IsCorrect = g.IsCorrect;
                ans.MarksAwarded = g.Score;
            }
        }

        var update = Builders<ExamAttempt>.Update
            .Set(a => a.Answers, attempt.Answers)
            .Set(a => a.Score, score)
            .Set(a => a.Percentage, percentage)
            .Set(a => a.Result, passed ? "Pass" : "Fail")
            .Set(a => a.Status, AttemptStatus.Evaluated);

        await _attemptDb.ExamAttempts.UpdateOneAsync(a => a.Id == attemptId, update);
    }

    public async Task NotifyResultPublishedAsync(string userId, string examId, double score, double maxScore, bool passed)
    {
        if (string.IsNullOrWhiteSpace(userId)) return;
        var exam = await _examService.GetExamByIdAsync(examId);
        double pct = maxScore > 0 ? (score / maxScore) * 100.0 : 0;
        await _notificationService.SendResultPublishedAsync(userId, exam?.Title ?? examId, pct, passed ? "Pass" : "Fail");
    }
}

public sealed class AttemptSubmittedHandlerAdapter : IAttemptSubmittedHandler
{
    private readonly EvaluationService _evaluationService;

    public AttemptSubmittedHandlerAdapter(EvaluationService evaluationService)
    {
        _evaluationService = evaluationService;
    }

    public async Task OnAttemptSubmittedAsync(string attemptId)
    {
        await _evaluationService.EvaluateAttemptAsync(attemptId);
    }
}

public sealed class AttemptReopenedHandlerAdapter : IAttemptReopenedHandler
{
    private readonly EvaluationService _evaluationService;

    public AttemptReopenedHandlerAdapter(EvaluationService evaluationService)
    {
        _evaluationService = evaluationService;
    }

    public Task OnAttemptReopenedAsync(string attemptId) =>
        _evaluationService.InvalidateResultByAttemptAsync(attemptId);
}

public sealed class ProctoringAttemptSuspenderAdapter : IProctoringAttemptSuspender
{
    private readonly AttemptManagementService _attemptService;

    public ProctoringAttemptSuspenderAdapter(AttemptManagementService attemptService)
    {
        _attemptService = attemptService;
    }

    public Task SuspendAttemptAsync(string attemptId, string reason) =>
        _attemptService.TerminateAttemptAsync(attemptId, $"Proctor suspension: {reason}");
}

public sealed class ProctoringAttemptVerifierAdapter : IProctoringAttemptVerifier
{
    private readonly ExamAttemptService.Services.MongoDbService _attemptDb;

    public ProctoringAttemptVerifierAdapter(ExamAttemptService.Services.MongoDbService attemptDb)
    {
        _attemptDb = attemptDb;
    }

    public async Task<(bool Found, bool IsOwner, bool IsActive, string? ExamId)> VerifyAttemptOwnershipAsync(
        string attemptId,
        string studentId)
    {
        var attempt = await _attemptDb.ExamAttempts
            .Find(a => a.Id == attemptId)
            .FirstOrDefaultAsync();

        if (attempt == null)
            return (false, false, false, null);

        bool isOwner = string.Equals(attempt.StudentId, studentId, StringComparison.Ordinal);
        bool isActive = attempt.Status is AttemptStatus.NotStarted or AttemptStatus.InProgress or AttemptStatus.Paused;
        return (true, isOwner, isActive, attempt.ExamId);
    }
}

public sealed class ProctoringSnapshotStorageAdapter : IProctoringSnapshotStorage
{
    private readonly IStorageService _storageService;
    private readonly MediaTicketService _ticketService;

    public ProctoringSnapshotStorageAdapter(IStorageService storageService, MediaTicketService ticketService)
    {
        _storageService = storageService;
        _ticketService = ticketService;
    }

    public async Task<(string StorageUrl, string? StorageKey)> SaveSnapshotAsync(
        string sessionId,
        string snapshotId,
        byte[] imageBytes,
        string contentType,
        CancellationToken cancellationToken = default)
    {
        string ext = contentType.ToLowerInvariant() switch
        {
            "image/png" => ".png",
            "image/webp" => ".webp",
            _ => ".jpg"
        };

        using var ms = new MemoryStream(imageBytes, writable: false);
        var formFile = new Microsoft.AspNetCore.Http.FormFile(ms, 0, imageBytes.Length, "snapshot", $"{sessionId}_{snapshotId}{ext}")
        {
            Headers = new Microsoft.AspNetCore.Http.HeaderDictionary(),
            ContentType = contentType
        };

        var url = await _storageService.UploadFileAsync(formFile, "proctoring-snapshots");
        return (url, $"{sessionId}/{snapshotId}{ext}");
    }

    public string SignSnapshotUrl(string? rawUrl, string userId)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) || string.IsNullOrWhiteSpace(userId))
            return rawUrl ?? string.Empty;

        return MediaTicketService.TryParseLocalDownloadPath(rawUrl, out _, out _)
            ? _ticketService.CreateSignedStreamUrl(rawUrl, userId, TimeSpan.FromMinutes(15))
            : rawUrl;
    }
}

public sealed class ExamAnalyticsProviderAdapter : IExamAnalyticsProvider
{
    private readonly ExamAttemptService.Services.MongoDbService _attemptDb;
    private readonly ResultService.Services.MongoDbService _resultDb;

    public ExamAnalyticsProviderAdapter(
        ExamAttemptService.Services.MongoDbService attemptDb,
        ResultService.Services.MongoDbService resultDb)
    {
        _attemptDb = attemptDb;
        _resultDb = resultDb;
    }

    public async Task<ExamStatisticsDto> GetExamStatisticsAsync(Exam exam)
    {
        var attempts = await _attemptDb.ExamAttempts.Find(a => a.ExamId == exam.ExamId).ToListAsync();
        var results = await _resultDb.Results.Find(r => r.ExamId == exam.ExamId).ToListAsync();

        int completed = attempts.Count(a => a.Status is AttemptStatus.Submitted or AttemptStatus.Evaluated);
        return new ExamStatisticsDto
        {
            ExamId = exam.ExamId,
            TotalAttempts = attempts.Count,
            TotalCompleted = completed,
            AverageScore = results.Count > 0 ? Math.Round(results.Average(r => r.TotalScore), 2) : 0,
            HighestScore = results.Count > 0 ? Math.Round(results.Max(r => r.TotalScore), 2) : 0,
            LowestScore = results.Count > 0 ? Math.Round(results.Min(r => r.TotalScore), 2) : 0,
            PassRatePercentage = results.Count > 0 ? Math.Round(results.Count(r => r.IsPassed) * 100.0 / results.Count, 2) : 0
        };
    }

    public async Task<PerformanceMetricsDto> GetPerformanceMetricsAsync(Exam exam)
    {
        var attempts = await _attemptDb.ExamAttempts.Find(a => a.ExamId == exam.ExamId && (a.Status == AttemptStatus.Submitted || a.Status == AttemptStatus.Evaluated)).ToListAsync();
        var results = await _resultDb.Results.Find(r => r.ExamId == exam.ExamId).ToListAsync();

        var sectionScores = new Dictionary<string, double>();
        var breakdownByQ = results
            .SelectMany(r => r.Breakdown)
            .GroupBy(b => b.QuestionId)
            .ToDictionary(g => g.Key, g => g.Average(b => b.MaxScore > 0 ? (b.Score / b.MaxScore) * 100.0 : 0));

        foreach (var sec in exam.Sections)
        {
            var secPcts = sec.QuestionIds.Where(breakdownByQ.ContainsKey).Select(id => breakdownByQ[id]).ToList();
            sectionScores[sec.Title] = secPcts.Count > 0 ? Math.Round(secPcts.Average(), 2) : 0;
        }

        double avgMinutes = attempts.Count > 0 ? Math.Round(attempts.Average(a => a.TimeSpentMinutes), 2) : 0;
        var sortedScores = results.Select(r => r.TotalScore).OrderByDescending(s => s).ToList();
        int topThreshold = sortedScores.Count > 0 ? (int)Math.Round(sortedScores[Math.Max(0, (int)Math.Floor(sortedScores.Count * 0.1) - 1)]) : 0;

        return new PerformanceMetricsDto
        {
            AverageScoreBySection = sectionScores,
            AverageCompletionTimeMinutes = avgMinutes,
            TopPercentileThreshold = topThreshold
        };
    }

    public async Task<CompletionStatsDto> GetCompletionStatsAsync(Exam exam)
    {
        var attempts = await _attemptDb.ExamAttempts.Find(a => a.ExamId == exam.ExamId).ToListAsync();
        int total = attempts.Count;
        int completed = attempts.Count(a => a.Status is AttemptStatus.Submitted or AttemptStatus.Evaluated);
        int dropped = attempts.Count(a => a.Status is AttemptStatus.Expired or AttemptStatus.Terminated or AttemptStatus.Invalidated);
        double avgMins = attempts.Where(a => a.Status is AttemptStatus.Submitted or AttemptStatus.Evaluated).Select(a => (double)a.TimeSpentMinutes).DefaultIfEmpty(0).Average();

        int wholeMins = (int)avgMins;
        int remSecs = (int)Math.Round((avgMins - wholeMins) * 60);

        return new CompletionStatsDto
        {
            CompletionRatePercentage = total > 0 ? Math.Round(completed * 100.0 / total, 2) : 0,
            DropoutRatePercentage = total > 0 ? Math.Round(dropped * 100.0 / total, 2) : 0,
            AverageTimeToComplete = $"{wholeMins}m {remSecs}s"
        };
    }

    public async Task<QuestionAnalysisDto> GetQuestionAnalysisAsync(Exam exam)
    {
        var results = await _resultDb.Results.Find(r => r.ExamId == exam.ExamId).ToListAsync();
        var metrics = results
            .SelectMany(r => r.Breakdown)
            .GroupBy(b => b.QuestionId)
            .Select(g =>
            {
                int count = g.Count();
                int correct = g.Count(b => b.IsCorrect);
                return new QuestionMetricDto
                {
                    QuestionId = g.Key,
                    AttemptCount = count,
                    CorrectCount = correct,
                    SuccessRatePercentage = count > 0 ? Math.Round(correct * 100.0 / count, 2) : 0
                };
            })
            .ToList();

        return new QuestionAnalysisDto
        {
            ToughestQuestions = metrics.OrderBy(m => m.SuccessRatePercentage).Take(5).ToList(),
            EasiestQuestions = metrics.OrderByDescending(m => m.SuccessRatePercentage).Take(5).ToList()
        };
    }
}

public sealed class PlatformMediaSignerAdapter : ICourseMediaSigner, IVideoMediaSigner
{
    private readonly MediaTicketService _ticketService;

    public PlatformMediaSignerAdapter(MediaTicketService ticketService)
    {
        _ticketService = ticketService;
    }

    public string SignMediaUrl(string rawUrl, string userId) =>
        _ticketService.CreateSignedStreamUrl(rawUrl, userId);

    public bool IsLocalPlatformMedia(string rawUrl) =>
        MediaTicketService.TryParseLocalDownloadPath(rawUrl, out _, out _);
}

public sealed class ExamQuestionAutomationAdapter : IExamQuestionAutomation
{
    private readonly QuestionService _questionService;

    public ExamQuestionAutomationAdapter(QuestionService questionService)
    {
        _questionService = questionService;
    }

    public (byte[] Bytes, string ContentType, string FileName) GenerateExamSectionCsvTemplate() =>
        QuestionService.GenerateExamSectionCsvTemplate();

    public async Task BindExclusiveQuestionsAsync(IEnumerable<string> questionIds, string examId) =>
        await _questionService.BindExamExclusiveQuestionsAsync(questionIds, examId);

    public async Task<ExamCsvImportResponse> ImportExamCsvAsync(
        string csvContent,
        string createdBy,
        string? examId,
        string? targetSectionTitle,
        bool dryRun,
        bool skipInvalidRows)
    {
        var (result, sections) = await _questionService.ImportExamQuestionsFromCsvAsync(
            csvContent, createdBy, examId, targetSectionTitle, dryRun, skipInvalidRows);

        return new ExamCsvImportResponse
        {
            Message = result.Message,
            DryRun = result.DryRun,
            TotalRows = result.TotalRows,
            ImportedCount = result.ImportedCount,
            FailedCount = result.FailedCount,
            Errors = result.Errors.Select(e => new ExamCsvErrorDto
            {
                RowNumber = e.RowNumber,
                QuestionPreview = e.QuestionPreview,
                Error = e.Error
            }).ToList(),
            Sections = sections.Select(s => new ExamCsvImportedSectionDto
            {
                SectionTitle = s.SectionTitle,
                QuestionCount = s.Questions.Count,
                TotalMarks = s.Questions.Sum(q => q.Marks),
                QuestionIds = s.Questions.Select(q => q.Id).ToList(),
                Questions = s.Questions.Select(q => (object)QuestionService.ToQuestionDto(q)).ToList()
            }).ToList()
        };
    }

    public async Task<AutoGenerateExamQuestionsResponse> SelectRandomBankQuestionsAsync(AutoGenerateExamQuestionsRequest request)
    {
        var bankRules = request.Rules.Select(r => new QuestionBankService.Models.RandomBankQuestionRule
        {
            SectionTitle = r.SectionTitle,
            Category = r.Category,
            Subject = r.Subject,
            Topic = r.Topic,
            Difficulty = r.Difficulty,
            QuestionType = r.QuestionType,
            Count = r.Count
        }).ToList();

        var result = await _questionService.SelectRandomBankQuestionsAsync(
            bankRules, request.OnlyPublished, request.AllowPartial);

        var mappedSections = result.Sections.Select(s => new AutoGeneratedSectionDto
        {
            SectionTitle = s.SectionTitle,
            RequestedCount = s.RequestedCount,
            SelectedCount = s.Questions.Count,
            TotalMarks = s.Questions.Sum(q => q.Marks),
            QuestionIds = s.Questions.Select(q => q.Id).ToList(),
            Questions = s.Questions.Select(q => (object)QuestionService.ToQuestionDto(q)).ToList()
        }).ToList();

        return new AutoGenerateExamQuestionsResponse
        {
            Success = result.Success,
            Message = result.Message,
            TotalQuestions = mappedSections.Sum(s => s.SelectedCount),
            TotalMarks = mappedSections.Sum(s => s.TotalMarks),
            Sections = mappedSections
        };
    }
}

public sealed class AuthReferralRewardAdapter : IReferralRewardHandler
{
    private readonly WalletManager _walletManager;

    public AuthReferralRewardAdapter(WalletManager walletManager)
    {
        _walletManager = walletManager;
    }

    public Task<(bool Success, string Message)> CreditReferralPairAsync(
        string referrerUserId,
        string referrerName,
        string referredUserId,
        string referredName,
        string referredEmail,
        string referralCode) =>
        _walletManager.CreditReferralBonusPairAsync(
            referrerUserId,
            referrerName,
            referredUserId,
            referredName,
            referredEmail,
            referralCode);
}

public sealed class WalletReferralServiceAdapter : IWalletReferralService
{
    private readonly AuthenticationService _authService;

    public WalletReferralServiceAdapter(AuthenticationService authService)
    {
        _authService = authService;
    }

    public Task<(string ReferralCode, bool CanApplyReferralCode, string? ReferredByCode, bool ReferralRewarded)> GetReferralStatusAsync(string userId) =>
        _authService.GetUserReferralStatusAsync(userId);

    public Task<(bool Success, string Message, string? AppliedCode)> ApplyReferralCodeAsync(string userId, string referralCode) =>
        _authService.ApplyReferralCodeAsync(userId, referralCode);
}

public sealed class ExamPurchaseCatalogAdapter : IExamPurchaseCatalog
{
    private readonly ExamManagementService _examService;
    private readonly ExamSeriesManagementService _seriesService;

    public ExamPurchaseCatalogAdapter(
        ExamManagementService examService,
        ExamSeriesManagementService seriesService)
    {
        _examService = examService;
        _seriesService = seriesService;
    }

    public async Task<PurchaseableExamInfo?> GetExamInfoAsync(string examId)
    {
        var exam = await _examService.GetExamByIdAsync(examId);
        if (exam == null) return null;

        return new PurchaseableExamInfo
        {
            ExamId = exam.ExamId,
            Title = exam.Title,
            Price = exam.Price,
            DiscountPrice = exam.DiscountPrice,
            IsOpenForPurchase = exam.Status is ExamStatus.Published or ExamStatus.Scheduled or ExamStatus.Active,
            BlockedStudents = exam.BlockedStudents ?? new List<string>()
        };
    }

    public async Task<PurchaseableSeriesInfo?> GetSeriesInfoAsync(string seriesId)
    {
        var series = await _seriesService.GetSeriesByIdAsync(seriesId);
        if (series == null) return null;

        return new PurchaseableSeriesInfo
        {
            SeriesId = series.SeriesId,
            Title = series.Title,
            Price = series.Price,
            DiscountPrice = series.DiscountPrice,
            ExamIds = series.ExamIds ?? new List<string>()
        };
    }

    public async Task<HashSet<string>> GetSeriesExamIdsAsync(IEnumerable<string> seriesIds)
    {
        var allIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var seriesId in seriesIds.Distinct())
        {
            var series = await _seriesService.GetSeriesByIdAsync(seriesId);
            if (series?.ExamIds == null) continue;
            foreach (var examId in series.ExamIds)
            {
                if (!string.IsNullOrWhiteSpace(examId))
                    allIds.Add(examId);
            }
        }
        return allIds;
    }
}

public sealed class WalletPaymentPortAdapter : IWalletPaymentPort
{
    private readonly WalletManager _walletManager;

    public WalletPaymentPortAdapter(WalletManager walletManager)
    {
        _walletManager = walletManager;
    }

    public Task<(bool Success, string Message)> DebitAsync(
        string userId,
        decimal amount,
        string idempotencyKey,
        string referenceId,
        string sourceService,
        string? description = null) =>
        _walletManager.DebitAsync(userId, amount, idempotencyKey, referenceId, sourceService, description);

    public Task<(bool Success, string Message)> CreditRefundAsync(
        string userId,
        decimal amount,
        string idempotencyKey,
        string referenceId,
        string description) =>
        _walletManager.CreditAsync(userId, amount, idempotencyKey, referenceId, description, "EnrollmentCompensation");
}

public sealed class CoursePurchaseCatalogAdapter : ICoursePurchaseCatalog
{
    private readonly CourseService.Services.CourseManagementService _courseService;

    public CoursePurchaseCatalogAdapter(CourseService.Services.CourseManagementService courseService)
    {
        _courseService = courseService;
    }

    public async Task<PurchaseableCourseInfo?> GetCourseInfoAsync(string courseId)
    {
        var course = await _courseService.GetCourseByIdAsync(courseId);
        if (course == null) return null;

        return new PurchaseableCourseInfo
        {
            CourseId = course.CourseId,
            Title = course.Title,
            CoursePrice = course.CoursePrice,
            DiscountCoursePrice = course.DiscountCoursePrice,
            IsPublished = course.Status == CourseService.Models.V1.CourseStatus.Published,
            CreatedBy = course.CreatedBy,
            InstructorIds = course.InstructorIds ?? new List<string>()
        };
    }

    public Task<bool> IncrementEnrollmentCountAsync(string courseId) =>
        _courseService.IncrementEnrollmentCountAsync(courseId);
}

public sealed class CourseEnrollmentLookupAdapter : ICourseEnrollmentLookup
{
    private readonly EnrollmentManager _enrollmentManager;

    public CourseEnrollmentLookupAdapter(EnrollmentManager enrollmentManager)
    {
        _enrollmentManager = enrollmentManager;
    }

    public Task<bool> IsUserEnrolledAsync(string userId, string courseId) =>
        _enrollmentManager.IsCourseEnrolledAsync(userId, courseId);

    public Task<List<string>> GetEnrolledCourseIdsAsync(string userId) =>
        _enrollmentManager.GetEnrolledCourseIdsAsync(userId);
}

public sealed class VideoCoursePaymentAdapter : IVideoCoursePaymentHandler
{
    private readonly WalletManager _walletManager;

    public VideoCoursePaymentAdapter(WalletManager walletManager)
    {
        _walletManager = walletManager;
    }

    public Task<(bool Success, string Message)> DebitForVideoCourseAsync(
        string userId, string courseId, string courseTitle, decimal price) =>
        _walletManager.DebitAsync(
            userId,
            price,
            $"VCS_BUY_{userId}_{courseId}",
            courseId,
            "VideoCoursePurchase",
            $"Purchased video course: {courseTitle}");
}

public sealed class NotificationRecipientDirectoryAdapter : INotificationRecipientDirectory
{
    private readonly AuthService.Services.MongoDbService _authDb;

    public NotificationRecipientDirectoryAdapter(AuthService.Services.MongoDbService authDb)
    {
        _authDb = authDb;
    }

    public async Task<NotificationRecipientInfo?> ResolveByUserIdAsync(string userId, CancellationToken cancellationToken = default)
    {
        var user = await _authDb.Users
            .Find(u => (u.UserId == userId || u.Id == userId) && !u.IsDeleted)
            .Project(u => new { u.UserId, u.Id, u.Email, u.Role, u.IsDeleted })
            .FirstOrDefaultAsync(cancellationToken);

        if (user == null)
            return null;

        var canonicalId = !string.IsNullOrWhiteSpace(user.UserId) ? user.UserId : user.Id;
        return new NotificationRecipientInfo(canonicalId, user.Email, user.Role.ToString(), user.IsDeleted);
    }

    public async Task<IReadOnlyList<NotificationRecipientInfo>> ResolveByRoleAsync(string role, CancellationToken cancellationToken = default)
    {
        if (!Enum.TryParse<AuthService.Models.UserRole>(role, true, out var parsedRole))
            return Array.Empty<NotificationRecipientInfo>();

        var users = await _authDb.Users
            .Find(u => u.Role == parsedRole && !u.IsDeleted)
            .Project(u => new { u.UserId, u.Id, u.Email, u.Role, u.IsDeleted })
            .ToListAsync(cancellationToken);

        return users
            .Select(u => new NotificationRecipientInfo(
                !string.IsNullOrWhiteSpace(u.UserId) ? u.UserId : u.Id,
                u.Email,
                u.Role.ToString(),
                u.IsDeleted))
            .Where(r => !string.IsNullOrWhiteSpace(r.UserId))
            .ToList();
    }
}
