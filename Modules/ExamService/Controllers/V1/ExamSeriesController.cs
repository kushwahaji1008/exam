using ExamPlatform.BuildingBlocks.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ExamService.Models;
using ExamService.Services;

namespace ExamService.Controllers.V1
{
    [ApiController]
    [Route("api/v1/exam-series")]
    public partial class ExamSeriesController : ControllerBase
    {
        private readonly ExamSeriesManagementService _seriesService;
        private readonly ExamManagementService _examService;
        private readonly IStaffScopeAuthorizationPort? _scopeAuth;

        public ExamSeriesController(
            ExamSeriesManagementService seriesService,
            ExamManagementService examService,
            IStaffScopeAuthorizationPort? scopeAuth = null)
        {
            _seriesService = seriesService;
            _examService = examService;
            _scopeAuth = scopeAuth;
        }

        [HttpPost]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> CreateSeries([FromBody] CreateExamSeriesRequest request, CancellationToken ct)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);
            if (request.DiscountPrice > 0 && request.DiscountPrice > request.Price)
                return BadRequest(new { message = "Discount price cannot exceed regular price." });

            var userId = ExamAuthorizationHelper.GetUserId(User) ?? "SYSTEM";
            var role = ExamAuthorizationHelper.GetUserRole(User);

            var (success, statusCode, message, series) = await _seriesService.CreateSeriesWithTeachersAsync(request, userId, role, ct);
            if (!success || series == null)
                return StatusCode(statusCode, new { message });

            return Created($"/api/v1/exam-series/{series.SeriesId}", new { message = "Series created successfully", data = series });
        }

        [HttpGet]
        [AllowAnonymous]
        public async Task<IActionResult> GetAllSeries([FromQuery] string? search = null, [FromQuery] bool includeArchived = false)
        {
            var publishedOnly = !ExamAuthorizationHelper.IsStaff(User);
            bool showArchived = includeArchived && ExamAuthorizationHelper.IsStaff(User);
            var series = await _seriesService.GetAllSeriesFilteredAsync(publishedOnly, showArchived, search);
            if (ExamAuthorizationHelper.IsStaff(User) && !ExamAuthorizationHelper.IsAdmin(User))
            {
                var userId = ExamAuthorizationHelper.GetUserId(User);
                series = series.Where(s =>
                    s.IsPublished ||
                    s.CreatedBy == userId ||
                    (!string.IsNullOrWhiteSpace(userId) && s.AssignedTeacherIds != null && s.AssignedTeacherIds.Contains(userId))).ToList();
            }
            return Ok(series);
        }

        [HttpGet("{seriesId}")]
        [AllowAnonymous]
        public async Task<IActionResult> GetSeries(string seriesId, CancellationToken ct)
        {
            var series = await _seriesService.GetSeriesByIdAsync(seriesId);
            if (series == null) return NotFound(new { message = "Exam series not found." });

            var userId = ExamAuthorizationHelper.GetUserId(User);
            var role = ExamAuthorizationHelper.GetUserRole(User);
            if (!series.IsPublished && !await _seriesService.CanUserManageSeriesAsync(series, userId, role, null, ct))
                return User.Identity?.IsAuthenticated == true ? Forbid() : Unauthorized();

            return Ok(series);
        }

        [HttpGet("{seriesId}/exams")]
        [AllowAnonymous]
        public async Task<IActionResult> GetSeriesExams(string seriesId, CancellationToken ct)
        {
            var series = await _seriesService.GetSeriesByIdAsync(seriesId);
            if (series == null) return NotFound(new { message = "Exam series not found." });

            var userId = ExamAuthorizationHelper.GetUserId(User);
            var role = ExamAuthorizationHelper.GetUserRole(User);
            if (!series.IsPublished && !await _seriesService.CanUserManageSeriesAsync(series, userId, role, null, ct))
                return User.Identity?.IsAuthenticated == true ? Forbid() : Unauthorized();

            var rawExams = await _seriesService.GetSeriesExamsScopedAsync(series, ct);
            bool isStaff = ExamAuthorizationHelper.IsStaff(User);
            bool canManageSeriesExams = isStaff && await _seriesService.CanUserManageSeriesAsync(series, userId, role, "exams", ct);

            IEnumerable<object> examDtos = isStaff
                ? rawExams
                    .Where(e => e.Status != ExamStatus.Draft || ExamAuthorizationHelper.CanManage(User, e.CreatedBy) || canManageSeriesExams)
                    .Select(ExamManagementService.ToExamDto)
                : rawExams
                    .Where(e => ExamAuthorizationHelper.CanStudentView(e, userId))
                    .Select(ExamAuthorizationHelper.ToStudentSafeExam);

            return Ok(new
            {
                series,
                exams = examDtos.ToList()
            });
        }

        [HttpPut("{seriesId}")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> UpdateSeries(string seriesId, [FromBody] UpdateExamSeriesRequest request, CancellationToken ct)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);
            if (request.DiscountPrice > 0 && request.DiscountPrice > request.Price)
                return BadRequest(new { message = "Discount price cannot exceed regular price." });

            var series = await _seriesService.GetSeriesByIdAsync(seriesId);
            if (series == null) return NotFound(new { message = "Exam series not found." });
            var userId = ExamAuthorizationHelper.GetUserId(User) ?? string.Empty;
            var role = ExamAuthorizationHelper.GetUserRole(User);
            if (!await _seriesService.CanUserManageSeriesAsync(series, userId, role, "settings", ct)) return Forbid();

            var (success, statusCode, message) = await _seriesService.UpdateSeriesWithTeachersAsync(seriesId, request, userId, role, ct);
            return success
                ? Ok(new { message })
                : StatusCode(statusCode, new { message });
        }

        [HttpPut("{seriesId}/question-scope")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> UpdateSeriesQuestionScope(
            string seriesId,
            [FromBody] UpdateSeriesQuestionScopeRequest request,
            CancellationToken ct)
        {
            var series = await _seriesService.GetSeriesByIdAsync(seriesId);
            if (series == null) return NotFound(new { message = "Exam series not found." });
            var userId = ExamAuthorizationHelper.GetUserId(User) ?? string.Empty;
            var role = ExamAuthorizationHelper.GetUserRole(User);
            if (!await _seriesService.CanUserManageSeriesAsync(series, userId, role, "settings", ct)) return Forbid();

            var updated = await _seriesService.UpdateSeriesQuestionScopeAsync(
                series.SeriesId,
                request?.CategoryIds,
                request?.SubjectIds,
                ct);
            return updated
                ? Ok(new { message = "Exam series practice question scope updated." })
                : NotFound(new { message = "Exam series not found." });
        }

        [HttpPost("{seriesId}/publish")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> PublishSeries(string seriesId, CancellationToken ct)
        {
            var series = await _seriesService.GetSeriesByIdAsync(seriesId);
            if (series == null) return NotFound(new { message = "Exam series not found." });
            var userId = ExamAuthorizationHelper.GetUserId(User);
            var role = ExamAuthorizationHelper.GetUserRole(User);
            if (!await _seriesService.CanUserManageSeriesAsync(series, userId, role, "settings", ct)) return Forbid();

            await _seriesService.SetPublishedStatusAsync(seriesId, true);
            return Ok(new { message = "Exam series published." });
        }

        [HttpPost("{seriesId}/unpublish")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> UnpublishSeries(string seriesId, CancellationToken ct)
        {
            var series = await _seriesService.GetSeriesByIdAsync(seriesId);
            if (series == null) return NotFound(new { message = "Exam series not found." });
            var userId = ExamAuthorizationHelper.GetUserId(User);
            var role = ExamAuthorizationHelper.GetUserRole(User);
            if (!await _seriesService.CanUserManageSeriesAsync(series, userId, role, "settings", ct)) return Forbid();

            await _seriesService.SetPublishedStatusAsync(seriesId, false);
            return Ok(new { message = "Exam series unpublished." });
        }

        [HttpDelete("{seriesId}")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> DeleteSeries(string seriesId, CancellationToken ct)
        {
            var series = await _seriesService.GetSeriesByIdAsync(seriesId);
            if (series == null) return NotFound(new { message = "Exam series not found." });
            var userId = ExamAuthorizationHelper.GetUserId(User);
            var role = ExamAuthorizationHelper.GetUserRole(User);
            if (!await _seriesService.CanUserManageSeriesAsync(series, userId, role, "settings", ct)) return Forbid();

            var deleted = await _seriesService.DeleteSeriesAsync(seriesId);
            return deleted ? Ok(new { message = "Exam series deleted." }) : NotFound(new { message = "Exam series not found." });
        }

        [HttpPost("{seriesId}/add-exam")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> AddExam(string seriesId, [FromBody] AddExamToSeriesRequest request, CancellationToken ct)
        {
            var series = await _seriesService.GetSeriesByIdAsync(seriesId);
            if (series == null) return NotFound(new { message = "Exam series not found." });
            var userId = ExamAuthorizationHelper.GetUserId(User);
            var role = ExamAuthorizationHelper.GetUserRole(User);
            if (!await _seriesService.CanUserManageSeriesAsync(series, userId, role, "exams", ct)) return Forbid();

            var exam = await _examService.GetExamByIdAsync(request.ExamId);
            if (exam == null) return BadRequest(new { message = "Exam not found." });
            if (!await ExamAuthorizationHelper.CanManageExamAsync(User, exam, _scopeAuth, ct)) return Forbid();

            var result = await _seriesService.AddExamToSeriesAsync(seriesId, request.ExamId);
            if (!result.Success) return BadRequest(new { message = result.Message });
            return Ok(new { message = result.Message });
        }

        [HttpDelete("{seriesId}/exams/{examId}")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> RemoveExam(string seriesId, string examId, CancellationToken ct)
        {
            var series = await _seriesService.GetSeriesByIdAsync(seriesId);
            if (series == null) return NotFound(new { message = "Exam series not found." });
            var userId = ExamAuthorizationHelper.GetUserId(User);
            var role = ExamAuthorizationHelper.GetUserRole(User);
            if (!await _seriesService.CanUserManageSeriesAsync(series, userId, role, "exams", ct)) return Forbid();

            var result = await _seriesService.ClearExamSeriesAssociationOnRemoveAsync(seriesId, examId, ct);
            if (!result.Success) return NotFound(new { message = result.Message });
            return Ok(new { message = result.Message });
        }
    }
}
