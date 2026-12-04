using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ResultService.Services;

namespace ResultService.Controllers.V1
{
    [ApiController]
    [Route("api/v1/queries")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public class StaffResultQueriesController : ControllerBase
    {
        private readonly IStaffResultsOverviewPort _staffOverview;

        public StaffResultQueriesController(IStaffResultsOverviewPort staffOverview)
        {
            _staffOverview = staffOverview;
        }

        private string? GetUserId() =>
            User.FindFirst("userId")?.Value ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;

        private bool IsAdmin() =>
            User.IsInRole("Admin") || User.IsInRole("SuperAdmin") || User.IsInRole("System");

        [HttpGet("staff-exams-summary")]
        public async Task<IActionResult> GetStaffExamsSummary(CancellationToken cancellationToken = default)
        {
            var callerId = GetUserId();
            if (string.IsNullOrWhiteSpace(callerId))
                return Unauthorized(new { message = "User identity missing." });

            var items = await _staffOverview.GetStaffExamResultSummariesAsync(callerId, IsAdmin(), cancellationToken);
            return Ok(items);
        }

        [HttpGet("exams/{examId}/submissions")]
        public async Task<IActionResult> GetExamSubmissions(string examId, CancellationToken cancellationToken = default)
        {
            var callerId = GetUserId();
            if (string.IsNullOrWhiteSpace(callerId))
                return Unauthorized(new { message = "User identity missing." });

            if (!IsAdmin())
            {
                var allowed = await _staffOverview.CanTeacherAccessExamAsync(examId, callerId, cancellationToken);
                if (!allowed)
                    return Forbid();
            }

            var detail = await _staffOverview.GetExamStudentSubmissionsAsync(examId, cancellationToken);
            if (detail == null)
                return NotFound(new { message = "Exam not found." });

            return Ok(detail);
        }
    }
}
