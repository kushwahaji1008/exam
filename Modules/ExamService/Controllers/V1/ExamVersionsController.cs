using ExamPlatform.BuildingBlocks.Abstractions;
using ExamService.Models;
using ExamService.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ExamService.Controllers.V1
{
    [ApiVersion("1.0")]
    [ApiController]
    [Route("api/v{version:apiVersion}/exams/{examId}/versions")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public class ExamVersionsController : ControllerBase
    {
        private readonly ExamManagementService _examService;
        private readonly IStaffScopeAuthorizationPort? _scopeAuth;

        public ExamVersionsController(ExamManagementService examService, IStaffScopeAuthorizationPort? scopeAuth = null)
        {
            _examService = examService;
            _scopeAuth = scopeAuth;
        }

        private async Task<(Exam? Exam, IActionResult? Error)> LoadOwnedExamAsync(string examId)
        {
            var exam = await _examService.GetExamByIdAsync(examId);
            if (exam == null) return (null, NotFound(new { message = "Exam not found" }));
            if (!await ExamAuthorizationHelper.CanManageExamAsync(User, exam, _scopeAuth)) return (null, Forbid());
            return (exam, null);
        }

        [HttpGet]
        public async Task<IActionResult> GetVersions(string examId)
        {
            var (_, authError) = await LoadOwnedExamAsync(examId);
            if (authError != null) return authError;

            var versions = await _examService.GetExamVersionsAsync(examId);
            return Ok(new { versions });
        }

        [HttpGet("{versionId}")]
        public async Task<IActionResult> GetVersionById(string examId, string versionId)
        {
            var (_, authError) = await LoadOwnedExamAsync(examId);
            if (authError != null) return authError;

            var version = await _examService.GetVersionAsync(examId, versionId);
            return version != null ? Ok(new { versionId = version.Version, data = version }) : NotFound(new { message = "Version not found" });
        }

        [HttpPost]
        public async Task<IActionResult> CreateNewVersion(string examId)
        {
            var (_, authError) = await LoadOwnedExamAsync(examId);
            if (authError != null) return authError;

            var userId = ExamAuthorizationHelper.GetUserId(User) ?? "SYSTEM";
            var newExamId = await _examService.CreateNewVersionAsync(examId, userId);
            if (newExamId == null) return NotFound(new { message = "Exam not found" });

            var created = await _examService.GetExamByIdAsync(newExamId);
            return Ok(new { message = "New version drafted", versionId = created?.Version ?? "1.1", newExamId });
        }

        [HttpPost("{versionId}/publish")]
        public async Task<IActionResult> PublishVersion(string examId, string versionId)
        {
            var (_, authError) = await LoadOwnedExamAsync(examId);
            if (authError != null) return authError;

            var success = await _examService.PublishVersionAsync(examId, versionId);
            return success ? Ok(new { message = $"Version {versionId} published as active" }) : NotFound(new { message = "Exam or version not found" });
        }

        [HttpPost("{versionId}/restore")]
        public async Task<IActionResult> RestoreVersion(string examId, string versionId)
        {
            var (_, authError) = await LoadOwnedExamAsync(examId);
            if (authError != null) return authError;

            var success = await _examService.RestoreVersionAsync(examId, versionId);
            return success ? Ok(new { message = $"Rolled back to version {versionId}" }) : NotFound(new { message = "Exam or version not found" });
        }
    }
}
