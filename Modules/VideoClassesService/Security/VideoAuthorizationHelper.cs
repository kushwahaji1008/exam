using System.Security.Claims;
using VideoClassesService.Models;

namespace VideoClassesService.Security;

public static class VideoAuthorizationHelper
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
        return !string.IsNullOrWhiteSpace(userId) &&
               string.Equals(course.InstructorId, userId, StringComparison.Ordinal);
    }
}
