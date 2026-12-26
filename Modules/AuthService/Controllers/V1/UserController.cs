using System.Security.Claims;
using AuthService.Models;
using AuthService.Services;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AuthService.Controllers.V1
{
    [ApiVersion("1.0")]
    [ApiController]
    [Route("api/v{version:apiVersion}/users")]
    [Authorize]
    public class UserController : ControllerBase
    {
        private readonly UserService _userService;
        private readonly ILogger<UserController> _logger;
        private readonly IPermissionAuthorizationService? _permissionService;
        private readonly IReauthenticationVerifier? _reauthVerifier;

        public UserController(
            UserService userService,
            ILogger<UserController> logger,
            IPermissionAuthorizationService? permissionService = null,
            IReauthenticationVerifier? reauthVerifier = null)
        {
            _userService = userService;
            _logger = logger;
            _permissionService = permissionService;
            _reauthVerifier = reauthVerifier;
        }

        private bool CallerIsSuperAdmin() => User.IsInRole("SuperAdmin");
        private string? GetActorId() =>
            User.FindFirst("userId")?.Value ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;

        private async Task<IActionResult?> CheckReauthIfSuperAdminCriticalAsync()
        {
            if (_reauthVerifier == null || !CallerIsSuperAdmin()) return null;
            var actorId = GetActorId();
            var token = Request.Headers[IReauthenticationVerifier.HeaderName].FirstOrDefault();
            if (string.IsNullOrEmpty(actorId) || !await _reauthVerifier.ValidateReauthTokenAsync(actorId, token))
                return StatusCode(StatusCodes.Status403Forbidden, new { code = "REAUTH_REQUIRED", message = "Strong re-authentication is required for this critical action." });
            return null;
        }

        private static bool IsManageableByAdmin(UserRole role) =>
            role is UserRole.Student or UserRole.Teacher;

        private async Task<bool> IsRestrictedTargetAsync(string userId)
        {
            if (CallerIsSuperAdmin()) return false;
            var targetRole = await _userService.GetUserRoleAsync(userId);
            return targetRole.HasValue && !IsManageableByAdmin(targetRole.Value);
        }

        private static bool ContainsRoleProperty(object? payload)
        {
            if (payload is not System.Text.Json.JsonElement el || el.ValueKind != System.Text.Json.JsonValueKind.Object)
                return false;
            foreach (var prop in el.EnumerateObject())
            {
                if (prop.Name.Equals("role", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        // ==========================================
        // 1. CORE CRUD OPERATIONS
        // ==========================================

        [HttpGet]
        [RequirePermission(PlatformPermissions.UsersView)]
        public async Task<IActionResult> GetAllUsers([FromQuery] UserFilterRequest filter)
        {
            var users = await _userService.GetAllUsersAsync(filter, restrictToStudentAndTeacher: !CallerIsSuperAdmin());
            return Ok(users);
        }

        [HttpPost]
        [RequirePermission(PlatformPermissions.UsersCreate)]
        public async Task<IActionResult> CreateUser([FromBody] CreateUserAdminRequest request)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);
            if (!CallerIsSuperAdmin() && !IsManageableByAdmin(request.Role)) return Forbid();

            var (success, message, userId) = await _userService.CreateUserAsync(request, GetActorId());
            if (!success) return BadRequest(new { message });

            return CreatedAtAction(nameof(GetUserById), new { userId }, new { message, userId });
        }

        [HttpGet("{userId}")]
        [RequirePermission(PlatformPermissions.UsersView)]
        public async Task<IActionResult> GetUserById(string userId)
        {
            var user = await _userService.GetUserByIdAsync(userId);
            if (user == null) return NotFound(new { message = "User not found" });
            if (!CallerIsSuperAdmin() && !IsManageableByAdmin(user.Role)) return Forbid();

            return Ok(user);
        }

        [HttpPut("{userId}")]
        [RequirePermission(PlatformPermissions.UsersEdit)]
        public async Task<IActionResult> UpdateUser(string userId, [FromBody] UpdateUserAdminRequest request)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);
            if (!CallerIsSuperAdmin() && !IsManageableByAdmin(request.Role)) return Forbid();
            if (await IsRestrictedTargetAsync(userId)) return Forbid();

            if (!request.IsActive || request.Role != UserRole.SuperAdmin)
            {
                if (await _userService.WouldLeaveNoActiveSuperAdminAsync(userId))
                    return Conflict(new { message = "Cannot deactivate or demote the last active SuperAdmin account." });
            }

            var success = await _userService.UpdateUserAsync(userId, request, GetActorId());
            if (!success) return NotFound(new { message = "User not found or update failed" });

            return Ok(new { message = "User updated successfully" });
        }

        [HttpPatch("{userId}")]
        [RequirePermission(PlatformPermissions.UsersEdit)]
        public async Task<IActionResult> PatchUser(string userId, [FromBody] object request)
        {
            if (!CallerIsSuperAdmin() && ContainsRoleProperty(request)) return Forbid();
            if (await IsRestrictedTargetAsync(userId)) return Forbid();
            var success = await _userService.PatchUserAsync(userId, request);
            if (!success) return BadRequest(new { message = "User not found, invalid payload, last active SuperAdmin protection triggered, or patch failed." });

            return Ok(new { message = "User patched successfully" });
        }

        [HttpDelete("{userId}")]
        [RequirePermission(PlatformPermissions.UsersDelete)]
        public async Task<IActionResult> DeleteUser(string userId)
        {
            if (await IsRestrictedTargetAsync(userId)) return Forbid();
            if (await _userService.WouldLeaveNoActiveSuperAdminAsync(userId))
                return Conflict(new { message = "Cannot delete the last active SuperAdmin account." });

            var reauthFail = await CheckReauthIfSuperAdminCriticalAsync();
            if (reauthFail != null) return reauthFail;

            var success = await _userService.DeleteUserAsync(userId, GetActorId());
            if (!success) return NotFound(new { message = "User not found" });

            return Ok(new { message = "User deleted successfully" });
        }

        // ==========================================
        // 2. ACCOUNT STATUS MANAGEMENT
        // ==========================================

        [HttpPost("{userId}/activate")]
        [RequirePermission(PlatformPermissions.UsersActivate)]
        public async Task<IActionResult> ActivateUser(string userId)
        {
            if (await IsRestrictedTargetAsync(userId)) return Forbid();
            var success = await _userService.SetUserActiveStatusAsync(userId, isActive: true, GetActorId());
            if (!success) return NotFound(new { message = "User not found" });

            return Ok(new { message = "User account activated" });
        }

        [HttpPost("{userId}/deactivate")]
        [RequirePermission(PlatformPermissions.UsersSuspend)]
        public async Task<IActionResult> DeactivateUser(string userId)
        {
            if (await IsRestrictedTargetAsync(userId)) return Forbid();
            if (await _userService.WouldLeaveNoActiveSuperAdminAsync(userId))
                return Conflict(new { message = "Cannot deactivate the last active SuperAdmin account." });

            var success = await _userService.SetUserActiveStatusAsync(userId, isActive: false, GetActorId());
            if (!success) return NotFound(new { message = "User not found" });

            return Ok(new { message = "User account deactivated" });
        }

        [HttpPost("{userId}/suspend")]
        [RequirePermission(PlatformPermissions.UsersSuspend)]
        public async Task<IActionResult> SuspendUser(string userId, [FromBody] SuspendUserRequest? request = null)
        {
            if (await IsRestrictedTargetAsync(userId)) return Forbid();
            if (await _userService.WouldLeaveNoActiveSuperAdminAsync(userId))
                return Conflict(new { message = "Cannot suspend the last active SuperAdmin account." });

            var success = await _userService.SuspendUserAsync(userId, request?.Reason, GetActorId());
            if (!success) return NotFound(new { message = "User not found" });

            return Ok(new { message = "User account suspended and active sessions revoked." });
        }

        [HttpPost("{userId}/lock")]
        [RequirePermission(PlatformPermissions.UsersSuspend)]
        public async Task<IActionResult> LockUser(string userId)
        {
            if (await IsRestrictedTargetAsync(userId)) return Forbid();
            if (await _userService.WouldLeaveNoActiveSuperAdminAsync(userId))
                return Conflict(new { message = "Cannot lock the last active SuperAdmin account." });

            var success = await _userService.SetUserLockStatusAsync(userId, isLocked: true, GetActorId());
            if (!success) return NotFound(new { message = "User not found" });

            return Ok(new { message = "User account locked" });
        }

        [HttpPost("{userId}/unlock")]
        [RequirePermission(PlatformPermissions.UsersActivate)]
        public async Task<IActionResult> UnlockUser(string userId)
        {
            if (await IsRestrictedTargetAsync(userId)) return Forbid();
            var success = await _userService.SetUserLockStatusAsync(userId, isLocked: false, GetActorId());
            if (!success) return NotFound(new { message = "User not found" });

            return Ok(new { message = "User account unlocked" });
        }

        // ==========================================
        // 2B. DYNAMIC ROLES & PERMISSION OVERRIDES
        // ==========================================

        [HttpGet("{userId}/roles")]
        [RequirePermission(PlatformPermissions.UsersView)]
        public async Task<IActionResult> GetUserRoles(string userId)
        {
            if (await IsRestrictedTargetAsync(userId)) return Forbid();
            var roles = await _userService.GetUserRolesAsync(userId);
            return Ok(new { roles });
        }

        [HttpGet("{userId}/permissions")]
        [RequirePermission(PlatformPermissions.UsersView)]
        public async Task<IActionResult> GetUserPermissions(string userId)
        {
            if (await IsRestrictedTargetAsync(userId)) return Forbid();
            var detail = await _userService.GetUserByIdAsync(userId);
            if (detail == null) return NotFound(new { message = "User not found" });

            var effective = _permissionService != null
                ? await _permissionService.GetEffectivePermissionsAsync(userId)
                : null;

            return Ok(new
            {
                userId,
                effective,
                overrides = detail.PermissionOverrides ?? new List<UserPermissionOverrideItem>()
            });
        }

        [HttpPost("{userId}/permissions")]
        [Authorize(Roles = "SuperAdmin")]
        public async Task<IActionResult> GrantUserPermissionOverride(string userId, [FromBody] GrantUserPermissionRequest request)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);
            var ok = await _userService.GrantPermissionOverrideAsync(userId, request, GetActorId() ?? "SuperAdmin");
            return ok ? Ok(new { message = "Permission override applied successfully." }) : BadRequest(new { message = "Failed to apply permission override." });
        }

        [HttpDelete("{userId}/permissions/{permissionName}")]
        [Authorize(Roles = "SuperAdmin")]
        public async Task<IActionResult> RevokeUserPermissionOverride(string userId, string permissionName)
        {
            var ok = await _userService.RevokePermissionOverrideAsync(userId, permissionName, GetActorId() ?? "SuperAdmin");
            return ok ? Ok(new { message = "Permission override removed." }) : NotFound(new { message = "User not found." });
        }

        // ==========================================
        // 3. SECURITY & VERIFICATION
        // ==========================================

        [HttpPost("{userId}/force-password-reset")]
        public async Task<IActionResult> ForcePasswordReset(string userId)
        {
            if (await IsRestrictedTargetAsync(userId)) return Forbid();
            var success = await _userService.ForcePasswordResetAsync(userId);
            if (!success) return NotFound(new { message = "User not found" });

            return Ok(new { message = "User flagged for forced password reset. All active sessions have been killed." });
        }

        [HttpPost("{userId}/verify-email")]
        public async Task<IActionResult> ManuallyVerifyEmail(string userId)
        {
            if (await IsRestrictedTargetAsync(userId)) return Forbid();
            var success = await _userService.VerifyUserEmailManuallyAsync(userId);
            if (!success) return NotFound(new { message = "User not found" });

            return Ok(new { message = "User email marked as verified" });
        }

        [HttpPost("{userId}/reset-mfa")]
        [Authorize(Roles = "SuperAdmin")]
        public async Task<IActionResult> ResetMfa(string userId)
        {
            var reauthFail = await CheckReauthIfSuperAdminCriticalAsync();
            if (reauthFail != null) return reauthFail;

            var success = await _userService.ResetUserMfaAsync(userId, GetActorId());
            if (!success) return NotFound(new { message = "User not found" });

            return Ok(new { message = "MFA has been reset for the user and all active sessions revoked." });
        }

        [HttpPost("{userId}/revoke-sessions")]
        public async Task<IActionResult> RevokeUserSessions(string userId)
        {
            if (await IsRestrictedTargetAsync(userId)) return Forbid();
            var success = await _userService.RevokeAllUserSessionsAsync(userId);
            if (!success) return NotFound(new { message = "User not found" });

            return Ok(new { message = "All sessions revoked for the user" });
        }

        // ==========================================
        // 4. AUDIT & ACTIVITY
        // ==========================================

        [HttpGet("{userId}/sessions")]
        public async Task<IActionResult> GetUserSessions(string userId)
        {
            if (await IsRestrictedTargetAsync(userId)) return Forbid();
            var sessions = await _userService.GetUserSessionsAsync(userId);
            if (sessions == null) return NotFound(new { message = "User not found" });

            // Returning safe session DTOs without raw Refresh Tokens
            var safeSessions = sessions.Select(s => new
            {
                id = s.SessionId,
                ip = s.IpAddress,
                device = s.DeviceInfo,
                createdAt = s.CreatedAt,
                expiry = s.Expiry
            });

            return Ok(new { sessions = safeSessions });
        }

        [HttpGet("{userId}/activity")]
        public async Task<IActionResult> GetUserActivity(string userId)
        {
            if (await IsRestrictedTargetAsync(userId)) return Forbid();
            var activities = await _userService.GetUserActivityLogsAsync(userId);
            if (activities == null) return NotFound(new { message = "User not found or no logs available" });

            return Ok(new { activities });
        }

        // for administration only 

        [HttpPost("{userId}/approve")]
        [Authorize(Roles = "Admin,SuperAdmin")] // Admin and SuperAdmin only
        public async Task<IActionResult> ApproveUser(string userId)
        {
            if (await IsRestrictedTargetAsync(userId)) return Forbid();
            var success = await _userService.ApproveUserAsync(userId);

            if (!success)
            {
                return BadRequest(new { message = "Failed to approve user. User might not exist, is deleted, or is already approved." });
            }

            return Ok(new { message = "User account approved successfully. They can now login." });
        }
    }
}