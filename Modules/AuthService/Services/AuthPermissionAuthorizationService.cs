using AuthService.Models;
using ExamPlatform.BuildingBlocks.Abstractions;
using MongoDB.Driver;

namespace AuthService.Services;

/// <summary>
/// Live backend dynamic RBAC evaluator supporting multiple custom roles, per-user Allow/Deny overrides
/// (explicit Deny always wins), and mandatory 2FA policy resolution.
/// </summary>
public sealed class AuthPermissionAuthorizationService : IPermissionAuthorizationService
{
    private static readonly string[] AdminBaselinePermissions =
    {
        PlatformPermissions.DashboardView,
        PlatformPermissions.DashboardAnalyticsView,
        PlatformPermissions.UsersView,
        PlatformPermissions.UsersCreate,
        PlatformPermissions.UsersEdit,
        PlatformPermissions.UsersSuspend,
        PlatformPermissions.UsersActivate,
        PlatformPermissions.MonitoringUsersView,
        PlatformPermissions.MonitoringSessionsView,
        PlatformPermissions.MonitoringActivityView,
        PlatformPermissions.SecurityAuditView,
        PlatformPermissions.ReportsView
    };

    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(2);

    private readonly MongoDbService _mongoDb;
    private readonly IPlatformCache? _cache;
    private readonly ISecurityPolicyProvider? _policyProvider;

    public AuthPermissionAuthorizationService(
        MongoDbService mongoDb,
        IPlatformCache? cache = null,
        ISecurityPolicyProvider? policyProvider = null)
    {
        _mongoDb = mongoDb;
        _cache = cache;
        _policyProvider = policyProvider;
    }

    public async Task<bool> HasPermissionAsync(
        string userId,
        string permission,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(permission))
            return false;

        var effective = await GetEffectivePermissionsAsync(userId, cancellationToken);
        if (effective.IsSuperAdmin)
            return true;

        return effective.EffectivePermissions.Contains(permission, StringComparer.OrdinalIgnoreCase)
               || effective.EffectivePermissions.Contains(PlatformPermissions.Wildcard, StringComparer.Ordinal);
    }

    public async Task<EffectivePermissionResult> GetEffectivePermissionsAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return new EffectivePermissionResult(string.Empty, "Unknown", Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), false, false, false);

        if (_cache != null)
        {
            var gen = await _cache.GetGenerationAsync("rbac", cancellationToken);
            var cached = await _cache.GetOrCreateAsync<EffectivePermissionResult>(
                $"auth:effperms:v{gen}:{userId}",
                async ct => await ComputeEffectiveAsync(userId, ct),
                CacheTtl,
                cancellationToken);
            if (cached != null) return cached;
        }

        return await ComputeEffectiveAsync(userId, cancellationToken);
    }

    public async Task<bool> RequiresMandatoryMfaAsync(User user, CancellationToken ct = default)
    {
        if (user.Role == UserRole.SuperAdmin || user.MfaReenrollmentRequired)
            return true;

        if (user.Role == UserRole.Admin)
        {
            if (_policyProvider == null) return true;
            var policy = await _policyProvider.GetPolicyAsync(ct);
            return policy.EnforceAdminMfa;
        }

        if (user.AssignedRoleIds != null && user.AssignedRoleIds.Count > 0)
        {
            var hasMandatoryRole = await _mongoDb.Roles
                .Find(r => user.AssignedRoleIds.Contains(r.Id) && r.RequireMfa)
                .AnyAsync(ct);
            if (hasMandatoryRole)
                return true;
        }

        return false;
    }

    public async Task<bool> RequiresMandatoryMfaByUserIdAsync(string userId, CancellationToken ct = default)
    {
        var user = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync(ct);
        if (user == null) return false;
        return await RequiresMandatoryMfaAsync(user, ct);
    }

    private async Task<EffectivePermissionResult> ComputeEffectiveAsync(string userId, CancellationToken ct)
    {
        var user = await _mongoDb.Users
            .Find(u => u.UserId == userId && !u.IsDeleted)
            .FirstOrDefaultAsync(ct);

        if (user == null)
            return new EffectivePermissionResult(userId, "Unknown", Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), false, false, false);

        var isSuperAdmin = user.Role == UserRole.SuperAdmin;
        var assignedRoleIds = user.AssignedRoleIds ?? new List<string>();
        var roles = assignedRoleIds.Count > 0
            ? await _mongoDb.Roles.Find(r => assignedRoleIds.Contains(r.Id)).ToListAsync(ct)
            : new List<Role>();

        var roleNames = roles.Select(r => r.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var mandatoryMfa = await RequiresMandatoryMfaAsync(user, ct);

        if (isSuperAdmin)
        {
            var allPerms = PlatformPermissions.All.Select(p => p.Name).Prepend(PlatformPermissions.Wildcard).ToArray();
            return new EffectivePermissionResult(
                user.UserId, user.Role.ToString(), assignedRoleIds, roleNames, allPerms, true, true, user.MfaEnabled);
        }

        var allows = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (user.Role == UserRole.Admin)
        {
            foreach (var p in AdminBaselinePermissions)
                allows.Add(p);
        }

        var permIds = roles.SelectMany(r => r.PermissionIds ?? new List<string>()).Distinct().ToList();
        if (permIds.Count > 0)
        {
            var perms = await _mongoDb.Permissions
                .Find(p => permIds.Contains(p.Id))
                .ToListAsync(ct);
            foreach (var p in perms)
            {
                if (!string.IsNullOrWhiteSpace(p.Name))
                    allows.Add(p.Name);
            }
        }

        foreach (var p in user.Permissions ?? new List<string>())
            if (!string.IsNullOrWhiteSpace(p)) allows.Add(p);

        foreach (var p in user.DirectPermissionAllows ?? new List<string>())
            if (!string.IsNullOrWhiteSpace(p)) allows.Add(p);

        var denies = new HashSet<string>(user.DirectPermissionDenies ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        var now = DateTime.UtcNow;

        foreach (var ov in user.PermissionOverrides ?? new List<UserPermissionOverrideItem>())
        {
            if (ov.ExpiresAtUtc.HasValue && ov.ExpiresAtUtc.Value <= now)
                continue;
            if (string.IsNullOrWhiteSpace(ov.PermissionName))
                continue;

            if (string.Equals(ov.Effect, "Deny", StringComparison.OrdinalIgnoreCase))
                denies.Add(ov.PermissionName);
            else
                allows.Add(ov.PermissionName);
        }

        // Explicit Deny always wins for privilege safety
        allows.ExceptWith(denies);
        // Never allow wildcard via non-SuperAdmin grants
        allows.Remove(PlatformPermissions.Wildcard);

        return new EffectivePermissionResult(
            user.UserId,
            user.Role.ToString(),
            assignedRoleIds,
            roleNames,
            allows.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray(),
            false,
            mandatoryMfa,
            user.MfaEnabled);
    }
}
