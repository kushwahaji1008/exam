using System.Text.Json;
using CourseService.Models.V1;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using Microsoft.EntityFrameworkCore;
using MongoDB.Driver;

namespace CourseService.Services;

public partial class CourseManagementService
{
    public async Task<(bool Success, int StatusCode, string Message, Course? Course)> CreateCourseWithTeachersAsync(
        CreateCourseRequest request,
        string userId,
        string? callerRole,
        CancellationToken ct = default)
    {
        var requestedAssignments = MergeCourseTeacherInputs(request.AssignedTeacherIds, request.TeacherAssignments);
        if (requestedAssignments.Count > 0)
        {
            if (!IsAdminOrSuperAdmin(callerRole))
                return (false, 403, "Only Admins or SuperAdmins can assign other teachers to a Course.", null);

            foreach (var item in requestedAssignments)
            {
                if (!await IsTeacherEligibleForCourseAdminAsync(userId, callerRole, item.TeacherUserId, ct))
                {
                    return (false, 403, $"Teacher '{item.TeacherUserId}' is not eligible for assignment. Assign only Teachers created by you or accepted via Teacher-Admin Connections.", null);
                }
            }
        }

        var course = await CreateCourseAsync(request, userId);

        if (requestedAssignments.Count > 0)
        {
            var instructorSet = course.InstructorIds.ToHashSet(StringComparer.Ordinal);
            foreach (var a in requestedAssignments) instructorSet.Add(a.TeacherUserId);
            course.InstructorIds = instructorSet.ToList();

            await _mongoDb.Courses.UpdateOneAsync(
                c => c.CourseId == course.CourseId,
                Builders<Course>.Update
                    .Set(c => c.InstructorIds, course.InstructorIds)
                    .Set(c => c.UpdatedAt, DateTime.UtcNow),
                cancellationToken: ct);

            await SyncCourseHierarchySqlAsync(course, ct);
            await PersistCourseTeacherAssignmentsAsync(course.CourseId, requestedAssignments, userId, true, ct);
        }

        return (true, 201, "Course created successfully", course);
    }

    public async Task<List<EligibleCourseTeacherDto>> GetEligibleTeachersForAdminAsync(
        string callerUserId,
        string? callerRole,
        CancellationToken ct = default)
    {
        if (!IsAdminOrSuperAdmin(callerRole) || _relationalDbFactory == null)
            return new List<EligibleCourseTeacherDto>();

        await using var db = await _relationalDbFactory.CreateDbContextAsync(ct);

        HashSet<string> eligibleIds;
        if (_scopeAuth != null)
        {
            eligibleIds = await _scopeAuth.GetEligibleTeacherIdsForAdminAsync(callerUserId, callerRole, ct);
        }
        else
        {
            eligibleIds = (await db.UserDirectory.AsNoTracking()
                .Where(u => u.Role == "Teacher" && !u.IsDeleted && u.IsActive &&
                            (string.Equals(callerRole, "SuperAdmin") || u.CreatedByUserId == callerUserId))
                .Select(u => u.UserId)
                .ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        }

        if (eligibleIds.Count == 0)
            return new List<EligibleCourseTeacherDto>();

        var connectedSet = string.Equals(callerRole, "Admin", StringComparison.OrdinalIgnoreCase)
            ? (await db.TeacherAdminConnections.AsNoTracking()
                .Where(c => c.AdminUserId == callerUserId && c.Status == "Accepted")
                .Select(c => c.TeacherUserId)
                .ToListAsync(ct)).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);

        var users = await db.UserDirectory.AsNoTracking()
            .Where(u => eligibleIds.Contains(u.UserId) && !u.IsDeleted && u.IsActive)
            .OrderBy(u => u.FullName)
            .ToListAsync(ct);

        return users.Select(u => new EligibleCourseTeacherDto(
            UserId: u.UserId,
            Name: u.FullName,
            Email: u.EmailNormalized,
            Username: u.EmailNormalized,
            CreatedByUserId: u.CreatedByUserId,
            IsConnectedWithAdmin: connectedSet.Contains(u.UserId),
            IsCreatedByAdmin: string.Equals(u.CreatedByUserId, callerUserId, StringComparison.Ordinal)))
            .ToList();
    }

    public async Task<List<CourseTeacherAssignmentDto>> GetCourseTeachersAsync(
        string courseId,
        CancellationToken ct = default)
    {
        var course = await GetCourseByIdAsync(courseId);
        if (course == null || _relationalDbFactory == null)
            return new List<CourseTeacherAssignmentDto>();

        await using var db = await _relationalDbFactory.CreateDbContextAsync(ct);
        var activeRows = await db.CourseTeacherAssignments.AsNoTracking()
            .Where(a => a.CourseId == course.CourseId && a.IsActive)
            .OrderBy(a => a.AssignedAtUtc)
            .ToListAsync(ct);

        var teacherIds = activeRows.Select(r => r.TeacherUserId)
            .Concat(course.InstructorIds ?? new List<string>())
            .Where(id => !string.Equals(id, course.CreatedBy, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var users = teacherIds.Count > 0
            ? await db.UserDirectory.AsNoTracking()
                .Where(u => teacherIds.Contains(u.UserId))
                .ToDictionaryAsync(u => u.UserId, StringComparer.Ordinal, ct)
            : new Dictionary<string, SqlUserDirectory>(StringComparer.Ordinal);

        var list = activeRows.Select(r =>
        {
            users.TryGetValue(r.TeacherUserId, out var u);
            return new CourseTeacherAssignmentDto(
                r.CourseId,
                r.TeacherUserId,
                u?.FullName ?? r.TeacherUserId,
                u?.EmailNormalized ?? string.Empty,
                r.AssignedByUserId,
                r.CanManageSections,
                r.CanManageChapters,
                r.CanManageContent,
                r.CanManageAssessments,
                r.CanEditSettings,
                r.IsActive,
                r.AssignedAtUtc);
        }).ToList();

        var presentIds = list.Select(x => x.TeacherUserId).ToHashSet(StringComparer.Ordinal);
        foreach (var tid in teacherIds)
        {
            if (presentIds.Contains(tid)) continue;
            users.TryGetValue(tid, out var u);
            list.Add(new CourseTeacherAssignmentDto(
                course.CourseId,
                tid,
                u?.FullName ?? tid,
                u?.EmailNormalized ?? string.Empty,
                course.CreatedBy,
                true, true, true, true, false, true, course.CreatedAt));
        }

        return list;
    }

    public async Task<(bool Success, int StatusCode, string Message, CourseTeacherAssignmentDto? Assignment)> AssignOrUpdateCourseTeacherAsync(
        string courseId,
        AssignCourseTeacherRequest request,
        string actorUserId,
        string? actorRole,
        CancellationToken ct = default)
    {
        if (!IsAdminOrSuperAdmin(actorRole))
            return (false, 403, "Only Admins or SuperAdmins can assign teachers to a Course.", null);

        var course = await GetCourseByIdAsync(courseId);
        if (course == null)
            return (false, 404, "Course not found.", null);

        if (string.IsNullOrWhiteSpace(request.TeacherUserId))
            return (false, 400, "TeacherUserId is required.", null);

        var teacherId = request.TeacherUserId.Trim();
        if (!await IsTeacherEligibleForCourseAdminAsync(actorUserId, actorRole, teacherId, ct))
            return (false, 403, $"Teacher '{teacherId}' is not eligible. Assign only Teachers created by you or connected via Teacher-Admin Connections.", null);

        if (_relationalDbFactory == null)
            return (false, 500, "Relational persistence is not configured.", null);

        await SyncCourseHierarchySqlAsync(course, ct);

        await using var db = await _relationalDbFactory.CreateDbContextAsync(ct);
        var existing = await db.CourseTeacherAssignments
            .FirstOrDefaultAsync(a => a.CourseId == course.CourseId && a.TeacherUserId == teacherId, ct);

        string action;
        if (existing == null)
        {
            existing = new SqlCourseTeacherAssignment
            {
                CourseId = course.CourseId,
                TeacherUserId = teacherId,
                AssignedByUserId = actorUserId,
                CanManageSections = request.CanManageSections,
                CanManageChapters = request.CanManageChapters,
                CanManageContent = request.CanManageContent,
                CanManageAssessments = request.CanManageAssessments,
                CanEditSettings = request.CanEditSettings,
                IsActive = true,
                AssignedAtUtc = DateTime.UtcNow
            };
            db.CourseTeacherAssignments.Add(existing);
            action = "Assigned";
        }
        else
        {
            action = existing.IsActive ? "PermissionsUpdated" : "Assigned";
            existing.AssignedByUserId = actorUserId;
            existing.CanManageSections = request.CanManageSections;
            existing.CanManageChapters = request.CanManageChapters;
            existing.CanManageContent = request.CanManageContent;
            existing.CanManageAssessments = request.CanManageAssessments;
            existing.CanEditSettings = request.CanEditSettings;
            existing.IsActive = true;
            existing.RevokedAtUtc = null;
            if (action == "Assigned") existing.AssignedAtUtc = DateTime.UtcNow;
        }

        db.TeacherAssignmentHistory.Add(new SqlTeacherAssignmentHistory
        {
            TargetType = "Course",
            TargetId = course.CourseId,
            TeacherUserId = teacherId,
            ActorUserId = actorUserId,
            Action = action,
            PermissionsJson = JsonSerializer.Serialize(new
            {
                request.CanManageSections,
                request.CanManageChapters,
                request.CanManageContent,
                request.CanManageAssessments,
                request.CanEditSettings
            }),
            Note = request.Note?.Trim(),
            CreatedAtUtc = DateTime.UtcNow
        });

        await db.SaveChangesAsync(ct);

        await _mongoDb.Courses.UpdateOneAsync(
            c => c.CourseId == course.CourseId,
            Builders<Course>.Update
                .AddToSet(c => c.InstructorIds, teacherId)
                .Set(c => c.UpdatedAt, DateTime.UtcNow),
            cancellationToken: ct);

        var user = await db.UserDirectory.AsNoTracking().FirstOrDefaultAsync(u => u.UserId == teacherId, ct);
        return (true, 200, $"Teacher {action.ToLowerInvariant()} successfully.", new CourseTeacherAssignmentDto(
            course.CourseId,
            teacherId,
            user?.FullName ?? teacherId,
            user?.EmailNormalized ?? string.Empty,
            actorUserId,
            existing.CanManageSections,
            existing.CanManageChapters,
            existing.CanManageContent,
            existing.CanManageAssessments,
            existing.CanEditSettings,
            true,
            existing.AssignedAtUtc));
    }

    public async Task<(bool Success, int StatusCode, string Message, CourseTeacherAssignmentDto? Assignment)> UpdateCourseTeacherPermissionsAsync(
        string courseId,
        string teacherUserId,
        UpdateCourseTeacherPermissionsRequest request,
        string actorUserId,
        string? actorRole,
        CancellationToken ct = default)
    {
        return await AssignOrUpdateCourseTeacherAsync(
            courseId,
            new AssignCourseTeacherRequest
            {
                TeacherUserId = teacherUserId,
                CanManageSections = request.CanManageSections,
                CanManageChapters = request.CanManageChapters,
                CanManageContent = request.CanManageContent,
                CanManageAssessments = request.CanManageAssessments,
                CanEditSettings = request.CanEditSettings,
                Note = request.Note
            },
            actorUserId,
            actorRole,
            ct);
    }

    public async Task<(bool Success, int StatusCode, string Message)> RemoveCourseTeacherAsync(
        string courseId,
        string teacherUserId,
        string actorUserId,
        string? actorRole,
        string? note = null,
        CancellationToken ct = default)
    {
        if (!IsAdminOrSuperAdmin(actorRole))
            return (false, 403, "Only Admins or SuperAdmins can remove teacher assignments.");

        var course = await GetCourseByIdAsync(courseId);
        if (course == null)
            return (false, 404, "Course not found.");

        if (_relationalDbFactory != null)
        {
            await SyncCourseHierarchySqlAsync(course, ct);
            await using var db = await _relationalDbFactory.CreateDbContextAsync(ct);
            var existing = await db.CourseTeacherAssignments
                .FirstOrDefaultAsync(a => a.CourseId == course.CourseId && a.TeacherUserId == teacherUserId && a.IsActive, ct);
            if (existing != null)
            {
                existing.IsActive = false;
                existing.RevokedAtUtc = DateTime.UtcNow;
            }

            db.TeacherAssignmentHistory.Add(new SqlTeacherAssignmentHistory
            {
                TargetType = "Course",
                TargetId = course.CourseId,
                TeacherUserId = teacherUserId,
                ActorUserId = actorUserId,
                Action = "Removed",
                PermissionsJson = "{}",
                Note = note?.Trim(),
                CreatedAtUtc = DateTime.UtcNow
            });

            await db.SaveChangesAsync(ct);
        }

        if (!string.Equals(course.CreatedBy, teacherUserId, StringComparison.Ordinal))
        {
            await _mongoDb.Courses.UpdateOneAsync(
                c => c.CourseId == course.CourseId,
                Builders<Course>.Update
                    .Pull(c => c.InstructorIds, teacherUserId)
                    .Set(c => c.UpdatedAt, DateTime.UtcNow),
                cancellationToken: ct);
        }

        return (true, 200, "Teacher removed from Course.");
    }

    public async Task<List<CourseTeacherHistoryDto>> GetCourseTeacherHistoryAsync(
        string courseId,
        CancellationToken ct = default)
    {
        if (_relationalDbFactory == null)
            return new List<CourseTeacherHistoryDto>();

        await using var db = await _relationalDbFactory.CreateDbContextAsync(ct);
        var rows = await db.TeacherAssignmentHistory.AsNoTracking()
            .Where(h => h.TargetType == "Course" && h.TargetId == courseId)
            .OrderByDescending(h => h.CreatedAtUtc)
            .Take(100)
            .ToListAsync(ct);

        var ids = rows.Select(r => r.TeacherUserId).Distinct(StringComparer.Ordinal).ToList();
        var names = ids.Count > 0
            ? await db.UserDirectory.AsNoTracking()
                .Where(u => ids.Contains(u.UserId))
                .ToDictionaryAsync(u => u.UserId, u => u.FullName, StringComparer.Ordinal, ct)
            : new Dictionary<string, string>(StringComparer.Ordinal);

        return rows.Select(r => new CourseTeacherHistoryDto(
            r.Id,
            r.TargetType,
            r.TargetId,
            r.TeacherUserId,
            names.TryGetValue(r.TeacherUserId, out var name) ? name : r.TeacherUserId,
            r.ActorUserId,
            r.Action,
            r.PermissionsJson,
            r.Note,
            r.CreatedAtUtc)).ToList();
    }

    private async Task PersistCourseTeacherAssignmentsAsync(
        string courseId,
        List<CourseTeacherPermissionInput> assignments,
        string actorUserId,
        bool isInitialCreate,
        CancellationToken ct)
    {
        if (_relationalDbFactory == null || assignments.Count == 0) return;

        await using var db = await _relationalDbFactory.CreateDbContextAsync(ct);
        foreach (var item in assignments)
        {
            db.CourseTeacherAssignments.Add(new SqlCourseTeacherAssignment
            {
                CourseId = courseId,
                TeacherUserId = item.TeacherUserId,
                AssignedByUserId = actorUserId,
                CanManageSections = item.CanManageSections,
                CanManageChapters = item.CanManageChapters,
                CanManageContent = item.CanManageContent,
                CanManageAssessments = item.CanManageAssessments,
                CanEditSettings = item.CanEditSettings,
                IsActive = true,
                AssignedAtUtc = DateTime.UtcNow
            });

            db.TeacherAssignmentHistory.Add(new SqlTeacherAssignmentHistory
            {
                TargetType = "Course",
                TargetId = courseId,
                TeacherUserId = item.TeacherUserId,
                ActorUserId = actorUserId,
                Action = "Assigned",
                PermissionsJson = JsonSerializer.Serialize(new
                {
                    item.CanManageSections,
                    item.CanManageChapters,
                    item.CanManageContent,
                    item.CanManageAssessments,
                    item.CanEditSettings
                }),
                Note = isInitialCreate ? "Assigned at course creation" : null,
                CreatedAtUtc = DateTime.UtcNow
            });
        }
        await db.SaveChangesAsync(ct);
    }

    private async Task<bool> IsTeacherEligibleForCourseAdminAsync(string adminUserId, string? adminRole, string teacherUserId, CancellationToken ct)
    {
        if (_scopeAuth != null)
            return await _scopeAuth.IsTeacherEligibleForAdminAsync(adminUserId, adminRole, teacherUserId, ct);

        if (_relationalDbFactory == null) return false;
        await using var db = await _relationalDbFactory.CreateDbContextAsync(ct);
        var teacher = await db.UserDirectory.AsNoTracking()
            .FirstOrDefaultAsync(u => u.UserId == teacherUserId && u.Role == "Teacher" && !u.IsDeleted && u.IsActive, ct);
        if (teacher == null) return false;
        if (string.Equals(adminRole, "SuperAdmin", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(teacher.CreatedByUserId, adminUserId, StringComparison.Ordinal)) return true;
        return await db.TeacherAdminConnections.AsNoTracking()
            .AnyAsync(c => c.AdminUserId == adminUserId && c.TeacherUserId == teacherUserId && c.Status == "Accepted", ct);
    }

    private static bool IsAdminOrSuperAdmin(string? role) =>
        string.Equals(role, "Admin", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(role, "SuperAdmin", StringComparison.OrdinalIgnoreCase);

    private static List<CourseTeacherPermissionInput> MergeCourseTeacherInputs(
        List<string>? assignedIds,
        List<CourseTeacherPermissionInput>? assignments)
    {
        var map = new Dictionary<string, CourseTeacherPermissionInput>(StringComparer.Ordinal);
        if (assignedIds != null)
        {
            foreach (var raw in assignedIds.Where(x => !string.IsNullOrWhiteSpace(x)))
            {
                var id = raw.Trim();
                map[id] = new CourseTeacherPermissionInput { TeacherUserId = id };
            }
        }

        if (assignments != null)
        {
            foreach (var item in assignments.Where(a => !string.IsNullOrWhiteSpace(a.TeacherUserId)))
            {
                var id = item.TeacherUserId.Trim();
                map[id] = new CourseTeacherPermissionInput
                {
                    TeacherUserId = id,
                    CanManageSections = item.CanManageSections,
                    CanManageChapters = item.CanManageChapters,
                    CanManageContent = item.CanManageContent,
                    CanManageAssessments = item.CanManageAssessments,
                    CanEditSettings = item.CanEditSettings
                };
            }
        }

        return map.Values.ToList();
    }
}
