using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PlatformEngagementService.Models;
using PlatformEngagementService.Services;

namespace PlatformEngagementService.Controllers.V1;

[ApiVersion("1.0")]
[ApiController]
[Route("api/v{version:apiVersion}/gamification")]
[Authorize]
public sealed class GamificationController : ControllerBase
{
    private readonly GamificationService _gamification;

    public GamificationController(GamificationService gamification)
    {
        _gamification = gamification;
    }

    private string? GetUserId() =>
        User.FindFirst("userId")?.Value
        ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;

    [HttpGet("summary")]
    public async Task<IActionResult> GetMySummary(CancellationToken ct = default)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();
        var data = await _gamification.GetStudentGamificationSummaryAsync(userId, ct);
        return Ok(new { success = true, data });
    }

    [HttpGet("badges")]
    public async Task<IActionResult> GetBadges(CancellationToken ct = default)
    {
        var badges = await _gamification.GetAllBadgeDefinitionsAsync(ct);
        return Ok(new { success = true, badges });
    }

    [HttpPost("badges")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<IActionResult> UpsertBadge([FromBody] UpsertBadgeDefinitionRequest request, CancellationToken ct = default)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var badge = await _gamification.UpsertBadgeAsync(request, ct);
        return Ok(new { success = true, badge });
    }

    [HttpDelete("badges/{badgeKey}")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<IActionResult> DeleteBadge(string badgeKey, CancellationToken ct = default)
    {
        var deleted = await _gamification.DeleteBadgeAsync(badgeKey, ct);
        return deleted ? Ok(new { success = true }) : NotFound(new { success = false, message = "Badge not found." });
    }

    [HttpGet("levels")]
    public async Task<IActionResult> GetLevels(CancellationToken ct = default)
    {
        var levels = await _gamification.GetLevelDefinitionsAsync(ct);
        return Ok(new { success = true, levels });
    }

    [HttpPut("levels/{levelKey}")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<IActionResult> UpdateLevel(
        string levelKey,
        [FromBody] UpdateLevelDefinitionRequest request,
        CancellationToken ct = default)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var (found, level) = await _gamification.UpdateLevelDefinitionAsync(levelKey, request, ct);
        return found ? Ok(new { success = true, level }) : NotFound(new { success = false, message = "Level not found." });
    }

    [HttpGet("settings")]
    public async Task<IActionResult> GetSettings(CancellationToken ct = default)
    {
        var settings = await _gamification.GetSettingsAsync(ct);
        return Ok(new { success = true, settings });
    }

    [HttpPut("settings")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<IActionResult> UpdateSettings(
        [FromBody] UpdateGamificationSettingsRequest request,
        CancellationToken ct = default)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var settings = await _gamification.UpdateSettingsAsync(request, GetUserId() ?? "SYSTEM", ct);
        return Ok(new { success = true, settings });
    }

    [HttpPost("users/{userId}/adjust-points")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<IActionResult> AdjustStudentPoints(
        string userId,
        [FromBody] AdminAdjustStudentPointsRequest request,
        CancellationToken ct = default)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var res = await _gamification.AdjustStudentPointsAsync(userId, request, GetUserId() ?? "SYSTEM", ct);
        return Ok(new { success = true, data = res });
    }
}
