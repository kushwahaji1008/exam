using AuthService.Domain;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using AuthService.Models;
using AuthService.Services;

namespace AuthService.Controllers.V1
{
    [ApiVersion("1.0")]
    [ApiController]
    [Route("api/v{version:apiVersion}/roles")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public class RoleController : ControllerBase
    {
        private readonly RoleService _roleService;
        private readonly UserService? _userService;
        private readonly ILogger<RoleController> _logger;

        public RoleController(RoleService roleService, ILogger<RoleController> logger, UserService? userService = null)
        {
            _roleService = roleService;
            _userService = userService;
            _logger = logger;
        }

        private bool CallerIsSuperAdmin() => User.IsInRole("SuperAdmin");

        // ==========================================
        // 1. CORE ROLE CRUD OPERATIONS
        // ==========================================

        [HttpGet]
        public async Task<IActionResult> GetAllRoles()
        {
            var roles = await _roleService.GetAllRolesAsync();
            return Ok(roles);
        }

        private async Task<bool> IsRestrictedTargetUserAsync(string userId)
        {
            if (CallerIsSuperAdmin() || _userService == null) return false;
            var targetRole = await _userService.GetUserRoleAsync(userId);
            return targetRole.HasValue && targetRole.Value is not (UserRole.Student or UserRole.Teacher);
        }

        [HttpPost]
        public async Task<IActionResult> CreateRole([FromBody] CreateRoleRequest request)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);
            if (IdentityDomainRules.IsReservedSystemRoleName(request.Name))
                return BadRequest(new { message = "Cannot create custom roles matching reserved built-in system roles." });

            var (success, message, roleId) = await _roleService.CreateRoleAsync(request);
            if (!success) return BadRequest(new { message });

            return CreatedAtAction(nameof(GetRoleById), new { roleId }, new { message, roleId });
        }

        [HttpGet("{roleId}")]
        public async Task<IActionResult> GetRoleById(string roleId)
        {
            var role = await _roleService.GetRoleByIdAsync(roleId);
            if (role == null) return NotFound(new { message = "Role not found" });

            return Ok(role);
        }

        [HttpPut("{roleId}")]
        public async Task<IActionResult> UpdateRole(string roleId, [FromBody] UpdateRoleRequest request)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);

            var success = await _roleService.UpdateRoleAsync(roleId, request);
            if (!success) return NotFound(new { message = "Role not found or update failed" });

            return Ok(new { message = "Role updated successfully" });
        }

        [HttpPatch("{roleId}")]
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
            var success = await _roleService.DeleteRoleAsync(roleId);
            if (!success) return NotFound(new { message = "Role not found or cannot be deleted (e.g., in use)" });

            return Ok(new { message = "Role deleted successfully" });
        }

        // ==========================================
        // 2. USER-ROLE MAPPING
        // ==========================================

        [HttpPost("{roleId}/users/{userId}")]
        public async Task<IActionResult> AssignRoleToUser(string roleId, string userId)
        {
            if (await IsRestrictedTargetUserAsync(userId)) return Forbid();
            if (!CallerIsSuperAdmin())
            {
                var roleObj = await _roleService.GetRoleByIdAsync(roleId);
                if (roleObj != null && roleObj.Name is "Admin" or "SuperAdmin" or "System")
                    return Forbid();
            }
            if (_userService != null)
            {
                var role = await _userService.GetUserRoleAsync(userId);
                if (role == null) return NotFound(new { message = "User not found." });
            }

            var success = await _roleService.AssignRoleToUserAsync(roleId, userId);
            if (!success) return BadRequest(new { message = "Failed to assign role. User or Role may not exist, or assignment already exists." });

            return Ok(new { message = "Role assigned to user successfully" });
        }

        [HttpDelete("{roleId}/users/{userId}")]
        public async Task<IActionResult> RemoveRoleFromUser(string roleId, string userId)
        {
            if (await IsRestrictedTargetUserAsync(userId)) return Forbid();
            var success = await _roleService.RemoveRoleFromUserAsync(roleId, userId);
            if (!success) return NotFound(new { message = "Assignment not found or removal failed" });

            return Ok(new { message = "Role removed from user successfully" });
        }

        // ==========================================
        // 3. ROLE-PERMISSION MAPPING
        // ==========================================

        [HttpGet("{roleId}/permissions")]
        public async Task<IActionResult> GetRolePermissions(string roleId)
        {
            var permissions = await _roleService.GetRolePermissionsAsync(roleId);
            if (permissions == null) return NotFound(new { message = "Role not found" });

            return Ok(new { permissions });
        }

        [HttpPost("{roleId}/permissions")]
        public async Task<IActionResult> AssignPermissionsToRole(string roleId, [FromBody] AssignPermissionsRequest request)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);

            var success = await _roleService.AssignPermissionsToRoleAsync(roleId, request.PermissionIds);
            if (!success) return BadRequest(new { message = "Failed to assign permissions. Role may not exist." });

            return Ok(new { message = "Permissions assigned to role successfully" });
        }

        [HttpDelete("{roleId}/permissions/{permissionId}")]
        [Authorize(Roles = "SuperAdmin")]
        public async Task<IActionResult> RemovePermissionFromRole(string roleId, string permissionId)
        {
            var success = await _roleService.RemovePermissionFromRoleAsync(roleId, permissionId);
            if (!success) return NotFound(new { message = "Role or Permission mapping not found" });

            return Ok(new { message = "Permission removed from role successfully" });
        }
    }
}