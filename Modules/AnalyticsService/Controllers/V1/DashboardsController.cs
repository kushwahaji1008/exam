using System.Security.Claims;
using AnalyticsService.Services;
using ExamPlatform.BuildingBlocks.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AnalyticsService.Controllers
{
    [ApiVersion("1.0")]
    [ApiController]
    [Route("api/v{version:apiVersion}/analytics")]
    [Authorize]
    public class DashboardsController : ControllerBase
    {
        private readonly AnalyticsManagementService _analytics;
        private readonly IStaffScopeAuthorizationPort? _scopeAuth;

        public DashboardsController(
            AnalyticsManagementService analytics,
            IStaffScopeAuthorizationPort? scopeAuth = null)
        {
            _analytics = analytics;
            _scopeAuth = scopeAuth;
        }

        private string? GetUserId() => User.FindFirst("userId")?.Value;
        private string? GetRole() =>
            User.FindAll(ClaimTypes.Role).Select(c => c.Value).FirstOrDefault(v => !int.TryParse(v, out _))
            ?? User.FindFirst(ClaimTypes.Role)?.Value;

        [HttpGet("dashboard")]
        public async Task<IActionResult> GetGeneralDashboard() =>
            Ok(await _analytics.GetGeneralDashboardAsync(GetUserId(), GetRole()));

        [HttpGet("admin-dashboard")]
        [Authorize(Roles = "Admin,SuperAdmin")]
        public async Task<IActionResult> GetAdminDashboard() =>
            Ok(await _analytics.GetAdminDashboardAsync());

        [HttpGet("student-dashboard")]
        [Authorize(Roles = "Student,Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> GetStudentDashboard() =>
            Ok(await _analytics.GetStudentDashboardAsync(GetUserId() ?? string.Empty));

        [HttpGet("instructor-dashboard")]
        [Authorize(Roles = "Teacher,Instructor,Admin,SuperAdmin")]
        public async Task<IActionResult> GetInstructorDashboard() =>
            Ok(await _analytics.GetInstructorDashboardAsync(GetUserId() ?? string.Empty));

        [HttpGet("teacher/advanced")]
        [Authorize(Roles = "Teacher,Instructor,Admin,SuperAdmin")]
        public async Task<IActionResult> GetTeacherAdvancedAnalytics([FromQuery] string? teacherId = null)
        {
            var isAdmin = User.IsInRole("Admin") || User.IsInRole("SuperAdmin");
            var callerId = GetUserId() ?? string.Empty;
            var effectiveTeacherId = isAdmin && !string.IsNullOrWhiteSpace(teacherId)
                ? teacherId.Trim()
                : callerId;

            if (isAdmin && !User.IsInRole("SuperAdmin") &&
                !string.IsNullOrWhiteSpace(teacherId) &&
                !string.Equals(effectiveTeacherId, callerId, StringComparison.Ordinal) &&
                _scopeAuth != null &&
                !await _scopeAuth.CanAccessCreatorAsync(effectiveTeacherId, callerId, "Admin", HttpContext.RequestAborted))
            {
                return Forbid();
            }

            return Ok(await _analytics.GetTeacherAdvancedAnalyticsAsync(effectiveTeacherId));
        }

        [HttpGet("staff/students")]
        [Authorize(Roles = "Teacher,Instructor,Admin,SuperAdmin")]
        public async Task<IActionResult> GetStaffStudentsWeeklyOverview([FromQuery] string? week = null)
        {
            var userId = GetUserId() ?? string.Empty;
            var role = User.IsInRole("SuperAdmin") ? "SuperAdmin"
                : User.IsInRole("Admin") ? "Admin"
                : "Teacher";
            var items = await _analytics.GetStaffStudentsWeeklyOverviewAsync(userId, role, week, HttpContext.RequestAborted);
            return Ok(items);
        }
    }
}
