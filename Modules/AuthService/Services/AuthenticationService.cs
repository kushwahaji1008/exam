using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AuthService.Domain;
using AuthService.Models;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using MongoDB.Bson;
using MongoDB.Driver;

namespace AuthService.Services
{
    public class AuthenticationService
    {
        private const int MaxOtpAttempts = 5;
        private const int MaxFailedLoginAttempts = 5;

        private readonly MongoDbService _mongoDb;
        private readonly IConfiguration _configuration;
        private readonly IEmailService _emailService;
        private readonly AuditService? _auditService;
        private readonly IReferralRewardHandler? _referralRewardHandler;
        private readonly AuthSecurityStampService? _securityStampService;
        private readonly AuthRelationalSyncService? _relationalSync;
        private readonly IDataProtector? _mfaProtector;
        private readonly AuthPermissionAuthorizationService? _permissionService;
        private readonly ISecurityPolicyProvider? _policyProvider;
        private readonly ReauthenticationService? _reauthService;
        private readonly ISecurityAlertSink? _alertSink;
        private readonly IDbContextFactory<PlatformRelationalDbContext>? _dbFactory;
        private readonly IActivityEventRecorder? _activityRecorder;

        public AuthenticationService(
            MongoDbService mongoDb,
            IConfiguration configuration,
            IEmailService emailService,
            AuditService? auditService = null,
            IReferralRewardHandler? referralRewardHandler = null,
            AuthSecurityStampService? securityStampService = null,
            AuthRelationalSyncService? relationalSync = null,
            IDataProtectionProvider? dataProtectionProvider = null,
            AuthPermissionAuthorizationService? permissionService = null,
            ISecurityPolicyProvider? policyProvider = null,
            ReauthenticationService? reauthService = null,
            ISecurityAlertSink? alertSink = null,
            IDbContextFactory<PlatformRelationalDbContext>? dbFactory = null,
            IActivityEventRecorder? activityRecorder = null)
        {
            _mongoDb = mongoDb;
            _configuration = configuration;
            _emailService = emailService;
            _auditService = auditService;
            _referralRewardHandler = referralRewardHandler;
            _securityStampService = securityStampService;
            _relationalSync = relationalSync;
            _mfaProtector = dataProtectionProvider?.CreateProtector("ExamPlatform.AuthService.MfaSecret.v1");
            _permissionService = permissionService;
            _policyProvider = policyProvider;
            _reauthService = reauthService;
            _alertSink = alertSink;
            _dbFactory = dbFactory;
            _activityRecorder = activityRecorder;
        }

        private async Task<SecurityPolicySnapshot> GetPolicyOrDefaultAsync(CancellationToken ct = default)
        {
            if (_policyProvider != null)
                return await _policyProvider.GetPolicyAsync(ct);

            return new SecurityPolicySnapshot(
                true, true, 8, true, true, true, false, 5, 15, 10080, 120, 5, 365, 90, 180, 600, 25, 15, 1500);
        }

        public async Task<bool> IsMandatoryMfaAsync(User user, CancellationToken ct = default)
        {
            if (_permissionService != null)
                return await _permissionService.RequiresMandatoryMfaAsync(user, ct);

            if (user.Role == UserRole.SuperAdmin) return true;
            if (user.Role == UserRole.Admin)
            {
                var policy = await GetPolicyOrDefaultAsync(ct);
                return policy.EnforceAdminMfa;
            }
            if (user.AssignedRoleIds != null && user.AssignedRoleIds.Count > 0)
            {
                return await _mongoDb.Roles.Find(r => user.AssignedRoleIds.Contains(r.Id) && r.RequireMfa).AnyAsync(ct);
            }
            return false;
        }

        private async Task SyncSessionToSqlAsync(string userId, ActiveSession session, bool isActive = true, string? revokedReason = null)
        {
            if (_dbFactory == null) return;
            try
            {
                await using var db = await _dbFactory.CreateDbContextAsync();
                if (_relationalSync != null)
                    await _relationalSync.EnsureUserByIdAsync(userId);
                var existing = await db.UserSessions.FirstOrDefaultAsync(s => s.SessionId == session.SessionId);
                if (existing == null)
                {
                    db.UserSessions.Add(new SqlUserSessionRecord
                    {
                        SessionId = session.SessionId,
                        UserId = userId,
                        RefreshTokenHash = IdentityDomainRules.HashTokenSha256(session.RefreshToken),
                        IpAddress = session.IpAddress,
                        DeviceInfo = session.DeviceInfo,
                        UserAgent = session.UserAgent,
                        StartedAtUtc = session.CreatedAt,
                        LastActivityAtUtc = session.LastActivityAtUtc,
                        ExpiresAtUtc = session.Expiry,
                        IsActive = isActive,
                        MfaVerified = session.MfaVerified,
                        RevokedAtUtc = isActive ? null : DateTime.UtcNow,
                        RevokedReason = revokedReason
                    });
                }
                else
                {
                    existing.LastActivityAtUtc = session.LastActivityAtUtc;
                    existing.IsActive = isActive;
                    existing.MfaVerified = session.MfaVerified;
                    if (!isActive)
                    {
                        existing.RevokedAtUtc = DateTime.UtcNow;
                        existing.RevokedReason = revokedReason;
                    }
                }
                await db.SaveChangesAsync();
            }
            catch
            {
                // Non-fatal telemetry mirror failure
            }
        }

        private async Task MarkAllSqlSessionsRevokedAsync(string userId, string reason)
        {
            if (_dbFactory == null) return;
            try
            {
                await using var db = await _dbFactory.CreateDbContextAsync();
                var active = await db.UserSessions.Where(s => s.UserId == userId && s.IsActive).ToListAsync();
                var now = DateTime.UtcNow;
                foreach (var s in active)
                {
                    s.IsActive = false;
                    s.RevokedAtUtc = now;
                    s.RevokedReason = reason;
                }
                if (active.Count > 0)
                    await db.SaveChangesAsync();
            }
            catch
            {
                // Non-fatal
            }
        }

        private async Task<UserDto> BuildEnrichedUserDtoAsync(User user)
        {
            var dto = ToUserDto(user);
            dto.RequiresMandatoryMfa = await IsMandatoryMfaAsync(user);
            if (_permissionService != null)
            {
                var eff = await _permissionService.GetEffectivePermissionsAsync(user.UserId);
                dto.DynamicRoleNames = eff.DynamicRoleNames.ToList();
                dto.EffectivePermissions = eff.EffectivePermissions.ToList();
                dto.RequiresMandatoryMfa = eff.RequiresMandatoryMfa;
            }
            return dto;
        }

        public async Task<string> CreatePersistedMfaChallengeAsync(string userId, string purpose, string? ipAddress = null, TimeSpan? lifetime = null)
        {
            var rawToken = IdentityDomainRules.GenerateOpaqueToken(32);
            var ttl = lifetime ?? (purpose == "Enroll" ? TimeSpan.FromMinutes(10) : TimeSpan.FromMinutes(5));
            var doc = new MfaChallengeDocument
            {
                Id = Guid.NewGuid().ToString("N"),
                TokenHash = IdentityDomainRules.HashTokenSha256(rawToken),
                UserId = userId,
                Purpose = purpose,
                Method = "TOTP",
                FailedAttempts = 0,
                MaxAttempts = 5,
                ExpiresAtUtc = DateTime.UtcNow.Add(ttl),
                CreatedIp = ipAddress,
                CreatedAtUtc = DateTime.UtcNow
            };
            await _mongoDb.MfaChallenges.InsertOneAsync(doc);
            return rawToken;
        }

        private async Task<(MfaChallengeDocument? Challenge, string? Error)> ValidateChallengeAsync(string? rawToken, string expectedPurpose, string? expectedUserId = null)
        {
            if (string.IsNullOrWhiteSpace(rawToken))
                return (null, "MFA challenge token is required.");

            var hash = IdentityDomainRules.HashTokenSha256(rawToken.Trim());
            var challenge = await _mongoDb.MfaChallenges
                .Find(c => c.TokenHash == hash)
                .FirstOrDefaultAsync();

            if (challenge == null)
                return (null, "Invalid or expired authentication challenge.");

            if (!string.Equals(challenge.Purpose, expectedPurpose, StringComparison.Ordinal))
                return (null, "Authentication challenge does not match requested flow.");

            if (challenge.ConsumedAtUtc.HasValue)
                return (null, "Authentication challenge has already been used.");

            if (challenge.ExpiresAtUtc <= DateTime.UtcNow)
                return (null, "Authentication challenge has expired. Please sign in again.");

            if (challenge.FailedAttempts >= challenge.MaxAttempts)
                return (null, "Maximum verification attempts exceeded for this challenge. Please sign in again.");

            if (!string.IsNullOrWhiteSpace(expectedUserId) && !string.Equals(challenge.UserId, expectedUserId.Trim(), StringComparison.Ordinal))
                return (null, "Authentication challenge does not match user.");

            return (challenge, null);
        }

        private async Task IncrementChallengeFailureAsync(string challengeId)
        {
            await _mongoDb.MfaChallenges.UpdateOneAsync(
                c => c.Id == challengeId,
                Builders<MfaChallengeDocument>.Update.Inc(c => c.FailedAttempts, 1));
        }

        private async Task ConsumeChallengeAsync(string challengeId)
        {
            await _mongoDb.MfaChallenges.UpdateOneAsync(
                c => c.Id == challengeId,
                Builders<MfaChallengeDocument>.Update.Set(c => c.ConsumedAtUtc, DateTime.UtcNow));
        }

        private string ProtectMfaSecret(string base32Secret)
        {
            if (_mfaProtector == null || string.IsNullOrWhiteSpace(base32Secret))
                return base32Secret;
            return "dp:v1:" + _mfaProtector.Protect(base32Secret);
        }

        private string? UnprotectMfaSecret(string? storedSecret)
        {
            if (string.IsNullOrWhiteSpace(storedSecret))
                return storedSecret;
            if (storedSecret.StartsWith("dp:v1:", StringComparison.Ordinal) && _mfaProtector != null)
                return _mfaProtector.Unprotect(storedSecret[6..]);
            return storedSecret;
        }

        private async Task<User?> FindActiveUserByEmailAsync(string rawEmail, bool includePending = false)
        {
            var trimmed = (rawEmail ?? string.Empty).Trim();
            var normalized = IdentityDomainRules.NormalizeIdentifier(trimmed);

            var user = await _mongoDb.Users
                .Find(u => (u.EmailNormalized == normalized ||
                            u.Email == normalized ||
                            u.Email == trimmed ||
                            (includePending && u.PendingEmail == normalized)) && !u.IsDeleted)
                .FirstOrDefaultAsync();
            if (user != null) return user;

            var regex = new BsonRegularExpression($"^{Regex.Escape(trimmed)}$", "i");
            var fb = Builders<User>.Filter;
            var fallbackFilter = includePending
                ? fb.And(fb.Eq(u => u.IsDeleted, false), fb.Or(fb.Regex(u => u.Email, regex), fb.Regex(u => u.PendingEmail, regex)))
                : fb.And(fb.Eq(u => u.IsDeleted, false), fb.Regex(u => u.Email, regex));
            return await _mongoDb.Users.Find(fallbackFilter).FirstOrDefaultAsync();
        }

        // ==========================================
        // 1. REGISTRATION & OTP VERIFICATION
        // ==========================================
        public async Task<(bool Success, string Message)> RegisterAsync(RegisterRequest request)
        {
            if (request.Role == UserRole.Admin || request.Role == UserRole.SuperAdmin)
            {
                return (false, "Security Policy: You cannot self-register as an Admin or SuperAdmin.");
            }

            var policy = await GetPolicyOrDefaultAsync();
            var (pwValid, pwError) = IdentityDomainRules.ValidatePasswordPolicy(
                request.Password, policy.PasswordMinLength, policy.PasswordRequireUppercase,
                policy.PasswordRequireLowercase, policy.PasswordRequireDigit, policy.PasswordRequireSymbol);
            if (!pwValid)
                return (false, pwError ?? "Password does not satisfy security policy.");

            var normalizedEmail = IdentityDomainRules.NormalizeIdentifier(request.Email);
            var normalizedUserName = IdentityDomainRules.NormalizeIdentifier(normalizedEmail.Split('@')[0]);
            var existingUser = await FindActiveUserByEmailAsync(request.Email);

            if (existingUser != null && existingUser.IsEmailVerified)
                return (false, "User with this email is already registered and verified.");

            User? referrer = null;
            if (!string.IsNullOrWhiteSpace(request.ReferralCode))
            {
                var normalizedCode = request.ReferralCode.Trim().ToUpperInvariant();
                referrer = await _mongoDb.Users
                    .Find(u => u.ReferralCode == normalizedCode && !u.IsDeleted && u.IsActive)
                    .FirstOrDefaultAsync();

                if (referrer == null)
                    return (false, "Invalid referral code. Please check the code or leave it blank.");

                if (referrer.Email.Equals(normalizedEmail, StringComparison.OrdinalIgnoreCase))
                    return (false, "You cannot use your own referral code.");
            }

            string generatedOtp = GenerateOtp();
            DateTime expiryTime = DateTime.UtcNow.AddMinutes(10);
            string hashedPassword = AuthRelationalSyncService.HashPassword(request.Password);
            bool isApproved = (request.Role == UserRole.Student);

            if (existingUser != null && !existingUser.IsEmailVerified)
            {
                var referralCode = string.IsNullOrWhiteSpace(existingUser.ReferralCode)
                    ? await GenerateUniqueReferralCodeAsync()
                    : existingUser.ReferralCode;

                var update = Builders<User>.Update
                    .Set(u => u.Email, normalizedEmail)
                    .Set(u => u.EmailNormalized, normalizedEmail)
                    .Set(u => u.UserName, normalizedUserName)
                    .Set(u => u.UserNameNormalized, normalizedUserName)
                    .Set(u => u.Otp, generatedOtp)
                    .Set(u => u.OtpExpiry, expiryTime)
                    .Set(u => u.OtpAttemptCount, 0)
                    .Set(u => u.PasswordHash, hashedPassword)
                    .Set(u => u.FullName, request.FullName)
                    .Set(u => u.Role, request.Role)
                    .Set(u => u.Phone, request.Phone)
                    .Set(u => u.IsApproved, isApproved)
                    .Set(u => u.ReferralCode, referralCode)
                    .Set(u => u.ReferredByUserId, referrer?.UserId)
                    .Set(u => u.ReferredByCode, referrer?.ReferralCode);

                await _mongoDb.Users.UpdateOneAsync(u => u.UserId == existingUser.UserId, update);
            }
            else
            {
                string uniqueNineDigitId = await GenerateUniqueNineDigitUserIdAsync();
                string referralCode = await GenerateUniqueReferralCodeAsync();

                var lang = ExamPlatform.BuildingBlocks.Common.LanguageNormalizer.Normalize(request.PreferredExamLanguage);
                var tz = string.IsNullOrWhiteSpace(request.TimeZoneId) ? "UTC" : request.TimeZoneId.Trim();

                var user = new User
                {
                    UserId = uniqueNineDigitId,
                    Email = normalizedEmail,
                    EmailNormalized = normalizedEmail,
                    UserName = normalizedUserName,
                    UserNameNormalized = normalizedUserName,
                    PasswordHash = hashedPassword,
                    FullName = request.FullName,
                    Phone = request.Phone,
                    Role = request.Role,
                    RollNumber = $"REG-{uniqueNineDigitId}",
                    PreferredExamLanguage = lang,
                    TimeZoneId = tz,
                    CreatedAt = DateTime.UtcNow,
                    IsActive = true,
                    IsEmailVerified = false,
                    IsApproved = isApproved,
                    Otp = generatedOtp,
                    OtpExpiry = expiryTime,
                    OtpAttemptCount = 0,
                    ReferralCode = referralCode,
                    ReferredByUserId = referrer?.UserId,
                    ReferredByCode = referrer?.ReferralCode,
                    Sessions = new List<ActiveSession>()
                };
                await _mongoDb.Users.InsertOneAsync(user);
                if (_relationalSync != null)
                    await _relationalSync.SyncUserAsync(user);
            }

            await SendOtpEmailAsync(normalizedEmail, generatedOtp);
            if (_auditService != null)
                await _auditService.LogAuditAsync(normalizedEmail, "UserRegistered", $"Registration initiated for role {request.Role}");

            string responseMessage = request.Role == UserRole.Teacher
                ? "Registration initiated. Please check your email for the OTP. Note: Teacher accounts require admin approval before full access."
                : "Registration initiated. Please check your email for the OTP.";

            return (true, responseMessage);
        }

        public async Task<(bool Success, string Message, string Token, string RefreshToken, UserDto? User)> VerifyOtpAsync(VerifyOtpRequest request)
        {
            var normalizedEmail = IdentityDomainRules.NormalizeIdentifier(request.Email);
            var user = await FindActiveUserByEmailAsync(request.Email, includePending: true);

            if (user == null) return (false, "User not found.", string.Empty, string.Empty, null);

            bool isPendingEmailChange = !string.IsNullOrEmpty(user.PendingEmail) &&
                                        user.PendingEmail.Equals(normalizedEmail, StringComparison.OrdinalIgnoreCase);

            if (!isPendingEmailChange && user.IsEmailVerified)
                return (false, "Account is already verified. Please login.", string.Empty, string.Empty, null);

            if (string.IsNullOrEmpty(user.Otp) || user.OtpExpiry == null || DateTime.UtcNow > user.OtpExpiry)
                return (false, "Verification code has expired. Please request a new code.", string.Empty, string.Empty, null);

            if (user.OtpAttemptCount >= MaxOtpAttempts)
            {
                await _mongoDb.Users.UpdateOneAsync(u => u.UserId == user.UserId,
                    Builders<User>.Update.Set(u => u.Otp, null).Set(u => u.OtpExpiry, null));
                if (_auditService != null)
                    await _auditService.LogSecurityEventAsync(user.UserId, "OtpBruteForceBlocked", "Warning", "OTP invalidated after too many failed attempts.");
                return (false, "Too many invalid verification attempts. Please request a new code.", string.Empty, string.Empty, null);
            }

            if (user.Otp != request.Otp.Trim())
            {
                await _mongoDb.Users.UpdateOneAsync(u => u.UserId == user.UserId,
                    Builders<User>.Update.Inc(u => u.OtpAttemptCount, 1));
                return (false, "Invalid verification code.", string.Empty, string.Empty, null);
            }

            var updates = new List<UpdateDefinition<User>>
            {
                Builders<User>.Update.Set(u => u.IsEmailVerified, true),
                Builders<User>.Update.Set(u => u.Otp, null),
                Builders<User>.Update.Set(u => u.OtpExpiry, null),
                Builders<User>.Update.Set(u => u.OtpAttemptCount, 0)
            };

            if (isPendingEmailChange && user.PendingEmail != null)
            {
                var verifiedEmail = IdentityDomainRules.NormalizeIdentifier(user.PendingEmail);
                var verifiedUserName = IdentityDomainRules.NormalizeIdentifier(verifiedEmail.Split('@')[0]);
                user.Email = verifiedEmail;
                user.EmailNormalized = verifiedEmail;
                user.UserName = verifiedUserName;
                user.UserNameNormalized = verifiedUserName;
                user.PendingEmail = null;
                updates.Add(Builders<User>.Update.Set(u => u.Email, user.Email));
                updates.Add(Builders<User>.Update.Set(u => u.EmailNormalized, user.EmailNormalized));
                updates.Add(Builders<User>.Update.Set(u => u.UserName, user.UserName));
                updates.Add(Builders<User>.Update.Set(u => u.UserNameNormalized, user.UserNameNormalized));
                updates.Add(Builders<User>.Update.Set(u => u.PendingEmail, null));
            }
            user.IsEmailVerified = true;
            user.ReferralCode = await EnsureReferralCodeAsync(user);

            // Enforce approval/active/MFA/mandatory-MFA status BEFORE issuing session or JWT
            bool mustUseMfa = user.MfaEnabled || await IsMandatoryMfaAsync(user);
            if (!user.IsApproved || !user.IsActive || mustUseMfa)
            {
                await _mongoDb.Users.UpdateOneAsync(u => u.UserId == user.UserId, Builders<User>.Update.Combine(updates));
                if (_relationalSync != null)
                    await _relationalSync.SyncUserByIdAsync(user.UserId);
                if (!isPendingEmailChange && user.IsActive)
                    await TryAwardSignupReferralAsync(user);

                if (_auditService != null)
                    await _auditService.LogAuditAsync(user.UserId, "EmailVerified", isPendingEmailChange ? "Pending email verified." : "Email verified; login deferred until approved/active/MFA completed.");

                var msg = !user.IsApproved
                    ? "Email verified successfully. Your account is pending admin approval."
                    : (!user.IsActive ? "Email verified, but account is deactivated." : "Email verified successfully. Please log in and complete 2FA verification/enrollment.");
                return (true, msg, string.Empty, string.Empty, ToUserDto(user));
            }

            var newSession = CreateSession();
            var activeSessions = CleanupExpiredSessions(user.Sessions);
            activeSessions.Add(newSession);

            updates.Add(Builders<User>.Update.Set(u => u.LastLoginAt, DateTime.UtcNow));
            updates.Add(Builders<User>.Update.Set(u => u.Sessions, activeSessions));

            await _mongoDb.Users.UpdateOneAsync(u => u.UserId == user.UserId, Builders<User>.Update.Combine(updates));
            if (_relationalSync != null)
                await _relationalSync.SyncUserByIdAsync(user.UserId);

            if (!isPendingEmailChange)
                await TryAwardSignupReferralAsync(user);

            if (_auditService != null)
                await _auditService.LogAuditAsync(user.UserId, "EmailVerified", "Email verified and session created.");

            string token = await GenerateJwtTokenAsync(user);
            return (true, "Verification successful.", token, newSession.RefreshToken, ToUserDto(user));
        }

        // ==========================================
        // 2. LOGIN & LOGOUT
        // ==========================================
        public async Task<(bool Success, string Message, string Token, string RefreshToken, UserDto? User)> LoginAsync(LoginRequest request, bool studentOnlyClient = false)
        {
            var normalizedEmail = IdentityDomainRules.NormalizeIdentifier(request.Email);
            var user = await FindActiveUserByEmailAsync(request.Email);

            if (user != null && user.IsLocked && user.LockoutEnd > DateTime.UtcNow)
            {
                if (_auditService != null)
                    await _auditService.LogSecurityEventAsync(user.UserId, "LockedLoginAttempt", "Warning", "Login attempt while account locked.");
                return (false, $"Account locked until {user.LockoutEnd:u}. Try again later.", string.Empty, string.Empty, null);
            }

            if (user == null || !AuthRelationalSyncService.VerifyPassword(request.Password, user.PasswordHash, out var needsArgonUpgrade))
            {
                if (user != null) await HandleFailedLoginAttempt(user);
                return (false, "Invalid email or password", string.Empty, string.Empty, null);
            }

            if (needsArgonUpgrade)
            {
                var upgradedHash = AuthRelationalSyncService.HashPassword(request.Password);
                await _mongoDb.Users.UpdateOneAsync(
                    u => u.UserId == user.UserId,
                    Builders<User>.Update.Set(u => u.PasswordHash, upgradedHash));
                user.PasswordHash = upgradedHash;
            }

            if (!user.IsEmailVerified) return (false, "Please verify your email address before logging in.", string.Empty, string.Empty, null);
            if (!user.IsActive) return (false, "Account is deactivated. Contact support.", string.Empty, string.Empty, null);
            if (!user.IsApproved)
            {
                return (false, "Your account is pending admin approval. You can login once an admin approves your profile.", string.Empty, string.Empty, null);
            }
            if (user.RequiresPasswordReset)
            {
                return (false, "Password reset is required before logging in. Please reset your password.", string.Empty, string.Empty, null);
            }
            if (studentOnlyClient && user.Role != UserRole.Student)
            {
                if (_auditService != null)
                    await _auditService.LogSecurityEventAsync(user.UserId, "AndroidNonStudentBlocked", "Warning", $"Blocked non-student role ({user.Role}) from signing in via android-student client.");
                return (false, "STUDENT_ONLY_CLIENT", string.Empty, string.Empty, null);
            }

            if (user.MfaEnabled)
            {
                return (false, "MFA_REQUIRED", string.Empty, string.Empty, await BuildEnrichedUserDtoAsync(user));
            }

            if (await IsMandatoryMfaAsync(user))
            {
                return (false, "MFA_ENROLLMENT_REQUIRED", string.Empty, string.Empty, await BuildEnrichedUserDtoAsync(user));
            }

            user.ReferralCode = await EnsureReferralCodeAsync(user);

            var now = DateTime.UtcNow;
            var policy = await GetPolicyOrDefaultAsync();
            var newSession = CreateSession(policy.SessionTimeoutMinutes, mfaVerified: false);
            var activeSessions = CleanupExpiredSessions(user.Sessions);
            activeSessions.Add(newSession);

            user.EmailNormalized = normalizedEmail;
            user.UserNameNormalized = IdentityDomainRules.NormalizeIdentifier(user.UserName);
            user.LastLoginAt = now;
            user.FailedLoginAttempts = 0;
            user.IsLocked = false;
            user.LockoutEnd = null;
            user.Sessions = activeSessions;

            var update = Builders<User>.Update
                .Set(u => u.EmailNormalized, user.EmailNormalized)
                .Set(u => u.UserNameNormalized, user.UserNameNormalized)
                .Set(u => u.LastLoginAt, user.LastLoginAt)
                .Set(u => u.FailedLoginAttempts, 0)
                .Set(u => u.IsLocked, false)
                .Set(u => u.LockoutEnd, null)
                .Set(u => u.Sessions, activeSessions);

            await _mongoDb.Users.UpdateOneAsync(u => u.UserId == user.UserId, update);
            if (_relationalSync != null)
                await _relationalSync.SyncUserAsync(user);
            await SyncSessionToSqlAsync(user.UserId, newSession, isActive: true);

            if (_auditService != null)
                await _auditService.LogAuditAsync(user.UserId, "UserLoggedIn", $"User logged in (session {newSession.SessionId}).", actorRole: user.Role.ToString());
            if (_activityRecorder != null)
                await _activityRecorder.RecordAsync(user.UserId, user.Role.ToString(), "Login", "/api/v1/auth/login", "Signed in with password", newSession.SessionId);

            string token = await GenerateJwtTokenAsync(user, mfaVerified: false, amr: "pwd");
            return (true, "Login successful", token, newSession.RefreshToken, await BuildEnrichedUserDtoAsync(user));
        }

        public string IssueMfaChallengeToken(string userId) =>
            IdentityDomainRules.CreateMfaChallengeToken(userId, GetRequiredJwtKey());

        public async Task<bool> LogoutAsync(string userId, string? refreshToken = null, string? jti = null, DateTime? accessExpiryUtc = null)
        {
            UpdateResult result;
            if (!string.IsNullOrWhiteSpace(refreshToken))
            {
                var pullUpdate = Builders<User>.Update.PullFilter(u => u.Sessions, s => s.RefreshToken == refreshToken);
                result = await _mongoDb.Users.UpdateOneAsync(u => u.UserId == userId && !u.IsDeleted, pullUpdate);
            }
            else
            {
                var clearUpdate = Builders<User>.Update
                    .Set(u => u.Sessions, new List<ActiveSession>())
                    .Set(u => u.SecurityStamp, AuthSecurityStampService.NewStamp());
                result = await _mongoDb.Users.UpdateOneAsync(u => u.UserId == userId && !u.IsDeleted, clearUpdate);
                if (_securityStampService != null)
                    await _securityStampService.InvalidateUserAsync(userId);
                await MarkAllSqlSessionsRevokedAsync(userId, "Logout");
            }

            if (_relationalSync != null && !string.IsNullOrWhiteSpace(jti))
            {
                await _relationalSync.RevokeJtiAsync(jti, userId, accessExpiryUtc ?? DateTime.UtcNow.AddHours(2), "Logout");
            }

            if (result.MatchedCount > 0 && _auditService != null)
                await _auditService.LogAuditAsync(userId, "UserLoggedOut", string.IsNullOrWhiteSpace(refreshToken) ? "All sessions terminated on logout." : "Single session terminated on logout.");

            return result.MatchedCount > 0;
        }

        // ==========================================
        // 3. PASSWORD MANAGEMENT & REFRESH TOKENS
        // ==========================================
        public async Task<(bool Success, string Message)> ResendOtpAsync(string email, bool isPasswordReset = false)
        {
            var normalizedEmail = IdentityDomainRules.NormalizeIdentifier(email);
            var user = await FindActiveUserByEmailAsync(email, includePending: true);
            if (user == null) return (false, "User not found.");

            bool isPendingEmail = !string.IsNullOrEmpty(user.PendingEmail) &&
                                  user.PendingEmail.Equals(normalizedEmail, StringComparison.OrdinalIgnoreCase);

            if (!isPasswordReset && !isPendingEmail && user.IsEmailVerified)
                return (false, "Account is already verified.");

            string generatedOtp = GenerateOtp();
            var update = Builders<User>.Update
                .Set(u => u.Otp, generatedOtp)
                .Set(u => u.OtpExpiry, DateTime.UtcNow.AddMinutes(10))
                .Set(u => u.OtpAttemptCount, 0);

            await _mongoDb.Users.UpdateOneAsync(u => u.UserId == user.UserId, update);

            await SendOtpEmailAsync(normalizedEmail, generatedOtp, isPasswordReset ? "Password Reset Verification" : "Verify Your Account");
            return (true, "OTP sent successfully. Please check your email.");
        }

        public async Task<(bool Success, string Message)> ResetPasswordAsync(ResetPasswordRequest request)
        {
            var user = await FindActiveUserByEmailAsync(request.Email);
            if (user == null || string.IsNullOrEmpty(user.Otp) || user.OtpExpiry == null || DateTime.UtcNow > user.OtpExpiry)
                return (false, "Invalid or expired verification code.");

            if (user.OtpAttemptCount >= MaxOtpAttempts)
            {
                await _mongoDb.Users.UpdateOneAsync(u => u.UserId == user.UserId,
                    Builders<User>.Update.Set(u => u.Otp, null).Set(u => u.OtpExpiry, null));
                return (false, "Too many invalid attempts. Please request a new reset code.");
            }

            if (user.Otp != request.Otp.Trim())
            {
                await _mongoDb.Users.UpdateOneAsync(u => u.UserId == user.UserId,
                    Builders<User>.Update.Inc(u => u.OtpAttemptCount, 1));
                return (false, "Invalid or expired verification code.");
            }

            var policy = await GetPolicyOrDefaultAsync();
            var (pwValid, pwError) = IdentityDomainRules.ValidatePasswordPolicy(
                request.NewPassword, policy.PasswordMinLength, policy.PasswordRequireUppercase,
                policy.PasswordRequireLowercase, policy.PasswordRequireDigit, policy.PasswordRequireSymbol);
            if (!pwValid)
                return (false, pwError ?? "Password does not satisfy security policy.");

            string hashedPassword = AuthRelationalSyncService.HashPassword(request.NewPassword);

            var update = Builders<User>.Update
                .Set(u => u.PasswordHash, hashedPassword)
                .Set(u => u.Otp, null)
                .Set(u => u.OtpExpiry, null)
                .Set(u => u.OtpAttemptCount, 0)
                .Set(u => u.RequiresPasswordReset, false)
                .Set(u => u.FailedLoginAttempts, 0)
                .Set(u => u.IsLocked, false)
                .Set(u => u.LockoutEnd, null)
                .Set(u => u.SecurityStamp, AuthSecurityStampService.NewStamp())
                .Set(u => u.Sessions, new List<ActiveSession>());

            await _mongoDb.Users.UpdateOneAsync(u => u.UserId == user.UserId, update);
            if (_securityStampService != null)
                await _securityStampService.InvalidateUserAsync(user.UserId);
            if (_auditService != null)
                await _auditService.LogSecurityEventAsync(user.UserId, "PasswordReset", "Info", "Password reset via OTP.");

            return (true, "Password has been reset successfully. You can now log in.");
        }

        public async Task<(bool Success, string Message)> ChangePasswordAsync(string userId, ChangePasswordRequest request)
        {
            var user = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            if (user == null) return (false, "User not found.");
            if (!AuthRelationalSyncService.VerifyPassword(request.OldPassword, user.PasswordHash, out _)) return (false, "Incorrect current password.");

            var policy = await GetPolicyOrDefaultAsync();
            var (pwValid, pwError) = IdentityDomainRules.ValidatePasswordPolicy(
                request.NewPassword, policy.PasswordMinLength, policy.PasswordRequireUppercase,
                policy.PasswordRequireLowercase, policy.PasswordRequireDigit, policy.PasswordRequireSymbol);
            if (!pwValid)
                return (false, pwError ?? "Password does not satisfy security policy.");

            string hashedPassword = AuthRelationalSyncService.HashPassword(request.NewPassword);
            var update = Builders<User>.Update
                .Set(u => u.PasswordHash, hashedPassword)
                .Set(u => u.RequiresPasswordReset, false)
                .Set(u => u.SecurityStamp, AuthSecurityStampService.NewStamp())
                .Set(u => u.Sessions, new List<ActiveSession>());
            await _mongoDb.Users.UpdateOneAsync(u => u.UserId == user.UserId, update);
            if (_securityStampService != null)
                await _securityStampService.InvalidateUserAsync(user.UserId);
            await MarkAllSqlSessionsRevokedAsync(user.UserId, "PasswordChanged");

            if (_auditService != null)
                await _auditService.LogSecurityEventAsync(user.UserId, "PasswordChanged", "Info", "User changed account password.");

            return (true, "Password changed successfully.");
        }

        public async Task<(bool Success, string Message, string Token, string RefreshToken, UserDto? User)> RefreshTokenAsync(RefreshTokenRequest request, bool studentOnlyClient = false)
        {
            if (string.IsNullOrWhiteSpace(request.RefreshToken))
                return (false, "Refresh token is required.", string.Empty, string.Empty, null);

            var user = await _mongoDb.Users
                .Find(u => u.Sessions.Any(s => s.RefreshToken == request.RefreshToken) && !u.IsDeleted)
                .FirstOrDefaultAsync();

            if (user == null) return (false, "Invalid token.", string.Empty, string.Empty, null);

            // Validate supplied JWT (ignoring lifetime) when provided to bind access+refresh tokens
            if (!string.IsNullOrWhiteSpace(request.Token))
            {
                var tokenUserId = ExtractUserIdFromPossiblyExpiredJwt(request.Token);
                if (string.IsNullOrEmpty(tokenUserId) || tokenUserId != user.UserId)
                    return (false, "Access token does not match session owner.", string.Empty, string.Empty, null);
            }

            if (!user.IsActive || !user.IsApproved || user.RequiresPasswordReset || (user.IsLocked && user.LockoutEnd > DateTime.UtcNow))
                return (false, "Account is not eligible to refresh tokens.", string.Empty, string.Empty, null);

            if (studentOnlyClient && user.Role != UserRole.Student)
                return (false, "STUDENT_ONLY_CLIENT", string.Empty, string.Empty, null);

            if (!user.MfaEnabled && await IsMandatoryMfaAsync(user))
                return (false, "MFA_ENROLLMENT_REQUIRED", string.Empty, string.Empty, null);

            var existingSession = user.Sessions.FirstOrDefault(s => s.RefreshToken == request.RefreshToken);
            if (existingSession == null || existingSession.Expiry <= DateTime.UtcNow)
                return (false, "Refresh token expired. Please log in again.", string.Empty, string.Empty, null);

            if (user.MfaEnabled && !existingSession.MfaVerified)
                return (false, "MFA_REQUIRED", string.Empty, string.Empty, null);

            var policy = await GetPolicyOrDefaultAsync();
            var newSession = CreateSession(policy.SessionTimeoutMinutes, mfaVerified: existingSession.MfaVerified);
            newSession.DeviceInfo = existingSession.DeviceInfo;
            newSession.IpAddress = existingSession.IpAddress;

            var activeSessions = CleanupExpiredSessions(user.Sessions);
            activeSessions.RemoveAll(s => s.RefreshToken == request.RefreshToken);
            activeSessions.Add(newSession);

            // Concurrency guard: ensure original refreshToken is still present during update
            var filter = Builders<User>.Filter.And(
                Builders<User>.Filter.Eq(u => u.UserId, user.UserId),
                Builders<User>.Filter.Eq(u => u.IsDeleted, false),
                Builders<User>.Filter.ElemMatch(u => u.Sessions, s => s.RefreshToken == request.RefreshToken)
            );
            var update = Builders<User>.Update.Set(u => u.Sessions, activeSessions);
            var result = await _mongoDb.Users.UpdateOneAsync(filter, update);
            if (result.ModifiedCount == 0)
                return (false, "Refresh token has already been used or revoked.", string.Empty, string.Empty, null);

            await SyncSessionToSqlAsync(user.UserId, newSession, isActive: true);
            string newJwtToken = await GenerateJwtTokenAsync(user, mfaVerified: existingSession.MfaVerified, amr: existingSession.MfaVerified ? "pwd,mfa" : "pwd");
            return (true, "Token refreshed successfully", newJwtToken, newSession.RefreshToken, await BuildEnrichedUserDtoAsync(user));
        }

        // ==========================================
        // 4. USER PROFILE MANAGEMENT
        // ==========================================
        public async Task<UserDto?> GetUserByIdAsync(string userId)
        {
            var user = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            if (user == null) return null;
            user.ReferralCode = await EnsureReferralCodeAsync(user);
            return await BuildEnrichedUserDtoAsync(user);
        }

        public async Task<List<UserDto>> GetAllUsersAsync()
        {
            var users = await _mongoDb.Users.Find(u => !u.IsDeleted).ToListAsync();
            return users.Select(ToUserDto).ToList();
        }

        public async Task<bool> UpdateUserProfileAsync(string userId, UpdateProfileRequest request)
        {
            var existingUser = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            if (existingUser == null) return false;

            var update = Builders<User>.Update
                .Set(u => u.FullName, request.FullName)
                .Set(u => u.Phone, request.Phone)
                .Set(u => u.Gender, request.Gender)
                .Set(u => u.DateOfBirth, request.DateOfBirth)
                .Set(u => u.ProfilePicture, request.ProfilePicture);

            if (!string.IsNullOrWhiteSpace(request.RollNumber))
                update = update.Set(u => u.RollNumber, request.RollNumber.Trim());
            else if (string.IsNullOrWhiteSpace(existingUser.RollNumber))
                update = update.Set(u => u.RollNumber, $"REG-{existingUser.UserId}");

            if (!string.IsNullOrWhiteSpace(request.PreferredExamLanguage))
                update = update.Set(u => u.PreferredExamLanguage, ExamPlatform.BuildingBlocks.Common.LanguageNormalizer.Normalize(request.PreferredExamLanguage));

            if (!string.IsNullOrWhiteSpace(request.TimeZoneId))
                update = update.Set(u => u.TimeZoneId, request.TimeZoneId.Trim());

            if (!string.Equals(existingUser.Phone?.Trim(), request.Phone?.Trim(), StringComparison.Ordinal))
            {
                update = update
                    .Set(u => u.IsPhoneVerified, false)
                    .Set(u => u.PhoneOtp, null)
                    .Set(u => u.PhoneOtpExpiry, null)
                    .Set(u => u.PhoneOtpAttemptCount, 0);
            }

            var result = await _mongoDb.Users.UpdateOneAsync(u => u.UserId == userId && !u.IsDeleted, update);
            if (result.MatchedCount > 0 && _relationalSync != null)
                await _relationalSync.SyncUserByIdAsync(userId);
            if (result.MatchedCount > 0 && _auditService != null)
                await _auditService.LogAuditAsync(userId, "ProfileUpdated", "User updated profile fields.");

            return result.MatchedCount > 0;
        }

        public async Task<bool> DeleteUserAsync(string userId)
        {
            var target = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            if (target == null) return false;

            if (target.Role == UserRole.SuperAdmin && target.IsActive && !target.IsLocked)
            {
                var otherActiveSuperAdmins = await _mongoDb.Users.CountDocumentsAsync(u =>
                    u.UserId != userId && u.Role == UserRole.SuperAdmin && !u.IsDeleted && u.IsActive && !u.IsLocked);
                if (otherActiveSuperAdmins == 0)
                    return false;
            }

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
                await MarkAllSqlSessionsRevokedAsync(userId, "AccountDeleted");
                if (_relationalSync != null)
                    await _relationalSync.SyncUserByIdAsync(userId);
                if (_auditService != null)
                    await _auditService.LogAuditAsync(userId, "AccountDeleted", "User deleted own account.", actorRole: target.Role.ToString());
            }

            return result.ModifiedCount > 0;
        }

        public async Task<bool> CheckEmailExistsAsync(string email) =>
            await FindActiveUserByEmailAsync(email) != null;

        public async Task<bool> CheckUsernameExistsAsync(string username)
        {
            var trimmed = (username ?? string.Empty).Trim();
            var normalized = IdentityDomainRules.NormalizeIdentifier(trimmed);
            if (await _mongoDb.Users.Find(u => (u.UserNameNormalized == normalized || u.UserName == normalized || u.UserName == trimmed) && !u.IsDeleted).AnyAsync())
                return true;

            var regex = new BsonRegularExpression($"^{Regex.Escape(trimmed)}$", "i");
            return await _mongoDb.Users.Find(Builders<User>.Filter.And(
                Builders<User>.Filter.Eq(u => u.IsDeleted, false),
                Builders<User>.Filter.Regex(u => u.UserName, regex))).AnyAsync();
        }

        // ==========================================
        // 5. EMAIL & PHONE MANAGEMENT
        // ==========================================
        public async Task<(bool Success, string Message)> ChangeEmailAsync(string userId, ChangeEmailRequest request)
        {
            var user = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            if (user == null) return (false, "User not found");
            if (!AuthRelationalSyncService.VerifyPassword(request.Password, user.PasswordHash, out _)) return (false, "Incorrect password");

            var newEmail = request.NewEmail.Trim().ToLowerInvariant();
            var emailExists = await CheckEmailExistsAsync(newEmail);
            if (emailExists) return (false, "Email is already in use by another account");

            string generatedOtp = GenerateOtp();
            var update = Builders<User>.Update
                .Set(u => u.PendingEmail, newEmail)
                .Set(u => u.Otp, generatedOtp)
                .Set(u => u.OtpExpiry, DateTime.UtcNow.AddMinutes(15))
                .Set(u => u.OtpAttemptCount, 0);

            await _mongoDb.Users.UpdateOneAsync(u => u.UserId == user.UserId, update);
            await SendOtpEmailAsync(newEmail, generatedOtp, "Verify Your New Email");

            if (_auditService != null)
                await _auditService.LogSecurityEventAsync(user.UserId, "EmailChangeInitiated", "Info", $"Verification sent for pending email {newEmail}.");

            return (true, "Verification code sent to your new email. Verify it to complete the email change.");
        }

        public async Task<(bool Success, string Message)> AddOrChangePhoneAsync(string userId, AddPhoneRequest request)
        {
            var user = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            if (user == null) return (false, "User not found");

            string generatedOtp = GenerateOtp();
            var update = Builders<User>.Update
                .Set(u => u.Phone, request.PhoneNumber)
                .Set(u => u.IsPhoneVerified, false)
                .Set(u => u.PhoneOtp, generatedOtp)
                .Set(u => u.PhoneOtpExpiry, DateTime.UtcNow.AddMinutes(10))
                .Set(u => u.PhoneOtpAttemptCount, 0);

            var result = await _mongoDb.Users.UpdateOneAsync(u => u.UserId == userId && !u.IsDeleted, update);
            return result.MatchedCount > 0 ? (true, "OTP sent to phone") : (false, "Failed to update phone");
        }

        public async Task<(bool Success, string Message)> VerifyPhoneAsync(string userId, string otp)
        {
            var user = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            if (user == null || string.IsNullOrEmpty(user.PhoneOtp) || user.PhoneOtpExpiry == null || DateTime.UtcNow > user.PhoneOtpExpiry)
                return (false, "Invalid or expired OTP");

            if (user.PhoneOtpAttemptCount >= MaxOtpAttempts)
            {
                await _mongoDb.Users.UpdateOneAsync(u => u.UserId == userId,
                    Builders<User>.Update.Set(u => u.PhoneOtp, null).Set(u => u.PhoneOtpExpiry, null));
                return (false, "Too many invalid attempts. Please request a new phone OTP.");
            }

            if (user.PhoneOtp != otp?.Trim())
            {
                await _mongoDb.Users.UpdateOneAsync(u => u.UserId == userId,
                    Builders<User>.Update.Inc(u => u.PhoneOtpAttemptCount, 1));
                return (false, "Invalid or expired OTP");
            }

            var update = Builders<User>.Update
                .Set(u => u.IsPhoneVerified, true)
                .Set(u => u.PhoneOtp, null)
                .Set(u => u.PhoneOtpExpiry, null)
                .Set(u => u.PhoneOtpAttemptCount, 0);
            await _mongoDb.Users.UpdateOneAsync(u => u.UserId == userId, update);

            return (true, "Phone verified successfully");
        }

        public async Task<bool> RemovePhoneAsync(string userId)
        {
            var update = Builders<User>.Update
                .Set(u => u.Phone, null)
                .Set(u => u.IsPhoneVerified, false)
                .Set(u => u.PhoneOtp, null)
                .Set(u => u.PhoneOtpExpiry, null);
            var result = await _mongoDb.Users.UpdateOneAsync(u => u.UserId == userId && !u.IsDeleted, update);
            return result.MatchedCount > 0;
        }

        // ==========================================
        // 6. MULTI-FACTOR AUTHENTICATION (MFA - Real RFC 6238 TOTP)
        // ==========================================
        public Task<(bool Success, string Message, string? Secret, string? QrCodeUrl)> SetupMfaAsync(string userId) =>
            SetupMfaAsync(userId, "Authenticator");

        public Task<(bool Success, string Message)> VerifyAndEnableMfaAsync(string userId, string code) =>
            EnableMfaAsync(userId, code);

        public async Task<(bool Success, string Message)> DisableMfaAsync(string userId)
        {
            var update = Builders<User>.Update
                .Set(u => u.MfaEnabled, false)
                .Set(u => u.MfaSecret, null)
                .Set(u => u.MfaRecoveryCodes, new List<string>())
                .Set(u => u.LastTotpTimeStep, null);

            var result = await _mongoDb.Users.UpdateOneAsync(u => u.UserId == userId && !u.IsDeleted, update);
            if (result.MatchedCount > 0 && _relationalSync != null)
                await _relationalSync.SyncUserByIdAsync(userId);
            if (result.MatchedCount > 0 && _auditService != null)
                await _auditService.LogSecurityEventAsync(userId, "MfaDisabled", "Warning", "MFA disabled on account.");
            return result.MatchedCount > 0 ? (true, "MFA disabled") : (false, "Failed to disable MFA");
        }

        public async Task<object?> GetMfaInfoAsync(string userId)
        {
            var user = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            if (user == null) return null;

            var mandatory = await IsMandatoryMfaAsync(user);
            var remainingCodes = (user.MfaRecoveryCodeHashes?.Count ?? 0) + (user.MfaRecoveryCodes?.Count ?? 0);

            return new
            {
                enabled = user.MfaEnabled,
                mandatory,
                canDisable = user.MfaEnabled && !mandatory,
                method = user.MfaMethod ?? "TOTP",
                enrolledAtUtc = user.MfaEnrolledAtUtc,
                lastVerifiedAtUtc = user.MfaLastVerifiedAtUtc,
                recoveryCodesRemaining = remainingCodes,
                methods = user.MfaEnabled ? new[] { "Authenticator", "RecoveryCode", "EmailOtp" } : Array.Empty<string>()
            };
        }

        public async Task<bool> GetMfaStatusAsync(string userId)
        {
            var user = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            return user?.MfaEnabled ?? false;
        }

        public async Task<(bool Success, string Message, string? Secret, string? QrCodeUrl)> SetupMfaAsync(string userId, string method)
        {
            var user = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            if (user == null) return (false, "User not found", null, null);
            if (user.MfaEnabled) return (false, "MFA is already enabled", null, null);

            string secret = TotpHelper.GenerateBase32Secret(20);
            string qrCodeUrl = $"otpauth://totp/ExamSolutionX:{Uri.EscapeDataString(user.Email)}?secret={secret}&issuer=ExamSolutionX&digits=6&period=30";

            // Store inside MfaPendingSecret so active verified MfaSecret is never overwritten before confirmation
            var update = Builders<User>.Update.Set(u => u.MfaPendingSecret, ProtectMfaSecret(secret));
            await _mongoDb.Users.UpdateOneAsync(u => u.UserId == userId, update);

            return (true, "MFA setup initialized", secret, qrCodeUrl);
        }

        public async Task<(bool Success, string Message, string? Secret, string? QrCodeUrl, string? AccountName)> StartMandatoryMfaEnrollmentAsync(string? challengeToken)
        {
            var (challenge, err) = await ValidateChallengeAsync(challengeToken, "Enroll");
            if (challenge == null) return (false, err ?? "Invalid enrollment challenge.", null, null, null);

            var user = await _mongoDb.Users.Find(u => u.UserId == challenge.UserId && !u.IsDeleted).FirstOrDefaultAsync();
            if (user == null || !user.IsActive || !user.IsApproved)
                return (false, "Account is not eligible for 2FA enrollment.", null, null, null);

            string secret = TotpHelper.GenerateBase32Secret(20);
            string qrCodeUrl = $"otpauth://totp/ExamSolutionX:{Uri.EscapeDataString(user.Email)}?secret={secret}&issuer=ExamSolutionX&digits=6&period=30";

            await _mongoDb.Users.UpdateOneAsync(
                u => u.UserId == user.UserId,
                Builders<User>.Update.Set(u => u.MfaPendingSecret, ProtectMfaSecret(secret)));

            return (true, "Scan the QR code in your authenticator app and enter the 6-digit code.", secret, qrCodeUrl, user.Email);
        }

        public async Task<(bool Success, string Message, string Token, string RefreshToken, UserDto? User, List<string>? RecoveryCodes)> ConfirmMandatoryMfaEnrollmentAsync(
            string? challengeToken, string code, string? ipAddress = null, string? userAgent = null)
        {
            var (challenge, err) = await ValidateChallengeAsync(challengeToken, "Enroll");
            if (challenge == null) return (false, err ?? "Invalid enrollment challenge.", string.Empty, string.Empty, null, null);

            var user = await _mongoDb.Users.Find(u => u.UserId == challenge.UserId && !u.IsDeleted).FirstOrDefaultAsync();
            if (user == null || !user.IsActive || !user.IsApproved)
                return (false, "Account is not eligible for 2FA enrollment.", string.Empty, string.Empty, null, null);

            var pendingSecret = UnprotectMfaSecret(user.MfaPendingSecret ?? user.MfaSecret);
            if (string.IsNullOrEmpty(pendingSecret))
                return (false, "MFA enrollment has not been started. Initialize setup first.", string.Empty, string.Empty, null, null);

            if (!TotpHelper.VerifyCodeWithStep(pendingSecret, code, out var matchedStep))
            {
                await IncrementChallengeFailureAsync(challenge.Id);
                await HandleFailedLoginAttempt(user, "MfaEnrollVerifyFailed");
                return (false, "Invalid authenticator code. Please try again.", string.Empty, string.Empty, null, null);
            }

            var (plainCodes, hashedCodes) = GenerateHashedRecoveryCodes(10);
            var now = DateTime.UtcNow;
            var policy = await GetPolicyOrDefaultAsync();
            var newSession = CreateSession(policy.SessionTimeoutMinutes, mfaVerified: true, ipAddress, userAgent);
            var activeSessions = CleanupExpiredSessions(user.Sessions);
            activeSessions.Add(newSession);

            var update = Builders<User>.Update
                .Set(u => u.MfaEnabled, true)
                .Set(u => u.MfaSecret, ProtectMfaSecret(pendingSecret))
                .Set(u => u.MfaPendingSecret, null)
                .Set(u => u.MfaMethod, "TOTP")
                .Set(u => u.MfaEnrolledAtUtc, now)
                .Set(u => u.MfaLastVerifiedAtUtc, now)
                .Set(u => u.MfaReenrollmentRequired, false)
                .Set(u => u.MfaRejectedReason, null)
                .Set(u => u.MfaRejectedAtUtc, null)
                .Set(u => u.MfaRejectedByUserId, null)
                .Set(u => u.LastTotpTimeStep, matchedStep)
                .Set(u => u.MfaRecoveryCodeHashes, hashedCodes)
                .Set(u => u.MfaRecoveryCodes, new List<string>())
                .Set(u => u.LastLoginAt, now)
                .Set(u => u.FailedLoginAttempts, 0)
                .Set(u => u.IsLocked, false)
                .Set(u => u.LockoutEnd, null)
                .Set(u => u.Sessions, activeSessions);

            var updated = await _mongoDb.Users.FindOneAndUpdateAsync(
                u => u.UserId == user.UserId && !u.IsDeleted,
                update,
                new FindOneAndUpdateOptions<User> { ReturnDocument = ReturnDocument.After });
            if (updated == null)
                return (false, "Enrollment failed. Please retry.", string.Empty, string.Empty, null, null);

            await ConsumeChallengeAsync(challenge.Id);
            await SyncSessionToSqlAsync(user.UserId, newSession, isActive: true);
            if (_securityStampService != null)
                await _securityStampService.InvalidateUserAsync(user.UserId);
            if (_relationalSync != null)
                await _relationalSync.SyncUserAsync(updated);
            if (_auditService != null)
            {
                await _auditService.LogSecurityEventAsync(user.UserId, "MfaMandatoryEnrolled", "Info", "User completed mandatory TOTP 2FA enrollment.", ipAddress);
                await _auditService.LogAuditAsync(user.UserId, "MfaEnrolled", "Mandatory TOTP 2FA activated and hashed recovery codes issued.", ipAddress, userAgent, updated.Role.ToString(), "UserSecurity", user.UserId);
            }

            string token = await GenerateJwtTokenAsync(updated, mfaVerified: true, amr: "pwd,totp");
            return (true, "Two-factor authentication enrolled and activated.", token, newSession.RefreshToken, await BuildEnrichedUserDtoAsync(updated), plainCodes);
        }

        public async Task<(bool Success, string Message)> VerifyMfaSetupAsync(string userId, string code)
        {
            var user = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            var mfaSecret = UnprotectMfaSecret(user?.MfaPendingSecret ?? user?.MfaSecret);
            if (user == null || string.IsNullOrEmpty(mfaSecret)) return (false, "MFA setup not initialized");

            bool isValidCode = TotpHelper.VerifyCode(mfaSecret, code);
            return isValidCode ? (true, "MFA setup verified") : (false, "Invalid authenticator code");
        }

        public async Task<(bool Success, string Message)> EnableMfaAsync(string userId, string code)
        {
            var (ok, msg, _) = await EnableMfaWithRecoveryCodesAsync(userId, code);
            return (ok, msg);
        }

        public async Task<(bool Success, string Message, List<string>? RecoveryCodes)> EnableMfaWithRecoveryCodesAsync(string userId, string code)
        {
            var user = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            var mfaSecret = UnprotectMfaSecret(user?.MfaPendingSecret ?? user?.MfaSecret);
            if (user == null || string.IsNullOrEmpty(mfaSecret)) return (false, "MFA setup not initialized", null);

            if (!TotpHelper.VerifyCodeWithStep(mfaSecret, code, out var matchedStep))
                return (false, "Invalid authenticator code", null);

            var (plainCodes, hashedCodes) = GenerateHashedRecoveryCodes(10);
            var now = DateTime.UtcNow;
            var update = Builders<User>.Update
                .Set(u => u.MfaEnabled, true)
                .Set(u => u.MfaSecret, ProtectMfaSecret(mfaSecret))
                .Set(u => u.MfaPendingSecret, null)
                .Set(u => u.MfaMethod, "TOTP")
                .Set(u => u.MfaEnrolledAtUtc, now)
                .Set(u => u.MfaLastVerifiedAtUtc, now)
                .Set(u => u.MfaReenrollmentRequired, false)
                .Set(u => u.MfaRejectedReason, null)
                .Set(u => u.MfaRejectedAtUtc, null)
                .Set(u => u.MfaRejectedByUserId, null)
                .Set(u => u.MfaRecoveryCodeHashes, hashedCodes)
                .Set(u => u.MfaRecoveryCodes, new List<string>())
                .Set(u => u.LastTotpTimeStep, matchedStep);

            await _mongoDb.Users.UpdateOneAsync(u => u.UserId == userId, update);
            if (_securityStampService != null)
                await _securityStampService.InvalidateUserAsync(userId);
            if (_auditService != null)
            {
                await _auditService.LogSecurityEventAsync(userId, "MfaEnabled", "Info", "TOTP MFA enabled with hashed recovery codes.");
                await _auditService.LogAuditAsync(userId, "MfaEnabled", "User enabled TOTP 2FA.", actorRole: user.Role.ToString(), resourceType: "UserSecurity", resourceId: userId);
            }

            return (true, "MFA enabled successfully. Save your recovery codes securely — they will not be shown again.", plainCodes);
        }

        public async Task<(bool Success, bool Forbidden, string Message)> DisableMfaSecureAsync(string userId, string code, string? password)
        {
            var user = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            if (user == null) return (false, false, "User not found");
            if (!user.MfaEnabled) return (false, false, "MFA is not enabled");

            if (await IsMandatoryMfaAsync(user))
                return (false, true, "Mandatory two-factor authentication cannot be disabled for your role.");

            if (!string.IsNullOrEmpty(password) && !AuthRelationalSyncService.VerifyPassword(password, user.PasswordHash, out _))
                return (false, false, "Incorrect account password.");

            var mfaSecret = UnprotectMfaSecret(user.MfaSecret);
            bool validTotp = TotpHelper.VerifyCode(mfaSecret, code);
            bool validRecovery = !validTotp && !string.IsNullOrWhiteSpace(code) &&
                                 ((user.MfaRecoveryCodeHashes ?? new List<string>()).Any(h => IdentityDomainRules.VerifyRecoveryCodeHash(code, h)) ||
                                  (user.MfaRecoveryCodes ?? new List<string>()).Contains(code.Trim().ToUpperInvariant()));
            if (!validTotp && !validRecovery)
                return (false, false, "Invalid authenticator or recovery code.");

            var update = Builders<User>.Update
                .Set(u => u.MfaEnabled, false)
                .Set(u => u.MfaSecret, null)
                .Set(u => u.MfaPendingSecret, null)
                .Set(u => u.MfaRecoveryCodes, new List<string>())
                .Set(u => u.MfaRecoveryCodeHashes, new List<string>())
                .Set(u => u.LastTotpTimeStep, null);

            await _mongoDb.Users.UpdateOneAsync(u => u.UserId == userId, update);
            if (_securityStampService != null)
                await _securityStampService.InvalidateUserAsync(userId);
            if (_auditService != null)
            {
                await _auditService.LogSecurityEventAsync(userId, "MfaDisabled", "Warning", "User disabled optional MFA.");
                await _auditService.LogAuditAsync(userId, "MfaDisabled", "Optional TOTP 2FA disabled after verification.", actorRole: user.Role.ToString(), resourceType: "UserSecurity", resourceId: userId);
            }

            return (true, false, "MFA disabled successfully");
        }

        public async Task<(bool Success, string Message)> DisableMfaAsync(string userId, string code)
        {
            var (ok, _, msg) = await DisableMfaSecureAsync(userId, code, password: null);
            return (ok, msg);
        }

        public async Task<(bool Success, string Message, string Token, string RefreshToken, UserDto? User)> MfaChallengeAsync(
            string userId, string code, string? mfaChallengeToken = null, string? ipAddress = null, string? userAgent = null)
        {
            // Strictly require DB-persisted single-use Verify challenge token (no raw userId bypass!)
            var (challenge, err) = await ValidateChallengeAsync(mfaChallengeToken, "Verify", string.IsNullOrWhiteSpace(userId) ? null : userId);
            if (challenge == null)
                return (false, err ?? "Invalid or expired MFA challenge token.", string.Empty, string.Empty, null);

            var user = await _mongoDb.Users.Find(u => u.UserId == challenge.UserId && !u.IsDeleted).FirstOrDefaultAsync();
            if (user == null || !user.MfaEnabled) return (false, "Invalid request or MFA not enabled", string.Empty, string.Empty, null);
            if (!user.IsActive || !user.IsApproved || user.RequiresPasswordReset)
                return (false, "Account is not active or approved for login.", string.Empty, string.Empty, null);
            if (user.IsLocked && user.LockoutEnd > DateTime.UtcNow)
                return (false, $"Account locked until {user.LockoutEnd:u}. Try again later.", string.Empty, string.Empty, null);

            if (!TotpHelper.VerifyCodeWithStep(UnprotectMfaSecret(user.MfaSecret), code, out var matchedStep))
            {
                await IncrementChallengeFailureAsync(challenge.Id);
                await HandleFailedLoginAttempt(user, "MfaFailed");
                return (false, "Invalid authenticator code", string.Empty, string.Empty, null);
            }

            if (user.LastTotpTimeStep.HasValue && user.LastTotpTimeStep.Value >= matchedStep)
            {
                if (_auditService != null)
                    await _auditService.LogSecurityEventAsync(user.UserId, "MfaReplayBlocked", "Warning", $"Rejected replayed TOTP step {matchedStep}.", ipAddress);
                if (_alertSink != null)
                    await _alertSink.RaiseAlertAsync(new PendingSecurityAlert("MfaReplayAttempt", "High", "TOTP Replay Attempt Blocked", $"Blocked replayed 2FA OTP for user {user.UserId}.", ipAddress, user.UserId, "/api/v1/auth/mfa/challenge"));
                return (false, "Authenticator code already used. Please wait for the next code.", string.Empty, string.Empty, null);
            }

            var policy = await GetPolicyOrDefaultAsync();
            var newSession = CreateSession(policy.SessionTimeoutMinutes, mfaVerified: true, ipAddress, userAgent);
            var activeSessions = CleanupExpiredSessions(user.Sessions);
            activeSessions.Add(newSession);

            var filter = Builders<User>.Filter.And(
                Builders<User>.Filter.Eq(u => u.UserId, user.UserId),
                Builders<User>.Filter.Eq(u => u.IsDeleted, false),
                Builders<User>.Filter.Or(
                    Builders<User>.Filter.Eq(u => u.LastTotpTimeStep, null),
                    Builders<User>.Filter.Lt(u => u.LastTotpTimeStep, matchedStep)));
            var update = Builders<User>.Update
                .Set(u => u.LastLoginAt, DateTime.UtcNow)
                .Set(u => u.MfaLastVerifiedAtUtc, DateTime.UtcNow)
                .Set(u => u.FailedLoginAttempts, 0)
                .Set(u => u.IsLocked, false)
                .Set(u => u.LockoutEnd, null)
                .Set(u => u.LastTotpTimeStep, matchedStep)
                .Set(u => u.Sessions, activeSessions);
            var updated = await _mongoDb.Users.FindOneAndUpdateAsync(filter, update, new FindOneAndUpdateOptions<User> { ReturnDocument = ReturnDocument.After });
            if (updated == null)
                return (false, "Authenticator code already used. Please wait for the next code.", string.Empty, string.Empty, null);

            await ConsumeChallengeAsync(challenge.Id);
            await SyncSessionToSqlAsync(user.UserId, newSession, isActive: true);
            if (_auditService != null)
                await _auditService.LogAuditAsync(user.UserId, "MfaChallengePassed", "User completed TOTP MFA login.", ipAddress, userAgent, updated.Role.ToString());
            if (_activityRecorder != null)
                await _activityRecorder.RecordAsync(user.UserId, updated.Role.ToString(), "Login2FA", "/api/v1/auth/mfa/challenge", "Signed in with TOTP 2FA", newSession.SessionId, ipAddress);

            string token = await GenerateJwtTokenAsync(updated, mfaVerified: true, amr: "pwd,totp");
            return (true, "Login successful", token, newSession.RefreshToken, await BuildEnrichedUserDtoAsync(updated));
        }

        public async Task<(bool Success, string Message)> SendEmailMfaOtpAsync(string? challengeToken, string? ipAddress = null)
        {
            var (challenge, err) = await ValidateChallengeAsync(challengeToken, "Verify");
            if (challenge == null) return (false, err ?? "Invalid MFA challenge token.");

            var user = await _mongoDb.Users.Find(u => u.UserId == challenge.UserId && !u.IsDeleted).FirstOrDefaultAsync();
            if (user == null || !user.MfaEnabled || !user.IsActive)
                return (false, "Account is not eligible for email OTP verification.");

            // Enforce 60s resend cooldown per challenge
            var recent = await _mongoDb.MfaEmailOtps
                .Find(o => o.ChallengeId == challenge.Id && o.CreatedAtUtc >= DateTime.UtcNow.AddSeconds(-60))
                .AnyAsync();
            if (recent)
                return (false, "Please wait 60 seconds before requesting another email verification code.");

            var code = GenerateOtp();
            var doc = new MfaEmailOtpDocument
            {
                Id = Guid.NewGuid().ToString("N"),
                ChallengeId = challenge.Id,
                UserId = user.UserId,
                CodeHash = IdentityDomainRules.HashShortCode(code, challenge.Id),
                ExpiresAtUtc = DateTime.UtcNow.AddMinutes(5),
                CreatedAtUtc = DateTime.UtcNow
            };
            await _mongoDb.MfaEmailOtps.InsertOneAsync(doc);

            await SendOtpEmailAsync(user.Email, code, "Two-Factor Email Verification Code");
            if (_auditService != null)
                await _auditService.LogSecurityEventAsync(user.UserId, "MfaEmailOtpSent", "Info", "Short-lived secondary 2FA email OTP issued.", ipAddress);
            return (true, "A 6-digit verification code has been sent to your registered email address.");
        }

        public async Task<(bool Success, string Message, string Token, string RefreshToken, UserDto? User)> VerifyEmailMfaOtpAsync(
            string? challengeToken, string code, string? ipAddress = null, string? userAgent = null)
        {
            var (challenge, err) = await ValidateChallengeAsync(challengeToken, "Verify");
            if (challenge == null)
                return (false, err ?? "Invalid MFA challenge token.", string.Empty, string.Empty, null);

            var user = await _mongoDb.Users.Find(u => u.UserId == challenge.UserId && !u.IsDeleted).FirstOrDefaultAsync();
            if (user == null || !user.MfaEnabled || !user.IsActive || !user.IsApproved)
                return (false, "Account is not eligible for login.", string.Empty, string.Empty, null);

            var otpDoc = await _mongoDb.MfaEmailOtps
                .Find(o => o.ChallengeId == challenge.Id && o.ConsumedAtUtc == null && o.ExpiresAtUtc > DateTime.UtcNow)
                .SortByDescending(o => o.CreatedAtUtc)
                .FirstOrDefaultAsync();

            if (otpDoc == null || otpDoc.FailedAttempts >= 5)
            {
                await IncrementChallengeFailureAsync(challenge.Id);
                return (false, "Email verification code expired or unavailable. Request a new code.", string.Empty, string.Empty, null);
            }

            if (!IdentityDomainRules.VerifyShortCodeHash(code, challenge.Id, otpDoc.CodeHash))
            {
                await _mongoDb.MfaEmailOtps.UpdateOneAsync(o => o.Id == otpDoc.Id, Builders<MfaEmailOtpDocument>.Update.Inc(o => o.FailedAttempts, 1));
                await IncrementChallengeFailureAsync(challenge.Id);
                await HandleFailedLoginAttempt(user, "MfaEmailOtpFailed");
                return (false, "Invalid email verification code.", string.Empty, string.Empty, null);
            }

            await _mongoDb.MfaEmailOtps.UpdateOneAsync(o => o.Id == otpDoc.Id, Builders<MfaEmailOtpDocument>.Update.Set(o => o.ConsumedAtUtc, DateTime.UtcNow));
            await ConsumeChallengeAsync(challenge.Id);

            var policy = await GetPolicyOrDefaultAsync();
            var newSession = CreateSession(policy.SessionTimeoutMinutes, mfaVerified: true, ipAddress, userAgent);
            var activeSessions = CleanupExpiredSessions(user.Sessions);
            activeSessions.Add(newSession);

            await _mongoDb.Users.UpdateOneAsync(
                u => u.UserId == user.UserId,
                Builders<User>.Update
                    .Set(u => u.LastLoginAt, DateTime.UtcNow)
                    .Set(u => u.MfaLastVerifiedAtUtc, DateTime.UtcNow)
                    .Set(u => u.FailedLoginAttempts, 0)
                    .Set(u => u.IsLocked, false)
                    .Set(u => u.LockoutEnd, null)
                    .Set(u => u.Sessions, activeSessions));

            await SyncSessionToSqlAsync(user.UserId, newSession, isActive: true);
            if (_auditService != null)
                await _auditService.LogAuditAsync(user.UserId, "MfaEmailOtpPassed", "User completed login via secondary email OTP.", ipAddress, userAgent, user.Role.ToString());

            string token = await GenerateJwtTokenAsync(user, mfaVerified: true, amr: "pwd,email_otp");
            return (true, "Login successful", token, newSession.RefreshToken, await BuildEnrichedUserDtoAsync(user));
        }

        public async Task<object?> GetRecoveryCodesSummaryAsync(string userId)
        {
            var user = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            if (user == null || !user.MfaEnabled) return null;
            var remaining = (user.MfaRecoveryCodeHashes?.Count ?? 0) + (user.MfaRecoveryCodes?.Count ?? 0);
            return new
            {
                remainingCount = remaining,
                codes = Array.Empty<string>(), // NEVER expose stored recovery codes (hashed only!)
                message = "Recovery codes are stored as secure one-way hashes and cannot be displayed again. Regenerate to receive a new set."
            };
        }

        public async Task<(bool Success, string Message, List<string>? Codes)> RegenerateRecoveryCodesSecureAsync(string userId, string password, string code)
        {
            var user = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            if (user == null || !user.MfaEnabled) return (false, "MFA is not enabled", null);

            if (!AuthRelationalSyncService.VerifyPassword(password, user.PasswordHash, out _))
                return (false, "Incorrect account password.", null);

            if (!TotpHelper.VerifyCode(UnprotectMfaSecret(user.MfaSecret), code))
                return (false, "Invalid authenticator code.", null);

            var (plainCodes, hashedCodes) = GenerateHashedRecoveryCodes(10);
            await _mongoDb.Users.UpdateOneAsync(
                u => u.UserId == userId,
                Builders<User>.Update
                    .Set(u => u.MfaRecoveryCodeHashes, hashedCodes)
                    .Set(u => u.MfaRecoveryCodes, new List<string>()));

            if (_auditService != null)
            {
                await _auditService.LogSecurityEventAsync(userId, "MfaRecoveryCodesRegenerated", "Info", "User regenerated hashed recovery codes.");
                await _auditService.LogAuditAsync(userId, "MfaRecoveryCodesRegenerated", "Recovery codes rotated.", actorRole: user.Role.ToString(), resourceType: "UserSecurity", resourceId: userId);
            }

            return (true, "Recovery codes regenerated. Store them securely — they will not be displayed again.", plainCodes);
        }

        public async Task<(bool Success, string Message, string Token, string RefreshToken, UserDto? User)> VerifyRecoveryCodeAsync(
            string userId, string code, string? mfaChallengeToken = null, string? ipAddress = null, string? userAgent = null)
        {
            var (challenge, err) = await ValidateChallengeAsync(mfaChallengeToken, "Verify", string.IsNullOrWhiteSpace(userId) ? null : userId);
            if (challenge == null)
                return (false, err ?? "Invalid or expired MFA challenge token.", string.Empty, string.Empty, null);

            var user = await _mongoDb.Users.Find(u => u.UserId == challenge.UserId && !u.IsDeleted).FirstOrDefaultAsync();
            if (user == null || !user.MfaEnabled) return (false, "Invalid request or MFA not enabled", string.Empty, string.Empty, null);
            if (!user.IsActive || !user.IsApproved || user.RequiresPasswordReset)
                return (false, "Account is not active or approved for login.", string.Empty, string.Empty, null);
            if (user.IsLocked && user.LockoutEnd > DateTime.UtcNow)
                return (false, $"Account locked until {user.LockoutEnd:u}. Try again later.", string.Empty, string.Empty, null);

            var normalizedCode = (code ?? string.Empty).Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(normalizedCode))
            {
                await IncrementChallengeFailureAsync(challenge.Id);
                await HandleFailedLoginAttempt(user, "MfaRecoveryCodeFailed");
                return (false, "Invalid recovery code", string.Empty, string.Empty, null);
            }

            string? matchedHash = (user.MfaRecoveryCodeHashes ?? new List<string>())
                .FirstOrDefault(h => IdentityDomainRules.VerifyRecoveryCodeHash(normalizedCode, h));
            bool matchedLegacy = matchedHash == null && (user.MfaRecoveryCodes ?? new List<string>()).Contains(normalizedCode);

            if (matchedHash == null && !matchedLegacy)
            {
                await IncrementChallengeFailureAsync(challenge.Id);
                await HandleFailedLoginAttempt(user, "MfaRecoveryCodeFailed");
                return (false, "Invalid recovery code", string.Empty, string.Empty, null);
            }

            var policy = await GetPolicyOrDefaultAsync();
            var newSession = CreateSession(policy.SessionTimeoutMinutes, mfaVerified: true, ipAddress, userAgent);
            var activeSessions = CleanupExpiredSessions(user.Sessions);
            activeSessions.Add(newSession);

            FilterDefinition<User> consumeFilter;
            UpdateDefinition<User> consumeUpdate;
            if (matchedHash != null)
            {
                consumeFilter = Builders<User>.Filter.And(
                    Builders<User>.Filter.Eq(u => u.UserId, user.UserId),
                    Builders<User>.Filter.Eq(u => u.IsDeleted, false),
                    Builders<User>.Filter.AnyEq(u => u.MfaRecoveryCodeHashes, matchedHash));
                consumeUpdate = Builders<User>.Update
                    .Pull(u => u.MfaRecoveryCodeHashes, matchedHash)
                    .Set(u => u.LastLoginAt, DateTime.UtcNow)
                    .Set(u => u.MfaLastVerifiedAtUtc, DateTime.UtcNow)
                    .Set(u => u.FailedLoginAttempts, 0)
                    .Set(u => u.IsLocked, false)
                    .Set(u => u.LockoutEnd, null)
                    .Set(u => u.Sessions, activeSessions);
            }
            else
            {
                // One-way atomic consumption + hash migration of remaining legacy plaintext codes
                var remainingMigrated = (user.MfaRecoveryCodes ?? new List<string>())
                    .Where(c => !string.Equals(c, normalizedCode, StringComparison.OrdinalIgnoreCase))
                    .Select(IdentityDomainRules.HashRecoveryCode)
                    .ToList();
                consumeFilter = Builders<User>.Filter.And(
                    Builders<User>.Filter.Eq(u => u.UserId, user.UserId),
                    Builders<User>.Filter.Eq(u => u.IsDeleted, false),
                    Builders<User>.Filter.AnyEq(u => u.MfaRecoveryCodes, normalizedCode));
                consumeUpdate = Builders<User>.Update
                    .Set(u => u.MfaRecoveryCodes, new List<string>())
                    .Set(u => u.MfaRecoveryCodeHashes, (user.MfaRecoveryCodeHashes ?? new List<string>()).Concat(remainingMigrated).ToList())
                    .Set(u => u.LastLoginAt, DateTime.UtcNow)
                    .Set(u => u.MfaLastVerifiedAtUtc, DateTime.UtcNow)
                    .Set(u => u.FailedLoginAttempts, 0)
                    .Set(u => u.IsLocked, false)
                    .Set(u => u.LockoutEnd, null)
                    .Set(u => u.Sessions, activeSessions);
            }

            var consumed = await _mongoDb.Users.FindOneAndUpdateAsync(
                consumeFilter,
                consumeUpdate,
                new FindOneAndUpdateOptions<User> { ReturnDocument = ReturnDocument.After });
            if (consumed == null)
            {
                await IncrementChallengeFailureAsync(challenge.Id);
                await HandleFailedLoginAttempt(user, "MfaRecoveryCodeFailed");
                return (false, "Invalid or already used recovery code", string.Empty, string.Empty, null);
            }

            await ConsumeChallengeAsync(challenge.Id);
            await SyncSessionToSqlAsync(user.UserId, newSession, isActive: true);

            var remainingCount = consumed.MfaRecoveryCodeHashes.Count + consumed.MfaRecoveryCodes.Count;
            if (_auditService != null)
            {
                await _auditService.LogSecurityEventAsync(user.UserId, "MfaRecoveryCodeUsed", "Warning", $"Recovery code consumed; {remainingCount} remaining.", ipAddress);
                await _auditService.LogAuditAsync(user.UserId, "MfaRecoveryCodeUsed", $"Login completed with recovery code ({remainingCount} remaining).", ipAddress, userAgent, consumed.Role.ToString());
            }
            if (_alertSink != null)
                await _alertSink.RaiseAlertAsync(new PendingSecurityAlert("MfaRecoveryUsed", "Medium", "2FA Recovery Code Used", $"Account {user.UserId} signed in with a single-use recovery code ({remainingCount} remaining).", ipAddress, user.UserId, "/api/v1/auth/mfa/recovery-codes/verify"));

            string token = await GenerateJwtTokenAsync(consumed, mfaVerified: true, amr: "pwd,recovery");
            return (true, "Login successful using recovery code", token, newSession.RefreshToken, await BuildEnrichedUserDtoAsync(consumed));
        }

        public async Task<(bool Success, string Message, string? ReauthToken, DateTime? ExpiresAtUtc)> ReauthenticateAsync(
            string userId, string password, string? code, string? ipAddress = null)
        {
            if (_reauthService == null)
                return (false, "Re-authentication service unavailable.", null, null);

            var user = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            if (user == null || !user.IsActive)
                return (false, "Account unavailable.", null, null);

            if (!AuthRelationalSyncService.VerifyPassword(password, user.PasswordHash, out _))
            {
                await HandleFailedLoginAttempt(user, "ReauthPasswordFailed");
                return (false, "Incorrect password.", null, null);
            }

            if (user.MfaEnabled)
            {
                if (string.IsNullOrWhiteSpace(code))
                    return (false, "2FA verification code is required to complete re-authentication.", null, null);

                var validTotp = TotpHelper.VerifyCode(UnprotectMfaSecret(user.MfaSecret), code);
                if (!validTotp)
                {
                    await HandleFailedLoginAttempt(user, "ReauthMfaFailed");
                    return (false, "Invalid 2FA authenticator code.", null, null);
                }
            }

            var (tok, exp) = await _reauthService.IssueReauthTokenAsync(userId, ipAddress);
            if (_auditService != null)
                await _auditService.LogAuditAsync(userId, "StepUpReauthenticated", "Privileged step-up re-authentication succeeded.", ipAddress, null, user.Role.ToString());

            return (true, "Re-authentication successful.", tok, exp);
        }

        private (List<string> Plain, List<string> Hashes) GenerateHashedRecoveryCodes(int count = 10)
        {
            var plain = new List<string>(count);
            var hashes = new List<string>(count);
            for (int i = 0; i < count; i++)
            {
                var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(5)); // 10 hex chars = 40 bits entropy
                plain.Add(code);
                hashes.Add(IdentityDomainRules.HashRecoveryCode(code));
            }
            return (plain, hashes);
        }

        // ==========================================
        // 7. SESSIONS & DEVICES
        // ==========================================
        public async Task<List<ActiveSession>> GetUserSessionsAsync(string userId)
        {
            var user = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            return user != null ? CleanupExpiredSessions(user.Sessions) : new List<ActiveSession>();
        }

        public async Task<bool> RevokeSessionAsync(string userId, string sessionId)
        {
            var update = Builders<User>.Update.PullFilter(u => u.Sessions, s => s.SessionId == sessionId);
            var result = await _mongoDb.Users.UpdateOneAsync(u => u.UserId == userId && !u.IsDeleted, update);
            return result.ModifiedCount > 0;
        }

        public async Task<bool> RevokeAllOtherSessionsAsync(string userId, string currentSessionId)
        {
            var user = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            if (user == null) return false;

            var currentSession = user.Sessions.FirstOrDefault(s => s.SessionId == currentSessionId);
            var sessionsToKeep = currentSession != null ? new List<ActiveSession> { currentSession } : new List<ActiveSession>();

            var update = Builders<User>.Update.Set(u => u.Sessions, sessionsToKeep);
            var result = await _mongoDb.Users.UpdateOneAsync(u => u.UserId == userId, update);
            return result.MatchedCount > 0;
        }

        // ==========================================
        // 8. PRIVATE HELPER METHODS
        // ==========================================
        private string GetRequiredJwtKey()
        {
            var jwtKey = _configuration["Jwt:Key"];
            if (string.IsNullOrWhiteSpace(jwtKey) || jwtKey.StartsWith("SET_VIA_ENV", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Jwt:Key is not configured.");
            return jwtKey;
        }

        private async Task<string> GenerateJwtTokenAsync(User user, bool mfaVerified = false, string amr = "pwd")
        {
            var jwtKey = GetRequiredJwtKey();
            var jwtIssuer = _configuration["Jwt:Issuer"] ?? "ExamSystem";
            var jwtAudience = _configuration["Jwt:Audience"] ?? "ExamSystemUsers";

            var securityKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey));
            var credentials = new SigningCredentials(securityKey, SecurityAlgorithms.HmacSha256);

            var securityStamp = _securityStampService != null
                ? await _securityStampService.EnsureUserStampAsync(user)
                : user.SecurityStamp;

            var claims = new List<Claim>
            {
                new Claim(JwtRegisteredClaimNames.Sub, user.UserId),
                new Claim(JwtRegisteredClaimNames.Email, user.Email),
                new Claim(ClaimTypes.Name, user.FullName),
                new Claim(ClaimTypes.Role, user.Role.ToString()),
                new Claim("roleId", ((int)user.Role).ToString()),
                new Claim("userId", user.UserId),
                new Claim("mfa", mfaVerified ? "true" : "false"),
                new Claim("amr", amr),
                new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
            };

            if (!string.IsNullOrWhiteSpace(securityStamp))
                claims.Add(new Claim("sst", securityStamp));

            // Add dynamic role claims + effective permission names
            if (user.AssignedRoleIds != null && user.AssignedRoleIds.Count > 0)
            {
                var roles = await _mongoDb.Roles.Find(r => user.AssignedRoleIds.Contains(r.Id)).ToListAsync();
                foreach (var role in roles)
                {
                    if (!string.IsNullOrWhiteSpace(role.Name) && !string.Equals(role.Name, user.Role.ToString(), StringComparison.OrdinalIgnoreCase))
                        claims.Add(new Claim(ClaimTypes.Role, role.Name));
                }
            }

            if (_permissionService != null)
            {
                var eff = await _permissionService.GetEffectivePermissionsAsync(user.UserId);
                foreach (var perm in eff.EffectivePermissions.Take(80))
                    claims.Add(new Claim("permission", perm));
            }
            else
            {
                var permissionNames = new HashSet<string>(user.Permissions ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
                foreach (var perm in permissionNames)
                    claims.Add(new Claim("permission", perm));
            }

            var policy = await GetPolicyOrDefaultAsync();
            var lifetimeMinutes = Math.Clamp(policy.AccessTokenLifetimeMinutes, 5, 1440);

            var token = new JwtSecurityToken(
                issuer: jwtIssuer,
                audience: jwtAudience,
                claims: claims,
                expires: DateTime.UtcNow.AddMinutes(lifetimeMinutes),
                signingCredentials: credentials
            );

            return new JwtSecurityTokenHandler().WriteToken(token);
        }

        private string? ExtractUserIdFromPossiblyExpiredJwt(string token)
        {
            try
            {
                var tokenHandler = new JwtSecurityTokenHandler();
                var jwtSettings = _configuration.GetSection("Jwt");
                var key = Encoding.UTF8.GetBytes(GetRequiredJwtKey());

                var principal = tokenHandler.ValidateToken(token, new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = false, // intentionally allow expired access token during refresh
                    ValidateIssuerSigningKey = true,
                    ValidIssuer = jwtSettings["Issuer"] ?? "ExamSystem",
                    ValidAudience = jwtSettings["Audience"] ?? "ExamSystemUsers",
                    IssuerSigningKey = new SymmetricSecurityKey(key)
                }, out var validatedToken);

                if (validatedToken is not JwtSecurityToken jwt ||
                    !jwt.Header.Alg.Equals(SecurityAlgorithms.HmacSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                return principal.FindFirst("userId")?.Value
                       ?? principal.FindFirst(JwtRegisteredClaimNames.Sub)?.Value
                       ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            }
            catch
            {
                return null;
            }
        }

        private ActiveSession CreateSession(int timeoutMinutes = 10080, bool mfaVerified = false, string? ipAddress = null, string? userAgent = null)
        {
            var now = DateTime.UtcNow;
            return new ActiveSession
            {
                SessionId = Guid.NewGuid().ToString(),
                RefreshToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64)),
                Expiry = now.AddMinutes(Math.Clamp(timeoutMinutes, 15, 43200)),
                IpAddress = ipAddress,
                UserAgent = userAgent,
                DeviceInfo = string.IsNullOrWhiteSpace(userAgent) ? "Web Client" : (userAgent.Length > 120 ? userAgent[..120] : userAgent),
                CreatedAt = now,
                LastActivityAtUtc = now,
                MfaVerified = mfaVerified
            };
        }

        public bool ValidateToken(string token)
        {
            if (string.IsNullOrWhiteSpace(token))
                return false;

            try
            {
                var tokenHandler = new JwtSecurityTokenHandler();
                var jwtSettings = _configuration.GetSection("Jwt");
                var key = Encoding.UTF8.GetBytes(GetRequiredJwtKey());

                tokenHandler.ValidateToken(token, new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    ValidIssuer = jwtSettings["Issuer"] ?? "ExamSystem",
                    ValidAudience = jwtSettings["Audience"] ?? "ExamSystemUsers",
                    IssuerSigningKey = new SymmetricSecurityKey(key),
                    ClockSkew = TimeSpan.Zero
                }, out _);

                return true;
            }
            catch
            {
                return false;
            }
        }

        public async Task<bool> RevokeTokenAsync(string userId, string token)
        {
            if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(token))
                return false;

            var update = Builders<User>.Update.PullFilter(u => u.Sessions, s => s.RefreshToken == token);
            var result = await _mongoDb.Users.UpdateOneAsync(
                u => u.UserId == userId && !u.IsDeleted && u.Sessions.Any(s => s.RefreshToken == token),
                update
            );

            return result.ModifiedCount > 0;
        }

        public async Task<bool> RevokeAllTokensAsync(string userId)
        {
            if (string.IsNullOrWhiteSpace(userId))
                return false;

            var update = Builders<User>.Update
                .Set(u => u.SecurityStamp, AuthSecurityStampService.NewStamp())
                .Set(u => u.Sessions, new List<ActiveSession>());
            var result = await _mongoDb.Users.UpdateOneAsync(
                u => u.UserId == userId && !u.IsDeleted,
                update
            );

            if (result.MatchedCount > 0)
            {
                if (_securityStampService != null)
                    await _securityStampService.InvalidateUserAsync(userId);
                if (_auditService != null)
                    await _auditService.LogSecurityEventAsync(userId, "AllTokensRevoked", "Info", "User revoked all active sessions.");
            }

            return result.MatchedCount > 0;
        }

        public async Task<bool> PatchCurrentUserAsync(string userId, object request)
        {
            if (string.IsNullOrWhiteSpace(userId) || request == null)
                return false;

            var user = await _mongoDb.Users
                .Find(u => u.UserId == userId && !u.IsDeleted)
                .FirstOrDefaultAsync();

            if (user == null)
                return false;

            try
            {
                var json = JsonSerializer.Serialize(request);
                var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);
                if (data == null || data.Count == 0)
                    return false;

                var updates = new List<UpdateDefinition<User>>();
                foreach (var kvp in data)
                {
                    switch (kvp.Key.ToLowerInvariant())
                    {
                        case "fullname" when kvp.Value.ValueKind == JsonValueKind.String:
                            var fn = kvp.Value.GetString();
                            if (!string.IsNullOrWhiteSpace(fn))
                                updates.Add(Builders<User>.Update.Set(u => u.FullName, fn));
                            break;
                        case "phone":
                            var updatedPhone = kvp.Value.ValueKind == JsonValueKind.Null ? null : kvp.Value.GetString();
                            updates.Add(Builders<User>.Update.Set(u => u.Phone, updatedPhone));
                            if (!string.Equals(user.Phone?.Trim(), updatedPhone?.Trim(), StringComparison.Ordinal))
                            {
                                updates.Add(Builders<User>.Update.Set(u => u.IsPhoneVerified, false));
                                updates.Add(Builders<User>.Update.Set(u => u.PhoneOtp, null));
                                updates.Add(Builders<User>.Update.Set(u => u.PhoneOtpExpiry, null));
                                updates.Add(Builders<User>.Update.Set(u => u.PhoneOtpAttemptCount, 0));
                            }
                            break;
                        case "gender" when kvp.Value.ValueKind == JsonValueKind.String:
                            updates.Add(Builders<User>.Update.Set(u => u.Gender, kvp.Value.GetString() ?? string.Empty));
                            break;
                        case "dateofbirth":
                            if (kvp.Value.ValueKind == JsonValueKind.Null)
                                updates.Add(Builders<User>.Update.Set(u => u.DateOfBirth, null));
                            else if (kvp.Value.ValueKind == JsonValueKind.String && kvp.Value.TryGetDateTime(out var dob))
                                updates.Add(Builders<User>.Update.Set(u => u.DateOfBirth, dob));
                            break;
                        case "profilepicture":
                            updates.Add(Builders<User>.Update.Set(u => u.ProfilePicture, kvp.Value.ValueKind == JsonValueKind.Null ? null : kvp.Value.GetString()));
                            break;
                        case "preferredexamlanguage" when kvp.Value.ValueKind == JsonValueKind.String:
                            updates.Add(Builders<User>.Update.Set(
                                u => u.PreferredExamLanguage,
                                ExamPlatform.BuildingBlocks.Common.LanguageNormalizer.Normalize(kvp.Value.GetString())));
                            break;
                        case "rollnumber" when kvp.Value.ValueKind == JsonValueKind.String:
                            var rollVal = kvp.Value.GetString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(rollVal))
                                updates.Add(Builders<User>.Update.Set(u => u.RollNumber, rollVal));
                            break;
                        case "timezoneid" when kvp.Value.ValueKind == JsonValueKind.String:
                            var tzVal = kvp.Value.GetString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(tzVal))
                                updates.Add(Builders<User>.Update.Set(u => u.TimeZoneId, tzVal));
                            break;
                    }
                }

                if (updates.Count == 0)
                    return false;

                var result = await _mongoDb.Users.UpdateOneAsync(
                    u => u.UserId == userId && !u.IsDeleted,
                    Builders<User>.Update.Combine(updates)
                );

                if (result.MatchedCount > 0)
                {
                    if (_relationalSync != null)
                        await _relationalSync.SyncUserByIdAsync(userId);
                    if (_auditService != null)
                        await _auditService.LogAuditAsync(userId, "ProfilePatched", "User patched profile settings.");
                }

                return result.MatchedCount > 0;
            }
            catch
            {
                return false;
            }
        }

        public async Task<object?> GetSecuritySettingsAsync(string userId)
        {
            var user = await _mongoDb.Users
                .Find(u => u.UserId == userId && !u.IsDeleted)
                .FirstOrDefaultAsync();

            if (user == null)
                return null;

            return new
            {
                mfaEnabled = user.MfaEnabled,
                emailVerified = user.IsEmailVerified,
                phoneVerified = user.IsPhoneVerified,
                isActive = user.IsActive,
                isLocked = user.IsLocked,
                lastLoginAt = user.LastLoginAt
            };
        }

        public async Task<List<object>> GetUserActivityAsync(string userId, int page = 1, int pageSize = 10)
        {
            var safePage = Math.Max(1, page);
            var safePageSize = Math.Clamp(pageSize, 1, 100);

            var logs = await _mongoDb.AuditLogs
                .Find(a => a.UserId == userId)
                .SortByDescending(a => a.Timestamp)
                .Skip((safePage - 1) * safePageSize)
                .Limit(safePageSize)
                .ToListAsync();

            if (logs.Count > 0)
            {
                return logs.Select(l => (object)new
                {
                    id = l.Id,
                    action = l.ActionType,
                    details = l.Details,
                    ipAddress = l.IpAddress,
                    userAgent = l.UserAgent,
                    timestamp = l.Timestamp
                }).ToList();
            }

            var user = await _mongoDb.Users
                .Find(u => u.UserId == userId && !u.IsDeleted)
                .FirstOrDefaultAsync();

            if (user == null)
                return new List<object>();

            return (user.Sessions ?? new List<ActiveSession>())
                .OrderByDescending(s => s.CreatedAt)
                .Skip((safePage - 1) * safePageSize)
                .Take(safePageSize)
                .Select(s => (object)new
                {
                    sessionId = s.SessionId,
                    ipAddress = s.IpAddress,
                    deviceInfo = s.DeviceInfo,
                    createdAt = s.CreatedAt,
                    expiry = s.Expiry
                })
                .ToList();
        }

        public async Task<ActiveSession?> GetSessionByIdAsync(string userId, string sessionId)
        {
            if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(sessionId))
                return null;

            var user = await _mongoDb.Users
                .Find(u => u.UserId == userId && !u.IsDeleted)
                .FirstOrDefaultAsync();

            if (user == null || user.Sessions == null)
                return null;

            return user.Sessions.FirstOrDefault(s => s.SessionId == sessionId);
        }

        private async Task<string> GenerateUniqueNineDigitUserIdAsync()
        {
            for (int attempt = 0; attempt < 20; attempt++)
            {
                var candidate = RandomNumberGenerator.GetInt32(100_000_000, 1_000_000_000).ToString();
                var exists = await _mongoDb.Users.Find(u => u.UserId == candidate).AnyAsync();
                if (!exists) return candidate;
            }
            throw new InvalidOperationException("Unable to allocate unique 9-digit UserId.");
        }

        private async Task<string> GenerateUniqueReferralCodeAsync()
        {
            const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
            var chars = new char[9];
            chars[0] = 'E';
            chars[1] = 'X';
            chars[2] = 'M';

            for (int attempt = 0; attempt < 25; attempt++)
            {
                for (int i = 3; i < chars.Length; i++)
                {
                    chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
                }

                var code = new string(chars);
                var exists = await _mongoDb.Users.Find(u => u.ReferralCode == code).AnyAsync();
                if (!exists) return code;
            }

            return $"EXM{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}";
        }

        public async Task<string> EnsureReferralCodeAsync(User user)
        {
            if (!string.IsNullOrWhiteSpace(user.ReferralCode))
                return user.ReferralCode;

            var generated = await GenerateUniqueReferralCodeAsync();
            var filter = Builders<User>.Filter.And(
                Builders<User>.Filter.Eq(u => u.UserId, user.UserId),
                Builders<User>.Filter.Or(
                    Builders<User>.Filter.Eq(u => u.ReferralCode, null),
                    Builders<User>.Filter.Eq(u => u.ReferralCode, string.Empty)
                )
            );
            var update = Builders<User>.Update.Set(u => u.ReferralCode, generated);
            var updated = await _mongoDb.Users.FindOneAndUpdateAsync(
                filter,
                update,
                new FindOneAndUpdateOptions<User> { ReturnDocument = ReturnDocument.After });

            if (updated != null && !string.IsNullOrWhiteSpace(updated.ReferralCode))
                return updated.ReferralCode;

            var latest = await _mongoDb.Users.Find(u => u.UserId == user.UserId).FirstOrDefaultAsync();
            return !string.IsNullOrWhiteSpace(latest?.ReferralCode) ? latest.ReferralCode! : generated;
        }

        public async Task<string> EnsureUserReferralCodeAsync(string userId)
        {
            var user = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            if (user == null) return string.Empty;
            return await EnsureReferralCodeAsync(user);
        }

        public async Task<(string ReferralCode, bool CanApplyReferralCode, string? ReferredByCode, bool ReferralRewarded)> GetUserReferralStatusAsync(string userId)
        {
            var user = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            if (user == null)
                return (string.Empty, false, null, false);

            var code = await EnsureReferralCodeAsync(user);
            bool canApply = !user.ReferralRewarded && string.IsNullOrWhiteSpace(user.ReferredByUserId);
            return (code, canApply, user.ReferredByCode, user.ReferralRewarded);
        }

        public async Task<(bool Success, string Message, string? AppliedCode)> ApplyReferralCodeAsync(string currentUserId, string referralCode)
        {
            var normalizedCode = (referralCode ?? string.Empty).Trim().ToUpperInvariant();
            if (string.IsNullOrWhiteSpace(normalizedCode))
                return (false, "Referral code is required.", null);

            var user = await _mongoDb.Users.Find(u => u.UserId == currentUserId && !u.IsDeleted).FirstOrDefaultAsync();
            if (user == null) return (false, "User account not found.", null);
            if (!user.IsActive) return (false, "Account is deactivated.", null);
            if (!user.IsEmailVerified) return (false, "Please verify your email before applying a referral code.", null);
            if (user.ReferralRewarded || !string.IsNullOrWhiteSpace(user.ReferredByUserId))
                return (false, "A referral code has already been applied to your account.", null);

            var referrer = await _mongoDb.Users
                .Find(u => u.ReferralCode == normalizedCode && !u.IsDeleted && u.IsActive)
                .FirstOrDefaultAsync();
            if (referrer == null)
                return (false, "Invalid referral code. Please check and try again.", null);

            if (referrer.UserId == user.UserId)
                return (false, "You cannot apply your own referral code.", null);

            if (string.Equals(referrer.ReferredByUserId, user.UserId, StringComparison.Ordinal))
                return (false, "Circular referral between two accounts is not permitted.", null);

            var claimFilter = Builders<User>.Filter.And(
                Builders<User>.Filter.Eq(u => u.UserId, user.UserId),
                Builders<User>.Filter.Eq(u => u.ReferralRewarded, false),
                Builders<User>.Filter.Or(
                    Builders<User>.Filter.Eq(u => u.ReferredByUserId, null),
                    Builders<User>.Filter.Eq(u => u.ReferredByUserId, string.Empty)
                )
            );
            var claimUpdate = Builders<User>.Update
                .Set(u => u.ReferredByUserId, referrer.UserId)
                .Set(u => u.ReferredByCode, referrer.ReferralCode)
                .Set(u => u.ReferralRewarded, true)
                .Set(u => u.ReferralRewardedAt, DateTime.UtcNow);

            var claimed = await _mongoDb.Users.FindOneAndUpdateAsync(claimFilter, claimUpdate);
            if (claimed == null)
                return (false, "A referral code has already been applied to your account.", null);

            if (_referralRewardHandler != null)
            {
                var (ok, msg) = await _referralRewardHandler.CreditReferralPairAsync(
                    referrer.UserId,
                    referrer.FullName,
                    user.UserId,
                    user.FullName,
                    user.Email,
                    referrer.ReferralCode ?? normalizedCode);

                if (!ok)
                {
                    await _mongoDb.Users.UpdateOneAsync(
                        u => u.UserId == user.UserId,
                        Builders<User>.Update
                            .Set(u => u.ReferredByUserId, null)
                            .Set(u => u.ReferredByCode, null)
                            .Set(u => u.ReferralRewarded, false)
                            .Set(u => u.ReferralRewardedAt, null));
                    return (false, msg, null);
                }
            }

            if (_auditService != null)
                await _auditService.LogAuditAsync(user.UserId, "ReferralApplied", $"Applied referral code {referrer.ReferralCode} from user {referrer.UserId}.");

            return (true, "Referral code applied! 100 coins have been added to both your wallet and your friend's wallet.", referrer.ReferralCode);
        }

        private async Task TryAwardSignupReferralAsync(User user)
        {
            if (_referralRewardHandler == null ||
                string.IsNullOrWhiteSpace(user.ReferredByUserId) ||
                user.ReferralRewarded ||
                user.ReferredByUserId == user.UserId)
            {
                return;
            }

            var referrer = await _mongoDb.Users
                .Find(u => u.UserId == user.ReferredByUserId && !u.IsDeleted && u.IsActive)
                .FirstOrDefaultAsync();
            if (referrer == null || referrer.ReferredByUserId == user.UserId)
                return;

            var claimFilter = Builders<User>.Filter.And(
                Builders<User>.Filter.Eq(u => u.UserId, user.UserId),
                Builders<User>.Filter.Eq(u => u.IsEmailVerified, true),
                Builders<User>.Filter.Eq(u => u.ReferralRewarded, false)
            );
            var claimUpdate = Builders<User>.Update
                .Set(u => u.ReferralRewarded, true)
                .Set(u => u.ReferralRewardedAt, DateTime.UtcNow);

            var claimed = await _mongoDb.Users.FindOneAndUpdateAsync(claimFilter, claimUpdate);
            if (claimed == null) return;

            var (ok, _) = await _referralRewardHandler.CreditReferralPairAsync(
                referrer.UserId,
                referrer.FullName,
                user.UserId,
                user.FullName,
                user.Email,
                user.ReferredByCode ?? referrer.ReferralCode ?? string.Empty);

            if (!ok)
            {
                await _mongoDb.Users.UpdateOneAsync(
                    u => u.UserId == user.UserId,
                    Builders<User>.Update
                        .Set(u => u.ReferralRewarded, false)
                        .Set(u => u.ReferralRewardedAt, null));
                return;
            }

            user.ReferralRewarded = true;
            if (_auditService != null)
                await _auditService.LogAuditAsync(user.UserId, "ReferralRewardGranted", $"Dual 100-coin referral bonus granted with referrer {referrer.UserId}.");
        }

        private List<ActiveSession> CleanupExpiredSessions(List<ActiveSession>? sessions)
        {
            if (sessions == null) return new List<ActiveSession>();
            return sessions.Where(s => s.Expiry > DateTime.UtcNow).ToList();
        }

        private async Task SendOtpEmailAsync(string email, string otp, string subject = "Verify Your Account")
        {
            string emailBody = $@"
                <div style='font-family: Arial, sans-serif; padding: 20px;'>
                    <h2>ExamSolution Security</h2>
                    <p>Your verification code is: <strong style='font-size: 24px; color: #0284c7;'>{otp}</strong></p>
                    <p>This code will expire in 10 minutes.</p>
                </div>";
            await _emailService.SendEmailAsync(email, subject, emailBody);
        }

        private static string GenerateOtp() =>
            RandomNumberGenerator.GetInt32(100_000, 1_000_000).ToString("D6");

        private async Task HandleFailedLoginAttempt(User user, string eventType = "FailedLogin")
        {
            var policy = await GetPolicyOrDefaultAsync();
            var maxAttempts = Math.Clamp(policy.MaxFailedLoginAttempts, 3, 50);
            var lockoutMinutes = Math.Clamp(policy.LockoutDurationMinutes, 1, 1440);

            var incremented = await _mongoDb.Users.FindOneAndUpdateAsync(
                u => u.UserId == user.UserId && !u.IsDeleted,
                Builders<User>.Update.Inc(u => u.FailedLoginAttempts, 1),
                new FindOneAndUpdateOptions<User> { ReturnDocument = ReturnDocument.After });

            var attempts = incremented?.FailedLoginAttempts ?? (user.FailedLoginAttempts + 1);
            if (attempts >= maxAttempts)
            {
                await _mongoDb.Users.UpdateOneAsync(
                    u => u.UserId == user.UserId && !u.IsDeleted,
                    Builders<User>.Update.Set(u => u.IsLocked, true).Set(u => u.LockoutEnd, DateTime.UtcNow.AddMinutes(lockoutMinutes)));
                if (_securityStampService != null)
                    await _securityStampService.InvalidateUserAsync(user.UserId);
                if (_auditService != null)
                    await _auditService.LogSecurityEventAsync(user.UserId, "AccountLocked", "Critical", $"Account locked for {lockoutMinutes}m after {attempts} failed attempts ({eventType}).");
                if (_alertSink != null)
                    await _alertSink.RaiseAlertAsync(new PendingSecurityAlert("AccountLocked", "High", "Account Locked Due to Failed Attempts", $"User {user.UserId} locked after {attempts} failed attempts ({eventType}).", null, user.UserId, "/api/v1/auth/login"));
            }
            else if (_auditService != null)
            {
                await _auditService.LogSecurityEventAsync(user.UserId, eventType, "Warning", $"Failed authentication attempt {attempts}/{maxAttempts}.");
            }
        }

        public async Task<(bool Success, UserDto? User)> UpdateUserPreferencesAsync(string userId, UpdatePreferencesRequest request)
        {
            var user = await _mongoDb.Users.Find(u => u.UserId == userId && !u.IsDeleted).FirstOrDefaultAsync();
            if (user == null) return (false, null);

            var updates = new List<UpdateDefinition<User>>();
            if (!string.IsNullOrWhiteSpace(request.PreferredExamLanguage))
            {
                var lang = ExamPlatform.BuildingBlocks.Common.LanguageNormalizer.Normalize(request.PreferredExamLanguage);
                updates.Add(Builders<User>.Update.Set(u => u.PreferredExamLanguage, lang));
            }
            if (!string.IsNullOrWhiteSpace(request.TimeZoneId))
            {
                updates.Add(Builders<User>.Update.Set(u => u.TimeZoneId, request.TimeZoneId.Trim()));
            }
            if (!string.IsNullOrWhiteSpace(request.RollNumber))
            {
                updates.Add(Builders<User>.Update.Set(u => u.RollNumber, request.RollNumber.Trim()));
            }
            else if (string.IsNullOrWhiteSpace(user.RollNumber))
            {
                updates.Add(Builders<User>.Update.Set(u => u.RollNumber, $"REG-{user.UserId}"));
            }

            if (updates.Count > 0)
            {
                var updated = await _mongoDb.Users.FindOneAndUpdateAsync(
                    u => u.UserId == userId && !u.IsDeleted,
                    Builders<User>.Update.Combine(updates),
                    new FindOneAndUpdateOptions<User> { ReturnDocument = ReturnDocument.After });
                if (updated == null) return (false, null);

                if (_relationalSync != null)
                    await _relationalSync.SyncUserAsync(updated);
                if (_auditService != null)
                    await _auditService.LogAuditAsync(userId, "PreferencesUpdated", "User updated language/timezone preferences.");

                return (true, ToUserDto(updated));
            }

            return (true, ToUserDto(user));
        }

        public static UserDto ToUserDto(User user)
        {
            return new UserDto
            {
                UserId = user.UserId,
                Email = user.Email,
                UserName = user.UserName,
                FullName = user.FullName,
                Phone = user.Phone,
                Gender = user.Gender ?? string.Empty,
                DateOfBirth = user.DateOfBirth,
                RollNumber = string.IsNullOrWhiteSpace(user.RollNumber) ? $"REG-{user.UserId}" : user.RollNumber,
                PreferredExamLanguage = ExamPlatform.BuildingBlocks.Common.LanguageNormalizer.Normalize(user.PreferredExamLanguage),
                TimeZoneId = string.IsNullOrWhiteSpace(user.TimeZoneId) ? "UTC" : user.TimeZoneId,
                CreatedByUserId = user.CreatedByUserId,
                Role = user.Role,
                IsActive = user.IsActive,
                CreatedAt = user.CreatedAt,
                LastLoginAt = user.LastLoginAt,
                ProfilePicture = user.ProfilePicture,
                IsEmailVerified = user.IsEmailVerified,
                MfaEnabled = user.MfaEnabled,
                MfaReenrollmentRequired = user.MfaReenrollmentRequired,
                MfaRejectedReason = user.MfaRejectedReason,
                MfaRejectedAtUtc = user.MfaRejectedAtUtc,
                AssignedRoleIds = user.AssignedRoleIds ?? new List<string>(),
                ReferralCode = user.ReferralCode,
                ReferredByCode = user.ReferredByCode,
                ReferralRewarded = user.ReferralRewarded
            };
        }
    }
}
