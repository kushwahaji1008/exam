using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PlatformEngagementService.Models;
using PlatformEngagementService.Services;

namespace PlatformEngagementService.Controllers.V1;

[ApiVersion("1.0")]
[ApiController]
[Route("api/v{version:apiVersion}/leaderboard")]
[Authorize]
public sealed class LeaderboardController : ControllerBase
{
    private readonly LeaderboardAndPointsService _leaderboard;

    public LeaderboardController(LeaderboardAndPointsService leaderboard)
    {
        _leaderboard = leaderboard;
    }

    private string? GetUserId() =>
        User.FindFirst("userId")?.Value
        ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;

    [HttpGet]
    public async Task<IActionResult> GetLeaderboard(
        [FromQuery] string period = "Weekly",
        [FromQuery] string scope = "Global",
        [FromQuery] string? scopeId = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        [FromQuery] string? periodKey = null,
        CancellationToken ct = default)
    {
        var userId = GetUserId() ?? string.Empty;
        var result = await _leaderboard.GetLeaderboardAsync(userId, period, scope, scopeId, page, pageSize, periodKey, ct);
        return Ok(new { success = true, data = result });
    }

    [HttpGet("my-points")]
    public async Task<IActionResult> GetMyPoints(CancellationToken ct = default)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var summary = await _leaderboard.GetMyPointsSummaryAsync(userId, ct);
        return Ok(new { success = true, data = summary });
    }

    [HttpGet("rules")]
    public async Task<IActionResult> GetPointRules(CancellationToken ct = default)
    {
        var rules = await _leaderboard.GetPointRulesAsync(ct);
        return Ok(new { success = true, rules });
    }

    [HttpPut("rules/{ruleKey}")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<IActionResult> UpdatePointRule(
        string ruleKey,
        [FromBody] UpdatePointRuleRequest request,
        CancellationToken ct = default)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var (found, rule) = await _leaderboard.UpdatePointRuleAsync(ruleKey, request, ct);
        return found ? Ok(new { success = true, rule }) : NotFound(new { success = false, message = "Point rule not found." });
    }
}
