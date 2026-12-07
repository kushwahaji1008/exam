using CourseService.Models.V1;
using CourseService.Security;
using CourseService.Services;
using ExamPlatform.BuildingBlocks.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CourseService.Controllers.V1;

[ApiVersion("1.0")]
[ApiController]
[Route("api/v{version:apiVersion}/courses/{courseId}")]
public class CourseAssessmentsController : ControllerBase
{
    private readonly CourseManagementService _courseService;
    private readonly ICourseEnrollmentLookup? _enrollmentLookup;
    private readonly IStaffScopeAuthorizationPort? _scopeAuth;

    public CourseAssessmentsController(
        CourseManagementService courseService,
        ICourseEnrollmentLookup? enrollmentLookup = null,
        IStaffScopeAuthorizationPort? scopeAuth = null)
    {
        _courseService = courseService;
        _enrollmentLookup = enrollmentLookup;
        _scopeAuth = scopeAuth;
    }

    private async Task<bool> CanStudentAccessCourseAsync(Course course, string? userId, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(userId) &&
            await CourseAuthorizationHelper.CanManageCourseAsync(course, User, _scopeAuth, null, ct))
            return true;

        if (course.Status != CourseStatus.Published)
            return false;

        if (course.GetEffectivePrice() <= 0m)
            return true;

        return !string.IsNullOrWhiteSpace(userId) &&
               _enrollmentLookup != null &&
               await _enrollmentLookup.IsUserEnrolledAsync(userId, course.CourseId);
    }

    [HttpGet("assessments")]
    [Authorize]
    public async Task<IActionResult> ListCourseAssessments(string courseId, CancellationToken ct)
    {
        var course = await _courseService.GetCourseByIdAsync(courseId);
        if (course == null) return NotFound(new { message = "Course not found." });

        var userId = CourseAuthorizationHelper.GetUserId(User);
        bool canManage = await CourseAuthorizationHelper.CanManageCourseAsync(course, User, _scopeAuth, null, ct);
        if (!canManage && !await CanStudentAccessCourseAsync(course, userId, ct))
            return Forbid();

        var assessments = await _courseService.GetCourseAssessmentsAsync(course.CourseId, publishedOnly: !canManage, ct);
        return Ok(new { success = true, data = assessments });
    }

    [HttpGet("assessments/question-bank")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> BrowseQuestionBank(
        string courseId,
        [FromQuery] string? categoryId = null,
        [FromQuery] string? subjectId = null,
        [FromQuery] string? topicId = null,
        [FromQuery] string? difficultyId = null,
        [FromQuery] string? search = null,
        [FromQuery] int limit = 60,
        CancellationToken ct = default)
    {
        var course = await _courseService.GetCourseByIdAsync(courseId);
        if (course == null) return NotFound(new { message = "Course not found." });
        if (!await CourseAuthorizationHelper.CanManageCourseAsync(course, User, _scopeAuth, "assessments", ct))
            return Forbid();

        var list = await _courseService.SearchQuestionBankForAssessmentAsync(
            categoryId, subjectId, topicId, difficultyId, search, limit, ct);
        return Ok(new { success = true, data = list });
    }

    [HttpPost("sections/{sectionId}/chapters/{chapterId}/assessments")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> CreateChapterAssessment(
        string courseId,
        string sectionId,
        string chapterId,
        [FromBody] CreateCourseAssessmentRequest request,
        CancellationToken ct)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var course = await _courseService.GetCourseByIdAsync(courseId);
        if (course == null) return NotFound(new { message = "Course not found." });
        if (!await CourseAuthorizationHelper.CanManageCourseAsync(course, User, _scopeAuth, "assessments", ct))
            return Forbid();

        var userId = CourseAuthorizationHelper.GetUserId(User) ?? "SYSTEM";
        var (ok, message, assessment, contentItem) = await _courseService.CreateChapterAssessmentAsync(
            course.CourseId, sectionId, chapterId, request, userId, ct);
        if (!ok) return BadRequest(new { success = false, message });

        return Created(
            $"/api/v1/courses/{course.CourseId}/assessments/{assessment!.AssessmentId}",
            new { success = true, message, assessment, contentItem });
    }

    [HttpPut("assessments/{assessmentId}")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> UpdateCourseAssessment(
        string courseId,
        string assessmentId,
        [FromBody] UpdateCourseAssessmentRequest request,
        CancellationToken ct)
    {
        var course = await _courseService.GetCourseByIdAsync(courseId);
        if (course == null) return NotFound(new { message = "Course not found." });
        if (!await CourseAuthorizationHelper.CanManageCourseAsync(course, User, _scopeAuth, "assessments", ct))
            return Forbid();

        var (ok, message, assessment) = await _courseService.UpdateCourseAssessmentAsync(course.CourseId, assessmentId, request, ct);
        return ok ? Ok(new { success = true, message, assessment }) : NotFound(new { success = false, message });
    }

    [HttpDelete("assessments/{assessmentId}")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> DeleteCourseAssessment(string courseId, string assessmentId, CancellationToken ct)
    {
        var course = await _courseService.GetCourseByIdAsync(courseId);
        if (course == null) return NotFound(new { message = "Course not found." });
        if (!await CourseAuthorizationHelper.CanManageCourseAsync(course, User, _scopeAuth, "assessments", ct))
            return Forbid();

        var (ok, message) = await _courseService.DeleteCourseAssessmentAsync(course.CourseId, assessmentId, ct);
        return ok ? Ok(new { success = true, message }) : NotFound(new { success = false, message });
    }

    [HttpGet("assessments/{assessmentId}")]
    [Authorize]
    public async Task<IActionResult> GetAssessmentDetail(string courseId, string assessmentId, CancellationToken ct)
    {
        var course = await _courseService.GetCourseByIdAsync(courseId);
        if (course == null) return NotFound(new { message = "Course not found." });

        var userId = CourseAuthorizationHelper.GetUserId(User);
        bool isStaff = await CourseAuthorizationHelper.CanManageCourseAsync(course, User, _scopeAuth, "assessments", ct);
        if (!isStaff && !await CanStudentAccessCourseAsync(course, userId, ct))
            return Forbid();

        var detail = await _courseService.GetAssessmentDetailForStudentAsync(course.CourseId, assessmentId, userId, isStaff, ct);
        return detail != null ? Ok(new { success = true, data = detail }) : NotFound(new { message = "Assessment not found." });
    }

    [HttpPost("assessments/{assessmentId}/start")]
    [Authorize]
    public async Task<IActionResult> StartAssessmentAttempt(
        string courseId,
        string assessmentId,
        [FromBody] StartCourseAssessmentRequest? request,
        CancellationToken ct)
    {
        var course = await _courseService.GetCourseByIdAsync(courseId);
        if (course == null) return NotFound(new { message = "Course not found." });

        var userId = CourseAuthorizationHelper.GetUserId(User);
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();
        if (!await CanStudentAccessCourseAsync(course, userId, ct))
            return Forbid();

        var (ok, statusCode, message, attempt) = await _courseService.StartAssessmentAttemptAsync(
            course.CourseId, assessmentId, userId, request?.Language, ct);
        if (!ok) return StatusCode(statusCode, new { success = false, message });
        return Ok(new { success = true, message, attempt });
    }

    [HttpGet("assessments/{assessmentId}/attempts/{attemptId}")]
    [Authorize]
    public async Task<IActionResult> GetAssessmentAttempt(
        string courseId,
        string assessmentId,
        string attemptId,
        CancellationToken ct)
    {
        var course = await _courseService.GetCourseByIdAsync(courseId);
        if (course == null) return NotFound(new { message = "Course not found." });

        var userId = CourseAuthorizationHelper.GetUserId(User) ?? string.Empty;
        bool isStaff = await CourseAuthorizationHelper.CanManageCourseAsync(course, User, _scopeAuth, null, ct);
        var view = await _courseService.GetAssessmentAttemptViewAsync(course.CourseId, assessmentId, attemptId, userId, isStaff, ct);
        return view != null ? Ok(new { success = true, attempt = view }) : NotFound(new { message = "Attempt not found." });
    }

    [HttpPut("assessments/{assessmentId}/attempts/{attemptId}/questions/{questionId}/language")]
    [Authorize]
    public async Task<IActionResult> SwitchAssessmentQuestionLanguage(
        string courseId,
        string assessmentId,
        string attemptId,
        string questionId,
        [FromBody] UpdateCourseQuestionLanguageRequest request,
        CancellationToken ct)
    {
        var userId = CourseAuthorizationHelper.GetUserId(User);
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var (found, forbidden, lang) = await _courseService.UpdateAssessmentQuestionLanguageAsync(
            courseId, assessmentId, attemptId, questionId, request.Language, userId, ct);
        if (!found) return NotFound(new { message = "Attempt not found." });
        if (forbidden) return Forbid();
        return Ok(new { success = true, questionId, language = lang });
    }

    [HttpPost("assessments/{assessmentId}/attempts/{attemptId}/submit")]
    [Authorize]
    public async Task<IActionResult> SubmitAssessmentAttempt(
        string courseId,
        string assessmentId,
        string attemptId,
        [FromBody] SubmitCourseAssessmentRequest? request,
        CancellationToken ct)
    {
        var userId = CourseAuthorizationHelper.GetUserId(User);
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var (found, forbidden, graded) = await _courseService.SubmitAssessmentAttemptAsync(
            courseId, assessmentId, attemptId, request ?? new SubmitCourseAssessmentRequest(), userId, ct);
        if (!found) return NotFound(new { message = "Attempt not found." });
        if (forbidden) return Forbid();
        return Ok(new { success = true, message = "Assessment submitted.", attempt = graded });
    }

    [HttpPut("practice/{sessionId}/questions/{questionId}/language")]
    [Authorize]
    public async Task<IActionResult> SwitchPracticeQuestionLanguage(
        string courseId,
        string sessionId,
        string questionId,
        [FromBody] UpdateCourseQuestionLanguageRequest request,
        CancellationToken ct)
    {
        var userId = CourseAuthorizationHelper.GetUserId(User);
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var (found, forbidden, lang) = await _courseService.UpdatePracticeQuestionLanguageAsync(
            courseId, sessionId, questionId, request.Language, userId, ct);
        if (!found) return NotFound(new { message = "Practice session not found." });
        if (forbidden) return Forbid();
        return Ok(new { success = true, questionId, language = lang });
    }
}
