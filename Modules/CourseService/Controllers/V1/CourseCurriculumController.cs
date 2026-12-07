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
    [Route("api/v{version:apiVersion}/courses/{courseId}/sections/{sectionId}/items")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public class CourseCurriculumController : ControllerBase
    {
        private readonly CourseManagementService _courseService;
        private readonly ICourseEnrollmentLookup? _enrollmentLookup;
        private readonly ICourseMediaSigner? _mediaSigner;
        private readonly IStaffScopeAuthorizationPort? _scopeAuth;

        public CourseCurriculumController(
            CourseManagementService courseService,
            ICourseEnrollmentLookup? enrollmentLookup = null,
            ICourseMediaSigner? mediaSigner = null,
            IStaffScopeAuthorizationPort? scopeAuth = null)
        {
            _courseService = courseService;
            _enrollmentLookup = enrollmentLookup;
            _mediaSigner = mediaSigner;
            _scopeAuth = scopeAuth;
        }

        [HttpGet]
        [AllowAnonymous]
        public async Task<IActionResult> GetItems(string courseId, string sectionId)
        {
            var course = await _courseService.GetCourseByIdAsync(courseId);
            var section = course?.Sections.FirstOrDefault(s => s.Id == sectionId);
            if (course == null || section == null) return NotFound();

            var userId = CourseAuthorizationHelper.GetUserId(User);
            bool hasAccess = false;
            if (!string.IsNullOrEmpty(userId))
            {
                hasAccess = await CourseAuthorizationHelper.CanManageCourseAsync(course, User, _scopeAuth) ||
                            (course.Status == CourseStatus.Published && course.GetEffectivePrice() <= 0m) ||
                            (_enrollmentLookup != null && await _enrollmentLookup.IsUserEnrolledAsync(userId, courseId));
            }

            if (course.Status != CourseStatus.Published && !hasAccess)
                return NotFound();

            var items = section.Items.OrderBy(i => i.OrderIndex).Select(i =>
            {
                var rawUrl = (hasAccess || (!string.IsNullOrEmpty(userId) && i.IsFreePreview)) ? i.ContentUrl : string.Empty;
                var signedUrl = !string.IsNullOrEmpty(rawUrl) && !string.IsNullOrEmpty(userId) && _mediaSigner != null
                    ? _mediaSigner.SignMediaUrl(rawUrl, userId)
                    : rawUrl;
                return new CurriculumItem
                {
                    Id = i.Id,
                    Title = i.Title,
                    Type = i.Type,
                    ContentUrl = signedUrl,
                    OrderIndex = i.OrderIndex,
                    IsFreePreview = i.IsFreePreview,
                    DurationSeconds = i.DurationSeconds
                };
            });

            return Ok(items);
        }

        [HttpPost]
        public async Task<IActionResult> AddItem(string courseId, string sectionId, [FromBody] CreateCurriculumItemRequest request)
        {
            var course = await _courseService.GetCourseByIdAsync(courseId);
            if (course == null) return NotFound(new { message = "Course not found" });
            if (!await CourseAuthorizationHelper.CanManageCourseAsync(course, User, _scopeAuth, "content")) return Forbid();

            try
            {
                var itemId = await _courseService.AddCurriculumItemAsync(courseId, sectionId, request);
                return itemId != null ? Ok(new { message = "Item added", itemId }) : NotFound(new { message = "Section not found" });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
        }

        [HttpPatch("{itemId}")]
        public async Task<IActionResult> PatchItem(string courseId, string sectionId, string itemId, [FromBody] object request)
        {
            var course = await _courseService.GetCourseByIdAsync(courseId);
            if (course == null) return NotFound(new { message = "Course not found" });
            if (!await CourseAuthorizationHelper.CanManageCourseAsync(course, User, _scopeAuth, "content")) return Forbid();

            try
            {
                var success = await _courseService.PatchCurriculumItemAsync(courseId, sectionId, itemId, request);
                return success ? Ok(new { message = "Curriculum item updated" }) : NotFound(new { message = "Course, section, or item not found, or invalid payload" });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
        }

        [HttpDelete("{itemId}")]
        public async Task<IActionResult> DeleteItem(string courseId, string sectionId, string itemId)
        {
            var course = await _courseService.GetCourseByIdAsync(courseId);
            if (course == null) return NotFound(new { message = "Course not found" });
            if (!await CourseAuthorizationHelper.CanManageCourseAsync(course, User, _scopeAuth, "content")) return Forbid();

            var success = await _courseService.DeleteCurriculumItemAsync(courseId, sectionId, itemId);
            return success ? Ok(new { message = "Item deleted" }) : NotFound();
        }

        [HttpPatch("reorder")]
        public async Task<IActionResult> ReorderItems(string courseId, string sectionId, [FromBody] ReorderRequest request)
        {
            var course = await _courseService.GetCourseByIdAsync(courseId);
            if (course == null) return NotFound(new { message = "Course not found" });
            if (!await CourseAuthorizationHelper.CanManageCourseAsync(course, User, _scopeAuth, "content")) return Forbid();

            try
            {
                var success = await _courseService.ReorderCurriculumItemsAsync(courseId, sectionId, request.OrderedIds);
                return success ? Ok(new { message = "Items reordered" }) : BadRequest(new { message = "Unable to reorder items." });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
        }
    }
}
