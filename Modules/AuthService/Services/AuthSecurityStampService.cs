using AuthService.Models;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using Microsoft.EntityFrameworkCore;
using MongoDB.Driver;

namespace AuthService.Services;

public sealed class CachedUserSecuritySnapshot
{
    public string UserId { get; set; } = string.Empty;
    public string SecurityStamp { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    public bool IsDeleted { get; set; }
    public bool IsLocked { get; set; }
    public DateTime? LockoutEnd { get; set; }
    public bool RequiresPasswordReset { get; set; }
    public string Role { get; set; } = string.Empty;
}

public sealed class CachedPermissionsEnvelope
{
    public List<string> Permissions { get; set; } = new();
}

/// <summary>
/// Manages distributed user security stamp caching (auth:sec:{userId}) and RBAC permission caching
/// (auth:perms:v{gen}:{userId}) with O(1) invalidation and safe MongoDB fallback.
/// </summary>
public sealed class AuthSecurityStampService : ITokenSecurityValidator
{
    private static readonly TimeSpan SecurityCacheTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PermissionsCacheTtl = TimeSpan.FromMinutes(2);

    private readonly MongoDbService _mongoDb;
    private readonly IPlatformCache? _cache;
    private readonly IDbContextFactory<PlatformRelationalDbContext>? _dbFactory;

    public AuthSecurityStampService(
        MongoDbService mongoDb,
        IPlatformCache? cache = null,
        IDbContextFactory<PlatformRelationalDbContext>? dbFactory = null)
    {
        _mongoDb = mongoDb;
        _cache = cache;
        _dbFactory = dbFactory;
    }

    public static string NewStamp() => Guid.NewGuid().ToString("N");

    private static string SecurityKey(string userId) => $"auth:sec:{userId}";

    public async Task<string> EnsureUserStampAsync(User user, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(user.SecurityStamp))
            return user.SecurityStamp;

        var generated = NewStamp();
        var filter = Builders<User>.Filter.And(
            Builders<User>.Filter.Eq(u => u.UserId, user.UserId),
            Builders<User>.Filter.Or(
                Builders<User>.Filter.Eq(u => u.SecurityStamp, null),
                Builders<User>.Filter.Eq(u => u.SecurityStamp, string.Empty)));

        var updated = await _mongoDb.Users.FindOneAndUpdateAsync(
            filter,
            Builders<User>.Update.Set(u => u.SecurityStamp, generated),
            new FindOneAndUpdateOptions<User> { ReturnDocument = ReturnDocument.After },
            cancellationToken);

        var stamp = !string.IsNullOrWhiteSpace(updated?.SecurityStamp)
            ? updated.SecurityStamp
            : (await _mongoDb.Users.Find(u => u.UserId == user.UserId)
                .Project(u => u.SecurityStamp)
                .FirstOrDefaultAsync(cancellationToken)) ?? generated;

        user.SecurityStamp = stamp;
        await InvalidateUserAsync(user.UserId, cancellationToken);
        return stamp;
    }

    public async Task InvalidateUserAsync(string? userId, CancellationToken cancellationToken = default)
    {
        if (_cache == null || string.IsNullOrWhiteSpace(userId))
            return;

        await _cache.RemoveAsync(SecurityKey(userId), cancellationToken);
        var gen = await _cache.GetGenerationAsync("rbac", cancellationToken);
        await _cache.RemoveAsync($"auth:perms:v{gen}:{userId}", cancellationToken);
        await _cache.RemoveAsync($"auth:effperms:v{gen}:{userId}", cancellationToken);
    }

    public async Task InvalidateRbacGenerationAsync(CancellationToken cancellationToken = default)
    {
        if (_cache == null)
            return;

        await _cache.IncrementGenerationAsync("rbac", cancellationToken);
    }

    public async Task<bool> IsTokenValidAsync(
        string userId,
        string? securityStamp,
        string? jti,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return false;

        CachedUserSecuritySnapshot? snapshot;
        if (_cache != null)
        {
            snapshot = await _cache.GetOrCreateAsync(
                SecurityKey(userId),
                ct => LoadSecuritySnapshotAsync(userId, ct),
                SecurityCacheTtl,
                cancellationToken);
        }
        else
        {
            snapshot = await LoadSecuritySnapshotAsync(userId, cancellationToken);
        }

        if (snapshot == null || snapshot.IsDeleted || !snapshot.IsActive || snapshot.RequiresPasswordReset)
            return false;

        if (snapshot.IsLocked && snapshot.LockoutEnd > DateTime.UtcNow)
            return false;

        if (!string.IsNullOrEmpty(snapshot.SecurityStamp) &&
            !string.Equals(snapshot.SecurityStamp, securityStamp, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(jti))
        {
            if (_cache != null)
            {
                var revokedCached = await _cache.GetAsync<string>($"auth:revoked_jti:{jti}", cancellationToken);
                if (!string.IsNullOrEmpty(revokedCached))
                    return false;

                var validCached = await _cache.GetAsync<string>($"auth:valid_jti:{jti}", cancellationToken);
                if (!string.IsNullOrEmpty(validCached))
                    return true;
            }

            if (_dbFactory != null)
            {
                await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
                if (await db.RevokedTokens.AnyAsync(r => r.Jti == jti, cancellationToken))
                {
                    if (_cache != null)
                    {
                        await _cache.RemoveAsync($"auth:valid_jti:{jti}", cancellationToken);
                        await _cache.SetAsync($"auth:revoked_jti:{jti}", "1", TimeSpan.FromMinutes(30), cancellationToken);
                    }
                    return false;
                }

                if (_cache != null)
                    await _cache.SetAsync($"auth:valid_jti:{jti}", "1", TimeSpan.FromMinutes(3), cancellationToken);
            }
        }

        return true;
    }

    public async Task<List<string>> GetEffectivePermissionsAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return new List<string>();

        if (_cache != null)
        {
            var gen = await _cache.GetGenerationAsync("rbac", cancellationToken);
            var envelope = await _cache.GetOrCreateAsync(
                $"auth:perms:v{gen}:{userId}",
                async ct => new CachedPermissionsEnvelope
                {
                    Permissions = await LoadEffectivePermissionsAsync(userId, ct)
                },
                PermissionsCacheTtl,
                cancellationToken);
            return envelope?.Permissions ?? new List<string>();
        }

        return await LoadEffectivePermissionsAsync(userId, cancellationToken);
    }

    private async Task<CachedUserSecuritySnapshot?> LoadSecuritySnapshotAsync(string userId, CancellationToken ct)
    {
        return await _mongoDb.Users
            .Find(u => u.UserId == userId)
            .Project(u => new CachedUserSecuritySnapshot
            {
                UserId = u.UserId,
                SecurityStamp = u.SecurityStamp,
                IsActive = u.IsActive,
                IsDeleted = u.IsDeleted,
                IsLocked = u.IsLocked,
                LockoutEnd = u.LockoutEnd,
                RequiresPasswordReset = u.RequiresPasswordReset,
                Role = u.Role.ToString()
            })
            .FirstOrDefaultAsync(ct);
    }

    private async Task<List<string>> LoadEffectivePermissionsAsync(string userId, CancellationToken ct)
    {
        var user = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync(ct);
        if (user == null)
            return new List<string>();

        var result = new HashSet<string>(user.Permissions ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        if (user.AssignedRoleIds != null && user.AssignedRoleIds.Count > 0)
        {
            var roles = await _mongoDb.Roles.Find(r => user.AssignedRoleIds.Contains(r.Id)).ToListAsync(ct);
            var permIds = roles.SelectMany(r => r.PermissionIds).Distinct().ToList();
            if (permIds.Count > 0)
            {
                var perms = await _mongoDb.Permissions.Find(p => permIds.Contains(p.Id)).ToListAsync(ct);
                foreach (var perm in perms)
                {
                    if (!string.IsNullOrWhiteSpace(perm.Name))
                        result.Add(perm.Name);
                }
            }
        }

        return result.ToList();
    }
}
