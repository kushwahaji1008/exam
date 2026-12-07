using CourseService.Models.V1;
using CourseService.Security;
using CourseService.Services;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CourseService.Controllers.V1;

[ApiVersion("1.0")]
[ApiController]
[Route("api/v{version:apiVersion}/courses")]
public class CourseHierarchyController : ControllerBase
{
    private readonly CourseManagementService _courseService;
    private readonly ICourseEnrollmentLookup? _enrollmentLookup;
    private readonly ICourseMediaSigner? _mediaSigner;
    private readonly IStaffScopeAuthorizationPort? _scopeAuth;

    public CourseHierarchyController(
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

    private async Task<(Course? Course, IActionResult? Error)> AuthorizeCoursePermissionAsync(
        string courseId,
        string permission,
        CancellationToken ct)
    {
        var course = await _courseService.GetCourseByIdAsync(courseId);
        if (course == null) return (null, NotFound(new { message = "Course not found." }));
        if (!await CourseAuthorizationHelper.CanManageCourseAsync(course, User, _scopeAuth, permission, ct))
            return (null, Forbid());
        return (course, null);
    }

    [HttpGet("{courseId}/tree")]
    [AllowAnonymous]
    public async Task<IActionResult> GetCourseTree(string courseId, CancellationToken ct)
    {
        var course = await _courseService.GetCourseByIdAsync(courseId);
        if (course == null) return NotFound(new { message = "Course not found." });

        var userId = CourseAuthorizationHelper.GetUserId(User);
        bool isStaff = User.IsInRole("Teacher") || CourseAuthorizationHelper.IsAdmin(User);
        bool canManage = !string.IsNullOrWhiteSpace(userId) &&
            await CourseAuthorizationHelper.CanManageCourseAsync(course, User, _scopeAuth, null, ct);

        if (course.Status != CourseStatus.Published && !canManage)
            return User.Identity?.IsAuthenticated == true ? Forbid() : Unauthorized();

        bool hasAccess = canManage ||
            (course.Status == CourseStatus.Published && course.GetEffectivePrice() <= 0m) ||
            (!string.IsNullOrWhiteSpace(userId) && _enrollmentLookup != null && await _enrollmentLookup.IsUserEnrolledAsync(userId, course.CourseId));

        Func<string, string>? urlSigner = !string.IsNullOrWhiteSpace(userId) && _mediaSigner != null
            ? url => _mediaSigner.SignMediaUrl(url, userId)
            : null;

        var tree = await _courseService.GetCourseTreeAsync(
            course,
            userId,
            hasAccess,
            includeFreePreviewUrls: hasAccess || course.Status == CourseStatus.Published,
            isStaff: canManage,
            urlSigner: urlSigner,
            ct);

        return Ok(new { success = true, data = tree });
    }

    [HttpPost("{courseId}/sections/{sectionId}/chapters")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> CreateChapter(
        string courseId,
        string sectionId,
        [FromBody] CreateChapterRequest request,
        CancellationToken ct)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var (_, err) = await AuthorizeCoursePermissionAsync(courseId, "chapters", ct);
        if (err != null) return err;

        var (ok, message, chapter) = await _courseService.AddChapterAsync(courseId, sectionId, request, ct);
        return ok ? Ok(new { success = true, message, chapter }) : BadRequest(new { success = false, message });
    }

    [HttpPut("{courseId}/sections/{sectionId}/chapters/{chapterId}")]
    [HttpPatch("{courseId}/sections/{sectionId}/chapters/{chapterId}")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> UpdateChapter(
        string courseId,
        string sectionId,
        string chapterId,
        [FromBody] UpdateChapterRequest request,
        CancellationToken ct)
    {
        var (_, err) = await AuthorizeCoursePermissionAsync(courseId, "chapters", ct);
        if (err != null) return err;

        var (ok, message, chapter) = await _courseService.UpdateChapterAsync(courseId, sectionId, chapterId, request, ct);
        return ok ? Ok(new { success = true, message, chapter }) : NotFound(new { success = false, message });
    }

    [HttpDelete("{courseId}/sections/{sectionId}/chapters/{chapterId}")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> DeleteChapter(
        string courseId,
        string sectionId,
        string chapterId,
        [FromQuery] string? moveToChapterId = null,
        CancellationToken ct = default)
    {
        var (_, err) = await AuthorizeCoursePermissionAsync(courseId, "chapters", ct);
        if (err != null) return err;

        var (ok, message) = await _courseService.DeleteChapterAsync(courseId, sectionId, chapterId, moveToChapterId, ct);
        return ok ? Ok(new { success = true, message }) : BadRequest(new { success = false, message });
    }

    [HttpPost("{courseId}/sections/{sectionId}/chapters/reorder")]
    [HttpPatch("{courseId}/sections/{sectionId}/chapters/reorder")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> ReorderChapters(
        string courseId,
        string sectionId,
        [FromBody] ReorderRequest request,
        CancellationToken ct)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var (_, err) = await AuthorizeCoursePermissionAsync(courseId, "chapters", ct);
        if (err != null) return err;

        try
        {
            var (ok, message) = await _courseService.ReorderChaptersAsync(courseId, sectionId, request.OrderedIds, ct);
            return ok ? Ok(new { success = true, message }) : NotFound(new { success = false, message });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { success = false, message = ex.Message });
        }
    }

    [HttpPost("{courseId}/sections/{sectionId}/chapters/{chapterId}/move")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> MoveChapter(
        string courseId,
        string sectionId,
        string chapterId,
        [FromBody] MoveChapterRequest request,
        CancellationToken ct)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var (_, err) = await AuthorizeCoursePermissionAsync(courseId, "chapters", ct);
        if (err != null) return err;

        var (ok, message) = await _courseService.MoveChapterAsync(courseId, sectionId, chapterId, request, ct);
        return ok ? Ok(new { success = true, message }) : BadRequest(new { success = false, message });
    }

    [HttpPost("{courseId}/sections/{sectionId}/chapters/{chapterId}/contents")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> AddChapterContent(
        string courseId,
        string sectionId,
        string chapterId,
        [FromBody] ChapterContentRequest request,
        CancellationToken ct)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var perm = request.Type is CurriculumType.PracticeTest or CurriculumType.UnitTest or CurriculumType.Test
            ? "assessments"
            : "content";
        var (_, err) = await AuthorizeCoursePermissionAsync(courseId, perm, ct);
        if (err != null) return err;

        try
        {
            var (ok, message, item) = await _courseService.AddChapterContentAsync(courseId, sectionId, chapterId, request, ct);
            return ok ? Ok(new { success = true, message, item }) : BadRequest(new { success = false, message });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { success = false, message = ex.Message });
        }
    }

    [HttpPut("{courseId}/sections/{sectionId}/chapters/{chapterId}/contents/{itemId}")]
    [HttpPatch("{courseId}/sections/{sectionId}/chapters/{chapterId}/contents/{itemId}")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> UpdateChapterContent(
        string courseId,
        string sectionId,
        string chapterId,
        string itemId,
        [FromBody] ChapterContentRequest request,
        CancellationToken ct)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var perm = request.Type is CurriculumType.PracticeTest or CurriculumType.UnitTest or CurriculumType.Test
            ? "assessments"
            : "content";
        var (_, err) = await AuthorizeCoursePermissionAsync(courseId, perm, ct);
        if (err != null) return err;

        try
        {
            var (ok, message, item) = await _courseService.UpdateChapterContentAsync(courseId, sectionId, chapterId, itemId, request, ct);
            return ok ? Ok(new { success = true, message, item }) : NotFound(new { success = false, message });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { success = false, message = ex.Message });
        }
    }

    [HttpDelete("{courseId}/sections/{sectionId}/chapters/{chapterId}/contents/{itemId}")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> DeleteChapterContent(
        string courseId,
        string sectionId,
        string chapterId,
        string itemId,
        CancellationToken ct)
    {
        var (_, err) = await AuthorizeCoursePermissionAsync(courseId, "content", ct);
        if (err != null) return err;

        var (ok, message) = await _courseService.DeleteChapterContentAsync(courseId, sectionId, chapterId, itemId, ct);
        return ok ? Ok(new { success = true, message }) : NotFound(new { success = false, message });
    }

    [HttpPost("{courseId}/sections/{sectionId}/chapters/{chapterId}/contents/reorder")]
    [HttpPatch("{courseId}/sections/{sectionId}/chapters/{chapterId}/contents/reorder")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> ReorderChapterContents(
        string courseId,
        string sectionId,
        string chapterId,
        [FromBody] ReorderRequest request,
        CancellationToken ct)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var (_, err) = await AuthorizeCoursePermissionAsync(courseId, "content", ct);
        if (err != null) return err;

        try
        {
            var (ok, message) = await _courseService.ReorderChapterContentsAsync(courseId, sectionId, chapterId, request.OrderedIds, ct);
            return ok ? Ok(new { success = true, message }) : BadRequest(new { success = false, message });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { success = false, message = ex.Message });
        }
    }

    [HttpPost("{courseId}/contents/{itemId}/move")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> MoveContentItem(
        string courseId,
        string itemId,
        [FromBody] MoveContentItemRequest request,
        CancellationToken ct)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var (_, err) = await AuthorizeCoursePermissionAsync(courseId, "content", ct);
        if (err != null) return err;

        var (ok, message) = await _courseService.MoveContentItemAsync(courseId, itemId, request, ct);
        return ok ? Ok(new { success = true, message }) : BadRequest(new { success = false, message });
    }
}
