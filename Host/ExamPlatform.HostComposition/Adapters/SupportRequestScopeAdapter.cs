using AuthService.Models;
using CourseService.Models.V1;
using EnrollmentService.Models;
using ExamAttemptService.Models;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using ExamService.Models;
using Microsoft.EntityFrameworkCore;
using MongoDB.Driver;
using NotificationService.Services;

namespace ExamPlatform.HostComposition.Adapters;

public sealed class SupportRequestScopeAdapter : ISupportRequestScopePort
{
    private readonly AuthService.Services.MongoDbService _authDb;
    private readonly CourseService.Services.MongoDbService _courseDb;
    private readonly ExamService.Services.MongoDbService _examDb;
    private readonly EnrollmentService.Services.MongoDbService _enrollmentDb;
    private readonly ExamAttemptService.Services.MongoDbService _attemptDb;
    private readonly IDbContextFactory<PlatformRelationalDbContext> _relationalDbFactory;

    public SupportRequestScopeAdapter(
        AuthService.Services.MongoDbService authDb,
        CourseService.Services.MongoDbService courseDb,
        ExamService.Services.MongoDbService examDb,
        EnrollmentService.Services.MongoDbService enrollmentDb,
        ExamAttemptService.Services.MongoDbService attemptDb,
        IDbContextFactory<PlatformRelationalDbContext> relationalDbFactory)
    {
        _authDb = authDb;
        _courseDb = courseDb;
        _examDb = examDb;
        _enrollmentDb = enrollmentDb;
        _attemptDb = attemptDb;
        _relationalDbFactory = relationalDbFactory;
    }

    public async Task<SupportUserProfileInfo?> ResolveUserProfileAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId)) return null;

        var u = await _authDb.Users
            .Find(x => x.UserId == userId || x.Id == userId)
            .Project(x => new { x.UserId, x.Id, x.FullName, x.Email, x.Role, x.IsActive, x.IsDeleted })
            .FirstOrDefaultAsync(cancellationToken);

        if (u == null) return null;

        var canonicalId = !string.IsNullOrWhiteSpace(u.UserId) ? u.UserId : u.Id;
        return new SupportUserProfileInfo(canonicalId, u.FullName, u.Email, u.Role.ToString(), u.IsActive, u.IsDeleted);
    }

    public async Task<SupportScopeResolution> GetStaffScopeAsync(
        string callerUserId,
        string callerRole,
        CancellationToken cancellationToken = default)
    {
        if (string.Equals(callerRole, "SuperAdmin", StringComparison.OrdinalIgnoreCase))
        {
            return new SupportScopeResolution(
                IsUnrestricted: true,
                CanReply: true,
                new HashSet<string>(StringComparer.Ordinal),
                new HashSet<string>(StringComparer.Ordinal),
                new HashSet<string>(StringComparer.Ordinal),
                new HashSet<string>(StringComparer.Ordinal),
                new HashSet<string>(StringComparer.Ordinal));
        }

        var visibleStudents = new HashSet<string>(StringComparer.Ordinal);
        var visibleTeachers = new HashSet<string>(StringComparer.Ordinal);
        var ownedCourses = new HashSet<string>(StringComparer.Ordinal);
        var ownedSeries = new HashSet<string>(StringComparer.Ordinal);
        var ownedExams = new HashSet<string>(StringComparer.Ordinal);

        if (string.IsNullOrWhiteSpace(callerUserId))
        {
            return new SupportScopeResolution(false, false, visibleStudents, visibleTeachers, ownedCourses, ownedSeries, ownedExams);
        }

        await using var db = await _relationalDbFactory.CreateDbContextAsync(cancellationToken);
        var callerDir = await db.UserDirectory
            .AsNoTracking()
            .Where(u => u.UserId == callerUserId)
            .Select(u => new { u.IsActive, u.IsDeleted })
            .FirstOrDefaultAsync(cancellationToken);

        bool canReply = callerDir == null || (callerDir.IsActive && !callerDir.IsDeleted);

        if (string.Equals(callerRole, "Teacher", StringComparison.OrdinalIgnoreCase))
        {
            visibleTeachers.Add(callerUserId);

            var sqlCourseIds = await db.CourseTeacherAssignments
                .AsNoTracking()
                .Where(a => a.TeacherUserId == callerUserId && a.IsActive)
                .Select(a => a.CourseId)
                .ToListAsync(cancellationToken);
            foreach (var cid in sqlCourseIds) ownedCourses.Add(cid);

            var sqlSeriesIds = await db.SeriesTeacherAssignments
                .AsNoTracking()
                .Where(a => a.TeacherUserId == callerUserId && a.IsActive)
                .Select(a => a.SeriesId)
                .ToListAsync(cancellationToken);
            foreach (var sid in sqlSeriesIds) ownedSeries.Add(sid);

            var mongoCourses = await _courseDb.Courses
                .Find(Builders<Course>.Filter.Or(
                    Builders<Course>.Filter.Eq(c => c.CreatedBy, callerUserId),
                    Builders<Course>.Filter.AnyEq(c => c.InstructorIds, callerUserId)))
                .Project(c => c.CourseId)
                .ToListAsync(cancellationToken);
            foreach (var cid in mongoCourses) ownedCourses.Add(cid);

            var mongoSeries = await _examDb.ExamSeries
                .Find(Builders<ExamSeries>.Filter.Or(
                    Builders<ExamSeries>.Filter.Eq(s => s.CreatedBy, callerUserId),
                    Builders<ExamSeries>.Filter.AnyEq(s => s.AssignedTeacherIds, callerUserId)))
                .Project(s => s.SeriesId)
                .ToListAsync(cancellationToken);
            foreach (var sid in mongoSeries) ownedSeries.Add(sid);

            var exams = await _examDb.Exams
                .Find(e => e.CreatedBy == callerUserId ||
                           (e.CourseId != "" && ownedCourses.Contains(e.CourseId)) ||
                           (e.ExamSeriesId != "" && ownedSeries.Contains(e.ExamSeriesId)))
                .Project(e => new { e.ExamId, e.Id })
                .ToListAsync(cancellationToken);
            foreach (var e in exams)
            {
                if (!string.IsNullOrWhiteSpace(e.ExamId)) ownedExams.Add(e.ExamId);
                if (!string.IsNullOrWhiteSpace(e.Id)) ownedExams.Add(e.Id);
            }

            if (ownedCourses.Count > 0)
            {
                var enrolledCourseUsers = await _enrollmentDb.Enrollments
                    .Find(en => en.Status == EnrollmentStatus.Active && ownedCourses.Contains(en.CourseId))
                    .Project(en => en.UserId)
                    .ToListAsync(cancellationToken);
                foreach (var u in enrolledCourseUsers) visibleStudents.Add(u);
            }

            if (ownedSeries.Count > 0)
            {
                var enrolledSeriesUsers = await _enrollmentDb.ExamSeriesEnrollments
                    .Find(en => en.Status == EnrollmentStatus.Active && ownedSeries.Contains(en.SeriesId))
                    .Project(en => en.UserId)
                    .ToListAsync(cancellationToken);
                foreach (var u in enrolledSeriesUsers) visibleStudents.Add(u);
            }

            if (ownedExams.Count > 0)
            {
                var attemptUsers = await _attemptDb.ExamAttempts
                    .Find(a => ownedExams.Contains(a.ExamId))
                    .Project(a => a.StudentId)
                    .ToListAsync(cancellationToken);
                foreach (var u in attemptUsers) visibleStudents.Add(u);
            }

            return new SupportScopeResolution(false, canReply, visibleStudents, visibleTeachers, ownedCourses, ownedSeries, ownedExams);
        }

        // Admin scope: self + connected/created teachers + students created by admin or enrolled in scoped offerings
        visibleTeachers.Add(callerUserId);

        var connectedTeacherIds = await db.TeacherAdminConnections
            .AsNoTracking()
            .Where(c => c.AdminUserId == callerUserId && c.Status == "Accepted")
            .Select(c => c.TeacherUserId)
            .ToListAsync(cancellationToken);
        foreach (var tid in connectedTeacherIds) visibleTeachers.Add(tid);

        var createdUsers = await db.UserDirectory
            .AsNoTracking()
            .Where(u => u.CreatedByUserId == callerUserId && !u.IsDeleted)
            .Select(u => new { u.UserId, u.Role })
            .ToListAsync(cancellationToken);
        foreach (var u in createdUsers)
        {
            if (string.Equals(u.Role, "Teacher", StringComparison.OrdinalIgnoreCase))
                visibleTeachers.Add(u.UserId);
            else if (string.Equals(u.Role, "Student", StringComparison.OrdinalIgnoreCase))
                visibleStudents.Add(u.UserId);
        }

        if (visibleTeachers.Count > 0)
        {
            var sqlCourseIds = await db.CourseTeacherAssignments
                .AsNoTracking()
                .Where(a => a.IsActive && visibleTeachers.Contains(a.TeacherUserId))
                .Select(a => a.CourseId)
                .ToListAsync(cancellationToken);
            foreach (var cid in sqlCourseIds) ownedCourses.Add(cid);

            var sqlSeriesIds = await db.SeriesTeacherAssignments
                .AsNoTracking()
                .Where(a => a.IsActive && visibleTeachers.Contains(a.TeacherUserId))
                .Select(a => a.SeriesId)
                .ToListAsync(cancellationToken);
            foreach (var sid in sqlSeriesIds) ownedSeries.Add(sid);

            var courses = await _courseDb.Courses
                .Find(Builders<Course>.Filter.Or(
                    Builders<Course>.Filter.In(c => c.CreatedBy, visibleTeachers),
                    Builders<Course>.Filter.AnyIn(c => c.InstructorIds, visibleTeachers)))
                .Project(c => c.CourseId)
                .ToListAsync(cancellationToken);
            foreach (var cid in courses) ownedCourses.Add(cid);

            var series = await _examDb.ExamSeries
                .Find(Builders<ExamSeries>.Filter.Or(
                    Builders<ExamSeries>.Filter.In(s => s.CreatedBy, visibleTeachers),
                    Builders<ExamSeries>.Filter.AnyIn(s => s.AssignedTeacherIds, visibleTeachers)))
                .Project(s => s.SeriesId)
                .ToListAsync(cancellationToken);
            foreach (var sid in series) ownedSeries.Add(sid);

            var exams = await _examDb.Exams
                .Find(e => visibleTeachers.Contains(e.CreatedBy) ||
                           (e.CourseId != "" && ownedCourses.Contains(e.CourseId)) ||
                           (e.ExamSeriesId != "" && ownedSeries.Contains(e.ExamSeriesId)))
                .Project(e => new { e.ExamId, e.Id })
                .ToListAsync(cancellationToken);
            foreach (var e in exams)
            {
                if (!string.IsNullOrWhiteSpace(e.ExamId)) ownedExams.Add(e.ExamId);
                if (!string.IsNullOrWhiteSpace(e.Id)) ownedExams.Add(e.Id);
            }
        }

        if (ownedCourses.Count > 0)
        {
            var enUsers = await _enrollmentDb.Enrollments
                .Find(en => en.Status == EnrollmentStatus.Active && ownedCourses.Contains(en.CourseId))
                .Project(en => en.UserId)
                .ToListAsync(cancellationToken);
            foreach (var u in enUsers) visibleStudents.Add(u);
        }

        if (ownedSeries.Count > 0)
        {
            var serUsers = await _enrollmentDb.ExamSeriesEnrollments
                .Find(en => en.Status == EnrollmentStatus.Active && ownedSeries.Contains(en.SeriesId))
                .Project(en => en.UserId)
                .ToListAsync(cancellationToken);
            foreach (var u in serUsers) visibleStudents.Add(u);
        }

        if (ownedExams.Count > 0)
        {
            var attUsers = await _attemptDb.ExamAttempts
                .Find(a => ownedExams.Contains(a.ExamId))
                .Project(a => a.StudentId)
                .ToListAsync(cancellationToken);
            foreach (var u in attUsers) visibleStudents.Add(u);
        }

        return new SupportScopeResolution(false, canReply, visibleStudents, visibleTeachers, ownedCourses, ownedSeries, ownedExams);
    }

    public async Task<bool> CanTeacherReplyAsync(
        string teacherUserId,
        string? courseId,
        string? examSeriesId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(teacherUserId)) return false;

        await using var db = await _relationalDbFactory.CreateDbContextAsync(cancellationToken);
        var dir = await db.UserDirectory
            .AsNoTracking()
            .Where(u => u.UserId == teacherUserId)
            .Select(u => new { u.IsActive, u.IsDeleted })
            .FirstOrDefaultAsync(cancellationToken);
        if (dir != null && (!dir.IsActive || dir.IsDeleted))
            return false;

        if (!string.IsNullOrWhiteSpace(courseId))
        {
            var c = await _courseDb.Courses
                .Find(x => x.CourseId == courseId || x.Id == courseId)
                .Project(x => new { x.CourseId, x.CreatedBy, x.InstructorIds })
                .FirstOrDefaultAsync(cancellationToken);
            if (c != null)
            {
                if (string.Equals(c.CreatedBy, teacherUserId, StringComparison.Ordinal)) return true;
                var sqlAssigned = await db.CourseTeacherAssignments
                    .AsNoTracking()
                    .AnyAsync(a => a.CourseId == c.CourseId && a.TeacherUserId == teacherUserId && a.IsActive, cancellationToken);
                if (sqlAssigned) return true;
                return c.InstructorIds != null && c.InstructorIds.Contains(teacherUserId, StringComparer.Ordinal);
            }
        }

        if (!string.IsNullOrWhiteSpace(examSeriesId))
        {
            var s = await _examDb.ExamSeries
                .Find(x => x.SeriesId == examSeriesId || x.Id == examSeriesId)
                .Project(x => new { x.SeriesId, x.CreatedBy, x.AssignedTeacherIds })
                .FirstOrDefaultAsync(cancellationToken);
            if (s != null)
            {
                if (string.Equals(s.CreatedBy, teacherUserId, StringComparison.Ordinal)) return true;
                var sqlAssigned = await db.SeriesTeacherAssignments
                    .AsNoTracking()
                    .AnyAsync(a => a.SeriesId == s.SeriesId && a.TeacherUserId == teacherUserId && a.IsActive, cancellationToken);
                if (sqlAssigned) return true;
                return s.AssignedTeacherIds != null && s.AssignedTeacherIds.Contains(teacherUserId, StringComparer.Ordinal);
            }
        }

        return true;
    }

    public async Task<(List<string> TeacherIds, List<string> AdminIds)> ResolveTicketRecipientsAsync(
        string? studentUserId,
        string? courseId,
        string? examSeriesId,
        string? examId,
        string? assignedTeacherId,
        CancellationToken cancellationToken = default)
    {
        var teacherIds = new HashSet<string>(StringComparer.Ordinal);
        var adminIds = new HashSet<string>(StringComparer.Ordinal);

        if (!string.IsNullOrWhiteSpace(assignedTeacherId))
            teacherIds.Add(assignedTeacherId.Trim());

        if (!string.IsNullOrWhiteSpace(courseId))
        {
            var c = await _courseDb.Courses
                .Find(x => x.CourseId == courseId || x.Id == courseId)
                .Project(x => new { x.CreatedBy, x.InstructorIds })
                .FirstOrDefaultAsync(cancellationToken);
            if (c != null)
            {
                if (!string.IsNullOrWhiteSpace(c.CreatedBy)) teacherIds.Add(c.CreatedBy);
                foreach (var tid in c.InstructorIds ?? new List<string>()) teacherIds.Add(tid);
            }
        }

        if (!string.IsNullOrWhiteSpace(examSeriesId))
        {
            var s = await _examDb.ExamSeries
                .Find(x => x.SeriesId == examSeriesId || x.Id == examSeriesId)
                .Project(x => new { x.CreatedBy, x.AssignedTeacherIds })
                .FirstOrDefaultAsync(cancellationToken);
            if (s != null)
            {
                if (!string.IsNullOrWhiteSpace(s.CreatedBy)) teacherIds.Add(s.CreatedBy);
                foreach (var tid in s.AssignedTeacherIds ?? new List<string>()) teacherIds.Add(tid);
            }
        }

        if (!string.IsNullOrWhiteSpace(examId))
        {
            var e = await _examDb.Exams
                .Find(x => x.ExamId == examId || x.Id == examId)
                .Project(x => new { x.CreatedBy })
                .FirstOrDefaultAsync(cancellationToken);
            if (e != null && !string.IsNullOrWhiteSpace(e.CreatedBy))
                teacherIds.Add(e.CreatedBy);
        }

        // If student didn't specify a specific course/series, notify teachers of their active enrollments
        if (teacherIds.Count == 0 && !string.IsNullOrWhiteSpace(studentUserId))
        {
            var myCourseIds = await _enrollmentDb.Enrollments
                .Find(en => en.UserId == studentUserId && en.Status == EnrollmentStatus.Active)
                .Project(en => en.CourseId)
                .ToListAsync(cancellationToken);
            if (myCourseIds.Count > 0)
            {
                var myCourses = await _courseDb.Courses
                    .Find(c => myCourseIds.Contains(c.CourseId))
                    .Project(c => new { c.CreatedBy, c.InstructorIds })
                    .ToListAsync(cancellationToken);
                foreach (var c in myCourses)
                {
                    if (!string.IsNullOrWhiteSpace(c.CreatedBy)) teacherIds.Add(c.CreatedBy);
                    foreach (var tid in c.InstructorIds ?? new List<string>()) teacherIds.Add(tid);
                }
            }

            var mySeriesIds = await _enrollmentDb.ExamSeriesEnrollments
                .Find(en => en.UserId == studentUserId && en.Status == EnrollmentStatus.Active)
                .Project(en => en.SeriesId)
                .ToListAsync(cancellationToken);
            if (mySeriesIds.Count > 0)
            {
                var mySeries = await _examDb.ExamSeries
                    .Find(s => mySeriesIds.Contains(s.SeriesId))
                    .Project(s => new { s.CreatedBy, s.AssignedTeacherIds })
                    .ToListAsync(cancellationToken);
                foreach (var s in mySeries)
                {
                    if (!string.IsNullOrWhiteSpace(s.CreatedBy)) teacherIds.Add(s.CreatedBy);
                    foreach (var tid in s.AssignedTeacherIds ?? new List<string>()) teacherIds.Add(tid);
                }
            }
        }

        await using var db = await _relationalDbFactory.CreateDbContextAsync(cancellationToken);
        if (teacherIds.Count > 0)
        {
            // Keep only Teacher accounts (don't notify Admin twice under teacherIds)
            var confirmedTeachers = await db.UserDirectory
                .AsNoTracking()
                .Where(u => teacherIds.Contains(u.UserId) && !u.IsDeleted && u.IsActive)
                .Select(u => new { u.UserId, u.Role, u.CreatedByUserId })
                .ToListAsync(cancellationToken);

            var filteredTeachers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var u in confirmedTeachers)
            {
                if (string.Equals(u.Role, "Teacher", StringComparison.OrdinalIgnoreCase))
                {
                    filteredTeachers.Add(u.UserId);
                    if (!string.IsNullOrWhiteSpace(u.CreatedByUserId))
                        adminIds.Add(u.CreatedByUserId);
                }
                else if (string.Equals(u.Role, "Admin", StringComparison.OrdinalIgnoreCase))
                {
                    adminIds.Add(u.UserId);
                }
            }
            teacherIds = filteredTeachers;

            if (teacherIds.Count > 0)
            {
                var connectedAdmins = await db.TeacherAdminConnections
                    .AsNoTracking()
                    .Where(c => teacherIds.Contains(c.TeacherUserId) && c.Status == "Accepted")
                    .Select(c => c.AdminUserId)
                    .ToListAsync(cancellationToken);
                foreach (var a in connectedAdmins) adminIds.Add(a);
            }
        }

        if (!string.IsNullOrWhiteSpace(studentUserId))
        {
            var stuCreator = await db.UserDirectory
                .AsNoTracking()
                .Where(u => u.UserId == studentUserId && u.CreatedByUserId != null)
                .Select(u => u.CreatedByUserId!)
                .FirstOrDefaultAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(stuCreator))
                adminIds.Add(stuCreator);
        }

        return (teacherIds.ToList(), adminIds.ToList());
    }

    public async Task<SupportContextOptionsDto> GetContextOptionsAsync(
        string? userId,
        string? role,
        CancellationToken cancellationToken = default)
    {
        var courseItems = new List<SupportContextOptionItem>();
        var seriesItems = new List<SupportContextOptionItem>();
        var teacherItems = new List<SupportContextOptionItem>();
        var candidateTeacherIds = new HashSet<string>(StringComparer.Ordinal);

        if (!string.IsNullOrWhiteSpace(userId) && string.Equals(role, "Student", StringComparison.OrdinalIgnoreCase))
        {
            var enrolledCourses = await _enrollmentDb.Enrollments
                .Find(en => en.UserId == userId && en.Status == EnrollmentStatus.Active)
                .Project(en => en.CourseId)
                .ToListAsync(cancellationToken);
            if (enrolledCourses.Count > 0)
            {
                var courses = await _courseDb.Courses
                    .Find(c => enrolledCourses.Contains(c.CourseId))
                    .Project(c => new { c.CourseId, c.Title, c.CreatedBy, c.InstructorIds })
                    .ToListAsync(cancellationToken);
                foreach (var c in courses)
                {
                    courseItems.Add(new SupportContextOptionItem(c.CourseId, c.Title, c.CourseId));
                    if (!string.IsNullOrWhiteSpace(c.CreatedBy)) candidateTeacherIds.Add(c.CreatedBy);
                    foreach (var tid in c.InstructorIds ?? new List<string>()) candidateTeacherIds.Add(tid);
                }
            }

            var enrolledSeries = await _enrollmentDb.ExamSeriesEnrollments
                .Find(en => en.UserId == userId && en.Status == EnrollmentStatus.Active)
                .Project(en => en.SeriesId)
                .ToListAsync(cancellationToken);
            if (enrolledSeries.Count > 0)
            {
                var seriesList = await _examDb.ExamSeries
                    .Find(s => enrolledSeries.Contains(s.SeriesId))
                    .Project(s => new { s.SeriesId, s.Title, s.CreatedBy, s.AssignedTeacherIds })
                    .ToListAsync(cancellationToken);
                foreach (var s in seriesList)
                {
                    seriesItems.Add(new SupportContextOptionItem(s.SeriesId, s.Title, s.SeriesId));
                    if (!string.IsNullOrWhiteSpace(s.CreatedBy)) candidateTeacherIds.Add(s.CreatedBy);
                    foreach (var tid in s.AssignedTeacherIds ?? new List<string>()) candidateTeacherIds.Add(tid);
                }
            }
        }
        else
        {
            var courses = await _courseDb.Courses
                .Find(c => c.Status == CourseStatus.Published)
                .SortByDescending(c => c.CreatedAt)
                .Limit(50)
                .Project(c => new { c.CourseId, c.Title, c.CreatedBy })
                .ToListAsync(cancellationToken);
            courseItems.AddRange(courses.Select(c => new SupportContextOptionItem(c.CourseId, c.Title, c.CourseId)));

            var seriesList = await _examDb.ExamSeries
                .Find(s => s.IsPublished && !s.IsArchived)
                .SortByDescending(s => s.CreatedAt)
                .Limit(50)
                .Project(s => new { s.SeriesId, s.Title, s.CreatedBy })
                .ToListAsync(cancellationToken);
            seriesItems.AddRange(seriesList.Select(s => new SupportContextOptionItem(s.SeriesId, s.Title, s.SeriesId)));
        }

        if (candidateTeacherIds.Count > 0)
        {
            var teachers = await _authDb.Users
                .Find(u => candidateTeacherIds.Contains(u.UserId) && u.Role == UserRole.Teacher && !u.IsDeleted && u.IsActive)
                .Project(u => new { u.UserId, u.FullName, u.Email })
                .ToListAsync(cancellationToken);
            teacherItems.AddRange(teachers.Select(t => new SupportContextOptionItem(t.UserId, t.FullName, t.Email)));
        }

        return new SupportContextOptionsDto(courseItems, seriesItems, teacherItems);
    }
}
