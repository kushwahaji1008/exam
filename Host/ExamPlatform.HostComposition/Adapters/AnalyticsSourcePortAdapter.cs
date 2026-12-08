using System.Globalization;
using AnalyticsService.Services;
using AuthService.Models;
using CourseService.Models;
using CourseService.Models.V1;
using EnrollmentService.Models;
using ExamAttemptService.Models;
using ExamPlatform.BuildingBlocks.Common;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using ExamService.Models;
using Microsoft.EntityFrameworkCore;
using MongoDB.Driver;
using ProctoringService.Models;
using QuestionBankService.Models;
using ResultService.Models;

namespace ExamPlatform.HostComposition.Adapters;

/// <summary>
/// Implements AnalyticsService's read port inside the Modular Monolith host using strongly typed
/// module schemas, field projections, and server-side MongoDB aggregations instead of raw
/// cross-DB BsonDocument handles or full-collection C# scans.
/// </summary>
public sealed partial class AnalyticsSourcePortAdapter : IAnalyticsSourcePort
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
    private readonly ProctoringService.Services.MongoDbService _proctoringDb;
    private readonly IDbContextFactory<PlatformRelationalDbContext>? _relationalDbFactory;

    public AnalyticsSourcePortAdapter(
        AuthService.Services.MongoDbService authDb,
        ExamService.Services.MongoDbService examDb,
        ExamAttemptService.Services.MongoDbService attemptDb,
        ResultService.Services.MongoDbService resultDb,
        QuestionBankService.Services.MongoDbService questionDb,
        CourseService.Services.MongoDbService courseDb,
        EnrollmentService.Services.MongoDbService enrollmentDb,
        WalletService.Services.MongoDbService walletDb,
        VideoClassesService.Services.MongoDbService videoDb,
        ProctoringService.Services.MongoDbService proctoringDb,
        IDbContextFactory<PlatformRelationalDbContext>? relationalDbFactory = null)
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
        _proctoringDb = proctoringDb;
        _relationalDbFactory = relationalDbFactory;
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

        var seriesEnrollmentAggTask = _enrollmentDb.ExamSeriesEnrollments.Aggregate()
            .Match(e => e.Status == EnrollmentStatus.Active)
            .Group(_ => 1, g => new { Count = g.Count(), Revenue = g.Sum(x => x.CoinsPaid) })
            .FirstOrDefaultAsync(ct);

        await Task.WhenAll(
            totalUsersTask, activeExamsTask, totalExamsTask,
            totalCoursesTask, totalAttemptsTask, enrollmentAggTask, seriesEnrollmentAggTask);

        var enrollmentAgg = await enrollmentAggTask;
        var seriesEnrollmentAgg = await seriesEnrollmentAggTask;
        return new AdminDashboardSnapshot(
            await totalUsersTask,
            await activeExamsTask,
            await totalExamsTask,
            await totalCoursesTask,
            await totalAttemptsTask,
            (enrollmentAgg?.Count ?? 0L) + (seriesEnrollmentAgg?.Count ?? 0L),
            (enrollmentAgg?.Revenue ?? 0m) + (seriesEnrollmentAgg?.Revenue ?? 0m));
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

        var seriesEnrollAggTask = _enrollmentDb.ExamSeriesEnrollments.Aggregate()
            .Match(e => e.Status == EnrollmentStatus.Active)
            .Group(_ => 1, g => new { Count = g.Count(), TotalSales = g.Sum(e => e.CoinsPaid) })
            .FirstOrDefaultAsync(ct);

        await Task.WhenAll(creditAggTask, enrollAggTask, seriesEnrollAggTask);

        var creditAgg = await creditAggTask;
        var enrollAgg = await enrollAggTask;
        var seriesEnrollAgg = await seriesEnrollAggTask;
        return new RevenueStatsSnapshot(
            (enrollAgg?.TotalSales ?? 0m) + (seriesEnrollAgg?.TotalSales ?? 0m),
            creditAgg?.Total ?? 0m,
            (enrollAgg?.Count ?? 0L) + (seriesEnrollAgg?.Count ?? 0L));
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
            .Find(r => r.UserId == userId && r.Status == ResultStatus.Published && !r.IsAwaitingAnswerKey)
            .Project(r => new { r.TotalScore, r.MaxScore, r.IsPassed, r.Breakdown })
            .ToListAsync(ct);

        var peerAvgsTask = _resultDb.Results.Aggregate()
            .Match(r => r.Status == ResultStatus.Published && !r.IsAwaitingAnswerKey)
            .Group(r => r.UserId, g => new
            {
                UserId = g.Key,
                TotalScore = g.Sum(x => x.TotalScore),
                TotalMax = g.Sum(x => x.MaxScore)
            })
            .ToListAsync(ct);

        var enrollmentsTask = _enrollmentDb.Enrollments.CountDocumentsAsync(
            e => e.UserId == userId && e.Status == EnrollmentStatus.Active,
            cancellationToken: ct);
        var seriesEnrollmentsTask = _enrollmentDb.ExamSeriesEnrollments.CountDocumentsAsync(
            e => e.UserId == userId && e.Status == EnrollmentStatus.Active,
            cancellationToken: ct);
        var videoProgressTask = _videoDb.StudentProgress
            .Find(p => p.StudentId == userId)
            .Project(p => p.CompletionPercentage)
            .ToListAsync(ct);
        var subjectsTask = _questionDb.Subjects.Find(_ => true).Project(s => new { s.Id, s.Name }).ToListAsync(ct);
        var topicsTask = _questionDb.Topics.Find(_ => true).Project(t => new { t.Id, t.Name }).ToListAsync(ct);

        await Task.WhenAll(
            attemptTimesTask, studentResultsTask, peerAvgsTask,
            enrollmentsTask, seriesEnrollmentsTask, videoProgressTask,
            subjectsTask, topicsTask);

        var attemptTimes = await attemptTimesTask;
        var results = await studentResultsTask;
        var peerTotals = await peerAvgsTask;
        var videoPcts = await videoProgressTask;
        var subjectNames = (await subjectsTask).ToDictionary(s => s.Id, s => s.Name, StringComparer.OrdinalIgnoreCase);
        var topicNames = (await topicsTask).ToDictionary(t => t.Id, t => t.Name, StringComparer.OrdinalIgnoreCase);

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
                .Project(q => new { q.Id, q.Tags, q.SubjectId, q.TopicId })
                .ToListAsync(ct);

            foreach (var q in qMeta)
            {
                if (!qPerf.TryGetValue(q.Id, out var counts)) continue;
                string? label = null;
                if (!string.IsNullOrWhiteSpace(q.TopicId) && topicNames.TryGetValue(q.TopicId, out var tName) && !string.IsNullOrWhiteSpace(tName))
                    label = tName;
                else if (q.Tags is { Count: > 0 } && !string.IsNullOrWhiteSpace(q.Tags[0]))
                    label = q.Tags[0];
                else if (!string.IsNullOrWhiteSpace(q.SubjectId) && subjectNames.TryGetValue(q.SubjectId, out var sName) && !string.IsNullOrWhiteSpace(sName))
                    label = sName;
                else
                    label = "General";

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
            (await enrollmentsTask) + (await seriesEnrollmentsTask),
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

    public async Task<bool> CanTeacherAccessExamAsync(string examId, string userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId)) return false;

        var exam = await _examDb.Exams
            .Find(e => e.ExamId == examId || e.Id == examId)
            .Project(e => new { e.ExamId, e.CreatedBy, e.CourseId, e.ExamSeriesId })
            .FirstOrDefaultAsync(ct);

        if (exam == null) return true;
        if (string.Equals(exam.CreatedBy, userId, StringComparison.Ordinal)) return true;

        if (!string.IsNullOrWhiteSpace(exam.ExamSeriesId))
        {
            var series = await _examDb.ExamSeries
                .Find(s => s.SeriesId == exam.ExamSeriesId)
                .Project(s => new { s.CreatedBy, s.AssignedTeacherIds })
                .FirstOrDefaultAsync(ct);
            if (series != null && (string.Equals(series.CreatedBy, userId, StringComparison.Ordinal) ||
                                   (series.AssignedTeacherIds?.Contains(userId, StringComparer.Ordinal) ?? false)))
                return true;
        }

        if (!string.IsNullOrWhiteSpace(exam.CourseId))
        {
            var course = await _courseDb.Courses
                .Find(c => c.CourseId == exam.CourseId)
                .Project(c => new { c.CreatedBy, c.InstructorIds })
                .FirstOrDefaultAsync(ct);
            if (course != null && (string.Equals(course.CreatedBy, userId, StringComparison.Ordinal) ||
                                   (course.InstructorIds?.Contains(userId, StringComparer.Ordinal) ?? false)))
                return true;
        }

        if (_relationalDbFactory != null)
        {
            await using var db = await _relationalDbFactory.CreateDbContextAsync(ct);
            if (!string.IsNullOrWhiteSpace(exam.CourseId))
            {
                bool assignedCourse = await db.CourseTeacherAssignments.AsNoTracking()
                    .AnyAsync(a => a.CourseId == exam.CourseId && a.TeacherUserId == userId && a.IsActive, ct);
                if (assignedCourse) return true;
            }
            if (!string.IsNullOrWhiteSpace(exam.ExamSeriesId))
            {
                bool assignedSeries = await db.SeriesTeacherAssignments.AsNoTracking()
                    .AnyAsync(a => a.SeriesId == exam.ExamSeriesId && a.TeacherUserId == userId && a.IsActive, ct);
                if (assignedSeries) return true;
            }
        }

        return false;
    }

    public async Task<AdvancedExamAnalyticsSnapshot?> GetAdvancedExamAnalyticsAsync(string examId, CancellationToken ct = default)
    {
        var exam = await _examDb.Exams
            .Find(e => e.ExamId == examId || e.Id == examId)
            .FirstOrDefaultAsync(ct);
        if (exam == null) return null;

        var canonicalExamId = exam.ExamId;
        var attemptsTask = _attemptDb.ExamAttempts
            .Find(a => a.ExamId == canonicalExamId)
            .Project(a => new { a.Status, a.TimeSpentMinutes })
            .ToListAsync(ct);
        var resultsTask = _resultDb.Results
            .Find(r => r.ExamId == canonicalExamId)
            .Project(r => new { r.TotalScore, r.MaxScore, r.IsPassed, r.Breakdown })
            .ToListAsync(ct);
        var proctoringTask = _proctoringDb.ProctoringSessions
            .Find(s => s.ExamId == canonicalExamId)
            .ToListAsync(ct);

        await Task.WhenAll(attemptsTask, resultsTask, proctoringTask);

        var attempts = await attemptsTask;
        var results = await resultsTask;
        var sessions = await proctoringTask;

        long totalAttempts = attempts.Count;
        long inProgress = attempts.Count(a => a.Status is AttemptStatus.NotStarted or AttemptStatus.InProgress or AttemptStatus.Paused or AttemptStatus.Submitting);
        long completed = attempts.Count(a => a.Status is AttemptStatus.Submitted or AttemptStatus.Evaluated);
        long dropped = attempts.Count(a => a.Status is AttemptStatus.Expired or AttemptStatus.Terminated or AttemptStatus.Invalidated);
        long passedCount = results.Count(r => r.IsPassed);
        long failedCount = Math.Max(0, results.Count - passedCount);

        double completionRate = totalAttempts > 0 ? Math.Round(completed * 100.0 / totalAttempts, 2) : 0;
        double dropoutRate = totalAttempts > 0 ? Math.Round(dropped * 100.0 / totalAttempts, 2) : 0;
        double passRate = results.Count > 0 ? Math.Round(passedCount * 100.0 / results.Count, 2) : 0;

        var completedTimes = attempts
            .Where(a => a.Status is AttemptStatus.Submitted or AttemptStatus.Evaluated)
            .Select(a => (double)a.TimeSpentMinutes)
            .ToList();
        double avgMins = completedTimes.Count > 0 ? Math.Round(completedTimes.Average(), 1) : 0;

        var pcts = results
            .Select(r => r.MaxScore > 0 ? Math.Round((r.TotalScore / r.MaxScore) * 100.0, 2) : 0.0)
            .OrderBy(p => p)
            .ToList();

        double avgScore = results.Count > 0 ? Math.Round(results.Average(r => r.TotalScore), 2) : 0;
        double highScore = results.Count > 0 ? Math.Round(results.Max(r => r.TotalScore), 2) : 0;
        double avgPct = pcts.Count > 0 ? Math.Round(pcts.Average(), 2) : 0;
        double highPct = pcts.Count > 0 ? pcts[^1] : 0;
        double lowPct = pcts.Count > 0 ? pcts[0] : 0;
        double medianPct = ComputeMedian(pcts);

        int[] buckets = new int[5];
        foreach (var pct in pcts)
        {
            int idx = Math.Clamp((int)(pct / 20), 0, 4);
            buckets[idx]++;
        }

        var orderedIds = ExamDisplayIdHelper.BuildOrderedQuestionIds(
            exam.Sections.Select(s => (s.OrderIndex, (IEnumerable<string>)s.QuestionIds)),
            exam.QuestionIds);
        var displayIdMap = ExamDisplayIdHelper.BuildQuestionDisplayIdMap(
            exam.ExamId,
            exam.Sections.Select(s => (s.OrderIndex, (IEnumerable<string>)s.QuestionIds)),
            exam.QuestionIds);

        var qSectionTitle = new Dictionary<string, (string SectionId, string SectionTitle, int OrderIndex, double MarksPerQ)>(StringComparer.Ordinal);
        double defaultMpq = exam.DefaultMarksPerQuestion > 0 ? exam.DefaultMarksPerQuestion : 1.0;
        foreach (var sec in exam.Sections.OrderBy(s => s.OrderIndex))
        {
            double mpq = sec.MarksPerQuestion > 0 ? sec.MarksPerQuestion : defaultMpq;
            foreach (var qId in sec.QuestionIds)
            {
                if (!string.IsNullOrWhiteSpace(qId) && !qSectionTitle.ContainsKey(qId))
                    qSectionTitle[qId] = (sec.Id, sec.Title, sec.OrderIndex, mpq);
            }
        }

        var qAgg = new Dictionary<string, (int App, int Correct, int Wrong, int Skipped, double NegDed, string SecTitle)>(StringComparer.Ordinal);
        var sAgg = new Dictionary<string, (string Title, int Order, int Att, int Corr, int Wrong, int Unatt, double MarksSum, double NegDed)>(StringComparer.Ordinal);

        foreach (var qId in orderedIds)
        {
            var secInfo = qSectionTitle.TryGetValue(qId, out var s)
                ? s
                : ("general", "General", 999, defaultMpq);
            qAgg[qId] = (0, 0, 0, 0, 0, secInfo.Item2);
        }

        foreach (var sec in exam.Sections.OrderBy(s => s.OrderIndex))
            sAgg[sec.Id] = (sec.Title, sec.OrderIndex, 0, 0, 0, 0, 0, 0);

        foreach (var res in results)
        {
            foreach (var item in res.Breakdown ?? Enumerable.Empty<QuestionGrade>())
            {
                if (string.IsNullOrWhiteSpace(item.QuestionId)) continue;
                var fallbackSec = qSectionTitle.TryGetValue(item.QuestionId, out var sInfo)
                    ? sInfo
                    : (string.IsNullOrWhiteSpace(item.SectionId) ? "general" : item.SectionId,
                       string.IsNullOrWhiteSpace(item.SectionTitle) ? "General" : item.SectionTitle,
                       item.SectionOrderIndex,
                       item.MaxScore > 0 ? item.MaxScore : defaultMpq);

                var qa = qAgg.GetValueOrDefault(item.QuestionId, (0, 0, 0, 0, 0, fallbackSec.Item2));
                qa.App++;
                if (!item.Attempted) qa.Skipped++;
                else if (item.IsCorrect) qa.Correct++;
                else qa.Wrong++;
                if (item.Score < 0) qa.NegDed += Math.Abs(item.Score);
                qAgg[item.QuestionId] = qa;

                var sa = sAgg.GetValueOrDefault(fallbackSec.Item1, (fallbackSec.Item2, fallbackSec.Item3, 0, 0, 0, 0, 0, 0));
                if (!item.Attempted) sa.Unatt++;
                else
                {
                    sa.Att++;
                    if (item.IsCorrect) sa.Corr++;
                    else sa.Wrong++;
                }
                sa.MarksSum += item.Score;
                if (item.Score < 0) sa.NegDed += Math.Abs(item.Score);
                sAgg[fallbackSec.Item1] = sa;
            }
        }

        var secItems = new List<AdvancedSectionAnalyticsItem>();
        foreach (var kvp in sAgg.OrderBy(x => x.Value.Order))
        {
            var matchedSec = exam.Sections.FirstOrDefault(s => s.Id == kvp.Key);
            int qCount = matchedSec?.QuestionIds.Distinct().Count() ?? orderedIds.Count(id => !qSectionTitle.ContainsKey(id));
            double mpq = matchedSec != null && matchedSec.MarksPerQuestion > 0 ? matchedSec.MarksPerQuestion : defaultMpq;
            double maxSecMarks = Math.Round(qCount * mpq, 2);
            double acc = kvp.Value.Att > 0 ? Math.Round(kvp.Value.Corr * 100.0 / kvp.Value.Att, 2) : 0;
            double avgEarned = results.Count > 0 ? Math.Round(kvp.Value.MarksSum / results.Count, 2) : 0;

            secItems.Add(new AdvancedSectionAnalyticsItem(
                kvp.Key,
                kvp.Value.Title,
                kvp.Value.Order,
                qCount,
                maxSecMarks,
                kvp.Value.Att,
                kvp.Value.Corr,
                kvp.Value.Wrong,
                kvp.Value.Unatt,
                acc,
                avgEarned,
                Math.Round(kvp.Value.NegDed, 2)));
        }

        var qItems = orderedIds
            .Select((qId, idx) =>
            {
                var qa = qAgg.GetValueOrDefault(qId);
                double acc = qa.App > 0 ? Math.Round(qa.Correct * 100.0 / qa.App, 2) : 0;
                double skip = qa.App > 0 ? Math.Round(qa.Skipped * 100.0 / qa.App, 2) : 0;
                return new AdvancedQuestionAnalyticsItem(
                    qId,
                    displayIdMap.GetValueOrDefault(qId, ExamDisplayIdHelper.FormatQuestionDisplayId(exam.ExamId, idx + 1)),
                    string.IsNullOrWhiteSpace(qa.SecTitle) ? "General" : qa.SecTitle,
                    qa.App,
                    qa.Correct,
                    qa.Wrong,
                    qa.Skipped,
                    acc,
                    skip,
                    Math.Round(qa.NegDed, 2));
            })
            .OrderBy(x => x.AccuracyPercentage)
            .ThenByDescending(x => x.WrongCount)
            .ToList();

        var proctoring = AggregateProctoringSummary(sessions);

        return new AdvancedExamAnalyticsSnapshot(
            exam.ExamId,
            exam.Title,
            exam.CreatedBy,
            orderedIds.Count,
            exam.TotalMarks,
            exam.PassingMarks,
            totalAttempts,
            inProgress,
            completed,
            dropped,
            results.Count,
            passedCount,
            failedCount,
            passRate,
            completionRate,
            dropoutRate,
            avgScore,
            highScore,
            pcts.Count > 0 ? Math.Round(results.Min(r => r.TotalScore), 2) : 0,
            avgPct,
            medianPct,
            avgMins,
            buckets,
            secItems,
            qItems,
            proctoring);
    }

    public async Task<TeacherAdvancedAnalyticsSnapshot> GetTeacherAdvancedAnalyticsAsync(
        string teacherUserId,
        CancellationToken ct = default)
    {
        List<string> assignedCourseIds = new();
        List<string> assignedSeriesIds = new();
        if (_relationalDbFactory != null)
        {
            await using var db = await _relationalDbFactory.CreateDbContextAsync(ct);
            assignedCourseIds = await db.CourseTeacherAssignments.AsNoTracking()
                .Where(a => a.TeacherUserId == teacherUserId && a.IsActive)
                .Select(a => a.CourseId)
                .ToListAsync(ct);
            assignedSeriesIds = await db.SeriesTeacherAssignments.AsNoTracking()
                .Where(a => a.TeacherUserId == teacherUserId && a.IsActive)
                .Select(a => a.SeriesId)
                .ToListAsync(ct);
        }

        var courseFilter = Builders<Course>.Filter.Or(
            Builders<Course>.Filter.Eq(c => c.CreatedBy, teacherUserId),
            Builders<Course>.Filter.AnyEq(c => c.InstructorIds, teacherUserId),
            assignedCourseIds.Count > 0
                ? Builders<Course>.Filter.In(c => c.CourseId, assignedCourseIds)
                : Builders<Course>.Filter.Where(_ => false));

        var seriesFilter = Builders<ExamSeries>.Filter.Or(
            Builders<ExamSeries>.Filter.Eq(s => s.CreatedBy, teacherUserId),
            Builders<ExamSeries>.Filter.AnyEq(s => s.AssignedTeacherIds, teacherUserId),
            assignedSeriesIds.Count > 0
                ? Builders<ExamSeries>.Filter.In(s => s.SeriesId, assignedSeriesIds)
                : Builders<ExamSeries>.Filter.Where(_ => false));

        var coursesTask = _courseDb.Courses
            .Find(courseFilter)
            .Project(c => new CourseProjection(c.CourseId, c.Title, c.Status.ToString(), c.CreatedBy, c.EnrollmentCount))
            .ToListAsync(ct);
        var seriesTask = _examDb.ExamSeries
            .Find(seriesFilter)
            .Project(s => new SeriesProjection(s.SeriesId, s.Title, s.IsPublished, s.ExamIds.Count, s.CreatedBy))
            .ToListAsync(ct);

        await Task.WhenAll(coursesTask, seriesTask);

        var courses = await coursesTask;
        var seriesList = await seriesTask;

        var courseIds = courses.Select(c => c.CourseId).ToList();
        var seriesIds = seriesList.Select(s => s.SeriesId).ToList();

        var examFilter = Builders<Exam>.Filter.Or(
            Builders<Exam>.Filter.Eq(e => e.CreatedBy, teacherUserId),
            courseIds.Count > 0 ? Builders<Exam>.Filter.In(e => e.CourseId, courseIds) : Builders<Exam>.Filter.Where(_ => false),
            seriesIds.Count > 0 ? Builders<Exam>.Filter.In(e => e.ExamSeriesId, seriesIds) : Builders<Exam>.Filter.Where(_ => false));

        var exams = await _examDb.Exams
            .Find(examFilter)
            .Project(e => new ExamProjection(e.ExamId, e.CourseId, e.Title, e.Status.ToString(), e.CreatedBy))
            .ToListAsync(ct);

        var examIds = exams.Select(e => e.ExamId).ToList();
        var assessmentsTask = courseIds.Count > 0
            ? _courseDb.CourseAssessments
                .Find(a => courseIds.Contains(a.CourseId) && !a.IsArchived)
                .Project(a => a.CourseId)
                .ToListAsync(ct)
            : Task.FromResult(new List<string>());

        var courseEnrTask = courseIds.Count > 0
            ? _enrollmentDb.Enrollments
                .Find(e => courseIds.Contains(e.CourseId) && e.Status == EnrollmentStatus.Active)
                .Project(e => new EnrollmentCoinProjection(e.CourseId, e.CoinsPaid, e.EnrolledAt))
                .ToListAsync(ct)
            : Task.FromResult(new List<EnrollmentCoinProjection>());

        var seriesEnrTask = seriesIds.Count > 0
            ? _enrollmentDb.ExamSeriesEnrollments
                .Find(e => seriesIds.Contains(e.SeriesId) && e.Status == EnrollmentStatus.Active)
                .Project(e => new EnrollmentCoinProjection(e.SeriesId, e.CoinsPaid, e.EnrolledAt))
                .ToListAsync(ct)
            : Task.FromResult(new List<EnrollmentCoinProjection>());

        var attemptsTask = examIds.Count > 0
            ? _attemptDb.ExamAttempts
                .Find(a => examIds.Contains(a.ExamId))
                .Project(a => new AttemptMetricsProjection(a.ExamId, a.Status, a.StartedAt, a.TimeSpentMinutes))
                .ToListAsync(ct)
            : Task.FromResult(new List<AttemptMetricsProjection>());

        var resultsTask = examIds.Count > 0
            ? _resultDb.Results
                .Find(r => examIds.Contains(r.ExamId))
                .Project(r => new ResultMetricsProjection(r.ExamId, r.TotalScore, r.MaxScore, r.IsPassed))
                .ToListAsync(ct)
            : Task.FromResult(new List<ResultMetricsProjection>());

        var certTask = examIds.Count > 0
            ? _resultDb.Certificates.CountDocumentsAsync(c => examIds.Contains(c.ExamId), cancellationToken: ct)
            : Task.FromResult(0L);

        var procTask = examIds.Count > 0
            ? _proctoringDb.ProctoringSessions
                .Find(p => examIds.Contains(p.ExamId))
                .Project(p => new ProctoringAlertProjection(p.ExamId, p.Status, p.TotalViolations))
                .ToListAsync(ct)
            : Task.FromResult(new List<ProctoringAlertProjection>());

        await Task.WhenAll(courseEnrTask, seriesEnrTask, attemptsTask, resultsTask, certTask, procTask, assessmentsTask);

        var courseEnrollments = await courseEnrTask;
        var seriesEnrollments = await seriesEnrTask;
        var attempts = await attemptsTask;
        var results = await resultsTask;
        var procSessions = await procTask;
        var assessmentsByCourse = (await assessmentsTask)
            .GroupBy(cid => cid, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        var courseMetrics = BuildCourseMetrics(courses, exams, courseEnrollments, assessmentsByCourse);
        var seriesMetrics = BuildSeriesMetrics(seriesList, seriesEnrollments);
        var examMetrics = BuildExamSummaryItems(exams, attempts, results, procSessions);
        var trend = BuildDailyTrend14Days(attempts, courseEnrollments.Concat(seriesEnrollments));

        double passRate = results.Count > 0 ? Math.Round(results.Count(r => r.IsPassed) * 100.0 / results.Count, 2) : 0;
        double avgPct = results.Count > 0
            ? Math.Round(results.Average(r => r.MaxScore > 0 ? (r.TotalScore / r.MaxScore) * 100.0 : 0.0), 2)
            : 0;
        long totalAlerts = procSessions.Count(s => s.Status is SessionStatus.Flagged or SessionStatus.Suspended || s.TotalViolations > 0);

        return new TeacherAdvancedAnalyticsSnapshot(
            teacherUserId,
            courses.Count,
            courses.Count(c => string.Equals(c.Status, "Published", StringComparison.OrdinalIgnoreCase)),
            seriesList.Count,
            exams.Count,
            exams.Count(e => e.Status == ExamStatus.Active.ToString()),
            courseEnrollments.Count + seriesEnrollments.Count,
            courseEnrollments.Sum(e => e.CoinsPaid) + seriesEnrollments.Sum(e => e.CoinsPaid),
            attempts.Count,
            results.Count,
            passRate,
            avgPct,
            await certTask,
            totalAlerts,
            courseMetrics,
            seriesMetrics,
            examMetrics,
            trend);
    }

    public async Task<AdminAdvancedAnalyticsSnapshot> GetAdminAdvancedAnalyticsAsync(CancellationToken ct = default)
    {
        var todayUtc = DateTime.UtcNow.Date;
        var weekAgoUtc = DateTime.UtcNow.AddDays(-7);

        var usersTask = _authDb.Users
            .Find(u => !u.IsDeleted)
            .Project(u => new UserProjection(u.UserId, u.FullName, u.Role, u.CreatedAt, u.LastLoginAt))
            .ToListAsync(ct);
        var coursesTask = _courseDb.Courses
            .Find(_ => true)
            .Project(c => new CourseProjection(c.CourseId, c.Title, c.Status.ToString(), c.CreatedBy, c.EnrollmentCount))
            .ToListAsync(ct);
        var seriesTask = _examDb.ExamSeries
            .Find(_ => true)
            .Project(s => new SeriesProjection(s.SeriesId, s.Title, s.IsPublished, s.ExamIds.Count, s.CreatedBy))
            .ToListAsync(ct);
        var examsTask = _examDb.Exams
            .Find(_ => true)
            .Project(e => new ExamProjection(e.ExamId, e.CourseId, e.Title, e.Status.ToString(), e.CreatedBy))
            .ToListAsync(ct);
        var questionsTask = _questionDb.Questions.CountDocumentsAsync(q => q.IsActive, cancellationToken: ct);
        var courseEnrTask = _enrollmentDb.Enrollments
            .Find(e => e.Status == EnrollmentStatus.Active)
            .Project(e => new EnrollmentCoinProjection(e.CourseId, e.CoinsPaid, e.EnrolledAt))
            .ToListAsync(ct);
        var seriesEnrTask = _enrollmentDb.ExamSeriesEnrollments
            .Find(e => e.Status == EnrollmentStatus.Active)
            .Project(e => new EnrollmentCoinProjection(e.SeriesId, e.CoinsPaid, e.EnrolledAt))
            .ToListAsync(ct);
        var walletCreditsTask = _walletDb.WalletTransactions.Aggregate()
            .Match(t => t.Type == "CREDIT")
            .Group(_ => 1, g => new { Sum = g.Sum(x => x.Amount) })
            .FirstOrDefaultAsync(ct);
        var walletDebitsTask = _walletDb.WalletTransactions.Aggregate()
            .Match(t => t.Type == "DEBIT")
            .Group(_ => 1, g => new { Sum = g.Sum(x => x.Amount) })
            .FirstOrDefaultAsync(ct);
        var certTask = _resultDb.Certificates.CountDocumentsAsync(_ => true, cancellationToken: ct);
        var attemptsTask = _attemptDb.ExamAttempts
            .Find(_ => true)
            .Project(a => new AttemptMetricsProjection(a.ExamId, a.Status, a.StartedAt, a.TimeSpentMinutes))
            .ToListAsync(ct);
        var resultsTask = _resultDb.Results
            .Find(_ => true)
            .Project(r => new ResultMetricsProjection(r.ExamId, r.TotalScore, r.MaxScore, r.IsPassed))
            .ToListAsync(ct);
        var procTask = _proctoringDb.ProctoringSessions.Find(_ => true).ToListAsync(ct);
        var assessmentsTask = _courseDb.CourseAssessments
            .Find(a => !a.IsArchived)
            .Project(a => a.CourseId)
            .ToListAsync(ct);

        await Task.WhenAll(
            usersTask, coursesTask, seriesTask, examsTask, questionsTask,
            courseEnrTask, seriesEnrTask, walletCreditsTask, walletDebitsTask,
            certTask, attemptsTask, resultsTask, procTask, assessmentsTask);

        var users = await usersTask;
        var courses = await coursesTask;
        var seriesList = await seriesTask;
        var exams = await examsTask;
        var courseEnrs = await courseEnrTask;
        var seriesEnrs = await seriesEnrTask;
        var attempts = await attemptsTask;
        var results = await resultsTask;
        var procSessions = await procTask;
        var assessmentsByCourse = (await assessmentsTask)
            .GroupBy(cid => cid, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        var procSummary = AggregateProctoringSummary(procSessions);
        var procProjections = procSessions
            .Select(s => new ProctoringAlertProjection(s.ExamId, s.Status, s.TotalViolations))
            .ToList();

        var topCourses = BuildCourseMetrics(courses, exams, courseEnrs, assessmentsByCourse).Take(10).ToList();
        var topSeries = BuildSeriesMetrics(seriesList, seriesEnrs).Take(10).ToList();
        var topExams = BuildExamSummaryItems(exams, attempts, results, procProjections).Take(10).ToList();
        var trend = BuildDailyTrend14Days(attempts, courseEnrs.Concat(seriesEnrs));

        var teachers = users.Where(u => u.Role == UserRole.Teacher).ToList();
        var teacherBreakdown = teachers
            .Select(t =>
            {
                var tCourses = courses.Count(c => c.CreatedBy == t.UserId);
                var tExams = exams.Where(e => e.CreatedBy == t.UserId).Select(e => e.ExamId).ToHashSet(StringComparer.Ordinal);
                var tAttempts = attempts.Count(a => tExams.Contains(a.ExamId));
                var tResults = results.Where(r => tExams.Contains(r.ExamId)).ToList();
                double tPassRate = tResults.Count > 0
                    ? Math.Round(tResults.Count(r => r.IsPassed) * 100.0 / tResults.Count, 2)
                    : 0;
                return new TeacherPerformanceSummaryItem(
                    t.UserId,
                    t.FullName,
                    tCourses,
                    tExams.Count,
                    tAttempts,
                    tPassRate);
            })
            .OrderByDescending(x => x.TotalAttempts)
            .ThenByDescending(x => x.ExamsCount)
            .Take(15)
            .ToList();

        long inProgress = attempts.Count(a => a.Status is AttemptStatus.NotStarted or AttemptStatus.InProgress or AttemptStatus.Paused or AttemptStatus.Submitting);
        long submitted = attempts.Count(a => a.Status is AttemptStatus.Submitted or AttemptStatus.Evaluated);
        long dropped = attempts.Count(a => a.Status is AttemptStatus.Expired or AttemptStatus.Terminated or AttemptStatus.Invalidated);
        double passRate = results.Count > 0 ? Math.Round(results.Count(r => r.IsPassed) * 100.0 / results.Count, 2) : 0;
        double avgPct = results.Count > 0
            ? Math.Round(results.Average(r => r.MaxScore > 0 ? (r.TotalScore / r.MaxScore) * 100.0 : 0.0), 2)
            : 0;

        return new AdminAdvancedAnalyticsSnapshot(
            users.Count,
            users.Count(u => u.Role == UserRole.Student),
            teachers.Count,
            users.Count(u => u.Role is UserRole.Admin or UserRole.SuperAdmin),
            users.Count(u => u.CreatedAt >= weekAgoUtc),
            users.Count(u => u.LastLoginAt >= todayUtc),
            courses.Count,
            courses.Count(c => string.Equals(c.Status, "Published", StringComparison.OrdinalIgnoreCase)),
            seriesList.Count,
            exams.Count,
            exams.Count(e => e.Status == ExamStatus.Active.ToString()),
            await questionsTask,
            courseEnrs.Count + seriesEnrs.Count,
            courseEnrs.Sum(e => e.CoinsPaid),
            seriesEnrs.Sum(e => e.CoinsPaid),
            (await walletCreditsTask)?.Sum ?? 0m,
            (await walletDebitsTask)?.Sum ?? 0m,
            await certTask,
            attempts.Count,
            inProgress,
            submitted,
            results.Count,
            dropped,
            passRate,
            avgPct,
            procSummary.TotalSessions,
            procSummary.FlaggedSessions + procSummary.SuspendedSessions,
            procSummary.TotalViolations,
            procSummary.ViolationsByType,
            topCourses,
            topSeries,
            topExams,
            teacherBreakdown,
            trend);
    }

    private static double ComputeMedian(List<double> sorted)
    {
        if (sorted.Count == 0) return 0;
        int mid = sorted.Count / 2;
        if (sorted.Count % 2 == 1) return Math.Round(sorted[mid], 2);
        return Math.Round((sorted[mid - 1] + sorted[mid]) / 2.0, 2);
    }

    private static ExamProctoringAnalyticsSummary AggregateProctoringSummary(IReadOnlyList<ProctoringSession> sessions)
    {
        if (sessions.Count == 0)
            return new ExamProctoringAnalyticsSummary(0, 0, 0, 0, 0, new Dictionary<string, int>());

        var byType = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        void AddCount(string key, int count)
        {
            if (count <= 0) return;
            byType[key] = byType.GetValueOrDefault(key) + count;
        }

        foreach (var s in sessions)
        {
            AddCount("TabSwitch", s.TabSwitchCount);
            AddCount("MultipleFaces", s.MultipleFacesDetected);
            AddCount("NoFaceDetected", s.NoFaceDetectedCount);
            AddCount("SuspiciousMovement", s.SuspiciousMovementCount);
            AddCount("AudioAnomaly", s.AudioAnomaliesCount);
            AddCount("NetworkDisconnect", s.NetworkDisconnectCount);
        }

        return new ExamProctoringAnalyticsSummary(
            sessions.Count,
            sessions.Count(s => s.Status == SessionStatus.Flagged),
            sessions.Count(s => s.Status == SessionStatus.Suspended),
            sessions.Sum(s => s.TotalViolations),
            Math.Round(sessions.Average(s => s.RiskScore), 2),
            byType);
    }

    private static List<AnalyticsCourseMetricItem> BuildCourseMetrics(
        List<CourseProjection> courses,
        List<ExamProjection> exams,
        List<EnrollmentCoinProjection> enrollments,
        Dictionary<string, int>? assessmentsByCourse = null)
    {
        var enrByCourse = enrollments
            .GroupBy(e => e.TargetId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (Count: (long)g.Count(), Revenue: g.Sum(x => x.CoinsPaid)), StringComparer.Ordinal);
        var examsByCourse = exams
            .Where(e => !string.IsNullOrWhiteSpace(e.CourseId))
            .GroupBy(e => e.CourseId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        return courses
            .Select(c =>
            {
                var enr = enrByCourse.GetValueOrDefault(c.CourseId);
                int assessmentCount = assessmentsByCourse?.GetValueOrDefault(c.CourseId) ?? 0;
                return new AnalyticsCourseMetricItem(
                    c.CourseId,
                    c.Title,
                    c.Status,
                    Math.Max(c.EnrollmentCount, enr.Count),
                    enr.Revenue,
                    examsByCourse.GetValueOrDefault(c.CourseId) + assessmentCount);
            })
            .OrderByDescending(x => x.Enrollments)
            .ThenByDescending(x => x.RevenueCoins)
            .ToList();
    }

    private static List<AnalyticsSeriesMetricItem> BuildSeriesMetrics(
        List<SeriesProjection> seriesList,
        List<EnrollmentCoinProjection> enrollments)
    {
        var enrBySeries = enrollments
            .GroupBy(e => e.TargetId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (Count: (long)g.Count(), Revenue: g.Sum(x => x.CoinsPaid)), StringComparer.Ordinal);

        return seriesList
            .Select(s =>
            {
                var enr = enrBySeries.GetValueOrDefault(s.SeriesId);
                return new AnalyticsSeriesMetricItem(
                    s.SeriesId,
                    s.Title,
                    s.IsPublished,
                    enr.Count,
                    enr.Revenue,
                    s.ExamCount);
            })
            .OrderByDescending(x => x.Enrollments)
            .ThenByDescending(x => x.RevenueCoins)
            .ToList();
    }

    private static List<AnalyticsExamSummaryItem> BuildExamSummaryItems(
        List<ExamProjection> exams,
        List<AttemptMetricsProjection> attempts,
        List<ResultMetricsProjection> results,
        List<ProctoringAlertProjection> proctoring)
    {
        var attByExam = attempts
            .GroupBy(a => a.ExamId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var resByExam = results
            .GroupBy(r => r.ExamId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var procByExam = proctoring
            .GroupBy(p => p.ExamId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(s => s.Status is SessionStatus.Flagged or SessionStatus.Suspended || s.TotalViolations > 0), StringComparer.Ordinal);

        return exams
            .Select(e =>
            {
                var exAtt = attByExam.GetValueOrDefault(e.ExamId) ?? new List<AttemptMetricsProjection>();
                var exRes = resByExam.GetValueOrDefault(e.ExamId) ?? new List<ResultMetricsProjection>();
                var completed = exAtt.Where(a => a.Status is AttemptStatus.Submitted or AttemptStatus.Evaluated).ToList();
                long passed = exRes.Count(r => r.IsPassed);
                double passRate = exRes.Count > 0 ? Math.Round(passed * 100.0 / exRes.Count, 2) : 0;
                double avgPct = exRes.Count > 0
                    ? Math.Round(exRes.Average(r => r.MaxScore > 0 ? (r.TotalScore / r.MaxScore) * 100.0 : 0.0), 2)
                    : 0;
                double avgMins = completed.Count > 0 ? Math.Round(completed.Average(a => (double)a.TimeSpentMinutes), 1) : 0;

                return new AnalyticsExamSummaryItem(
                    e.ExamId,
                    e.Title,
                    e.Status,
                    exAtt.Count,
                    completed.Count,
                    exRes.Count,
                    passed,
                    passRate,
                    avgPct,
                    avgMins,
                    procByExam.GetValueOrDefault(e.ExamId));
            })
            .OrderByDescending(x => x.TotalAttempts)
            .ThenBy(x => x.Title)
            .ToList();
    }

    private static List<DailyActivityPoint> BuildDailyTrend14Days(
        IEnumerable<AttemptMetricsProjection> attempts,
        IEnumerable<EnrollmentCoinProjection> enrollments)
    {
        var today = DateTime.UtcNow.Date;
        var days = Enumerable.Range(0, 14).Select(i => today.AddDays(-13 + i)).ToList();

        var attByDay = attempts
            .Where(a => a.StartedAt >= days[0])
            .GroupBy(a => a.StartedAt.Date)
            .ToDictionary(g => g.Key, g => (Total: (long)g.Count(), Completed: (long)g.Count(x => x.Status is AttemptStatus.Submitted or AttemptStatus.Evaluated)));

        var enrByDay = enrollments
            .Where(e => e.EnrolledAt >= days[0])
            .GroupBy(e => e.EnrolledAt.Date)
            .ToDictionary(g => g.Key, g => (Count: (long)g.Count(), Coins: g.Sum(x => x.CoinsPaid)));

        return days.Select(d =>
        {
            var att = attByDay.GetValueOrDefault(d);
            var enr = enrByDay.GetValueOrDefault(d);
            return new DailyActivityPoint(
                d.ToString("yyyy-MM-dd"),
                att.Total,
                att.Completed,
                enr.Count,
                enr.Coins);
        }).ToList();
    }

    private sealed record UserProjection(string UserId, string FullName, UserRole Role, DateTime CreatedAt, DateTime? LastLoginAt);
    private sealed record CourseProjection(string CourseId, string Title, string Status, string CreatedBy, int EnrollmentCount);
    private sealed record SeriesProjection(string SeriesId, string Title, bool IsPublished, int ExamCount, string CreatedBy);
    private sealed record ExamProjection(string ExamId, string CourseId, string Title, string Status, string CreatedBy);
    private sealed record EnrollmentCoinProjection(string TargetId, decimal CoinsPaid, DateTime EnrolledAt);
    private sealed record AttemptMetricsProjection(string ExamId, AttemptStatus Status, DateTime StartedAt, int TimeSpentMinutes);
    private sealed record ResultMetricsProjection(string ExamId, double TotalScore, double MaxScore, bool IsPassed);
    private sealed record ProctoringAlertProjection(string ExamId, SessionStatus Status, int TotalViolations);

    private sealed class UnwoundResultBreakdown
    {
        public QuestionGrade Breakdown { get; set; } = default!;
    }
}
