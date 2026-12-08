using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NotificationService.Models;
using NotificationService.Services;

namespace NotificationService.Controllers;

[ApiVersion("1.0")]
[ApiController]
[Route("api/v{version:apiVersion}/contact")]
[Route("api/v{version:apiVersion}/help-requests")]
public class SupportRequestsController : ControllerBase
{
    private readonly SupportRequestService _supportService;

    public SupportRequestsController(SupportRequestService supportService)
    {
        _supportService = supportService;
    }

    private string? GetUserId() =>
        User.FindFirst("userId")?.Value ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;

    private string? GetUserRole() =>
        User.FindAll(ClaimTypes.Role).Select(c => c.Value).FirstOrDefault(v => !int.TryParse(v, out _))
        ?? User.FindFirst(ClaimTypes.Role)?.Value;

    [HttpPost]
    [AllowAnonymous]
    public async Task<IActionResult> SubmitRequest([FromBody] CreateSupportRequestDto request)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);

        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId))
        {
            if (string.IsNullOrWhiteSpace(request.FullName))
                return BadRequest(new { message = "Full name is required for guest inquiries." });
            if (string.IsNullOrWhiteSpace(request.Email) || !request.Email.Contains('@'))
                return BadRequest(new { message = "A valid email address is required for guest inquiries." });
        }

        var created = await _supportService.CreateAsync(request, userId, GetUserRole());
        return Created(
            $"/api/v1/contact/{created.Id}",
            new
            {
                message = $"Request submitted successfully. Reference ID: {created.ReferenceCode}",
                ticket = created
            });
    }

    [HttpGet("meta/contexts")]
    [Authorize]
    public async Task<IActionResult> GetContextOptions(CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();
        var options = await _supportService.GetContextOptionsAsync(userId, GetUserRole(), ct);
        return Ok(options);
    }

    [HttpGet("my")]
    [Authorize]
    public async Task<IActionResult> GetMyRequests()
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var items = await _supportService.GetMyRequestsAsync(userId);
        return Ok(items);
    }

    [HttpGet("{id}")]
    [Authorize]
    public async Task<IActionResult> GetRequestById(string id, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var ticket = await _supportService.GetByIdOrRefAsync(id);
        if (ticket == null) return NotFound(new { message = "Support request not found." });

        if (!await _supportService.CanCallerAccessTicketAsync(ticket, userId, GetUserRole(), requireReplyPermission: false, ct))
            return Forbid();

        return Ok(ticket);
    }

    [HttpGet]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> GetAllRequests(
        [FromQuery] SupportRequestType? type = null,
        [FromQuery] SupportRequestStatus? status = null,
        [FromQuery] string? search = null,
        [FromQuery] string? courseId = null,
        [FromQuery] string? studentId = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var (items, total) = await _supportService.GetAllAsync(
            userId,
            GetUserRole(),
            type,
            status,
            search,
            courseId,
            studentId,
            page,
            pageSize);

        return Ok(new
        {
            totalRecords = total,
            page = Math.Max(1, page),
            pageSize = Math.Clamp(pageSize, 1, 100),
            items
        });
    }

    [HttpPost("{id}/replies")]
    [Authorize]
    public async Task<IActionResult> AddReply(
        string id,
        [FromBody] AddSupportReplyDto request,
        CancellationToken ct)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);

        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var existing = await _supportService.GetByIdOrRefAsync(id);
        if (existing == null) return NotFound(new { message = "Support request not found." });

        var role = GetUserRole() ?? "Student";
        bool isStaffActor = role is "Teacher" or "Admin" or "SuperAdmin" &&
                            !string.Equals(existing.UserId, userId, StringComparison.Ordinal);

        if (!await _supportService.CanCallerAccessTicketAsync(existing, userId, role, requireReplyPermission: isStaffActor, ct))
            return Forbid();

        var updated = await _supportService.AddReplyAsync(existing, request, userId, role);
        return Ok(new { message = "Reply posted successfully.", ticket = updated });
    }

    [HttpPatch("{id}/status")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> UpdateStatus(
        string id,
        [FromBody] UpdateSupportRequestStatusDto request,
        CancellationToken ct)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);

        var staffId = GetUserId();
        if (string.IsNullOrWhiteSpace(staffId)) return Unauthorized();
        var staffRole = GetUserRole() ?? "Teacher";

        var existing = await _supportService.GetByIdOrRefAsync(id);
        if (existing == null) return NotFound(new { message = "Support request not found." });

        if (!await _supportService.CanCallerAccessTicketAsync(existing, staffId, staffRole, requireReplyPermission: true, ct))
            return Forbid();

        var updated = await _supportService.UpdateStatusAsync(
            existing,
            request.Status,
            request.AdminNote,
            staffId,
            staffRole,
            request.AppendReply);

        return Ok(new { message = "Support request updated.", ticket = updated });
    }
}
