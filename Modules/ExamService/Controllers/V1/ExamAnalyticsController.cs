using ExamPlatform.BuildingBlocks.Abstractions;
using ExamService.Models;
using ExamService.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ExamService.Controllers.V1
{
    [ApiVersion("1.0")]
    [ApiController]
    [Route("api/v{version:apiVersion}/exams/{examId}")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public class ExamAnalyticsController : ControllerBase
    {
        private readonly ExamManagementService _examService;
        private readonly IStaffScopeAuthorizationPort? _scopeAuth;

        public ExamAnalyticsController(ExamManagementService examService, IStaffScopeAuthorizationPort? scopeAuth = null)
        {
            _examService = examService;
            _scopeAuth = scopeAuth;
        }

        private async Task<IActionResult?> AuthorizeExamOwnerAsync(string examId)
        {
            var exam = await _examService.GetExamByIdAsync(examId);
            if (exam == null) return NotFound(new { message = "Exam not found" });
            return await ExamAuthorizationHelper.CanManageExamAsync(User, exam, _scopeAuth) ? null : Forbid();
        }

        [HttpGet("statistics")]
        public async Task<IActionResult> GetStatistics(string examId)
        {
            var authError = await AuthorizeExamOwnerAsync(examId);
            if (authError != null) return authError;

            var stats = await _examService.GetExamStatisticsAsync(examId);
            return stats != null ? Ok(stats) : NotFound(new { message = "Exam not found" });
        }

        [HttpGet("performance")]
        public async Task<IActionResult> GetPerformance(string examId)
        {
            var authError = await AuthorizeExamOwnerAsync(examId);
            if (authError != null) return authError;

            var metrics = await _examService.GetPerformanceMetricsAsync(examId);
            return metrics != null ? Ok(metrics) : NotFound(new { message = "Exam not found" });
        }

        [HttpGet("completion")]
        public async Task<IActionResult> GetCompletionStats(string examId)
        {
            var authError = await AuthorizeExamOwnerAsync(examId);
            if (authError != null) return authError;

            var stats = await _examService.GetCompletionStatsAsync(examId);
            return stats != null ? Ok(stats) : NotFound(new { message = "Exam not found" });
        }

        [HttpGet("question-analysis")]
        public async Task<IActionResult> GetQuestionAnalysis(string examId)
        {
            var authError = await AuthorizeExamOwnerAsync(examId);
            if (authError != null) return authError;

            var analysis = await _examService.GetQuestionAnalysisAsync(examId);
            return analysis != null ? Ok(analysis) : NotFound(new { message = "Exam not found" });
        }
    }
}
