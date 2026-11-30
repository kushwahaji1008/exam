using System.Security.Claims;
using CourseService.Models.V1;

namespace CourseService.Security;

public static class CourseAuthorizationHelper
{
    public static string? GetUserId(ClaimsPrincipal user) =>
        user.FindFirst("userId")?.Value ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;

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
}
