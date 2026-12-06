using CourseService.Domain;
using CourseService.Models.V1;
using CourseService.Security;
using CourseService.Services;
using ExamPlatform.BuildingBlocks.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CourseService.Controllers.V1
{
    [ApiVersion("1.0")]
    [ApiController]
    [Route("api/v{version:apiVersion}/courses/{courseId}/sections")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public class CourseSectionsController : ControllerBase
    {
        private readonly CourseManagementService _courseService;
        private readonly ICourseEnrollmentLookup? _enrollmentLookup;
        private readonly IStaffScopeAuthorizationPort? _scopeAuth;

        public CourseSectionsController(
            CourseManagementService courseService,
            ICourseEnrollmentLookup? enrollmentLookup = null,
            IStaffScopeAuthorizationPort? scopeAuth = null)
        {
            _courseService = courseService;
            _enrollmentLookup = enrollmentLookup;
            _scopeAuth = scopeAuth;
        }

        private async Task<(bool HasFullAccess, bool IsAuthenticated)> ResolveViewerAccessAsync(Course course)
        {
            var userId = CourseAuthorizationHelper.GetUserId(User);
            if (string.IsNullOrEmpty(userId))
                return (false, false);

            if (await CourseAuthorizationHelper.CanManageCourseAsync(course, User, _scopeAuth))
                return (true, true);

            if (course.Status == CourseStatus.Published && course.GetEffectivePrice() <= 0m)
                return (true, true);

            bool enrolled = _enrollmentLookup != null && await _enrollmentLookup.IsUserEnrolledAsync(userId, course.CourseId);
            return (enrolled, true);
        }

        [HttpGet]
        [AllowAnonymous]
        public async Task<IActionResult> GetSections(string courseId)
        {
            var course = await _courseService.GetCourseByIdAsync(courseId);
            if (course == null) return NotFound();

            var (hasFullAccess, isAuthenticated) = await ResolveViewerAccessAsync(course);
            if (course.Status != CourseStatus.Published && !hasFullAccess)
                return NotFound();

            var sections = course.Sections
                .OrderBy(s => s.OrderIndex)
                .Select(s => CourseDomainRules.CreateSanitizedSectionView(s, hasFullAccess, isAuthenticated));
            return Ok(sections);
        }

        [HttpPost]
        public async Task<IActionResult> AddSection(string courseId, [FromBody] CreateSectionRequest request)
        {
            var course = await _courseService.GetCourseByIdAsync(courseId);
            if (course == null) return NotFound(new { message = "Course not found" });
            if (!await CourseAuthorizationHelper.CanManageCourseAsync(course, User, _scopeAuth, "sections")) return Forbid();

            var sectionId = await _courseService.AddSectionAsync(courseId, request);
            return sectionId != null ? Ok(new { message = "Section added", sectionId }) : BadRequest();
        }

        [HttpGet("{sectionId}")]
        [AllowAnonymous]
        public async Task<IActionResult> GetSection(string courseId, string sectionId)
        {
            var course = await _courseService.GetCourseByIdAsync(courseId);
            var section = course?.Sections.FirstOrDefault(s => s.Id == sectionId);
            if (course == null || section == null) return NotFound();

            var (hasFullAccess, isAuthenticated) = await ResolveViewerAccessAsync(course);
            if (course.Status != CourseStatus.Published && !hasFullAccess)
                return NotFound();

            return Ok(CourseDomainRules.CreateSanitizedSectionView(section, hasFullAccess, isAuthenticated));
        }

        [HttpPatch("{sectionId}")]
        public async Task<IActionResult> PatchSection(string courseId, string sectionId, [FromBody] object request)
        {
            var course = await _courseService.GetCourseByIdAsync(courseId);
            if (course == null) return NotFound(new { message = "Course not found" });
            if (!await CourseAuthorizationHelper.CanManageCourseAsync(course, User, _scopeAuth, "sections")) return Forbid();

            var success = await _courseService.PatchSectionAsync(courseId, sectionId, request);
            return success ? Ok(new { message = "Section patched successfully" }) : NotFound(new { message = "Course or section not found, or invalid payload" });
        }

        [HttpDelete("{sectionId}")]
        public async Task<IActionResult> DeleteSection(string courseId, string sectionId)
        {
            var course = await _courseService.GetCourseByIdAsync(courseId);
            if (course == null) return NotFound(new { message = "Course not found" });
            if (!await CourseAuthorizationHelper.CanManageCourseAsync(course, User, _scopeAuth, "sections")) return Forbid();

            var success = await _courseService.DeleteSectionAsync(courseId, sectionId);
            return success ? Ok(new { message = "Section deleted" }) : NotFound();
        }

        [HttpPatch("reorder")]
        public async Task<IActionResult> ReorderSections(string courseId, [FromBody] ReorderRequest request)
        {
            var course = await _courseService.GetCourseByIdAsync(courseId);
            if (course == null) return NotFound(new { message = "Course not found" });
            if (!await CourseAuthorizationHelper.CanManageCourseAsync(course, User, _scopeAuth, "sections")) return Forbid();

            try
            {
                var success = await _courseService.ReorderSectionsAsync(courseId, request.OrderedIds);
                return success ? Ok(new { message = "Sections reordered" }) : BadRequest(new { message = "Unable to reorder sections." });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
        }
    }
}
