using System.Security.Claims;
using AuthService.Services;
using CourseService.Services;
using EnrollmentService.Services;
using ExamAttemptService.Models;
using ExamAttemptService.Services;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using ExamService.Models;
using ExamService.Services;
using Microsoft.EntityFrameworkCore;
using MongoDB.Driver;
using QuestionBankService.Services;
using ResultService.Models;
using ResultService.Services;
using StorageService.Services;

namespace ExamPlatform.HostComposition.Adapters;

public sealed class StaffScopeAuthorizationAdapter : IStaffScopeAuthorizationPort
{
    private readonly ExamService.Services.MongoDbService _examDb;
    private readonly CourseService.Services.MongoDbService _courseDb;
    private readonly IDbContextFactory<PlatformRelationalDbContext> _relationalDbFactory;
    private readonly EnrollmentService.Services.MongoDbService? _enrollmentDb;
    private readonly ExamAttemptService.Services.MongoDbService? _attemptDb;

    public StaffScopeAuthorizationAdapter(
        ExamService.Services.MongoDbService examDb,
        CourseService.Services.MongoDbService courseDb,
        IDbContextFactory<PlatformRelationalDbContext> relationalDbFactory,
        EnrollmentService.Services.MongoDbService? enrollmentDb = null,
        ExamAttemptService.Services.MongoDbService? attemptDb = null)
    {
        _examDb = examDb;
        _courseDb = courseDb;
        _relationalDbFactory = relationalDbFactory;
        _enrollmentDb = enrollmentDb;
        _attemptDb = attemptDb;
    }

    public async Task<bool> CanAccessExamAsync(
        string examId,
        string? callerUserId,
        string? callerRole,
        CancellationToken cancellationToken = default)
    {
        if (string.Equals(callerRole, "SuperAdmin", StringComparison.OrdinalIgnoreCase))
            return true;

        var exam = await _examDb.Exams
            .Find(e => e.ExamId == examId || e.Id == examId)
            .Project(e => new { e.CreatedBy, e.CourseId, e.ExamSeriesId })
            .FirstOrDefaultAsync(cancellationToken);

        // Preserve 404 behavior when exam does not exist
        if (exam == null) return true;

        if (await CanAccessCreatorAsync(exam.CreatedBy, callerUserId, callerRole, cancellationToken))
            return true;

        if (string.Equals(callerRole, "Teacher", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(exam.ExamSeriesId) &&
                await CanManageSeriesAsync(exam.ExamSeriesId, callerUserId, callerRole, null, cancellationToken))
                return true;

            if (!string.IsNullOrWhiteSpace(exam.CourseId) &&
                await CanManageCourseAsync(exam.CourseId, callerUserId, callerRole, null, cancellationToken))
                return true;
        }
        else if (string.Equals(callerRole, "Admin", StringComparison.OrdinalIgnoreCase) &&
                 !string.IsNullOrWhiteSpace(callerUserId))
        {
            if (!string.IsNullOrWhiteSpace(exam.ExamSeriesId) &&
                await CanManageSeriesAsync(exam.ExamSeriesId, callerUserId, callerRole, null, cancellationToken))
                return true;

            if (!string.IsNullOrWhiteSpace(exam.CourseId) &&
                await CanManageCourseAsync(exam.CourseId, callerUserId, callerRole, null, cancellationToken))
                return true;
        }

        return false;
    }

    public async Task<bool> CanAccessCreatorAsync(
        string? creatorUserId,
        string? callerUserId,
        string? callerRole,
        CancellationToken cancellationToken = default)
    {
        if (string.Equals(callerRole, "SuperAdmin", StringComparison.OrdinalIgnoreCase))
            return true;

        if (string.IsNullOrWhiteSpace(callerUserId))
            return false;

        if (!string.IsNullOrWhiteSpace(creatorUserId) &&
            string.Equals(creatorUserId, callerUserId, StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(callerRole, "Teacher", StringComparison.OrdinalIgnoreCase))
            return false;

        if (string.Equals(callerRole, "Admin", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(creatorUserId)) return false;

            await using var db = await _relationalDbFactory.CreateDbContextAsync(cancellationToken);
            return await db.TeacherAdminConnections
                .AsNoTracking()
                .AnyAsync(c =>
                    c.AdminUserId == callerUserId &&
                    c.TeacherUserId == creatorUserId &&
                    c.Status == "Accepted",
                    cancellationToken);
        }

        return false;
    }

    public async Task<HashSet<string>?> GetVisibleTeacherIdsForStaffAsync(
        string? callerUserId,
        string? callerRole,
        CancellationToken cancellationToken = default)
    {
        if (string.Equals(callerRole, "SuperAdmin", StringComparison.OrdinalIgnoreCase))
            return null; // Unrestricted

        var allowed = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(callerUserId))
            return allowed;

        allowed.Add(callerUserId);

        if (string.Equals(callerRole, "Admin", StringComparison.OrdinalIgnoreCase))
        {
            await using var db = await _relationalDbFactory.CreateDbContextAsync(cancellationToken);
            var connectedTeachers = await db.TeacherAdminConnections
                .AsNoTracking()
                .Where(c => c.AdminUserId == callerUserId && c.Status == "Accepted")
                .Select(c => c.TeacherUserId)
                .ToListAsync(cancellationToken);
            foreach (var tid in connectedTeachers)
                allowed.Add(tid);
        }

        return allowed;
    }

    public async Task<bool> CanManageCourseAsync(
        string courseId,
        string? callerUserId,
        string? callerRole,
        string? requiredPermission = null,
        CancellationToken cancellationToken = default)
    {
        if (string.Equals(callerRole, "SuperAdmin", StringComparison.OrdinalIgnoreCase))
            return true;

        if (string.IsNullOrWhiteSpace(callerUserId) || string.IsNullOrWhiteSpace(courseId))
            return false;

        var course = await _courseDb.Courses
            .Find(c => c.CourseId == courseId || c.Id == courseId)
            .Project(c => new { c.CourseId, c.CreatedBy, c.InstructorIds })
            .FirstOrDefaultAsync(cancellationToken);
        if (course == null)
            return false;

        if (string.Equals(course.CreatedBy, callerUserId, StringComparison.Ordinal))
            return true;

        if (string.Equals(callerRole, "Admin", StringComparison.OrdinalIgnoreCase))
        {
            if (await CanAccessCreatorAsync(course.CreatedBy, callerUserId, callerRole, cancellationToken))
                return true;

            var eligibleTeachers = await GetEligibleTeacherIdsForAdminAsync(callerUserId, callerRole, cancellationToken);
            if (eligibleTeachers.Contains(course.CreatedBy))
                return true;

            if (course.InstructorIds != null && course.InstructorIds.Any(id => eligibleTeachers.Contains(id)))
                return true;

            await using var adminDb = await _relationalDbFactory.CreateDbContextAsync(cancellationToken);
            var assigned = await adminDb.CourseTeacherAssignments
                .AsNoTracking()
                .Where(a => a.CourseId == course.CourseId && a.IsActive)
                .Select(a => a.TeacherUserId)
                .ToListAsync(cancellationToken);
            return assigned.Any(id => eligibleTeachers.Contains(id));
        }

        if (!string.Equals(callerRole, "Teacher", StringComparison.OrdinalIgnoreCase))
            return false;

        await using var db = await _relationalDbFactory.CreateDbContextAsync(cancellationToken);
        var assignment = await db.CourseTeacherAssignments
            .AsNoTracking()
            .FirstOrDefaultAsync(a => a.CourseId == course.CourseId && a.TeacherUserId == callerUserId && a.IsActive, cancellationToken);

        if (assignment != null)
        {
            return (requiredPermission?.ToLowerInvariant()) switch
            {
                "sections" => assignment.CanManageSections,
                "chapters" => assignment.CanManageChapters,
                "content" => assignment.CanManageContent,
                "assessments" => assignment.CanManageAssessments,
                "settings" => assignment.CanEditSettings,
                _ => assignment.CanManageSections || assignment.CanManageChapters || assignment.CanManageContent || assignment.CanManageAssessments || assignment.CanEditSettings
            };
        }

        // Preserve backward compatibility for legacy instructors directly stored on Course.InstructorIds
        return course.InstructorIds != null && course.InstructorIds.Contains(callerUserId);
    }

    public async Task<bool> CanManageSeriesAsync(
        string seriesId,
        string? callerUserId,
        string? callerRole,
        string? requiredPermission = null,
        CancellationToken cancellationToken = default)
    {
        if (string.Equals(callerRole, "SuperAdmin", StringComparison.OrdinalIgnoreCase))
            return true;

        if (string.IsNullOrWhiteSpace(callerUserId) || string.IsNullOrWhiteSpace(seriesId))
            return false;

        var series = await _examDb.ExamSeries
            .Find(s => s.SeriesId == seriesId || s.Id == seriesId)
            .Project(s => new { s.SeriesId, s.CreatedBy, s.AssignedTeacherIds })
            .FirstOrDefaultAsync(cancellationToken);
        if (series == null)
            return false;

        if (string.Equals(series.CreatedBy, callerUserId, StringComparison.Ordinal))
            return true;

        if (string.Equals(callerRole, "Admin", StringComparison.OrdinalIgnoreCase))
        {
            if (await CanAccessCreatorAsync(series.CreatedBy, callerUserId, callerRole, cancellationToken))
                return true;

            var eligibleTeachers = await GetEligibleTeacherIdsForAdminAsync(callerUserId, callerRole, cancellationToken);
            if (eligibleTeachers.Contains(series.CreatedBy))
                return true;

            if (series.AssignedTeacherIds != null && series.AssignedTeacherIds.Any(id => eligibleTeachers.Contains(id)))
                return true;

            await using var adminDb = await _relationalDbFactory.CreateDbContextAsync(cancellationToken);
            var assigned = await adminDb.SeriesTeacherAssignments
                .AsNoTracking()
                .Where(a => a.SeriesId == series.SeriesId && a.IsActive)
                .Select(a => a.TeacherUserId)
                .ToListAsync(cancellationToken);
            return assigned.Any(id => eligibleTeachers.Contains(id));
        }

        if (!string.Equals(callerRole, "Teacher", StringComparison.OrdinalIgnoreCase))
            return false;

        await using var db = await _relationalDbFactory.CreateDbContextAsync(cancellationToken);
        var assignment = await db.SeriesTeacherAssignments
            .AsNoTracking()
            .FirstOrDefaultAsync(a => a.SeriesId == series.SeriesId && a.TeacherUserId == callerUserId && a.IsActive, cancellationToken);

        if (assignment != null)
        {
            return (requiredPermission?.ToLowerInvariant()) switch
            {
                "exams" => assignment.CanManageExams,
                "materials" => assignment.CanManageMaterials,
                "settings" => assignment.CanEditSettings,
                _ => assignment.CanManageExams || assignment.CanManageMaterials || assignment.CanEditSettings
            };
        }

        return series.AssignedTeacherIds != null && series.AssignedTeacherIds.Contains(callerUserId);
    }

    public async Task<bool> IsTeacherEligibleForAdminAsync(
        string adminUserId,
        string? adminRole,
        string teacherUserId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(teacherUserId))
            return false;

        await using var db = await _relationalDbFactory.CreateDbContextAsync(cancellationToken);
        var teacher = await db.UserDirectory
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.UserId == teacherUserId && u.Role == "Teacher" && !u.IsDeleted && u.IsActive, cancellationToken);
        if (teacher == null)
            return false;

        if (string.Equals(adminRole, "SuperAdmin", StringComparison.OrdinalIgnoreCase))
            return true;

        if (!string.Equals(adminRole, "Admin", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(adminUserId))
            return false;

        if (string.Equals(teacher.CreatedByUserId, adminUserId, StringComparison.Ordinal))
            return true;

        return await db.TeacherAdminConnections
            .AsNoTracking()
            .AnyAsync(c => c.AdminUserId == adminUserId && c.TeacherUserId == teacherUserId && c.Status == "Accepted", cancellationToken);
    }

    public async Task<HashSet<string>> GetEligibleTeacherIdsForAdminAsync(
        string? callerUserId,
        string? callerRole,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _relationalDbFactory.CreateDbContextAsync(cancellationToken);
        if (string.Equals(callerRole, "SuperAdmin", StringComparison.OrdinalIgnoreCase))
        {
            var all = await db.UserDirectory
                .AsNoTracking()
                .Where(u => u.Role == "Teacher" && !u.IsDeleted && u.IsActive)
                .Select(u => u.UserId)
                .ToListAsync(cancellationToken);
            return all.ToHashSet(StringComparer.Ordinal);
        }

        var set = new HashSet<string>(StringComparer.Ordinal);
        if (!string.Equals(callerRole, "Admin", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(callerUserId))
            return set;

        var created = await db.UserDirectory
            .AsNoTracking()
            .Where(u => u.Role == "Teacher" && !u.IsDeleted && u.IsActive && u.CreatedByUserId == callerUserId)
            .Select(u => u.UserId)
            .ToListAsync(cancellationToken);
        foreach (var id in created) set.Add(id);

        var connected = await db.TeacherAdminConnections
            .AsNoTracking()
            .Where(c => c.AdminUserId == callerUserId && c.Status == "Accepted")
            .Select(c => c.TeacherUserId)
            .ToListAsync(cancellationToken);

        if (connected.Count > 0)
        {
            var activeConnected = await db.UserDirectory
                .AsNoTracking()
                .Where(u => u.Role == "Teacher" && !u.IsDeleted && u.IsActive && connected.Contains(u.UserId))
                .Select(u => u.UserId)
                .ToListAsync(cancellationToken);
            foreach (var id in activeConnected) set.Add(id);
        }

        return set;
    }

    public async Task<bool> CanAccessTargetUserAsync(
        string targetUserId,
        string? callerUserId,
        string? callerRole,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(targetUserId) || string.IsNullOrWhiteSpace(callerUserId))
            return false;

        if (string.Equals(callerUserId, targetUserId, StringComparison.Ordinal))
            return true;

        if (string.Equals(callerRole, "SuperAdmin", StringComparison.OrdinalIgnoreCase))
            return true;

        await using var db = await _relationalDbFactory.CreateDbContextAsync(cancellationToken);
        var target = await db.UserDirectory.AsNoTracking()
            .Where(u => u.UserId == targetUserId)
            .Select(u => new { u.Role, u.CreatedByUserId, u.IsDeleted })
            .FirstOrDefaultAsync(cancellationToken);

        // Let callers handle 404 when user is completely absent, except if Admin queries non-Students/Teachers
        if (target == null) return true;

        if (string.Equals(callerRole, "Admin", StringComparison.OrdinalIgnoreCase))
        {
            if (target.Role is not ("Student" or "Teacher"))
                return false;

            if (string.Equals(target.CreatedByUserId, callerUserId, StringComparison.Ordinal))
                return true;

            if (target.Role == "Teacher")
                return await CanAccessCreatorAsync(targetUserId, callerUserId, "Admin", cancellationToken);

            var visibleTeachers = await GetEligibleTeacherIdsForAdminAsync(callerUserId, "Admin", cancellationToken);
            if (!string.IsNullOrWhiteSpace(target.CreatedByUserId) && visibleTeachers.Contains(target.CreatedByUserId))
                return true;

            visibleTeachers.Add(callerUserId);
            return await IsStudentAssociatedWithTeachersAsync(targetUserId, visibleTeachers, db, cancellationToken);
        }

        if (string.Equals(callerRole, "Teacher", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.Equals(target.Role, "Student", StringComparison.OrdinalIgnoreCase))
                return false;

            if (string.Equals(target.CreatedByUserId, callerUserId, StringComparison.Ordinal))
                return true;

            return await IsStudentAssociatedWithTeachersAsync(
                targetUserId,
                new HashSet<string>(StringComparer.Ordinal) { callerUserId },
                db,
                cancellationToken);
        }

        return false;
    }

    private async Task<bool> IsStudentAssociatedWithTeachersAsync(
        string studentUserId,
        HashSet<string> teacherIds,
        PlatformRelationalDbContext db,
        CancellationToken ct)
    {
        if (teacherIds.Count == 0) return false;
        var tList = teacherIds.ToList();

        var assignedCourses = await db.CourseTeacherAssignments.AsNoTracking()
            .Where(a => a.IsActive && tList.Contains(a.TeacherUserId))
            .Select(a => a.CourseId)
            .ToListAsync(ct);

        var assignedSeries = await db.SeriesTeacherAssignments.AsNoTracking()
            .Where(a => a.IsActive && tList.Contains(a.TeacherUserId))
            .Select(a => a.SeriesId)
            .ToListAsync(ct);

        var courseIds = await _courseDb.Courses
            .Find(Builders<CourseService.Models.V1.Course>.Filter.Or(
                Builders<CourseService.Models.V1.Course>.Filter.In(c => c.CreatedBy, tList),
                Builders<CourseService.Models.V1.Course>.Filter.AnyIn(c => c.InstructorIds, tList),
                assignedCourses.Count > 0
                    ? Builders<CourseService.Models.V1.Course>.Filter.In(c => c.CourseId, assignedCourses)
                    : Builders<CourseService.Models.V1.Course>.Filter.Where(_ => false)))
            .Project(c => c.CourseId)
            .ToListAsync(ct);

        if (_enrollmentDb != null && courseIds.Count > 0)
        {
            bool enrolledCourse = await _enrollmentDb.Enrollments
                .Find(Builders<EnrollmentService.Models.Enrollment>.Filter.And(
                    Builders<EnrollmentService.Models.Enrollment>.Filter.Eq(e => e.UserId, studentUserId),
                    Builders<EnrollmentService.Models.Enrollment>.Filter.In(e => e.CourseId, courseIds)))
                .AnyAsync(ct);
            if (enrolledCourse) return true;
        }

        var seriesIds = await _examDb.ExamSeries
            .Find(Builders<ExamSeries>.Filter.Or(
                Builders<ExamSeries>.Filter.In(s => s.CreatedBy, tList),
                Builders<ExamSeries>.Filter.AnyIn(s => s.AssignedTeacherIds, tList),
                assignedSeries.Count > 0
                    ? Builders<ExamSeries>.Filter.In(s => s.SeriesId, assignedSeries)
                    : Builders<ExamSeries>.Filter.Where(_ => false)))
            .Project(s => s.SeriesId)
            .ToListAsync(ct);

        if (_enrollmentDb != null && seriesIds.Count > 0)
        {
            bool enrolledSeries = await _enrollmentDb.ExamSeriesEnrollments
                .Find(Builders<EnrollmentService.Models.ExamSeriesEnrollment>.Filter.And(
                    Builders<EnrollmentService.Models.ExamSeriesEnrollment>.Filter.Eq(e => e.UserId, studentUserId),
                    Builders<EnrollmentService.Models.ExamSeriesEnrollment>.Filter.In(e => e.SeriesId, seriesIds)))
                .AnyAsync(ct);
            if (enrolledSeries) return true;
        }

        if (_attemptDb != null)
        {
            var examIds = await _examDb.Exams
                .Find(Builders<Exam>.Filter.Or(
                    Builders<Exam>.Filter.In(e => e.CreatedBy, tList),
                    courseIds.Count > 0 ? Builders<Exam>.Filter.In(e => e.CourseId, courseIds) : Builders<Exam>.Filter.Where(_ => false),
                    seriesIds.Count > 0 ? Builders<Exam>.Filter.In(e => e.ExamSeriesId, seriesIds) : Builders<Exam>.Filter.Where(_ => false)))
                .Project(e => e.ExamId)
                .ToListAsync(ct);

            if (examIds.Count > 0)
            {
                bool hasAttempt = await _attemptDb.ExamAttempts
                    .Find(Builders<ExamAttempt>.Filter.And(
                        Builders<ExamAttempt>.Filter.Eq(a => a.StudentId, studentUserId),
                        Builders<ExamAttempt>.Filter.In(a => a.ExamId, examIds)))
                    .AnyAsync(ct);
                if (hasAttempt) return true;
            }
        }

        return false;
    }
}

public sealed class ExamSeriesAccessAndContentAdapter : IExamSeriesAccessAndContentPort
{
    private readonly ExamService.Services.MongoDbService _examDb;
    private readonly EnrollmentService.Services.MongoDbService _enrollmentDb;
    private readonly MediaTicketService _ticketService;
    private readonly QuestionService _questionService;
    private readonly ExamAttemptService.Services.MongoDbService _attemptDb;
    private readonly ResultService.Services.MongoDbService _resultDb;
    private readonly IDbContextFactory<PlatformRelationalDbContext> _relationalDbFactory;

    public ExamSeriesAccessAndContentAdapter(
        ExamService.Services.MongoDbService examDb,
        EnrollmentService.Services.MongoDbService enrollmentDb,
        MediaTicketService ticketService,
        QuestionService questionService,
        ExamAttemptService.Services.MongoDbService attemptDb,
        ResultService.Services.MongoDbService resultDb,
        IDbContextFactory<PlatformRelationalDbContext> relationalDbFactory)
    {
        _examDb = examDb;
        _enrollmentDb = enrollmentDb;
        _ticketService = ticketService;
        _questionService = questionService;
        _attemptDb = attemptDb;
        _resultDb = resultDb;
        _relationalDbFactory = relationalDbFactory;
    }

    public Task<bool> HasSeriesAccessAsync(string userId, string seriesId, CancellationToken cancellationToken = default) =>
        _enrollmentDb.ExamSeriesEnrollments
            .Find(e => e.UserId == userId && e.SeriesId == seriesId && e.Status == EnrollmentService.Models.EnrollmentStatus.Active)
            .AnyAsync(cancellationToken);

    public async Task<int> GetSeriesEnrollmentCountAsync(string seriesId, CancellationToken cancellationToken = default) =>
        (int)await _enrollmentDb.ExamSeriesEnrollments
            .CountDocumentsAsync(e => e.SeriesId == seriesId && e.Status == EnrollmentService.Models.EnrollmentStatus.Active, cancellationToken: cancellationToken);

    public string SignMediaUrl(string rawUrl, string userId) =>
        _ticketService.CreateSignedStreamUrl(rawUrl, userId);

    public bool IsLocalPlatformMedia(string rawUrl) =>
        MediaTicketService.TryParseLocalDownloadPath(rawUrl, out _, out _);

    public async Task SyncSeriesCatalogSqlAsync(ExamSeries series, CancellationToken cancellationToken = default)
    {
        await using var db = await _relationalDbFactory.CreateDbContextAsync(cancellationToken);
        var existing = await db.ExamSeriesCatalog.FirstOrDefaultAsync(s => s.SeriesId == series.SeriesId, cancellationToken);
        if (existing == null)
        {
            db.ExamSeriesCatalog.Add(new SqlExamSeriesCatalog
            {
                SeriesId = series.SeriesId,
                Title = series.Title,
                CreatedBy = series.CreatedBy,
                IsPublished = series.IsPublished && !series.IsArchived,
                Price = series.Price,
                DiscountPrice = series.DiscountPrice,
                CreatedAtUtc = series.CreatedAt,
                UpdatedAtUtc = DateTime.UtcNow
            });
        }
        else
        {
            existing.Title = series.Title;
            existing.CreatedBy = series.CreatedBy;
            existing.IsPublished = series.IsPublished && !series.IsArchived;
            existing.Price = series.Price;
            existing.DiscountPrice = series.DiscountPrice;
            existing.UpdatedAtUtc = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task SyncExamSeriesMappingSqlAsync(Exam exam, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(exam.ExamSeriesId) || string.IsNullOrWhiteSpace(exam.ExamId))
            return;

        await using var db = await _relationalDbFactory.CreateDbContextAsync(cancellationToken);

        // Ensure parent SqlExamSeriesCatalog row exists before inserting/updating child FK mapping
        var catalogExists = await db.ExamSeriesCatalog.AnyAsync(s => s.SeriesId == exam.ExamSeriesId, cancellationToken);
        if (!catalogExists)
        {
            var series = await _examDb.ExamSeries
                .Find(s => s.SeriesId == exam.ExamSeriesId)
                .FirstOrDefaultAsync(cancellationToken);

            db.ExamSeriesCatalog.Add(new SqlExamSeriesCatalog
            {
                SeriesId = exam.ExamSeriesId,
                Title = series?.Title ?? exam.Title,
                CreatedBy = series?.CreatedBy ?? exam.CreatedBy,
                IsPublished = series != null ? (series.IsPublished && !series.IsArchived) : exam.Status == ExamStatus.Published,
                Price = series?.Price ?? 0m,
                DiscountPrice = series?.DiscountPrice ?? 0m,
                CreatedAtUtc = series?.CreatedAt ?? exam.CreatedAt,
                UpdatedAtUtc = DateTime.UtcNow
            });
        }

        var existing = await db.ExamSeriesExamMap.FirstOrDefaultAsync(m => m.ExamId == exam.ExamId, cancellationToken);
        if (existing == null)
        {
            db.ExamSeriesExamMap.Add(new SqlExamSeriesExamMap
            {
                ExamId = exam.ExamId,
                SeriesId = exam.ExamSeriesId,
                Title = exam.Title,
                CreatedBy = exam.CreatedBy,
                Status = exam.Status.ToString(),
                CreatedAtUtc = exam.CreatedAt
            });
        }
        else
        {
            existing.SeriesId = exam.ExamSeriesId;
            existing.Title = exam.Title;
            existing.Status = exam.Status.ToString();
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task RemoveExamSeriesMappingSqlAsync(string examId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(examId)) return;
        await using var db = await _relationalDbFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.ExamSeriesExamMap.FirstOrDefaultAsync(m => m.ExamId == examId, cancellationToken);
        if (row != null)
        {
            db.ExamSeriesExamMap.Remove(row);
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public Task<SeriesPracticeCatalogDto> GetPracticeCatalogAsync(CancellationToken cancellationToken = default) =>
        GetPracticeCatalogAsync(null, null, cancellationToken);

    public async Task<SeriesPracticeCatalogDto> GetPracticeCatalogAsync(
        IEnumerable<string>? allowedCategoryIds,
        IEnumerable<string>? allowedSubjectIds,
        CancellationToken cancellationToken = default)
    {
        var (subjects, topics, subCounts, topCounts, total) =
            await _questionService.GetPracticeBankMetadataAsync(allowedCategoryIds, allowedSubjectIds, cancellationToken);

        var subjectList = subjects
            .Select(s => new SeriesPracticeSubjectInfo(s.Id, s.Name, s.CategoryId, subCounts.GetValueOrDefault(s.Id)))
            .Where(s => s.QuestionCount > 0)
            .OrderBy(s => s.Name)
            .ToList();

        var topicList = topics
            .Select(t => new SeriesPracticeTopicInfo(t.Id, t.Name, t.SubjectId, topCounts.GetValueOrDefault(t.Id)))
            .Where(t => t.QuestionCount > 0)
            .OrderBy(t => t.Name)
            .ToList();

        return new SeriesPracticeCatalogDto(total, subjectList, topicList);
    }

    public Task<List<SeriesPracticeSourceQuestion>> SelectPracticeQuestionsAsync(
        string? subjectId,
        string? topicId,
        string? difficultyId,
        int count,
        CancellationToken cancellationToken = default) =>
        SelectPracticeQuestionsAsync(
            null,
            null,
            string.IsNullOrWhiteSpace(subjectId) ? null : new[] { subjectId },
            string.IsNullOrWhiteSpace(topicId) ? null : new[] { topicId },
            difficultyId,
            count,
            cancellationToken);

    public async Task<List<SeriesPracticeSourceQuestion>> SelectPracticeQuestionsAsync(
        IEnumerable<string>? allowedCategoryIds,
        IEnumerable<string>? allowedSubjectIds,
        IEnumerable<string>? subjectIds,
        IEnumerable<string>? topicIds,
        string? difficultyId,
        int count,
        CancellationToken cancellationToken = default)
    {
        var selected = await _questionService.SelectPracticeQuestionsWithAnswersAsync(
            allowedCategoryIds,
            allowedSubjectIds,
            subjectIds,
            topicIds,
            difficultyId,
            count,
            cancellationToken);

        return selected.Select(q => new SeriesPracticeSourceQuestion(
            q.Id,
            q.QuestionText,
            q.Type.ToString(),
            q.Options.Select(o => new SeriesPracticeOptionSource(o.Id, o.Text)).ToList(),
            q.CodeSnippet,
            q.ImageUrl,
            q.CorrectAnswer,
            q.CorrectOptions ?? new List<string>(),
            q.Explanation)).ToList();
    }

    public async Task<SeriesAnalyticsSummaryDto> GetSeriesAnalyticsAsync(
        ExamSeries series,
        List<Exam> exams,
        CancellationToken cancellationToken = default)
    {
        var examIds = exams
            .SelectMany(e => new[] { e.ExamId, e.Id })
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        int enrolled = await GetSeriesEnrollmentCountAsync(series.SeriesId, cancellationToken);
        if (examIds.Count == 0)
        {
            return new SeriesAnalyticsSummaryDto(
                series.SeriesId,
                series.Title,
                0,
                0,
                series.Materials?.Count ?? 0,
                enrolled,
                0,
                0,
                0,
                0);
        }

        var attempts = await _attemptDb.ExamAttempts
            .Find(Builders<ExamAttempt>.Filter.In(a => a.ExamId, examIds))
            .Project(a => new { a.StudentId })
            .ToListAsync(cancellationToken);

        var results = await _resultDb.Results
            .Find(Builders<ExamResult>.Filter.And(
                Builders<ExamResult>.Filter.In(r => r.ExamId, examIds),
                Builders<ExamResult>.Filter.Eq(r => r.IsAwaitingAnswerKey, false)))
            .Project(r => new { r.Percentage })
            .ToListAsync(cancellationToken);

        int uniqueStudents = attempts.Select(a => a.StudentId).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().Count();
        double avgPct = results.Count > 0 ? Math.Round(results.Average(r => r.Percentage), 2) : 0;
        double participation = enrolled > 0 ? Math.Round(Math.Min(100.0, uniqueStudents * 100.0 / enrolled), 2) : 0;

        return new SeriesAnalyticsSummaryDto(
            series.SeriesId,
            series.Title,
            exams.Count,
            exams.Count(e => e.Status is ExamStatus.Published or ExamStatus.Scheduled or ExamStatus.Active or ExamStatus.Completed),
            series.Materials?.Count ?? 0,
            enrolled,
            attempts.Count,
            uniqueStudents,
            avgPct,
            participation);
    }
}
