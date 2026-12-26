using System.ComponentModel.DataAnnotations;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace AuthService.Models;

// ==========================================
// MONGODB SECURITY DOCUMENTS
// ==========================================

[BsonIgnoreExtraElements]
public class MfaChallengeDocument
{
    [BsonId]
    [BsonRepresentation(BsonType.String)]
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string TokenHash { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    /// <summary>Verify | Enroll | Reauth</summary>
    public string Purpose { get; set; } = "Verify";
    public string Method { get; set; } = "TOTP";
    public int FailedAttempts { get; set; }
    public int MaxAttempts { get; set; } = 5;
    public DateTime ExpiresAtUtc { get; set; }
    public DateTime? ConsumedAtUtc { get; set; }
    public string? CreatedIp { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

[BsonIgnoreExtraElements]
public class MfaEmailOtpDocument
{
    [BsonId]
    [BsonRepresentation(BsonType.String)]
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ChallengeId { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string CodeHash { get; set; } = string.Empty;
    public int FailedAttempts { get; set; }
    public DateTime ExpiresAtUtc { get; set; }
    public DateTime? ConsumedAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

[BsonIgnoreExtraElements]
public class SecurityPolicyDocument
{
    [BsonId]
    [BsonRepresentation(BsonType.String)]
    public string PolicyKey { get; set; } = "DEFAULT";
    public bool EnforceAdminMfa { get; set; } = true;
    public bool EnforceSuperAdminMfa { get; set; } = true;
    public int PasswordMinLength { get; set; } = 8;
    public bool PasswordRequireUppercase { get; set; } = true;
    public bool PasswordRequireLowercase { get; set; } = true;
    public bool PasswordRequireDigit { get; set; } = true;
    public bool PasswordRequireSymbol { get; set; } = false;
    public int MaxFailedLoginAttempts { get; set; } = 5;
    public int LockoutDurationMinutes { get; set; } = 15;
    public int SessionTimeoutMinutes { get; set; } = 10080; // 7 days
    public int AccessTokenLifetimeMinutes { get; set; } = 120;
    public int ReauthTokenLifetimeMinutes { get; set; } = 5;
    public int AuditRetentionDays { get; set; } = 365;
    public int TrafficRetentionDays { get; set; } = 90;
    public int ActivityRetentionDays { get; set; } = 180;
    public int SpikeRpmThreshold { get; set; } = 600;
    public int FailedBurstThreshold { get; set; } = 25;
    public int Error5xxBurstThreshold { get; set; } = 15;
    public int SlowRequestThresholdMs { get; set; } = 1500;
    public string? UpdatedByUserId { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

[BsonIgnoreExtraElements]
public class ApplicationSettingDocument
{
    [BsonId]
    [BsonRepresentation(BsonType.String)]
    public string SettingKey { get; set; } = string.Empty;
    public string Category { get; set; } = "General";
    public string ValueJson { get; set; } = "{}";
    public string? Description { get; set; }
    public bool IsSecret { get; set; }
    public string? UpdatedByUserId { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

// ==========================================
// 2FA & RE-AUTH REQUEST / RESPONSE DTOs
// ==========================================

public class MfaEnrollStartRequest
{
    [Required] public string MfaChallengeToken { get; set; } = string.Empty;
}

public class MfaEnrollConfirmRequest
{
    [Required] public string MfaChallengeToken { get; set; } = string.Empty;
    [Required] public string Code { get; set; } = string.Empty;
}

public class MfaEmailOtpSendRequest
{
    [Required] public string MfaChallengeToken { get; set; } = string.Empty;
}

public class MfaEmailOtpVerifyRequest
{
    [Required] public string MfaChallengeToken { get; set; } = string.Empty;
    [Required] public string Code { get; set; } = string.Empty;
}

public class MfaStepUpRequest
{
    [Required] public string Password { get; set; } = string.Empty;
    [Required] public string Code { get; set; } = string.Empty;
}

public class ReauthenticateRequest
{
    [Required] public string Password { get; set; } = string.Empty;
    public string? Code { get; set; }
}

public class SuspendUserRequest
{
    public string? Reason { get; set; }
}

public class RefuseMfaRequest
{
    [StringLength(500)]
    public string? Reason { get; set; }
}

public class GrantUserPermissionRequest
{
    [Required] public string PermissionName { get; set; } = string.Empty;
    /// <summary>Allow | Deny</summary>
    public string Effect { get; set; } = "Allow";
    public string? Reason { get; set; }
    public DateTime? ExpiresAtUtc { get; set; }
}

public class UpdateSecurityPolicyRequest
{
    public bool EnforceAdminMfa { get; set; } = true;
    [Range(6, 64)] public int PasswordMinLength { get; set; } = 8;
    public bool PasswordRequireUppercase { get; set; } = true;
    public bool PasswordRequireLowercase { get; set; } = true;
    public bool PasswordRequireDigit { get; set; } = true;
    public bool PasswordRequireSymbol { get; set; } = false;
    [Range(3, 50)] public int MaxFailedLoginAttempts { get; set; } = 5;
    [Range(1, 1440)] public int LockoutDurationMinutes { get; set; } = 15;
    [Range(15, 43200)] public int SessionTimeoutMinutes { get; set; } = 10080;
    [Range(5, 1440)] public int AccessTokenLifetimeMinutes { get; set; } = 120;
    [Range(1, 30)] public int ReauthTokenLifetimeMinutes { get; set; } = 5;
    [Range(7, 3650)] public int AuditRetentionDays { get; set; } = 365;
    [Range(7, 730)] public int TrafficRetentionDays { get; set; } = 90;
    [Range(7, 730)] public int ActivityRetentionDays { get; set; } = 180;
    [Range(20, 100000)] public int SpikeRpmThreshold { get; set; } = 600;
    [Range(5, 5000)] public int FailedBurstThreshold { get; set; } = 25;
    [Range(3, 1000)] public int Error5xxBurstThreshold { get; set; } = 15;
    [Range(100, 60000)] public int SlowRequestThresholdMs { get; set; } = 1500;
}

public class UpsertApplicationSettingRequest
{
    public string Category { get; set; } = "General";
    [Required] public string ValueJson { get; set; } = "{}";
    public string? Description { get; set; }
    public bool IsSecret { get; set; } = false;
}

public class ResolveAlertRequest
{
    public string Status { get; set; } = "Resolved"; // Resolved | Dismissed
    public string? ResolutionNote { get; set; }
}
