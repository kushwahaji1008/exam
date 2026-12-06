using CourseService.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using CourseService.Services;
using CourseService.Models.V1;

namespace CourseService.Controllers.V1
{
    [ApiVersion("1.0")]
    [ApiController]
    [Route("api/v{version:apiVersion}/courses/{courseId}/instructors")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public class CourseInstructorsController : ControllerBase
    {
        private readonly CourseManagementService _courseService;

        public CourseInstructorsController(CourseManagementService courseService)
        {
            _courseService = courseService;
        }

        [HttpGet]
        [AllowAnonymous]
        public async Task<IActionResult> GetInstructors(string courseId)
        {
            var course = await _courseService.GetCourseByIdAsync(courseId);
            return course != null ? Ok(new { instructorIds = course.InstructorIds }) : NotFound();
        }

        [HttpPost]
        public async Task<IActionResult> AddInstructor(string courseId, [FromBody] AssignInstructorRequest request, CancellationToken ct)
        {
            var actorId = CourseAuthorizationHelper.GetUserId(User) ?? "SYSTEM";
            var actorRole = CourseAuthorizationHelper.GetUserRole(User);
            var (ok, statusCode, message, _) = await _courseService.AssignOrUpdateCourseTeacherAsync(
                courseId,
                new AssignCourseTeacherRequest
                {
                    TeacherUserId = request.InstructorId,
                    CanManageSections = true,
                    CanManageChapters = true,
                    CanManageContent = true,
                    CanManageAssessments = true,
                    CanEditSettings = false
                },
                actorId,
                actorRole,
                ct);
            return ok ? Ok(new { message }) : StatusCode(statusCode, new { message });
        }

        [HttpDelete("{instructorId}")]
        public async Task<IActionResult> RemoveInstructor(string courseId, string instructorId, CancellationToken ct)
        {
            var actorId = CourseAuthorizationHelper.GetUserId(User) ?? "SYSTEM";
            var actorRole = CourseAuthorizationHelper.GetUserRole(User);
            var (ok, statusCode, message) = await _courseService.RemoveCourseTeacherAsync(
                courseId, instructorId, actorId, actorRole, null, ct);
            return ok ? Ok(new { message }) : StatusCode(statusCode, new { message });
        }
    }
}