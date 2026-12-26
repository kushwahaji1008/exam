using AuthService.Services;
using CourseService.Services;
using EnrollmentService.Services;
using ExamAttemptService.Models;
using ExamAttemptService.Services;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Common;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using ExamService.Controllers.V1;
using ExamService.Models;
using ExamService.Services;
using Microsoft.EntityFrameworkCore;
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
        return questions.Select(q => (object)QuestionService.ToQuestionDto(q)).ToList();
    }

    public async Task<List<object>> ResolveQuestionsForExamAsync(string examId, IReadOnlyList<string> orderedQuestionIds)
    {
        var questions = await _questionService.GetQuestionsByIdsAsync(orderedQuestionIds.ToList());
        var byId = questions.ToDictionary(q => q.Id, StringComparer.Ordinal);
        var result = new List<object>(orderedQuestionIds.Count);
        for (int i = 0; i < orderedQuestionIds.Count; i++)
        {
            if (!byId.TryGetValue(orderedQuestionIds[i], out var q)) continue;
            var displayQId = ExamDisplayIdHelper.FormatQuestionDisplayId(examId, i + 1);
            result.Add(new
            {
                q.Id,
                displayQuestionId = displayQId,
                q.QuestionText,
                q.Type,
                options = q.Options.Select((o, optIdx) => new
                {
                    o.Id,
                    displayId = ExamDisplayIdHelper.FormatOptionDisplayId(displayQId, optIdx + 1),
                    o.Text,
                    o.ImageUrl
                }).ToList(),
                q.DifficultyId,
                q.CategoryId,
                q.SubjectId,
                q.TopicId,
                q.Tags,
                q.ImageUrl,
                q.CodeSnippet,
                q.Status,
                q.Version,
                q.IsExamExclusive,
                q.ExclusiveExamId,
                q.CreatedAt
            });
        }
        return result;
    }

    public async Task<List<ExamQuestionDetailDto>> ResolveQuestionDetailsAsync(IReadOnlyList<string> questionIds)
    {
        var questions = await _questionService.GetQuestionsByIdsAsync(questionIds.ToList());
        var byId = questions.ToDictionary(q => q.Id, StringComparer.Ordinal);
        return questionIds
            .Where(byId.ContainsKey)
            .Distinct(StringComparer.Ordinal)
            .Select(id => byId[id])
            .Select(q => new ExamQuestionDetailDto(
                q.Id,
                q.QuestionText,
                q.Type.ToString(),
                q.Options.Select(o => new ExamQuestionOptionDetail(o.Id, o.Text)).ToList()))
            .ToList();
    }
}

public sealed class AttemptExamProviderAdapter : IAttemptExamProvider
{
    private readonly ExamManagementService _examService;
    private readonly QuestionService _questionService;
    private readonly EnrollmentManager _enrollmentManager;
    private readonly IDbContextFactory<PlatformRelationalDbContext> _relationalDbFactory;

    public AttemptExamProviderAdapter(
        ExamManagementService examService,
        QuestionService questionService,
        EnrollmentManager enrollmentManager,
        IDbContextFactory<PlatformRelationalDbContext> relationalDbFactory)
    {
        _examService = examService;
        _questionService = questionService;
        _enrollmentManager = enrollmentManager;
        _relationalDbFactory = relationalDbFactory;
    }

    public async Task<string> GetStudentPreferredLanguageAsync(string studentId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(studentId)) return "en";
        await using var db = await _relationalDbFactory.CreateDbContextAsync(ct);
        var lang = await db.UserDirectory
            .AsNoTracking()
            .Where(u => u.UserId == studentId)
            .Select(u => u.PreferredExamLanguage)
            .FirstOrDefaultAsync(ct);
        return ExamPlatform.BuildingBlocks.Common.LanguageNormalizer.Normalize(lang);
    }

    public async Task<AttemptExamMetadata?> GetExamMetadataAsync(string examId)
    {
        var exam = await _examService.GetExamByIdAsync(examId);
        if (exam == null) return null;

        var questionIds = ExamDisplayIdHelper.BuildOrderedQuestionIds(
            exam.Sections.Select(s => (s.OrderIndex, (IEnumerable<string>)s.QuestionIds)),
            exam.QuestionIds);

        return new AttemptExamMetadata
        {
            ExamId = exam.ExamId,
            DurationMinutes = exam.DurationMinutes,
            Status = exam.Status.ToString(),
            ScheduledStartTime = exam.ScheduledStartTime,
            ScheduledEndTime = exam.ScheduledEndTime,
            QuestionIds = questionIds,
            Sections = exam.Sections
                .OrderBy(s => s.OrderIndex)
                .Select(s => new AttemptExamSectionMetadata
                {
                    Id = s.Id,
                    Title = s.Title,
                    OrderIndex = s.OrderIndex,
                    MarksPerQuestion = s.MarksPerQuestion > 0 ? s.MarksPerQuestion : Math.Max(1.0, exam.DefaultMarksPerQuestion),
                    NegativeMarksPerQuestion = Math.Max(0, s.NegativeMarksPerQuestion),
                    QuestionIds = s.QuestionIds.ToList()
                })
                .ToList(),
            AllowedStudents = exam.AllowedStudents ?? new List<string>(),
            BlockedStudents = exam.BlockedStudents ?? new List<string>(),
            RandomizeQuestions = exam.Settings?.RandomizeQuestions ?? false,
            EnableAutoSubmit = exam.Settings?.EnableAutoSubmit ?? true,
            GracePeriodMinutes = exam.Settings?.GracePeriodMinutes ?? 0,
            EffectivePrice = 0m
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
        return questions.Select(q =>
        {
            QuestionService.NormalizeBilingualQuestion(q);
            return new AttemptQuestionDto
            {
                Id = q.Id,
                QuestionText = q.QuestionText,
                QuestionTextHi = q.QuestionTextHi,
                Instructions = q.Instructions,
                InstructionsHi = q.InstructionsHi,
                AvailableLanguages = QuestionService.GetAvailableLanguages(q),
                Type = q.Type.ToString(),
                Marks = 1.0,
                NegativeMarks = 0.0,
                ImageUrl = q.ImageUrl,
                CodeSnippet = q.CodeSnippet,
                AssertionText = q.AssertionText,
                AssertionTextHi = q.AssertionTextHi,
                ReasonText = q.ReasonText,
                ReasonTextHi = q.ReasonTextHi,
                NumericalUnit = q.NumericalUnit,
                PassageText = q.PassageText,
                PassageTextHi = q.PassageTextHi,
                MatchPairs = q.MatchPairs?.Select(p => new AttemptMatchPairDto
                {
                    Id = p.Id,
                    LeftText = p.LeftText,
                    RightText = p.RightText,
                    LeftTextHi = p.LeftTextHi,
                    RightTextHi = p.RightTextHi
                }).ToList(),
                Options = q.Options.Select(o => new AttemptQuestionOptionDto
                {
                    Id = o.Id,
                    Text = o.Text,
                    TextHi = o.TextHi,
                    ImageUrl = o.ImageUrl
                }).ToList()
            };
        }).ToList();
    }

    public async Task<List<AttemptQuestionDto>> GetSanitizedQuestionsForExamAsync(string examId, IReadOnlyList<string> questionIds)
    {
        var exam = await _examService.GetExamByIdAsync(examId);
        var sectionLookup = new Dictionary<string, (string SectionId, string SectionTitle, double Marks, double NegMarks)>(StringComparer.Ordinal);
        double defaultMarks = exam?.DefaultMarksPerQuestion > 0 ? exam.DefaultMarksPerQuestion : 1.0;
        double defaultNeg = Math.Max(0, exam?.DefaultNegativeMarksPerQuestion ?? 0.0);

        if (exam != null)
        {
            foreach (var sec in exam.Sections.OrderBy(s => s.OrderIndex))
            {
                double mpq = sec.MarksPerQuestion > 0 ? sec.MarksPerQuestion : defaultMarks;
                double nmpq = Math.Max(0, sec.NegativeMarksPerQuestion);
                foreach (var qId in sec.QuestionIds)
                {
                    if (!string.IsNullOrWhiteSpace(qId) && !sectionLookup.ContainsKey(qId))
                        sectionLookup[qId] = (sec.Id, sec.Title, mpq, nmpq);
                }
            }
        }

        var displayIdMap = exam != null
            ? ExamDisplayIdHelper.BuildQuestionDisplayIdMap(
                exam.ExamId,
                exam.Sections.Select(s => (s.OrderIndex, (IEnumerable<string>)s.QuestionIds)),
                exam.QuestionIds)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        int fallbackIdx = 1;

        var questions = await _questionService.GetQuestionsByIdsAsync(questionIds.ToList());
        return questions.Select(q =>
        {
            QuestionService.NormalizeBilingualQuestion(q);
            var hasSec = sectionLookup.TryGetValue(q.Id, out var sec);
            var displayQId = displayIdMap.TryGetValue(q.Id, out var mappedId)
                ? mappedId
                : ExamDisplayIdHelper.FormatQuestionDisplayId(exam?.ExamId ?? examId, fallbackIdx++);
            return new AttemptQuestionDto
            {
                Id = q.Id,
                DisplayQuestionId = displayQId,
                QuestionText = q.QuestionText,
                QuestionTextHi = q.QuestionTextHi,
                Instructions = q.Instructions,
                InstructionsHi = q.InstructionsHi,
                AvailableLanguages = QuestionService.GetAvailableLanguages(q),
                Type = q.Type.ToString(),
                SectionId = hasSec ? sec.SectionId : "general",
                SectionTitle = hasSec ? sec.SectionTitle : "General",
                Marks = hasSec ? sec.Marks : defaultMarks,
                NegativeMarks = hasSec ? sec.NegMarks : defaultNeg,
                ImageUrl = q.ImageUrl,
                CodeSnippet = q.CodeSnippet,
                AssertionText = q.AssertionText,
                AssertionTextHi = q.AssertionTextHi,
                ReasonText = q.ReasonText,
                ReasonTextHi = q.ReasonTextHi,
                NumericalUnit = q.NumericalUnit,
                PassageText = q.PassageText,
                PassageTextHi = q.PassageTextHi,
                MatchPairs = q.MatchPairs?.Select(p => new AttemptMatchPairDto
                {
                    Id = p.Id,
                    LeftText = p.LeftText,
                    RightText = p.RightText,
                    LeftTextHi = p.LeftTextHi,
                    RightTextHi = p.RightTextHi
                }).ToList(),
                Options = q.Options.Select((o, optIdx) => new AttemptQuestionOptionDto
                {
                    Id = o.Id,
                    DisplayId = ExamDisplayIdHelper.FormatOptionDisplayId(displayQId, optIdx + 1),
                    Text = o.Text,
                    TextHi = o.TextHi,
                    ImageUrl = o.ImageUrl
                }).ToList()
            };
        }).ToList();
    }
}

public sealed class AttemptEvaluationSourceAdapter : IAttemptEvaluationSource
{
    private readonly ExamAttemptService.Services.MongoDbService _attemptDb;
    private readonly ExamManagementService _examService;
    private readonly QuestionService _questionService;
    private readonly NotificationManagementService _notificationService;
    private readonly IDbContextFactory<PlatformRelationalDbContext> _relationalDbFactory;

    public AttemptEvaluationSourceAdapter(
        ExamAttemptService.Services.MongoDbService attemptDb,
        ExamManagementService examService,
        QuestionService questionService,
        NotificationManagementService notificationService,
        IDbContextFactory<PlatformRelationalDbContext> relationalDbFactory)
    {
        _attemptDb = attemptDb;
        _examService = examService;
        _questionService = questionService;
        _notificationService = notificationService;
        _relationalDbFactory = relationalDbFactory;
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

        var orderedIds = (attempt.AllowedQuestionIds != null && attempt.AllowedQuestionIds.Count > 0
            ? attempt.AllowedQuestionIds
            : questionIds.ToList());
        var questions = await _questionService.GetQuestionsByIdsAsync(orderedIds);
        var qById = questions.ToDictionary(q => q.Id, StringComparer.Ordinal);
        var orderedQuestions = orderedIds.Where(qById.ContainsKey).Select(id => qById[id])
            .Concat(questions.Where(q => !orderedIds.Contains(q.Id)))
            .ToList();

        var subjectIds = orderedQuestions.Where(q => !string.IsNullOrWhiteSpace(q.SubjectId)).Select(q => q.SubjectId!).Distinct().ToList();
        var allSubjects = await _questionService.GetSubjectsAsync();
        var subjectNames = allSubjects
            .Where(s => subjectIds.Contains(s.Id))
            .Select(s => s.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var subjectSummary = subjectNames.Count > 0 ? string.Join(", ", subjectNames) : (exam?.Title ?? "General");

        string rollNumber = $"REG-{attempt.StudentId}";
        string fullName = attempt.StudentName;
        await using (var db = await _relationalDbFactory.CreateDbContextAsync())
        {
            var userMeta = await db.UserDirectory
                .AsNoTracking()
                .Where(u => u.UserId == attempt.StudentId)
                .Select(u => new { u.FullName, u.RollNumber })
                .FirstOrDefaultAsync();
            if (userMeta != null)
            {
                if (!string.IsNullOrWhiteSpace(userMeta.RollNumber)) rollNumber = userMeta.RollNumber;
                if (string.IsNullOrWhiteSpace(fullName) && !string.IsNullOrWhiteSpace(userMeta.FullName)) fullName = userMeta.FullName;
            }
        }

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

        var sectionMap = new Dictionary<string, (string SectionId, string SectionTitle, int OrderIndex, double Marks, double NegativeMarks)>(StringComparer.Ordinal);
        double defaultMarks = exam?.DefaultMarksPerQuestion > 0 ? exam.DefaultMarksPerQuestion : 1.0;
        double defaultNeg = Math.Max(0, exam?.DefaultNegativeMarksPerQuestion ?? 0.0);

        if (exam != null)
        {
            foreach (var sec in exam.Sections.OrderBy(s => s.OrderIndex))
            {
                double mpq = sec.MarksPerQuestion > 0 ? sec.MarksPerQuestion : defaultMarks;
                double nmpq = Math.Max(0, sec.NegativeMarksPerQuestion);
                foreach (var qId in sec.QuestionIds)
                {
                    if (!string.IsNullOrWhiteSpace(qId) && !sectionMap.ContainsKey(qId))
                        sectionMap[qId] = (sec.Id, sec.Title, sec.OrderIndex, mpq, nmpq);
                }
            }
        }

        var answerKeyMap = (exam?.AnswerKey ?? new List<ExamAnswerKeyItem>())
            .ToDictionary(k => k.QuestionId, StringComparer.Ordinal);

        bool anySectionNegative = (exam?.Sections?.Any(s => s.NegativeMarksPerQuestion > 0) ?? false)
            || defaultNeg > 0;

        var input = new EvaluationInputData
        {
            AttemptId = attempt.Id,
            ExamId = attempt.ExamId,
            ExamTitle = exam?.Title ?? attempt.ExamId,
            CourseId = exam?.CourseId,
            ExamSeriesId = exam?.ExamSeriesId,
            SubjectName = subjectSummary,
            ExamDateUtc = attempt.StartedAt,
            UserId = attempt.StudentId,
            StudentName = fullName,
            RollNumber = rollNumber,
            DefaultLanguage = ExamPlatform.BuildingBlocks.Common.LanguageNormalizer.Normalize(attempt.DefaultLanguage),
            TotalMarks = exam?.TotalMarks ?? 0,
            PassingMarks = exam?.PassingMarks ?? 0,
            HasExplicitPassingMarks = (exam?.PassingMarks ?? 0) > 0,
            EnableNegativeMarking = (exam?.Grading?.EnableNegativeMarking ?? false) || anySectionNegative,
            NegativeMarkingPercentage = exam?.Grading?.NegativeMarkingPercentage ?? 0,
            ShowResultsImmediately = exam?.Settings?.ShowResultsImmediately ?? false,
            IsAnswerKeyUploaded = (exam?.AnswerKey?.Count ?? 0) > 0,
            Questions = new List<EvaluationQuestionInput>()
        };

        var displayIdMap = ExamDisplayIdHelper.BuildQuestionDisplayIdMap(
            exam?.ExamId ?? attempt.ExamId,
            exam?.Sections.Select(s => (s.OrderIndex, (IEnumerable<string>)s.QuestionIds)),
            exam?.QuestionIds ?? attempt.AllowedQuestionIds);
        int evalFallbackIdx = 1;
        var langPrefs = attempt.QuestionLanguagePreferences ?? new Dictionary<string, string>();

        foreach (var q in orderedQuestions)
        {
            QuestionService.NormalizeBilingualQuestion(q);
            answerMap.TryGetValue(q.Id, out var ans);
            answerKeyMap.TryGetValue(q.Id, out var keyEntry);
            bool hasSec = sectionMap.TryGetValue(q.Id, out var sec);
            var displayQId = displayIdMap.TryGetValue(q.Id, out var mapped)
                ? mapped
                : ExamDisplayIdHelper.FormatQuestionDisplayId(exam?.ExamId ?? attempt.ExamId, evalFallbackIdx++);

            var qLang = langPrefs.TryGetValue(q.Id, out var chosen)
                ? ExamPlatform.BuildingBlocks.Common.LanguageNormalizer.Normalize(chosen, input.DefaultLanguage)
                : input.DefaultLanguage;

            input.Questions.Add(new EvaluationQuestionInput
            {
                QuestionId = q.Id,
                DisplayQuestionId = displayQId,
                SectionId = hasSec ? sec.SectionId : "general",
                SectionTitle = hasSec ? sec.SectionTitle : "General",
                SectionOrderIndex = hasSec ? sec.OrderIndex : 999,
                QuestionType = q.Type.ToString(),
                Marks = hasSec ? sec.Marks : defaultMarks,
                NegativeMarks = hasSec ? sec.NegativeMarks : defaultNeg,
                SelectedLanguage = qLang,
                AvailableLanguages = QuestionService.GetAvailableLanguages(q),
                QuestionText = q.QuestionText,
                QuestionTextHi = q.QuestionTextHi,
                Instructions = q.Instructions,
                InstructionsHi = q.InstructionsHi,
                PassageText = q.PassageText,
                PassageTextHi = q.PassageTextHi,
                AssertionText = q.AssertionText,
                AssertionTextHi = q.AssertionTextHi,
                ReasonText = q.ReasonText,
                ReasonTextHi = q.ReasonTextHi,
                Explanation = q.Explanation,
                ExplanationHi = q.ExplanationHi,
                Options = (q.Options ?? new List<QuestionBankService.Models.QuestionOption>())
                    .Select((o, idx) => new EvaluationOptionInput
                    {
                        Id = o.Id,
                        Label = ((char)('A' + Math.Min(idx, 25))).ToString(),
                        Text = o.Text,
                        TextHi = o.TextHi
                    }).ToList(),
                CorrectAnswer = keyEntry?.CorrectAnswer,
                CorrectOptions = keyEntry?.CorrectOptions ?? new List<string>(),
                SelectedOption = ans?.SelectedOption,
                SelectedOptions = ans?.SelectedOptions ?? new List<string>(),
                TextAnswer = ans?.TextAnswer,
                CodeAnswer = ans?.CodeAnswer,
                SubjectId = q.SubjectId,
                TopicId = q.TopicId,
                ChapterId = q.ChapterId,
                TimeSpentSeconds = attempt.QuestionTimeSpentSeconds != null &&
                                   attempt.QuestionTimeSpentSeconds.TryGetValue(q.Id, out var secSpent)
                    ? Math.Max(0, secSpent)
                    : 0
            });
        }

        return input;
    }

    public async Task<List<string>> GetEvaluableAttemptIdsForExamAsync(string examId, CancellationToken cancellationToken = default)
    {
        return await _attemptDb.ExamAttempts
            .Find(a => a.ExamId == examId &&
                       (a.Status == AttemptStatus.Submitted ||
                        a.Status == AttemptStatus.Expired ||
                        a.Status == AttemptStatus.Evaluated))
            .Project(a => a.Id)
            .ToListAsync(cancellationToken);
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
                TotalMarks = s.Questions.Count,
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

        var mappedSections = result.Sections.Select((s, idx) =>
        {
            var matchedRule = idx < request.Rules.Count ? request.Rules[idx] : null;
            double mpq = matchedRule != null && matchedRule.MarksPerQuestion > 0 ? matchedRule.MarksPerQuestion : 1.0;
            double nmpq = matchedRule != null ? Math.Max(0, matchedRule.NegativeMarksPerQuestion) : 0.0;
            return new AutoGeneratedSectionDto
            {
                SectionTitle = s.SectionTitle,
                RequestedCount = s.RequestedCount,
                SelectedCount = s.Questions.Count,
                MarksPerQuestion = mpq,
                NegativeMarksPerQuestion = nmpq,
                TotalMarks = Math.Round(s.Questions.Count * mpq, 2, MidpointRounding.AwayFromZero),
                QuestionIds = s.Questions.Select(q => q.Id).ToList(),
                Questions = s.Questions.Select(q => (object)QuestionService.ToQuestionDto(q)).ToList()
            };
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

        var containing = await _seriesService.GetContainingSeriesAsync(exam.ExamId);
        return new PurchaseableExamInfo
        {
            ExamId = exam.ExamId,
            CourseId = exam.CourseId ?? string.Empty,
            Title = exam.Title,
            IsOpenForPurchase = exam.Status is ExamStatus.Published or ExamStatus.Scheduled or ExamStatus.Active,
            IsFreePreview = exam.IsFreePreview,
            BlockedStudents = exam.BlockedStudents ?? new List<string>(),
            ContainingSeries = containing.Select(s => new PurchaseableSeriesSummary
            {
                SeriesId = s.SeriesId,
                Title = s.Title,
                Price = s.Price,
                DiscountPrice = s.DiscountPrice,
                IsPublished = s.IsPublished
            }).ToList()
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
            IsArchived = series.IsArchived,
            MaxEnrollments = series.MaxEnrollments,
            AccessStartUtc = series.AccessStartUtc,
            AccessEndUtc = series.AccessEndUtc,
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

public sealed class CoursePracticeQuestionAdapter : ICoursePracticeQuestionPort
{
    private readonly QuestionService _questionService;

    public CoursePracticeQuestionAdapter(QuestionService questionService)
    {
        _questionService = questionService;
    }

    public Task<PracticeBankCatalogDto> GetPracticeBankCatalogAsync(CancellationToken ct = default) =>
        GetPracticeBankCatalogAsync(null, null, ct);

    public async Task<PracticeBankCatalogDto> GetPracticeBankCatalogAsync(
        IEnumerable<string>? allowedCategoryIds,
        IEnumerable<string>? allowedSubjectIds,
        CancellationToken ct = default)
    {
        var (subjects, topics, subCounts, topCounts, total) =
            await _questionService.GetPracticeBankMetadataAsync(allowedCategoryIds, allowedSubjectIds, ct);

        var subjectList = subjects
            .Select(s => new PracticeSubjectInfo(s.Id, s.Name, s.CategoryId, subCounts.GetValueOrDefault(s.Id)))
            .Where(s => s.QuestionCount > 0)
            .OrderBy(s => s.Name)
            .ToList();

        var topicList = topics
            .Select(t => new PracticeTopicInfo(t.Id, t.Name, t.SubjectId, topCounts.GetValueOrDefault(t.Id)))
            .Where(t => t.QuestionCount > 0)
            .OrderBy(t => t.Name)
            .ToList();

        return new PracticeBankCatalogDto(total, subjectList, topicList);
    }

    public Task<List<PracticeSourceQuestion>> SelectPracticeQuestionsAsync(
        string? subjectId,
        string? topicId,
        string? difficultyId,
        int count,
        CancellationToken ct = default) =>
        SelectPracticeQuestionsAsync(
            null,
            null,
            string.IsNullOrWhiteSpace(subjectId) ? null : new[] { subjectId },
            string.IsNullOrWhiteSpace(topicId) ? null : new[] { topicId },
            difficultyId,
            count,
            ct);

    public async Task<List<PracticeSourceQuestion>> SelectPracticeQuestionsAsync(
        IEnumerable<string>? allowedCategoryIds,
        IEnumerable<string>? allowedSubjectIds,
        IEnumerable<string>? subjectIds,
        IEnumerable<string>? topicIds,
        string? difficultyId,
        int count,
        CancellationToken ct = default)
    {
        var selected = await _questionService.SelectPracticeQuestionsWithAnswersAsync(
            allowedCategoryIds,
            allowedSubjectIds,
            subjectIds,
            topicIds,
            difficultyId,
            count,
            ct);

        return selected.Select(MapCoursePracticeSource).ToList();
    }

    public async Task<List<PracticeSourceQuestion>> GetQuestionsByIdsAsync(
        IEnumerable<string> questionIds,
        CancellationToken ct = default)
    {
        var list = await _questionService.SelectQuestionsByIdsWithAnswersAsync(questionIds, ct);
        return list.Select(MapCoursePracticeSource).ToList();
    }

    public async Task<List<PracticeSourceQuestion>> SearchQuestionBankForAssessmentAsync(
        string? categoryId,
        string? subjectId,
        string? topicId,
        string? difficultyId,
        string? search,
        int limit = 60,
        CancellationToken ct = default)
    {
        var list = await _questionService.QueryQuestionBankForAssessmentBuilderAsync(
            categoryId, subjectId, topicId, difficultyId, search, limit, ct);
        return list.Select(MapCoursePracticeSource).ToList();
    }

    private static PracticeSourceQuestion MapCoursePracticeSource(QuestionBankService.Models.Question q)
    {
        QuestionService.NormalizeBilingualQuestion(q);
        return new PracticeSourceQuestion(
            Id: q.Id,
            QuestionText: q.QuestionText,
            Type: q.Type.ToString(),
            Options: q.Options.Select(o => new PracticeOptionSource(o.Id, o.Text, o.TextHi)).ToList(),
            CodeSnippet: q.CodeSnippet,
            ImageUrl: q.ImageUrl,
            CorrectAnswer: q.CorrectAnswer,
            CorrectOptions: q.CorrectOptions ?? new List<string>(),
            Explanation: q.Explanation,
            QuestionTextHi: q.QuestionTextHi,
            Instructions: q.Instructions,
            InstructionsHi: q.InstructionsHi,
            ExplanationHi: q.ExplanationHi,
            AvailableLanguages: QuestionService.GetAvailableLanguages(q));
    }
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
        FilterDefinition<AuthService.Models.User> filter;
        if (string.Equals(role?.Trim(), "All", StringComparison.OrdinalIgnoreCase))
        {
            filter = Builders<AuthService.Models.User>.Filter.Eq(u => u.IsDeleted, false);
        }
        else if (Enum.TryParse<AuthService.Models.UserRole>(role, true, out var parsedRole))
        {
            filter = Builders<AuthService.Models.User>.Filter.Where(u => u.Role == parsedRole && !u.IsDeleted);
        }
        else
        {
            return Array.Empty<NotificationRecipientInfo>();
        }

        var users = await _authDb.Users
            .Find(filter)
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

public sealed class ExamAnswerKeyEvaluationAdapter : IExamAnswerKeyEvaluationPort
{
    private readonly IServiceProvider _serviceProvider;

    public ExamAnswerKeyEvaluationAdapter(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
    }

    public async Task<ExamAnswerKeyEvaluationSummary> EvaluateExamAttemptsAsync(
        string examId,
        bool publishResults = false,
        CancellationToken cancellationToken = default)
    {
        var evaluationService = _serviceProvider.GetService(typeof(EvaluationService)) as EvaluationService
            ?? throw new InvalidOperationException("EvaluationService is not registered.");
        var (attemptsFound, evaluatedCount, publishedCount, awaitingManualCount) =
            await evaluationService.EvaluateExamAttemptsAsync(examId, publishResults, cancellationToken);

        return new ExamAnswerKeyEvaluationSummary
        {
            ExamId = examId,
            AttemptsFound = attemptsFound,
            EvaluatedCount = evaluatedCount,
            PublishedCount = publishedCount,
            AwaitingManualCount = awaitingManualCount,
            Message = $"Evaluated {evaluatedCount} attempt(s) ({publishedCount} published, {awaitingManualCount} awaiting manual grading)."
        };
    }
}

public sealed class CertificateAccessResolverAdapter : ICertificateAccessResolver
{
    private readonly ExamManagementService _examService;
    private readonly ExamSeriesManagementService _seriesService;
    private readonly CourseService.Services.CourseManagementService _courseService;

    public CertificateAccessResolverAdapter(
        ExamManagementService examService,
        ExamSeriesManagementService seriesService,
        CourseService.Services.CourseManagementService courseService)
    {
        _examService = examService;
        _seriesService = seriesService;
        _courseService = courseService;
    }

    public async Task<bool> CanTeacherManageExamAsync(string teacherUserId, string examId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(teacherUserId) || string.IsNullOrWhiteSpace(examId))
            return false;

        var exam = await _examService.GetExamByIdAsync(examId);
        if (exam == null) return false;
        if (string.Equals(exam.CreatedBy, teacherUserId, StringComparison.Ordinal))
            return true;

        if (!string.IsNullOrWhiteSpace(exam.ExamSeriesId))
        {
            var series = await _seriesService.GetSeriesByIdAsync(exam.ExamSeriesId);
            if (series != null &&
                (string.Equals(series.CreatedBy, teacherUserId, StringComparison.Ordinal) ||
                 (series.AssignedTeacherIds?.Contains(teacherUserId, StringComparer.Ordinal) ?? false)))
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(exam.CourseId))
        {
            var course = await _courseService.GetCourseByIdAsync(exam.CourseId);
            if (course != null &&
                (string.Equals(course.CreatedBy, teacherUserId, StringComparison.Ordinal) ||
                 (course.InstructorIds?.Contains(teacherUserId, StringComparer.Ordinal) ?? false)))
            {
                return true;
            }
        }

        return false;
    }

    public async Task<List<string>> GetTeacherManagedExamIdsAsync(string teacherUserId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(teacherUserId))
            return new List<string>();

        var allExams = await _examService.GetAllExamsAsync(teacherUserId, "Admin");
        var allSeries = await _seriesService.GetAllSeriesAsync();
        var managedSeriesIds = allSeries
            .Where(s => string.Equals(s.CreatedBy, teacherUserId, StringComparison.Ordinal) ||
                        (s.AssignedTeacherIds?.Contains(teacherUserId, StringComparer.Ordinal) ?? false))
            .Select(s => s.SeriesId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var courses = await _courseService.GetAllCoursesAsync();
        var taughtCourseIds = courses
            .Where(c => string.Equals(c.CreatedBy, teacherUserId, StringComparison.Ordinal) ||
                        (c.InstructorIds?.Contains(teacherUserId, StringComparer.Ordinal) ?? false))
            .Select(c => c.CourseId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return allExams
            .Where(e => string.Equals(e.CreatedBy, teacherUserId, StringComparison.Ordinal) ||
                        (!string.IsNullOrWhiteSpace(e.ExamSeriesId) && managedSeriesIds.Contains(e.ExamSeriesId)) ||
                        (!string.IsNullOrWhiteSpace(e.CourseId) && taughtCourseIds.Contains(e.CourseId)))
            .Select(e => e.ExamId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}

public sealed class WalletUserDirectoryAdapter : IWalletUserDirectory
{
    private readonly AuthService.Services.MongoDbService _authDb;
    private readonly NotificationManagementService _notificationService;

    public WalletUserDirectoryAdapter(
        AuthService.Services.MongoDbService authDb,
        NotificationManagementService notificationService)
    {
        _authDb = authDb;
        _notificationService = notificationService;
    }

    public async Task<bool> UserExistsAsync(string userId, CancellationToken cancellationToken = default)
    {
        return await _authDb.Users
            .Find(u => (u.UserId == userId || u.Id == userId) && !u.IsDeleted)
            .AnyAsync(cancellationToken);
    }

    public async Task<string?> GetUserRoleAsync(string userId, CancellationToken cancellationToken = default)
    {
        var user = await _authDb.Users
            .Find(u => (u.UserId == userId || u.Id == userId) && !u.IsDeleted)
            .Project(u => new { u.Role })
            .FirstOrDefaultAsync(cancellationToken);
        return user?.Role.ToString();
    }

    public async Task NotifyCoinsGrantedAsync(string userId, decimal amount, string grantedBy, string reason, CancellationToken cancellationToken = default)
    {
        await _notificationService.SendNotificationAsync(new NotificationService.Models.SendNotificationRequest
        {
            UserId = userId,
            Title = "Coins Credited to Your Wallet",
            Message = $"You received {amount:0.##} coin(s) from administrator {grantedBy}. Reason: {reason}",
            Type = NotificationService.Models.NotificationType.Success,
            Category = NotificationService.Models.NotificationCategory.System,
            Priority = NotificationService.Models.NotificationPriority.Normal,
            Channels = new List<NotificationService.Models.NotificationChannel> { NotificationService.Models.NotificationChannel.InApp },
            ActionUrl = "/wallet"
        });
    }
}

public sealed class ProfileAvatarSyncAdapter : IProfileAvatarSyncPort
{
    private readonly AuthService.Services.MongoDbService _authDb;

    public ProfileAvatarSyncAdapter(AuthService.Services.MongoDbService authDb)
    {
        _authDb = authDb;
    }

    public async Task<bool> UpdateUserProfilePictureAsync(string userId, string profilePictureUrl, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(profilePictureUrl))
            return false;

        var res = await _authDb.Users.UpdateOneAsync(
            u => (u.UserId == userId || u.Id == userId) && !u.IsDeleted,
            Builders<AuthService.Models.User>.Update.Set(u => u.ProfilePicture, profilePictureUrl),
            cancellationToken: cancellationToken);
        return res.MatchedCount > 0;
    }
}

public sealed class ResultDisplayLookupAdapter : IResultDisplayLookup
{
    private readonly AuthService.Services.MongoDbService _authDb;
    private readonly ExamService.Services.MongoDbService _examDb;

    public ResultDisplayLookupAdapter(
        AuthService.Services.MongoDbService authDb,
        ExamService.Services.MongoDbService examDb)
    {
        _authDb = authDb;
        _examDb = examDb;
    }

    public async Task<Dictionary<string, LeaderboardUserInfo>> GetUsersAsync(
        IEnumerable<string> userIds,
        CancellationToken cancellationToken = default)
    {
        var ids = userIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0) return new Dictionary<string, LeaderboardUserInfo>(StringComparer.Ordinal);

        var users = await _authDb.Users
            .Find(Builders<AuthService.Models.User>.Filter.In(u => u.UserId, ids))
            .Project(u => new { u.UserId, u.FullName, u.ProfilePicture })
            .ToListAsync(cancellationToken);

        var map = new Dictionary<string, LeaderboardUserInfo>(StringComparer.Ordinal);
        foreach (var u in users)
        {
            if (!string.IsNullOrWhiteSpace(u.UserId))
                map[u.UserId] = new LeaderboardUserInfo(u.FullName ?? "Student", u.ProfilePicture);
        }
        return map;
    }

    public async Task<Dictionary<string, LeaderboardExamInfo>> GetExamsAsync(
        IEnumerable<string> examIds,
        CancellationToken cancellationToken = default)
    {
        var ids = examIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0) return new Dictionary<string, LeaderboardExamInfo>(StringComparer.Ordinal);

        var exams = await _examDb.Exams
            .Find(Builders<ExamService.Models.Exam>.Filter.In(e => e.ExamId, ids))
            .Project(e => new { e.ExamId, e.Title, e.ThumbnailUrl, e.CourseId })
            .ToListAsync(cancellationToken);

        var map = new Dictionary<string, LeaderboardExamInfo>(StringComparer.Ordinal);
        foreach (var e in exams)
        {
            if (!string.IsNullOrWhiteSpace(e.ExamId))
                map[e.ExamId] = new LeaderboardExamInfo(e.ExamId, e.Title, e.ThumbnailUrl, e.CourseId);
        }
        return map;
    }
}

public sealed class StaffResultsOverviewAdapter : IStaffResultsOverviewPort
{
    private readonly ExamService.Services.MongoDbService _examDb;
    private readonly ExamAttemptService.Services.MongoDbService _attemptDb;
    private readonly ResultService.Services.MongoDbService _resultDb;
    private readonly AuthService.Services.MongoDbService _authDb;
    private readonly IStaffScopeAuthorizationPort? _scopeAuth;
    private readonly CourseService.Services.MongoDbService? _courseDb;
    private readonly IDbContextFactory<PlatformRelationalDbContext>? _relationalDbFactory;

    public StaffResultsOverviewAdapter(
        ExamService.Services.MongoDbService examDb,
        ExamAttemptService.Services.MongoDbService attemptDb,
        ResultService.Services.MongoDbService resultDb,
        AuthService.Services.MongoDbService authDb,
        IStaffScopeAuthorizationPort? scopeAuth = null,
        CourseService.Services.MongoDbService? courseDb = null,
        IDbContextFactory<PlatformRelationalDbContext>? relationalDbFactory = null)
    {
        _examDb = examDb;
        _attemptDb = attemptDb;
        _resultDb = resultDb;
        _authDb = authDb;
        _scopeAuth = scopeAuth;
        _courseDb = courseDb;
        _relationalDbFactory = relationalDbFactory;
    }

    public Task<List<StaffExamResultSummaryDto>> GetStaffExamResultSummariesAsync(
        string callerUserId,
        bool isAdmin,
        CancellationToken cancellationToken = default) =>
        GetStaffExamResultSummariesScopedAsync(callerUserId, isAdmin ? "SuperAdmin" : "Teacher", cancellationToken);

    public async Task<List<StaffExamResultSummaryDto>> GetStaffExamResultSummariesScopedAsync(
        string callerUserId,
        string? callerRole,
        CancellationToken cancellationToken = default)
    {
        FilterDefinition<Exam> examFilter;
        if (string.Equals(callerRole, "SuperAdmin", StringComparison.OrdinalIgnoreCase))
        {
            examFilter = Builders<Exam>.Filter.Empty;
        }
        else
        {
            HashSet<string>? visibleCreators = _scopeAuth != null
                ? await _scopeAuth.GetVisibleTeacherIdsForStaffAsync(callerUserId, callerRole, cancellationToken)
                : new HashSet<string>(StringComparer.Ordinal) { callerUserId };

            if (visibleCreators == null)
            {
                examFilter = Builders<Exam>.Filter.Empty;
            }
            else
            {
                var creatorList = visibleCreators.ToList();
                var assignedSeriesIds = new HashSet<string>(StringComparer.Ordinal);
                var assignedCourseIds = new HashSet<string>(StringComparer.Ordinal);

                if (_relationalDbFactory != null && creatorList.Count > 0)
                {
                    await using var db = await _relationalDbFactory.CreateDbContextAsync(cancellationToken);
                    foreach (var sid in await db.SeriesTeacherAssignments.AsNoTracking()
                        .Where(a => a.IsActive && creatorList.Contains(a.TeacherUserId))
                        .Select(a => a.SeriesId).ToListAsync(cancellationToken))
                        assignedSeriesIds.Add(sid);
                    foreach (var cid in await db.CourseTeacherAssignments.AsNoTracking()
                        .Where(a => a.IsActive && creatorList.Contains(a.TeacherUserId))
                        .Select(a => a.CourseId).ToListAsync(cancellationToken))
                        assignedCourseIds.Add(cid);
                }

                var seriesRows = creatorList.Count > 0
                    ? await _examDb.ExamSeries
                        .Find(Builders<ExamSeries>.Filter.Or(
                            Builders<ExamSeries>.Filter.In(s => s.CreatedBy, creatorList),
                            Builders<ExamSeries>.Filter.AnyIn(s => s.AssignedTeacherIds, creatorList),
                            assignedSeriesIds.Count > 0
                                ? Builders<ExamSeries>.Filter.In(s => s.SeriesId, assignedSeriesIds.ToList())
                                : Builders<ExamSeries>.Filter.Where(_ => false)))
                        .Project(s => new { s.SeriesId, s.ExamIds })
                        .ToListAsync(cancellationToken)
                    : new[] { new { SeriesId = "", ExamIds = new List<string>() } }.Take(0).ToList();

                var seriesIds = seriesRows.Select(s => s.SeriesId).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
                var seriesLinkedExamIds = seriesRows.SelectMany(s => s.ExamIds ?? new List<string>()).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();

                var courseIds = _courseDb != null && creatorList.Count > 0
                    ? await _courseDb.Courses
                        .Find(Builders<CourseService.Models.V1.Course>.Filter.Or(
                            Builders<CourseService.Models.V1.Course>.Filter.In(c => c.CreatedBy, creatorList),
                            Builders<CourseService.Models.V1.Course>.Filter.AnyIn(c => c.InstructorIds, creatorList),
                            assignedCourseIds.Count > 0
                                ? Builders<CourseService.Models.V1.Course>.Filter.In(c => c.CourseId, assignedCourseIds.ToList())
                                : Builders<CourseService.Models.V1.Course>.Filter.Where(_ => false)))
                        .Project(c => c.CourseId)
                        .ToListAsync(cancellationToken)
                    : new List<string>();

                var clauses = new List<FilterDefinition<Exam>>();
                if (creatorList.Count > 0)
                    clauses.Add(Builders<Exam>.Filter.In(e => e.CreatedBy, creatorList));
                if (seriesIds.Count > 0)
                    clauses.Add(Builders<Exam>.Filter.In(e => e.ExamSeriesId, seriesIds));
                if (seriesLinkedExamIds.Count > 0)
                    clauses.Add(Builders<Exam>.Filter.In(e => e.ExamId, seriesLinkedExamIds));
                if (courseIds.Count > 0)
                    clauses.Add(Builders<Exam>.Filter.In(e => e.CourseId, courseIds));

                examFilter = clauses.Count > 0
                    ? Builders<Exam>.Filter.Or(clauses)
                    : Builders<Exam>.Filter.Where(_ => false);
            }
        }

        var exams = await _examDb.Exams
            .Find(examFilter)
            .SortByDescending(e => e.CreatedAt)
            .ToListAsync(cancellationToken);

        if (exams.Count == 0)
            return new List<StaffExamResultSummaryDto>();

        var examIds = exams
            .Select(e => e.ExamId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var attempts = await _attemptDb.ExamAttempts
            .Find(Builders<ExamAttempt>.Filter.In(a => a.ExamId, examIds))
            .ToListAsync(cancellationToken);

        var results = await _resultDb.Results
            .Find(Builders<ExamResult>.Filter.In(r => r.ExamId, examIds))
            .ToListAsync(cancellationToken);

        var attemptsByExam = attempts.GroupBy(a => a.ExamId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var resultsByExam = results.GroupBy(r => r.ExamId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        return exams
            .Select(exam => BuildSummary(
                exam,
                attemptsByExam.GetValueOrDefault(exam.ExamId) ?? new List<ExamAttempt>(),
                resultsByExam.GetValueOrDefault(exam.ExamId) ?? new List<ExamResult>()))
            .OrderByDescending(s => s.LatestAttemptAt ?? s.CreatedAt)
            .ThenByDescending(s => s.CreatedAt)
            .ToList();
    }

    public Task<bool> CanTeacherAccessExamAsync(
        string examId,
        string callerUserId,
        CancellationToken cancellationToken = default) =>
        CanStaffAccessExamAsync(examId, callerUserId, "Teacher", cancellationToken);

    public async Task<bool> CanStaffAccessExamAsync(
        string examId,
        string callerUserId,
        string? callerRole,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(examId) || string.IsNullOrWhiteSpace(callerUserId))
            return false;

        if (_scopeAuth != null)
            return await _scopeAuth.CanAccessExamAsync(examId, callerUserId, callerRole, cancellationToken);

        var exam = await _examDb.Exams
            .Find(e => e.ExamId == examId || e.Id == examId)
            .Project(e => new { e.CreatedBy })
            .FirstOrDefaultAsync(cancellationToken);

        return exam != null && string.Equals(exam.CreatedBy, callerUserId, StringComparison.Ordinal);
    }

    public async Task<StaffExamSubmissionsResponseDto?> GetExamStudentSubmissionsAsync(
        string examId,
        CancellationToken cancellationToken = default)
    {
        var exam = await _examDb.Exams
            .Find(e => e.ExamId == examId || e.Id == examId)
            .FirstOrDefaultAsync(cancellationToken);

        if (exam == null)
            return null;

        var attempts = await _attemptDb.ExamAttempts
            .Find(a => a.ExamId == exam.ExamId || a.ExamId == exam.Id)
            .SortByDescending(a => a.SubmittedAt)
            .ThenByDescending(a => a.StartedAt)
            .ToListAsync(cancellationToken);

        var results = await _resultDb.Results
            .Find(r => r.ExamId == exam.ExamId || r.ExamId == exam.Id)
            .ToListAsync(cancellationToken);

        var resultByAttemptId = results
            .GroupBy(r => r.AttemptId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var resultIds = results.Select(r => r.Id).Where(id => !string.IsNullOrWhiteSpace(id)).ToList();
        var certByResultId = resultIds.Count == 0
            ? new Dictionary<string, Certificate>(StringComparer.Ordinal)
            : (await _resultDb.Certificates
                    .Find(Builders<Certificate>.Filter.In(c => c.ResultId, resultIds))
                    .ToListAsync(cancellationToken))
                .GroupBy(c => c.ResultId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var userIds = attempts.Select(a => a.StudentId)
            .Concat(results.Select(r => r.UserId))
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var userMap = userIds.Count == 0
            ? new Dictionary<string, (string FullName, string Email, string? ProfilePicture)>(StringComparer.Ordinal)
            : (await _authDb.Users
                    .Find(Builders<AuthService.Models.User>.Filter.In(u => u.UserId, userIds))
                    .Project(u => new { u.UserId, u.FullName, u.Email, u.ProfilePicture })
                    .ToListAsync(cancellationToken))
                .Where(u => !string.IsNullOrWhiteSpace(u.UserId))
                .GroupBy(u => u.UserId, StringComparer.Ordinal)
                .ToDictionary(
                    g => g.Key,
                    g => (
                        FullName: g.First().FullName ?? "Student",
                        Email: g.First().Email ?? string.Empty,
                        ProfilePicture: g.First().ProfilePicture),
                    StringComparer.Ordinal);

        var attemptIds = attempts.Select(a => a.Id).Where(id => !string.IsNullOrWhiteSpace(id)).ToList();
        var responseCountByAttemptId = new Dictionary<string, int>(StringComparer.Ordinal);
        if (attemptIds.Count > 0)
        {
            var responses = await _attemptDb.AttemptResponses
                .Find(Builders<AttemptResponse>.Filter.In(r => r.AttemptId, attemptIds))
                .Project(r => new { r.AttemptId, r.SelectedOption, r.SelectedOptions, r.TextAnswer, r.CodeAnswer })
                .ToListAsync(cancellationToken);

            foreach (var grp in responses.GroupBy(r => r.AttemptId, StringComparer.Ordinal))
            {
                responseCountByAttemptId[grp.Key] = grp.Count(r =>
                    !string.IsNullOrWhiteSpace(r.SelectedOption) ||
                    (r.SelectedOptions != null && r.SelectedOptions.Count > 0) ||
                    !string.IsNullOrWhiteSpace(r.TextAnswer) ||
                    !string.IsNullOrWhiteSpace(r.CodeAnswer));
            }
        }

        // Rank evaluated results by TotalScore descending
        var rankedResults = results
            .Where(r => !r.IsAwaitingAnswerKey && r.Status != ResultStatus.PendingCalculation)
            .OrderByDescending(r => r.TotalScore)
            .ThenBy(r => r.CalculatedAt ?? DateTime.MaxValue)
            .ToList();
        var rankByResultId = new Dictionary<string, int>(StringComparer.Ordinal);
        int currentRank = 1;
        for (int i = 0; i < rankedResults.Count; i++)
        {
            if (i > 0 && rankedResults[i].TotalScore < rankedResults[i - 1].TotalScore)
                currentRank = i + 1;
            rankByResultId[rankedResults[i].Id] = currentRank;
        }

        int examQuestionCount = ExamDisplayIdHelper.BuildOrderedQuestionIds(
            exam.Sections.Select(s => (s.OrderIndex, (IEnumerable<string>)s.QuestionIds)),
            exam.QuestionIds).Count;

        var submissions = new List<StaffExamStudentSubmissionDto>(attempts.Count);
        var seenResultIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var attempt in attempts)
        {
            resultByAttemptId.TryGetValue(attempt.Id, out var res);
            if (res != null) seenResultIds.Add(res.Id);

            Certificate? cert = res != null && certByResultId.TryGetValue(res.Id, out var c) ? c : null;
            userMap.TryGetValue(attempt.StudentId, out var uInfo);

            int answered = responseCountByAttemptId.TryGetValue(attempt.Id, out var respCount) && respCount > 0
                ? respCount
                : attempt.Answers.Count(a =>
                    !string.IsNullOrWhiteSpace(a.SelectedOption) ||
                    (a.SelectedOptions != null && a.SelectedOptions.Count > 0) ||
                    !string.IsNullOrWhiteSpace(a.TextAnswer) ||
                    !string.IsNullOrWhiteSpace(a.CodeAnswer));

            int qTotal = attempt.AllowedQuestionIds.Count > 0 ? attempt.AllowedQuestionIds.Count : examQuestionCount;

            submissions.Add(new StaffExamStudentSubmissionDto
            {
                AttemptId = attempt.Id,
                ExamId = exam.ExamId,
                UserId = attempt.StudentId,
                StudentName = !string.IsNullOrWhiteSpace(uInfo.FullName)
                    ? uInfo.FullName
                    : (!string.IsNullOrWhiteSpace(attempt.StudentName) ? attempt.StudentName : attempt.StudentId),
                StudentEmail = uInfo.Email ?? string.Empty,
                ProfilePicture = uInfo.ProfilePicture,
                AttemptStatus = attempt.Status.ToString(),
                AttemptStartedAt = attempt.StartedAt,
                AttemptSubmittedAt = attempt.SubmittedAt ?? attempt.ActualEndTime,
                TimeSpentMinutes = attempt.TimeSpentMinutes,
                TotalQuestions = qTotal,
                AnsweredCount = answered,
                ResultId = res?.Id,
                ResultStatus = res?.Status,
                IsAwaitingAnswerKey = res?.IsAwaitingAnswerKey ?? false,
                TotalScore = res?.TotalScore ?? attempt.Score,
                MaxScore = res?.MaxScore ?? exam.TotalMarks,
                PassingScore = res?.PassingScore ?? exam.PassingMarks,
                Percentage = res?.Percentage ?? attempt.Percentage,
                IsPassed = res?.IsPassed,
                Rank = res != null && rankByResultId.TryGetValue(res.Id, out var rVal) ? rVal : null,
                CalculatedAt = res?.CalculatedAt,
                PublishedAt = res?.PublishedAt,
                CertificateId = cert?.Id,
                CertificateVerificationCode = cert?.VerificationCode
            });
        }

        // Edge case: include any orphan ExamResult records if attempt was purged
        foreach (var res in results.Where(r => !seenResultIds.Contains(r.Id)))
        {
            certByResultId.TryGetValue(res.Id, out var cert);
            userMap.TryGetValue(res.UserId, out var uInfo);
            submissions.Add(new StaffExamStudentSubmissionDto
            {
                AttemptId = res.AttemptId,
                ExamId = exam.ExamId,
                UserId = res.UserId,
                StudentName = !string.IsNullOrWhiteSpace(uInfo.FullName) ? uInfo.FullName : res.UserId,
                StudentEmail = uInfo.Email ?? string.Empty,
                ProfilePicture = uInfo.ProfilePicture,
                AttemptStatus = "Evaluated",
                AttemptStartedAt = res.CalculatedAt ?? exam.CreatedAt,
                AttemptSubmittedAt = res.CalculatedAt,
                TimeSpentMinutes = 0,
                TotalQuestions = res.Breakdown.Count > 0 ? res.Breakdown.Count : examQuestionCount,
                AnsweredCount = res.Breakdown.Count(b => b.Attempted),
                ResultId = res.Id,
                ResultStatus = res.Status,
                IsAwaitingAnswerKey = res.IsAwaitingAnswerKey,
                TotalScore = res.TotalScore,
                MaxScore = res.MaxScore,
                PassingScore = res.PassingScore,
                Percentage = res.Percentage,
                IsPassed = res.IsPassed,
                Rank = rankByResultId.TryGetValue(res.Id, out var rVal) ? rVal : null,
                CalculatedAt = res.CalculatedAt,
                PublishedAt = res.PublishedAt,
                CertificateId = cert?.Id,
                CertificateVerificationCode = cert?.VerificationCode
            });
        }

        var orderedSubmissions = submissions
            .OrderBy(s => s.Rank ?? int.MaxValue)
            .ThenByDescending(s => s.AttemptSubmittedAt ?? s.AttemptStartedAt)
            .ToList();

        return new StaffExamSubmissionsResponseDto
        {
            Exam = BuildSummary(exam, attempts, results),
            Submissions = orderedSubmissions
        };
    }

    private static StaffExamResultSummaryDto BuildSummary(
        Exam exam,
        List<ExamAttempt> attempts,
        List<ExamResult> results)
    {
        int totalQuestions = ExamDisplayIdHelper.BuildOrderedQuestionIds(
            exam.Sections.Select(s => (s.OrderIndex, (IEnumerable<string>)s.QuestionIds)),
            exam.QuestionIds).Count;

        var evaluated = results.Where(r => !r.IsAwaitingAnswerKey && r.Status != ResultStatus.PendingCalculation).ToList();
        int completedCount = attempts.Count(a => a.Status is AttemptStatus.Submitted or AttemptStatus.Evaluated or AttemptStatus.Expired);
        int inProgressCount = attempts.Count(a => a.Status is AttemptStatus.NotStarted or AttemptStatus.InProgress or AttemptStatus.Paused or AttemptStatus.Submitting);
        int awaitingEvalCount = Math.Max(
            results.Count(r => r.IsAwaitingAnswerKey || r.Status is ResultStatus.PendingCalculation or ResultStatus.AwaitingManualGrading),
            attempts.Count(a => a.Status == AttemptStatus.Submitted && results.All(r => r.AttemptId != a.Id)));

        return new StaffExamResultSummaryDto
        {
            ExamId = exam.ExamId,
            Title = exam.Title,
            CourseId = exam.CourseId,
            ThumbnailUrl = exam.ThumbnailUrl,
            Status = exam.Status.ToString(),
            CreatedBy = exam.CreatedBy,
            CreatedAt = exam.CreatedAt,
            ScheduledStartTime = exam.ScheduledStartTime,
            HasAnswerKey = exam.AnswerKey.Count > 0,
            AnswerKeyCount = exam.AnswerKey.Count,
            TotalQuestions = totalQuestions,
            TotalMarks = exam.TotalMarks,
            PassingMarks = exam.PassingMarks,
            TotalAttempts = attempts.Count,
            CompletedAttempts = completedCount,
            InProgressAttempts = inProgressCount,
            EvaluatedCount = evaluated.Count,
            AwaitingEvaluationCount = awaitingEvalCount,
            PublishedCount = results.Count(r => r.Status == ResultStatus.Published),
            PassedCount = evaluated.Count(r => r.IsPassed),
            AveragePercentage = evaluated.Count > 0 ? Math.Round(evaluated.Average(r => r.Percentage), 2) : 0,
            HighestScore = evaluated.Count > 0 ? evaluated.Max(r => r.TotalScore) : 0,
            LatestAttemptAt = attempts.Count > 0 ? attempts.Max(a => a.SubmittedAt ?? a.StartedAt) : null
        };
    }
}
