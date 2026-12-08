using System.Diagnostics;
using System.Globalization;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Persistence;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using Microsoft.EntityFrameworkCore;
using PlatformEngagementService.Contracts;
using PlatformEngagementService.Models;

namespace PlatformEngagementService.Services;

public sealed class PresenceAndMonitoringService
{
    public const int DefaultHeartbeatWindowSeconds = 90;
    private static readonly DateTime ProcessStartUtc = DateTime.UtcNow;

    private readonly IDbContextFactory<PlatformRelationalDbContext> _dbFactory;
    private readonly RelationalDatabaseOptions _relOptions;
    private readonly RelationalDatabaseReadinessState _relReadiness;
    private readonly RedisFeatureStore _redis;
    private readonly IEngagementDirectoryAndCatalogPort _directory;
    private readonly IStaffScopeAuthorizationPort _scopeAuth;
    private readonly IRealtimeNotificationDispatcher? _dispatcher;

    public PresenceAndMonitoringService(
        IDbContextFactory<PlatformRelationalDbContext> dbFactory,
        RelationalDatabaseOptions relOptions,
        RelationalDatabaseReadinessState relReadiness,
        RedisFeatureStore redis,
        IEngagementDirectoryAndCatalogPort directory,
        IStaffScopeAuthorizationPort scopeAuth,
        IRealtimeNotificationDispatcher? dispatcher = null)
    {
        _dbFactory = dbFactory;
        _relOptions = relOptions;
        _relReadiness = relReadiness;
        _redis = redis;
        _directory = directory;
        _scopeAuth = scopeAuth;
        _dispatcher = dispatcher;
    }

    public async Task<object> RecordHeartbeatAsync(
        string userId,
        string role,
        PresenceHeartbeatRequest request,
        string? ipAddress,
        int connectionDelta = 0,
        CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var activeDate = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await EngagementSqlHelper.EnsureUsersExistAsync(db, _directory, new[] { userId }, ct);

        var row = await db.UserLivePresences.FirstOrDefaultAsync(p => p.UserId == userId, ct);
        if (row == null)
        {
            row = new SqlUserLivePresence
            {
                UserId = userId,
                Role = string.IsNullOrWhiteSpace(role) ? "Student" : role,
                CurrentActivity = string.IsNullOrWhiteSpace(request.CurrentActivity) ? "Online" : request.CurrentActivity.Trim(),
                ActiveCourseId = request.ActiveCourseId,
                ActiveExamId = request.ActiveExamId,
                ActiveSeriesId = request.ActiveSeriesId,
                ConnectionCount = Math.Max(1, connectionDelta),
                IsTabActive = request.IsTabActive,
                LastHeartbeatAtUtc = request.IsTabActive ? now : now.AddMinutes(-5),
                LastIpAddress = ipAddress,
                UpdatedAtUtc = now
            };
            db.UserLivePresences.Add(row);
        }
        else
        {
            row.Role = string.IsNullOrWhiteSpace(role) ? row.Role : role;
            row.CurrentActivity = string.IsNullOrWhiteSpace(request.CurrentActivity) ? "Online" : request.CurrentActivity.Trim();
            row.ActiveCourseId = request.ActiveCourseId;
            row.ActiveExamId = request.ActiveExamId;
            row.ActiveSeriesId = request.ActiveSeriesId;
            if (connectionDelta > 0) row.ConnectionCount += connectionDelta;
            row.IsTabActive = request.IsTabActive;
            // Tab must actually be visible/active to extend live presence expiry
            if (request.IsTabActive)
                row.LastHeartbeatAtUtc = now;
            else
                row.LastHeartbeatAtUtc = now.AddSeconds(-(DefaultHeartbeatWindowSeconds + 30));
            row.LastIpAddress = ipAddress ?? row.LastIpAddress;
            row.UpdatedAtUtc = now;
        }

        if (request.IsTabActive)
        {
            var dau = await db.DailyActiveUsers
                .FirstOrDefaultAsync(d => d.UserId == userId && d.ActiveDateUtc == activeDate, ct);
            if (dau == null)
            {
                db.DailyActiveUsers.Add(new SqlDailyActiveUser
                {
                    Id = Guid.NewGuid(),
                    UserId = userId,
                    Role = row.Role,
                    ActiveDateUtc = activeDate,
                    FirstSeenAtUtc = now,
                    LastSeenAtUtc = now
                });
            }
            else
            {
                dau.LastSeenAtUtc = now;
                dau.Role = row.Role;
            }
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Ignore race on DAU unique index
        }

        if (request.IsTabActive)
        {
            await _redis.SetExpiringValueAsync(
                $"presence:user:{userId}",
                $"{row.Role}|{row.CurrentActivity}",
                TimeSpan.FromSeconds(DefaultHeartbeatWindowSeconds + 5));
        }

        if (_dispatcher != null)
        {
            await _dispatcher.BroadcastPresenceEventAsync("PresenceUpdated", new
            {
                userId,
                role = row.Role,
                activity = row.CurrentActivity,
                isOnline = row.IsTabActive && row.LastHeartbeatAtUtc >= now.AddSeconds(-DefaultHeartbeatWindowSeconds),
                courseId = row.ActiveCourseId,
                examId = row.ActiveExamId,
                updatedAtUtc = now
            }, ct);
        }

        return new
        {
            userId,
            role = row.Role,
            isOnline = row.IsTabActive,
            currentActivity = row.CurrentActivity,
            expiresAtUtc = now.AddSeconds(DefaultHeartbeatWindowSeconds)
        };
    }

    public async Task MarkDisconnectedAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var row = await db.UserLivePresences.FirstOrDefaultAsync(p => p.UserId == userId, ct);
        if (row == null) return;

        row.ConnectionCount = Math.Max(0, row.ConnectionCount - 1);
        if (row.ConnectionCount == 0)
        {
            row.IsTabActive = false;
            row.LastHeartbeatAtUtc = DateTime.UtcNow.AddMinutes(-5);
        }
        row.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        if (_dispatcher != null && row.ConnectionCount == 0)
        {
            await _dispatcher.BroadcastPresenceEventAsync("PresenceUpdated", new
            {
                userId,
                role = row.Role,
                activity = "Offline",
                isOnline = false,
                updatedAtUtc = DateTime.UtcNow
            }, ct);
        }
    }

    public async Task<object> GetLiveMonitoringDashboardAsync(
        string callerUserId,
        string callerRole,
        string? courseId = null,
        string? seriesId = null,
        DateTime? fromUtc = null,
        DateTime? toUtc = null,
        CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var activeThreshold = now.AddSeconds(-DefaultHeartbeatWindowSeconds);
        bool isSuperAdmin = string.Equals(callerRole, "SuperAdmin", StringComparison.OrdinalIgnoreCase);

        var visibleCreators = await _scopeAuth.GetVisibleTeacherIdsForStaffAsync(callerUserId, callerRole, ct);
        var catalog = await _directory.GetCatalogAnalyticsSnapshotAsync(ct);

        var scopedCourses = visibleCreators == null
            ? catalog.Courses
            : catalog.Courses.Where(c => visibleCreators.Contains(c.CreatedBy)).ToList();
        var scopedSeries = visibleCreators == null
            ? catalog.Series
            : catalog.Series.Where(s => visibleCreators.Contains(s.CreatedBy)).ToList();
        var scopedExams = visibleCreators == null
            ? catalog.Exams
            : catalog.Exams.Where(e => visibleCreators.Contains(e.CreatedBy)).ToList();

        if (!string.IsNullOrWhiteSpace(courseId))
        {
            var cFilter = courseId.Trim();
            scopedCourses = scopedCourses.Where(c => c.CourseId == cFilter).ToList();
            if (string.IsNullOrWhiteSpace(seriesId))
            {
                scopedSeries = new List<CatalogSeriesSummary>();
                scopedExams = scopedExams.Where(e => e.CourseId == cFilter).ToList();
            }
        }
        if (!string.IsNullOrWhiteSpace(seriesId))
        {
            var sFilter = seriesId.Trim();
            scopedSeries = scopedSeries.Where(s => s.SeriesId == sFilter).ToList();
            var seriesExamIds = scopedSeries.SelectMany(s => s.ExamIds ?? new List<string>()).ToHashSet(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(courseId))
                scopedCourses = new List<CatalogCourseSummary>();
            scopedExams = scopedExams.Where(e => e.ExamSeriesId == sFilter || seriesExamIds.Contains(e.ExamId)).ToList();
        }

        var courseIdSet = scopedCourses.Select(c => c.CourseId).ToHashSet(StringComparer.Ordinal);
        var seriesIdSet = scopedSeries.Select(s => s.SeriesId).ToHashSet(StringComparer.Ordinal);
        var examIdSet = scopedExams.Select(e => e.ExamId).ToHashSet(StringComparer.Ordinal);

        var scopedEnrollments = catalog.Enrollments.Where(e =>
            ((e.Kind == "Course" && courseIdSet.Contains(e.TargetId)) ||
             (e.Kind == "ExamSeries" && seriesIdSet.Contains(e.TargetId))) &&
            (!fromUtc.HasValue || e.EnrolledAtUtc >= fromUtc.Value) &&
            (!toUtc.HasValue || e.EnrolledAtUtc <= toUtc.Value)).ToList();

        var scopedStudentIds = scopedEnrollments.Select(e => e.UserId)
            .Union(catalog.Attempts.Where(a => examIdSet.Contains(a.ExamId)).Select(a => a.UserId))
            .Distinct(StringComparer.Ordinal)
            .ToHashSet(StringComparer.Ordinal);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var allLiveRows = await db.UserLivePresences
            .AsNoTracking()
            .Where(p => p.IsTabActive && p.LastHeartbeatAtUtc >= activeThreshold)
            .ToListAsync(ct);

        // Apply strict isolation for Admins!
        var visibleLiveRows = isSuperAdmin
            ? allLiveRows
            : allLiveRows.Where(p =>
                p.UserId == callerUserId ||
                (p.Role == "Teacher" && visibleCreators != null && visibleCreators.Contains(p.UserId)) ||
                (p.Role == "Student" && scopedStudentIds.Contains(p.UserId))).ToList();

        int studentsOnline = visibleLiveRows.Count(p => p.Role == "Student");
        int teachersOnline = visibleLiveRows.Count(p => p.Role == "Teacher");
        int adminsOnline = isSuperAdmin ? visibleLiveRows.Count(p => p.Role == "Admin") : 1; // caller admin
        int superAdminsOnline = isSuperAdmin ? visibleLiveRows.Count(p => p.Role == "SuperAdmin") : 0;

        int studentsStudying = visibleLiveRows.Count(p => p.Role == "Student" && p.CurrentActivity == "Studying");
        int studentsAttemptingExam = visibleLiveRows.Count(p => p.Role == "Student" && p.CurrentActivity == "ExamAttempt");

        var todayStr = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var weekAgoStr = now.AddDays(-6).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var monthAgoStr = now.AddDays(-29).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var dauQuery = db.DailyActiveUsers.AsNoTracking().Where(d => string.Compare(d.ActiveDateUtc, monthAgoStr) >= 0);
        if (!isSuperAdmin)
        {
            var permittedUsers = scopedStudentIds
                .Union(visibleCreators ?? new HashSet<string>())
                .ToHashSet(StringComparer.Ordinal);
            dauQuery = dauQuery.Where(d => permittedUsers.Contains(d.UserId));
        }

        var dauRows = await dauQuery.Select(d => new { d.UserId, d.ActiveDateUtc }).ToListAsync(ct);
        int dau = dauRows.Where(d => d.ActiveDateUtc == todayStr).Select(d => d.UserId).Distinct().Count();
        int wau = dauRows.Where(d => string.Compare(d.ActiveDateUtc, weekAgoStr) >= 0).Select(d => d.UserId).Distinct().Count();
        int mau = dauRows.Select(d => d.UserId).Distinct().Count();

        var roleCounts = await _directory.GetRoleCountsAsync(ct);
        int visibleTeachersCount = isSuperAdmin
            ? (int)roleCounts.TotalTeachers
            : (visibleCreators?.Count(id => id != callerUserId) ?? 0);

        var liveUsersDetailIds = visibleLiveRows.Take(50).Select(p => p.UserId).Distinct();
        var userMap = await _directory.GetUsersByIdsAsync(liveUsersDetailIds, ct);

        return new
        {
            generatedAtUtc = now,
            heartbeatWindowSeconds = DefaultHeartbeatWindowSeconds,
            scope = isSuperAdmin ? "GlobalPlatform" : "ConnectedTeachersOnly",
            connectedTeachersCount = visibleTeachersCount,
            overview = new
            {
                totalRegisteredStudents = isSuperAdmin ? roleCounts.TotalStudents : scopedStudentIds.Count,
                activeStudentsNow = studentsOnline,
                totalRegisteredTeachers = visibleTeachersCount,
                activeTeachersNow = teachersOnline,
                activeAdminsNow = adminsOnline + superAdminsOnline,
                totalOnlineNow = visibleLiveRows.Count,
                studentsCurrentlyStudying = studentsStudying,
                studentsCurrentlyAttemptingExams = studentsAttemptingExam,
                totalCourses = scopedCourses.Count,
                totalExamSeries = scopedSeries.Count,
                totalExams = scopedExams.Count,
                totalEnrollments = scopedEnrollments.Count,
                dau,
                wau,
                mau
            },
            liveUsers = visibleLiveRows.Take(50).Select(p =>
            {
                userMap.TryGetValue(p.UserId, out var u);
                return new
                {
                    p.UserId,
                    fullName = u?.FullName ?? p.UserId,
                    email = u?.Email ?? "",
                    profilePicture = u?.ProfilePicture,
                    p.Role,
                    p.CurrentActivity,
                    p.ActiveCourseId,
                    p.ActiveExamId,
                    p.ActiveSeriesId,
                    p.LastHeartbeatAtUtc
                };
            }).ToList()
        };
    }

    public async Task<object> GetTeachersMonitoringAsync(
        string callerUserId,
        string callerRole,
        CancellationToken ct = default)
    {
        bool isSuperAdmin = string.Equals(callerRole, "SuperAdmin", StringComparison.OrdinalIgnoreCase);
        var visibleCreators = await _scopeAuth.GetVisibleTeacherIdsForStaffAsync(callerUserId, callerRole, ct);

        List<string> teacherIds;
        if (isSuperAdmin)
        {
            var allTeachers = await _directory.SearchUsersByRoleAsync("Teacher", null, 300, ct);
            teacherIds = allTeachers.Select(t => t.UserId).ToList();
        }
        else
        {
            teacherIds = (visibleCreators ?? new HashSet<string>())
                .Where(id => !string.Equals(id, callerUserId, StringComparison.Ordinal))
                .ToList();
        }

        if (teacherIds.Count == 0)
            return new { teachers = Array.Empty<object>(), scope = isSuperAdmin ? "Global" : "AcceptedConnectionsOnly" };

        var catalog = await _directory.GetCatalogAnalyticsSnapshotAsync(ct);
        var userMap = await _directory.GetUsersByIdsAsync(teacherIds, ct);

        var now = DateTime.UtcNow;
        var activeThreshold = now.AddSeconds(-DefaultHeartbeatWindowSeconds);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var liveMap = (await db.UserLivePresences
            .AsNoTracking()
            .Where(p => teacherIds.Contains(p.UserId) && p.IsTabActive && p.LastHeartbeatAtUtc >= activeThreshold)
            .ToListAsync(ct))
            .ToDictionary(p => p.UserId, StringComparer.Ordinal);

        var items = teacherIds.Select(tid =>
        {
            userMap.TryGetValue(tid, out var u);
            var tCourses = catalog.Courses.Where(c => c.CreatedBy == tid).ToList();
            var tSeries = catalog.Series.Where(s => s.CreatedBy == tid).ToList();
            var tExams = catalog.Exams.Where(e => e.CreatedBy == tid).ToList();

            var cIds = tCourses.Select(c => c.CourseId).ToHashSet(StringComparer.Ordinal);
            var sIds = tSeries.Select(s => s.SeriesId).ToHashSet(StringComparer.Ordinal);
            var eIds = tExams.Select(e => e.ExamId).ToHashSet(StringComparer.Ordinal);

            int enrolledStudents = catalog.Enrollments
                .Where(e => (e.Kind == "Course" && cIds.Contains(e.TargetId)) || (e.Kind == "ExamSeries" && sIds.Contains(e.TargetId)))
                .Select(e => e.UserId)
                .Distinct()
                .Count();

            int attemptsCount = catalog.Attempts.Count(a => eIds.Contains(a.ExamId));
            liveMap.TryGetValue(tid, out var pres);

            return new
            {
                teacherUserId = tid,
                fullName = u?.FullName ?? tid,
                email = u?.Email ?? "",
                profilePicture = u?.ProfilePicture,
                isOnline = pres != null,
                currentActivity = pres?.CurrentActivity ?? "Offline",
                lastHeartbeatAtUtc = pres?.LastHeartbeatAtUtc,
                coursesCount = tCourses.Count,
                examSeriesCount = tSeries.Count,
                examsCount = tExams.Count,
                uniqueStudentsCount = enrolledStudents,
                totalAttemptsCount = attemptsCount
            };
        }).ToList();

        return new { scope = isSuperAdmin ? "Global" : "AcceptedConnectionsOnly", teachers = items };
    }

    public async Task<object> GetCoursesAnalyticsAsync(
        string callerUserId,
        string callerRole,
        string? search = null,
        CancellationToken ct = default)
    {
        var visibleCreators = await _scopeAuth.GetVisibleTeacherIdsForStaffAsync(callerUserId, callerRole, ct);
        var catalog = await _directory.GetCatalogAnalyticsSnapshotAsync(ct);

        var courses = visibleCreators == null
            ? catalog.Courses
            : catalog.Courses.Where(c => visibleCreators.Contains(c.CreatedBy)).ToList();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            courses = courses.Where(c =>
                c.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                c.CourseId.Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var courseIds = courses.Select(c => c.CourseId).ToList();
        var progressAll = courseIds.Count > 0
            ? await db.CourseProgressEntries.AsNoTracking().Where(p => courseIds.Contains(p.CourseId) && p.IsCompleted).ToListAsync(ct)
            : new List<SqlCourseProgressEntry>();

        var result = courses.Select(c =>
        {
            var enrolledUsers = catalog.Enrollments
                .Where(e => e.Kind == "Course" && e.TargetId == c.CourseId)
                .Select(e => e.UserId)
                .Distinct()
                .ToList();

            double avgCompletion = 0;
            if (enrolledUsers.Count > 0 && c.TotalCurriculumItems > 0)
            {
                avgCompletion = Math.Round(enrolledUsers.Average(uid =>
                {
                    int done = progressAll.Count(p => p.CourseId == c.CourseId && p.UserId == uid);
                    return Math.Min(100.0, done * 100.0 / c.TotalCurriculumItems);
                }), 1);
            }

            var cExams = catalog.Exams.Where(e => e.CourseId == c.CourseId).Select(e => e.ExamId).ToHashSet(StringComparer.Ordinal);
            var attempts = catalog.Attempts.Count(a => cExams.Contains(a.ExamId));
            int assessmentCount = catalog.AssessmentsByCourse?.GetValueOrDefault(c.CourseId) ?? 0;

            return new
            {
                c.CourseId,
                c.Title,
                c.Category,
                c.CreatedBy,
                c.IsPublished,
                c.TotalCurriculumItems,
                enrolledStudents = enrolledUsers.Count,
                averageCompletionPercentage = avgCompletion,
                linkedExamsCount = cExams.Count + assessmentCount,
                examAttemptsCount = attempts
            };
        }).ToList();

        return new { courses = result };
    }

    public async Task<(bool Found, bool Forbidden, object? Data)> GetCourseStudentsDrilldownAsync(
        string callerUserId,
        string callerRole,
        string courseId,
        CancellationToken ct = default)
    {
        var catalog = await _directory.GetCatalogAnalyticsSnapshotAsync(ct);
        var course = catalog.Courses.FirstOrDefault(c => c.CourseId == courseId);
        if (course == null) return (false, false, null);

        if (!await _scopeAuth.CanAccessCreatorAsync(course.CreatedBy, callerUserId, callerRole, ct))
            return (true, true, null);

        var enrollments = catalog.Enrollments.Where(e => e.Kind == "Course" && e.TargetId == courseId).ToList();
        var studentIds = enrollments.Select(e => e.UserId).Distinct().ToList();
        var users = await _directory.GetUsersByIdsAsync(studentIds, ct);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var now = DateTime.UtcNow;
        var activeThreshold = now.AddSeconds(-DefaultHeartbeatWindowSeconds);

        var progressRows = studentIds.Count > 0
            ? await db.CourseProgressEntries.AsNoTracking().Where(p => p.CourseId == courseId && studentIds.Contains(p.UserId)).ToListAsync(ct)
            : new List<SqlCourseProgressEntry>();
        var studyEvents = studentIds.Count > 0
            ? await db.StudyActivityEvents.AsNoTracking().Where(e => e.CourseId == courseId && studentIds.Contains(e.UserId)).ToListAsync(ct)
            : new List<SqlStudyActivityEvent>();
        var liveRows = studentIds.Count > 0
            ? await db.UserLivePresences.AsNoTracking().Where(p => studentIds.Contains(p.UserId) && p.IsTabActive && p.LastHeartbeatAtUtc >= activeThreshold).ToListAsync(ct)
            : new List<SqlUserLivePresence>();
        var liveSet = liveRows.ToDictionary(p => p.UserId, StringComparer.Ordinal);

        var cExams = catalog.Exams.Where(e => e.CourseId == courseId).Select(e => e.ExamId).ToHashSet(StringComparer.Ordinal);

        var students = enrollments.Select(enr =>
        {
            users.TryGetValue(enr.UserId, out var u);
            var stuProg = progressRows.Where(p => p.UserId == enr.UserId).ToList();
            int completed = stuProg.Count(p => p.IsCompleted);
            double completionPct = course.TotalCurriculumItems > 0
                ? Math.Round(Math.Min(100.0, completed * 100.0 / course.TotalCurriculumItems), 1)
                : 0;
            int totalStudyMinutes = (int)Math.Round(
                (studyEvents.Where(e => e.UserId == enr.UserId).Sum(e => e.DurationSeconds) + stuProg.Sum(p => p.WatchedSeconds)) / 60.0);

            var stuResults = catalog.Results.Where(r => r.UserId == enr.UserId && cExams.Contains(r.ExamId)).ToList();
            liveSet.TryGetValue(enr.UserId, out var live);

            return new
            {
                userId = enr.UserId,
                fullName = u?.FullName ?? enr.UserId,
                email = u?.Email ?? "",
                profilePicture = u?.ProfilePicture,
                enrolledAtUtc = enr.EnrolledAtUtc,
                completedItems = completed,
                totalItems = course.TotalCurriculumItems,
                completionPercentage = completionPct,
                studyMinutes = totalStudyMinutes,
                examsAttempted = catalog.Attempts.Count(a => a.UserId == enr.UserId && cExams.Contains(a.ExamId)),
                averageExamPercentage = stuResults.Count > 0 ? Math.Round(stuResults.Average(r => r.Percentage), 1) : 0,
                isOnline = live != null,
                liveActivity = live?.CurrentActivity ?? "Offline",
                lastActivityAtUtc = stuProg.Count > 0 ? stuProg.Max(p => p.LastAccessedAtUtc) : (DateTime?)null
            };
        }).ToList();

        return (true, false, new
        {
            course = new { course.CourseId, course.Title, course.Category, course.TotalCurriculumItems, enrolledCount = students.Count },
            students
        });
    }

    public async Task<object> GetExamSeriesAnalyticsAsync(
        string callerUserId,
        string callerRole,
        string? search = null,
        CancellationToken ct = default)
    {
        var visibleCreators = await _scopeAuth.GetVisibleTeacherIdsForStaffAsync(callerUserId, callerRole, ct);
        var catalog = await _directory.GetCatalogAnalyticsSnapshotAsync(ct);

        var seriesList = visibleCreators == null
            ? catalog.Series
            : catalog.Series.Where(s => visibleCreators.Contains(s.CreatedBy)).ToList();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            seriesList = seriesList.Where(s =>
                s.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                s.SeriesId.Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        var list = seriesList.Select(s =>
        {
            var enrolled = catalog.Enrollments.Where(e => e.Kind == "ExamSeries" && e.TargetId == s.SeriesId).Select(e => e.UserId).Distinct().ToHashSet();
            var examIds = s.ExamIds.Concat(catalog.Exams.Where(e => e.ExamSeriesId == s.SeriesId).Select(e => e.ExamId)).Distinct().ToHashSet();
            var attempts = catalog.Attempts.Where(a => examIds.Contains(a.ExamId)).ToList();
            var results = catalog.Results.Where(r => examIds.Contains(r.ExamId)).ToList();
            int uniqueAttempting = attempts.Select(a => a.UserId).Distinct().Count();
            double participationRate = enrolled.Count > 0 ? Math.Round(Math.Min(100.0, uniqueAttempting * 100.0 / enrolled.Count), 1) : 0;

            return new
            {
                s.SeriesId,
                s.Title,
                s.CreatedBy,
                s.IsPublished,
                s.IsArchived,
                examsCount = examIds.Count,
                materialsCount = s.MaterialsCount,
                enrolledStudents = enrolled.Count,
                totalAttempts = attempts.Count,
                participationRatePercentage = participationRate,
                averageScorePercentage = results.Count > 0 ? Math.Round(results.Average(r => r.Percentage), 1) : 0,
                passRatePercentage = results.Count > 0 ? Math.Round(results.Count(r => r.IsPassed) * 100.0 / results.Count, 1) : 0
            };
        }).ToList();

        return new { examSeries = list };
    }

    public async Task<(bool Found, bool Forbidden, object? Data)> GetExamSeriesStudentsDrilldownAsync(
        string callerUserId,
        string callerRole,
        string seriesId,
        CancellationToken ct = default)
    {
        var catalog = await _directory.GetCatalogAnalyticsSnapshotAsync(ct);
        var series = catalog.Series.FirstOrDefault(s => s.SeriesId == seriesId);
        if (series == null) return (false, false, null);

        if (!await _scopeAuth.CanAccessCreatorAsync(series.CreatedBy, callerUserId, callerRole, ct))
            return (true, true, null);

        var enrollments = catalog.Enrollments.Where(e => e.Kind == "ExamSeries" && e.TargetId == seriesId).ToList();
        var examIds = series.ExamIds.Concat(catalog.Exams.Where(e => e.ExamSeriesId == seriesId).Select(e => e.ExamId)).Distinct().ToHashSet();

        var studentIds = enrollments.Select(e => e.UserId).Distinct().ToList();
        var users = await _directory.GetUsersByIdsAsync(studentIds, ct);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var now = DateTime.UtcNow;
        var activeThreshold = now.AddSeconds(-DefaultHeartbeatWindowSeconds);
        var liveMap = studentIds.Count > 0
            ? (await db.UserLivePresences.AsNoTracking().Where(p => studentIds.Contains(p.UserId) && p.IsTabActive && p.LastHeartbeatAtUtc >= activeThreshold).ToListAsync(ct))
                .ToDictionary(p => p.UserId, StringComparer.Ordinal)
            : new Dictionary<string, SqlUserLivePresence>();

        var students = enrollments.Select(enr =>
        {
            users.TryGetValue(enr.UserId, out var u);
            var stuAttempts = catalog.Attempts.Where(a => a.UserId == enr.UserId && examIds.Contains(a.ExamId)).ToList();
            var stuResults = catalog.Results.Where(r => r.UserId == enr.UserId && examIds.Contains(r.ExamId)).ToList();
            liveMap.TryGetValue(enr.UserId, out var live);

            return new
            {
                userId = enr.UserId,
                fullName = u?.FullName ?? enr.UserId,
                email = u?.Email ?? "",
                profilePicture = u?.ProfilePicture,
                enrolledAtUtc = enr.EnrolledAtUtc,
                examsCompleted = stuAttempts.Count(a => a.Status is "Submitted" or "Evaluated"),
                totalExamsInSeries = examIds.Count,
                averagePercentage = stuResults.Count > 0 ? Math.Round(stuResults.Average(r => r.Percentage), 1) : 0,
                passedCount = stuResults.Count(r => r.IsPassed),
                isOnline = live != null,
                liveActivity = live?.CurrentActivity ?? "Offline"
            };
        }).ToList();

        return (true, false, new
        {
            series = new { series.SeriesId, series.Title, totalExams = examIds.Count, enrolledCount = students.Count },
            students
        });
    }

    public async Task<object> GetSuperAdminSystemOverviewAsync(CancellationToken ct = default)
    {
        var liveGlobal = await GetLiveMonitoringDashboardAsync("SUPERADMIN", "SuperAdmin", null, null, null, null, ct);
        var mongoHealth = await _directory.GetMongoHealthSummaryAsync(ct);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var pendingConnections = await db.TeacherAdminConnections.CountAsync(c => c.Status == "Pending", ct);
        var activeConnections = await db.TeacherAdminConnections.CountAsync(c => c.Status == "Accepted", ct);
        var totalStudyHours = Math.Round((await db.StudentStudyProfiles.SumAsync(p => (long?)p.TotalStudySeconds, ct) ?? 0) / 3600.0, 1);
        var totalPointTx = await db.PointsLedger.CountAsync(ct);

        var proc = Process.GetCurrentProcess();
        var activeSockets = await db.UserLivePresences
            .Where(p => p.IsTabActive && p.LastHeartbeatAtUtc >= DateTime.UtcNow.AddSeconds(-DefaultHeartbeatWindowSeconds))
            .SumAsync(p => (int?)p.ConnectionCount, ct) ?? 0;

        return new
        {
            uptimeSeconds = (long)(DateTime.UtcNow - ProcessStartUtc).TotalSeconds,
            processMemoryMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1),
            signalRConnections = new { activePresenceSockets = activeSockets },
            connectionsSummary = new { pendingConnections, activeConnections },
            engagementSummary = new { totalStudyHours, totalPointTransactions = totalPointTx },
            mongo = mongoHealth,
            live = liveGlobal
        };
    }

    public async Task<object> GetSuperAdminDatabaseHealthAsync(CancellationToken ct = default)
    {
        var mongoHealth = await _directory.GetMongoHealthSummaryAsync(ct);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var sw = Stopwatch.StartNew();
        bool sqlCanConnect = await db.Database.CanConnectAsync(ct);
        sw.Stop();

        var tableCounts = new
        {
            userDirectory = await db.UserDirectory.CountAsync(ct),
            teacherAdminConnections = await db.TeacherAdminConnections.CountAsync(ct),
            connectionHistory = await db.ConnectionHistory.CountAsync(ct),
            studentStudyProfiles = await db.StudentStudyProfiles.CountAsync(ct),
            studySessions = await db.StudySessions.CountAsync(ct),
            dailyStudySummaries = await db.DailyStudySummaries.CountAsync(ct),
            studyActivityEvents = await db.StudyActivityEvents.CountAsync(ct),
            courseProgressEntries = await db.CourseProgressEntries.CountAsync(ct),
            pointRules = await db.PointRules.CountAsync(ct),
            pointsLedger = await db.PointsLedger.CountAsync(ct),
            leaderboardSnapshots = await db.LeaderboardSnapshots.CountAsync(ct),
            userLivePresence = await db.UserLivePresences.CountAsync(ct),
            dailyActiveUsers = await db.DailyActiveUsers.CountAsync(ct),
            examSeriesCatalog = await db.ExamSeriesCatalog.CountAsync(ct),
            examSeriesExamMap = await db.ExamSeriesExamMap.CountAsync(ct)
        };

        return new
        {
            relationalDatabase = new
            {
                provider = _relOptions.Provider,
                isPostgres = _relOptions.IsPostgres,
                ready = _relReadiness.IsReady && sqlCanConnect,
                pingLatencyMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                lastError = _relReadiness.LastError,
                tableCounts
            },
            redis = new
            {
                enabled = _redis.IsRedisConnected
            },
            mongodb = mongoHealth
        };
    }

    public async Task<int> CleanupExpiredPresenceAndIdleStudySessionsAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var stalePresenceCutoff = now.AddSeconds(-DefaultHeartbeatWindowSeconds);
        var staleStudyCutoff = now.AddMinutes(-5);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var stalePres = await db.UserLivePresences
            .Where(p => p.IsTabActive && p.LastHeartbeatAtUtc < stalePresenceCutoff)
            .ToListAsync(ct);
        foreach (var p in stalePres)
        {
            p.IsTabActive = false;
            p.UpdatedAtUtc = now;
        }

        var staleStudy = await db.StudySessions
            .Where(s => s.IsActive && s.LastHeartbeatAtUtc < staleStudyCutoff)
            .ToListAsync(ct);
        foreach (var s in staleStudy)
        {
            s.IsActive = false;
            s.EndedAtUtc = s.LastHeartbeatAtUtc;
        }

        if (stalePres.Count > 0 || staleStudy.Count > 0)
            await db.SaveChangesAsync(ct);

        // Background streak hygiene: reset obviously broken streaks older than 2 full UTC days
        // without touching longest streaks, historical daily summaries, or badges.
        var safeBrokenCutoff = DateTime.UtcNow.AddDays(-2).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var brokenProfiles = await db.StudentStudyProfiles
            .Where(p => p.CurrentStreak > 0 &&
                        p.LastQualifiedLocalDate != null &&
                        string.Compare(p.LastQualifiedLocalDate, safeBrokenCutoff) < 0)
            .Take(200)
            .ToListAsync(ct);
        if (brokenProfiles.Count > 0)
        {
            foreach (var p in brokenProfiles)
            {
                p.CurrentStreak = 0;
                p.UpdatedAtUtc = now;
            }
            var brokenIds = brokenProfiles.Select(p => p.UserId).ToList();
            var snaps = await db.LeaderboardSnapshots
                .Where(s => brokenIds.Contains(s.UserId) && s.CurrentStreak > 0)
                .ToListAsync(ct);
            foreach (var s in snaps)
            {
                s.CurrentStreak = 0;
                s.UpdatedAtUtc = now;
            }
            await db.SaveChangesAsync(ct);
        }

        return stalePres.Count + staleStudy.Count + brokenProfiles.Count;
    }
}
