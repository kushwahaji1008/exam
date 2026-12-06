using System.Security.Claims;
using ExamPlatform.BuildingBlocks.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ResultService.Models;
using ResultService.Services;

namespace ResultService.Controllers
{
    [ApiVersion("1.0")]
    [ApiController]
    [Route("api/v{version:apiVersion}/results")]
    [Authorize]
    public class ResultsController : ControllerBase
    {
        private readonly EvaluationService _evalService;
        private readonly IStaffScopeAuthorizationPort? _scopeAuth;

        public ResultsController(
            EvaluationService evalService,
            IStaffScopeAuthorizationPort? scopeAuth = null)
        {
            _evalService = evalService;
            _scopeAuth = scopeAuth;
        }

        private string? GetUserId() => User.FindFirst("userId")?.Value;
        private string? GetUserRole() => User.FindFirst(ClaimTypes.Role)?.Value ?? User.FindFirst("role")?.Value;
        private bool IsStaff() => User.IsInRole("Teacher") || User.IsInRole("Admin") || User.IsInRole("SuperAdmin");

        private async Task<IActionResult?> AuthorizeStaffExamAsync(string examId)
        {
            if (_scopeAuth == null || User.IsInRole("SuperAdmin")) return null;
            return await _scopeAuth.CanAccessExamAsync(examId, GetUserId(), GetUserRole())
                ? null
                : Forbid();
        }

        // ==========================================
        // 1. CORE & LIFECYCLE
        // ==========================================
        [HttpGet]
        public async Task<IActionResult> GetAllResults()
        {
            if (IsStaff())
            {
                var all = await _evalService.GetAllResultsAsync();
                if (_scopeAuth != null && !User.IsInRole("SuperAdmin"))
                {
                    var uid = GetUserId();
                    var role = GetUserRole();
                    var cache = new Dictionary<string, bool>(StringComparer.Ordinal);
                    var scoped = new List<ExamResult>();
                    foreach (var r in all)
                    {
                        if (!cache.TryGetValue(r.ExamId, out var ok))
                        {
                            ok = await _scopeAuth.CanAccessExamAsync(r.ExamId, uid, role);
                            cache[r.ExamId] = ok;
                        }
                        if (ok) scoped.Add(r);
                    }
                    all = scoped;
                }
                return Ok(all);
            }

            var userId = GetUserId();
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var ownResults = await _evalService.GetResultsByUserAsync(userId);
            return Ok(ownResults.Where(r => r.Status == ResultStatus.Published).ToList());
        }

        [HttpGet("{resultId}")]
        public async Task<IActionResult> GetResult(string resultId)
        {
            var result = await _evalService.GetResultByIdAsync(resultId);
            if (result == null) return NotFound(new { message = "Result not found" });
            if (IsStaff())
            {
                var scopeErr = await AuthorizeStaffExamAsync(result.ExamId);
                if (scopeErr != null) return scopeErr;
            }
            else if (result.UserId != GetUserId()) return Forbid();
            if (!IsStaff() && result.Status != ResultStatus.Published)
                return StatusCode(StatusCodes.Status403Forbidden, new { message = "Result has not been published yet." });

            return Ok(result);
        }

        [HttpPost("evaluate/{attemptId}")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin,System")]
        public async Task<IActionResult> EvaluateAttempt(string attemptId, [FromQuery] bool recalculate = false)
        {
            var evaluated = await _evalService.EvaluateAttemptAsync(attemptId, recalculate);
            if (evaluated != null && !User.IsInRole("System") && !User.IsInRole("SuperAdmin"))
            {
                var scopeErr = await AuthorizeStaffExamAsync(evaluated.ExamId);
                if (scopeErr != null) return scopeErr;
            }
            return evaluated != null ? Ok(evaluated) : NotFound(new { message = "Attempt could not be evaluated or was not found." });
        }

        private async Task<IActionResult> TransitionResultStatusAsync(string resultId, ResultStatus targetStatus)
        {
            var existing = await _evalService.GetResultByIdAsync(resultId);
            if (existing == null) return NotFound(new { success = false, message = "Result not found." });

            if (!User.IsInRole("System"))
            {
                var scopeErr = await AuthorizeStaffExamAsync(existing.ExamId);
                if (scopeErr != null) return scopeErr;
            }

            var success = await _evalService.ChangeStatusAsync(resultId, targetStatus);
            return success
                ? Ok(new { success = true })
                : BadRequest(new { success = false, message = $"Cannot transition result from {existing.Status} to {targetStatus}." });
        }

        [HttpPost("{resultId}/calculate")]
        [HttpPost("{resultId}/recalculate")]
        [Authorize(Roles = "Admin,SuperAdmin,Teacher,System")]
        public Task<IActionResult> CalculateResult(string resultId) =>
            TransitionResultStatusAsync(resultId, ResultStatus.Calculated);

        [HttpPost("{resultId}/finalize")]
        [Authorize(Roles = "Admin,SuperAdmin,Teacher")]
        public Task<IActionResult> FinalizeResult(string resultId) =>
            TransitionResultStatusAsync(resultId, ResultStatus.Finalized);

        [HttpPost("{resultId}/unfinalize")]
        [Authorize(Roles = "Admin,SuperAdmin,Teacher")]
        public Task<IActionResult> UnfinalizeResult(string resultId) =>
            TransitionResultStatusAsync(resultId, ResultStatus.Calculated);

        [HttpPost("{resultId}/publish")]
        [Authorize(Roles = "Admin,SuperAdmin,Teacher")]
        public Task<IActionResult> PublishResult(string resultId) =>
            TransitionResultStatusAsync(resultId, ResultStatus.Published);

        [HttpPost("{resultId}/unpublish")]
        [Authorize(Roles = "Admin,SuperAdmin,Teacher")]
        public Task<IActionResult> UnpublishResult(string resultId) =>
            TransitionResultStatusAsync(resultId, ResultStatus.Finalized);

        [HttpPost("bulk-publish")]
        [Authorize(Roles = "Admin,SuperAdmin,Teacher")]
        public async Task<IActionResult> BulkPublish([FromBody] BulkPublishRequest request)
        {
            if (request?.ResultIds == null || request.ResultIds.Count == 0)
                return BadRequest(new { success = false, message = "At least one resultId is required." });

            if (_scopeAuth != null && !User.IsInRole("SuperAdmin"))
            {
                foreach (var rid in request.ResultIds)
                {
                    var res = await _evalService.GetResultByIdAsync(rid);
                    if (res != null && !await _scopeAuth.CanAccessExamAsync(res.ExamId, GetUserId(), GetUserRole()))
                        return Forbid();
                }
            }

            var success = await _evalService.BulkPublishAsync(request.ResultIds);
            return success
                ? Ok(new { success = true })
                : BadRequest(new { success = false, message = "No eligible results were ready for publication." });
        }

        // ==========================================
        // 2. MANUAL GRADING
        // ==========================================
        [HttpGet("{resultId}/manual-grading")]
        [Authorize(Roles = "Admin,SuperAdmin,Teacher")]
        public async Task<IActionResult> GetManualGradingNeeds(string resultId)
        {
            var result = await _evalService.GetResultByIdAsync(resultId);
            if (result == null) return NotFound();
            var scopeErr = await AuthorizeStaffExamAsync(result.ExamId);
            if (scopeErr != null) return scopeErr;
            return Ok(result.Breakdown.Where(q => q.NeedsManualGrading));
        }

        [HttpPost("{resultId}/grade")]
        [Authorize(Roles = "Admin,SuperAdmin,Teacher")]
        public async Task<IActionResult> GradeEntireExam(string resultId)
        {
            var existing = await _evalService.GetResultByIdAsync(resultId);
            if (existing == null) return NotFound(new { message = "Result not found" });
            var scopeErr = await AuthorizeStaffExamAsync(existing.ExamId);
            if (scopeErr != null) return scopeErr;

            var success = await _evalService.FinalizeManualReviewAsync(resultId);
            return success
                ? Ok(new { message = "Full manual review submitted" })
                : BadRequest(new { message = "Result still has questions awaiting manual grading." });
        }

        [HttpPut("{resultId}/questions/{questionId}/grade")]
        [Authorize(Roles = "Admin,SuperAdmin,Teacher")]
        public async Task<IActionResult> GradeQuestion(string resultId, string questionId, [FromBody] GradeQuestionRequest req)
        {
            var userId = GetUserId();
            if (string.IsNullOrEmpty(userId)) return Forbid();
            var existing = await _evalService.GetResultByIdAsync(resultId);
            if (existing == null) return NotFound(new { success = false, message = "Result not found." });
            var scopeErr = await AuthorizeStaffExamAsync(existing.ExamId);
            if (scopeErr != null) return scopeErr;

            var success = await _evalService.GradeQuestionAsync(resultId, questionId, req.Score, userId);
            return success
                ? Ok(new { success = true })
                : NotFound(new { success = false, message = "Result or question not found." });
        }

        [HttpPost("{resultId}/questions/{questionId}/override")]
        [Authorize(Roles = "Admin,SuperAdmin,Teacher")]
        public async Task<IActionResult> OverrideQuestionGrade(string resultId, string questionId, [FromBody] OverrideGradeRequest req)
        {
            var userId = GetUserId();
            if (string.IsNullOrEmpty(userId)) return Forbid();
            var existing = await _evalService.GetResultByIdAsync(resultId);
            if (existing == null) return NotFound(new { success = false, message = "Result not found." });
            var scopeErr = await AuthorizeStaffExamAsync(existing.ExamId);
            if (scopeErr != null) return scopeErr;

            var success = await _evalService.GradeQuestionAsync(resultId, questionId, req.NewScore, userId, req.Reason);
            return success
                ? Ok(new { success = true })
                : NotFound(new { success = false, message = "Result or question not found." });
        }

        // ==========================================
        // 3. REPORTS & EXPORTS
        // ==========================================
        [HttpGet("{resultId}/report")]
        public async Task<IActionResult> GetFullReport(string resultId)
        {
            var result = await _evalService.GetResultByIdAsync(resultId);
            if (result == null) return NotFound(new { message = "Result not found" });
            if (IsStaff())
            {
                var scopeErr = await AuthorizeStaffExamAsync(result.ExamId);
                if (scopeErr != null) return scopeErr;
            }
            else if (result.UserId != GetUserId()) return Forbid();
            if (!IsStaff() && result.Status != ResultStatus.Published)
                return StatusCode(StatusCodes.Status403Forbidden, new { message = "Result has not been published yet." });

            var pdfBytes = _evalService.GenerateResultReportPdf(result);
            return File(pdfBytes, "application/pdf", $"ResultReport_{resultId}.pdf");
        }

        [HttpGet("{resultId}/response-sheet")]
        public async Task<IActionResult> GetResponseSheet(string resultId)
        {
            var result = await _evalService.GetResultByIdAsync(resultId);
            if (result == null) return NotFound(new { message = "Result not found" });
            if (IsStaff())
            {
                var scopeErr = await AuthorizeStaffExamAsync(result.ExamId);
                if (scopeErr != null) return scopeErr;
            }
            else if (result.UserId != GetUserId()) return Forbid();
            if (!IsStaff() && result.Status != ResultStatus.Published)
                return StatusCode(StatusCodes.Status403Forbidden, new { message = "Response sheet is only available after the result is officially declared." });

            var sheet = await _evalService.GetResponseSheetAsync(resultId);
            return sheet == null ? NotFound(new { message = "Response sheet data unavailable." }) : Ok(sheet);
        }

        [HttpGet("{resultId}/response-sheet/pdf")]
        public async Task<IActionResult> DownloadResponseSheetPdf(
            string resultId,
            [FromQuery] bool includeExplanations = true)
        {
            var result = await _evalService.GetResultByIdAsync(resultId);
            if (result == null) return NotFound(new { message = "Result not found" });
            if (IsStaff())
            {
                var scopeErr = await AuthorizeStaffExamAsync(result.ExamId);
                if (scopeErr != null) return scopeErr;
            }
            else if (result.UserId != GetUserId()) return Forbid();
            if (!IsStaff() && result.Status != ResultStatus.Published)
                return StatusCode(StatusCodes.Status403Forbidden, new { message = "Response sheet PDF download is available only after official result declaration." });

            var pdfBytes = await _evalService.GenerateResponseSheetPdfAsync(resultId, GetUserId() ?? result.UserId, includeExplanations);
            if (pdfBytes == null)
                return NotFound(new { message = "Response sheet PDF could not be generated." });

            Response.Headers.ContentDisposition = $"attachment; filename=\"ResponseSheet_{result.ExamId}_{result.UserId}.pdf\"";
            return File(pdfBytes, "application/pdf", $"ResponseSheet_{result.ExamId}_{result.UserId}.pdf");
        }

        [HttpGet("{resultId}/breakdown")]
        public async Task<IActionResult> GetBreakdown(string resultId)
        {
            var result = await _evalService.GetResultByIdAsync(resultId);
            if (result == null) return NotFound(new { message = "Result not found" });
            if (IsStaff())
            {
                var scopeErr = await AuthorizeStaffExamAsync(result.ExamId);
                if (scopeErr != null) return scopeErr;
            }
            else if (result.UserId != GetUserId()) return Forbid();
            if (!IsStaff() && result.Status != ResultStatus.Published)
                return StatusCode(StatusCodes.Status403Forbidden, new { message = "Result has not been published yet." });

            return Ok(new
            {
                resultId = result.Id,
                examId = result.ExamId,
                isAwaitingAnswerKey = result.IsAwaitingAnswerKey,
                totalQuestions = result.Breakdown.Count,
                correctCount = result.Breakdown.Count(b => b.IsCorrect),
                incorrectCount = result.Breakdown.Count(b => !b.IsCorrect && !b.NeedsManualGrading),
                pendingManualCount = result.Breakdown.Count(b => b.NeedsManualGrading),
                totalScore = result.TotalScore,
                maxScore = result.MaxScore,
                percentage = Math.Round(result.Percentage, 2),
                sections = result.SectionBreakdown,
                questions = result.Breakdown
            });
        }

        [HttpGet("{resultId}/rank")]
        public async Task<IActionResult> GetStudentRank(string resultId)
        {
            var result = await _evalService.GetResultByIdAsync(resultId);
            if (result == null) return NotFound(new { message = "Result not found" });
            if (IsStaff())
            {
                var scopeErr = await AuthorizeStaffExamAsync(result.ExamId);
                if (scopeErr != null) return scopeErr;
            }
            else if (result.UserId != GetUserId()) return Forbid();
            if (!IsStaff() && result.Status != ResultStatus.Published)
                return StatusCode(StatusCodes.Status403Forbidden, new { message = "Result has not been published yet." });

            var stats = await _evalService.GetStudentRankAsync(resultId);
            if (stats == null) return NotFound();

            return Ok(new
            {
                rank = stats.Value.Rank,
                totalStudents = stats.Value.TotalStudents,
                percentile = stats.Value.Percentile
            });
        }

        [HttpPost("export")]
        [HttpPost("export/csv")]
        [Authorize(Roles = "Admin,SuperAdmin,Teacher")]
        public async Task<IActionResult> ExportCsv([FromBody] ExportFilterRequest req)
        {
            if (!string.IsNullOrWhiteSpace(req?.ExamId))
            {
                var scopeErr = await AuthorizeStaffExamAsync(req.ExamId);
                if (scopeErr != null) return scopeErr;
            }
            var filtered = await QueryScopedExportResultsAsync(req ?? new ExportFilterRequest());
            var fileBytes = EvaluationService.FormatResultsCsv(filtered);
            return File(fileBytes, "text/csv", $"results_{DateTime.UtcNow:yyyyMMddHHmmss}.csv");
        }

        private async Task<List<ExamResult>> QueryScopedExportResultsAsync(ExportFilterRequest req)
        {
            var results = await _evalService.QueryFilteredResultsAsync(req);
            if (_scopeAuth == null || User.IsInRole("SuperAdmin"))
                return results;

            var uid = GetUserId();
            var role = GetUserRole();
            var cache = new Dictionary<string, bool>(StringComparer.Ordinal);
            var scoped = new List<ExamResult>();
            foreach (var r in results)
            {
                if (!cache.TryGetValue(r.ExamId, out var ok))
                {
                    ok = await _scopeAuth.CanAccessExamAsync(r.ExamId, uid, role);
                    cache[r.ExamId] = ok;
                }
                if (ok) scoped.Add(r);
            }
            return scoped;
        }

        [HttpPost("export/excel")]
        [Authorize(Roles = "Admin,SuperAdmin,Teacher")]
        public async Task<IActionResult> ExportExcel([FromBody] ExportFilterRequest req)
        {
            if (!string.IsNullOrWhiteSpace(req?.ExamId))
            {
                var scopeErr = await AuthorizeStaffExamAsync(req.ExamId);
                if (scopeErr != null) return scopeErr;
            }
            var csvBytes = EvaluationService.FormatResultsCsv(await QueryScopedExportResultsAsync(req ?? new ExportFilterRequest()));
            // Prefix UTF-8 BOM for clean Microsoft Excel compatibility
            var bom = new byte[] { 0xEF, 0xBB, 0xBF };
            var payload = new byte[bom.Length + csvBytes.Length];
            Buffer.BlockCopy(bom, 0, payload, 0, bom.Length);
            Buffer.BlockCopy(csvBytes, 0, payload, bom.Length, csvBytes.Length);
            return File(payload, "text/csv", $"results_excel_{DateTime.UtcNow:yyyyMMddHHmmss}.csv");
        }

        [HttpPost("export/pdf")]
        [Authorize(Roles = "Admin,SuperAdmin,Teacher")]
        public async Task<IActionResult> ExportPdf([FromBody] ExportFilterRequest req)
        {
            if (!string.IsNullOrWhiteSpace(req?.ExamId))
            {
                var scopeErr = await AuthorizeStaffExamAsync(req.ExamId);
                if (scopeErr != null) return scopeErr;
            }
            var pdfBytes = EvaluationService.FormatResultsPdf(await QueryScopedExportResultsAsync(req ?? new ExportFilterRequest()), req?.ExamId);
            return File(pdfBytes, "application/pdf", $"results_report_{DateTime.UtcNow:yyyyMMddHHmmss}.pdf");
        }
    }
}
