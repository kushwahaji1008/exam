using MongoDB.Driver;
using MongoDB.Bson;
using AuthService.Domain;
using AuthService.Models;
using System.Text.Json;

namespace AuthService.Services
{
    public class RoleService
    {
        private readonly MongoDbService _mongoDb;
        private readonly AuthSecurityStampService? _securityStampService;
        private readonly AuditService? _auditService;

        public RoleService(
            MongoDbService mongoDb,
            AuthSecurityStampService? securityStampService = null,
            AuditService? auditService = null)
        {
            _mongoDb = mongoDb;
            _securityStampService = securityStampService;
            _auditService = auditService;
        }

        // ==========================================
        // 1. CORE ROLE CRUD OPERATIONS
        // ==========================================

        public async Task<List<Role>> GetAllRolesAsync()
        {
            return await _mongoDb.Roles.Find(_ => true).SortByDescending(r => r.IsSystem).ThenBy(r => r.Name).ToListAsync();
        }

        public async Task<(bool Success, string Message, string? RoleId)> CreateRoleAsync(CreateRoleRequest request, string? actorUserId = null)
        {
            if (IdentityDomainRules.IsReservedSystemRoleName(request.Name))
                return (false, "Cannot create custom roles matching reserved built-in system roles.", null);

            var exists = await _mongoDb.Roles.Find(r => r.Name.ToLower() == request.Name.Trim().ToLower()).AnyAsync();
            if (exists) return (false, "A role with this name already exists.", null);

            var permIds = new List<string>();
            if (request.PermissionIds != null && request.PermissionIds.Count > 0)
            {
                permIds = await _mongoDb.Permissions
                    .Find(p => request.PermissionIds.Contains(p.Id))
                    .Project(p => p.Id)
                    .ToListAsync();
            }

            var now = DateTime.UtcNow;
            var role = new Role
            {
                Name = request.Name.Trim(),
                Description = request.Description,
                IsSystem = false,
                IsDefault = false,
                RequireMfa = request.RequireMfa,
                CreatedByUserId = actorUserId,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
                PermissionIds = permIds
            };

            await _mongoDb.Roles.InsertOneAsync(role);
            if (_securityStampService != null)
                await _securityStampService.InvalidateRbacGenerationAsync();
            if (_auditService != null)
                await _auditService.LogAuditAsync(actorUserId ?? "SuperAdmin", "RoleCreated", $"Created custom role '{role.Name}' (RequireMfa={role.RequireMfa}).", actorRole: "SuperAdmin", resourceType: "Role", resourceId: role.Id);
            return (true, "Role created successfully.", role.Id);
        }

        public async Task<Role?> GetRoleByIdAsync(string roleId)
        {
            return await _mongoDb.Roles.Find(r => r.Id == roleId).FirstOrDefaultAsync();
        }

        public async Task<bool> UpdateRoleAsync(string roleId, UpdateRoleRequest request, string? actorUserId = null)
        {
            var current = await _mongoDb.Roles.Find(r => r.Id == roleId).FirstOrDefaultAsync();
            if (current == null) return false;

            // Built-in system roles cannot be renamed or have mandatory MFA weakened for SuperAdmin/Admin
            if (current.IsSystem && !string.Equals(current.Name, request.Name.Trim(), StringComparison.OrdinalIgnoreCase))
                return false;
            if (!current.IsSystem && IdentityDomainRules.IsReservedSystemRoleName(request.Name))
                return false;

            var existingRole = await _mongoDb.Roles.Find(r => r.Name.ToLower() == request.Name.Trim().ToLower() && r.Id != roleId).AnyAsync();
            if (existingRole) return false;

            var requireMfa = request.RequireMfa ?? current.RequireMfa;
            if (current.IsSystem && (current.Name.Equals("SuperAdmin", StringComparison.OrdinalIgnoreCase) || current.Name.Equals("Admin", StringComparison.OrdinalIgnoreCase)))
                requireMfa = true;

            var update = Builders<Role>.Update
                .Set(r => r.Name, current.IsSystem ? current.Name : request.Name.Trim())
                .Set(r => r.Description, request.Description)
                .Set(r => r.RequireMfa, requireMfa)
                .Set(r => r.UpdatedAtUtc, DateTime.UtcNow);

            var result = await _mongoDb.Roles.UpdateOneAsync(r => r.Id == roleId, update);
            if (result.MatchedCount > 0)
            {
                // If RequireMfa was newly enabled, revoke sessions of un-enrolled users holding this role!
                if (!current.RequireMfa && requireMfa)
                {
                    await RevokeUnenrolledRoleMembersAsync(roleId);
                }

                if (_securityStampService != null)
                    await _securityStampService.InvalidateRbacGenerationAsync();
                if (_auditService != null)
                    await _auditService.LogAuditAsync(actorUserId ?? "SuperAdmin", "RoleUpdated", $"Updated role '{current.Name}' (RequireMfa={requireMfa}).", actorRole: "SuperAdmin", resourceType: "Role", resourceId: roleId);
            }
            return result.MatchedCount > 0;
        }

        public async Task<bool> PatchRoleAsync(string roleId, object request)
        {
            var role = await _mongoDb.Roles.Find(r => r.Id == roleId).FirstOrDefaultAsync();
            if (role == null || request == null) return false;

            try
            {
                var json = JsonSerializer.Serialize(request);
                var patchDict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);

                if (patchDict == null || patchDict.Count == 0) return false;

                var updates = new List<UpdateDefinition<Role>>();

                foreach (var kvp in patchDict)
                {
                    if (kvp.Key.Equals("name", StringComparison.OrdinalIgnoreCase) && kvp.Value.ValueKind == JsonValueKind.String)
                    {
                        var newName = kvp.Value.GetString();
                        if (string.IsNullOrWhiteSpace(newName) || IdentityDomainRules.IsReservedSystemRoleName(newName)) return false;
                        var duplicate = await _mongoDb.Roles.Find(r => r.Name.ToLower() == newName.ToLower() && r.Id != roleId).AnyAsync();
                        if (duplicate) return false;
                        updates.Add(Builders<Role>.Update.Set(r => r.Name, newName));
                    }
                    else if (kvp.Key.Equals("description", StringComparison.OrdinalIgnoreCase))
                    {
                        var desc = kvp.Value.ValueKind == JsonValueKind.Null ? null : kvp.Value.GetString();
                        updates.Add(Builders<Role>.Update.Set(r => r.Description, desc));
                    }
                }

                if (updates.Count == 0) return false;

                var result = await _mongoDb.Roles.UpdateOneAsync(r => r.Id == roleId, Builders<Role>.Update.Combine(updates));
                if (result.MatchedCount > 0 && _securityStampService != null)
                    await _securityStampService.InvalidateRbacGenerationAsync();
                return result.MatchedCount > 0;
            }
            catch
            {
                return false;
            }
        }

        public async Task<bool> DeleteRoleAsync(string roleId, string? actorUserId = null)
        {
            var role = await _mongoDb.Roles.Find(r => r.Id == roleId).FirstOrDefaultAsync();
            if (role == null || role.IsSystem) return false;

            var usersWithRole = await _mongoDb.Users.Find(u => u.AssignedRoleIds.Contains(roleId) && !u.IsDeleted).AnyAsync();
            if (usersWithRole)
                return false;

            var result = await _mongoDb.Roles.DeleteOneAsync(r => r.Id == roleId);
            if (result.DeletedCount > 0)
            {
                if (_securityStampService != null)
                    await _securityStampService.InvalidateRbacGenerationAsync();
                if (_auditService != null)
                    await _auditService.LogAuditAsync(actorUserId ?? "SuperAdmin", "RoleDeleted", $"Deleted custom role '{role.Name}'.", actorRole: "SuperAdmin", resourceType: "Role", resourceId: roleId);
            }
            return result.DeletedCount > 0;
        }

        // ==========================================
        // 2. USER-ROLE MAPPING
        // ==========================================

        public async Task<bool> AssignRoleToUserAsync(string roleId, string userId, string? actorUserId = null)
        {
            var role = await _mongoDb.Roles.Find(r => r.Id == roleId).FirstOrDefaultAsync();
            if (role == null) return false;

            var user = await _mongoDb.Users.Find(u => (u.UserId == userId || u.Id == userId) && !u.IsDeleted).FirstOrDefaultAsync();
            if (user == null) return false;

            var update = Builders<User>.Update.AddToSet(u => u.AssignedRoleIds, roleId);
            // If promoted to a mandatory-MFA role while not yet enrolled, immediately revoke active sessions!
            if (role.RequireMfa && !user.MfaEnabled)
            {
                update = update
                    .Set(u => u.SecurityStamp, AuthSecurityStampService.NewStamp())
                    .Set(u => u.Sessions, new List<ActiveSession>());
            }

            var result = await _mongoDb.Users.UpdateOneAsync(
                u => (u.UserId == userId || u.Id == userId) && !u.IsDeleted,
                update);

            if (result.MatchedCount > 0)
            {
                if (_securityStampService != null)
                    await _securityStampService.InvalidateUserAsync(user.UserId);
                if (_auditService != null)
                    await _auditService.LogAuditAsync(actorUserId ?? "SuperAdmin", "RoleAssignedToUser", $"Assigned role '{role.Name}' to user {user.UserId}.", actorRole: "SuperAdmin", resourceType: "User", resourceId: user.UserId);
            }
            return result.MatchedCount > 0;
        }

        public async Task<bool> RemoveRoleFromUserAsync(string roleId, string userId, string? actorUserId = null)
        {
            var role = await _mongoDb.Roles.Find(r => r.Id == roleId).FirstOrDefaultAsync();
            var update = Builders<User>.Update.Pull(u => u.AssignedRoleIds, roleId);
            var result = await _mongoDb.Users.UpdateOneAsync(
                u => (u.UserId == userId || u.Id == userId) && !u.IsDeleted,
                update);

            if (result.ModifiedCount > 0)
            {
                if (_securityStampService != null)
                    await _securityStampService.InvalidateUserAsync(userId);
                if (_auditService != null)
                    await _auditService.LogAuditAsync(actorUserId ?? "SuperAdmin", "RoleRemovedFromUser", $"Removed role '{role?.Name ?? roleId}' from user {userId}.", actorRole: "SuperAdmin", resourceType: "User", resourceId: userId);
            }
            return result.ModifiedCount > 0;
        }

        // ==========================================
        // 3. ROLE-PERMISSION MAPPING
        // ==========================================

        public async Task<List<Permission>?> GetRolePermissionsAsync(string roleId)
        {
            var role = await _mongoDb.Roles.Find(r => r.Id == roleId).FirstOrDefaultAsync();
            if (role == null) return null;

            if (role.PermissionIds == null || !role.PermissionIds.Any())
                return new List<Permission>();

            return await _mongoDb.Permissions
                .Find(p => role.PermissionIds.Contains(p.Id))
                .ToListAsync();
        }

        public async Task<bool> AssignPermissionsToRoleAsync(string roleId, List<string> permissionIds, string? actorUserId = null)
        {
            var roleExists = await _mongoDb.Roles.Find(r => r.Id == roleId).AnyAsync();
            if (!roleExists) return false;

            var existingPermissions = await _mongoDb.Permissions
                .Find(p => permissionIds.Contains(p.Id))
                .Project(p => p.Id)
                .ToListAsync();

            if (!existingPermissions.Any()) return false;

            var update = Builders<Role>.Update
                .AddToSetEach(r => r.PermissionIds, existingPermissions)
                .Set(r => r.UpdatedAtUtc, DateTime.UtcNow);
            var result = await _mongoDb.Roles.UpdateOneAsync(r => r.Id == roleId, update);
            if (result.MatchedCount > 0)
            {
                if (_securityStampService != null)
                    await _securityStampService.InvalidateRbacGenerationAsync();
                if (_auditService != null)
                    await _auditService.LogAuditAsync(actorUserId ?? "SuperAdmin", "RolePermissionsAssigned", $"Added {existingPermissions.Count} permission(s) to role {roleId}.", actorRole: "SuperAdmin", resourceType: "Role", resourceId: roleId);
            }
            return result.MatchedCount > 0;
        }

        public async Task<bool> ReplacePermissionsOnRoleAsync(string roleId, List<string> permissionIds, string? actorUserId = null)
        {
            var role = await _mongoDb.Roles.Find(r => r.Id == roleId).FirstOrDefaultAsync();
            if (role == null) return false;

            var validIds = permissionIds.Count > 0
                ? await _mongoDb.Permissions.Find(p => permissionIds.Contains(p.Id)).Project(p => p.Id).ToListAsync()
                : new List<string>();

            var result = await _mongoDb.Roles.UpdateOneAsync(
                r => r.Id == roleId,
                Builders<Role>.Update
                    .Set(r => r.PermissionIds, validIds.Distinct().ToList())
                    .Set(r => r.UpdatedAtUtc, DateTime.UtcNow));

            if (result.MatchedCount > 0)
            {
                if (_securityStampService != null)
                    await _securityStampService.InvalidateRbacGenerationAsync();
                if (_auditService != null)
                    await _auditService.LogAuditAsync(actorUserId ?? "SuperAdmin", "RolePermissionsReplaced", $"Synced {validIds.Count} permission(s) on role '{role.Name}'.", actorRole: "SuperAdmin", resourceType: "Role", resourceId: roleId);
            }
            return result.MatchedCount > 0;
        }

        public async Task<bool> RemovePermissionFromRoleAsync(string roleId, string permissionId, string? actorUserId = null)
        {
            var update = Builders<Role>.Update
                .Pull(r => r.PermissionIds, permissionId)
                .Set(r => r.UpdatedAtUtc, DateTime.UtcNow);
            var result = await _mongoDb.Roles.UpdateOneAsync(r => r.Id == roleId, update);
            if (result.ModifiedCount > 0)
            {
                if (_securityStampService != null)
                    await _securityStampService.InvalidateRbacGenerationAsync();
                if (_auditService != null)
                    await _auditService.LogAuditAsync(actorUserId ?? "SuperAdmin", "RolePermissionRemoved", $"Removed permission {permissionId} from role {roleId}.", actorRole: "SuperAdmin", resourceType: "Role", resourceId: roleId);
            }
            return result.ModifiedCount > 0;
        }

        private async Task RevokeUnenrolledRoleMembersAsync(string roleId)
        {
            var filter = Builders<User>.Filter.And(
                Builders<User>.Filter.AnyEq(u => u.AssignedRoleIds, roleId),
                Builders<User>.Filter.Eq(u => u.MfaEnabled, false),
                Builders<User>.Filter.Eq(u => u.IsDeleted, false));
            var users = await _mongoDb.Users.Find(filter).Project(u => u.UserId).ToListAsync();
            foreach (var uid in users)
            {
                await _mongoDb.Users.UpdateOneAsync(
                    u => u.UserId == uid,
                    Builders<User>.Update
                        .Set(u => u.SecurityStamp, AuthSecurityStampService.NewStamp())
                        .Set(u => u.Sessions, new List<ActiveSession>()));
                if (_securityStampService != null)
                    await _securityStampService.InvalidateUserAsync(uid);
            }
        }
    }
}