using CourseService.Models.V1;
using CourseService.Security;
using CourseService.Services;
using ExamPlatform.BuildingBlocks.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CourseService.Controllers.V1;

[ApiVersion("1.0")]
[ApiController]
[Route("api/v{version:apiVersion}/courses")]
public class CourseTeachersController : ControllerBase
{
    private readonly CourseManagementService _courseService;
    private readonly IStaffScopeAuthorizationPort? _scopeAuth;

    public CourseTeachersController(
        CourseManagementService courseService,
        IStaffScopeAuthorizationPort? scopeAuth = null)
    {
        _courseService = courseService;
        _scopeAuth = scopeAuth;
    }

    [HttpGet("eligible-teachers")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<IActionResult> GetEligibleTeachers(CancellationToken ct)
    {
        var userId = CourseAuthorizationHelper.GetUserId(User) ?? string.Empty;
        var role = CourseAuthorizationHelper.GetUserRole(User);
        var teachers = await _courseService.GetEligibleTeachersForAdminAsync(userId, role, ct);
        return Ok(new { success = true, data = teachers });
    }

    [HttpGet("{courseId}/teachers")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> GetCourseTeachers(string courseId, CancellationToken ct)
    {
        var course = await _courseService.GetCourseByIdAsync(courseId);
        if (course == null) return NotFound(new { message = "Course not found." });

        if (!await CourseAuthorizationHelper.CanManageCourseAsync(course, User, _scopeAuth, null, ct))
            return Forbid();

        var assignments = await _courseService.GetCourseTeachersAsync(course.CourseId, ct);
        return Ok(new { success = true, data = assignments });
    }

    [HttpPost("{courseId}/teachers")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<IActionResult> AssignTeacher(
        string courseId,
        [FromBody] AssignCourseTeacherRequest request,
        CancellationToken ct)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var actorId = CourseAuthorizationHelper.GetUserId(User) ?? "SYSTEM";
        var actorRole = CourseAuthorizationHelper.GetUserRole(User);

        var (ok, statusCode, message, assignment) = await _courseService.AssignOrUpdateCourseTeacherAsync(
            courseId, request, actorId, actorRole, ct);
        if (!ok) return StatusCode(statusCode, new { success = false, message });
        return Ok(new { success = true, message, data = assignment });
    }

    [HttpPut("{courseId}/teachers/{teacherUserId}")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<IActionResult> UpdateTeacherPermissions(
        string courseId,
        string teacherUserId,
        [FromBody] UpdateCourseTeacherPermissionsRequest request,
        CancellationToken ct)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var actorId = CourseAuthorizationHelper.GetUserId(User) ?? "SYSTEM";
        var actorRole = CourseAuthorizationHelper.GetUserRole(User);

        var (ok, statusCode, message, assignment) = await _courseService.UpdateCourseTeacherPermissionsAsync(
            courseId, teacherUserId, request, actorId, actorRole, ct);
        if (!ok) return StatusCode(statusCode, new { success = false, message });
        return Ok(new { success = true, message, data = assignment });
    }

    [HttpDelete("{courseId}/teachers/{teacherUserId}")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<IActionResult> RemoveTeacher(
        string courseId,
        string teacherUserId,
        [FromQuery] string? note = null,
        CancellationToken ct = default)
    {
        var actorId = CourseAuthorizationHelper.GetUserId(User) ?? "SYSTEM";
        var actorRole = CourseAuthorizationHelper.GetUserRole(User);

        var (ok, statusCode, message) = await _courseService.RemoveCourseTeacherAsync(
            courseId, teacherUserId, actorId, actorRole, note, ct);
        if (!ok) return StatusCode(statusCode, new { success = false, message });
        return Ok(new { success = true, message });
    }

    [HttpGet("{courseId}/teachers/history")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> GetTeacherHistory(string courseId, CancellationToken ct)
    {
        var course = await _courseService.GetCourseByIdAsync(courseId);
        if (course == null) return NotFound(new { message = "Course not found." });

        if (!await CourseAuthorizationHelper.CanManageCourseAsync(course, User, _scopeAuth, null, ct))
            return Forbid();

        var history = await _courseService.GetCourseTeacherHistoryAsync(course.CourseId, ct);
        return Ok(new { success = true, data = history });
    }
}
