using System.Diagnostics;
using AuthService.Models;
using CourseService.Models.V1;
using EnrollmentService.Models;
using ExamAttemptService.Models;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamService.Models;
using Microsoft.AspNetCore.SignalR;
using MongoDB.Bson;
using MongoDB.Driver;
using NotificationService.Models;
using NotificationService.Services;
using PlatformEngagementService.Contracts;
using PlatformEngagementService.Hubs;
using PlatformEngagementService.Models;
using ResultService.Models;

namespace ExamPlatform.HostComposition.Adapters;

public sealed class EngagementDirectoryAdapter : IEngagementDirectoryAndCatalogPort
{
    private readonly AuthService.Services.MongoDbService _authDb;
    private readonly CourseService.Services.MongoDbService _courseDb;
    private readonly ExamService.Services.MongoDbService _examDb;
    private readonly ExamAttemptService.Services.MongoDbService _attemptDb;
    private readonly ResultService.Services.MongoDbService _resultDb;
    private readonly EnrollmentService.Services.MongoDbService _enrollmentDb;
    private readonly QuestionBankService.Services.MongoDbService _questionDb;

    public EngagementDirectoryAdapter(
        AuthService.Services.MongoDbService authDb,
        CourseService.Services.MongoDbService courseDb,
        ExamService.Services.MongoDbService examDb,
        ExamAttemptService.Services.MongoDbService attemptDb,
        ResultService.Services.MongoDbService resultDb,
        EnrollmentService.Services.MongoDbService enrollmentDb,
        QuestionBankService.Services.MongoDbService questionDb)
    {
        _authDb = authDb;
        _courseDb = courseDb;
        _examDb = examDb;
        _attemptDb = attemptDb;
        _resultDb = resultDb;
        _enrollmentDb = enrollmentDb;
        _questionDb = questionDb;
    }

    public async Task<Dictionary<string, ConnectionUserSummaryDto>> GetUsersByIdsAsync(
        IEnumerable<string> userIds,
        CancellationToken ct = default)
    {
        var ids = userIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0) return new Dictionary<string, ConnectionUserSummaryDto>(StringComparer.Ordinal);

        var users = await _authDb.Users
            .Find(u => !u.IsDeleted && ids.Contains(u.UserId))
            .Project(u => new
            {
                u.UserId,
                u.FullName,
                u.Email,
                u.Role,
                u.ProfilePicture,
                u.IsActive
            })
            .ToListAsync(ct);

        return users
            .Select(u => new ConnectionUserSummaryDto(
                u.UserId,
                u.FullName,
                u.Email,
                u.Role.ToString(),
                u.ProfilePicture,
                u.IsActive))
            .ToDictionary(u => u.UserId, StringComparer.Ordinal);
    }

    public async Task<List<ConnectionUserSummaryDto>> SearchUsersByRoleAsync(
        string role,
        string? search,
        int limit = 50,
        CancellationToken ct = default)
    {
        if (!Enum.TryParse<UserRole>(role, true, out var parsedRole))
            return new List<ConnectionUserSummaryDto>();

        var fb = Builders<User>.Filter;
        var filters = new List<FilterDefinition<User>>
        {
            fb.Eq(u => u.IsDeleted, false),
            fb.Eq(u => u.IsActive, true),
            fb.Eq(u => u.Role, parsedRole)
        };

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = System.Text.RegularExpressions.Regex.Escape(search.Trim());
            var regex = new BsonRegularExpression(term, "i");
            filters.Add(fb.Or(
                fb.Regex(u => u.FullName, regex),
                fb.Regex(u => u.Email, regex),
                fb.Regex(u => u.UserId, regex)));
        }

        var rows = await _authDb.Users
            .Find(fb.And(filters))
            .SortBy(u => u.FullName)
            .Limit(Math.Clamp(limit, 1, 300))
            .Project(u => new
            {
                u.UserId,
                u.FullName,
                u.Email,
                u.Role,
                u.ProfilePicture,
                u.IsActive
            })
            .ToListAsync(ct);

        return rows
            .Select(u => new ConnectionUserSummaryDto(
                u.UserId,
                u.FullName,
                u.Email,
                u.Role.ToString(),
                u.ProfilePicture,
                u.IsActive))
            .ToList();
    }

    public async Task<(long TotalStudents, long TotalTeachers, long TotalAdmins, long TotalSuperAdmins)> GetRoleCountsAsync(
        CancellationToken ct = default)
    {
        var stuTask = _authDb.Users.CountDocumentsAsync(u => !u.IsDeleted && u.Role == UserRole.Student, cancellationToken: ct);
        var tchTask = _authDb.Users.CountDocumentsAsync(u => !u.IsDeleted && u.Role == UserRole.Teacher, cancellationToken: ct);
        var admTask = _authDb.Users.CountDocumentsAsync(u => !u.IsDeleted && u.Role == UserRole.Admin, cancellationToken: ct);
        var supTask = _authDb.Users.CountDocumentsAsync(u => !u.IsDeleted && u.Role == UserRole.SuperAdmin, cancellationToken: ct);
        await Task.WhenAll(stuTask, tchTask, admTask, supTask);
        return (await stuTask, await tchTask, await admTask, await supTask);
    }

    public async Task<CatalogAnalyticsSnapshot> GetCatalogAnalyticsSnapshotAsync(CancellationToken ct = default)
    {
        var coursesTask = _courseDb.Courses
            .Find(_ => true)
            .Project(c => new
            {
                c.CourseId,
                c.Title,
                c.Level,
                c.CreatedBy,
                c.Status,
                c.CoursePrice,
                c.DiscountCoursePrice,
                c.Sections
            })
            .ToListAsync(ct);

        var seriesTask = _examDb.ExamSeries
            .Find(_ => true)
            .Project(s => new
            {
                s.SeriesId,
                s.Title,
                s.CreatedBy,
                s.IsPublished,
                s.IsArchived,
                s.ExamIds,
                Materials = s.Materials
            })
            .ToListAsync(ct);

        var examsTask = _examDb.Exams
            .Find(_ => true)
            .Project(e => new
            {
                e.ExamId,
                e.Title,
                e.CreatedBy,
                e.CourseId,
                e.ExamSeriesId,
                e.Status,
                e.TotalMarks,
                e.PassingMarks
            })
            .ToListAsync(ct);

        var courseEnrTask = _enrollmentDb.Enrollments
            .Find(e => e.Status == EnrollmentStatus.Active)
            .Project(e => new CatalogEnrollmentRecord(e.UserId, e.CourseId, "Course", e.EnrolledAt))
            .ToListAsync(ct);

        var seriesEnrTask = _enrollmentDb.ExamSeriesEnrollments
            .Find(e => e.Status == EnrollmentStatus.Active)
            .Project(e => new CatalogEnrollmentRecord(e.UserId, e.SeriesId, "ExamSeries", e.EnrolledAt))
            .ToListAsync(ct);

        var attemptsTask = _attemptDb.ExamAttempts
            .Find(_ => true)
            .Project(a => new
            {
                a.Id,
                a.ExamId,
                a.StudentId,
                a.Status,
                a.StartedAt,
                a.SubmittedAt
            })
            .ToListAsync(ct);

        var resultsTask = _resultDb.Results
            .Find(r => !r.IsAwaitingAnswerKey)
            .Project(r => new
            {
                r.ExamId,
                r.UserId,
                r.TotalScore,
                r.MaxScore,
                r.Percentage,
                r.IsPassed,
                r.Status
            })
            .ToListAsync(ct);

        var assessmentsTask = _courseDb.CourseAssessments
            .Find(a => !a.IsArchived)
            .Project(a => a.CourseId)
            .ToListAsync(ct);

        await Task.WhenAll(coursesTask, seriesTask, examsTask, courseEnrTask, seriesEnrTask, attemptsTask, resultsTask, assessmentsTask);

        var courses = (await coursesTask).Select(c =>
        {
            var itemIds = (c.Sections ?? new List<CourseSection>())
                .SelectMany(s => s.Items ?? new List<CurriculumItem>())
                .Select(i => i.Id)
                .ToList();
            return new CatalogCourseSummary(
                c.CourseId,
                c.Title,
                c.Level.ToString(),
                c.CreatedBy,
                c.Status == CourseStatus.Published,
                c.CoursePrice,
                c.DiscountCoursePrice,
                itemIds.Count,
                itemIds);
        }).ToList();

        var series = (await seriesTask).Select(s => new CatalogSeriesSummary(
            s.SeriesId,
            s.Title,
            s.CreatedBy,
            s.IsPublished,
            s.IsArchived,
            s.ExamIds?.Count ?? 0,
            s.Materials?.Count ?? 0,
            s.ExamIds ?? new List<string>())).ToList();

        var exams = (await examsTask).Select(e => new CatalogExamSummary(
            e.ExamId,
            e.Title,
            e.CreatedBy,
            e.CourseId,
            e.ExamSeriesId,
            e.Status.ToString(),
            e.TotalMarks,
            e.PassingMarks)).ToList();

        var enrollments = (await courseEnrTask).Concat(await seriesEnrTask).ToList();

        var attempts = (await attemptsTask).Select(a => new CatalogAttemptRecord(
            a.Id,
            a.ExamId,
            a.StudentId,
            a.Status.ToString(),
            a.StartedAt,
            a.SubmittedAt)).ToList();

        var results = (await resultsTask).Select(r => new CatalogResultRecord(
            r.ExamId,
            r.UserId,
            r.TotalScore,
            r.MaxScore,
            r.Percentage,
            r.IsPassed,
            r.Status.ToString())).ToList();

        var assessmentsByCourse = (await assessmentsTask)
            .Where(cid => !string.IsNullOrWhiteSpace(cid))
            .GroupBy(cid => cid, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        return new CatalogAnalyticsSnapshot(
            courses,
            series,
            exams,
            enrollments,
            attempts,
            results,
            assessmentsByCourse);
    }

    public async Task<CatalogCourseSummary?> GetCourseSummaryAsync(string courseId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(courseId)) return null;

        var c = await _courseDb.Courses
            .Find(x => x.CourseId == courseId || x.Id == courseId)
            .Project(x => new
            {
                x.CourseId,
                x.Title,
                x.Level,
                x.CreatedBy,
                x.Status,
                x.CoursePrice,
                x.DiscountCoursePrice,
                x.Sections
            })
            .FirstOrDefaultAsync(ct);
        if (c == null) return null;

        var itemIds = (c.Sections ?? new List<CourseSection>())
            .SelectMany(s => s.Items ?? new List<CurriculumItem>())
            .Select(i => i.Id)
            .ToList();

        return new CatalogCourseSummary(
            c.CourseId,
            c.Title,
            c.Level.ToString(),
            c.CreatedBy,
            c.Status == CourseStatus.Published,
            c.CoursePrice,
            c.DiscountCoursePrice,
            itemIds.Count,
            itemIds);
    }

    public async Task<List<CatalogCourseSummary>> GetStudentEnrolledCourseSummariesAsync(
        string userId,
        IEnumerable<string>? additionalCourseIds = null,
        CancellationToken ct = default)
    {
        var enrolledCourseIds = await _enrollmentDb.Enrollments
            .Find(e => e.UserId == userId && e.Status == EnrollmentStatus.Active)
            .Project(e => e.CourseId)
            .ToListAsync(ct);

        var targetIds = enrolledCourseIds
            .Concat(additionalCourseIds ?? Array.Empty<string>())
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (targetIds.Count == 0)
            return new List<CatalogCourseSummary>();

        var rows = await _courseDb.Courses
            .Find(c => targetIds.Contains(c.CourseId) || targetIds.Contains(c.Id))
            .Project(c => new
            {
                c.CourseId,
                c.Title,
                c.Level,
                c.CreatedBy,
                c.Status,
                c.CoursePrice,
                c.DiscountCoursePrice,
                c.Sections
            })
            .ToListAsync(ct);

        return rows.Select(c =>
        {
            var itemIds = (c.Sections ?? new List<CourseSection>())
                .SelectMany(s => s.Items ?? new List<CurriculumItem>())
                .Select(i => i.Id)
                .ToList();
            return new CatalogCourseSummary(
                c.CourseId,
                c.Title,
                c.Level.ToString(),
                c.CreatedBy,
                c.Status == CourseStatus.Published,
                c.CoursePrice,
                c.DiscountCoursePrice,
                itemIds.Count,
                itemIds);
        }).ToList();
    }

    public async Task<MongoHealthSummary> GetMongoHealthSummaryAsync(CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var pingCmd = new BsonDocument("ping", 1);
            await _authDb.Users.Database.RunCommandAsync<BsonDocument>(pingCmd, cancellationToken: ct);
            sw.Stop();

            var usersTask = _authDb.Users.CountDocumentsAsync(u => !u.IsDeleted, cancellationToken: ct);
            var coursesTask = _courseDb.Courses.CountDocumentsAsync(_ => true, cancellationToken: ct);
            var seriesTask = _examDb.ExamSeries.CountDocumentsAsync(_ => true, cancellationToken: ct);
            var examsTask = _examDb.Exams.CountDocumentsAsync(_ => true, cancellationToken: ct);
            var qTask = _questionDb.Questions.CountDocumentsAsync(_ => true, cancellationToken: ct);
            var aTask = _attemptDb.ExamAttempts.CountDocumentsAsync(_ => true, cancellationToken: ct);
            var rTask = _resultDb.Results.CountDocumentsAsync(_ => true, cancellationToken: ct);

            await Task.WhenAll(usersTask, coursesTask, seriesTask, examsTask, qTask, aTask, rTask);

            return new MongoHealthSummary(
                true,
                await usersTask,
                await coursesTask,
                await seriesTask,
                await examsTask,
                await qTask,
                await aTask,
                await rTask,
                Math.Round(sw.Elapsed.TotalMilliseconds, 2));
        }
        catch
        {
            sw.Stop();
            return new MongoHealthSummary(false, 0, 0, 0, 0, 0, 0, 0, Math.Round(sw.Elapsed.TotalMilliseconds, 2));
        }
    }
}

public sealed class RealtimeNotificationDispatcherAdapter : IRealtimeNotificationDispatcher
{
    private readonly NotificationManagementService _notificationService;
    private readonly IHubContext<PresenceHub>? _presenceHub;

    public RealtimeNotificationDispatcherAdapter(
        NotificationManagementService notificationService,
        IHubContext<PresenceHub>? presenceHub = null)
    {
        _notificationService = notificationService;
        _presenceHub = presenceHub;
    }

    public async Task SendNotificationAsync(
        string userId,
        string title,
        string message,
        string type = "System",
        string? actionUrl = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId)) return;

        var category = type.Trim().ToLowerInvariant() switch
        {
            "achievement" => NotificationCategory.Achievement,
            "result" => NotificationCategory.ResultPublished,
            "exam" => NotificationCategory.ExamScheduled,
            _ => NotificationCategory.System
        };

        var nType = type.Trim().ToLowerInvariant() switch
        {
            "achievement" => NotificationType.Success,
            "warning" => NotificationType.Warning,
            "error" => NotificationType.Error,
            _ => NotificationType.Info
        };

        try
        {
            await _notificationService.SendNotificationAsync(new SendNotificationRequest
            {
                UserId = userId,
                Title = title,
                Message = message,
                Type = nType,
                Category = category,
                Priority = NotificationPriority.Normal,
                Channels = new List<NotificationChannel> { NotificationChannel.InApp },
                ActionUrl = actionUrl
            });
        }
        catch
        {
            // Keep caller workflow resilient even if notification dispatch fails transiently
        }
    }

    public async Task BroadcastPresenceEventAsync(
        string eventName,
        object payload,
        CancellationToken cancellationToken = default)
    {
        if (_presenceHub == null || string.IsNullOrWhiteSpace(eventName)) return;
        try
        {
            await _presenceHub.Clients.Group("staff_monitors").SendAsync(eventName, payload, cancellationToken);
        }
        catch
        {
            // Ignore disconnected SignalR client faults
        }
    }
}
