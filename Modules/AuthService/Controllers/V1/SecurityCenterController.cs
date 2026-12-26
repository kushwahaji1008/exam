using System.Security.Claims;
using AuthService.Models;
using AuthService.Services;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using ExamPlatform.BuildingBlocks.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MongoDB.Driver;

namespace AuthService.Controllers.V1;

[ApiVersion("1.0")]
[ApiController]
[Route("api/v{version:apiVersion}/security")]
[Authorize]
public sealed class SecurityCenterController : ControllerBase
{
    private readonly AuthService.Services.MongoDbService _mongoDb;
    private readonly SecurityPolicyAndAlertsService _policyAndAlerts;
    private readonly AuditService _auditService;
    private readonly UserService _userService;
    private readonly AuthPermissionAuthorizationService _permService;
    private readonly IReauthenticationVerifier _reauthVerifier;
    private readonly IDbContextFactory<PlatformRelationalDbContext>? _dbFactory;

    public SecurityCenterController(
        AuthService.Services.MongoDbService mongoDb,
        SecurityPolicyAndAlertsService policyAndAlerts,
        AuditService auditService,
        UserService userService,
        AuthPermissionAuthorizationService permService,
        IReauthenticationVerifier reauthVerifier,
        IDbContextFactory<PlatformRelationalDbContext>? dbFactory = null)
    {
        _mongoDb = mongoDb;
        _policyAndAlerts = policyAndAlerts;
        _auditService = auditService;
        _userService = userService;
        _permService = permService;
        _reauthVerifier = reauthVerifier;
        _dbFactory = dbFactory;
    }

    private string? GetActorId() =>
        User.FindFirst("userId")?.Value ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;

    private async Task<IActionResult?> RequireReauthAsync()
    {
        var actorId = GetActorId();
        var token = Request.Headers[IReauthenticationVerifier.HeaderName].FirstOrDefault();
        if (string.IsNullOrEmpty(actorId) || !await _reauthVerifier.ValidateReauthTokenAsync(actorId, token))
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "REAUTH_REQUIRED", message = "Strong re-authentication is required for this critical action." });
        return null;
    }

    // ==========================================
    // 1. SECURITY OVERVIEW
    // ==========================================

    [HttpGet("overview")]
    [RequirePermission(PlatformPermissions.SecurityEventsView)]
    public async Task<IActionResult> GetOverview(CancellationToken ct = default)
    {
        var since24h = DateTime.UtcNow.AddHours(-24);
        var since7d = DateTime.UtcNow.AddDays(-7);

        var totalUsers = await _mongoDb.Users.CountDocumentsAsync(u => !u.IsDeleted, cancellationToken: ct);
        var mfaEnabledUsers = await _mongoDb.Users.CountDocumentsAsync(u => !u.IsDeleted && u.MfaEnabled, cancellationToken: ct);
        var lockedUsers = await _mongoDb.Users.CountDocumentsAsync(u => !u.IsDeleted && u.IsLocked && u.LockoutEnd > DateTime.UtcNow, cancellationToken: ct);
        var failedLogins24h = await _mongoDb.SecurityEvents.CountDocumentsAsync(e => e.EventType == "FailedLogin" && e.Timestamp >= since24h, cancellationToken: ct);
        var failedMfa24h = await _mongoDb.SecurityEvents.CountDocumentsAsync(e => (e.EventType == "MfaFailed" || e.EventType == "MfaReplayBlocked") && e.Timestamp >= since24h, cancellationToken: ct);
        var criticalEvents7d = await _mongoDb.SecurityEvents.CountDocumentsAsync(e => e.EventLevel == "Critical" && e.Timestamp >= since7d, cancellationToken: ct);
        var logins24h = await _mongoDb.AuditLogs.CountDocumentsAsync(a => (a.ActionType == "UserLoggedIn" || a.ActionType == "MfaChallengePassed") && a.Timestamp >= since24h, cancellationToken: ct);
        var roleChanges7d = await _mongoDb.AuditLogs.CountDocumentsAsync(a => a.ActionType.Contains("Role") && a.Timestamp >= since7d, cancellationToken: ct);

        long openAlerts = 0;
        long criticalAlerts = 0;
        if (_dbFactory != null)
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            openAlerts = await db.SecurityAlerts.CountAsync(a => a.Status == "Open", ct);
            criticalAlerts = await db.SecurityAlerts.CountAsync(a => a.Status == "Open" && (a.Severity == "Critical" || a.Severity == "High"), ct);
        }

        return Ok(new
        {
            totalUsers,
            mfaEnabledUsers,
            mfaAdoptionPct = totalUsers > 0 ? Math.Round(mfaEnabledUsers * 100.0 / totalUsers, 1) : 0,
            lockedUsers,
            successfulLogins24h = logins24h,
            failedLogins24h,
            failedMfaAttempts24h = failedMfa24h,
            criticalSecurityEvents7d = criticalEvents7d,
            roleModifications7d = roleChanges7d,
            openSecurityAlerts = openAlerts,
            highPriorityAlerts = criticalAlerts
        });
    }

    // ==========================================
    // 2. 2FA MANAGEMENT DASHBOARD (NO SECRETS EXPOSED!)
    // ==========================================

    [HttpGet("2fa/overview")]
    [RequirePermission(PlatformPermissions.Security2faView)]
    public async Task<IActionResult> GetTwoFactorOverview(CancellationToken ct = default)
    {
        var users = await _mongoDb.Users
            .Find(u => !u.IsDeleted)
            .Project(u => new { u.UserId, u.Role, u.MfaEnabled, u.MfaReenrollmentRequired, u.AssignedRoleIds })
            .ToListAsync(ct);

        var mandatoryRoleIds = (await _mongoDb.Roles.Find(r => r.RequireMfa).Project(r => r.Id).ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
        var policy = await _policyAndAlerts.GetPolicyAsync(ct);

        int superAdmins = 0, superAdminsEnrolled = 0;
        int admins = 0, adminsEnrolled = 0;
        int optionalTotal = 0, optionalEnabled = 0;

        foreach (var u in users)
        {
            bool hasMandatoryCustomRole = u.AssignedRoleIds != null && u.AssignedRoleIds.Any(id => mandatoryRoleIds.Contains(id));
            if (u.Role == UserRole.SuperAdmin)
            {
                superAdmins++;
                if (u.MfaEnabled) superAdminsEnrolled++;
            }
            else if (u.Role == UserRole.Admin)
            {
                admins++;
                if (u.MfaEnabled) adminsEnrolled++;
            }
            else if (!hasMandatoryCustomRole)
            {
                optionalTotal++;
                if (u.MfaEnabled) optionalEnabled++;
            }
        }

        var since7d = DateTime.UtcNow.AddDays(-7);
        var failedMfa7d = await _mongoDb.SecurityEvents.CountDocumentsAsync(
            e => (e.EventType == "MfaFailed" || e.EventType == "MfaReplayBlocked" || e.EventType == "MfaEmailOtpFailed") && e.Timestamp >= since7d,
            cancellationToken: ct);
        var recoveryEvents7d = await _mongoDb.SecurityEvents.CountDocumentsAsync(
            e => (e.EventType == "MfaRecoveryCodeUsed" || e.EventType == "MfaRecoveryCodesRegenerated" || e.EventType == "MfaResetByAdmin" || e.EventType == "MfaRefusedBySuperAdmin") && e.Timestamp >= since7d,
            cancellationToken: ct);

        return Ok(new
        {
            totalUsers = users.Count,
            totalEnabled = users.Count(u => u.MfaEnabled),
            pendingReenrollment = users.Count(u => u.MfaReenrollmentRequired),
            adoptionPct = users.Count > 0 ? Math.Round(users.Count(u => u.MfaEnabled) * 100.0 / users.Count, 1) : 0,
            enforceAdminMfa = policy.EnforceAdminMfa,
            superAdminTotal = superAdmins,
            superAdminEnrolled = superAdminsEnrolled,
            adminTotal = admins,
            adminEnrolled = adminsEnrolled,
            optionalTotal,
            optionalEnabled,
            optionalDisabled = optionalTotal - optionalEnabled,
            failedVerifications7d = failedMfa7d,
            recoveryEvents7d
        });
    }

    [HttpGet("2fa/users")]
    [RequirePermission(PlatformPermissions.Security2faView)]
    public async Task<IActionResult> GetTwoFactorUsers(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        [FromQuery] bool? mfaEnabled = null,
        [FromQuery] UserRole? role = null,
        [FromQuery] string? search = null,
        CancellationToken ct = default)
    {
        var safePage = Math.Max(1, page);
        var safeSize = Math.Clamp(pageSize, 1, 100);
        var fb = Builders<User>.Filter;
        var filter = fb.Eq(u => u.IsDeleted, false);

        if (mfaEnabled.HasValue) filter &= fb.Eq(u => u.MfaEnabled, mfaEnabled.Value);
        if (role.HasValue) filter &= fb.Eq(u => u.Role, role.Value);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var rx = new MongoDB.Bson.BsonRegularExpression(System.Text.RegularExpressions.Regex.Escape(search.Trim()), "i");
            filter &= fb.Or(fb.Regex(u => u.FullName, rx), fb.Regex(u => u.Email, rx), fb.Regex(u => u.UserId, rx));
        }

        var total = await _mongoDb.Users.CountDocumentsAsync(filter, cancellationToken: ct);
        var rows = await _mongoDb.Users.Find(filter)
            .SortByDescending(u => u.Role)
            .ThenBy(u => u.FullName)
            .Skip((safePage - 1) * safeSize)
            .Limit(safeSize)
            .Project(u => new
            {
                u.UserId,
                u.FullName,
                u.Email,
                u.Role,
                u.IsActive,
                u.MfaEnabled,
                u.MfaMethod,
                u.MfaEnrolledAtUtc,
                u.MfaLastVerifiedAtUtc,
                u.MfaReenrollmentRequired,
                u.MfaRejectedReason,
                u.MfaRejectedAtUtc,
                u.AssignedRoleIds,
                RecoveryCodesRemaining = (u.MfaRecoveryCodeHashes != null ? u.MfaRecoveryCodeHashes.Count : 0) + (u.MfaRecoveryCodes != null ? u.MfaRecoveryCodes.Count : 0)
            })
            .ToListAsync(ct);

        var mandatoryRoleIds = (await _mongoDb.Roles.Find(r => r.RequireMfa).Project(r => r.Id).ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
        var policy = await _policyAndAlerts.GetPolicyAsync(ct);

        var data = rows.Select(u => new
        {
            u.UserId,
            u.FullName,
            u.Email,
            Role = u.Role.ToString(),
            u.IsActive,
            u.MfaEnabled,
            u.MfaReenrollmentRequired,
            u.MfaRejectedReason,
            u.MfaRejectedAtUtc,
            MfaMandatory = u.Role == UserRole.SuperAdmin ||
                           u.MfaReenrollmentRequired ||
                           (u.Role == UserRole.Admin && policy.EnforceAdminMfa) ||
                           (u.AssignedRoleIds != null && u.AssignedRoleIds.Any(id => mandatoryRoleIds.Contains(id))),
            u.MfaMethod,
            u.MfaEnrolledAtUtc,
            u.MfaLastVerifiedAtUtc,
            u.RecoveryCodesRemaining
        });

        return Ok(new { totalRecords = total, page = safePage, pageSize = safeSize, totalPages = (int)Math.Ceiling(total / (double)safeSize), data });
    }

    [HttpPost("2fa/users/{userId}/reset")]
    [Authorize(Roles = "SuperAdmin")]
    public async Task<IActionResult> ResetUserMfa(string userId)
    {
        var reauthFail = await RequireReauthAsync();
        if (reauthFail != null) return reauthFail;

        var ok = await _userService.ResetUserMfaAsync(userId, GetActorId());
        return ok
            ? Ok(new { message = "2FA reset completed. User sessions revoked; privileged roles must re-enroll on next login." })
            : NotFound(new { message = "User not found." });
    }

    [HttpPost("2fa/users/{userId}/refuse")]
    [Authorize(Roles = "SuperAdmin")]
    public async Task<IActionResult> RefuseUserMfa(string userId, [FromBody] RefuseMfaRequest? request = null)
    {
        var reauthFail = await RequireReauthAsync();
        if (reauthFail != null) return reauthFail;

        var ok = await _userService.RefuseUserMfaAsync(userId, GetActorId() ?? "SYSTEM", request?.Reason);
        return ok
            ? Ok(new { message = "2FA refused. All sessions revoked — user must create a new 2FA setup on their next login." })
            : NotFound(new { message = "User not found." });
    }

    // ==========================================
    // 3. SECURITY POLICIES
    // ==========================================

    [HttpGet("policies")]
    [RequirePermission(PlatformPermissions.SecuritySettingsManage)]
    public async Task<IActionResult> GetPolicies(CancellationToken ct = default)
    {
        return Ok(await _policyAndAlerts.GetPolicyDocumentAsync(ct));
    }

    [HttpPut("policies")]
    [Authorize(Roles = "SuperAdmin")]
    public async Task<IActionResult> UpdatePolicies([FromBody] UpdateSecurityPolicyRequest request, CancellationToken ct = default)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var reauthFail = await RequireReauthAsync();
        if (reauthFail != null) return reauthFail;

        var before = await _policyAndAlerts.GetPolicyDocumentAsync(ct);
        var updated = await _policyAndAlerts.UpdatePolicyAsync(request, GetActorId() ?? "SuperAdmin", ct);

        await _auditService.LogAuditAsync(
            GetActorId() ?? "SuperAdmin", "SecurityPolicyUpdated",
            $"Updated security policy (MinPw={updated.PasswordMinLength}, Lockout={updated.MaxFailedLoginAttempts}/{updated.LockoutDurationMinutes}m, EnforceAdminMfa={updated.EnforceAdminMfa}).",
            HttpContext.Connection.RemoteIpAddress?.ToString(),
            Request.Headers["User-Agent"].ToString(),
            "SuperAdmin", "SecurityPolicy", "DEFAULT", "Success",
            System.Text.Json.JsonSerializer.Serialize(before),
            System.Text.Json.JsonSerializer.Serialize(updated));

        return Ok(updated);
    }

    // ==========================================
    // 4. SECURITY ALERTS
    // ==========================================

    [HttpGet("alerts")]
    [RequirePermission(PlatformPermissions.SecurityAlertsView)]
    public async Task<IActionResult> GetAlerts(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        [FromQuery] string? status = null,
        [FromQuery] string? severity = null,
        [FromQuery] string? alertType = null,
        CancellationToken ct = default)
    {
        return Ok(await _policyAndAlerts.GetAlertsAsync(page, pageSize, status, severity, alertType, ct));
    }

    [HttpPost("alerts/{alertId:guid}/acknowledge")]
    [RequirePermission(PlatformPermissions.SecurityAlertsManage)]
    public async Task<IActionResult> AcknowledgeAlert(Guid alertId, CancellationToken ct = default)
    {
        var alert = await _policyAndAlerts.AcknowledgeAlertAsync(alertId, GetActorId() ?? "System", ct);
        if (alert == null) return NotFound(new { message = "Alert not found." });
        await _auditService.LogAuditAsync(GetActorId() ?? "System", "SecurityAlertAcknowledged", $"Acknowledged alert {alertId} ({alert.AlertType}).", resourceType: "SecurityAlert", resourceId: alertId.ToString());
        return Ok(alert);
    }

    [HttpPost("alerts/{alertId:guid}/resolve")]
    [RequirePermission(PlatformPermissions.SecurityAlertsManage)]
    public async Task<IActionResult> ResolveAlert(Guid alertId, [FromBody] ResolveAlertRequest? request = null, CancellationToken ct = default)
    {
        var alert = await _policyAndAlerts.ResolveAlertAsync(alertId, request?.Status ?? "Resolved", request?.ResolutionNote, GetActorId() ?? "System", ct);
        if (alert == null) return NotFound(new { message = "Alert not found." });
        await _auditService.LogAuditAsync(GetActorId() ?? "System", "SecurityAlertResolved", $"Marked alert {alertId} as {alert.Status}.", resourceType: "SecurityAlert", resourceId: alertId.ToString());
        return Ok(alert);
    }

    // ==========================================
    // 5. ACTIVE SESSIONS & AUDIT INTEGRITY
    // ==========================================

    [HttpGet("sessions")]
    [RequirePermission(PlatformPermissions.MonitoringSessionsView)]
    public async Task<IActionResult> GetAllActiveSessions([FromQuery] int page = 1, [FromQuery] int pageSize = 50, CancellationToken ct = default)
    {
        var safePage = Math.Max(1, page);
        var safeSize = Math.Clamp(pageSize, 1, 100);
        var now = DateTime.UtcNow;

        var users = await _mongoDb.Users
            .Find(u => !u.IsDeleted && u.Sessions.Any(s => s.Expiry > now))
            .Project(u => new { u.UserId, u.FullName, u.Email, u.Role, u.Sessions })
            .ToListAsync(ct);

        var allSessions = users
            .SelectMany(u => (u.Sessions ?? new List<ActiveSession>())
                .Where(s => s.Expiry > now)
                .Select(s => new
                {
                    s.SessionId,
                    u.UserId,
                    u.FullName,
                    u.Email,
                    Role = u.Role.ToString(),
                    s.IpAddress,
                    s.DeviceInfo,
                    s.UserAgent,
                    StartedAtUtc = s.CreatedAt,
                    s.LastActivityAtUtc,
                    ExpiresAtUtc = s.Expiry,
                    DurationSeconds = Math.Max(0, (long)(now - s.CreatedAt).TotalSeconds),
                    s.MfaVerified
                }))
            .OrderByDescending(s => s.LastActivityAtUtc)
            .ToList();

        var total = allSessions.Count;
        return Ok(new
        {
            totalRecords = total,
            page = safePage,
            pageSize = safeSize,
            totalPages = (int)Math.Ceiling(total / (double)safeSize),
            data = allSessions.Skip((safePage - 1) * safeSize).Take(safeSize).ToList()
        });
    }

    [HttpPost("sessions/{userId}/{sessionId}/revoke")]
    [RequirePermission(PlatformPermissions.MonitoringSessionsRevoke)]
    public async Task<IActionResult> RevokeSession(string userId, string sessionId)
    {
        var res = await _mongoDb.Users.UpdateOneAsync(
            u => u.UserId == userId && !u.IsDeleted,
            Builders<User>.Update.PullFilter(u => u.Sessions, s => s.SessionId == sessionId));

        if (_dbFactory != null)
        {
            await using var db = await _dbFactory.CreateDbContextAsync();
            var sqlSess = await db.UserSessions.FirstOrDefaultAsync(s => s.SessionId == sessionId && s.UserId == userId);
            if (sqlSess != null)
            {
                sqlSess.IsActive = false;
                sqlSess.RevokedAtUtc = DateTime.UtcNow;
                sqlSess.RevokedReason = "RevokedByAdmin";
                await db.SaveChangesAsync();
            }
        }

        if (res.ModifiedCount > 0)
            await _auditService.LogAuditAsync(GetActorId() ?? "Admin", "SessionRevokedByAdmin", $"Revoked session {sessionId} for user {userId}.", resourceType: "Session", resourceId: sessionId);

        return res.ModifiedCount > 0
            ? Ok(new { message = "Session revoked successfully." })
            : NotFound(new { message = "Session not found." });
    }

    [HttpGet("audit-logs/verify-integrity")]
    [Authorize(Roles = "SuperAdmin")]
    public async Task<IActionResult> VerifyAuditChainIntegrity([FromQuery] int maxRecords = 5000, CancellationToken ct = default)
    {
        var result = await _auditService.VerifyIntegrityAsync(maxRecords, ct);
        return Ok(result);
    }

    // ==========================================
    // 6. APPLICATION CONFIGURATION SETTINGS
    // ==========================================

    [HttpGet("application-settings")]
    [RequirePermission(PlatformPermissions.SystemSettingsManage)]
    public async Task<IActionResult> GetApplicationSettings(CancellationToken ct = default)
    {
        return Ok(await _policyAndAlerts.GetApplicationSettingsAsync(ct));
    }

    [HttpPut("application-settings/{key}")]
    [Authorize(Roles = "SuperAdmin")]
    public async Task<IActionResult> UpsertApplicationSetting(string key, [FromBody] UpsertApplicationSettingRequest request, CancellationToken ct = default)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var reauthFail = await RequireReauthAsync();
        if (reauthFail != null) return reauthFail;

        try
        {
            var saved = await _policyAndAlerts.UpsertApplicationSettingAsync(key, request, GetActorId() ?? "SuperAdmin", ct);
            await _auditService.LogAuditAsync(
                GetActorId() ?? "SuperAdmin", "ApplicationSettingUpdated",
                $"Updated setting '{saved.SettingKey}' in category '{saved.Category}'.",
                actorRole: "SuperAdmin", resourceType: "ApplicationSetting", resourceId: saved.SettingKey);
            return Ok(new
            {
                saved.SettingKey,
                saved.Category,
                ValueJson = saved.IsSecret ? "\"[REDACTED]\"" : saved.ValueJson,
                saved.Description,
                saved.IsSecret,
                saved.UpdatedAtUtc
            });
        }
        catch (System.Text.Json.JsonException)
        {
            return BadRequest(new { message = "ValueJson must be valid JSON." });
        }
    }
}
