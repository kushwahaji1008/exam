using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using AuthService.Domain;
using AuthService.Models;
using ExamPlatform.BuildingBlocks.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AuthService.Services
{
    public class UserService
    {
        private readonly MongoDbService _mongoDb;
        private readonly AuditService? _auditService;
        private readonly AuthSecurityStampService? _securityStampService;
        private readonly AuthRelationalSyncService? _relationalSync;
        private readonly ISecurityPolicyProvider? _policyProvider;
        private readonly ISecurityAlertSink? _alertSink;

        public UserService(
            MongoDbService mongoDb,
            AuditService? auditService = null,
            AuthSecurityStampService? securityStampService = null,
            AuthRelationalSyncService? relationalSync = null,
            ISecurityPolicyProvider? policyProvider = null,
            ISecurityAlertSink? alertSink = null)
        {
            _mongoDb = mongoDb;
            _auditService = auditService;
            _securityStampService = securityStampService;
            _relationalSync = relationalSync;
            _policyProvider = policyProvider;
            _alertSink = alertSink;
        }

        public async Task<bool> WouldLeaveNoActiveSuperAdminAsync(string targetUserId)
        {
            var target = await _mongoDb.Users.Find(u => u.UserId == targetUserId && !u.IsDeleted).FirstOrDefaultAsync();
            if (target == null || target.Role != UserRole.SuperAdmin || !target.IsActive || target.IsLocked)
                return false;

            var otherCount = await _mongoDb.Users.CountDocumentsAsync(u =>
                u.UserId != targetUserId &&
                u.Role == UserRole.SuperAdmin &&
                !u.IsDeleted &&
                u.IsActive &&
                !u.IsLocked);
            return otherCount == 0;
        }

        // ==========================================
        // 1. CORE CRUD OPERATIONS
        // ==========================================

        public async Task<object> GetAllUsersAsync(UserFilterRequest filter, bool restrictToStudentAndTeacher = false)
        {
            var page = Math.Max(1, filter.Page);
            var pageSize = Math.Clamp(filter.PageSize, 1, 100);

            var builder = Builders<User>.Filter;
            var mongoFilter = builder.Eq(u => u.IsDeleted, false);

            if (restrictToStudentAndTeacher)
            {
                mongoFilter &= builder.In(u => u.Role, new[] { UserRole.Student, UserRole.Teacher });
            }

            if (!string.IsNullOrWhiteSpace(filter.SearchQuery))
            {
                var escaped = Regex.Escape(filter.SearchQuery.Trim());
                var searchFilter = builder.Or(
                    builder.Regex(u => u.Email, new BsonRegularExpression(escaped, "i")),
                    builder.Regex(u => u.FullName, new BsonRegularExpression(escaped, "i")),
                    builder.Regex(u => u.UserId, new BsonRegularExpression(escaped, "i"))
                );
                mongoFilter &= searchFilter;
            }

            if (filter.Role.HasValue)
            {
                mongoFilter &= builder.Eq(u => u.Role, filter.Role.Value);
            }

            if (filter.IsActive.HasValue)
            {
                mongoFilter &= builder.Eq(u => u.IsActive, filter.IsActive.Value);
            }

            var totalRecords = await _mongoDb.Users.CountDocumentsAsync(mongoFilter);

            var users = await _mongoDb.Users.Find(mongoFilter)
                .SortByDescending(u => u.CreatedAt)
                .Skip((page - 1) * pageSize)
                .Limit(pageSize)
                .ToListAsync();

            return new
            {
                TotalRecords = totalRecords,
                Page = page,
                PageSize = pageSize,
                TotalPages = (int)Math.Ceiling(totalRecords / (double)pageSize),
                Data = users.Select(AuthenticationService.ToUserDto).ToList()
            };
        }

        public async Task<(bool Success, string Message, string? UserId)> CreateUserAsync(CreateUserAdminRequest request, string? createdByUserId = null)
        {
            if (_policyProvider != null)
            {
                var policy = await _policyProvider.GetPolicyAsync();
                var (pwOk, pwErr) = IdentityDomainRules.ValidatePasswordPolicy(
                    request.Password, policy.PasswordMinLength, policy.PasswordRequireUppercase,
                    policy.PasswordRequireLowercase, policy.PasswordRequireDigit, policy.PasswordRequireSymbol);
                if (!pwOk) return (false, pwErr ?? "Password does not satisfy security policy.", null);
            }

            var trimmedEmail = (request.Email ?? string.Empty).Trim();
            var normalizedEmail = IdentityDomainRules.NormalizeIdentifier(trimmedEmail);
            var normalizedUserName = IdentityDomainRules.NormalizeIdentifier(normalizedEmail.Split('@')[0]);
            var exists = await _mongoDb.Users.Find(u => (u.EmailNormalized == normalizedEmail || u.Email == normalizedEmail || u.Email == trimmedEmail) && !u.IsDeleted).AnyAsync();
            if (!exists)
            {
                var regex = new BsonRegularExpression($"^{Regex.Escape(trimmedEmail)}$", "i");
                exists = await _mongoDb.Users.Find(Builders<User>.Filter.And(
                    Builders<User>.Filter.Eq(u => u.IsDeleted, false),
                    Builders<User>.Filter.Regex(u => u.Email, regex))).AnyAsync();
            }
            if (exists) return (false, "User with this email already exists.", null);

            string uniqueNineDigitId = string.Empty;
            bool isIdUnique = false;
            while (!isIdUnique)
            {
                uniqueNineDigitId = RandomNumberGenerator.GetInt32(100_000_000, 1_000_000_000).ToString();
                var idExists = await _mongoDb.Users.Find(u => u.UserId == uniqueNineDigitId).AnyAsync();
                if (!idExists) isIdUnique = true;
            }

            var user = new User
            {
                UserId = uniqueNineDigitId,
                Email = normalizedEmail,
                EmailNormalized = normalizedEmail,
                UserName = normalizedUserName,
                UserNameNormalized = normalizedUserName,
                PasswordHash = AuthRelationalSyncService.HashPassword(request.Password),
                FullName = request.FullName,
                Role = request.Role,
                RollNumber = $"REG-{uniqueNineDigitId}",
                PreferredExamLanguage = "en",
                CreatedByUserId = createdByUserId,
                IsActive = request.IsActive,
                IsEmailVerified = request.IsEmailVerified,
                IsApproved = true,
                CreatedAt = DateTime.UtcNow,
                Sessions = new List<ActiveSession>()
            };

            await _mongoDb.Users.InsertOneAsync(user);
            if (_relationalSync != null)
                await _relationalSync.SyncUserAsync(user);

            if (_auditService != null)
                await _auditService.LogAuditAsync(user.UserId, "UserCreatedByAdmin", $"Admin created user {user.Email} with role {user.Role}");

            return (true, "User created successfully.", user.UserId);
        }

        public async Task<UserRole?> GetUserRoleAsync(string userId)
        {
            return await _mongoDb.Users
                .Find(u => u.UserId == userId && !u.IsDeleted)
                .Project(u => (UserRole?)u.Role)
                .FirstOrDefaultAsync();
        }

        public async Task<User?> GetUserByIdAsync(string userId)
        {
            var user = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            if (user != null)
            {
                user.PasswordHash = string.Empty;
                user.MfaSecret = null;
                user.MfaPendingSecret = null;
                user.MfaRecoveryCodes = new List<string>();
                user.MfaRecoveryCodeHashes = new List<string>();
                user.Otp = null;
                user.OtpExpiry = null;
                user.OtpAttemptCount = 0;
                user.PendingEmail = null;
                user.PhoneOtp = null;
                user.PhoneOtpExpiry = null;
                user.PhoneOtpAttemptCount = 0;
                user.Sessions = new List<ActiveSession>();
            }
            return user;
        }

        public async Task<bool> UpdateUserAsync(string userId, UpdateUserAdminRequest request, string? actorUserId = null)
        {
            var existing = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            if (existing == null) return false;

            if (existing.Role == UserRole.SuperAdmin && (request.Role != UserRole.SuperAdmin || !request.IsActive))
            {
                if (await WouldLeaveNoActiveSuperAdminAsync(userId))
                    return false;
            }

            var beforeJson = JsonSerializer.Serialize(new { existing.FullName, Role = existing.Role.ToString(), existing.IsActive, existing.IsEmailVerified });
            var update = Builders<User>.Update
                .Set(u => u.FullName, request.FullName)
                .Set(u => u.Role, request.Role)
                .Set(u => u.IsActive, request.IsActive)
                .Set(u => u.IsEmailVerified, request.IsEmailVerified);

            // Role change (including promotion triggering mandatory 2FA!) or deactivation immediately revokes active sessions
            if (!request.IsActive || existing.Role != request.Role)
            {
                update = update
                    .Set(u => u.SecurityStamp, AuthSecurityStampService.NewStamp())
                    .Set(u => u.Sessions, new List<ActiveSession>());
            }

            var result = await _mongoDb.Users.UpdateOneAsync(u => u.UserId == userId && !u.IsDeleted, update);
            if (result.MatchedCount > 0)
            {
                if (_securityStampService != null)
                    await _securityStampService.InvalidateUserAsync(userId);
                if (_relationalSync != null)
                    await _relationalSync.SyncUserByIdAsync(userId);
                if (_auditService != null)
                {
                    var afterJson = JsonSerializer.Serialize(new { request.FullName, Role = request.Role.ToString(), request.IsActive, request.IsEmailVerified });
                    await _auditService.LogAuditAsync(actorUserId ?? userId, "UserUpdatedByAdmin", $"Updated user {userId} profile/status/role ({existing.Role} -> {request.Role})", actorRole: "Admin", resourceType: "User", resourceId: userId, beforeJson: beforeJson, afterJson: afterJson);
                }
            }

            return result.MatchedCount > 0;
        }

        public async Task<bool> PatchUserAsync(string userId, object request)
        {
            var user = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            if (user == null || request == null) return false;

            try
            {
                var json = JsonSerializer.Serialize(request);
                var patchDict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);
                if (patchDict == null || patchDict.Count == 0) return false;

                var updates = new List<UpdateDefinition<User>>();

                foreach (var kvp in patchDict)
                {
                    var key = kvp.Key.ToLowerInvariant();
                    var val = kvp.Value;

                    switch (key)
                    {
                        case "fullname" when val.ValueKind == JsonValueKind.String:
                            updates.Add(Builders<User>.Update.Set(u => u.FullName, val.GetString() ?? user.FullName));
                            break;
                        case "phone":
                            var updatedPhone = val.ValueKind == JsonValueKind.Null ? null : val.GetString();
                            updates.Add(Builders<User>.Update.Set(u => u.Phone, updatedPhone));
                            if (!string.Equals(user.Phone?.Trim(), updatedPhone?.Trim(), StringComparison.Ordinal))
                            {
                                updates.Add(Builders<User>.Update.Set(u => u.IsPhoneVerified, false));
                                updates.Add(Builders<User>.Update.Set(u => u.PhoneOtp, null));
                                updates.Add(Builders<User>.Update.Set(u => u.PhoneOtpExpiry, null));
                                updates.Add(Builders<User>.Update.Set(u => u.PhoneOtpAttemptCount, 0));
                            }
                            break;
                        case "gender" when val.ValueKind == JsonValueKind.String:
                            updates.Add(Builders<User>.Update.Set(u => u.Gender, val.GetString() ?? string.Empty));
                            break;
                        case "dateofbirth":
                            if (val.ValueKind == JsonValueKind.Null)
                                updates.Add(Builders<User>.Update.Set(u => u.DateOfBirth, null));
                            else if (val.ValueKind == JsonValueKind.String && val.TryGetDateTime(out var dob))
                                updates.Add(Builders<User>.Update.Set(u => u.DateOfBirth, dob));
                            break;
                        case "profilepicture":
                            updates.Add(Builders<User>.Update.Set(u => u.ProfilePicture, val.ValueKind == JsonValueKind.Null ? null : val.GetString()));
                            break;
                        case "isactive" when val.ValueKind == JsonValueKind.True || val.ValueKind == JsonValueKind.False:
                            var active = val.GetBoolean();
                            if (!active && await WouldLeaveNoActiveSuperAdminAsync(userId))
                                return false;
                            updates.Add(Builders<User>.Update.Set(u => u.IsActive, active));
                            if (!active)
                            {
                                updates.Add(Builders<User>.Update.Set(u => u.SecurityStamp, AuthSecurityStampService.NewStamp()));
                                updates.Add(Builders<User>.Update.Set(u => u.Sessions, new List<ActiveSession>()));
                            }
                            break;
                        case "isemailverified" when val.ValueKind == JsonValueKind.True || val.ValueKind == JsonValueKind.False:
                            updates.Add(Builders<User>.Update.Set(u => u.IsEmailVerified, val.GetBoolean()));
                            break;
                        case "requirespasswordreset" when val.ValueKind == JsonValueKind.True || val.ValueKind == JsonValueKind.False:
                            var requiresReset = val.GetBoolean();
                            updates.Add(Builders<User>.Update.Set(u => u.RequiresPasswordReset, requiresReset));
                            if (requiresReset)
                                updates.Add(Builders<User>.Update.Set(u => u.SecurityStamp, AuthSecurityStampService.NewStamp()));
                            break;
                    }
                }

                if (updates.Count == 0) return false;

                var result = await _mongoDb.Users.UpdateOneAsync(
                    u => u.UserId == userId && !u.IsDeleted,
                    Builders<User>.Update.Combine(updates));

                if (result.MatchedCount > 0)
                {
                    if (_securityStampService != null)
                        await _securityStampService.InvalidateUserAsync(userId);
                    if (_relationalSync != null)
                        await _relationalSync.SyncUserByIdAsync(userId);
                    if (_auditService != null)
                        await _auditService.LogAuditAsync(userId, "UserPatchedByAdmin", "Admin patched allowed user fields.");
                }

                return result.MatchedCount > 0;
            }
            catch
            {
                return false;
            }
        }

        public async Task<bool> ApproveUserAsync(string userId)
        {
            var update = Builders<User>.Update.Set(u => u.IsApproved, true);

            var result = await _mongoDb.Users.UpdateOneAsync(
                u => u.UserId == userId && !u.IsDeleted && !u.IsApproved,
                update
            );

            if (result.ModifiedCount > 0)
            {
                if (_relationalSync != null)
                    await _relationalSync.SyncUserByIdAsync(userId);
                if (_auditService != null)
                    await _auditService.LogAuditAsync(userId, "UserApproved", "Account approved by admin.");
            }

            return result.ModifiedCount > 0;
        }

        public async Task<bool> DeleteUserAsync(string userId, string? actorUserId = null)
        {
            if (await WouldLeaveNoActiveSuperAdminAsync(userId))
                return false;

            var update = Builders<User>.Update
                .Set(u => u.IsDeleted, true)
                .Set(u => u.IsActive, false)
                .Set(u => u.SecurityStamp, AuthSecurityStampService.NewStamp())
                .Set(u => u.Sessions, new List<ActiveSession>());

            var result = await _mongoDb.Users.UpdateOneAsync(u => u.UserId == userId && !u.IsDeleted, update);
            if (result.ModifiedCount > 0)
            {
                if (_securityStampService != null)
                    await _securityStampService.InvalidateUserAsync(userId);
                if (_relationalSync != null)
                    await _relationalSync.SyncUserByIdAsync(userId);
                if (_auditService != null)
                    await _auditService.LogAuditAsync(actorUserId ?? userId, "UserDeleted", $"Account {userId} soft-deleted by admin.", resourceType: "User", resourceId: userId);
            }

            return result.ModifiedCount > 0;
        }

        // ==========================================
        // 2. ACCOUNT STATUS MANAGEMENT
        // ==========================================

        public async Task<bool> SetUserActiveStatusAsync(string userId, bool isActive, string? actorUserId = null)
        {
            if (!isActive && await WouldLeaveNoActiveSuperAdminAsync(userId))
                return false;

            var update = Builders<User>.Update.Set(u => u.IsActive, isActive);
            if (!isActive)
            {
                update = update
                    .Set(u => u.SecurityStamp, AuthSecurityStampService.NewStamp())
                    .Set(u => u.Sessions, new List<ActiveSession>());
            }
            else
            {
                update = update
                    .Set(u => u.SuspendedReason, null)
                    .Set(u => u.SuspendedAtUtc, null)
                    .Set(u => u.SuspendedByUserId, null);
            }

            var result = await _mongoDb.Users.UpdateOneAsync(u => u.UserId == userId && !u.IsDeleted, update);
            if (result.MatchedCount > 0)
            {
                if (_securityStampService != null)
                    await _securityStampService.InvalidateUserAsync(userId);
                if (_relationalSync != null)
                    await _relationalSync.SyncUserByIdAsync(userId);
                if (_auditService != null)
                    await _auditService.LogAuditAsync(actorUserId ?? userId, isActive ? "UserActivated" : "UserDeactivated", $"Account {userId} active state set to {isActive}", resourceType: "User", resourceId: userId);
            }

            return result.MatchedCount > 0;
        }

        public async Task<bool> SuspendUserAsync(string userId, string? reason, string? actorUserId = null)
        {
            if (await WouldLeaveNoActiveSuperAdminAsync(userId))
                return false;

            var update = Builders<User>.Update
                .Set(u => u.IsActive, false)
                .Set(u => u.SuspendedReason, string.IsNullOrWhiteSpace(reason) ? "Suspended by administrator" : reason.Trim())
                .Set(u => u.SuspendedAtUtc, DateTime.UtcNow)
                .Set(u => u.SuspendedByUserId, actorUserId)
                .Set(u => u.SecurityStamp, AuthSecurityStampService.NewStamp())
                .Set(u => u.Sessions, new List<ActiveSession>());

            var result = await _mongoDb.Users.UpdateOneAsync(u => u.UserId == userId && !u.IsDeleted, update);
            if (result.MatchedCount > 0)
            {
                if (_securityStampService != null)
                    await _securityStampService.InvalidateUserAsync(userId);
                if (_relationalSync != null)
                    await _relationalSync.SyncUserByIdAsync(userId);
                if (_auditService != null)
                {
                    await _auditService.LogSecurityEventAsync(userId, "AccountSuspended", "Warning", $"Account suspended: {reason ?? "Admin action"}");
                    await _auditService.LogAuditAsync(actorUserId ?? userId, "UserSuspended", $"Suspended user {userId}: {reason ?? "No reason provided"}", resourceType: "User", resourceId: userId);
                }
            }
            return result.MatchedCount > 0;
        }

        public async Task<bool> SetUserLockStatusAsync(string userId, bool isLocked, string? actorUserId = null)
        {
            if (isLocked && await WouldLeaveNoActiveSuperAdminAsync(userId))
                return false;

            var update = Builders<User>.Update
                .Set(u => u.IsLocked, isLocked)
                .Set(u => u.FailedLoginAttempts, 0);

            if (isLocked)
            {
                update = update.Set(u => u.LockoutEnd, DateTime.UtcNow.AddYears(100))
                               .Set(u => u.SecurityStamp, AuthSecurityStampService.NewStamp())
                               .Set(u => u.Sessions, new List<ActiveSession>());
            }
            else
            {
                update = update.Set(u => u.LockoutEnd, null);
            }

            var result = await _mongoDb.Users.UpdateOneAsync(u => u.UserId == userId && !u.IsDeleted, update);
            if (result.MatchedCount > 0)
            {
                if (_securityStampService != null)
                    await _securityStampService.InvalidateUserAsync(userId);
                if (_auditService != null)
                    await _auditService.LogSecurityEventAsync(userId, isLocked ? "AccountLockedByAdmin" : "AccountUnlockedByAdmin", isLocked ? "Warning" : "Info", $"Admin set lock={isLocked}");
            }

            return result.MatchedCount > 0;
        }

        public async Task<bool> GrantPermissionOverrideAsync(string userId, GrantUserPermissionRequest req, string actorUserId)
        {
            var effect = string.Equals(req.Effect, "Deny", StringComparison.OrdinalIgnoreCase) ? "Deny" : "Allow";
            var permName = req.PermissionName.Trim();
            if (string.IsNullOrWhiteSpace(permName) || permName == "*")
                return false;

            var user = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            if (user == null) return false;

            var overrides = (user.PermissionOverrides ?? new List<UserPermissionOverrideItem>())
                .Where(o => !string.Equals(o.PermissionName, permName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            overrides.Add(new UserPermissionOverrideItem
            {
                PermissionName = permName,
                Effect = effect,
                Reason = req.Reason,
                GrantedByUserId = actorUserId,
                ExpiresAtUtc = req.ExpiresAtUtc,
                CreatedAtUtc = DateTime.UtcNow
            });

            var result = await _mongoDb.Users.UpdateOneAsync(
                u => u.UserId == userId && !u.IsDeleted,
                Builders<User>.Update.Set(u => u.PermissionOverrides, overrides));

            if (result.MatchedCount > 0)
            {
                if (_securityStampService != null)
                    await _securityStampService.InvalidateUserAsync(userId);
                if (_auditService != null)
                    await _auditService.LogAuditAsync(actorUserId, "UserPermissionOverrideSet", $"Set {effect} override for '{permName}' on user {userId}.", actorRole: "SuperAdmin", resourceType: "User", resourceId: userId);
            }
            return result.MatchedCount > 0;
        }

        public async Task<bool> RevokePermissionOverrideAsync(string userId, string permissionName, string actorUserId)
        {
            var user = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            if (user == null) return false;

            var permName = permissionName.Trim();
            var overrides = (user.PermissionOverrides ?? new List<UserPermissionOverrideItem>())
                .Where(o => !string.Equals(o.PermissionName, permName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var allows = (user.DirectPermissionAllows ?? new List<string>())
                .Where(p => !string.Equals(p, permName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var denies = (user.DirectPermissionDenies ?? new List<string>())
                .Where(p => !string.Equals(p, permName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var legacyPerms = (user.Permissions ?? new List<string>())
                .Where(p => !string.Equals(p, permName, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var result = await _mongoDb.Users.UpdateOneAsync(
                u => u.UserId == userId && !u.IsDeleted,
                Builders<User>.Update
                    .Set(u => u.PermissionOverrides, overrides)
                    .Set(u => u.DirectPermissionAllows, allows)
                    .Set(u => u.DirectPermissionDenies, denies)
                    .Set(u => u.Permissions, legacyPerms));

            if (result.MatchedCount > 0)
            {
                if (_securityStampService != null)
                    await _securityStampService.InvalidateUserAsync(userId);
                if (_auditService != null)
                    await _auditService.LogAuditAsync(actorUserId, "UserPermissionOverrideRevoked", $"Revoked override '{permName}' on user {userId}.", actorRole: "SuperAdmin", resourceType: "User", resourceId: userId);
            }
            return result.MatchedCount > 0;
        }

        public async Task<List<Role>> GetUserRolesAsync(string userId)
        {
            var user = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            if (user == null || user.AssignedRoleIds == null || user.AssignedRoleIds.Count == 0)
                return new List<Role>();
            return await _mongoDb.Roles.Find(r => user.AssignedRoleIds.Contains(r.Id)).ToListAsync();
        }

        // ==========================================
        // 3. SECURITY & VERIFICATION
        // ==========================================

        public async Task<bool> ForcePasswordResetAsync(string userId)
        {
            var update = Builders<User>.Update
                .Set(u => u.RequiresPasswordReset, true)
                .Set(u => u.SecurityStamp, AuthSecurityStampService.NewStamp())
                .Set(u => u.Sessions, new List<ActiveSession>());

            var result = await _mongoDb.Users.UpdateOneAsync(u => u.UserId == userId && !u.IsDeleted, update);
            if (result.MatchedCount > 0)
            {
                if (_securityStampService != null)
                    await _securityStampService.InvalidateUserAsync(userId);
                if (_auditService != null)
                    await _auditService.LogSecurityEventAsync(userId, "ForcePasswordReset", "Warning", "Admin forced password reset and terminated active sessions.");
            }

            return result.MatchedCount > 0;
        }

        public async Task<bool> VerifyUserEmailManuallyAsync(string userId)
        {
            var update = Builders<User>.Update
                .Set(u => u.IsEmailVerified, true)
                .Set(u => u.Otp, null)
                .Set(u => u.OtpExpiry, null)
                .Set(u => u.OtpAttemptCount, 0);

            var result = await _mongoDb.Users.UpdateOneAsync(u => u.UserId == userId && !u.IsDeleted, update);
            if (result.MatchedCount > 0 && _auditService != null)
                await _auditService.LogAuditAsync(userId, "EmailVerifiedByAdmin", "Admin manually verified email.");

            return result.MatchedCount > 0;
        }

        public async Task<bool> ResetUserMfaAsync(string userId, string? actorUserId = null)
        {
            var update = Builders<User>.Update
                .Set(u => u.MfaEnabled, false)
                .Set(u => u.MfaSecret, null)
                .Set(u => u.MfaPendingSecret, null)
                .Set(u => u.MfaRecoveryCodes, new List<string>())
                .Set(u => u.MfaRecoveryCodeHashes, new List<string>())
                .Set(u => u.LastTotpTimeStep, null)
                .Set(u => u.SecurityStamp, AuthSecurityStampService.NewStamp())
                .Set(u => u.Sessions, new List<ActiveSession>());

            var result = await _mongoDb.Users.UpdateOneAsync(u => u.UserId == userId && !u.IsDeleted, update);
            if (result.MatchedCount > 0)
            {
                if (_securityStampService != null)
                    await _securityStampService.InvalidateUserAsync(userId);
                if (_auditService != null)
                {
                    await _auditService.LogSecurityEventAsync(userId, "MfaResetByAdmin", "Warning", $"MFA reset for user {userId}; all sessions revoked.");
                    await _auditService.LogAuditAsync(actorUserId ?? userId, "MfaResetByAdmin", $"Reset MFA and revoked sessions for user {userId}.", resourceType: "UserSecurity", resourceId: userId);
                }
            }

            return result.MatchedCount > 0;
        }

        /// <summary>
        /// Refuses/rejects a user's current MFA setup, immediately revokes all active sessions,
        /// and sets MfaReenrollmentRequired = true so the user MUST create a new authenticator setup
        /// on their next login (even for normally optional roles).
        /// </summary>
        public async Task<bool> RefuseUserMfaAsync(string userId, string actorUserId, string? reason = null)
        {
            var now = DateTime.UtcNow;
            var cleanReason = string.IsNullOrWhiteSpace(reason)
                ? "Your previous 2FA setup was refused by a SuperAdmin. Please create a new authenticator setup."
                : reason.Trim();
            if (cleanReason.Length > 500)
                cleanReason = cleanReason[..500];

            var target = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            if (target == null) return false;

            var update = Builders<User>.Update
                .Set(u => u.MfaEnabled, false)
                .Set(u => u.MfaSecret, null)
                .Set(u => u.MfaPendingSecret, null)
                .Set(u => u.MfaMethod, "TOTP")
                .Set(u => u.MfaRecoveryCodes, new List<string>())
                .Set(u => u.MfaRecoveryCodeHashes, new List<string>())
                .Set(u => u.LastTotpTimeStep, null)
                .Set(u => u.MfaReenrollmentRequired, true)
                .Set(u => u.MfaRejectedReason, cleanReason)
                .Set(u => u.MfaRejectedAtUtc, now)
                .Set(u => u.MfaRejectedByUserId, actorUserId)
                .Set(u => u.SecurityStamp, AuthSecurityStampService.NewStamp())
                .Set(u => u.Sessions, new List<ActiveSession>());

            var result = await _mongoDb.Users.UpdateOneAsync(u => u.UserId == userId && !u.IsDeleted, update);
            if (result.MatchedCount == 0) return false;

            // Cancel any outstanding pre-auth challenges for this user
            await _mongoDb.MfaChallenges.DeleteManyAsync(c => c.UserId == userId);

            if (_securityStampService != null)
                await _securityStampService.InvalidateUserAsync(userId);
            if (_relationalSync != null)
                await _relationalSync.SyncUserByIdAsync(userId);
            if (_auditService != null)
            {
                await _auditService.LogSecurityEventAsync(userId, "MfaRefusedBySuperAdmin", "Warning", $"MFA refused by SuperAdmin {actorUserId}; re-enrollment forced. Reason: {cleanReason}");
                await _auditService.LogAuditAsync(
                    actorUserId,
                    "MfaRefusedBySuperAdmin",
                    $"Refused 2FA for user {userId} and forced fresh re-enrollment. Reason: {cleanReason}",
                    actorRole: "SuperAdmin",
                    resourceType: "UserSecurity",
                    resourceId: userId,
                    afterJson: JsonSerializer.Serialize(new { mfaEnabled = false, mfaReenrollmentRequired = true, reason = cleanReason }));
            }
            if (_alertSink != null)
            {
                await _alertSink.RaiseAlertAsync(new PendingSecurityAlert(
                    "MfaRefused",
                    "Medium",
                    "2FA Setup Refused — Re-Enrollment Required",
                    $"SuperAdmin {actorUserId} refused 2FA for user {userId}. Sessions revoked; user must re-enroll on next login.",
                    UserId: userId,
                    Endpoint: "/api/v1/security/2fa/users/{userId}/refuse"));
            }

            return true;
        }

        public async Task<bool> RevokeAllUserSessionsAsync(string userId)
        {
            var update = Builders<User>.Update
                .Set(u => u.SecurityStamp, AuthSecurityStampService.NewStamp())
                .Set(u => u.Sessions, new List<ActiveSession>());
            var result = await _mongoDb.Users.UpdateOneAsync(u => u.UserId == userId && !u.IsDeleted, update);
            if (result.MatchedCount > 0)
            {
                if (_securityStampService != null)
                    await _securityStampService.InvalidateUserAsync(userId);
                if (_auditService != null)
                    await _auditService.LogSecurityEventAsync(userId, "AllSessionsRevokedByAdmin", "Info", "Admin revoked all sessions.");
            }

            return result.MatchedCount > 0;
        }

        // ==========================================
        // 4. AUDIT & ACTIVITY
        // ==========================================

        public async Task<List<ActiveSession>?> GetUserSessionsAsync(string userId)
        {
            var user = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            if (user == null) return null;

            return user.Sessions.Where(s => s.Expiry > DateTime.UtcNow).ToList();
        }

        public async Task<object?> GetUserActivityLogsAsync(string userId)
        {
            var userExists = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).AnyAsync();
            if (!userExists) return null;

            var logs = await _mongoDb.AuditLogs
                .Find(a => a.UserId == userId)
                .SortByDescending(a => a.Timestamp)
                .Limit(50)
                .ToListAsync();

            return logs.Select(l => new
            {
                id = l.Id,
                action = l.ActionType,
                details = l.Details,
                timestamp = l.Timestamp,
                ipAddress = l.IpAddress,
                userAgent = l.UserAgent
            }).ToList();
        }
    }
}
