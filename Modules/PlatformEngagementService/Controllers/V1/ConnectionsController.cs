using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PlatformEngagementService.Models;
using PlatformEngagementService.Services;

namespace PlatformEngagementService.Controllers.V1;

[ApiVersion("1.0")]
[ApiController]
[Route("api/v{version:apiVersion}/connections")]
[Authorize]
public sealed class ConnectionsController : ControllerBase
{
    private readonly TeacherConnectionService _connections;

    public ConnectionsController(TeacherConnectionService connections)
    {
        _connections = connections;
    }

    private string? GetUserId() =>
        User.FindFirst("userId")?.Value
        ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;

    private string GetUserRole() =>
        User.FindFirst(ClaimTypes.Role)?.Value
        ?? User.FindFirst("role")?.Value
        ?? string.Empty;

    [HttpGet("admins/search")]
    [Authorize(Roles = "Teacher")]
    public async Task<IActionResult> SearchAdmins([FromQuery] string? search = null, CancellationToken ct = default)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();
        var results = await _connections.SearchAdminsForTeacherAsync(userId, search, ct);
        return Ok(new { success = true, candidates = results });
    }

    [HttpGet("teachers/search")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<IActionResult> SearchTeachers([FromQuery] string? search = null, CancellationToken ct = default)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();
        var results = await _connections.SearchTeachersForAdminAsync(userId, search, ct);
        return Ok(new { success = true, candidates = results });
    }

    [HttpPost("request-admin")]
    [Authorize(Roles = "Teacher")]
    public async Task<IActionResult> RequestAdmin(
        [FromBody] CreateConnectionRequestDto request,
        CancellationToken ct = default)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var (success, statusCode, message, connection) = await _connections.CreateTeacherToAdminRequestAsync(
            userId, request.TargetUserId, request.Note, ct);

        return StatusCode(statusCode, new { success, message, connection });
    }

    [HttpPost("request-teacher")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<IActionResult> RequestTeacher(
        [FromBody] CreateConnectionRequestDto request,
        CancellationToken ct = default)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var (success, statusCode, message, connection) = await _connections.CreateAdminToTeacherRequestAsync(
            userId, request.TargetUserId, request.Note, ct);

        return StatusCode(statusCode, new { success, message, connection });
    }

    [HttpPost("{connectionId:guid}/respond")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> Respond(
        Guid connectionId,
        [FromBody] RespondConnectionDto request,
        CancellationToken ct = default)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var (success, statusCode, message, connection) = await _connections.RespondAsync(
            connectionId, userId, request.Accept, request.Note, ct);

        return StatusCode(statusCode, new { success, message, connection });
    }

    [HttpPost("{connectionId:guid}/cancel")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> Cancel(Guid connectionId, CancellationToken ct = default)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var (success, statusCode, message) = await _connections.CancelAsync(connectionId, userId, ct);
        return StatusCode(statusCode, new { success, message });
    }

    [HttpPost("{connectionId:guid}/revoke")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> Revoke(
        Guid connectionId,
        [FromBody] RevokeConnectionDto? request = null,
        CancellationToken ct = default)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var (success, statusCode, message) = await _connections.RevokeAsync(
            connectionId, userId, GetUserRole(), request?.Reason, ct);
        return StatusCode(statusCode, new { success, message });
    }

    [HttpGet("my")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> GetMyConnections(CancellationToken ct = default)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var payload = await _connections.GetMyConnectionsAsync(userId, GetUserRole(), ct);
        return Ok(new { success = true, data = payload });
    }

    [HttpGet("all")]
    [Authorize(Roles = "SuperAdmin")]
    public async Task<IActionResult> GetAllConnections([FromQuery] string? status = null, CancellationToken ct = default)
    {
        var list = await _connections.GetAllConnectionsForSuperAdminAsync(status, ct);
        return Ok(new { success = true, connections = list });
    }
}
