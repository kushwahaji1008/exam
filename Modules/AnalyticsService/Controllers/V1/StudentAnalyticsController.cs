using System.Security.Claims;
using AnalyticsService.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AnalyticsService.Controllers
{
    [ApiVersion("1.0")]
    [ApiController]
    [Route("api/v{version:apiVersion}/analytics/users/{userId}")]
    [Authorize]
    public class StudentAnalyticsController : ControllerBase
    {
        private readonly AnalyticsManagementService _analytics;

        public StudentAnalyticsController(AnalyticsManagementService analytics)
        {
            _analytics = analytics;
        }

        private string? GetUserId() =>
            User.FindFirst("userId")?.Value
            ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? User.FindFirst("sub")?.Value;

        private string GetPrimaryRole()
        {
            if (User.IsInRole("SuperAdmin")) return "SuperAdmin";
            if (User.IsInRole("Admin")) return "Admin";
            if (User.IsInRole("Teacher") || User.IsInRole("Instructor")) return "Teacher";
            return "Student";
        }

        private async Task<bool> CanAccessUserAsync(string userId)
        {
            var caller = GetUserId();
            if (string.IsNullOrWhiteSpace(caller)) return false;
            if (string.Equals(caller, userId, StringComparison.Ordinal)) return true;

            var role = GetPrimaryRole();
            if (role == "SuperAdmin") return true;
            if (role is "Teacher" or "Admin")
            {
                return await _analytics.CanStaffAccessStudentAnalyticsAsync(caller, role, userId, HttpContext.RequestAborted);
            }
            return false;
        }

        [HttpGet]
        public async Task<IActionResult> GetUserSummary(string userId) =>
            await CanAccessUserAsync(userId) ? Ok(await _analytics.GetStudentAnalyticsAsync(userId)) : Forbid();

        [HttpGet("overview")]
        public async Task<IActionResult> GetUserOverview(string userId) =>
            await CanAccessUserAsync(userId) ? Ok(await _analytics.GetStudentAnalyticsAsync(userId)) : Forbid();

        [HttpGet("performance")]
        public async Task<IActionResult> GetPerformance(string userId) =>
            await CanAccessUserAsync(userId) ? Ok(await _analytics.GetStudentAnalyticsAsync(userId)) : Forbid();

        [HttpGet("progress")]
        public async Task<IActionResult> GetProgress(string userId) =>
            await CanAccessUserAsync(userId) ? Ok(await _analytics.GetStudentAnalyticsAsync(userId)) : Forbid();

        [HttpGet("accuracy")]
        public async Task<IActionResult> GetAccuracy(string userId) =>
            await CanAccessUserAsync(userId) ? Ok(await _analytics.GetStudentAnalyticsAsync(userId)) : Forbid();

        [HttpGet("attempts")]
        public async Task<IActionResult> GetAttemptsHistory(string userId) =>
            await CanAccessUserAsync(userId) ? Ok(await _analytics.GetStudentAnalyticsAsync(userId)) : Forbid();

        [HttpGet("time-spent")]
        public async Task<IActionResult> GetTimeSpent(string userId) =>
            await CanAccessUserAsync(userId) ? Ok(await _analytics.GetStudentAnalyticsAsync(userId)) : Forbid();

        [HttpGet("strengths")]
        public async Task<IActionResult> GetStrengths(string userId) =>
            await CanAccessUserAsync(userId) ? Ok(await _analytics.GetStudentAnalyticsAsync(userId)) : Forbid();

        [HttpGet("weaknesses")]
        public async Task<IActionResult> GetWeaknesses(string userId) =>
            await CanAccessUserAsync(userId) ? Ok(await _analytics.GetStudentAnalyticsAsync(userId)) : Forbid();

        [HttpGet("weekly")]
        public async Task<IActionResult> GetWeeklyAnalytics(
            string userId,
            [FromQuery] string? week = null,
            [FromQuery] string? compareWeek = null)
        {
            if (!await CanAccessUserAsync(userId)) return Forbid();
            return Ok(await _analytics.GetStudentCompleteAnalyticsAsync(userId, week, compareWeek, HttpContext.RequestAborted));
        }

        [HttpGet("complete")]
        public async Task<IActionResult> GetCompleteAnalytics(
            string userId,
            [FromQuery] string? week = null,
            [FromQuery] string? compareWeek = null)
        {
            if (!await CanAccessUserAsync(userId)) return Forbid();
            return Ok(await _analytics.GetStudentCompleteAnalyticsAsync(userId, week, compareWeek, HttpContext.RequestAborted));
        }
    }
}
