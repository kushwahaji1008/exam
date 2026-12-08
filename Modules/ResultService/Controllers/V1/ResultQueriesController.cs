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
    [Route("api/v{version:apiVersion}/queries")]
    [Authorize]
    public class ResultQueriesController : ControllerBase
    {
        private readonly EvaluationService _evalService;
        private readonly IStaffScopeAuthorizationPort? _scopeAuth;

        public ResultQueriesController(EvaluationService evalService, IStaffScopeAuthorizationPort? scopeAuth = null)
        {
            _evalService = evalService;
            _scopeAuth = scopeAuth;
        }

        private string? GetUserId() => User.FindFirst("userId")?.Value ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        private string? GetUserRole() => User.FindFirst(ClaimTypes.Role)?.Value ?? User.FindFirst("role")?.Value;
        private bool IsStaff() => User.IsInRole("Teacher") || User.IsInRole("Admin") || User.IsInRole("SuperAdmin");

        private async Task<bool> CanViewUnpublishedExamAsync(string examId)
        {
            if (!IsStaff()) return false;
            if (_scopeAuth == null || User.IsInRole("SuperAdmin")) return true;
            return await _scopeAuth.CanAccessExamAsync(examId, GetUserId(), GetUserRole());
        }

        [HttpGet("users/{userId}/results")]
        public async Task<IActionResult> GetUserResults(string userId)
        {
            var callerId = GetUserId();
            if (!IsStaff() && callerId != userId) return Forbid();
            if (IsStaff() && callerId != userId && !User.IsInRole("SuperAdmin") && _scopeAuth != null)
            {
                if (!await _scopeAuth.CanAccessTargetUserAsync(userId, callerId, GetUserRole(), HttpContext.RequestAborted))
                    return Forbid();
            }

            var results = await _evalService.GetResultsByUserAsync(userId);
            if (!IsStaff())
            {
                results = results.Where(r => r.Status == ResultStatus.Published).ToList();
            }
            else if (!User.IsInRole("SuperAdmin") && _scopeAuth != null && callerId != userId)
            {
                var allowedExamCache = new Dictionary<string, bool>(StringComparer.Ordinal);
                var filtered = new List<ExamResult>(results.Count);
                foreach (var r in results)
                {
                    if (!allowedExamCache.TryGetValue(r.ExamId, out var allowed))
                    {
                        allowed = await _scopeAuth.CanAccessExamAsync(r.ExamId, callerId, GetUserRole(), HttpContext.RequestAborted);
                        allowedExamCache[r.ExamId] = allowed;
                    }
                    if (allowed) filtered.Add(r);
                }
                results = filtered;
            }
            return Ok(results);
        }

        [HttpGet("users/{userId}/certificates")]
        public async Task<IActionResult> GetUserCertificates(string userId)
        {
            var callerId = GetUserId();
            if (!IsStaff() && callerId != userId) return Forbid();
            if (IsStaff() && callerId != userId && !User.IsInRole("SuperAdmin") && _scopeAuth != null)
            {
                if (!await _scopeAuth.CanAccessTargetUserAsync(userId, callerId, GetUserRole(), HttpContext.RequestAborted))
                    return Forbid();
            }

            var certs = await _evalService.GetCertificatesByUserAsync(userId);
            if (IsStaff() && !User.IsInRole("SuperAdmin") && _scopeAuth != null && callerId != userId)
            {
                var allowedExamCache = new Dictionary<string, bool>(StringComparer.Ordinal);
                var filtered = new List<Certificate>(certs.Count);
                foreach (var c in certs)
                {
                    if (!allowedExamCache.TryGetValue(c.ExamId, out var allowed))
                    {
                        allowed = await _scopeAuth.CanAccessExamAsync(c.ExamId, callerId, GetUserRole(), HttpContext.RequestAborted);
                        allowedExamCache[c.ExamId] = allowed;
                    }
                    if (allowed) filtered.Add(c);
                }
                certs = filtered;
            }
            return Ok(certs);
        }

        [HttpGet("exams/{examId}/results")]
        [Authorize(Roles = "Admin,SuperAdmin,Teacher")]
        public async Task<IActionResult> GetExamResults(string examId)
        {
            if (!await CanViewUnpublishedExamAsync(examId)) return Forbid();
            return Ok(await _evalService.GetResultsByExamAsync(examId));
        }

        [HttpGet("my-ranks")]
        public async Task<IActionResult> GetMyRanks()
        {
            var userId = GetUserId();
            if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

            var overview = await _evalService.GetMyRanksOverviewAsync(userId);
            return Ok(overview);
        }

        [HttpGet("exams/{examId}/ranking")]
        public async Task<IActionResult> GetExamRanking(string examId)
        {
            var ranks = await _evalService.GetExamLeaderboardAsync(examId, 50, includeUnpublished: await CanViewUnpublishedExamAsync(examId));
            return Ok(new { ranks });
        }

        [HttpGet("exams/{examId}/leaderboard")]
        public async Task<IActionResult> GetExamLeaderboard(string examId, [FromQuery] int top = 15)
        {
            var safeTop = Math.Clamp(top, 1, 50);
            var data = await _evalService.GetExamLeaderboardWithMyRankAsync(
                examId,
                GetUserId(),
                safeTop,
                includeUnpublished: await CanViewUnpublishedExamAsync(examId));
            return Ok(new
            {
                examId = data.ExamId,
                examTitle = data.ExamTitle,
                examThumbnailUrl = data.ExamThumbnailUrl,
                totalParticipants = data.TotalParticipants,
                leaderboard = data.Leaderboard,
                myRank = data.MyRank
            });
        }

        [HttpGet("attempts/{attemptId}/result")]
        public async Task<IActionResult> GetAttemptResult(string attemptId)
        {
            var result = await _evalService.GetResultByAttemptAsync(attemptId);
            if (result == null) return NotFound(new { message = "Result not found for this attempt" });
            if (!IsStaff() && result.UserId != GetUserId()) return Forbid();
            if (IsStaff() && result.UserId != GetUserId() && !await CanViewUnpublishedExamAsync(result.ExamId))
                return Forbid();
            if (!IsStaff() && result.Status != ResultStatus.Published)
                return StatusCode(StatusCodes.Status403Forbidden, new { message = "Result has not been published yet." });
            return Ok(result);
        }
    }
}
