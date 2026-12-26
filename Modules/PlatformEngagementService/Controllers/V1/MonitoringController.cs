using System.Security.Claims;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PlatformEngagementService.Models;
using PlatformEngagementService.Services;

namespace PlatformEngagementService.Controllers.V1;

[ApiVersion("1.0")]
[ApiController]
[Route("api/v{version:apiVersion}")]
[Authorize]
public sealed class MonitoringController : ControllerBase
{
    private readonly PresenceAndMonitoringService _monitoring;
    private readonly LeaderboardAndPointsService _leaderboard;

    public MonitoringController(
        PresenceAndMonitoringService monitoring,
        LeaderboardAndPointsService leaderboard)
    {
        _monitoring = monitoring;
        _leaderboard = leaderboard;
    }

    private string? GetUserId() =>
        User.FindFirst("userId")?.Value
        ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;

    private string GetUserRole() =>
        User.FindFirst(ClaimTypes.Role)?.Value
        ?? User.FindFirst("role")?.Value
        ?? "Student";

    [HttpPost("presence/heartbeat")]
    public async Task<IActionResult> RecordHeartbeat(
        [FromBody] PresenceHeartbeatRequest? request = null,
        CancellationToken ct = default)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        var status = await _monitoring.RecordHeartbeatAsync(
            userId,
            GetUserRole(),
            request ?? new PresenceHeartbeatRequest(),
            ip,
            connectionDelta: 0,
            ct);
        return Ok(new { success = true, status });
    }

    [HttpGet("monitoring/live")]
    [RequirePermission(PlatformPermissions.MonitoringUsersView)]
    public async Task<IActionResult> GetLiveMonitoring(
        [FromQuery] string? courseId = null,
        [FromQuery] string? seriesId = null,
        [FromQuery] DateTime? fromUtc = null,
        [FromQuery] DateTime? toUtc = null,
        CancellationToken ct = default)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var data = await _monitoring.GetLiveMonitoringDashboardAsync(
            userId, GetUserRole(), courseId, seriesId, fromUtc, toUtc, ct);
        return Ok(new { success = true, data });
    }

    [HttpGet("monitoring/teachers")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<IActionResult> GetTeachersMonitoring(CancellationToken ct = default)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var data = await _monitoring.GetTeachersMonitoringAsync(userId, GetUserRole(), ct);
        return Ok(new { success = true, data });
    }

    [HttpGet("monitoring/courses")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> GetCoursesAnalytics([FromQuery] string? search = null, CancellationToken ct = default)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var data = await _monitoring.GetCoursesAnalyticsAsync(userId, GetUserRole(), search, ct);
        return Ok(new { success = true, data });
    }

    [HttpGet("monitoring/courses/{courseId}/students")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> GetCourseStudentsDrilldown(string courseId, CancellationToken ct = default)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var (found, forbidden, data) = await _monitoring.GetCourseStudentsDrilldownAsync(userId, GetUserRole(), courseId, ct);
        if (!found) return NotFound(new { success = false, message = "Course not found." });
        if (forbidden) return Forbid();
        return Ok(new { success = true, data });
    }

    [HttpGet("monitoring/exam-series")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> GetExamSeriesAnalytics([FromQuery] string? search = null, CancellationToken ct = default)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var data = await _monitoring.GetExamSeriesAnalyticsAsync(userId, GetUserRole(), search, ct);
        return Ok(new { success = true, data });
    }

    [HttpGet("monitoring/exam-series/{seriesId}/students")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> GetExamSeriesStudentsDrilldown(string seriesId, CancellationToken ct = default)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var (found, forbidden, data) = await _monitoring.GetExamSeriesStudentsDrilldownAsync(userId, GetUserRole(), seriesId, ct);
        if (!found) return NotFound(new { success = false, message = "Exam Series not found." });
        if (forbidden) return Forbid();
        return Ok(new { success = true, data });
    }

    [HttpGet("super-admin/system-overview")]
    [Authorize(Roles = "SuperAdmin")]
    public async Task<IActionResult> GetSuperAdminSystemOverview(CancellationToken ct = default)
    {
        var data = await _monitoring.GetSuperAdminSystemOverviewAsync(ct);
        return Ok(new { success = true, data });
    }

    [HttpGet("super-admin/database-health")]
    [Authorize(Roles = "SuperAdmin")]
    public async Task<IActionResult> GetSuperAdminDatabaseHealth(CancellationToken ct = default)
    {
        var data = await _monitoring.GetSuperAdminDatabaseHealthAsync(ct);
        return Ok(new { success = true, data });
    }

    [HttpGet("super-admin/point-rules")]
    [Authorize(Roles = "SuperAdmin")]
    public async Task<IActionResult> GetSuperAdminPointRules(CancellationToken ct = default)
    {
        var rules = await _leaderboard.GetPointRulesAsync(ct);
        return Ok(new { success = true, rules });
    }

    [HttpPut("super-admin/point-rules/{ruleKey}")]
    [Authorize(Roles = "SuperAdmin")]
    public async Task<IActionResult> UpdateSuperAdminPointRule(
        string ruleKey,
        [FromBody] UpdatePointRuleRequest request,
        CancellationToken ct = default)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var (found, rule) = await _leaderboard.UpdatePointRuleAsync(ruleKey, request, ct);
        return found ? Ok(new { success = true, rule }) : NotFound(new { success = false, message = "Point rule not found." });
    }
}
