using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PlatformEngagementService.Models;
using PlatformEngagementService.Services;

namespace PlatformEngagementService.Controllers.V1;

[ApiVersion("1.0")]
[ApiController]
[Route("api/v{version:apiVersion}/study")]
[Authorize]
public sealed class StudyController : ControllerBase
{
    private readonly StudyTrackingService _study;

    public StudyController(StudyTrackingService study)
    {
        _study = study;
    }

    private string? GetUserId() =>
        User.FindFirst("userId")?.Value
        ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;

    [HttpGet("dashboard")]
    public async Task<IActionResult> GetDashboard([FromQuery] int days = 30, CancellationToken ct = default)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();
        var dashboard = await _study.GetStudentDashboardAsync(userId, days, ct);
        return Ok(new { success = true, data = dashboard });
    }

    [HttpPut("goals")]
    public async Task<IActionResult> UpdateGoals([FromBody] UpdateStudyGoalsRequest request, CancellationToken ct = default)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var (valid, goals) = await _study.UpdateGoalsAsync(userId, request, ct);
        if (!valid) return BadRequest(new { success = false, message = $"Unknown timezone '{request.TimeZoneId}'." });
        return Ok(new { success = true, goals });
    }

    [HttpPost("sessions/start")]
    public async Task<IActionResult> StartSession([FromBody] StartStudySessionRequest? request = null, CancellationToken ct = default)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var session = await _study.StartSessionAsync(userId, request ?? new StartStudySessionRequest(), ct);
        return Ok(new { success = true, session });
    }

    [HttpPost("sessions/{sessionId:guid}/heartbeat")]
    public async Task<IActionResult> Heartbeat(
        Guid sessionId,
        [FromBody] StudyHeartbeatRequest? request = null,
        CancellationToken ct = default)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var (found, forbidden, res) = await _study.HeartbeatSessionAsync(userId, sessionId, request ?? new StudyHeartbeatRequest(), ct);
        if (!found) return NotFound(new { success = false, message = "Study session not found." });
        if (forbidden) return Forbid();
        return Ok(new { success = true, data = res });
    }

    [HttpPost("sessions/{sessionId:guid}/end")]
    public async Task<IActionResult> EndSession(
        Guid sessionId,
        [FromQuery] int elapsedSeconds = 0,
        CancellationToken ct = default)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var (found, forbidden, res) = await _study.EndSessionAsync(userId, sessionId, elapsedSeconds, ct);
        if (!found) return NotFound(new { success = false, message = "Study session not found." });
        if (forbidden) return Forbid();
        return Ok(new { success = true, data = res });
    }

    [HttpPost("events/record")]
    public async Task<IActionResult> RecordActivity(
        [FromBody] RecordStudyActivityRequest request,
        CancellationToken ct = default)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var (accepted, duplicate, pts) = await _study.RecordManualOrClientActivityAsync(userId, request, ct);
        if (!accepted)
            return BadRequest(new { success = false, duplicate = false, pointsAwarded = 0, message = "This activity type is verified server-side only." });
        return Ok(new { success = true, duplicate, pointsAwarded = pts });
    }

    [HttpGet("course-progress/{courseId}")]
    public async Task<IActionResult> GetCourseProgress(string courseId, CancellationToken ct = default)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var progress = await _study.GetCourseProgressForStudentAsync(userId, courseId, ct);
        return Ok(new { success = true, data = progress });
    }

    [HttpPost("course-progress/{courseId}")]
    public async Task<IActionResult> UpdateCourseProgress(
        string courseId,
        [FromBody] UpdateCourseItemProgressRequest request,
        CancellationToken ct = default)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var progress = await _study.UpdateCourseItemProgressAsync(userId, courseId, request, ct);
        return Ok(new { success = true, data = progress });
    }
}
