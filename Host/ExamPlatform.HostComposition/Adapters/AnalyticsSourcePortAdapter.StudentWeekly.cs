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
using QuestionBankService.Models;
using ResultService.Models;

namespace ExamPlatform.HostComposition.Adapters;

public sealed partial class AnalyticsSourcePortAdapter
{
    private sealed class TaxonomyAccumulator
    {
        public string Key { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string SubjectId { get; set; } = string.Empty;
        public string SubjectName { get; set; } = "General";
        public int QuestionsTotal { get; set; }
        public int AttemptedCount { get; set; }
        public int CorrectCount { get; set; }
        public int IncorrectCount { get; set; }
        public int UnattemptedCount { get; set; }
        public double MarksScored { get; set; }
        public double MaxMarks { get; set; }
        public int TimeSpentSeconds { get; set; }

        public void Record(bool attempted, bool isCorrect, double score, double maxScore, int seconds)
        {
            QuestionsTotal++;
            if (attempted)
            {
                AttemptedCount++;
                if (isCorrect) CorrectCount++;
                else IncorrectCount++;
            }
            else
            {
                UnattemptedCount++;
            }

            MarksScored += score;
            MaxMarks += maxScore;
            if (seconds > 0) TimeSpentSeconds += seconds;
        }
    }

    private sealed record QuestionObservation(
        string WeekKey,
        string QuestionId,
        string SubjectId,
        string SubjectName,
        string ChapterId,
        string ChapterName,
        string TopicId,
        string TopicName,
        bool Attempted,
        bool IsCorrect,
        double MarksScored,
        double MaxMarks,
        int TimeSpentSeconds);

    private sealed record HistoryObservation(
        string WeekKey,
        string RecordId,
        string SourceType,
        string Title,
        string Subtitle,
        DateTime DateUtc,
        double MarksScored,
        double MaxMarks,
        double Percentage,
        double AccuracyPercentage,
        int CorrectCount,
        int IncorrectCount,
        int UnattemptedCount,
        int TimeSpentMinutes,
        bool Passed,
        double? Percentile);

    private sealed record StudyDayInfo(string WeekKey, int StudySeconds);

    private static string GetIsoWeekKey(DateTime utcDate)
    {
        var d = utcDate.Kind == DateTimeKind.Utc ? utcDate : DateTime.SpecifyKind(utcDate, DateTimeKind.Utc);
        int year = ISOWeek.GetYear(d);
        int week = ISOWeek.GetWeekOfYear(d);
        return $"{year:D4}-W{week:D2}";
    }

    private static bool TryParseIsoWeekRange(string? weekKey, out DateTime startUtc, out DateTime endUtc, out string normalizedKey)
    {
        startUtc = default;
        endUtc = default;
        normalizedKey = string.Empty;
        if (string.IsNullOrWhiteSpace(weekKey)) return false;

        var parts = weekKey.Trim().ToUpperInvariant().Split("-W");
        if (parts.Length != 2 ||
            !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int year) ||
            !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int week) ||
            week < 1 || week > 53)
        {
            return false;
        }

        try
        {
            int maxWeeks = ISOWeek.GetWeeksInYear(year);
            if (week > maxWeeks) return false;
            startUtc = DateTime.SpecifyKind(ISOWeek.ToDateTime(year, week, DayOfWeek.Monday), DateTimeKind.Utc);
            endUtc = startUtc.AddDays(7);
            normalizedKey = $"{year:D4}-W{week:D2}";
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static (DateTime StartUtc, DateTime EndUtc, string Label) DescribeIsoWeek(string weekKey)
    {
        if (!TryParseIsoWeekRange(weekKey, out var startUtc, out var endUtc, out _))
        {
            var now = DateTime.UtcNow;
            var fallbackKey = GetIsoWeekKey(now);
            TryParseIsoWeekRange(fallbackKey, out startUtc, out endUtc, out _);
        }

        var endInclusive = endUtc.AddDays(-1);
        string label = startUtc.Year == endInclusive.Year
            ? $"{startUtc:MMM dd} - {endInclusive:MMM dd, yyyy}"
            : $"{startUtc:MMM dd, yyyy} - {endInclusive:MMM dd, yyyy}";
        return (startUtc, endUtc, label);
    }

    public async Task<StudentCompleteAnalyticsSnapshot?> GetStudentCompleteAnalyticsAsync(
        string userId,
        string? weekKey = null,
        string? compareWeekKey = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId)) return null;

        var userTask = _authDb.Users
            .Find(u => u.UserId == userId)
            .Project(u => new { u.UserId, u.FullName })
            .FirstOrDefaultAsync(ct);

        var resultsTask = _resultDb.Results
            .Find(r => r.UserId == userId && r.Status == ResultStatus.Published && !r.IsAwaitingAnswerKey)
            .ToListAsync(ct);

        var attemptsTask = _attemptDb.ExamAttempts
            .Find(a => a.StudentId == userId)
            .Project(a => new
            {
                a.Id,
                a.ExamId,
                a.StartedAt,
                a.SubmittedAt,
                a.TimeSpentMinutes,
                a.QuestionTimeSpentSeconds
            })
            .ToListAsync(ct);

        var assessmentAttemptsTask = _courseDb.CourseAssessmentAttempts
            .Find(a => a.UserId == userId && a.Status == "Submitted")
            .ToListAsync(ct);

        var coursePracticeTask = _courseDb.PracticeTestSessions
            .Find(p => p.UserId == userId && p.Status == "Completed")
            .ToListAsync(ct);

        var seriesPracticeTask = _examDb.SeriesPracticeTestSessions
            .Find(p => p.UserId == userId && p.Status == "Completed")
            .ToListAsync(ct);

        var enrollmentsTask = _enrollmentDb.Enrollments
            .CountDocumentsAsync(e => e.UserId == userId && e.Status == EnrollmentStatus.Active, cancellationToken: ct);
        var seriesEnrollmentsTask = _enrollmentDb.ExamSeriesEnrollments
            .CountDocumentsAsync(e => e.UserId == userId && e.Status == EnrollmentStatus.Active, cancellationToken: ct);

        var videoProgressTask = _videoDb.StudentProgress
            .Find(p => p.StudentId == userId)
            .Project(p => p.CompletionPercentage)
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

        var subjectsTask = _questionDb.Subjects.Find(_ => true).Project(s => new { s.Id, s.Name }).ToListAsync(ct);
        var chaptersTask = _questionDb.Chapters.Find(_ => true).Project(c => new { c.Id, c.Name, c.SubjectId }).ToListAsync(ct);
        var topicsTask = _questionDb.Topics.Find(_ => true).Project(t => new { t.Id, t.Name, t.SubjectId }).ToListAsync(ct);

        await Task.WhenAll(
            userTask, resultsTask, attemptsTask, assessmentAttemptsTask,
            coursePracticeTask, seriesPracticeTask, enrollmentsTask, seriesEnrollmentsTask,
            videoProgressTask, peerAvgsTask, subjectsTask, chaptersTask, topicsTask);

        var user = await userTask;
        var results = await resultsTask;
        var attempts = await attemptsTask;
        var assessments = await assessmentAttemptsTask;
        var coursePractices = await coursePracticeTask;
        var seriesPractices = await seriesPracticeTask;
        var videoPcts = await videoProgressTask;
        var peerTotals = await peerAvgsTask;

        var subjectNames = (await subjectsTask).ToDictionary(s => s.Id, s => s.Name, StringComparer.OrdinalIgnoreCase);
        var chapterMeta = (await chaptersTask).ToDictionary(c => c.Id, c => (c.Name, c.SubjectId), StringComparer.OrdinalIgnoreCase);
        var topicMeta = (await topicsTask).ToDictionary(t => t.Id, t => (t.Name, t.SubjectId), StringComparer.OrdinalIgnoreCase);

        var studyDays = new List<StudyDayInfo>();
        double sqlCourseCompletionAvg = -1;
        if (_relationalDbFactory != null)
        {
            await using var db = await _relationalDbFactory.CreateDbContextAsync(ct);
            var dailyRows = await db.DailyStudySummaries.AsNoTracking()
                .Where(d => d.UserId == userId)
                .Select(d => new { d.LocalDate, d.TotalStudySeconds })
                .ToListAsync(ct);

            foreach (var row in dailyRows)
            {
                if (DateTime.TryParseExact(row.LocalDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedDate))
                {
                    studyDays.Add(new StudyDayInfo(GetIsoWeekKey(parsedDate), Math.Max(0, row.TotalStudySeconds)));
                }
            }

            var progressEntries = await db.CourseProgressEntries.AsNoTracking()
                .Where(p => p.UserId == userId)
                .Select(p => p.IsCompleted)
                .ToListAsync(ct);
            if (progressEntries.Count > 0)
            {
                sqlCourseCompletionAvg = Math.Round(progressEntries.Count(c => c) * 100.0 / progressEntries.Count, 1);
            }
        }

        // Collect referenced entity IDs to resolve titles and question taxonomy
        var examIds = results.Select(r => r.ExamId).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
        var assessmentIds = assessments.Select(a => a.AssessmentId).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
        var courseIds = assessments.Select(a => a.CourseId)
            .Concat(coursePractices.Select(p => p.CourseId))
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var seriesIds = seriesPractices.Select(p => p.SeriesId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var allQuestionIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in results)
        foreach (var b in r.Breakdown ?? Enumerable.Empty<QuestionGrade>())
            if (!string.IsNullOrWhiteSpace(b.QuestionId)) allQuestionIds.Add(b.QuestionId);
        foreach (var a in assessments)
        foreach (var item in a.Items ?? Enumerable.Empty<CoursePracticeQuestionItem>())
            if (!string.IsNullOrWhiteSpace(item.QuestionId)) allQuestionIds.Add(item.QuestionId);
        foreach (var p in coursePractices)
        foreach (var item in p.Items ?? Enumerable.Empty<CoursePracticeQuestionItem>())
            if (!string.IsNullOrWhiteSpace(item.QuestionId)) allQuestionIds.Add(item.QuestionId);
        foreach (var sp in seriesPractices)
        foreach (var item in sp.Items ?? Enumerable.Empty<ExamSeriesPracticeQuestionItem>())
            if (!string.IsNullOrWhiteSpace(item.QuestionId)) allQuestionIds.Add(item.QuestionId);

        var qMetaTask = allQuestionIds.Count > 0
            ? _questionDb.Questions
                .Find(Builders<Question>.Filter.In(q => q.Id, allQuestionIds.ToList()))
                .Project(q => new { q.Id, q.SubjectId, q.ChapterId, q.TopicId, q.Tags })
                .ToListAsync(ct)
            : Task.FromResult(new List<Question>().Select(q => new { q.Id, q.SubjectId, q.ChapterId, q.TopicId, q.Tags }).ToList());

        var examTitleTask = examIds.Count > 0
            ? _examDb.Exams
                .Find(Builders<Exam>.Filter.Or(
                    Builders<Exam>.Filter.In(e => e.ExamId, examIds),
                    Builders<Exam>.Filter.In(e => e.Id, examIds)))
                .Project(e => new { e.Id, e.ExamId, e.Title })
                .ToListAsync(ct)
            : Task.FromResult(new[] { new { Id = "", ExamId = "", Title = "" } }.Take(0).ToList());

        var assessmentMetaTask = assessmentIds.Count > 0
            ? _courseDb.CourseAssessments
                .Find(Builders<CourseAssessment>.Filter.In(a => a.AssessmentId, assessmentIds))
                .Project(a => new { a.AssessmentId, a.Title, a.SubjectId, a.TopicId })
                .ToListAsync(ct)
            : Task.FromResult(new[] { new { AssessmentId = "", Title = "", SubjectId = (string?)null, TopicId = (string?)null } }.Take(0).ToList());

        var courseTitleTask = courseIds.Count > 0
            ? _courseDb.Courses
                .Find(Builders<Course>.Filter.In(c => c.CourseId, courseIds))
                .Project(c => new { c.CourseId, c.Title })
                .ToListAsync(ct)
            : Task.FromResult(new[] { new { CourseId = "", Title = "" } }.Take(0).ToList());

        var seriesTitleTask = seriesIds.Count > 0
            ? _examDb.ExamSeries
                .Find(Builders<ExamSeries>.Filter.In(s => s.SeriesId, seriesIds))
                .Project(s => new { s.SeriesId, s.Title })
                .ToListAsync(ct)
            : Task.FromResult(new[] { new { SeriesId = "", Title = "" } }.Take(0).ToList());

        await Task.WhenAll(qMetaTask, examTitleTask, assessmentMetaTask, courseTitleTask, seriesTitleTask);

        var qLookup = (await qMetaTask).ToDictionary(q => q.Id, StringComparer.Ordinal);
        var examTitles = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var ex in await examTitleTask)
        {
            if (!string.IsNullOrWhiteSpace(ex.ExamId)) examTitles[ex.ExamId] = ex.Title;
            if (!string.IsNullOrWhiteSpace(ex.Id)) examTitles[ex.Id] = ex.Title;
        }
        var assessmentMeta = (await assessmentMetaTask).ToDictionary(a => a.AssessmentId, StringComparer.Ordinal);
        var courseTitles = (await courseTitleTask).ToDictionary(c => c.CourseId, c => c.Title, StringComparer.Ordinal);
        var seriesTitles = (await seriesTitleTask).ToDictionary(s => s.SeriesId, s => s.Title, StringComparer.Ordinal);
        var attemptLookup = attempts.ToDictionary(a => a.Id, StringComparer.Ordinal);

        (string SubjectId, string SubjectName, string ChapterId, string ChapterName, string TopicId, string TopicName) ResolveTaxonomy(
            string questionId,
            string? explicitSubjectId = null,
            string? explicitChapterId = null,
            string? explicitTopicId = null,
            string? explicitSubjectName = null,
            string? explicitTopicName = null)
        {
            qLookup.TryGetValue(questionId, out var q);

            string subId = explicitSubjectId ?? q?.SubjectId ?? string.Empty;
            string chapId = explicitChapterId ?? q?.ChapterId ?? string.Empty;
            string topId = explicitTopicId ?? q?.TopicId ?? string.Empty;

            if (string.IsNullOrWhiteSpace(subId) && !string.IsNullOrWhiteSpace(topId) && topicMeta.TryGetValue(topId, out var tm))
                subId = tm.SubjectId;
            if (string.IsNullOrWhiteSpace(subId) && !string.IsNullOrWhiteSpace(chapId) && chapterMeta.TryGetValue(chapId, out var cm))
                subId = cm.SubjectId;

            string subName = !string.IsNullOrWhiteSpace(subId) && subjectNames.TryGetValue(subId, out var resolvedSub)
                ? resolvedSub
                : (!string.IsNullOrWhiteSpace(explicitSubjectName) ? explicitSubjectName! : "General");
            if (string.IsNullOrWhiteSpace(subId))
                subId = $"name:{subName.ToLowerInvariant()}";

            string chapName = !string.IsNullOrWhiteSpace(chapId) && chapterMeta.TryGetValue(chapId, out var resolvedChap)
                ? resolvedChap.Name
                : "General Chapters";
            if (string.IsNullOrWhiteSpace(chapId))
                chapId = $"sub:{subId}:general";

            string? tagFallback = q?.Tags is { Count: > 0 } && !string.IsNullOrWhiteSpace(q.Tags[0]) ? q.Tags[0].Trim() : null;
            string topName = !string.IsNullOrWhiteSpace(topId) && topicMeta.TryGetValue(topId, out var resolvedTop)
                ? resolvedTop.Name
                : (!string.IsNullOrWhiteSpace(explicitTopicName)
                    ? explicitTopicName!
                    : (!string.IsNullOrWhiteSpace(tagFallback) ? tagFallback : subName));
            if (string.IsNullOrWhiteSpace(topId))
                topId = $"name:{subId}:{topName.ToLowerInvariant()}";

            return (subId, subName, chapId, chapName, topId, topName);
        }

        // Compute rank/percentile within each exam on-demand where exam had published results
        var publishedExamRankings = new Dictionary<(string ExamId, string UserId), double>();
        if (examIds.Count > 0)
        {
            var examPeers = await _resultDb.Results
                .Find(Builders<ExamResult>.Filter.And(
                    Builders<ExamResult>.Filter.In(r => r.ExamId, examIds),
                    Builders<ExamResult>.Filter.Eq(r => r.Status, ResultStatus.Published),
                    Builders<ExamResult>.Filter.Eq(r => r.IsAwaitingAnswerKey, false)))
                .Project(r => new { r.ExamId, r.UserId, r.TotalScore, r.MaxScore })
                .ToListAsync(ct);

            foreach (var grp in examPeers.GroupBy(x => x.ExamId, StringComparer.Ordinal))
            {
                var ordered = grp.Select(x => (x.UserId, Pct: x.MaxScore > 0 ? (x.TotalScore / x.MaxScore) * 100.0 : 0.0)).ToList();
                if (ordered.Count == 0) continue;
                foreach (var mine in ordered.Where(o => string.Equals(o.UserId, userId, StringComparison.Ordinal)))
                {
                    int belowOrEq = ordered.Count(o => o.Pct <= mine.Pct);
                    publishedExamRankings[(grp.Key, mine.UserId)] = Math.Round(belowOrEq * 100.0 / ordered.Count, 1);
                }
            }
        }

        var questionObservations = new List<QuestionObservation>();
        var historyObservations = new List<HistoryObservation>();

        // 1. Real Formal Examinations (Published Results)
        foreach (var r in results)
        {
            attemptLookup.TryGetValue(r.AttemptId, out var att);
            var eventUtc = att?.SubmittedAt ?? att?.StartedAt ?? r.PublishedAt ?? r.CalculatedAt ?? DateTime.UtcNow;
            var wk = GetIsoWeekKey(eventUtc);

            int correct = 0, incorrect = 0, unattempted = 0, dwellSum = 0;
            foreach (var b in r.Breakdown ?? Enumerable.Empty<QuestionGrade>())
            {
                if (string.IsNullOrWhiteSpace(b.QuestionId)) continue;
                int qSeconds = b.TimeSpentSeconds > 0
                    ? b.TimeSpentSeconds
                    : (att?.QuestionTimeSpentSeconds != null && att.QuestionTimeSpentSeconds.TryGetValue(b.QuestionId, out var s) ? s : 0);
                dwellSum += qSeconds;

                if (b.Attempted)
                {
                    if (b.IsCorrect) correct++;
                    else incorrect++;
                }
                else
                {
                    unattempted++;
                }

                var tax = ResolveTaxonomy(b.QuestionId, b.SubjectId, b.ChapterId, b.TopicId);
                questionObservations.Add(new QuestionObservation(
                    wk, b.QuestionId, tax.SubjectId, tax.SubjectName,
                    tax.ChapterId, tax.ChapterName, tax.TopicId, tax.TopicName,
                    b.Attempted, b.IsCorrect, b.Score, b.MaxScore > 0 ? b.MaxScore : 1.0, qSeconds));
            }

            int attCount = correct + incorrect;
            double accPct = attCount > 0 ? Math.Round(correct * 100.0 / attCount, 2) : 0;
            int mins = att != null && att.TimeSpentMinutes > 0
                ? att.TimeSpentMinutes
                : (int)Math.Ceiling(dwellSum / 60.0);

            double? examPercentile = publishedExamRankings.TryGetValue((r.ExamId, userId), out var pVal) ? pVal : null;
            var examTitle = examTitles.TryGetValue(r.ExamId, out var title) ? title : $"Exam {r.ExamId}";

            historyObservations.Add(new HistoryObservation(
                wk,
                r.Id,
                "Exam",
                examTitle,
                "Official Examination",
                eventUtc,
                Math.Round(r.TotalScore, 2),
                Math.Round(r.MaxScore, 2),
                Math.Round(r.Percentage, 2),
                accPct,
                correct,
                incorrect,
                unattempted,
                mins,
                r.IsPassed,
                examPercentile));
        }

        // 2. Course Assessments (Unit Test / Chapter Test / Practice Assessment)
        foreach (var ca in assessments)
        {
            var eventUtc = ca.SubmittedAtUtc ?? ca.StartedAtUtc;
            var wk = GetIsoWeekKey(eventUtc);
            assessmentMeta.TryGetValue(ca.AssessmentId, out var meta);
            var courseTitle = courseTitles.TryGetValue(ca.CourseId, out var cTitle) ? cTitle : ca.CourseId;

            int itemsCount = ca.Items?.Count ?? 0;
            int approxDurationSec = (int)Math.Max(0, ((ca.SubmittedAtUtc ?? ca.StartedAtUtc) - ca.StartedAtUtc).TotalSeconds);
            int perQFallbackSec = itemsCount > 0 && approxDurationSec > 0
                ? Math.Clamp(approxDurationSec / itemsCount, 5, 300)
                : 0;

            foreach (var item in ca.Items ?? Enumerable.Empty<CoursePracticeQuestionItem>())
            {
                if (string.IsNullOrWhiteSpace(item.QuestionId)) continue;
                bool attempted = !string.IsNullOrWhiteSpace(item.SelectedOption)
                              || (item.SelectedOptions?.Count ?? 0) > 0
                              || !string.IsNullOrWhiteSpace(item.TextAnswer);
                var tax = ResolveTaxonomy(item.QuestionId, meta?.SubjectId, ca.ChapterId, meta?.TopicId);
                questionObservations.Add(new QuestionObservation(
                    wk, item.QuestionId, tax.SubjectId, tax.SubjectName,
                    tax.ChapterId, tax.ChapterName, tax.TopicId, tax.TopicName,
                    attempted, item.IsCorrect, item.EarnedMarks, item.Marks > 0 ? item.Marks : 1.0,
                    attempted ? perQFallbackSec : 0));
            }

            int attCount = ca.CorrectCount + ca.WrongCount;
            double accPct = attCount > 0 ? Math.Round(ca.CorrectCount * 100.0 / attCount, 2) : Math.Round(ca.Percentage, 2);
            int mins = Math.Max(1, (int)Math.Round(approxDurationSec / 60.0));

            historyObservations.Add(new HistoryObservation(
                wk,
                ca.AttemptId,
                "CourseAssessment",
                meta?.Title ?? $"{ca.AssessmentType} Assessment",
                courseTitle,
                eventUtc,
                Math.Round(ca.Score, 2),
                Math.Round(ca.MaxScore, 2),
                Math.Round(ca.Percentage, 2),
                accPct,
                ca.CorrectCount,
                ca.WrongCount,
                ca.SkippedCount,
                mins,
                ca.Passed,
                null));
        }

        // 3. Student Self-Generated Course Practice Tests
        foreach (var pr in coursePractices)
        {
            var eventUtc = pr.SubmittedAtUtc ?? pr.StartedAtUtc;
            var wk = GetIsoWeekKey(eventUtc);
            var courseTitle = courseTitles.TryGetValue(pr.CourseId, out var cTitle) ? cTitle : pr.CourseId;

            int itemsCount = pr.Items?.Count ?? 0;
            int approxDurationSec = (int)Math.Max(0, ((pr.SubmittedAtUtc ?? pr.StartedAtUtc) - pr.StartedAtUtc).TotalSeconds);
            int perQFallbackSec = itemsCount > 0 && approxDurationSec > 0
                ? Math.Clamp(approxDurationSec / itemsCount, 5, 300)
                : 0;

            int attemptedQ = 0, wrongQ = 0, unattemptedQ = 0;
            foreach (var item in pr.Items ?? Enumerable.Empty<CoursePracticeQuestionItem>())
            {
                if (string.IsNullOrWhiteSpace(item.QuestionId)) continue;
                bool attempted = !string.IsNullOrWhiteSpace(item.SelectedOption)
                              || (item.SelectedOptions?.Count ?? 0) > 0
                              || !string.IsNullOrWhiteSpace(item.TextAnswer);
                if (attempted)
                {
                    attemptedQ++;
                    if (!item.IsCorrect) wrongQ++;
                }
                else
                {
                    unattemptedQ++;
                }

                var tax = ResolveTaxonomy(item.QuestionId, pr.SubjectId, null, pr.TopicId, pr.SubjectName, pr.TopicName);
                questionObservations.Add(new QuestionObservation(
                    wk, item.QuestionId, tax.SubjectId, tax.SubjectName,
                    tax.ChapterId, tax.ChapterName, tax.TopicId, tax.TopicName,
                    attempted, item.IsCorrect, item.EarnedMarks, item.Marks > 0 ? item.Marks : 1.0,
                    attempted ? perQFallbackSec : 0));
            }

            double accPct = attemptedQ > 0 ? Math.Round(pr.CorrectCount * 100.0 / attemptedQ, 2) : Math.Round(pr.Percentage, 2);
            int mins = Math.Max(1, (int)Math.Round(approxDurationSec / 60.0));

            historyObservations.Add(new HistoryObservation(
                wk,
                pr.SessionId,
                "PracticeTest",
                !string.IsNullOrWhiteSpace(pr.TopicName) ? $"Practice: {pr.TopicName}" : $"Practice: {pr.SubjectName ?? "Mixed"}",
                courseTitle,
                eventUtc,
                pr.Score,
                pr.MaxScore,
                Math.Round(pr.Percentage, 2),
                accPct,
                pr.CorrectCount,
                wrongQ,
                unattemptedQ,
                mins,
                pr.Percentage >= 40,
                null));
        }

        // 4. Exam Series Practice Sessions
        foreach (var sp in seriesPractices)
        {
            var eventUtc = sp.SubmittedAtUtc ?? sp.StartedAtUtc;
            var wk = GetIsoWeekKey(eventUtc);
            var seriesTitle = seriesTitles.TryGetValue(sp.SeriesId, out var sTitle) ? sTitle : sp.SeriesId;

            int itemsCount = sp.Items?.Count ?? 0;
            int approxDurationSec = (int)Math.Max(0, ((sp.SubmittedAtUtc ?? sp.StartedAtUtc) - sp.StartedAtUtc).TotalSeconds);
            int perQFallbackSec = itemsCount > 0 && approxDurationSec > 0
                ? Math.Clamp(approxDurationSec / itemsCount, 5, 300)
                : 0;

            int attemptedQ = 0, wrongQ = 0, unattemptedQ = 0;
            foreach (var item in sp.Items ?? Enumerable.Empty<ExamSeriesPracticeQuestionItem>())
            {
                if (string.IsNullOrWhiteSpace(item.QuestionId)) continue;
                bool attempted = !string.IsNullOrWhiteSpace(item.SelectedOption)
                              || (item.SelectedOptions?.Count ?? 0) > 0
                              || !string.IsNullOrWhiteSpace(item.TextAnswer);
                if (attempted)
                {
                    attemptedQ++;
                    if (!item.IsCorrect) wrongQ++;
                }
                else
                {
                    unattemptedQ++;
                }

                var tax = ResolveTaxonomy(item.QuestionId, sp.SubjectId, null, sp.TopicId, sp.SubjectName, sp.TopicName);
                questionObservations.Add(new QuestionObservation(
                    wk, item.QuestionId, tax.SubjectId, tax.SubjectName,
                    tax.ChapterId, tax.ChapterName, tax.TopicId, tax.TopicName,
                    attempted, item.IsCorrect, item.IsCorrect ? 1.0 : 0.0, 1.0,
                    attempted ? perQFallbackSec : 0));
            }

            double accPct = attemptedQ > 0 ? Math.Round(sp.CorrectCount * 100.0 / attemptedQ, 2) : Math.Round(sp.Percentage, 2);
            int mins = Math.Max(1, (int)Math.Round(approxDurationSec / 60.0));

            historyObservations.Add(new HistoryObservation(
                wk,
                sp.SessionId,
                "SeriesPractice",
                !string.IsNullOrWhiteSpace(sp.TopicName) ? $"Series Practice: {sp.TopicName}" : $"Series Practice: {sp.SubjectName ?? "Mixed"}",
                seriesTitle,
                eventUtc,
                sp.Score,
                sp.MaxScore,
                Math.Round(sp.Percentage, 2),
                accPct,
                sp.CorrectCount,
                wrongQ,
                unattemptedQ,
                mins,
                sp.Percentage >= 40,
                null));
        }

        // Collect all ISO week keys (current week + all historical weeks with tests/study)
        var currentWeekKey = GetIsoWeekKey(DateTime.UtcNow);
        var weekKeySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { currentWeekKey };
        foreach (var h in historyObservations) weekKeySet.Add(h.WeekKey);
        foreach (var sd in studyDays) weekKeySet.Add(sd.WeekKey);

        var sortedWeekKeysDesc = weekKeySet
            .Select(k => (Key: k, Desc: DescribeIsoWeek(k)))
            .OrderByDescending(x => x.Desc.StartUtc)
            .ToList();

        var studySecondsByWeek = studyDays
            .GroupBy(s => s.WeekKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Sum(x => (long)x.StudySeconds), StringComparer.OrdinalIgnoreCase);

        var availableWeeks = sortedWeekKeysDesc.Select(w =>
        {
            var wkHist = historyObservations.Where(h => string.Equals(h.WeekKey, w.Key, StringComparison.OrdinalIgnoreCase)).ToList();
            var wkQ = questionObservations.Where(q => string.Equals(q.WeekKey, w.Key, StringComparison.OrdinalIgnoreCase)).ToList();

            int examsCnt = wkHist.Count(h => h.SourceType == "Exam");
            int practiceCnt = wkHist.Count(h => h.SourceType != "Exam");
            double scored = wkHist.Sum(h => h.MarksScored);
            double max = wkHist.Sum(h => h.MaxMarks);
            double avgPct = max > 0 ? Math.Round(scored * 100.0 / max, 2)
                : (wkHist.Count > 0 ? Math.Round(wkHist.Average(h => h.Percentage), 2) : 0);

            int att = wkQ.Count(q => q.Attempted);
            int corr = wkQ.Count(q => q.Attempted && q.IsCorrect);
            double accPct = att > 0 ? Math.Round(corr * 100.0 / att, 2) : 0;
            long studyMins = (long)Math.Round(studySecondsByWeek.GetValueOrDefault(w.Key) / 60.0);

            return new StudentWeekOption(
                w.Key, w.Desc.Label, w.Desc.StartUtc, w.Desc.EndUtc,
                examsCnt, practiceCnt, avgPct, accPct,
                Math.Round(scored, 2), Math.Round(max, 2), studyMins);
        }).ToList();

        // Pick requested weekKey, or most recent active week with assessments, or current week
        string activeWeekKey;
        if (TryParseIsoWeekRange(weekKey, out _, out _, out var parsedReqWeek))
        {
            activeWeekKey = parsedReqWeek;
            if (!weekKeySet.Contains(activeWeekKey))
            {
                var d = DescribeIsoWeek(activeWeekKey);
                availableWeeks.Add(new StudentWeekOption(activeWeekKey, d.Label, d.StartUtc, d.EndUtc, 0, 0, 0, 0, 0, 0, 0));
                availableWeeks = availableWeeks.OrderByDescending(w => w.StartUtc).ToList();
            }
        }
        else
        {
            var latestWithWork = availableWeeks.FirstOrDefault(w => w.ExamsCount > 0 || w.PracticeCount > 0 || w.StudyMinutes > 0);
            activeWeekKey = latestWithWork?.WeekKey ?? currentWeekKey;
        }

        // Determine comparison week (requested or immediately preceding week in sorted list, else 1 week earlier)
        string? effectiveCompareKey = null;
        if (TryParseIsoWeekRange(compareWeekKey, out _, out _, out var parsedCmpWeek))
        {
            effectiveCompareKey = parsedCmpWeek;
        }
        else
        {
            var activeDesc = DescribeIsoWeek(activeWeekKey);
            var prevInList = availableWeeks
                .Where(w => w.StartUtc < activeDesc.StartUtc)
                .OrderByDescending(w => w.StartUtc)
                .FirstOrDefault(w => w.ExamsCount > 0 || w.PracticeCount > 0 || w.StudyMinutes > 0)
                ?? availableWeeks.FirstOrDefault(w => w.StartUtc < activeDesc.StartUtc);
            effectiveCompareKey = prevInList?.WeekKey ?? GetIsoWeekKey(activeDesc.StartUtc.AddDays(-7));
        }

        StudentWeekPerformanceSnapshot BuildWeekSnapshot(string targetWk, StudentWeekPerformanceSnapshot? prevSnap)
        {
            var desc = DescribeIsoWeek(targetWk);
            var wkQ = questionObservations.Where(q => string.Equals(q.WeekKey, targetWk, StringComparison.OrdinalIgnoreCase)).ToList();
            var wkHist = historyObservations
                .Where(h => string.Equals(h.WeekKey, targetWk, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(h => h.DateUtc)
                .ToList();

            var prevSubAcc = prevSnap?.SubjectBreakdown.ToDictionary(s => s.SubjectId, s => s.AccuracyPercentage, StringComparer.OrdinalIgnoreCase);
            var prevTopAcc = prevSnap?.TopicBreakdown.ToDictionary(t => t.TopicId, t => t.AccuracyPercentage, StringComparer.OrdinalIgnoreCase);

            var (subjects, chapters, topics) = BuildTaxonomyBreakdowns(wkQ, prevSubAcc, prevTopAcc);

            double wkScored = Math.Round(wkHist.Sum(h => h.MarksScored), 2);
            double wkMax = Math.Round(wkHist.Sum(h => h.MaxMarks), 2);
            double wkAvgPct = wkMax > 0
                ? Math.Round(wkScored * 100.0 / wkMax, 2)
                : (wkHist.Count > 0 ? Math.Round(wkHist.Average(h => h.Percentage), 2) : 0);

            int att = wkQ.Count(q => q.Attempted);
            int corr = wkQ.Count(q => q.Attempted && q.IsCorrect);
            int wrong = wkQ.Count(q => q.Attempted && !q.IsCorrect);
            int unatt = wkQ.Count(q => !q.Attempted);
            double accPct = att > 0 ? Math.Round(corr * 100.0 / att, 2) : (wkHist.Count > 0 ? Math.Round(wkHist.Average(h => h.AccuracyPercentage), 2) : 0);

            int totalExamMins = wkHist.Sum(h => h.TimeSpentMinutes);
            int totalStudyMins = (int)Math.Round(studySecondsByWeek.GetValueOrDefault(targetWk) / 60.0);
            int qSecondsSum = wkQ.Where(q => q.Attempted && q.TimeSpentSeconds > 0).Sum(q => q.TimeSpentSeconds);
            int timedQCount = wkQ.Count(q => q.Attempted && q.TimeSpentSeconds > 0);
            double avgSecPerQ = timedQCount > 0
                ? Math.Round((double)qSecondsSum / timedQCount, 1)
                : (att > 0 && totalExamMins > 0 ? Math.Round((totalExamMins * 60.0) / att, 1) : 0);

            double? prevPct = prevSnap != null && (prevSnap.ExamsTaken + prevSnap.AssessmentsTaken + prevSnap.PracticeTestsTaken) > 0
                ? prevSnap.AveragePercentage
                : null;
            double? prevAcc = prevSnap != null && (prevSnap.CorrectCount + prevSnap.IncorrectCount) > 0
                ? prevSnap.AccuracyPercentage
                : null;

            double? pctDelta = prevPct.HasValue ? Math.Round(wkAvgPct - prevPct.Value, 2) : null;
            double? accDelta = prevAcc.HasValue ? Math.Round(accPct - prevAcc.Value, 2) : null;
            double? marksDelta = prevSnap != null && prevSnap.MaxMarks > 0 ? Math.Round(wkScored - prevSnap.MarksScored, 2) : null;

            var histItems = wkHist.Select(h => new StudentWeeklyExamHistoryItem(
                h.RecordId, h.SourceType, h.Title, h.Subtitle, h.DateUtc,
                h.MarksScored, h.MaxMarks, h.Percentage, h.AccuracyPercentage,
                h.CorrectCount, h.IncorrectCount, h.UnattemptedCount,
                h.TimeSpentMinutes, h.Passed, h.Percentile)).ToList();

            var strongSubjects = subjects.Where(s => s.AccuracyPercentage >= 70 && s.AttemptedCount > 0)
                .OrderByDescending(s => s.AccuracyPercentage).Take(5).ToList();
            var weakSubjects = subjects.Where(s => s.AccuracyPercentage < 60 && s.AttemptedCount > 0)
                .OrderBy(s => s.AccuracyPercentage).Take(5).ToList();
            var strongTopics = topics.Where(t => t.AccuracyPercentage >= 75 && t.AttemptedCount > 0)
                .OrderByDescending(t => t.AccuracyPercentage).Take(6).ToList();
            var weakTopics = topics.Where(t => t.AccuracyPercentage < 60 && t.AttemptedCount > 0)
                .OrderBy(t => t.AccuracyPercentage).Take(6).ToList();
            var revisionTopics = topics.Where(t => t.NeedsRevision)
                .OrderBy(t => t.AccuracyPercentage).Take(8).ToList();

            return new StudentWeekPerformanceSnapshot(
                targetWk,
                desc.Label,
                desc.StartUtc,
                desc.EndUtc,
                wkHist.Count(h => h.SourceType == "Exam"),
                wkHist.Count(h => h.SourceType == "CourseAssessment"),
                wkHist.Count(h => h.SourceType is "PracticeTest" or "SeriesPractice"),
                wkScored,
                wkMax,
                wkAvgPct,
                accPct,
                corr,
                wrong,
                unatt,
                totalExamMins,
                totalStudyMins,
                avgSecPerQ,
                prevPct,
                pctDelta,
                prevAcc,
                accDelta,
                marksDelta,
                subjects,
                chapters,
                topics,
                histItems,
                strongSubjects,
                weakSubjects,
                strongTopics,
                weakTopics,
                revisionTopics);
        }

        StudentWeekPerformanceSnapshot? compareSnap = !string.IsNullOrWhiteSpace(effectiveCompareKey)
            ? BuildWeekSnapshot(effectiveCompareKey, null)
            : null;
        var selectedSnap = BuildWeekSnapshot(activeWeekKey, compareSnap);

        // Overall cumulative breakdowns
        var (overallSubs, overallChaps, overallTopics) = BuildTaxonomyBreakdowns(questionObservations, null, null);

        var orderedHistory = historyObservations
            .OrderBy(h => h.DateUtc)
            .Select(h => new StudentWeeklyExamHistoryItem(
                h.RecordId, h.SourceType, h.Title, h.Subtitle, h.DateUtc,
                h.MarksScored, h.MaxMarks, h.Percentage, h.AccuracyPercentage,
                h.CorrectCount, h.IncorrectCount, h.UnattemptedCount,
                h.TimeSpentMinutes, h.Passed, h.Percentile))
            .ToList();

        double totalExamScore = Math.Round(results.Sum(r => r.TotalScore), 2);
        double maxExamScore = Math.Round(results.Sum(r => r.MaxScore), 2);
        double avgPctOverall = results.Count > 0
            ? Math.Round(results.Average(r => r.MaxScore > 0 ? (r.TotalScore / r.MaxScore) * 100.0 : r.Percentage), 2)
            : (orderedHistory.Count > 0 ? Math.Round(orderedHistory.Average(h => h.Percentage), 2) : 0);

        int overallAtt = questionObservations.Count(q => q.Attempted);
        int overallCorr = questionObservations.Count(q => q.Attempted && q.IsCorrect);
        double overallAccuracy = overallAtt > 0 ? Math.Round(overallCorr * 100.0 / overallAtt, 2) : avgPctOverall;

        double percentile = 0;
        if (peerTotals.Count > 0 && results.Count > 0)
        {
            var peerRates = peerTotals.Select(p => p.TotalMax > 0 ? Math.Round((p.TotalScore / p.TotalMax) * 100.0, 2) : 0.0).ToList();
            percentile = Math.Round(peerRates.Count(a => a <= avgPctOverall) * 100.0 / peerRates.Count, 1);
        }

        double coursePct = sqlCourseCompletionAvg >= 0
            ? sqlCourseCompletionAvg
            : (videoPcts.Count > 0 ? Math.Round(videoPcts.Average(), 1) : 0);

        int totalExamMinsAll = orderedHistory.Sum(h => h.TimeSpentMinutes);
        int totalStudyMinsAll = (int)Math.Round(studySecondsByWeek.Values.Sum() / 60.0);
        int totalQSec = questionObservations.Where(q => q.Attempted && q.TimeSpentSeconds > 0).Sum(q => q.TimeSpentSeconds);
        int totalTimedQ = questionObservations.Count(q => q.Attempted && q.TimeSpentSeconds > 0);
        double overallAvgSecPerQ = totalTimedQ > 0
            ? Math.Round((double)totalQSec / totalTimedQ, 1)
            : (overallAtt > 0 && totalExamMinsAll > 0 ? Math.Round((totalExamMinsAll * 60.0) / overallAtt, 1) : 0);

        var timeBySubject = overallSubs.Select(s => new StudentTimeByCategoryItem(
            s.SubjectId, s.SubjectName, s.QuestionsTotal, s.TimeSpentSeconds, s.AvgSecondsPerQuestion, s.AccuracyPercentage)).ToList();
        var timeByTopic = overallTopics.Select(t => new StudentTimeByCategoryItem(
            t.TopicId, t.TopicName, t.QuestionsTotal, t.TimeSpentSeconds, t.AvgSecondsPerQuestion, t.AccuracyPercentage)).ToList();

        return new StudentCompleteAnalyticsSnapshot(
            userId,
            user?.FullName ?? userId,
            totalExamScore,
            maxExamScore,
            avgPctOverall,
            overallAccuracy,
            percentile,
            Math.Round((avgPctOverall / 100.0) * 4.0, 2),
            coursePct,
            results.Count,
            assessments.Count,
            coursePractices.Count + seriesPractices.Count,
            results.Count(r => r.IsPassed),
            Math.Max(0, results.Count - results.Count(r => r.IsPassed)),
            (int)((await enrollmentsTask) + (await seriesEnrollmentsTask)),
            (int)Math.Round((totalExamMinsAll + totalStudyMinsAll) / 60.0),
            activeWeekKey,
            effectiveCompareKey,
            availableWeeks,
            selectedSnap,
            compareSnap,
            overallSubs,
            overallChaps,
            overallTopics,
            orderedHistory,
            new StudentTimeManagementSnapshot(totalExamMinsAll, totalStudyMinsAll, overallAvgSecPerQ, timeBySubject, timeByTopic),
            overallSubs.Where(s => s.AccuracyPercentage >= 70 && s.AttemptedCount > 0).OrderByDescending(s => s.AccuracyPercentage).Take(5).ToList(),
            overallSubs.Where(s => s.AccuracyPercentage < 60 && s.AttemptedCount > 0).OrderBy(s => s.AccuracyPercentage).Take(5).ToList(),
            overallTopics.Where(t => t.AccuracyPercentage >= 75 && t.AttemptedCount > 0).OrderByDescending(t => t.AccuracyPercentage).Take(8).ToList(),
            overallTopics.Where(t => t.AccuracyPercentage < 60 && t.AttemptedCount > 0).OrderBy(t => t.AccuracyPercentage).Take(8).ToList(),
            overallTopics.Where(t => t.NeedsRevision).OrderBy(t => t.AccuracyPercentage).Take(10).ToList());
    }

    private static (
        List<StudentSubjectWeeklyStat> Subjects,
        List<StudentChapterWeeklyStat> Chapters,
        List<StudentTopicWeeklyStat> Topics)
        BuildTaxonomyBreakdowns(
            List<QuestionObservation> observations,
            Dictionary<string, double>? prevSubjectAcc,
            Dictionary<string, double>? prevTopicAcc)
    {
        var subMap = new Dictionary<string, TaxonomyAccumulator>(StringComparer.OrdinalIgnoreCase);
        var chapMap = new Dictionary<string, TaxonomyAccumulator>(StringComparer.OrdinalIgnoreCase);
        var topMap = new Dictionary<string, TaxonomyAccumulator>(StringComparer.OrdinalIgnoreCase);

        foreach (var q in observations)
        {
            if (!subMap.TryGetValue(q.SubjectId, out var sAcc))
            {
                sAcc = new TaxonomyAccumulator { Key = q.SubjectId, Name = q.SubjectName, SubjectId = q.SubjectId, SubjectName = q.SubjectName };
                subMap[q.SubjectId] = sAcc;
            }
            sAcc.Record(q.Attempted, q.IsCorrect, q.MarksScored, q.MaxMarks, q.TimeSpentSeconds);

            if (!chapMap.TryGetValue(q.ChapterId, out var cAcc))
            {
                cAcc = new TaxonomyAccumulator { Key = q.ChapterId, Name = q.ChapterName, SubjectId = q.SubjectId, SubjectName = q.SubjectName };
                chapMap[q.ChapterId] = cAcc;
            }
            cAcc.Record(q.Attempted, q.IsCorrect, q.MarksScored, q.MaxMarks, q.TimeSpentSeconds);

            if (!topMap.TryGetValue(q.TopicId, out var tAcc))
            {
                tAcc = new TaxonomyAccumulator { Key = q.TopicId, Name = q.TopicName, SubjectId = q.SubjectId, SubjectName = q.SubjectName };
                topMap[q.TopicId] = tAcc;
            }
            tAcc.Record(q.Attempted, q.IsCorrect, q.MarksScored, q.MaxMarks, q.TimeSpentSeconds);
        }

        var subjects = subMap.Values.Select(a =>
        {
            double acc = a.AttemptedCount > 0 ? Math.Round(a.CorrectCount * 100.0 / a.AttemptedCount, 2) : 0;
            double pct = a.MaxMarks > 0 ? Math.Round(a.MarksScored * 100.0 / a.MaxMarks, 2) : acc;
            double avgSec = a.AttemptedCount > 0 && a.TimeSpentSeconds > 0 ? Math.Round((double)a.TimeSpentSeconds / a.AttemptedCount, 1) : 0;
            double? prev = prevSubjectAcc != null && prevSubjectAcc.TryGetValue(a.Key, out var p) ? p : null;
            double? delta = prev.HasValue ? Math.Round(acc - prev.Value, 2) : null;
            string status = a.AttemptedCount == 0 ? "Average"
                : acc >= 75 ? "Strong"
                : acc < 50 ? "NeedsRevision"
                : acc < 60 ? "Weak"
                : "Average";

            return new StudentSubjectWeeklyStat(
                a.Key, a.Name, a.QuestionsTotal, a.AttemptedCount, a.CorrectCount,
                a.IncorrectCount, a.UnattemptedCount, Math.Round(a.MarksScored, 2),
                Math.Round(a.MaxMarks, 2), acc, pct, a.TimeSpentSeconds, avgSec, prev, delta, status);
        }).OrderByDescending(s => s.QuestionsTotal).ThenByDescending(s => s.AccuracyPercentage).ToList();

        var chapters = chapMap.Values.Select(a =>
        {
            double acc = a.AttemptedCount > 0 ? Math.Round(a.CorrectCount * 100.0 / a.AttemptedCount, 2) : 0;
            return new StudentChapterWeeklyStat(
                a.Key, a.Name, a.SubjectId, a.SubjectName, a.QuestionsTotal,
                a.AttemptedCount, a.CorrectCount, a.IncorrectCount, a.UnattemptedCount,
                Math.Round(a.MarksScored, 2), Math.Round(a.MaxMarks, 2), acc, a.TimeSpentSeconds);
        }).OrderByDescending(c => c.QuestionsTotal).ToList();

        var topics = topMap.Values.Select(a =>
        {
            double acc = a.AttemptedCount > 0 ? Math.Round(a.CorrectCount * 100.0 / a.AttemptedCount, 2) : 0;
            double avgSec = a.AttemptedCount > 0 && a.TimeSpentSeconds > 0 ? Math.Round((double)a.TimeSpentSeconds / a.AttemptedCount, 1) : 0;
            double? prev = prevTopicAcc != null && prevTopicAcc.TryGetValue(a.Key, out var p) ? p : null;
            double? delta = prev.HasValue ? Math.Round(acc - prev.Value, 2) : null;

            bool needsRevision = false;
            string reason = string.Empty;
            if (a.AttemptedCount > 0 && acc < 60)
            {
                needsRevision = true;
                reason = $"Low accuracy ({acc:0.#}%)";
            }
            else if (delta.HasValue && delta.Value <= -10)
            {
                needsRevision = true;
                reason = $"Declined {delta.Value:0.#}% vs previous week";
            }
            else if (a.IncorrectCount >= 2 && acc < 75)
            {
                needsRevision = true;
                reason = $"{a.IncorrectCount} incorrect responses";
            }

            return new StudentTopicWeeklyStat(
                a.Key, a.Name, a.SubjectId, a.SubjectName, a.QuestionsTotal,
                a.AttemptedCount, a.CorrectCount, a.IncorrectCount, a.UnattemptedCount,
                Math.Round(a.MarksScored, 2), Math.Round(a.MaxMarks, 2), acc,
                a.TimeSpentSeconds, avgSec, prev, delta, needsRevision, reason);
        }).OrderByDescending(t => t.QuestionsTotal).ThenBy(t => t.AccuracyPercentage).ToList();

        return (subjects, chapters, topics);
    }

    public async Task<bool> CanStaffAccessStudentAnalyticsAsync(
        string callerUserId,
        string callerRole,
        string studentUserId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(callerUserId) || string.IsNullOrWhiteSpace(studentUserId)) return false;
        if (string.Equals(callerUserId, studentUserId, StringComparison.Ordinal)) return true;
        if (string.Equals(callerRole, "SuperAdmin", StringComparison.OrdinalIgnoreCase)) return true;

        var scopedIds = await ResolveScopedStudentIdsAsync(callerUserId, callerRole, ct);
        return scopedIds == null || scopedIds.Contains(studentUserId);
    }

    public async Task<List<StaffStudentWeeklyOverviewItem>> GetStaffStudentsWeeklyOverviewAsync(
        string callerUserId,
        string callerRole,
        string? weekKey = null,
        CancellationToken ct = default)
    {
        var scopedIds = await ResolveScopedStudentIdsAsync(callerUserId, callerRole, ct);
        if (scopedIds is { Count: 0 }) return new List<StaffStudentWeeklyOverviewItem>();

        var userFilter = Builders<AuthService.Models.User>.Filter.And(
            Builders<AuthService.Models.User>.Filter.Eq(u => u.IsDeleted, false),
            Builders<AuthService.Models.User>.Filter.Eq(u => u.Role, UserRole.Student),
            scopedIds != null
                ? Builders<AuthService.Models.User>.Filter.In(u => u.UserId, scopedIds.ToList())
                : Builders<AuthService.Models.User>.Filter.Empty);

        var students = await _authDb.Users
            .Find(userFilter)
            .Project(u => new { u.UserId, u.FullName, u.Email, u.RollNumber, u.LastLoginAt })
            .Limit(200)
            .ToListAsync(ct);

        if (students.Count == 0) return new List<StaffStudentWeeklyOverviewItem>();
        var targetStudentIds = students.Select(s => s.UserId).ToList();

        string effectiveWeek = TryParseIsoWeekRange(weekKey, out var wkStart, out var wkEnd, out var normWk)
            ? normWk
            : GetIsoWeekKey(DateTime.UtcNow);
        if (wkStart == default)
        {
            TryParseIsoWeekRange(effectiveWeek, out wkStart, out wkEnd, out _);
        }

        var courseEnrTask = _enrollmentDb.Enrollments
            .Find(Builders<Enrollment>.Filter.And(
                Builders<Enrollment>.Filter.In(e => e.UserId, targetStudentIds),
                Builders<Enrollment>.Filter.Eq(e => e.Status, EnrollmentStatus.Active)))
            .Project(e => new { e.UserId })
            .ToListAsync(ct);

        var seriesEnrTask = _enrollmentDb.ExamSeriesEnrollments
            .Find(Builders<ExamSeriesEnrollment>.Filter.And(
                Builders<ExamSeriesEnrollment>.Filter.In(e => e.UserId, targetStudentIds),
                Builders<ExamSeriesEnrollment>.Filter.Eq(e => e.Status, EnrollmentStatus.Active)))
            .Project(e => new { e.UserId })
            .ToListAsync(ct);

        var resultsTask = _resultDb.Results
            .Find(Builders<ExamResult>.Filter.And(
                Builders<ExamResult>.Filter.In(r => r.UserId, targetStudentIds),
                Builders<ExamResult>.Filter.Eq(r => r.Status, ResultStatus.Published),
                Builders<ExamResult>.Filter.Eq(r => r.IsAwaitingAnswerKey, false)))
            .Project(r => new { r.UserId, r.AttemptId, r.TotalScore, r.MaxScore, r.Percentage, r.PublishedAt, r.CalculatedAt, r.Breakdown })
            .ToListAsync(ct);

        var attemptsTask = _attemptDb.ExamAttempts
            .Find(Builders<ExamAttempt>.Filter.In(a => a.StudentId, targetStudentIds))
            .Project(a => new { a.Id, a.StudentId, a.StartedAt, a.SubmittedAt })
            .ToListAsync(ct);

        var topicsTask = _questionDb.Topics.Find(_ => true).Project(t => new { t.Id, t.Name }).ToListAsync(ct);

        await Task.WhenAll(courseEnrTask, seriesEnrTask, resultsTask, attemptsTask, topicsTask);

        var courseEnrCounts = (await courseEnrTask).GroupBy(x => x.UserId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var seriesEnrCounts = (await seriesEnrTask).GroupBy(x => x.UserId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var allResults = await resultsTask;
        var attemptDates = (await attemptsTask).ToDictionary(a => a.Id, a => a.SubmittedAt ?? a.StartedAt, StringComparer.Ordinal);
        var topicNames = (await topicsTask).ToDictionary(t => t.Id, t => t.Name, StringComparer.OrdinalIgnoreCase);

        var studySecondsByUser = new Dictionary<string, int>(StringComparer.Ordinal);
        if (_relationalDbFactory != null)
        {
            var startDateStr = wkStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var endDateStr = wkEnd.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            await using var db = await _relationalDbFactory.CreateDbContextAsync(ct);
            var studyRows = await db.DailyStudySummaries.AsNoTracking()
                .Where(d => targetStudentIds.Contains(d.UserId) &&
                            string.Compare(d.LocalDate, startDateStr) >= 0 &&
                            string.Compare(d.LocalDate, endDateStr) <= 0)
                .GroupBy(d => d.UserId)
                .Select(g => new { UserId = g.Key, Seconds = g.Sum(x => x.TotalStudySeconds) })
                .ToListAsync(ct);
            foreach (var row in studyRows)
                studySecondsByUser[row.UserId] = row.Seconds;
        }

        return students.Select(s =>
        {
            var sRes = allResults.Where(r => string.Equals(r.UserId, s.UserId, StringComparison.Ordinal)).ToList();
            var wkRes = sRes.Where(r =>
            {
                var dt = attemptDates.TryGetValue(r.AttemptId, out var aDt)
                    ? aDt
                    : (r.PublishedAt ?? r.CalculatedAt ?? DateTime.MinValue);
                return dt >= wkStart && dt < wkEnd;
            }).ToList();

            double wkAvg = wkRes.Count > 0 ? Math.Round(wkRes.Average(r => r.MaxScore > 0 ? (r.TotalScore / r.MaxScore) * 100.0 : r.Percentage), 2) : 0;
            var wkGrades = wkRes.SelectMany(r => r.Breakdown ?? Enumerable.Empty<QuestionGrade>()).Where(b => b.Attempted).ToList();
            double wkAcc = wkGrades.Count > 0 ? Math.Round(wkGrades.Count(g => g.IsCorrect) * 100.0 / wkGrades.Count, 2) : 0;
            double overallAvg = sRes.Count > 0 ? Math.Round(sRes.Average(r => r.MaxScore > 0 ? (r.TotalScore / r.MaxScore) * 100.0 : r.Percentage), 2) : 0;

            string? weakestTopic = null;
            var allGrades = sRes.SelectMany(r => r.Breakdown ?? Enumerable.Empty<QuestionGrade>())
                .Where(b => b.Attempted && !string.IsNullOrWhiteSpace(b.TopicId))
                .GroupBy(b => b.TopicId!, StringComparer.OrdinalIgnoreCase)
                .Select(g => (TopicId: g.Key, Acc: g.Count(x => x.IsCorrect) * 100.0 / g.Count()))
                .Where(x => x.Acc < 70)
                .OrderBy(x => x.Acc)
                .FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(allGrades.TopicId))
            {
                weakestTopic = topicNames.TryGetValue(allGrades.TopicId, out var tName) ? tName : allGrades.TopicId;
            }

            return new StaffStudentWeeklyOverviewItem(
                s.UserId,
                s.FullName,
                s.Email,
                s.RollNumber ?? string.Empty,
                courseEnrCounts.GetValueOrDefault(s.UserId),
                seriesEnrCounts.GetValueOrDefault(s.UserId),
                wkRes.Count,
                wkAvg,
                wkAcc,
                (int)Math.Round(studySecondsByUser.GetValueOrDefault(s.UserId) / 60.0),
                overallAvg,
                weakestTopic,
                s.LastLoginAt);
        })
        .OrderByDescending(x => x.ExamsTakenThisWeek)
        .ThenByDescending(x => x.StudyMinutesThisWeek)
        .ThenBy(x => x.FullName)
        .ToList();
    }

    private async Task<HashSet<string>?> ResolveScopedStudentIdsAsync(string callerUserId, string callerRole, CancellationToken ct)
    {
        if (string.Equals(callerRole, "SuperAdmin", StringComparison.OrdinalIgnoreCase))
            return null;

        var teacherIds = new HashSet<string>(StringComparer.Ordinal);
        var directlyCreatedStudents = new HashSet<string>(StringComparer.Ordinal);
        var extraCourseIds = new HashSet<string>(StringComparer.Ordinal);
        var extraSeriesIds = new HashSet<string>(StringComparer.Ordinal);

        if (_relationalDbFactory != null)
        {
            await using var db = await _relationalDbFactory.CreateDbContextAsync(ct);

            if (string.Equals(callerRole, "Admin", StringComparison.OrdinalIgnoreCase))
            {
                teacherIds.Add(callerUserId);

                var connTeachers = await db.TeacherAdminConnections.AsNoTracking()
                    .Where(c => c.AdminUserId == callerUserId && c.Status == "Accepted")
                    .Select(c => c.TeacherUserId)
                    .ToListAsync(ct);
                foreach (var tid in connTeachers) teacherIds.Add(tid);

                var createdTeachers = await db.UserDirectory.AsNoTracking()
                    .Where(u => u.CreatedByUserId == callerUserId && !u.IsDeleted && u.Role == "Teacher")
                    .Select(u => u.UserId)
                    .ToListAsync(ct);
                foreach (var tid in createdTeachers) teacherIds.Add(tid);

                var directStudents = await db.UserDirectory.AsNoTracking()
                    .Where(u => !u.IsDeleted && u.Role == "Student" &&
                                (u.CreatedByUserId == callerUserId ||
                                 (u.CreatedByUserId != null && teacherIds.Contains(u.CreatedByUserId))))
                    .Select(u => u.UserId)
                    .ToListAsync(ct);
                foreach (var sid in directStudents) directlyCreatedStudents.Add(sid);
            }
            else
            {
                teacherIds.Add(callerUserId);
                var directStudents = await db.UserDirectory.AsNoTracking()
                    .Where(u => !u.IsDeleted && u.Role == "Student" && u.CreatedByUserId == callerUserId)
                    .Select(u => u.UserId)
                    .ToListAsync(ct);
                foreach (var sid in directStudents) directlyCreatedStudents.Add(sid);
            }

            var teacherList = teacherIds.ToList();
            if (teacherList.Count > 0)
            {
                var relCourses = await db.CourseTeacherAssignments.AsNoTracking()
                    .Where(a => a.IsActive && teacherList.Contains(a.TeacherUserId))
                    .Select(a => a.CourseId)
                    .ToListAsync(ct);
                foreach (var cid in relCourses) extraCourseIds.Add(cid);

                var relSeries = await db.SeriesTeacherAssignments.AsNoTracking()
                    .Where(a => a.IsActive && teacherList.Contains(a.TeacherUserId))
                    .Select(a => a.SeriesId)
                    .ToListAsync(ct);
                foreach (var sid in relSeries) extraSeriesIds.Add(sid);
            }
        }
        else
        {
            teacherIds.Add(callerUserId);
        }

        var tIds = teacherIds.ToList();
        var courseList = await _courseDb.Courses
            .Find(Builders<Course>.Filter.Or(
                Builders<Course>.Filter.In(c => c.CreatedBy, tIds),
                Builders<Course>.Filter.AnyIn(c => c.InstructorIds, tIds),
                extraCourseIds.Count > 0
                    ? Builders<Course>.Filter.In(c => c.CourseId, extraCourseIds.ToList())
                    : Builders<Course>.Filter.Where(_ => false)))
            .Project(c => c.CourseId)
            .ToListAsync(ct);

        var seriesList = await _examDb.ExamSeries
            .Find(Builders<ExamSeries>.Filter.Or(
                Builders<ExamSeries>.Filter.In(s => s.CreatedBy, tIds),
                Builders<ExamSeries>.Filter.AnyIn(s => s.AssignedTeacherIds, tIds),
                extraSeriesIds.Count > 0
                    ? Builders<ExamSeries>.Filter.In(s => s.SeriesId, extraSeriesIds.ToList())
                    : Builders<ExamSeries>.Filter.Where(_ => false)))
            .Project(s => s.SeriesId)
            .ToListAsync(ct);

        var examFilter = Builders<Exam>.Filter.Or(
            Builders<Exam>.Filter.In(e => e.CreatedBy, tIds),
            courseList.Count > 0 ? Builders<Exam>.Filter.In(e => e.CourseId, courseList) : Builders<Exam>.Filter.Where(_ => false),
            seriesList.Count > 0 ? Builders<Exam>.Filter.In(e => e.ExamSeriesId, seriesList) : Builders<Exam>.Filter.Where(_ => false));

        var examIds = await _examDb.Exams.Find(examFilter).Project(e => e.ExamId).ToListAsync(ct);

        var cStudentsTask = courseList.Count > 0
            ? _enrollmentDb.Enrollments.Find(Builders<Enrollment>.Filter.In(e => e.CourseId, courseList)).Project(e => e.UserId).ToListAsync(ct)
            : Task.FromResult(new List<string>());
        var sStudentsTask = seriesList.Count > 0
            ? _enrollmentDb.ExamSeriesEnrollments.Find(Builders<ExamSeriesEnrollment>.Filter.In(e => e.SeriesId, seriesList)).Project(e => e.UserId).ToListAsync(ct)
            : Task.FromResult(new List<string>());
        var aStudentsTask = examIds.Count > 0
            ? _attemptDb.ExamAttempts.Find(Builders<ExamAttempt>.Filter.In(a => a.ExamId, examIds)).Project(a => a.StudentId).ToListAsync(ct)
            : Task.FromResult(new List<string>());

        await Task.WhenAll(cStudentsTask, sStudentsTask, aStudentsTask);

        var allowed = new HashSet<string>(directlyCreatedStudents, StringComparer.Ordinal);
        foreach (var id in await cStudentsTask) if (!string.IsNullOrWhiteSpace(id)) allowed.Add(id);
        foreach (var id in await sStudentsTask) if (!string.IsNullOrWhiteSpace(id)) allowed.Add(id);
        foreach (var id in await aStudentsTask) if (!string.IsNullOrWhiteSpace(id)) allowed.Add(id);
        return allowed;
    }
}
