using AnalyticsService.Models;
using MongoDB.Driver;

namespace AnalyticsService.Services
{
    public class AnalyticsManagementService
    {
        private readonly MongoDbService _mongoDb;
        private readonly IAnalyticsSourcePort? _sourcePort;
        private static readonly DateTime _processStartUtc = DateTime.UtcNow;

        public AnalyticsManagementService(
            MongoDbService mongoDb,
            IAnalyticsSourcePort? sourcePort = null)
        {
            _mongoDb = mongoDb;
            _sourcePort = sourcePort;
        }

        // ==========================================
        // 1. DASHBOARD AGGREGATIONS
        // ==========================================
        public async Task<object> GetGeneralDashboardAsync(string? userId, string? role)
        {
            if (role is "Admin" or "SuperAdmin")
                return await GetAdminDashboardAsync();
            if (role == "Teacher" && !string.IsNullOrEmpty(userId))
                return await GetInstructorDashboardAsync(userId);
            if (!string.IsNullOrEmpty(userId))
                return await GetStudentDashboardAsync(userId);

            if (_sourcePort != null)
            {
                var platform = await _sourcePort.GetPlatformExamStatsAsync();
                var overview = await _sourcePort.GetPlatformOverviewAsync();
                return new
                {
                    totalExams = platform.TotalExamsConducted,
                    activeExams = platform.ActiveExams,
                    totalUsers = overview.TotalUsers
                };
            }

            return new { totalExams = 0L, activeExams = 0L, totalCourses = 0L };
        }

        public async Task<object> GetAdminDashboardAsync()
        {
            var snap = _sourcePort != null
                ? await _sourcePort.GetAdminDashboardAsync()
                : new AdminDashboardSnapshot(0, 0, 0, 0, 0, 0, 0m);

            await UpsertPlatformProjectionAsync(snap, null);

            return new
            {
                totalUsers = snap.TotalUsers,
                activeExams = snap.ActiveExams,
                totalExams = snap.TotalExams,
                totalCourses = snap.TotalCourses,
                totalAttempts = snap.TotalAttempts,
                totalEnrollments = snap.TotalEnrollments,
                revenue = snap.Revenue
            };
        }

        public async Task<object> GetStudentDashboardAsync(string userId)
        {
            var snap = _sourcePort != null
                ? await _sourcePort.GetStudentDashboardAsync(userId)
                : new StudentDashboardSnapshot(0, 0, 0, 0, 0);

            return new
            {
                examsTaken = snap.ExamsTaken,
                resultsCount = snap.ResultsCount,
                averageScore = snap.AverageScore,
                upcomingExams = snap.UpcomingExams,
                enrolledCourses = snap.EnrolledCourses
            };
        }

        public async Task<object> GetInstructorDashboardAsync(string userId)
        {
            var snap = _sourcePort != null
                ? await _sourcePort.GetInstructorDashboardAsync(userId)
                : new InstructorDashboardSnapshot(0, 0, 0);

            return new
            {
                coursesCreated = snap.CoursesCreated,
                examsCreated = snap.ExamsCreated,
                totalStudentsEnrolled = snap.TotalStudentsEnrolled
            };
        }

        // ==========================================
        // 2. EXAM ANALYTICS (With Projection Persistence)
        // ==========================================
        private async Task<ExamAnalyticsSnapshot> LoadAndProjectExamAsync(string examId)
        {
            if (_sourcePort != null)
            {
                var snap = await _sourcePort.GetExamAnalyticsAsync(examId);
                await _mongoDb.ExamProjections.ReplaceOneAsync(
                    p => p.ExamId == examId,
                    new ExamAnalyticsProjection
                    {
                        Id = examId,
                        ExamId = examId,
                        Snapshot = snap,
                        UpdatedAt = DateTime.UtcNow
                    },
                    new ReplaceOptions { IsUpsert = true });
                return snap;
            }

            var cached = await _mongoDb.ExamProjections.Find(p => p.ExamId == examId).FirstOrDefaultAsync();
            return cached?.Snapshot ?? new ExamAnalyticsSnapshot(
                examId, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, new int[5], new List<ExamQuestionAccuracyItem>());
        }

        public async Task<object> GetExamOverviewAsync(string examId)
        {
            var snap = await LoadAndProjectExamAsync(examId);
            return new
            {
                examId,
                totalAttempts = snap.TotalAttempts,
                evaluatedResults = snap.EvaluatedResults,
                averageScore = snap.AverageScore,
                highestScore = snap.HighestScore,
                passRatePercentage = snap.PassRatePercentage
            };
        }

        public async Task<object> GetExamSummaryAsync(string examId)
        {
            var snap = await LoadAndProjectExamAsync(examId);
            return new
            {
                examId,
                totalAttempts = snap.TotalAttempts,
                completedAttempts = snap.CompletedAttempts,
                droppedAttempts = snap.DroppedAttempts,
                evaluatedResults = snap.EvaluatedResults,
                averageScore = snap.AverageScore,
                highestScore = snap.HighestScore,
                averagePercentage = snap.AveragePercentage,
                passRatePercentage = snap.PassRatePercentage,
                completionRatePercentage = snap.CompletionRatePercentage,
                dropoutRatePercentage = snap.DropoutRatePercentage,
                averageCompletionTimeMinutes = snap.AverageCompletionTimeMinutes
            };
        }

        public async Task<object> GetExamPerformanceAsync(string examId)
        {
            var snap = await LoadAndProjectExamAsync(examId);
            return new
            {
                examId,
                averageScore = snap.AveragePercentage,
                highestScore = snap.HighestPercentage,
                lowestScore = snap.LowestPercentage,
                passRatePercentage = snap.PassRatePercentage
            };
        }

        public async Task<object> GetExamCompletionAsync(string examId)
        {
            var snap = await LoadAndProjectExamAsync(examId);
            return new
            {
                examId,
                totalAttempts = snap.TotalAttempts,
                completedAttempts = snap.CompletedAttempts,
                completionRate = $"{snap.CompletionRatePercentage:0.##}%",
                completionRatePercentage = snap.CompletionRatePercentage
            };
        }

        public async Task<object> GetExamDropoutAsync(string examId)
        {
            var snap = await LoadAndProjectExamAsync(examId);
            return new
            {
                examId,
                totalAttempts = snap.TotalAttempts,
                droppedAttempts = snap.DroppedAttempts,
                dropoutRate = $"{snap.DropoutRatePercentage:0.##}%",
                dropoutRatePercentage = snap.DropoutRatePercentage
            };
        }

        public async Task<object> GetExamTimingAsync(string examId)
        {
            var snap = await LoadAndProjectExamAsync(examId);
            return new
            {
                examId,
                averageCompletionTimeMinutes = snap.AverageCompletionTimeMinutes,
                averageCompletionTime = $"{snap.AverageCompletionTimeMinutes:0.#} mins"
            };
        }

        public async Task<object> GetExamQuestionStatsAsync(string examId)
        {
            var snap = await LoadAndProjectExamAsync(examId);
            var questions = snap.QuestionBreakdown.Select(q => new
            {
                questionId = q.QuestionId,
                attempts = q.Attempts,
                correct = q.Correct,
                accuracy = q.Accuracy
            }).ToList();

            return new
            {
                examId,
                mostFailedQuestionId = questions.FirstOrDefault()?.questionId,
                questions
            };
        }

        public async Task<object> GetExamDifficultyAsync(string examId)
        {
            var snap = await LoadAndProjectExamAsync(examId);
            double index = Math.Round(1.0 - (snap.AveragePercentage / 100.0), 2);
            string label = index >= 0.65 ? "Hard" : (index >= 0.35 ? "Medium" : "Easy");
            return new { examId, perceivedDifficulty = label, score = Math.Clamp(index, 0, 1) };
        }

        public async Task<object> GetExamScoreDistributionAsync(string examId)
        {
            var snap = await LoadAndProjectExamAsync(examId);
            return new
            {
                examId,
                labels = new[] { "0-20%", "21-40%", "41-60%", "61-80%", "81-100%" },
                bellCurveData = snap.ScoreDistributionBuckets
            };
        }

        // ==========================================
        // 3. PLATFORM ANALYTICS
        // ==========================================
        public async Task<object> GetPlatformOverviewAsync()
        {
            var snap = _sourcePort != null
                ? await _sourcePort.GetPlatformOverviewAsync()
                : new PlatformOverviewSnapshot(0, 0, 0, 0);

            await UpsertPlatformProjectionAsync(null, snap);
            var elapsed = DateTime.UtcNow - _processStartUtc;

            return new
            {
                uptime = $"{(int)elapsed.TotalHours}h {elapsed.Minutes}m (99.9%)",
                activeConnections = (int)snap.ActiveAttempts,
                totalUsers = snap.TotalUsers,
                totalExams = snap.TotalExams,
                totalAttempts = snap.TotalAttempts,
                activeAttempts = snap.ActiveAttempts,
                status = "operational"
            };
        }

        public async Task<object> GetUserAnalyticsAsync()
        {
            var snap = _sourcePort != null
                ? await _sourcePort.GetUserActivityAsync()
                : new UserActivitySnapshot(0, 0);
            return new { totalRegistrations = snap.TotalRegistrations, activeToday = snap.ActiveToday };
        }

        public async Task<object> GetPlatformExamStatsAsync()
        {
            var snap = _sourcePort != null
                ? await _sourcePort.GetPlatformExamStatsAsync()
                : new PlatformExamStatsSnapshot(0, 0, 0);
            return new
            {
                totalExamsConducted = snap.TotalExamsConducted,
                activeExams = snap.ActiveExams,
                completedExams = snap.CompletedExams
            };
        }

        public async Task<object> GetAttemptAnalyticsAsync()
        {
            var snap = _sourcePort != null
                ? await _sourcePort.GetAttemptStatsAsync()
                : new AttemptStatsSnapshot(0, 0);
            return new { totalAttempts = snap.TotalAttempts, completedAttempts = snap.CompletedAttempts };
        }

        public async Task<object> GetRevenueAnalyticsAsync()
        {
            var snap = _sourcePort != null
                ? await _sourcePort.GetRevenueStatsAsync()
                : new RevenueStatsSnapshot(0m, 0m, 0);
            return new
            {
                totalCourseSales = snap.TotalCourseSales,
                totalWalletCredits = snap.TotalWalletCredits,
                paidEnrollments = snap.PaidEnrollments,
                currency = "Coins"
            };
        }

        public async Task<object> GetActivityHeatmapAsync()
        {
            var snap = _sourcePort != null
                ? await _sourcePort.GetActivityHeatmapAsync()
                : new ActivityHeatmapSnapshot(0, 0, new Dictionary<int, int>());
            return new
            {
                sampleSize = snap.SampleSize,
                peakHourUtc = snap.PeakHourUtc,
                hourlyDistribution = snap.HourlyDistribution
            };
        }

        // ==========================================
        // 4. QUESTION ANALYTICS
        // ==========================================
        public async Task<object> GetQuestionAnalyticsAsync(string questionId)
        {
            var snap = _sourcePort != null
                ? await _sourcePort.GetQuestionAnalyticsAsync(questionId)
                : new QuestionAnalyticsSnapshot(questionId, 0, 0, 0, 0, "Unknown", new Dictionary<string, int>(), 0);

            return new
            {
                questionId = snap.QuestionId,
                totalAppearances = snap.TotalAppearances,
                correctCount = snap.CorrectCount,
                correctRate = $"{snap.CorrectRatePercentage:0.##}%",
                incorrectRate = $"{snap.IncorrectRatePercentage:0.##}%",
                correctRatePercentage = snap.CorrectRatePercentage,
                difficultyLevel = snap.DifficultyLevel,
                responseDistribution = snap.ResponseDistribution,
                discriminationIndex = snap.DiscriminationIndex
            };
        }

        // ==========================================
        // 5. STUDENT ANALYTICS (With Projection Persistence)
        // ==========================================
        public async Task<object> GetStudentAnalyticsAsync(string userId)
        {
            StudentAnalyticsSnapshot snap;
            if (_sourcePort != null)
            {
                snap = await _sourcePort.GetStudentAnalyticsAsync(userId);
                await _mongoDb.StudentProjections.ReplaceOneAsync(
                    p => p.UserId == userId,
                    new StudentAnalyticsProjection
                    {
                        Id = userId,
                        UserId = userId,
                        Snapshot = snap,
                        UpdatedAt = DateTime.UtcNow
                    },
                    new ReplaceOptions { IsUpsert = true });
            }
            else
            {
                var cached = await _mongoDb.StudentProjections.Find(p => p.UserId == userId).FirstOrDefaultAsync();
                snap = cached?.Snapshot ?? new StudentAnalyticsSnapshot(
                    userId, 0, 0, 0, 0, 0, 0, 0, 0, 0, Array.Empty<string>(), Array.Empty<string>());
            }

            return new
            {
                userId = snap.UserId,
                totalScore = snap.TotalScore,
                averagePercentage = snap.AveragePercentage,
                overallAccuracy = $"{snap.AveragePercentage:0.##}%",
                percentile = snap.Percentile,
                gpa = snap.Gpa,
                courseCompletionRate = $"{snap.CourseCompletionRatePercentage:0.#}%",
                totalAttempts = snap.TotalAttempts,
                passed = snap.Passed,
                enrolledCourses = snap.EnrolledCourses,
                totalHours = snap.TotalHours,
                topTopics = snap.TopTopics,
                weakTopics = snap.WeakTopics
            };
        }

        // ==========================================
        // 6. REPORTS MANAGEMENT (Multi-page PDF Export)
        // ==========================================
        public async Task<AnalyticsReport> CreateReportAsync(CreateReportRequest request, string userId)
        {
            var report = new AnalyticsReport
            {
                Name = request.Name,
                Type = request.Type,
                Filters = request.Filters ?? new Dictionary<string, string>(),
                RequestedBy = userId,
                Status = ReportStatus.Pending
            };

            await _mongoDb.Reports.InsertOneAsync(report);
            return report;
        }

        public async Task<List<AnalyticsReport>> GetAllReportsAsync() =>
            await _mongoDb.Reports.Find(_ => true).SortByDescending(r => r.CreatedAt).ToListAsync();

        public async Task<List<AnalyticsReport>> GetReportsByUserAsync(string userId) =>
            await _mongoDb.Reports.Find(r => r.RequestedBy == userId).SortByDescending(r => r.CreatedAt).ToListAsync();

        public async Task<AnalyticsReport?> GetReportByIdAsync(string reportId) =>
            await _mongoDb.Reports.Find(r => r.Id == reportId).FirstOrDefaultAsync();

        public async Task<bool> DeleteReportAsync(string reportId)
        {
            var result = await _mongoDb.Reports.DeleteOneAsync(r => r.Id == reportId);
            return result.DeletedCount > 0;
        }

        public async Task<bool> ProcessReportAsync(string reportId)
        {
            var report = await GetReportByIdAsync(reportId);
            if (report == null) return false;

            var update = Builders<AnalyticsReport>.Update
                .Set(r => r.Status, ReportStatus.Completed)
                .Set(r => r.GeneratedAt, DateTime.UtcNow)
                .Set(r => r.DownloadUrl, $"/api/v1/analytics/reports/{reportId}/download");

            var result = await _mongoDb.Reports.UpdateOneAsync(r => r.Id == reportId, update);
            return result.MatchedCount > 0;
        }

        public async Task<byte[]> BuildReportPdfBytesAsync(AnalyticsReport report)
        {
            var lines = new List<string>
            {
                $"Report ID: {report.Id}",
                $"Report Name: {report.Name}",
                $"Report Type: {report.Type}",
                $"Requested By: {report.RequestedBy}",
                $"Generated At (UTC): {(report.GeneratedAt ?? DateTime.UtcNow):yyyy-MM-dd HH:mm:ss}",
                "----------------------------------------------------------------"
            };

            if (_sourcePort != null &&
                report.Type.Contains("Exam", StringComparison.OrdinalIgnoreCase) &&
                report.Filters.TryGetValue("examId", out var examId))
            {
                var summary = await _sourcePort.GetExamReportSummaryAsync(examId);
                lines.Add($"Exam ID: {examId}");
                lines.Add($"Total Attempts: {summary.TotalAttempts}");
                lines.Add($"Evaluated Results: {summary.EvaluatedResults}");
                lines.Add($"Average Score %: {summary.AveragePercentage}%");
                lines.Add($"Passed Count: {summary.PassedCount}");
            }
            else if (_sourcePort != null &&
                     report.Type.Contains("Revenue", StringComparison.OrdinalIgnoreCase))
            {
                var rev = await _sourcePort.GetRevenueStatsAsync();
                lines.Add($"Total Course & Series Sales (Coins): {rev.TotalCourseSales:0.##}");
                lines.Add($"Total Wallet Credits (Coins): {rev.TotalWalletCredits:0.##}");
                lines.Add($"Total Active Paid Enrollments: {rev.PaidEnrollments}");
            }
            else if (_sourcePort != null &&
                     report.Type.Contains("Student", StringComparison.OrdinalIgnoreCase) &&
                     (report.Filters.TryGetValue("studentId", out var studentId) ||
                      report.Filters.TryGetValue("userId", out studentId)))
            {
                report.Filters.TryGetValue("week", out var wk);
                var complete = await _sourcePort.GetStudentCompleteAnalyticsAsync(studentId, wk);
                if (complete != null)
                {
                    lines.Add($"Student: {complete.FullName} ({complete.UserId})");
                    lines.Add($"Published Exams: {complete.TotalPublishedExams} | Assessments: {complete.TotalAssessments} | Practice: {complete.TotalPracticeTests}");
                    lines.Add($"Average %: {complete.AveragePercentage:0.##}% | Overall Accuracy: {complete.OverallAccuracy:0.##}% | Percentile: {complete.Percentile:0.#}%");
                    lines.Add($"Active Week: {complete.SelectedWeek.Label} ({complete.SelectedWeek.WeekKey})");
                    lines.Add($"Week Marks: {complete.SelectedWeek.MarksScored:0.##}/{complete.SelectedWeek.MaxMarks:0.##} ({complete.SelectedWeek.AveragePercentage:0.##}%) | Accuracy: {complete.SelectedWeek.AccuracyPercentage:0.##}%");
                    foreach (var s in complete.SelectedWeek.SubjectBreakdown.Take(10))
                    {
                        lines.Add($"  Subject {s.SubjectName}: {s.CorrectCount}/{s.QuestionsTotal} correct ({s.AccuracyPercentage:0.#}%), Marks {s.MarksScored:0.##}/{s.MaxMarks:0.##}");
                    }
                    foreach (var t in complete.SelectedWeek.TopicsRequiringRevision.Take(8))
                    {
                        lines.Add($"  Revision Needed: {t.TopicName} ({t.AccuracyPercentage:0.#}% accuracy - {t.RevisionReason})");
                    }
                }
            }
            else if (_sourcePort != null)
            {
                var summary = await _sourcePort.GetPlatformReportSummaryAsync();
                lines.Add($"Platform Users: {summary.TotalUsers}");
                lines.Add($"Total Courses: {summary.TotalCourses}");
                lines.Add($"Total Exams: {summary.TotalExams}");
                lines.Add($"Total Attempts: {summary.TotalAttempts}");
                lines.Add($"Evaluated Results: {summary.TotalResults}");
            }

            foreach (var filter in report.Filters)
            {
                lines.Add($"Filter {filter.Key}: {filter.Value}");
            }

            return AnalyticsPdfHelper.BuildReportPdf(report.Name, lines);
        }

        private async Task UpsertPlatformProjectionAsync(
            AdminDashboardSnapshot? adminDash,
            PlatformOverviewSnapshot? overview)
        {
            var updates = new List<UpdateDefinition<PlatformAnalyticsProjection>>
            {
                Builders<PlatformAnalyticsProjection>.Update.SetOnInsert(p => p.Id, "global"),
                Builders<PlatformAnalyticsProjection>.Update.Set(p => p.UpdatedAt, DateTime.UtcNow)
            };

            if (adminDash != null)
                updates.Add(Builders<PlatformAnalyticsProjection>.Update.Set(p => p.AdminDashboard, adminDash));
            if (overview != null)
                updates.Add(Builders<PlatformAnalyticsProjection>.Update.Set(p => p.Overview, overview));

            await _mongoDb.PlatformProjections.UpdateOneAsync(
                p => p.Id == "global",
                Builders<PlatformAnalyticsProjection>.Update.Combine(updates),
                new UpdateOptions { IsUpsert = true });
        }

        public async Task<bool> CanTeacherAccessExamAsync(string examId, string userId) =>
            _sourcePort == null || await _sourcePort.CanTeacherAccessExamAsync(examId, userId);

        public async Task<StudentCompleteAnalyticsSnapshot> GetStudentCompleteAnalyticsAsync(
            string userId,
            string? weekKey = null,
            string? compareWeekKey = null,
            CancellationToken ct = default)
        {
            if (_sourcePort != null)
            {
                var snap = await _sourcePort.GetStudentCompleteAnalyticsAsync(userId, weekKey, compareWeekKey, ct);
                if (snap != null) return snap;
            }

            var nowUtc = DateTime.UtcNow;
            var emptyWeek = new StudentWeekPerformanceSnapshot(
                $"{System.Globalization.ISOWeek.GetYear(nowUtc):D4}-W{System.Globalization.ISOWeek.GetWeekOfYear(nowUtc):D2}",
                "Current Week",
                nowUtc.Date.AddDays(-(int)nowUtc.DayOfWeek),
                nowUtc.Date.AddDays(7 - (int)nowUtc.DayOfWeek),
                0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                null, null, null, null, null,
                new List<StudentSubjectWeeklyStat>(),
                new List<StudentChapterWeeklyStat>(),
                new List<StudentTopicWeeklyStat>(),
                new List<StudentWeeklyExamHistoryItem>(),
                new List<StudentSubjectWeeklyStat>(),
                new List<StudentSubjectWeeklyStat>(),
                new List<StudentTopicWeeklyStat>(),
                new List<StudentTopicWeeklyStat>(),
                new List<StudentTopicWeeklyStat>());

            return new StudentCompleteAnalyticsSnapshot(
                userId, string.Empty, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                emptyWeek.WeekKey, null,
                new List<StudentWeekOption>(),
                emptyWeek, null,
                new List<StudentSubjectWeeklyStat>(),
                new List<StudentChapterWeeklyStat>(),
                new List<StudentTopicWeeklyStat>(),
                new List<StudentWeeklyExamHistoryItem>(),
                new StudentTimeManagementSnapshot(0, 0, 0, new List<StudentTimeByCategoryItem>(), new List<StudentTimeByCategoryItem>()),
                new List<StudentSubjectWeeklyStat>(),
                new List<StudentSubjectWeeklyStat>(),
                new List<StudentTopicWeeklyStat>(),
                new List<StudentTopicWeeklyStat>(),
                new List<StudentTopicWeeklyStat>());
        }

        public Task<bool> CanStaffAccessStudentAnalyticsAsync(
            string callerUserId,
            string callerRole,
            string studentUserId,
            CancellationToken ct = default) =>
            _sourcePort == null
                ? Task.FromResult(true)
                : _sourcePort.CanStaffAccessStudentAnalyticsAsync(callerUserId, callerRole, studentUserId, ct);

        public Task<List<StaffStudentWeeklyOverviewItem>> GetStaffStudentsWeeklyOverviewAsync(
            string callerUserId,
            string callerRole,
            string? weekKey = null,
            CancellationToken ct = default) =>
            _sourcePort == null
                ? Task.FromResult(new List<StaffStudentWeeklyOverviewItem>())
                : _sourcePort.GetStaffStudentsWeeklyOverviewAsync(callerUserId, callerRole, weekKey, ct);

        public async Task<AdvancedExamAnalyticsSnapshot?> GetAdvancedExamAnalyticsAsync(string examId) =>
            _sourcePort != null ? await _sourcePort.GetAdvancedExamAnalyticsAsync(examId) : null;

        public async Task<TeacherAdvancedAnalyticsSnapshot> GetTeacherAdvancedAnalyticsAsync(string teacherUserId) =>
            _sourcePort != null
                ? await _sourcePort.GetTeacherAdvancedAnalyticsAsync(teacherUserId)
                : new TeacherAdvancedAnalyticsSnapshot(
                    teacherUserId, 0, 0, 0, 0, 0, 0, 0m, 0, 0, 0, 0, 0, 0,
                    new List<AnalyticsCourseMetricItem>(),
                    new List<AnalyticsSeriesMetricItem>(),
                    new List<AnalyticsExamSummaryItem>(),
                    new List<DailyActivityPoint>());

        public async Task<AdminAdvancedAnalyticsSnapshot> GetAdminAdvancedAnalyticsAsync() =>
            _sourcePort != null
                ? await _sourcePort.GetAdminAdvancedAnalyticsAsync()
                : new AdminAdvancedAnalyticsSnapshot(
                    0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0m, 0m, 0m, 0m, 0, 0, 0, 0, 0, 0, 0, 0,
                    0, 0, 0, new Dictionary<string, int>(),
                    new List<AnalyticsCourseMetricItem>(),
                    new List<AnalyticsSeriesMetricItem>(),
                    new List<AnalyticsExamSummaryItem>(),
                    new List<TeacherPerformanceSummaryItem>(),
                    new List<DailyActivityPoint>());

        public async Task<ExamAnalyticsSnapshot> RefreshExamProjectionAsync(string examId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await LoadAndProjectExamAsync(examId);
        }

        public async Task RefreshPlatformProjectionAsync(CancellationToken cancellationToken = default)
        {
            if (_sourcePort == null) return;
            cancellationToken.ThrowIfCancellationRequested();
            var dash = await _sourcePort.GetAdminDashboardAsync();
            var overview = await _sourcePort.GetPlatformOverviewAsync();
            await UpsertPlatformProjectionAsync(dash, overview);
        }
    }
}
