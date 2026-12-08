using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using Microsoft.EntityFrameworkCore;
using PlatformEngagementService.Contracts;
using PlatformEngagementService.Models;

namespace PlatformEngagementService.Services;

public sealed class TeacherConnectionService
{
    private readonly IDbContextFactory<PlatformRelationalDbContext> _dbFactory;
    private readonly IEngagementDirectoryAndCatalogPort _directory;
    private readonly IRealtimeNotificationDispatcher? _notifier;

    public TeacherConnectionService(
        IDbContextFactory<PlatformRelationalDbContext> dbFactory,
        IEngagementDirectoryAndCatalogPort directory,
        IRealtimeNotificationDispatcher? notifier = null)
    {
        _dbFactory = dbFactory;
        _directory = directory;
        _notifier = notifier;
    }

    private static string BuildPairGuard(string teacherUserId, string adminUserId) =>
        $"{teacherUserId}::{adminUserId}";

    public async Task<List<ConnectionSearchCandidateDto>> SearchAdminsForTeacherAsync(
        string teacherUserId,
        string? search,
        CancellationToken ct = default)
    {
        var admins = await _directory.SearchUsersByRoleAsync("Admin", search, 50, ct);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var activeConns = await db.TeacherAdminConnections
            .AsNoTracking()
            .Where(c => c.TeacherUserId == teacherUserId && (c.Status == "Pending" || c.Status == "Accepted"))
            .ToListAsync(ct);

        var connByAdmin = activeConns.ToDictionary(c => c.AdminUserId, StringComparer.Ordinal);

        return admins.Select(a =>
        {
            connByAdmin.TryGetValue(a.UserId, out var c);
            return new ConnectionSearchCandidateDto(
                a.UserId,
                a.FullName,
                a.Email,
                a.Role,
                a.ProfilePicture,
                c?.Status ?? "None",
                c?.Id,
                c?.InitiatedBy);
        }).ToList();
    }

    public async Task<List<ConnectionSearchCandidateDto>> SearchTeachersForAdminAsync(
        string adminUserId,
        string? search,
        CancellationToken ct = default)
    {
        var teachers = await _directory.SearchUsersByRoleAsync("Teacher", search, 50, ct);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var activeConns = await db.TeacherAdminConnections
            .AsNoTracking()
            .Where(c => c.AdminUserId == adminUserId && (c.Status == "Pending" || c.Status == "Accepted"))
            .ToListAsync(ct);

        var connByTeacher = activeConns.ToDictionary(c => c.TeacherUserId, StringComparer.Ordinal);

        return teachers.Select(t =>
        {
            connByTeacher.TryGetValue(t.UserId, out var c);
            return new ConnectionSearchCandidateDto(
                t.UserId,
                t.FullName,
                t.Email,
                t.Role,
                t.ProfilePicture,
                c?.Status ?? "None",
                c?.Id,
                c?.InitiatedBy);
        }).ToList();
    }

    /// <summary>
    /// Method A: Teacher finds an Admin and sends a connection request.
    /// </summary>
    public Task<(bool Success, int StatusCode, string Message, TeacherAdminConnectionDto? Connection)> CreateTeacherToAdminRequestAsync(
        string teacherUserId,
        string adminUserId,
        string? note,
        CancellationToken ct = default) =>
        CreateRequestCoreAsync(teacherUserId, adminUserId, "Teacher", note, ct);

    /// <summary>
    /// Method B: Admin finds a Teacher and sends a connection invitation.
    /// </summary>
    public Task<(bool Success, int StatusCode, string Message, TeacherAdminConnectionDto? Connection)> CreateAdminToTeacherRequestAsync(
        string adminUserId,
        string teacherUserId,
        string? note,
        CancellationToken ct = default) =>
        CreateRequestCoreAsync(teacherUserId, adminUserId, "Admin", note, ct);

    private async Task<(bool Success, int StatusCode, string Message, TeacherAdminConnectionDto? Connection)> CreateRequestCoreAsync(
        string teacherUserId,
        string adminUserId,
        string initiatedBy,
        string? note,
        CancellationToken ct)
    {
        teacherUserId = teacherUserId.Trim();
        adminUserId = adminUserId.Trim();

        if (string.IsNullOrWhiteSpace(teacherUserId) || string.IsNullOrWhiteSpace(adminUserId))
            return (false, 400, "Both TeacherUserId and AdminUserId are required.", null);
        if (string.Equals(teacherUserId, adminUserId, StringComparison.Ordinal))
            return (false, 400, "Cannot connect a user to themselves.", null);

        var users = await _directory.GetUsersByIdsAsync(new[] { teacherUserId, adminUserId }, ct);
        if (!users.TryGetValue(teacherUserId, out var teacher) || !string.Equals(teacher.Role, "Teacher", StringComparison.OrdinalIgnoreCase))
            return (false, 404, "Target teacher account was not found.", null);
        if (!users.TryGetValue(adminUserId, out var admin) ||
            (!string.Equals(admin.Role, "Admin", StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(admin.Role, "SuperAdmin", StringComparison.OrdinalIgnoreCase)))
            return (false, 404, "Target admin account was not found (only Admin or SuperAdmin roles support Teacher-Admin connections).", null);
        if (!teacher.IsActive || !admin.IsActive)
            return (false, 400, "Both accounts must be active to establish a connection.", null);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await EngagementSqlHelper.EnsureUsersExistAsync(db, _directory, new[] { teacherUserId, adminUserId }, ct);

        var pairGuard = BuildPairGuard(teacherUserId, adminUserId);
        var existingActive = await db.TeacherAdminConnections
            .FirstOrDefaultAsync(c => c.ActivePairGuard == pairGuard, ct);

        if (existingActive != null)
        {
            var msg = existingActive.Status == "Accepted"
                ? "An active Teacher-Admin connection already exists between these two accounts."
                : "A pending connection request already exists between these two accounts.";
            return (false, 409, msg, null);
        }

        var entity = new SqlTeacherAdminConnection
        {
            Id = Guid.NewGuid(),
            TeacherUserId = teacherUserId,
            AdminUserId = adminUserId,
            InitiatedBy = initiatedBy,
            Status = "Pending",
            ActivePairGuard = pairGuard,
            RequestNote = note?.Trim(),
            RequestedAtUtc = DateTime.UtcNow,
            Version = 1
        };

        db.TeacherAdminConnections.Add(entity);
        db.ConnectionHistory.Add(new SqlConnectionHistory
        {
            Id = Guid.NewGuid(),
            ConnectionId = entity.Id,
            TeacherUserId = teacherUserId,
            AdminUserId = adminUserId,
            ActorUserId = initiatedBy == "Teacher" ? teacherUserId : adminUserId,
            FromStatus = "None",
            ToStatus = "Pending",
            Note = entity.RequestNote,
            CreatedAtUtc = DateTime.UtcNow
        });

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            return (false, 409, "A pending or active connection request already exists for this Teacher-Admin pair.", null);
        }

        if (_notifier != null)
        {
            var recipientId = initiatedBy == "Teacher" ? adminUserId : teacherUserId;
            var actorName = initiatedBy == "Teacher" ? teacher.FullName : admin.FullName;
            await _notifier.SendNotificationAsync(
                recipientId,
                "New Connection Request",
                $"{actorName} ({initiatedBy}) sent you a Teacher-Admin connection request.",
                "Connection",
                initiatedBy == "Teacher" ? "/admin/connections" : "/teacher/connections",
                ct);
        }

        return (true, 200, "Connection request sent.", ToDto(entity, users));
    }

    public async Task<(bool Success, int StatusCode, string Message, TeacherAdminConnectionDto? Connection)> RespondAsync(
        Guid connectionId,
        string actorUserId,
        bool accept,
        string? note,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var entity = await db.TeacherAdminConnections.FirstOrDefaultAsync(c => c.Id == connectionId, ct);
        if (entity == null) return (false, 404, "Connection request not found.", null);

        if (entity.Status != "Pending")
            return (false, 400, $"Only pending requests can be responded to (current status: {entity.Status}).", null);

        // Strictly only the RECIPIENT can accept or reject!
        var expectedResponderId = string.Equals(entity.InitiatedBy, "Teacher", StringComparison.OrdinalIgnoreCase)
            ? entity.AdminUserId
            : entity.TeacherUserId;

        if (!string.Equals(actorUserId, expectedResponderId, StringComparison.Ordinal))
            return (false, 403, "Only the recipient of this connection request can accept or reject it.", null);

        var newStatus = accept ? "Accepted" : "Rejected";
        entity.Status = newStatus;
        entity.ResponseNote = note?.Trim();
        entity.RespondedAtUtc = DateTime.UtcNow;
        entity.Version++;

        // Clear unique active-pair guard if rejected so a future fresh request isn't blocked forever
        if (!accept)
            entity.ActivePairGuard = null;

        db.ConnectionHistory.Add(new SqlConnectionHistory
        {
            Id = Guid.NewGuid(),
            ConnectionId = entity.Id,
            TeacherUserId = entity.TeacherUserId,
            AdminUserId = entity.AdminUserId,
            ActorUserId = actorUserId,
            FromStatus = "Pending",
            ToStatus = newStatus,
            Note = entity.ResponseNote,
            CreatedAtUtc = DateTime.UtcNow
        });

        await db.SaveChangesAsync(ct);

        var users = await _directory.GetUsersByIdsAsync(new[] { entity.TeacherUserId, entity.AdminUserId }, ct);
        if (_notifier != null)
        {
            var initiatorId = entity.InitiatedBy == "Teacher" ? entity.TeacherUserId : entity.AdminUserId;
            var responderName = users.TryGetValue(actorUserId, out var u) ? u.FullName : actorUserId;
            await _notifier.SendNotificationAsync(
                initiatorId,
                accept ? "Connection Approved" : "Connection Declined",
                accept
                    ? $"{responderName} accepted your Teacher-Admin connection request."
                    : $"{responderName} declined your Teacher-Admin connection request.",
                "Connection",
                entity.InitiatedBy == "Teacher" ? "/teacher/connections" : "/admin/connections",
                ct);
        }

        return (true, 200, accept ? "Connection approved." : "Connection rejected.", ToDto(entity, users));
    }

    public async Task<(bool Success, int StatusCode, string Message)> CancelAsync(
        Guid connectionId,
        string actorUserId,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var entity = await db.TeacherAdminConnections.FirstOrDefaultAsync(c => c.Id == connectionId, ct);
        if (entity == null) return (false, 404, "Connection request not found.");

        if (entity.Status != "Pending")
            return (false, 400, "Only pending connection requests can be cancelled.");

        var initiatorId = string.Equals(entity.InitiatedBy, "Teacher", StringComparison.OrdinalIgnoreCase)
            ? entity.TeacherUserId
            : entity.AdminUserId;
        if (!string.Equals(actorUserId, initiatorId, StringComparison.Ordinal))
            return (false, 403, "Only the requester can cancel a pending connection request.");

        entity.Status = "Cancelled";
        entity.ActivePairGuard = null;
        entity.RespondedAtUtc = DateTime.UtcNow;
        entity.Version++;

        db.ConnectionHistory.Add(new SqlConnectionHistory
        {
            Id = Guid.NewGuid(),
            ConnectionId = entity.Id,
            TeacherUserId = entity.TeacherUserId,
            AdminUserId = entity.AdminUserId,
            ActorUserId = actorUserId,
            FromStatus = "Pending",
            ToStatus = "Cancelled",
            CreatedAtUtc = DateTime.UtcNow
        });

        await db.SaveChangesAsync(ct);
        return (true, 200, "Connection request cancelled.");
    }

    public async Task<(bool Success, int StatusCode, string Message)> RevokeAsync(
        Guid connectionId,
        string actorUserId,
        string actorRole,
        string? reason,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var entity = await db.TeacherAdminConnections.FirstOrDefaultAsync(c => c.Id == connectionId, ct);
        if (entity == null) return (false, 404, "Connection not found.");

        bool isParticipant = string.Equals(actorUserId, entity.TeacherUserId, StringComparison.Ordinal) ||
                             string.Equals(actorUserId, entity.AdminUserId, StringComparison.Ordinal);
        bool isSuperAdmin = string.Equals(actorRole, "SuperAdmin", StringComparison.OrdinalIgnoreCase);
        if (!isParticipant && !isSuperAdmin)
            return (false, 403, "You are not authorized to revoke this connection.");

        if (entity.Status != "Accepted")
            return (false, 400, "Only active accepted connections can be revoked.");

        entity.Status = "Revoked";
        entity.ActivePairGuard = null;
        entity.RevokedAtUtc = DateTime.UtcNow;
        entity.RevokedByUserId = actorUserId;
        entity.ResponseNote = reason?.Trim() ?? entity.ResponseNote;
        entity.Version++;

        db.ConnectionHistory.Add(new SqlConnectionHistory
        {
            Id = Guid.NewGuid(),
            ConnectionId = entity.Id,
            TeacherUserId = entity.TeacherUserId,
            AdminUserId = entity.AdminUserId,
            ActorUserId = actorUserId,
            FromStatus = "Accepted",
            ToStatus = "Revoked",
            Note = reason?.Trim(),
            CreatedAtUtc = DateTime.UtcNow
        });

        await db.SaveChangesAsync(ct);

        if (_notifier != null)
        {
            var notifyTargets = new[] { entity.TeacherUserId, entity.AdminUserId }
                .Where(id => !string.Equals(id, actorUserId, StringComparison.Ordinal))
                .Distinct();
            foreach (var targetId in notifyTargets)
            {
                await _notifier.SendNotificationAsync(
                    targetId,
                    "Connection Revoked",
                    $"A Teacher-Admin connection ({entity.Id}) was revoked.",
                    "Connection",
                    targetId == entity.TeacherUserId ? "/teacher/connections" : "/admin/connections",
                    ct);
            }
        }

        return (true, 200, "Connection revoked immediately. Admin access to that teacher's data is terminated.");
    }

    public async Task<MyConnectionsResponseDto> GetMyConnectionsAsync(
        string userId,
        string role,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var rows = await db.TeacherAdminConnections
            .AsNoTracking()
            .Where(c => c.TeacherUserId == userId || c.AdminUserId == userId)
            .OrderByDescending(c => c.RequestedAtUtc)
            .ToListAsync(ct);

        var connIds = rows.Select(r => r.Id).ToList();
        var historyRows = connIds.Count > 0
            ? await db.ConnectionHistory
                .AsNoTracking()
                .Where(h => connIds.Contains(h.ConnectionId))
                .OrderByDescending(h => h.CreatedAtUtc)
                .Take(100)
                .ToListAsync(ct)
            : new List<SqlConnectionHistory>();

        var userIds = rows.SelectMany(r => new[] { r.TeacherUserId, r.AdminUserId }).Distinct();
        var users = await _directory.GetUsersByIdsAsync(userIds, ct);

        var isTeacherCaller = string.Equals(role, "Teacher", StringComparison.OrdinalIgnoreCase);

        var incoming = rows
            .Where(r => r.Status == "Pending" && (isTeacherCaller ? r.InitiatedBy == "Admin" : r.InitiatedBy == "Teacher"))
            .Select(r => ToDto(r, users))
            .ToList();

        var outgoing = rows
            .Where(r => r.Status == "Pending" && (isTeacherCaller ? r.InitiatedBy == "Teacher" : r.InitiatedBy == "Admin"))
            .Select(r => ToDto(r, users))
            .ToList();

        var active = rows
            .Where(r => r.Status == "Accepted")
            .Select(r => ToDto(r, users))
            .ToList();

        var past = rows
            .Where(r => r.Status is "Rejected" or "Cancelled" or "Revoked")
            .Select(r => ToDto(r, users))
            .ToList();

        var historyDtos = historyRows.Select(h => new ConnectionHistoryItemDto(
            h.Id, h.ConnectionId, h.TeacherUserId, h.AdminUserId,
            h.ActorUserId, h.FromStatus, h.ToStatus, h.Note, h.CreatedAtUtc)).ToList();

        return new MyConnectionsResponseDto(incoming, outgoing, active, past, historyDtos);
    }

    public async Task<List<TeacherAdminConnectionDto>> GetAllConnectionsForSuperAdminAsync(
        string? status = null,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var query = db.TeacherAdminConnections.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(status))
            query = query.Where(c => c.Status == status.Trim());

        var rows = await query.OrderByDescending(c => c.RequestedAtUtc).Take(300).ToListAsync(ct);
        var users = await _directory.GetUsersByIdsAsync(rows.SelectMany(r => new[] { r.TeacherUserId, r.AdminUserId }).Distinct(), ct);
        return rows.Select(r => ToDto(r, users)).ToList();
    }

    private static TeacherAdminConnectionDto ToDto(
        SqlTeacherAdminConnection c,
        IReadOnlyDictionary<string, ConnectionUserSummaryDto> users)
    {
        users.TryGetValue(c.TeacherUserId, out var t);
        users.TryGetValue(c.AdminUserId, out var a);
        return new TeacherAdminConnectionDto(
            c.Id,
            c.TeacherUserId,
            c.AdminUserId,
            c.InitiatedBy,
            c.Status,
            c.RequestNote,
            c.ResponseNote,
            c.RequestedAtUtc,
            c.RespondedAtUtc,
            c.RevokedAtUtc,
            c.RevokedByUserId,
            t,
            a);
    }
}
