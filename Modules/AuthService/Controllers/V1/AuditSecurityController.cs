using System.Security.Claims;
using System.Text;
using AuthService.Models;
using AuthService.Services;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AuthService.Controllers.V1;

[ApiVersion("1.0")]
[ApiController]
[Route("api/v{version:apiVersion}/audit-security")]
[Authorize]
public class AuditSecurityController : ControllerBase
{
    private readonly AuditService _auditService;
    private readonly ILogger<AuditSecurityController> _logger;
    private readonly UserService? _userService;

    public AuditSecurityController(
        AuditService auditService,
        ILogger<AuditSecurityController> logger,
        UserService? userService = null)
    {
        _auditService = auditService;
        _logger = logger;
        _userService = userService;
    }

    private string? GetCallerId() =>
        User.FindFirst("userId")?.Value ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    private bool IsSuperAdmin() => User.IsInRole("SuperAdmin");

    [HttpGet("audit-logs")]
    [RequirePermission(PlatformPermissions.SecurityAuditView)]
    public async Task<IActionResult> GetAllAuditLogs([FromQuery] AuditFilterRequest filter)
    {
        var logs = await _auditService.GetAllAuditLogsAsync(filter);
        return Ok(logs);
    }

    [HttpGet("audit-logs/export")]
    [RequirePermission(PlatformPermissions.ReportsExport)]
    public async Task<IActionResult> ExportAuditLogs([FromQuery] AuditFilterRequest filter)
    {
        var csv = await _auditService.ExportAuditLogsCsvAsync(filter);
        return File(Encoding.UTF8.GetBytes(csv), "text/csv; charset=utf-8", $"audit-logs-{DateTime.UtcNow:yyyyMMdd-HHmmss}.csv");
    }

    [HttpGet("audit-logs/{auditId}")]
    [RequirePermission(PlatformPermissions.SecurityAuditView)]
    public async Task<IActionResult> GetAuditLogById(string auditId)
    {
        var log = await _auditService.GetAuditLogByIdAsync(auditId);
        if (log == null) return NotFound(new { message = "Audit log not found" });
        return Ok(log);
    }

    [HttpGet("users/{userId}/audit-logs")]
    [RequirePermission(PlatformPermissions.SecurityAuditView)]
    public async Task<IActionResult> GetUserAuditLogs(string userId, [FromQuery] AuditFilterRequest filter)
    {
        if (!IsSuperAdmin() &&
            !string.Equals(userId, GetCallerId(), StringComparison.Ordinal) &&
            _userService != null)
        {
            var targetRole = await _userService.GetUserRoleAsync(userId);
            if (targetRole.HasValue && targetRole.Value is not (UserRole.Student or UserRole.Teacher))
                return Forbid();
        }

        var logs = await _auditService.GetUserAuditLogsAsync(userId, filter);
        if (logs == null) return NotFound(new { message = "User not found or no logs available" });
        return Ok(logs);
    }

    [HttpGet("security-events")]
    [RequirePermission(PlatformPermissions.SecurityEventsView)]
    public async Task<IActionResult> GetAllSecurityEvents([FromQuery] SecurityEventFilterRequest filter)
    {
        var events = await _auditService.GetAllSecurityEventsAsync(filter);
        return Ok(events);
    }

    [HttpGet("security-events/{eventId}")]
    [RequirePermission(PlatformPermissions.SecurityEventsView)]
    public async Task<IActionResult> GetSecurityEventById(string eventId)
    {
        var securityEvent = await _auditService.GetSecurityEventByIdAsync(eventId);
        if (securityEvent == null) return NotFound(new { message = "Security event not found" });
        return Ok(securityEvent);
    }
}
