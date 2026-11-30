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

        public RoleService(MongoDbService mongoDb, AuthSecurityStampService? securityStampService = null)
        {
            _mongoDb = mongoDb;
            _securityStampService = securityStampService;
        }

        // ==========================================
        // 1. CORE ROLE CRUD OPERATIONS
        // ==========================================

        public async Task<List<Role>> GetAllRolesAsync()
        {
            return await _mongoDb.Roles.Find(_ => true).ToListAsync();
        }

        public async Task<(bool Success, string Message, string? RoleId)> CreateRoleAsync(CreateRoleRequest request)
        {
            if (IdentityDomainRules.IsReservedSystemRoleName(request.Name))
                return (false, "Cannot create custom roles matching reserved built-in system roles.", null);

            // Check if role name already exists
            var exists = await _mongoDb.Roles.Find(r => r.Name.ToLower() == request.Name.ToLower()).AnyAsync();
            if (exists) return (false, "A role with this name already exists.", null);

            var role = new Role
            {
                Name = request.Name,
                Description = request.Description,
                PermissionIds = new List<string>()
            };

            await _mongoDb.Roles.InsertOneAsync(role);
            return (true, "Role created successfully.", role.Id);
        }

        public async Task<Role?> GetRoleByIdAsync(string roleId)
        {
            return await _mongoDb.Roles.Find(r => r.Id == roleId).FirstOrDefaultAsync();
        }

        public async Task<bool> UpdateRoleAsync(string roleId, UpdateRoleRequest request)
        {
            if (IdentityDomainRules.IsReservedSystemRoleName(request.Name))
                return false;

            // Check if another role is already using this name
            var existingRole = await _mongoDb.Roles.Find(r => r.Name.ToLower() == request.Name.ToLower() && r.Id != roleId).AnyAsync();
            if (existingRole) return false; // Name conflict

            var update = Builders<Role>.Update
                .Set(r => r.Name, request.Name)
                .Set(r => r.Description, request.Description);

            var result = await _mongoDb.Roles.UpdateOneAsync(r => r.Id == roleId, update);
            if (result.MatchedCount > 0 && _securityStampService != null)
                await _securityStampService.InvalidateRbacGenerationAsync();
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

        public async Task<bool> DeleteRoleAsync(string roleId)
        {
            // Optional Safety Check: Ensure no users currently hold this role before deleting
            var usersWithRole = await _mongoDb.Users.Find(u => u.AssignedRoleIds.Contains(roleId) && !u.IsDeleted).AnyAsync();
            if (usersWithRole)
            {
                // Refuse to delete if it's currently assigned to active users
                return false; 
            }

            var result = await _mongoDb.Roles.DeleteOneAsync(r => r.Id == roleId);
            return result.DeletedCount > 0;
        }

        // ==========================================
        // 2. USER-ROLE MAPPING
        // ==========================================

        public async Task<bool> AssignRoleToUserAsync(string roleId, string userId)
        {
            var roleExists = await _mongoDb.Roles.Find(r => r.Id == roleId).AnyAsync();
            if (!roleExists) return false;

            var update = Builders<User>.Update.AddToSet(u => u.AssignedRoleIds, roleId);
            var result = await _mongoDb.Users.UpdateOneAsync(
                u => (u.UserId == userId || u.Id == userId) && !u.IsDeleted,
                update);

            if (result.MatchedCount > 0 && _securityStampService != null)
                await _securityStampService.InvalidateUserAsync(userId);
            return result.MatchedCount > 0;
        }

        public async Task<bool> RemoveRoleFromUserAsync(string roleId, string userId)
        {
            var update = Builders<User>.Update.Pull(u => u.AssignedRoleIds, roleId);
            var result = await _mongoDb.Users.UpdateOneAsync(
                u => (u.UserId == userId || u.Id == userId) && !u.IsDeleted,
                update);

            if (result.ModifiedCount > 0 && _securityStampService != null)
                await _securityStampService.InvalidateUserAsync(userId);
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

            // Fetch the actual permission objects based on the IDs stored in the role
            var permissions = await _mongoDb.Permissions
                .Find(p => role.PermissionIds.Contains(p.Id))
                .ToListAsync();

            return permissions;
        }

        public async Task<bool> AssignPermissionsToRoleAsync(string roleId, List<string> permissionIds)
        {
            var roleExists = await _mongoDb.Roles.Find(r => r.Id == roleId).AnyAsync();
            if (!roleExists) return false;

            // Verify that the permission IDs actually exist in the DB (optional but recommended)
            var existingPermissions = await _mongoDb.Permissions
                .Find(p => permissionIds.Contains(p.Id))
                .Project(p => p.Id)
                .ToListAsync();

            if (!existingPermissions.Any()) return false;

            // AddToSetEach ensures no duplicates are added to the PermissionIds array
            var update = Builders<Role>.Update.AddToSetEach(r => r.PermissionIds, existingPermissions);
            var result = await _mongoDb.Roles.UpdateOneAsync(r => r.Id == roleId, update);
            if (result.ModifiedCount > 0 && _securityStampService != null)
                await _securityStampService.InvalidateRbacGenerationAsync();
            
            return result.ModifiedCount > 0;
        }

        public async Task<bool> RemovePermissionFromRoleAsync(string roleId, string permissionId)
        {
            // Pull removes the specific permissionId from the array
            var update = Builders<Role>.Update.Pull(r => r.PermissionIds, permissionId);
            var result = await _mongoDb.Roles.UpdateOneAsync(r => r.Id == roleId, update);
            if (result.ModifiedCount > 0 && _securityStampService != null)
                await _securityStampService.InvalidateRbacGenerationAsync();
            
            return result.ModifiedCount > 0;
        }
    }
}