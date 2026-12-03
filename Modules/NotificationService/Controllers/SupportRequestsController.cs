using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NotificationService.Models;
using NotificationService.Services;

namespace NotificationService.Controllers;

[ApiVersion("1.0")]
[ApiController]
[Route("api/v{version:apiVersion}/contact")]
public class SupportRequestsController : ControllerBase
{
    private readonly SupportRequestService _supportService;

    public SupportRequestsController(SupportRequestService supportService)
    {
        _supportService = supportService;
    }

    private string? GetUserId() => User.FindFirst("userId")?.Value;

    [HttpPost]
    [AllowAnonymous]
    public async Task<IActionResult> SubmitRequest([FromBody] CreateSupportRequestDto request)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);

        var created = await _supportService.CreateAsync(request, GetUserId());
        return Created(
            $"/api/v1/contact/{created.Id}",
            new
            {
                message = $"Request submitted successfully. Reference ID: {created.ReferenceCode}",
                ticket = created
            });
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

    [HttpGet]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<IActionResult> GetAllRequests(
        [FromQuery] SupportRequestType? type = null,
        [FromQuery] SupportRequestStatus? status = null,
        [FromQuery] string? search = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25)
    {
        var (items, total) = await _supportService.GetAllAsync(type, status, search, page, pageSize);
        return Ok(new
        {
            totalRecords = total,
            page = Math.Max(1, page),
            pageSize = Math.Clamp(pageSize, 1, 100),
            items
        });
    }

    [HttpPatch("{id}/status")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<IActionResult> UpdateStatus(string id, [FromBody] UpdateSupportRequestStatusDto request)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);

        var adminId = GetUserId() ?? "ADMIN";
        var updated = await _supportService.UpdateStatusAsync(id, request.Status, request.AdminNote, adminId);
        if (updated == null) return NotFound(new { message = "Support request not found." });

        return Ok(new { message = "Support request updated.", ticket = updated });
    }
}
