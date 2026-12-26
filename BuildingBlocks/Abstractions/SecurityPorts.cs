using System.Collections.Concurrent;

namespace ExamPlatform.BuildingBlocks.Abstractions;

/// <summary>
/// Canonical dynamic RBAC permission constants and categorized metadata for seeding and backend enforcement.
/// </summary>
public static class PlatformPermissions
{
    public const string Wildcard = "*";

    // Dashboard
    public const string DashboardView = "dashboard.view";
    public const string DashboardAnalyticsView = "dashboard.analytics.view";
    public const string DashboardReportsExport = "dashboard.reports.export";

    // User Management
    public const string UsersView = "users.view";
    public const string UsersCreate = "users.create";
    public const string UsersEdit = "users.edit";
    public const string UsersDelete = "users.delete";
    public const string UsersSuspend = "users.suspend";
    public const string UsersActivate = "users.activate";
    public const string UsersRolesAssign = "users.roles.assign";
    public const string UsersPermissionsGrant = "users.permissions.grant";

    // Role Management
    public const string RolesView = "roles.view";
    public const string RolesCreate = "roles.create";
    public const string RolesModify = "roles.modify";
    public const string RolesDelete = "roles.delete";
    public const string RolesAssign = "roles.assign";
    public const string PermissionsManage = "permissions.manage";

    // Security Management
    public const string SecurityEventsView = "security.events.view";
    public const string SecurityAlertsView = "security.alerts.view";
    public const string SecurityAlertsManage = "security.alerts.manage";
    public const string SecurityAuditView = "security.audit.view";
    public const string SecuritySettingsManage = "security.settings.manage";
    public const string Security2faView = "security.2fa.view";
    public const string Security2faManage = "security.2fa.manage";

    // Live Monitoring
    public const string MonitoringUsersView = "monitoring.users.view";
    public const string MonitoringSessionsView = "monitoring.sessions.view";
    public const string MonitoringSessionsRevoke = "monitoring.sessions.revoke";
    public const string MonitoringActivityView = "monitoring.activity.view";
    public const string MonitoringTrafficView = "monitoring.traffic.view";
    public const string MonitoringApiView = "monitoring.api.view";
    public const string MonitoringHealthView = "monitoring.health.view";
    public const string MonitoringReportsView = "monitoring.reports.view";

    // System Management
    public const string SystemConfigManage = "system.config.manage";
    public const string SystemSettingsManage = "system.settings.manage";
    public const string SystemIntegrationsManage = "system.integrations.manage";
    public const string SystemModulesManage = "system.modules.manage";

    // Reporting
    public const string ReportsView = "reports.view";
    public const string ReportsGenerate = "reports.generate";
    public const string ReportsExport = "reports.export";

    public sealed record PermissionDefinitionMeta(string Name, string Category, string Description);

    public static readonly IReadOnlyList<PermissionDefinitionMeta> All = new[]
    {
        // Dashboard
        new PermissionDefinitionMeta(DashboardView, "Dashboard", "View administrative dashboard overview"),
        new PermissionDefinitionMeta(DashboardAnalyticsView, "Dashboard", "View dashboard analytics and trends"),
        new PermissionDefinitionMeta(DashboardReportsExport, "Dashboard", "Export dashboard reports"),

        // User Management
        new PermissionDefinitionMeta(UsersView, "User Management", "View user accounts and profiles"),
        new PermissionDefinitionMeta(UsersCreate, "User Management", "Create new user accounts"),
        new PermissionDefinitionMeta(UsersEdit, "User Management", "Edit user account details"),
        new PermissionDefinitionMeta(UsersDelete, "User Management", "Soft-delete user accounts"),
        new PermissionDefinitionMeta(UsersSuspend, "User Management", "Suspend or lock user accounts"),
        new PermissionDefinitionMeta(UsersActivate, "User Management", "Activate or unlock user accounts"),
        new PermissionDefinitionMeta(UsersRolesAssign, "User Management", "Assign dynamic roles to users"),
        new PermissionDefinitionMeta(UsersPermissionsGrant, "User Management", "Grant or revoke exceptional user permissions"),

        // Role Management
        new PermissionDefinitionMeta(RolesView, "Role Management", "View roles and permission definitions"),
        new PermissionDefinitionMeta(RolesCreate, "Role Management", "Create custom roles"),
        new PermissionDefinitionMeta(RolesModify, "Role Management", "Modify custom roles and MFA requirements"),
        new PermissionDefinitionMeta(RolesDelete, "Role Management", "Delete unused custom roles"),
        new PermissionDefinitionMeta(RolesAssign, "Role Management", "Assign permissions to roles"),
        new PermissionDefinitionMeta(PermissionsManage, "Role Management", "Create, edit, or delete permission definitions"),

        // Security Management
        new PermissionDefinitionMeta(SecurityEventsView, "Security Management", "View security events and authentication logs"),
        new PermissionDefinitionMeta(SecurityAlertsView, "Security Management", "View generated security alerts"),
        new PermissionDefinitionMeta(SecurityAlertsManage, "Security Management", "Acknowledge, resolve, or dismiss security alerts"),
        new PermissionDefinitionMeta(SecurityAuditView, "Security Management", "View tamper-evident audit logs"),
        new PermissionDefinitionMeta(SecuritySettingsManage, "Security Management", "Manage security policies and thresholds"),
        new PermissionDefinitionMeta(Security2faView, "Security Management", "View 2FA enrollment and compliance status"),
        new PermissionDefinitionMeta(Security2faManage, "Security Management", "Reset user 2FA enrollment"),

        // Live Monitoring
        new PermissionDefinitionMeta(MonitoringUsersView, "Live Monitoring", "View online and offline users in real time"),
        new PermissionDefinitionMeta(MonitoringSessionsView, "Live Monitoring", "View active and historical user sessions"),
        new PermissionDefinitionMeta(MonitoringSessionsRevoke, "Live Monitoring", "Revoke active user sessions"),
        new PermissionDefinitionMeta(MonitoringActivityView, "Live Monitoring", "View authenticated application activity events"),
        new PermissionDefinitionMeta(MonitoringTrafficView, "Live Monitoring", "View live HTTP traffic metrics and anomalies"),
        new PermissionDefinitionMeta(MonitoringApiView, "Live Monitoring", "View API endpoint performance and latency"),
        new PermissionDefinitionMeta(MonitoringHealthView, "Live Monitoring", "View infrastructure and system health metrics"),
        new PermissionDefinitionMeta(MonitoringReportsView, "Live Monitoring", "View monitoring summary reports"),

        // System Management
        new PermissionDefinitionMeta(SystemConfigManage, "System Management", "Manage platform application configuration"),
        new PermissionDefinitionMeta(SystemSettingsManage, "System Management", "Manage global system settings"),
        new PermissionDefinitionMeta(SystemIntegrationsManage, "System Management", "Manage external API integrations"),
        new PermissionDefinitionMeta(SystemModulesManage, "System Management", "Manage supported application modules"),

        // Reporting
        new PermissionDefinitionMeta(ReportsView, "Reporting", "View generated reports"),
        new PermissionDefinitionMeta(ReportsGenerate, "Reporting", "Generate new operational and security reports"),
        new PermissionDefinitionMeta(ReportsExport, "Reporting", "Export audit, monitoring, and security reports"),
    };
}

/// <summary>
/// Live backend RBAC evaluation port backed by Redis/memory cache with O(1) generation invalidation.
/// </summary>
public interface IPermissionAuthorizationService
{
    Task<bool> HasPermissionAsync(
        string userId,
        string permission,
        CancellationToken cancellationToken = default);

    Task<EffectivePermissionResult> GetEffectivePermissionsAsync(
        string userId,
        CancellationToken cancellationToken = default);
}

public sealed record EffectivePermissionResult(
    string UserId,
    string PrimaryRole,
    IReadOnlyList<string> DynamicRoleIds,
    IReadOnlyList<string> DynamicRoleNames,
    IReadOnlyList<string> EffectivePermissions,
    bool IsSuperAdmin,
    bool RequiresMandatoryMfa,
    bool MfaEnabled);

/// <summary>
/// Verifies short-lived step-up re-authentication tokens (X-Reauth-Token) for critical SuperAdmin operations.
/// </summary>
public interface IReauthenticationVerifier
{
    public const string HeaderName = "X-Reauth-Token";

    Task<bool> ValidateReauthTokenAsync(
        string userId,
        string? reauthToken,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Cross-module port for writing tamper-evident immutable audit log records.
/// </summary>
public interface IPlatformAuditLogger
{
    Task LogAsync(
        AuditLogEntry entry,
        CancellationToken cancellationToken = default);
}

public sealed record AuditLogEntry(
    string ActorUserId,
    string ActorRole,
    string Action,
    string ResourceType,
    string ResourceId,
    string Outcome,
    string Details,
    string? BeforeJson = null,
    string? AfterJson = null,
    string? IpAddress = null,
    string? UserAgent = null,
    string? CorrelationId = null);

/// <summary>
/// Pending security/traffic alert emitted asynchronously from middleware or modules.
/// </summary>
public sealed record PendingSecurityAlert(
    string AlertType,
    string Severity,
    string Title,
    string Description,
    string? SourceIp = null,
    string? UserId = null,
    string? Endpoint = null,
    string? MetadataJson = null);

/// <summary>
/// Persists deduplicated security alerts and optionally pushes real-time notifications to authorized monitors.
/// </summary>
public interface ISecurityAlertSink
{
    Task RaiseAlertAsync(
        PendingSecurityAlert alert,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Runtime threshold snapshot shared between persisted security policies and TrafficMonitoringService.
/// </summary>
public sealed record TrafficAlertThresholds(
    int SpikeRpmThreshold = 600,
    int FailedBurstThreshold = 25,
    int Error5xxBurstThreshold = 15,
    int RateLimitBurstThreshold = 10,
    int SlowRequestThresholdMs = 1500);

/// <summary>
/// Real-time HTTP traffic telemetry record (strictly zero-PII: no bodies, headers, cookies, or secrets).
/// </summary>
public sealed record TrafficSample(
    DateTime TimestampUtc,
    string Method,
    string EndpointTemplate,
    int StatusCode,
    double DurationMs,
    long BytesIn,
    long BytesOut,
    bool RateLimited,
    string? SourceIp,
    string? UserId);

public sealed record TrafficBucketDelta(
    DateTime BucketStartUtc,
    string HttpMethod,
    string Endpoint,
    long RequestCount,
    long Error4xxCount,
    long Error5xxCount,
    long RateLimitCount,
    long SlowRequestCount,
    double TotalDurationMs,
    double MaxDurationMs,
    long BytesIn,
    long BytesOut);

public sealed record TrafficTimePoint(
    DateTime TimestampUtc,
    long Requests,
    long Errors4xx,
    long Errors5xx,
    double AvgLatencyMs);

public sealed record EndpointPerformanceSnapshot(
    string Method,
    string Endpoint,
    long TotalRequests,
    long Error4xxCount,
    long Error5xxCount,
    long SlowRequestCount,
    double AvgDurationMs,
    double P95DurationMs,
    double MaxDurationMs,
    double ErrorRatePct,
    DateTime LastSeenAtUtc);

public sealed record LiveTrafficSnapshot(
    DateTime GeneratedAtUtc,
    long TotalRequestsSinceBoot,
    long TotalFailed4xxSinceBoot,
    long TotalFailed5xxSinceBoot,
    long TotalRateLimitedSinceBoot,
    long TotalSlowRequestsSinceBoot,
    long TotalBytesIn,
    long TotalBytesOut,
    int ActiveRequests,
    double RequestsPerSecond,
    double RequestsPerMinute,
    double AvgResponseTimeMs,
    double P95ResponseTimeMs,
    Dictionary<string, long> StatusCodeDistribution,
    IReadOnlyList<TrafficTimePoint> Last60Seconds,
    IReadOnlyList<TrafficTimePoint> Last60Minutes,
    IReadOnlyList<EndpointPerformanceSnapshot> TopEndpoints);

public sealed record TrafficAnomalyEvent(
    string Id,
    string AlertType,
    string Severity,
    string Title,
    string Description,
    string? SourceIp,
    string? Endpoint,
    DateTime DetectedAtUtc);

public interface ITrafficTelemetryStore
{
    void RecordRequest(TrafficSample sample);
    void AdjustActiveRequests(int delta);
    void UpdateThresholds(TrafficAlertThresholds thresholds);
    TrafficAlertThresholds GetThresholds();
    LiveTrafficSnapshot GetLiveSnapshot(int topEndpointsLimit = 25);
    IReadOnlyList<EndpointPerformanceSnapshot> GetEndpointStats(int limit = 100);
    IReadOnlyList<TrafficAnomalyEvent> GetRecentAnomalies(int limit = 50);
    IReadOnlyList<TrafficBucketDelta> DrainPendingBuckets();
    IReadOnlyList<PendingSecurityAlert> DrainPendingAlerts();
}

/// <summary>
/// Real OS and .NET runtime health metrics collector. Never returns fabricated values.
/// </summary>
public sealed record SystemHealthMetrics(
    DateTime CapturedAtUtc,
    long UptimeSeconds,
    double? CpuUsagePct,
    int ProcessorCount,
    double MemoryWorkingSetMb,
    double MemoryGcHeapMb,
    double? MemoryTotalSystemMb,
    double? MemoryUsagePct,
    double? DiskUsedGb,
    double? DiskTotalGb,
    double? DiskFreeGb,
    double? DiskUsagePct,
    int ThreadPoolWorkerThreads,
    int ThreadPoolIoThreads,
    long PendingWorkItemCount,
    string OsDescription,
    string FrameworkDescription,
    string MachineName);

public interface ISystemHealthProvider
{
    SystemHealthMetrics CaptureMetrics();
}

/// <summary>
/// Cross-module port to query persisted security policy retention/threshold settings safely.
/// </summary>
public sealed record SecurityPolicySnapshot(
    bool EnforceAdminMfa,
    bool EnforceSuperAdminMfa,
    int PasswordMinLength,
    bool PasswordRequireUppercase,
    bool PasswordRequireLowercase,
    bool PasswordRequireDigit,
    bool PasswordRequireSymbol,
    int MaxFailedLoginAttempts,
    int LockoutDurationMinutes,
    int SessionTimeoutMinutes,
    int AccessTokenLifetimeMinutes,
    int ReauthTokenLifetimeMinutes,
    int AuditRetentionDays,
    int TrafficRetentionDays,
    int ActivityRetentionDays,
    int SpikeRpmThreshold,
    int FailedBurstThreshold,
    int Error5xxBurstThreshold,
    int SlowRequestThresholdMs);

public interface ISecurityPolicyProvider
{
    Task<SecurityPolicySnapshot> GetPolicyAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Cross-module port to record legitimate authenticated application activity events for live monitoring.
/// </summary>
public interface IActivityEventRecorder
{
    Task RecordAsync(
        string userId,
        string role,
        string eventType,
        string? route = null,
        string? description = null,
        string? sessionId = null,
        string? ipAddress = null,
        string? metadataJson = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// In-memory lock-free helper marker for policy names used by [RequirePermission].
/// </summary>
public static class PermissionPolicyNames
{
    public const string Prefix = "PERM:";
    public static string For(string permission) => Prefix + permission;
    public static bool TryExtract(string policyName, out string permission)
    {
        if (!string.IsNullOrWhiteSpace(policyName) && policyName.StartsWith(Prefix, StringComparison.Ordinal))
        {
            permission = policyName[Prefix.Length..];
            return permission.Length > 0;
        }
        permission = string.Empty;
        return false;
    }
}
