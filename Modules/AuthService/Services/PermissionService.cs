using MongoDB.Driver;
using AuthService.Models;

namespace AuthService.Services
{
    public class PermissionService
    {
        private readonly MongoDbService _mongoDb;
        private readonly AuthSecurityStampService? _securityStampService;
        private readonly AuditService? _auditService;

        public PermissionService(
            MongoDbService mongoDb,
            AuthSecurityStampService? securityStampService = null,
            AuditService? auditService = null)
        {
            _mongoDb = mongoDb;
            _securityStampService = securityStampService;
            _auditService = auditService;
        }

        // ==========================================
        // PERMISSION CRUD OPERATIONS
        // ==========================================

        public async Task<List<Permission>> GetAllPermissionsAsync()
        {
            return await _mongoDb.Permissions.Find(_ => true).SortBy(p => p.Category).ThenBy(p => p.Name).ToListAsync();
        }

        public async Task<(bool Success, string Message, string? PermissionId)> CreatePermissionAsync(CreatePermissionRequest request, string? actorUserId = null)
        {
            var exists = await _mongoDb.Permissions.Find(p => p.Name.ToLower() == request.Name.Trim().ToLower()).AnyAsync();
            if (exists) return (false, "A permission with this name already exists.", null);

            var permission = new Permission
            {
                Name = request.Name.Trim(),
                Category = string.IsNullOrWhiteSpace(request.Category) ? "Custom" : request.Category.Trim(),
                Description = request.Description,
                IsSystem = false,
                CreatedAtUtc = DateTime.UtcNow
            };

            await _mongoDb.Permissions.InsertOneAsync(permission);
            if (_securityStampService != null)
                await _securityStampService.InvalidateRbacGenerationAsync();
            if (_auditService != null)
                await _auditService.LogAuditAsync(actorUserId ?? "SuperAdmin", "PermissionCreated", $"Created custom permission '{permission.Name}' in category '{permission.Category}'.", actorRole: "SuperAdmin", resourceType: "Permission", resourceId: permission.Id);
            return (true, "Permission created successfully.", permission.Id);
        }

        public async Task<Permission?> GetPermissionByIdAsync(string permissionId)
        {
            return await _mongoDb.Permissions.Find(p => p.Id == permissionId).FirstOrDefaultAsync();
        }

        public async Task<bool> UpdatePermissionAsync(string permissionId, UpdatePermissionRequest request, string? actorUserId = null)
        {
            var current = await _mongoDb.Permissions.Find(p => p.Id == permissionId).FirstOrDefaultAsync();
            if (current == null) return false;
            if (current.IsSystem && !string.Equals(current.Name, request.Name.Trim(), StringComparison.OrdinalIgnoreCase))
                return false;

            var existingPermission = await _mongoDb.Permissions.Find(p => p.Name.ToLower() == request.Name.Trim().ToLower() && p.Id != permissionId).AnyAsync();
            if (existingPermission) return false;

            var update = Builders<Permission>.Update
                .Set(p => p.Name, current.IsSystem ? current.Name : request.Name.Trim())
                .Set(p => p.Category, string.IsNullOrWhiteSpace(request.Category) ? current.Category : request.Category.Trim())
                .Set(p => p.Description, request.Description);

            var result = await _mongoDb.Permissions.UpdateOneAsync(p => p.Id == permissionId, update);
            if (result.MatchedCount > 0)
            {
                if (_securityStampService != null)
                    await _securityStampService.InvalidateRbacGenerationAsync();
                if (_auditService != null)
                    await _auditService.LogAuditAsync(actorUserId ?? "SuperAdmin", "PermissionUpdated", $"Updated permission '{current.Name}'.", actorRole: "SuperAdmin", resourceType: "Permission", resourceId: permissionId);
            }
            return result.MatchedCount > 0;
        }

        public async Task<bool> DeletePermissionAsync(string permissionId, string? actorUserId = null)
        {
            var perm = await _mongoDb.Permissions.Find(p => p.Id == permissionId).FirstOrDefaultAsync();
            if (perm == null || perm.IsSystem) return false;

            var isPermissionInUse = await _mongoDb.Roles.Find(r => r.PermissionIds.Contains(permissionId)).AnyAsync();
            if (isPermissionInUse)
                return false;

            var result = await _mongoDb.Permissions.DeleteOneAsync(p => p.Id == permissionId);
            if (result.DeletedCount > 0)
            {
                if (_securityStampService != null)
                    await _securityStampService.InvalidateRbacGenerationAsync();
                if (_auditService != null)
                    await _auditService.LogAuditAsync(actorUserId ?? "SuperAdmin", "PermissionDeleted", $"Deleted permission '{perm.Name}'.", actorRole: "SuperAdmin", resourceType: "Permission", resourceId: permissionId);
            }
            return result.DeletedCount > 0;
        }
    }
}