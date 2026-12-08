using System.Security.Claims;
using CourseService.Models.V1;
using ExamPlatform.BuildingBlocks.Abstractions;

namespace CourseService.Security;

public static class CourseAuthorizationHelper
{
    public static string? GetUserId(ClaimsPrincipal user) =>
        user.FindFirst("userId")?.Value ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;

    public static string? GetUserRole(ClaimsPrincipal user) =>
        user.FindAll(ClaimTypes.Role).Select(c => c.Value).FirstOrDefault(v => !int.TryParse(v, out _))
        ?? user.FindFirst(ClaimTypes.Role)?.Value;

    public static bool IsAdmin(ClaimsPrincipal user) =>
        user.IsInRole("Admin") || user.IsInRole("SuperAdmin");

    public static bool CanManageCourse(Course course, ClaimsPrincipal user)
    {
        if (IsAdmin(user))
            return true;

        var userId = GetUserId(user);
        if (string.IsNullOrWhiteSpace(userId))
            return false;

        return string.Equals(course.CreatedBy, userId, StringComparison.Ordinal) ||
               (course.InstructorIds?.Contains(userId, StringComparer.Ordinal) ?? false);
    }

    public static async Task<bool> CanManageCourseAsync(
        Course course,
        ClaimsPrincipal user,
        IStaffScopeAuthorizationPort? scopeAuth,
        string? requiredPermission = null,
        CancellationToken ct = default)
    {
        if (user.IsInRole("SuperAdmin"))
            return true;

        var userId = GetUserId(user);
        if (user.IsInRole("Admin"))
        {
            if (scopeAuth != null)
                return await scopeAuth.CanManageCourseAsync(course.CourseId, userId, "Admin", requiredPermission, ct);
            return true;
        }

        if (string.IsNullOrWhiteSpace(userId))
            return false;

        if (string.Equals(course.CreatedBy, userId, StringComparison.Ordinal))
            return true;

        if (!user.IsInRole("Teacher"))
            return false;

        if (scopeAuth != null)
            return await scopeAuth.CanManageCourseAsync(course.CourseId, userId, "Teacher", requiredPermission, ct);

        return course.InstructorIds != null && course.InstructorIds.Contains(userId, StringComparer.Ordinal);
    }
}
