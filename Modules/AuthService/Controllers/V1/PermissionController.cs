using System.Security.Claims;
using AuthService.Models;
using AuthService.Services;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AuthService.Controllers.V1;

[ApiVersion("1.0")]
[ApiController]
[Route("api/v{version:apiVersion}/permissions")]
[Authorize]
public class PermissionController : ControllerBase
{
    private readonly PermissionService _permissionService;
    private readonly ILogger<PermissionController> _logger;

    public PermissionController(PermissionService permissionService, ILogger<PermissionController> logger)
    {
        _permissionService = permissionService;
        _logger = logger;
    }

    private string? GetActorId() =>
        User.FindFirst("userId")?.Value ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;

    [HttpGet]
    [RequirePermission(PlatformPermissions.RolesView)]
    public async Task<IActionResult> GetAllPermissions()
    {
        var permissions = await _permissionService.GetAllPermissionsAsync();
        return Ok(permissions);
    }

    [HttpGet("{permissionId}")]
    [RequirePermission(PlatformPermissions.RolesView)]
    public async Task<IActionResult> GetPermissionById(string permissionId)
    {
        var permission = await _permissionService.GetPermissionByIdAsync(permissionId);
        if (permission == null) return NotFound(new { message = "Permission not found" });
        return Ok(permission);
    }

    // ONLY SuperAdmin can create, modify, or delete permissions
    [HttpPost]
    [Authorize(Roles = "SuperAdmin")]
    public async Task<IActionResult> CreatePermission([FromBody] CreatePermissionRequest request)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);

        var (success, message, permissionId) = await _permissionService.CreatePermissionAsync(request, GetActorId());
        if (!success) return BadRequest(new { message });

        return CreatedAtAction(nameof(GetPermissionById), new { permissionId }, new { message, permissionId });
    }

    [HttpPut("{permissionId}")]
    [Authorize(Roles = "SuperAdmin")]
    public async Task<IActionResult> UpdatePermission(string permissionId, [FromBody] UpdatePermissionRequest request)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);

        var success = await _permissionService.UpdatePermissionAsync(permissionId, request, GetActorId());
        if (!success) return BadRequest(new { message = "Permission not found, protected system name, or conflict." });

        return Ok(new { message = "Permission updated successfully" });
    }

    [HttpDelete("{permissionId}")]
    [Authorize(Roles = "SuperAdmin")]
    public async Task<IActionResult> DeletePermission(string permissionId)
    {
        var success = await _permissionService.DeletePermissionAsync(permissionId, GetActorId());
        if (!success) return BadRequest(new { message = "Permission not found, is a system permission, or is currently assigned to roles." });

        return Ok(new { message = "Permission deleted successfully" });
    }
}
