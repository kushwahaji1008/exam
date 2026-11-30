using AnalyticsService.Services;
using EnrollmentService.Models;
using ExamAttemptService.Models;
using ExamService.Models;
using MongoDB.Driver;
using QuestionBankService.Models;
using ResultService.Models;

namespace ExamPlatform.HostComposition.Adapters;

/// <summary>
/// Implements AnalyticsService's read port inside the Modular Monolith host using strongly typed
/// module schemas, field projections, and server-side MongoDB aggregations instead of raw
/// cross-DB BsonDocument handles or full-collection C# scans.
/// </summary>
public sealed class AnalyticsSourcePortAdapter : IAnalyticsSourcePort
{
    private readonly AuthService.Services.MongoDbService _authDb;
    private readonly ExamService.Services.MongoDbService _examDb;
    private readonly ExamAttemptService.Services.MongoDbService _attemptDb;
    private readonly ResultService.Services.MongoDbService _resultDb;
    private readonly QuestionBankService.Services.MongoDbService _questionDb;
    private readonly CourseService.Services.MongoDbService _courseDb;
    private readonly EnrollmentService.Services.MongoDbService _enrollmentDb;
    private readonly WalletService.Services.MongoDbService _walletDb;
    private readonly VideoClassesService.Services.MongoDbService _videoDb;

    public AnalyticsSourcePortAdapter(
        AuthService.Services.MongoDbService authDb,
        ExamService.Services.MongoDbService examDb,
        ExamAttemptService.Services.MongoDbService attemptDb,
        ResultService.Services.MongoDbService resultDb,
        QuestionBankService.Services.MongoDbService questionDb,
        CourseService.Services.MongoDbService courseDb,
        EnrollmentService.Services.MongoDbService enrollmentDb,
        WalletService.Services.MongoDbService walletDb,
        VideoClassesService.Services.MongoDbService videoDb)
    {
        _authDb = authDb;
        _examDb = examDb;
        _attemptDb = attemptDb;
        _resultDb = resultDb;
        _questionDb = questionDb;
        _courseDb = courseDb;
        _enrollmentDb = enrollmentDb;
        _walletDb = walletDb;
        _videoDb = videoDb;
    }

    public async Task<AdminDashboardSnapshot> GetAdminDashboardAsync(CancellationToken ct = default)
    {
        var totalUsersTask = _authDb.Users.CountDocumentsAsync(u => !u.IsDeleted, cancellationToken: ct);
        var activeExamsTask = _examDb.Exams.CountDocumentsAsync(e => e.Status == ExamStatus.Active, cancellationToken: ct);
        var totalExamsTask = _examDb.Exams.CountDocumentsAsync(_ => true, cancellationToken: ct);
        var totalCoursesTask = _courseDb.Courses.CountDocumentsAsync(_ => true, cancellationToken: ct);
        var totalAttemptsTask = _attemptDb.ExamAttempts.CountDocumentsAsync(_ => true, cancellationToken: ct);

        var enrollmentAggTask = _enrollmentDb.Enrollments.Aggregate()
            .Match(e => e.Status == EnrollmentStatus.Active)
            .Group(_ => 1, g => new { Count = g.Count(), Revenue = g.Sum(x => x.CoinsPaid) })
            .FirstOrDefaultAsync(ct);

        await Task.WhenAll(
            totalUsersTask, activeExamsTask, totalExamsTask,
            totalCoursesTask, totalAttemptsTask, enrollmentAggTask);

        var enrollmentAgg = await enrollmentAggTask;
        return new AdminDashboardSnapshot(
            await totalUsersTask,
            await activeExamsTask,
            await totalExamsTask,
            await totalCoursesTask,
            await totalAttemptsTask,
            enrollmentAgg?.Count ?? 0L,
            enrollmentAgg?.Revenue ?? 0m);
    }

    public async Task<StudentDashboardSnapshot> GetStudentDashboardAsync(string userId, CancellationToken ct = default)
    {
        var attemptsTask = _attemptDb.ExamAttempts.CountDocumentsAsync(a => a.StudentId == userId, cancellationToken: ct);
        var resultAggTask = _resultDb.Results
            .Find(r => r.UserId == userId)
            .Project(r => new { r.TotalScore, r.MaxScore })
            .ToListAsync(ct);
        var upcomingTask = _examDb.Exams.CountDocumentsAsync(
            e => (e.Status == ExamStatus.Published || e.Status == ExamStatus.Scheduled) &&
                 e.ScheduledStartTime > DateTime.UtcNow,
            cancellationToken: ct);
        var enrollmentsTask = _enrollmentDb.Enrollments.CountDocumentsAsync(
            e => e.UserId == userId && e.Status == EnrollmentStatus.Active,
            cancellationToken: ct);

        await Task.WhenAll(attemptsTask, resultAggTask, upcomingTask, enrollmentsTask);

        var results = await resultAggTask;
        double avg = results.Count > 0
            ? Math.Round(results.Average(r => r.MaxScore > 0 ? Math.Round((r.TotalScore / r.MaxScore) * 100.0, 2) : 0.0), 2)
            : 0.0;

        return new StudentDashboardSnapshot(
            await attemptsTask,
            results.Count,
            avg,
            await upcomingTask,
            await enrollmentsTask);
    }

    public async Task<InstructorDashboardSnapshot> GetInstructorDashboardAsync(string userId, CancellationToken ct = default)
    {
        var coursesAggTask = _courseDb.Courses.Aggregate()
            .Match(c => c.CreatedBy == userId || c.InstructorIds.Contains(userId))
            .Group(_ => 1, g => new { Count = g.Count(), TotalEnrolled = g.Sum(c => c.EnrollmentCount) })
            .FirstOrDefaultAsync(ct);
        var examsTask = _examDb.Exams.CountDocumentsAsync(e => e.CreatedBy == userId, cancellationToken: ct);

        await Task.WhenAll(coursesAggTask, examsTask);

        var coursesAgg = await coursesAggTask;
        return new InstructorDashboardSnapshot(
            coursesAgg?.Count ?? 0L,
            await examsTask,
            coursesAgg?.TotalEnrolled ?? 0L);
    }

    public async Task<ExamAnalyticsSnapshot> GetExamAnalyticsAsync(string examId, CancellationToken ct = default)
    {
        var attemptsTask = _attemptDb.ExamAttempts
            .Find(a => a.ExamId == examId)
            .Project(a => new { a.Status, a.TimeSpentMinutes })
            .ToListAsync(ct);

        var resultsTask = _resultDb.Results
            .Find(r => r.ExamId == examId)
            .Project(r => new { r.TotalScore, r.MaxScore, r.IsPassed, r.Breakdown })
            .ToListAsync(ct);

        await Task.WhenAll(attemptsTask, resultsTask);

        var attempts = await attemptsTask;
        var results = await resultsTask;

        long totalAttempts = attempts.Count;
        long completed = attempts.Count(a => a.Status is AttemptStatus.Submitted or AttemptStatus.Evaluated);
        long dropped = attempts.Count(a => a.Status is AttemptStatus.Expired or AttemptStatus.Terminated or AttemptStatus.Invalidated);
        double completionRate = totalAttempts > 0 ? Math.Round(completed * 100.0 / totalAttempts, 2) : 0;
        double dropoutRate = totalAttempts > 0 ? Math.Round(dropped * 100.0 / totalAttempts, 2) : 0;

        var completedAttemptTimes = attempts
            .Where(a => a.Status is AttemptStatus.Submitted or AttemptStatus.Evaluated)
            .Select(a => (double)a.TimeSpentMinutes)
            .ToList();
        double avgMins = completedAttemptTimes.Count > 0 ? Math.Round(completedAttemptTimes.Average(), 1) : 0;

        var pcts = results
            .Select(r => r.MaxScore > 0 ? Math.Round((r.TotalScore / r.MaxScore) * 100.0, 2) : 0.0)
            .ToList();

        double avgScore = results.Count > 0 ? Math.Round(results.Average(r => r.TotalScore), 2) : 0;
        double highScore = results.Count > 0 ? Math.Round(results.Max(r => r.TotalScore), 2) : 0;
        double avgPct = pcts.Count > 0 ? Math.Round(pcts.Average(), 2) : 0;
        double highPct = pcts.Count > 0 ? Math.Round(pcts.Max(), 2) : 0;
        double lowPct = pcts.Count > 0 ? Math.Round(pcts.Min(), 2) : 0;
        double passRate = results.Count > 0 ? Math.Round(results.Count(r => r.IsPassed) * 100.0 / results.Count, 2) : 0;

        int[] buckets = new int[5];
        foreach (var pct in pcts)
        {
            int idx = Math.Clamp((int)(pct / 20), 0, 4);
            buckets[idx]++;
        }

        var qStats = new Dictionary<string, (int Attempts, int Correct)>();
        foreach (var r in results)
        {
            foreach (var item in r.Breakdown ?? Enumerable.Empty<QuestionGrade>())
            {
                if (string.IsNullOrEmpty(item.QuestionId)) continue;
                var cur = qStats.GetValueOrDefault(item.QuestionId);
                cur.Attempts++;
                if (item.IsCorrect) cur.Correct++;
                qStats[item.QuestionId] = cur;
            }
        }

        var orderedQuestions = qStats
            .Select(kvp => new ExamQuestionAccuracyItem(
                kvp.Key,
                kvp.Value.Attempts,
                kvp.Value.Correct,
                kvp.Value.Attempts > 0 ? Math.Round(kvp.Value.Correct * 100.0 / kvp.Value.Attempts, 2) : 0))
            .OrderBy(x => x.Accuracy)
            .ToList();

        return new ExamAnalyticsSnapshot(
            examId,
            totalAttempts,
            completed,
            dropped,
            results.Count,
            avgScore,
            highScore,
            avgPct,
            highPct,
            lowPct,
            passRate,
            completionRate,
            dropoutRate,
            avgMins,
            buckets,
            orderedQuestions);
    }

    public async Task<PlatformOverviewSnapshot> GetPlatformOverviewAsync(CancellationToken ct = default)
    {
        var usersTask = _authDb.Users.CountDocumentsAsync(u => !u.IsDeleted, cancellationToken: ct);
        var examsTask = _examDb.Exams.CountDocumentsAsync(_ => true, cancellationToken: ct);
        var attemptsTask = _attemptDb.ExamAttempts.CountDocumentsAsync(_ => true, cancellationToken: ct);
        var activeTask = _attemptDb.ExamAttempts.CountDocumentsAsync(a => a.Status == AttemptStatus.InProgress, cancellationToken: ct);

        await Task.WhenAll(usersTask, examsTask, attemptsTask, activeTask);
        return new PlatformOverviewSnapshot(
            await usersTask, await examsTask, await attemptsTask, await activeTask);
    }

    public async Task<UserActivitySnapshot> GetUserActivityAsync(CancellationToken ct = default)
    {
        var totalTask = _authDb.Users.CountDocumentsAsync(u => !u.IsDeleted, cancellationToken: ct);
        var activeTodayTask = _authDb.Users.CountDocumentsAsync(
            u => !u.IsDeleted && u.LastLoginAt >= DateTime.UtcNow.Date,
            cancellationToken: ct);

        await Task.WhenAll(totalTask, activeTodayTask);
        return new UserActivitySnapshot(await totalTask, await activeTodayTask);
    }

    public async Task<PlatformExamStatsSnapshot> GetPlatformExamStatsAsync(CancellationToken ct = default)
    {
        var totalTask = _examDb.Exams.CountDocumentsAsync(_ => true, cancellationToken: ct);
        var completedTask = _examDb.Exams.CountDocumentsAsync(e => e.Status == ExamStatus.Completed, cancellationToken: ct);
        var activeTask = _examDb.Exams.CountDocumentsAsync(e => e.Status == ExamStatus.Active, cancellationToken: ct);

        await Task.WhenAll(totalTask, completedTask, activeTask);
        return new PlatformExamStatsSnapshot(await totalTask, await activeTask, await completedTask);
    }

    public async Task<AttemptStatsSnapshot> GetAttemptStatsAsync(CancellationToken ct = default)
    {
        var totalTask = _attemptDb.ExamAttempts.CountDocumentsAsync(_ => true, cancellationToken: ct);
        var completedTask = _attemptDb.ExamAttempts.CountDocumentsAsync(
            a => a.Status == AttemptStatus.Submitted || a.Status == AttemptStatus.Evaluated,
            cancellationToken: ct);

        await Task.WhenAll(totalTask, completedTask);
        return new AttemptStatsSnapshot(await totalTask, await completedTask);
    }

    public async Task<RevenueStatsSnapshot> GetRevenueStatsAsync(CancellationToken ct = default)
    {
        var creditAggTask = _walletDb.WalletTransactions.Aggregate()
            .Match(t => t.Type == "CREDIT")
            .Group(_ => 1, g => new { Total = g.Sum(t => t.Amount) })
            .FirstOrDefaultAsync(ct);

        var enrollAggTask = _enrollmentDb.Enrollments.Aggregate()
            .Match(e => e.Status == EnrollmentStatus.Active)
            .Group(_ => 1, g => new { Count = g.Count(), TotalSales = g.Sum(e => e.CoinsPaid) })
            .FirstOrDefaultAsync(ct);

        await Task.WhenAll(creditAggTask, enrollAggTask);

        var creditAgg = await creditAggTask;
        var enrollAgg = await enrollAggTask;
        return new RevenueStatsSnapshot(
            enrollAgg?.TotalSales ?? 0m,
            creditAgg?.Total ?? 0m,
            enrollAgg?.Count ?? 0L);
    }

    public async Task<ActivityHeatmapSnapshot> GetActivityHeatmapAsync(CancellationToken ct = default)
    {
        var cutoff = DateTime.UtcNow.AddDays(-30);
        var startedTimes = await _attemptDb.ExamAttempts
            .Find(a => a.StartedAt >= cutoff)
            .Project(a => a.StartedAt)
            .ToListAsync(ct);

        var byHour = startedTimes
            .GroupBy(dt => dt.ToUniversalTime().Hour)
            .ToDictionary(g => g.Key, g => g.Count());

        int peakHour = byHour.Count > 0 ? byHour.OrderByDescending(kvp => kvp.Value).First().Key : 0;
        return new ActivityHeatmapSnapshot(startedTimes.Count, peakHour, byHour);
    }

    public async Task<QuestionAnalyticsSnapshot> GetQuestionAnalyticsAsync(string questionId, CancellationToken ct = default)
    {
        var breakdownStats = await _resultDb.Results.Aggregate()
            .Match(Builders<ExamResult>.Filter.ElemMatch(r => r.Breakdown, b => b.QuestionId == questionId))
            .Unwind<ExamResult, UnwoundResultBreakdown>(r => r.Breakdown)
            .Match(u => u.Breakdown.QuestionId == questionId)
            .Group(_ => 1, g => new
            {
                Appearances = g.Count(),
                Correct = g.Sum(x => x.Breakdown.IsCorrect ? 1 : 0)
            })
            .FirstOrDefaultAsync(ct);

        int appearances = breakdownStats?.Appearances ?? 0;
        int correct = breakdownStats?.Correct ?? 0;

        double correctRate = appearances > 0 ? Math.Round(correct * 100.0 / appearances, 2) : 0;
        double incorrectRate = appearances > 0 ? Math.Round(100.0 - correctRate, 2) : 0;
        string difficulty = appearances == 0 ? "Unknown" : (correctRate >= 70 ? "Easy" : (correctRate >= 40 ? "Medium" : "Hard"));

        var optionCounts = new Dictionary<string, int>();
        var responseAgg = await _attemptDb.AttemptResponses.Aggregate()
            .Match(r => r.QuestionId == questionId && r.SelectedOption != null && r.SelectedOption != "")
            .Group(r => r.SelectedOption!, g => new { Option = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        if (responseAgg.Count > 0)
        {
            foreach (var item in responseAgg)
            {
                optionCounts[item.Option] = item.Count;
            }
        }
        else
        {
            var attemptAnswers = await _attemptDb.ExamAttempts
                .Find(Builders<ExamAttempt>.Filter.ElemMatch(a => a.Answers, a => a.QuestionId == questionId))
                .Project(a => a.Answers)
                .ToListAsync(ct);

            foreach (var answers in attemptAnswers)
            {
                foreach (var ans in answers.Where(x => x.QuestionId == questionId && !string.IsNullOrEmpty(x.SelectedOption)))
                {
                    optionCounts[ans.SelectedOption!] = optionCounts.GetValueOrDefault(ans.SelectedOption!) + 1;
                }
            }
        }

        double discrimination = appearances >= 5 ? Math.Round(correctRate * (100.0 - correctRate) / 2500.0, 2) : 0.0;
        return new QuestionAnalyticsSnapshot(
            questionId,
            appearances,
            correct,
            correctRate,
            incorrectRate,
            difficulty,
            optionCounts,
            discrimination);
    }

    public async Task<StudentAnalyticsSnapshot> GetStudentAnalyticsAsync(string userId, CancellationToken ct = default)
    {
        var attemptTimesTask = _attemptDb.ExamAttempts
            .Find(a => a.StudentId == userId)
            .Project(a => a.TimeSpentMinutes)
            .ToListAsync(ct);

        var studentResultsTask = _resultDb.Results
            .Find(r => r.UserId == userId)
            .Project(r => new { r.TotalScore, r.MaxScore, r.IsPassed, r.Breakdown })
            .ToListAsync(ct);

        var peerAvgsTask = _resultDb.Results.Aggregate()
            .Group(r => r.UserId, g => new
            {
                UserId = g.Key,
                TotalScore = g.Sum(x => x.TotalScore),
                TotalMax = g.Sum(x => x.MaxScore)
            })
            .ToListAsync(ct);

        var enrollmentsTask = _enrollmentDb.Enrollments.CountDocumentsAsync(e => e.UserId == userId, cancellationToken: ct);
        var videoProgressTask = _videoDb.StudentProgress
            .Find(p => p.StudentId == userId)
            .Project(p => p.CompletionPercentage)
            .ToListAsync(ct);

        await Task.WhenAll(attemptTimesTask, studentResultsTask, peerAvgsTask, enrollmentsTask, videoProgressTask);

        var attemptTimes = await attemptTimesTask;
        var results = await studentResultsTask;
        var peerTotals = await peerAvgsTask;
        var videoPcts = await videoProgressTask;

        double totalScore = results.Sum(r => r.TotalScore);
        double avgPct = results.Count > 0
            ? Math.Round(results.Average(r => r.MaxScore > 0 ? Math.Round((r.TotalScore / r.MaxScore) * 100.0, 2) : 0.0), 2)
            : 0;
        double totalHours = Math.Round(attemptTimes.Sum() / 60.0, 2);
        int passed = results.Count(r => r.IsPassed);

        double percentile = 0;
        if (peerTotals.Count > 0 && results.Count > 0)
        {
            var peerAvgRates = peerTotals
                .Select(p => p.TotalMax > 0 ? Math.Round((p.TotalScore / p.TotalMax) * 100.0, 2) : 0.0)
                .ToList();
            int belowOrEq = peerAvgRates.Count(a => a <= avgPct);
            percentile = Math.Round(belowOrEq * 100.0 / peerAvgRates.Count, 1);
        }

        double coursePct = videoPcts.Count > 0 ? Math.Round(videoPcts.Average(), 1) : 0;

        var qPerf = new Dictionary<string, (int Attempts, int Correct)>();
        foreach (var r in results)
        {
            foreach (var b in r.Breakdown ?? Enumerable.Empty<QuestionGrade>())
            {
                if (string.IsNullOrEmpty(b.QuestionId)) continue;
                var cur = qPerf.GetValueOrDefault(b.QuestionId);
                cur.Attempts++;
                if (b.IsCorrect) cur.Correct++;
                qPerf[b.QuestionId] = cur;
            }
        }

        var topicStats = new Dictionary<string, (int Attempts, int Correct)>(StringComparer.OrdinalIgnoreCase);
        if (qPerf.Count > 0)
        {
            var qMeta = await _questionDb.Questions
                .Find(Builders<Question>.Filter.In(q => q.Id, qPerf.Keys.ToList()))
                .Project(q => new { q.Id, q.Tags, q.SubjectId })
                .ToListAsync(ct);

            foreach (var q in qMeta)
            {
                if (!qPerf.TryGetValue(q.Id, out var counts)) continue;
                var label = q.Tags is { Count: > 0 } && !string.IsNullOrWhiteSpace(q.Tags[0])
                    ? q.Tags[0]
                    : (!string.IsNullOrWhiteSpace(q.SubjectId) ? q.SubjectId : "General");
                var cur = topicStats.GetValueOrDefault(label);
                topicStats[label] = (cur.Attempts + counts.Attempts, cur.Correct + counts.Correct);
            }
        }

        var rankedTopics = topicStats
            .Where(kvp => kvp.Value.Attempts > 0)
            .Select(kvp => (Topic: kvp.Key, Acc: kvp.Value.Correct * 100.0 / kvp.Value.Attempts))
            .ToList();

        var topTopics = rankedTopics.Where(t => t.Acc >= 60).OrderByDescending(t => t.Acc).Select(t => t.Topic).Take(5).ToArray();
        var weakTopics = rankedTopics.Where(t => t.Acc < 60).OrderBy(t => t.Acc).Select(t => t.Topic).Take(5).ToArray();

        return new StudentAnalyticsSnapshot(
            userId,
            Math.Round(totalScore, 2),
            avgPct,
            percentile,
            Math.Round((avgPct / 100.0) * 4.0, 2),
            coursePct,
            attemptTimes.Count,
            passed,
            await enrollmentsTask,
            totalHours,
            topTopics,
            weakTopics);
    }

    public async Task<ExamReportSummarySnapshot> GetExamReportSummaryAsync(string examId, CancellationToken ct = default)
    {
        var attemptsTask = _attemptDb.ExamAttempts.CountDocumentsAsync(a => a.ExamId == examId, cancellationToken: ct);
        var resultsTask = _resultDb.Results
            .Find(r => r.ExamId == examId)
            .Project(r => new { r.TotalScore, r.MaxScore, r.IsPassed })
            .ToListAsync(ct);

        await Task.WhenAll(attemptsTask, resultsTask);
        var results = await resultsTask;
        double avgPct = results.Count > 0
            ? Math.Round(results.Average(r => r.MaxScore > 0 ? Math.Round((r.TotalScore / r.MaxScore) * 100.0, 2) : 0.0), 2)
            : 0;

        return new ExamReportSummarySnapshot(
            examId,
            await attemptsTask,
            results.Count,
            avgPct,
            results.Count(r => r.IsPassed));
    }

    public async Task<PlatformReportSummarySnapshot> GetPlatformReportSummaryAsync(CancellationToken ct = default)
    {
        var usersTask = _authDb.Users.CountDocumentsAsync(u => !u.IsDeleted, cancellationToken: ct);
        var coursesTask = _courseDb.Courses.CountDocumentsAsync(_ => true, cancellationToken: ct);
        var examsTask = _examDb.Exams.CountDocumentsAsync(_ => true, cancellationToken: ct);
        var attemptsTask = _attemptDb.ExamAttempts.CountDocumentsAsync(_ => true, cancellationToken: ct);
        var resultsTask = _resultDb.Results.CountDocumentsAsync(_ => true, cancellationToken: ct);

        await Task.WhenAll(usersTask, coursesTask, examsTask, attemptsTask, resultsTask);
        return new PlatformReportSummarySnapshot(
            await usersTask, await coursesTask, await examsTask, await attemptsTask, await resultsTask);
    }

    private sealed class UnwoundResultBreakdown
    {
        public QuestionGrade Breakdown { get; set; } = default!;
    }
}
