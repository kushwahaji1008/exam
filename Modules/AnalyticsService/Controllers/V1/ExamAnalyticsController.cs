using System.Security.Claims;
using AnalyticsService.Services;
using ExamPlatform.BuildingBlocks.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AnalyticsService.Controllers
{
    [ApiVersion("1.0")]
    [ApiController]
    [Route("api/v{version:apiVersion}/analytics/exams/{examId}")]
    [Authorize(Roles = "Admin,SuperAdmin,Teacher")]
    public class ExamAnalyticsController : ControllerBase
    {
        private readonly AnalyticsManagementService _analytics;
        private readonly IStaffScopeAuthorizationPort? _scopeAuth;

        public ExamAnalyticsController(
            AnalyticsManagementService analytics,
            IStaffScopeAuthorizationPort? scopeAuth = null)
        {
            _analytics = analytics;
            _scopeAuth = scopeAuth;
        }

        private string GetUserId() =>
            User.FindFirst("userId")?.Value
            ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? User.FindFirst("sub")?.Value
            ?? string.Empty;

        private string GetUserRole() =>
            User.FindFirst(ClaimTypes.Role)?.Value
            ?? User.FindFirst("role")?.Value
            ?? string.Empty;

        private bool IsSuperAdmin() => User.IsInRole("SuperAdmin");

        private async Task<IActionResult?> AuthorizeExamScopeAsync(string examId)
        {
            if (IsSuperAdmin()) return null;
            if (_scopeAuth != null)
            {
                if (!await _scopeAuth.CanAccessExamAsync(examId, GetUserId(), GetUserRole()))
                    return Forbid();
                return null;
            }
            if (User.IsInRole("Admin")) return null;
            if (!await _analytics.CanTeacherAccessExamAsync(examId, GetUserId()))
                return Forbid();
            return null;
        }

        [HttpGet("advanced")]
        public async Task<IActionResult> GetAdvancedExamAnalytics(string examId)
        {
            var authError = await AuthorizeExamScopeAsync(examId);
            if (authError != null) return authError;

            var snap = await _analytics.GetAdvancedExamAnalyticsAsync(examId);
            return snap != null ? Ok(snap) : NotFound(new { message = "Exam not found." });
        }

        [HttpGet]
        public async Task<IActionResult> GetExamOverview(string examId)
        {
            var authError = await AuthorizeExamScopeAsync(examId);
            return authError ?? Ok(await _analytics.GetExamOverviewAsync(examId));
        }

        [HttpGet("summary")]
        public async Task<IActionResult> GetExamSummary(string examId)
        {
            var authError = await AuthorizeExamScopeAsync(examId);
            return authError ?? Ok(await _analytics.GetExamSummaryAsync(examId));
        }

        [HttpGet("performance")]
        public async Task<IActionResult> GetPerformance(string examId)
        {
            var authError = await AuthorizeExamScopeAsync(examId);
            return authError ?? Ok(await _analytics.GetExamPerformanceAsync(examId));
        }

        [HttpGet("completion")]
        public async Task<IActionResult> GetCompletionStats(string examId)
        {
            var authError = await AuthorizeExamScopeAsync(examId);
            return authError ?? Ok(await _analytics.GetExamCompletionAsync(examId));
        }

        [HttpGet("dropout")]
        public async Task<IActionResult> GetDropoutStats(string examId)
        {
            var authError = await AuthorizeExamScopeAsync(examId);
            return authError ?? Ok(await _analytics.GetExamDropoutAsync(examId));
        }

        [HttpGet("timing")]
        public async Task<IActionResult> GetTimingStats(string examId)
        {
            var authError = await AuthorizeExamScopeAsync(examId);
            return authError ?? Ok(await _analytics.GetExamTimingAsync(examId));
        }

        [HttpGet("questions")]
        public async Task<IActionResult> GetQuestionStats(string examId)
        {
            var authError = await AuthorizeExamScopeAsync(examId);
            return authError ?? Ok(await _analytics.GetExamQuestionStatsAsync(examId));
        }

        [HttpGet("difficulty")]
        public async Task<IActionResult> GetDifficultyIndex(string examId)
        {
            var authError = await AuthorizeExamScopeAsync(examId);
            return authError ?? Ok(await _analytics.GetExamDifficultyAsync(examId));
        }

        [HttpGet("distribution")]
        public async Task<IActionResult> GetScoreDistribution(string examId)
        {
            var authError = await AuthorizeExamScopeAsync(examId);
            return authError ?? Ok(await _analytics.GetExamScoreDistributionAsync(examId));
        }
    }
}
