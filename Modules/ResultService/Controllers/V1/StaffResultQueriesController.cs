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

        private string? GetUserRole() =>
            User.FindAll(ClaimTypes.Role).Select(c => c.Value).FirstOrDefault(v => !int.TryParse(v, out _))
            ?? User.FindFirst(ClaimTypes.Role)?.Value
            ?? User.FindFirst("role")?.Value;

        private bool IsSuperAdmin() =>
            User.IsInRole("SuperAdmin") || User.IsInRole("System");

        [HttpGet("staff-exams-summary")]
        public async Task<IActionResult> GetStaffExamsSummary(CancellationToken cancellationToken = default)
        {
            var callerId = GetUserId();
            if (string.IsNullOrWhiteSpace(callerId))
                return Unauthorized(new { message = "User identity missing." });

            var items = await _staffOverview.GetStaffExamResultSummariesScopedAsync(callerId, GetUserRole(), cancellationToken);
            return Ok(items);
        }

        [HttpGet("exams/{examId}/submissions")]
        public async Task<IActionResult> GetExamSubmissions(string examId, CancellationToken cancellationToken = default)
        {
            var callerId = GetUserId();
            if (string.IsNullOrWhiteSpace(callerId))
                return Unauthorized(new { message = "User identity missing." });

            if (!IsSuperAdmin())
            {
                var allowed = await _staffOverview.CanStaffAccessExamAsync(examId, callerId, GetUserRole(), cancellationToken);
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
