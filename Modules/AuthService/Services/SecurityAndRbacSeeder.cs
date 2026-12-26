using AuthService.Models;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using Microsoft.EntityFrameworkCore;
using MongoDB.Driver;

namespace AuthService.Services;

/// <summary>
/// Idempotently seeds canonical RBAC permissions, 7 default system roles, and default security policy
/// into MongoDB and PostgreSQL/SQLite at host startup, syncing traffic alert thresholds.
/// </summary>
public sealed class SecurityAndRbacSeeder : IHostedService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<SecurityAndRbacSeeder> _logger;

    private sealed record DefaultRoleSpec(string Name, string Description, bool RequireMfa, string[] Permissions);

    private static readonly DefaultRoleSpec[] DefaultRoles =
    {
        new(
            "SuperAdmin",
            "Unrestricted platform master administrator with mandatory 2FA.",
            true,
            PlatformPermissions.All.Select(p => p.Name).ToArray()),
        new(
            "Admin",
            "Operational administrator managing Students & Teachers within assigned scope. Mandatory 2FA enforced.",
            true,
            new[]
            {
                PlatformPermissions.DashboardView, PlatformPermissions.DashboardAnalyticsView,
                PlatformPermissions.UsersView, PlatformPermissions.UsersCreate, PlatformPermissions.UsersEdit,
                PlatformPermissions.UsersSuspend, PlatformPermissions.UsersActivate,
                PlatformPermissions.MonitoringUsersView, PlatformPermissions.MonitoringSessionsView,
                PlatformPermissions.MonitoringActivityView, PlatformPermissions.SecurityAuditView,
                PlatformPermissions.ReportsView
            }),
        new(
            "Security Manager",
            "Manages security events, alerts, audit logs, and 2FA compliance monitoring.",
            true,
            new[]
            {
                PlatformPermissions.DashboardView,
                PlatformPermissions.SecurityEventsView, PlatformPermissions.SecurityAlertsView,
                PlatformPermissions.SecurityAlertsManage, PlatformPermissions.SecurityAuditView,
                PlatformPermissions.Security2faView,
                PlatformPermissions.MonitoringUsersView, PlatformPermissions.MonitoringSessionsView,
                PlatformPermissions.MonitoringActivityView, PlatformPermissions.MonitoringTrafficView,
                PlatformPermissions.ReportsView, PlatformPermissions.ReportsExport
            }),
        new(
            "Monitoring Manager",
            "Oversees live user sessions, traffic volume, API latency, and infrastructure health.",
            false,
            new[]
            {
                PlatformPermissions.DashboardView, PlatformPermissions.DashboardAnalyticsView,
                PlatformPermissions.MonitoringUsersView, PlatformPermissions.MonitoringSessionsView,
                PlatformPermissions.MonitoringActivityView, PlatformPermissions.MonitoringTrafficView,
                PlatformPermissions.MonitoringApiView, PlatformPermissions.MonitoringHealthView,
                PlatformPermissions.MonitoringReportsView,
                PlatformPermissions.ReportsView
            }),
        new(
            "Operations Manager",
            "Coordinates operational user lifecycle, analytics, and reports.",
            false,
            new[]
            {
                PlatformPermissions.DashboardView, PlatformPermissions.DashboardAnalyticsView,
                PlatformPermissions.DashboardReportsExport,
                PlatformPermissions.UsersView, PlatformPermissions.UsersEdit,
                PlatformPermissions.UsersSuspend, PlatformPermissions.UsersActivate,
                PlatformPermissions.MonitoringUsersView, PlatformPermissions.MonitoringSessionsView,
                PlatformPermissions.MonitoringActivityView,
                PlatformPermissions.ReportsView, PlatformPermissions.ReportsGenerate, PlatformPermissions.ReportsExport
            }),
        new(
            "Developer",
            "Monitors API latency, traffic patterns, infrastructure health, and integrations.",
            false,
            new[]
            {
                PlatformPermissions.DashboardView,
                PlatformPermissions.MonitoringTrafficView, PlatformPermissions.MonitoringApiView,
                PlatformPermissions.MonitoringHealthView,
                PlatformPermissions.SystemIntegrationsManage
            }),
        new(
            "Support Manager",
            "Handles user support lookup, account activation, and activity inspection.",
            false,
            new[]
            {
                PlatformPermissions.DashboardView,
                PlatformPermissions.UsersView, PlatformPermissions.UsersActivate,
                PlatformPermissions.MonitoringUsersView, PlatformPermissions.MonitoringActivityView,
                PlatformPermissions.ReportsView
            })
    };

    public SecurityAndRbacSeeder(IServiceProvider serviceProvider, ILogger<SecurityAndRbacSeeder> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var mongo = scope.ServiceProvider.GetRequiredService<MongoDbService>();
            var dbFactory = scope.ServiceProvider.GetService<IDbContextFactory<PlatformRelationalDbContext>>();
            var policySvc = scope.ServiceProvider.GetService<SecurityPolicyAndAlertsService>();
            var traffic = scope.ServiceProvider.GetService<ITrafficTelemetryStore>();

            // 1. Seed canonical permissions
            var existingPerms = await mongo.Permissions.Find(_ => true).ToListAsync(cancellationToken);
            var permByName = existingPerms.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);

            foreach (var meta in PlatformPermissions.All)
            {
                if (!permByName.TryGetValue(meta.Name, out var perm))
                {
                    perm = new Permission
                    {
                        Id = Guid.NewGuid().ToString(),
                        Name = meta.Name,
                        Category = meta.Category,
                        Description = meta.Description,
                        IsSystem = true,
                        CreatedAtUtc = DateTime.UtcNow
                    };
                    await mongo.Permissions.InsertOneAsync(perm, cancellationToken: cancellationToken);
                    permByName[meta.Name] = perm;
                }
                else if (string.IsNullOrWhiteSpace(perm.Category) || perm.Category == "General" || !perm.IsSystem)
                {
                    await mongo.Permissions.UpdateOneAsync(
                        p => p.Id == perm.Id,
                        Builders<Permission>.Update
                            .Set(p => p.Category, meta.Category)
                            .Set(p => p.Description, meta.Description)
                            .Set(p => p.IsSystem, true),
                        cancellationToken: cancellationToken);
                    perm.Category = meta.Category;
                    perm.IsSystem = true;
                }
            }

            // 2. Seed default system roles
            var existingRoles = await mongo.Roles.Find(_ => true).ToListAsync(cancellationToken);
            var roleByName = existingRoles.ToDictionary(r => r.Name, StringComparer.OrdinalIgnoreCase);

            foreach (var spec in DefaultRoles)
            {
                var permIds = spec.Permissions
                    .Where(pn => permByName.ContainsKey(pn))
                    .Select(pn => permByName[pn].Id)
                    .Distinct()
                    .ToList();

                if (!roleByName.TryGetValue(spec.Name, out var role))
                {
                    role = new Role
                    {
                        Id = Guid.NewGuid().ToString(),
                        Name = spec.Name,
                        Description = spec.Description,
                        IsSystem = true,
                        IsDefault = true,
                        RequireMfa = spec.RequireMfa,
                        PermissionIds = permIds,
                        CreatedAtUtc = DateTime.UtcNow,
                        UpdatedAtUtc = DateTime.UtcNow
                    };
                    await mongo.Roles.InsertOneAsync(role, cancellationToken: cancellationToken);
                    roleByName[spec.Name] = role;
                }
                else if (!role.IsSystem)
                {
                    var mergedPerms = (role.PermissionIds ?? new List<string>()).Union(permIds).Distinct().ToList();
                    await mongo.Roles.UpdateOneAsync(
                        r => r.Id == role.Id,
                        Builders<Role>.Update
                            .Set(r => r.IsSystem, true)
                            .Set(r => r.IsDefault, true)
                            .Set(r => r.RequireMfa, spec.RequireMfa || role.RequireMfa)
                            .Set(r => r.PermissionIds, mergedPerms)
                            .Set(r => r.UpdatedAtUtc, DateTime.UtcNow),
                        cancellationToken: cancellationToken);
                    role.IsSystem = true;
                    role.PermissionIds = mergedPerms;
                }
            }

            // 3. Mirror RBAC definitions to relational SQL store for reporting/FK parity
            if (dbFactory != null)
            {
                await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
                var sqlPermIds = (await db.PermissionDefinitions.Select(p => p.Id).ToListAsync(cancellationToken))
                    .ToHashSet(StringComparer.Ordinal);
                foreach (var perm in permByName.Values)
                {
                    if (sqlPermIds.Contains(perm.Id)) continue;
                    var existsByName = await db.PermissionDefinitions.AnyAsync(p => p.Name == perm.Name, cancellationToken);
                    if (existsByName) continue;
                    db.PermissionDefinitions.Add(new SqlPermissionDefinition
                    {
                        Id = perm.Id,
                        Name = perm.Name,
                        Category = perm.Category,
                        Description = perm.Description,
                        IsSystem = perm.IsSystem,
                        CreatedAtUtc = perm.CreatedAtUtc
                    });
                }

                var sqlRoleIds = (await db.RoleDefinitions.Select(r => r.Id).ToListAsync(cancellationToken))
                    .ToHashSet(StringComparer.Ordinal);
                foreach (var role in roleByName.Values)
                {
                    if (sqlRoleIds.Contains(role.Id)) continue;
                    var existsByName = await db.RoleDefinitions.AnyAsync(r => r.Name == role.Name, cancellationToken);
                    if (existsByName) continue;
                    db.RoleDefinitions.Add(new SqlRoleDefinition
                    {
                        Id = role.Id,
                        Name = role.Name,
                        Description = role.Description,
                        IsSystem = role.IsSystem,
                        RequireMfa = role.RequireMfa,
                        IsDefault = role.IsDefault,
                        CreatedAtUtc = role.CreatedAtUtc,
                        UpdatedAtUtc = role.UpdatedAtUtc
                    });
                }
                await db.SaveChangesAsync(cancellationToken);
            }

            // 4. Sync default Security Policy thresholds into TrafficMonitoringService
            if (policySvc != null)
            {
                var doc = await policySvc.GetPolicyDocumentAsync(cancellationToken);
                traffic?.UpdateThresholds(new TrafficAlertThresholds(
                    doc.SpikeRpmThreshold,
                    doc.FailedBurstThreshold,
                    doc.Error5xxBurstThreshold,
                    Math.Max(5, doc.FailedBurstThreshold / 2),
                    doc.SlowRequestThresholdMs));
            }

            _logger.LogInformation("RBAC catalog seeded cleanly ({PermCount} permissions, {RoleCount} roles).",
                permByName.Count, roleByName.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Non-fatal startup warning while seeding RBAC catalog / security policy.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
