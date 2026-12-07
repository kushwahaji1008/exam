using AuthService.Models;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using ExamPlatform.BuildingBlocks.Security;
using Microsoft.EntityFrameworkCore;
using MongoDB.Driver;

namespace AuthService.Services;

/// <summary>
/// Synchronizes core identity directory records into PostgreSQL/SQL (auth_sec.user_directory)
/// and manages distributed JWT JTI revocation alongside Redis caching.
/// </summary>
public sealed class AuthRelationalSyncService
{
    private readonly IDbContextFactory<PlatformRelationalDbContext>? _dbFactory;
    private readonly MongoDbService _mongoDb;
    private readonly IPlatformCache? _cache;

    public AuthRelationalSyncService(
        MongoDbService mongoDb,
        IDbContextFactory<PlatformRelationalDbContext>? dbFactory = null,
        IPlatformCache? cache = null)
    {
        _mongoDb = mongoDb;
        _dbFactory = dbFactory;
        _cache = cache;
    }

    public static string HashPassword(string password) => Argon2PasswordHasher.HashPassword(password);

    public static bool VerifyPassword(string password, string? storedHash, out bool needsUpgradeToArgon2)
    {
        needsUpgradeToArgon2 = false;
        if (string.IsNullOrWhiteSpace(password) || string.IsNullOrWhiteSpace(storedHash))
            return false;

        if (Argon2PasswordHasher.IsArgon2idHash(storedHash))
            return Argon2PasswordHasher.VerifyPassword(password, storedHash, out needsUpgradeToArgon2);

        // Legacy BCrypt compatibility with transparent Argon2id upgrade on successful login
        try
        {
            var valid = BCrypt.Net.BCrypt.Verify(password, storedHash);
            if (valid) needsUpgradeToArgon2 = true;
            return valid;
        }
        catch
        {
            return false;
        }
    }

    public async Task SyncUserAsync(User user, CancellationToken ct = default)
    {
        if (_dbFactory == null || string.IsNullOrWhiteSpace(user.UserId))
            return;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var normalizedEmail = (user.EmailNormalized ?? user.Email).Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(normalizedEmail))
            normalizedEmail = $"{user.UserId}@placeholder.local";

        var roll = string.IsNullOrWhiteSpace(user.RollNumber) ? $"REG-{user.UserId}" : user.RollNumber.Trim();
        var lang = ExamPlatform.BuildingBlocks.Common.LanguageNormalizer.Normalize(user.PreferredExamLanguage);

        var existing = await db.UserDirectory.FirstOrDefaultAsync(u => u.UserId == user.UserId, ct);
        if (existing == null)
        {
            db.UserDirectory.Add(new SqlUserDirectory
            {
                UserId = user.UserId,
                EmailNormalized = normalizedEmail,
                FullName = user.FullName,
                Role = user.Role.ToString(),
                ProfilePicture = user.ProfilePicture,
                IsActive = user.IsActive,
                IsApproved = user.IsApproved,
                IsDeleted = user.IsDeleted,
                RollNumber = roll,
                PreferredExamLanguage = lang,
                CreatedByUserId = user.CreatedByUserId,
                UpdatedAtUtc = DateTime.UtcNow
            });
        }
        else
        {
            existing.EmailNormalized = normalizedEmail;
            existing.FullName = user.FullName;
            existing.Role = user.Role.ToString();
            existing.ProfilePicture = user.ProfilePicture;
            existing.IsActive = user.IsActive;
            existing.IsApproved = user.IsApproved;
            existing.IsDeleted = user.IsDeleted;
            existing.RollNumber = roll;
            existing.PreferredExamLanguage = lang;
            if (!string.IsNullOrWhiteSpace(user.CreatedByUserId))
                existing.CreatedByUserId = user.CreatedByUserId;
            existing.UpdatedAtUtc = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
    }

    public async Task EnsureUserByIdAsync(string userId, CancellationToken ct = default)
    {
        if (_dbFactory == null || string.IsNullOrWhiteSpace(userId))
            return;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var exists = await db.UserDirectory.AnyAsync(u => u.UserId == userId, ct);
        if (exists) return;

        var mongoUser = await _mongoDb.Users.Find(u => u.UserId == userId).FirstOrDefaultAsync(ct);
        if (mongoUser != null)
            await SyncUserAsync(mongoUser, ct);
    }

    public async Task SyncUserByIdAsync(string userId, CancellationToken ct = default)
    {
        if (_dbFactory == null || string.IsNullOrWhiteSpace(userId))
            return;

        var mongoUser = await _mongoDb.Users.Find(u => u.UserId == userId).FirstOrDefaultAsync(ct);
        if (mongoUser != null)
            await SyncUserAsync(mongoUser, ct);
    }

    public async Task RevokeJtiAsync(
        string jti,
        string userId,
        DateTime expiresAtUtc,
        string reason = "Logout",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(jti))
            return;

        var ttl = expiresAtUtc - DateTime.UtcNow;
        if (ttl <= TimeSpan.Zero)
            ttl = TimeSpan.FromHours(2);

        if (_cache != null)
        {
            await _cache.RemoveAsync($"auth:valid_jti:{jti}", ct);
            await _cache.SetAsync($"auth:revoked_jti:{jti}", "1", ttl, ct);
        }

        if (_dbFactory != null && !string.IsNullOrWhiteSpace(userId))
        {
            await EnsureUserByIdAsync(userId, ct);
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var exists = await db.RevokedTokens.AnyAsync(t => t.Jti == jti, ct);
            if (!exists)
            {
                db.RevokedTokens.Add(new SqlRevokedToken
                {
                    Jti = jti,
                    UserId = userId,
                    Reason = reason,
                    ExpiresAtUtc = expiresAtUtc,
                    RevokedAtUtc = DateTime.UtcNow
                });
                await db.SaveChangesAsync(ct);
            }
        }
    }

    public async Task<bool> IsJtiRevokedAsync(string? jti, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(jti))
            return false;

        if (_cache != null)
        {
            var cached = await _cache.GetAsync<string>($"auth:revoked_jti:{jti}", ct);
            if (!string.IsNullOrEmpty(cached))
                return true;
        }

        if (_dbFactory != null)
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var revoked = await db.RevokedTokens.AnyAsync(t => t.Jti == jti, ct);
            if (revoked && _cache != null)
                await _cache.SetAsync($"auth:revoked_jti:{jti}", "1", TimeSpan.FromMinutes(30), ct);
            return revoked;
        }

        return false;
    }
}
