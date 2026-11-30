using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ProctoringService.Models;
using ProctoringService.Services;

namespace ProctoringService.Controllers
{
    [ApiVersion("1.0")]
    [ApiController]
    [Route("api/v{version:apiVersion}/proctoring")]
    public class ProctoringController : ControllerBase
    {
        private readonly ProctoringManagementService _proctoringService;
        private readonly ILogger<ProctoringController> _logger;

        public ProctoringController(
            ProctoringManagementService proctoringService,
            ILogger<ProctoringController> logger)
        {
            _proctoringService = proctoringService;
            _logger = logger;
        }

        private string? GetUserId() => User.FindFirst("userId")?.Value;
        private bool IsStaff() => User.IsInRole("Teacher") || User.IsInRole("Admin") || User.IsInRole("SuperAdmin");

        [HttpPost("start")]
        [Authorize]
        public async Task<IActionResult> StartProctoring([FromBody] StartProctoringRequest request)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);
            var userId = GetUserId();
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var (success, statusCode, message, session) = await _proctoringService.TryStartSessionAsync(
                request.AttemptId,
                request.ExamId,
                userId,
                skipOwnershipCheck: IsStaff());

            if (!success || session == null)
            {
                return statusCode switch
                {
                    403 => StatusCode(StatusCodes.Status403Forbidden, new { message }),
                    404 => NotFound(new { message }),
                    _ => BadRequest(new { message })
                };
            }

            return Ok(new { message = "Proctoring session started", session });
        }

        [HttpGet("session/{sessionId}")]
        [Authorize]
        public async Task<IActionResult> GetSession(string sessionId)
        {
            var userId = GetUserId();
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var session = await _proctoringService.GetSessionAsync(sessionId, userId);
            if (session == null) return NotFound(new { message = "Session not found" });
            if (!IsStaff() && session.StudentId != userId) return Forbid();

            return Ok(session);
        }

        [HttpGet("session/{sessionId}/violations")]
        [Authorize]
        public async Task<IActionResult> GetSessionViolations(string sessionId, [FromQuery] int page = 1, [FromQuery] int pageSize = 50)
        {
            var userId = GetUserId();
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var session = await _proctoringService.GetSessionAsync(sessionId);
            if (session == null) return NotFound(new { message = "Session not found" });
            if (!IsStaff() && session.StudentId != userId) return Forbid();

            var (items, totalCount) = await _proctoringService.GetSessionViolationsAsync(sessionId, page, pageSize);
            return Ok(new { items, totalCount, page = Math.Max(1, page), pageSize = Math.Clamp(pageSize, 1, 200) });
        }

        [HttpGet("session/{sessionId}/snapshots")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> GetSessionSnapshots(string sessionId, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
        {
            var userId = GetUserId();
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var session = await _proctoringService.GetSessionAsync(sessionId);
            if (session == null) return NotFound(new { message = "Session not found" });

            var (items, totalCount) = await _proctoringService.GetSessionSnapshotsAsync(sessionId, page, pageSize, userId);
            return Ok(new { items, totalCount, page = Math.Max(1, page), pageSize = Math.Clamp(pageSize, 1, 100) });
        }

        [HttpGet("attempt/{attemptId}")]
        [Authorize]
        public async Task<IActionResult> GetSessionByAttempt(string attemptId)
        {
            var userId = GetUserId();
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var session = await _proctoringService.GetActiveSessionByAttemptAsync(attemptId, userId);
            if (session == null) return NotFound(new { message = "No active proctoring session found" });
            if (!IsStaff() && session.StudentId != userId) return Forbid();

            return Ok(session);
        }

        [HttpGet("exam/{examId}/sessions")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> GetExamSessions(string examId, [FromQuery] int page = 1, [FromQuery] int pageSize = 100)
        {
            var userId = GetUserId();
            var sessions = await _proctoringService.GetSessionsByExamAsync(examId, page, pageSize, userId);
            return Ok(sessions);
        }

        [HttpPost("violation")]
        [Authorize]
        public async Task<IActionResult> ReportViolation([FromBody] ReportViolationRequest request)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);
            var userId = GetUserId();
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var session = await _proctoringService.GetSessionAsync(request.SessionId);
            if (session == null) return NotFound(new { message = "Session not found" });
            if (!IsStaff() && session.StudentId != userId) return Forbid();

            var violation = new Violation
            {
                Type = request.Type,
                Description = request.Description,
                Severity = request.Severity,
                Timestamp = DateTime.UtcNow
            };

            var success = await _proctoringService.ReportViolationAsync(request.SessionId, violation, request.SnapshotBase64);
            if (!success) return BadRequest(new { message = "Failed to report violation" });

            return Ok(new { message = "Violation reported", violation });
        }

        [HttpPost("snapshot")]
        [Authorize]
        public async Task<IActionResult> SubmitSnapshot([FromBody] SubmitSnapshotRequest request)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);
            var userId = GetUserId();
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var session = await _proctoringService.GetSessionAsync(request.SessionId);
            if (session == null) return NotFound(new { message = "Session not found" });
            if (!IsStaff() && session.StudentId != userId) return Forbid();

            var snapshot = new Snapshot
            {
                ImageBase64 = request.ImageBase64,
                Type = request.Type,
                Timestamp = DateTime.UtcNow
            };

            var success = await _proctoringService.SubmitSnapshotAsync(request.SessionId, snapshot);
            if (!success) return BadRequest(new { message = "Failed to submit snapshot or invalid/oversized image" });

            return Ok(new
            {
                message = "Snapshot submitted",
                snapshotId = snapshot.Id,
                storageUrl = snapshot.StorageUrl,
                analysis = snapshot.Analysis
            });
        }

        [HttpPost("session/{sessionId}/suspend")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> SuspendSession(string sessionId, [FromQuery] string? reason = null)
        {
            var success = await _proctoringService.SuspendSessionAsync(sessionId, reason ?? "Suspended by proctor");
            return success ? Ok(new { message = "Proctoring session suspended" }) : NotFound(new { message = "Session not found" });
        }

        [HttpPost("session/{sessionId}/end")]
        [Authorize]
        public async Task<IActionResult> EndSession(string sessionId)
        {
            var userId = GetUserId();
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var session = await _proctoringService.GetSessionAsync(sessionId);
            if (session == null) return NotFound(new { message = "Session not found" });
            if (!IsStaff() && session.StudentId != userId) return Forbid();

            var success = await _proctoringService.EndSessionAsync(sessionId);
            if (!success) return BadRequest(new { message = "Failed to end session" });

            return Ok(new { message = "Proctoring session ended" });
        }

        [HttpPost("session/{sessionId}/heartbeat")]
        [Authorize]
        public async Task<IActionResult> RecordHeartbeat(
            string sessionId,
            [FromBody] ProctoringHeartbeatRequest? request = null)
        {
            var userId = GetUserId();
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var result = await _proctoringService.RecordHeartbeatAsync(
                sessionId,
                userId,
                IsStaff(),
                request?.TabFocused,
                request?.CameraActive,
                request?.MicActive);

            if (!result.Found) return NotFound(new { message = "Session not found" });
            if (result.Forbidden) return Forbid();

            return Ok(new
            {
                sessionId = result.SessionId,
                status = result.Status,
                lastHeartbeatAt = result.LastHeartbeatAtUtc,
                cachedInRedis = result.CachedInRedis
            });
        }

        [HttpGet("health")]
        public IActionResult Health()
        {
            return Ok(new { status = "healthy", service = "ProctoringService", timestamp = DateTime.UtcNow });
        }
    }
}
