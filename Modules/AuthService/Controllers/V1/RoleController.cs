using System.Security.Claims;
using AuthService.Domain;
using AuthService.Models;
using AuthService.Services;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AuthService.Controllers.V1;

[ApiVersion("1.0")]
[ApiController]
[Route("api/v{version:apiVersion}/roles")]
[Authorize]
public class RoleController : ControllerBase
{
    private readonly RoleService _roleService;
    private readonly IReauthenticationVerifier? _reauthVerifier;
    private readonly ILogger<RoleController> _logger;

    public RoleController(
        RoleService roleService,
        ILogger<RoleController> logger,
        IReauthenticationVerifier? reauthVerifier = null)
    {
        _roleService = roleService;
        _logger = logger;
        _reauthVerifier = reauthVerifier;
    }

    private string? GetActorId() =>
        User.FindFirst("userId")?.Value ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;

    private async Task<IActionResult?> CheckReauthIfRequiredAsync()
    {
        if (_reauthVerifier == null) return null;
        var actorId = GetActorId();
        var token = Request.Headers[IReauthenticationVerifier.HeaderName].FirstOrDefault();
        if (string.IsNullOrEmpty(actorId) || !await _reauthVerifier.ValidateReauthTokenAsync(actorId, token))
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "REAUTH_REQUIRED", message = "Strong re-authentication is required for this critical action." });
        return null;
    }

    [HttpGet]
    [RequirePermission(PlatformPermissions.RolesView)]
    public async Task<IActionResult> GetAllRoles()
    {
        var roles = await _roleService.GetAllRolesAsync();
        return Ok(roles);
    }

    [HttpGet("{roleId}")]
    [RequirePermission(PlatformPermissions.RolesView)]
    public async Task<IActionResult> GetRoleById(string roleId)
    {
        var role = await _roleService.GetRoleByIdAsync(roleId);
        if (role == null) return NotFound(new { message = "Role not found" });
        return Ok(role);
    }

    // ONLY SuperAdmin can create, modify, delete roles or assign permissions / roles!
    [HttpPost]
    [Authorize(Roles = "SuperAdmin")]
    public async Task<IActionResult> CreateRole([FromBody] CreateRoleRequest request)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        if (IdentityDomainRules.IsReservedSystemRoleName(request.Name))
            return BadRequest(new { message = "Cannot create custom roles matching reserved built-in system roles." });

        var (success, message, roleId) = await _roleService.CreateRoleAsync(request, GetActorId());
        if (!success) return BadRequest(new { message });

        return CreatedAtAction(nameof(GetRoleById), new { roleId }, new { message, roleId });
    }

    [HttpPut("{roleId}")]
    [Authorize(Roles = "SuperAdmin")]
    public async Task<IActionResult> UpdateRole(string roleId, [FromBody] UpdateRoleRequest request)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);

        var success = await _roleService.UpdateRoleAsync(roleId, request, GetActorId());
        if (!success) return BadRequest(new { message = "Role not found, reserved system name conflict, or update failed." });

        return Ok(new { message = "Role updated successfully" });
    }

    [HttpPatch("{roleId}")]
    [Authorize(Roles = "SuperAdmin")]
    public async Task<IActionResult> PatchRole(string roleId, [FromBody] object request)
    {
        var success = await _roleService.PatchRoleAsync(roleId, request);
        if (!success) return NotFound(new { message = "Role not found or patch failed" });

        return Ok(new { message = "Role patched successfully" });
    }

    [HttpDelete("{roleId}")]
    [Authorize(Roles = "SuperAdmin")]
    public async Task<IActionResult> DeleteRole(string roleId)
    {
        var reauthFail = await CheckReauthIfRequiredAsync();
        if (reauthFail != null) return reauthFail;

        var success = await _roleService.DeleteRoleAsync(roleId, GetActorId());
        if (!success) return BadRequest(new { message = "Role not found, is a protected system role, or is currently assigned to users." });

        return Ok(new { message = "Role deleted successfully" });
    }

    [HttpPost("{roleId}/users/{userId}")]
    [Authorize(Roles = "SuperAdmin")]
    public async Task<IActionResult> AssignRoleToUser(string roleId, string userId)
    {
        var success = await _roleService.AssignRoleToUserAsync(roleId, userId, GetActorId());
        if (!success) return BadRequest(new { message = "Failed to assign role. User or Role may not exist." });

        return Ok(new { message = "Role assigned to user successfully" });
    }

    [HttpDelete("{roleId}/users/{userId}")]
    [Authorize(Roles = "SuperAdmin")]
    public async Task<IActionResult> RemoveRoleFromUser(string roleId, string userId)
    {
        var success = await _roleService.RemoveRoleFromUserAsync(roleId, userId, GetActorId());
        if (!success) return NotFound(new { message = "Assignment not found or removal failed" });

        return Ok(new { message = "Role removed from user successfully" });
    }

    [HttpGet("{roleId}/permissions")]
    [RequirePermission(PlatformPermissions.RolesView)]
    public async Task<IActionResult> GetRolePermissions(string roleId)
    {
        var permissions = await _roleService.GetRolePermissionsAsync(roleId);
        if (permissions == null) return NotFound(new { message = "Role not found" });

        return Ok(new { permissions });
    }

    [HttpPost("{roleId}/permissions")]
    [Authorize(Roles = "SuperAdmin")]
    public async Task<IActionResult> AssignPermissionsToRole(string roleId, [FromBody] AssignPermissionsRequest request)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);

        var success = await _roleService.AssignPermissionsToRoleAsync(roleId, request.PermissionIds, GetActorId());
        if (!success) return BadRequest(new { message = "Failed to assign permissions. Role or permissions may not exist." });

        return Ok(new { message = "Permissions assigned to role successfully" });
    }

    [HttpPut("{roleId}/permissions")]
    [Authorize(Roles = "SuperAdmin")]
    public async Task<IActionResult> ReplaceRolePermissions(string roleId, [FromBody] AssignPermissionsRequest request)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);

        var success = await _roleService.ReplacePermissionsOnRoleAsync(roleId, request.PermissionIds, GetActorId());
        if (!success) return BadRequest(new { message = "Failed to update role permissions. Role may not exist." });

        return Ok(new { message = "Role permissions synchronized successfully" });
    }

    [HttpDelete("{roleId}/permissions/{permissionId}")]
    [Authorize(Roles = "SuperAdmin")]
    public async Task<IActionResult> RemovePermissionFromRole(string roleId, string permissionId)
    {
        var success = await _roleService.RemovePermissionFromRoleAsync(roleId, permissionId, GetActorId());
        if (!success) return NotFound(new { message = "Role or Permission mapping not found" });

        return Ok(new { message = "Permission removed from role successfully" });
    }
}
