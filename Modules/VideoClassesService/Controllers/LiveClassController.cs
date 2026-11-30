using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using VideoClassesService.Models;
using VideoClassesService.Security;
using VideoClassesService.Services;

namespace VideoClassesService.Controllers
{
    [ApiVersion("1.0")]
    [ApiController]
    [Route("api/v{version:apiVersion}/videos/live")]
    public class LiveClassController : ControllerBase
    {
        private readonly LiveClassService _liveClassService;
        private readonly CourseManagementService _courseService;

        public LiveClassController(
            LiveClassService liveClassService,
            CourseManagementService courseService)
        {
            _liveClassService = liveClassService;
            _courseService = courseService;
        }

        [HttpPost]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> CreateLiveClass([FromBody] LiveClass liveClass)
        {
            var userId = VideoAuthorizationHelper.GetUserId(User);
            if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

            if (!string.IsNullOrWhiteSpace(liveClass.LessonId))
            {
                var lesson = await _courseService.GetLessonByIdAsync(liveClass.LessonId);
                if (lesson == null) return NotFound(new { message = "Lesson not found" });
                var chapter = await _courseService.GetChapterByIdAsync(lesson.ChapterId);
                var course = chapter != null ? await _courseService.GetCourseByIdAsync(chapter.CourseId) : null;
                if (course == null || !VideoAuthorizationHelper.CanManageCourse(course, User)) return Forbid();
            }

            var userName = User.FindFirst(System.Security.Claims.ClaimTypes.Name)?.Value ?? "Unknown";
            liveClass.InstructorId = userId;
            liveClass.InstructorName = userName;

            var created = await _liveClassService.CreateLiveClassAsync(liveClass);
            return Ok(new { message = "Live class created", liveClass = created });
        }

        [HttpGet("{liveClassId}")]
        [Authorize]
        public async Task<IActionResult> GetLiveClass(string liveClassId)
        {
            var userId = VideoAuthorizationHelper.GetUserId(User);
            if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

            var (allowed, reason, liveClass) = await _liveClassService.CanUserAccessLiveClassAsync(
                liveClassId,
                userId,
                VideoAuthorizationHelper.IsAdmin(User));

            if (liveClass == null)
                return NotFound(new { message = "Live class not found" });
            if (!allowed)
                return StatusCode(StatusCodes.Status403Forbidden, new { message = reason });

            return Ok(liveClass);
        }

        [HttpGet("upcoming")]
        [Authorize]
        public async Task<IActionResult> GetUpcoming()
        {
            var liveClasses = await _liveClassService.GetUpcomingLiveClassesAsync();
            return Ok(liveClasses);
        }

        [HttpGet("active")]
        [Authorize]
        public async Task<IActionResult> GetActive()
        {
            var liveClasses = await _liveClassService.GetActiveLiveClassesAsync();
            return Ok(liveClasses);
        }

        [HttpPost("{liveClassId}/start")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> StartLiveClass(string liveClassId)
        {
            var existing = await _liveClassService.GetLiveClassAsync(liveClassId);
            if (existing == null) return NotFound(new { message = "Live class not found" });

            var userId = VideoAuthorizationHelper.GetUserId(User);
            if (!VideoAuthorizationHelper.IsAdmin(User) &&
                !string.Equals(existing.InstructorId, userId, StringComparison.Ordinal))
                return Forbid();

            var success = await _liveClassService.StartLiveClassAsync(liveClassId);
            if (!success)
            {
                return BadRequest(new { message = "Failed to start live class" });
            }

            return Ok(new { message = "Live class started" });
        }

        [HttpPost("{liveClassId}/end")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> EndLiveClass(string liveClassId, [FromBody] EndLiveClassRequest? request)
        {
            var existing = await _liveClassService.GetLiveClassAsync(liveClassId);
            if (existing == null) return NotFound(new { message = "Live class not found" });

            var userId = VideoAuthorizationHelper.GetUserId(User);
            if (!VideoAuthorizationHelper.IsAdmin(User) &&
                !string.Equals(existing.InstructorId, userId, StringComparison.Ordinal))
                return Forbid();

            try
            {
                var success = await _liveClassService.EndLiveClassAsync(liveClassId, request?.RecordingUrl);
                if (!success)
                    return BadRequest(new { message = "Failed to end live class" });

                return Ok(new { message = "Live class ended" });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
        }

        [HttpPost("{liveClassId}/join")]
        [Authorize]
        public async Task<IActionResult> JoinLiveClass(string liveClassId)
        {
            var userId = VideoAuthorizationHelper.GetUserId(User);
            if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

            var (allowed, reason, liveClass) = await _liveClassService.CanUserAccessLiveClassAsync(
                liveClassId,
                userId,
                VideoAuthorizationHelper.IsAdmin(User));
            if (liveClass == null)
                return NotFound(new { message = "Live class not found" });
            if (!allowed)
                return StatusCode(StatusCodes.Status403Forbidden, new { message = reason });

            var success = await _liveClassService.JoinLiveClassAsync(liveClassId, userId);
            if (!success)
                return BadRequest(new { message = "Failed to join live class (may be full)" });

            return Ok(new { message = "Joined live class" });
        }
    }

    public class EndLiveClassRequest
    {
        public string? RecordingUrl { get; set; }
    }
}
