using System.Text.Json;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using ExamService.Models;
using Microsoft.EntityFrameworkCore;
using MongoDB.Driver;

namespace ExamService.Services;

public partial class ExamSeriesManagementService
{
    public async Task<bool> CanUserManageSeriesAsync(
        ExamSeries series,
        string? callerUserId,
        string? callerRole,
        string? requiredPermission = null,
        CancellationToken ct = default)
    {
        if (string.Equals(callerRole, "SuperAdmin", StringComparison.OrdinalIgnoreCase))
            return true;

        if (string.Equals(callerRole, "Admin", StringComparison.OrdinalIgnoreCase))
        {
            if (_scopeAuth != null)
                return await _scopeAuth.CanManageSeriesAsync(series.SeriesId, callerUserId, callerRole, requiredPermission, ct);
            return true;
        }

        if (string.IsNullOrWhiteSpace(callerUserId))
            return false;

        if (string.Equals(series.CreatedBy, callerUserId, StringComparison.Ordinal))
            return true;

        if (!string.Equals(callerRole, "Teacher", StringComparison.OrdinalIgnoreCase))
            return false;

        if (_scopeAuth != null)
            return await _scopeAuth.CanManageSeriesAsync(series.SeriesId, callerUserId, callerRole, requiredPermission, ct);

        return series.AssignedTeacherIds != null &&
               series.AssignedTeacherIds.Contains(callerUserId, StringComparer.Ordinal);
    }

    public async Task<(bool Success, int StatusCode, string Message, ExamSeries? Series)> CreateSeriesWithTeachersAsync(
        CreateExamSeriesRequest request,
        string userId,
        string? callerRole,
        CancellationToken ct = default)
    {
        var requestedAssignments = MergeSeriesTeacherInputs(request.AssignedTeacherIds, request.TeacherAssignments);
        if (requestedAssignments.Count > 0)
        {
            if (!IsAdminOrSuperAdmin(callerRole))
            {
                return (false, 403, "Only Admins or SuperAdmins can assign other teachers to an Exam Series.", null);
            }

            foreach (var item in requestedAssignments)
            {
                if (!await IsTeacherEligibleInternalAsync(userId, callerRole, item.TeacherUserId, ct))
                {
                    return (false, 403, $"Teacher '{item.TeacherUserId}' is not eligible for assignment. Only Teachers created by you or accepted in Teacher-Admin Connections can be assigned.", null);
                }
            }
        }

        var series = await CreateSeriesAsync(request, userId);

        if (requestedAssignments.Count > 0)
        {
            var assignedIds = requestedAssignments.Select(a => a.TeacherUserId).Distinct(StringComparer.Ordinal).ToList();
            await _mongoDb.ExamSeries.UpdateOneAsync(
                s => s.Id == series.Id,
                Builders<ExamSeries>.Update
                    .Set(s => s.AssignedTeacherIds, assignedIds)
                    .Set(s => s.UpdatedAt, DateTime.UtcNow),
                cancellationToken: ct);
            series.AssignedTeacherIds = assignedIds;

            await PersistSeriesTeacherAssignmentsAsync(series.SeriesId, requestedAssignments, userId, isInitialCreate: true, ct);
        }

        return (true, 201, "Exam series created successfully.", series);
    }

    public async Task<(bool Success, int StatusCode, string Message)> UpdateSeriesWithTeachersAsync(
        string seriesId,
        UpdateExamSeriesRequest request,
        string callerUserId,
        string? callerRole,
        CancellationToken ct = default)
    {
        var hasTeacherPayload = request.AssignedTeacherIds != null || request.TeacherAssignments != null;
        if (hasTeacherPayload)
        {
            if (!IsAdminOrSuperAdmin(callerRole))
                return (false, 403, "Only Admins or SuperAdmins can update teacher assignments.");

            var requestedAssignments = MergeSeriesTeacherInputs(request.AssignedTeacherIds, request.TeacherAssignments);
            foreach (var item in requestedAssignments)
            {
                if (!await IsTeacherEligibleInternalAsync(callerUserId, callerRole, item.TeacherUserId, ct))
                {
                    return (false, 403, $"Teacher '{item.TeacherUserId}' is not eligible for assignment by this Admin.");
                }
            }

            var updated = await UpdateSeriesAsync(seriesId, request);
            if (!updated) return (false, 404, "Exam series not found.");

            var assignedIds = requestedAssignments.Select(a => a.TeacherUserId).Distinct(StringComparer.Ordinal).ToList();
            await _mongoDb.ExamSeries.UpdateOneAsync(
                s => s.SeriesId == seriesId,
                Builders<ExamSeries>.Update
                    .Set(s => s.AssignedTeacherIds, assignedIds)
                    .Set(s => s.UpdatedAt, DateTime.UtcNow),
                cancellationToken: ct);

            await ReplaceSeriesTeacherAssignmentsAsync(seriesId, requestedAssignments, callerUserId, ct);
            return (true, 200, "Exam series updated successfully.");
        }

        var ok = await UpdateSeriesAsync(seriesId, request);
        return ok
            ? (true, 200, "Exam series updated successfully.")
            : (false, 404, "Exam series not found.");
    }

    public async Task<List<EligibleTeacherSummaryDto>> GetEligibleTeachersForAdminAsync(
        string callerUserId,
        string? callerRole,
        CancellationToken ct = default)
    {
        if (!IsAdminOrSuperAdmin(callerRole) || _relationalDbFactory == null)
            return new List<EligibleTeacherSummaryDto>();

        await using var db = await _relationalDbFactory.CreateDbContextAsync(ct);

        HashSet<string> eligibleIds;
        if (_scopeAuth != null)
        {
            eligibleIds = await _scopeAuth.GetEligibleTeacherIdsForAdminAsync(callerUserId, callerRole, ct);
        }
        else
        {
            eligibleIds = (await db.UserDirectory.AsNoTracking()
                .Where(u => u.Role == "Teacher" && !u.IsDeleted && u.IsActive &&
                            (string.Equals(callerRole, "SuperAdmin") || u.CreatedByUserId == callerUserId))
                .Select(u => u.UserId)
                .ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        }

        if (eligibleIds.Count == 0)
            return new List<EligibleTeacherSummaryDto>();

        var connectedSet = string.Equals(callerRole, "Admin", StringComparison.OrdinalIgnoreCase)
            ? (await db.TeacherAdminConnections.AsNoTracking()
                .Where(c => c.AdminUserId == callerUserId && c.Status == "Accepted")
                .Select(c => c.TeacherUserId)
                .ToListAsync(ct)).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);

        var users = await db.UserDirectory.AsNoTracking()
            .Where(u => eligibleIds.Contains(u.UserId) && !u.IsDeleted && u.IsActive)
            .OrderBy(u => u.FullName)
            .ToListAsync(ct);

        return users.Select(u => new EligibleTeacherSummaryDto(
            UserId: u.UserId,
            Name: u.FullName,
            Email: u.EmailNormalized,
            Username: u.EmailNormalized,
            CreatedByUserId: u.CreatedByUserId,
            IsConnectedWithAdmin: connectedSet.Contains(u.UserId),
            IsCreatedByAdmin: string.Equals(u.CreatedByUserId, callerUserId, StringComparison.Ordinal)))
            .ToList();
    }

    public async Task<List<SeriesTeacherAssignmentDto>> GetSeriesTeachersAsync(
        string seriesId,
        CancellationToken ct = default)
    {
        var series = await GetSeriesByIdAsync(seriesId);
        if (series == null || _relationalDbFactory == null)
            return new List<SeriesTeacherAssignmentDto>();

        await using var db = await _relationalDbFactory.CreateDbContextAsync(ct);
        var activeRows = await db.SeriesTeacherAssignments.AsNoTracking()
            .Where(a => a.SeriesId == series.SeriesId && a.IsActive)
            .OrderBy(a => a.AssignedAtUtc)
            .ToListAsync(ct);

        var teacherIds = activeRows.Select(r => r.TeacherUserId)
            .Concat(series.AssignedTeacherIds ?? new List<string>())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var users = teacherIds.Count > 0
            ? await db.UserDirectory.AsNoTracking()
                .Where(u => teacherIds.Contains(u.UserId))
                .ToDictionaryAsync(u => u.UserId, StringComparer.Ordinal, ct)
            : new Dictionary<string, SqlUserDirectory>(StringComparer.Ordinal);

        var list = activeRows.Select(r =>
        {
            users.TryGetValue(r.TeacherUserId, out var u);
            return new SeriesTeacherAssignmentDto(
                r.SeriesId,
                r.TeacherUserId,
                u?.FullName ?? r.TeacherUserId,
                u?.EmailNormalized ?? string.Empty,
                r.AssignedByUserId,
                r.CanManageExams,
                r.CanManageMaterials,
                r.CanEditSettings,
                r.IsActive,
                r.AssignedAtUtc);
        }).ToList();

        // Backfill display for any teacher id stored in Mongo before SQL row existed
        var existingInList = list.Select(x => x.TeacherUserId).ToHashSet(StringComparer.Ordinal);
        foreach (var tid in series.AssignedTeacherIds ?? new List<string>())
        {
            if (existingInList.Contains(tid)) continue;
            users.TryGetValue(tid, out var u);
            list.Add(new SeriesTeacherAssignmentDto(
                series.SeriesId,
                tid,
                u?.FullName ?? tid,
                u?.EmailNormalized ?? string.Empty,
                series.CreatedBy,
                true,
                true,
                false,
                true,
                series.CreatedAt));
        }

        return list;
    }

    public async Task<(bool Success, int StatusCode, string Message, SeriesTeacherAssignmentDto? Assignment)> AssignOrUpdateSeriesTeacherAsync(
        string seriesId,
        AssignSeriesTeacherRequest request,
        string actorUserId,
        string? actorRole,
        CancellationToken ct = default)
    {
        if (!IsAdminOrSuperAdmin(actorRole))
            return (false, 403, "Only Admins or SuperAdmins can assign teachers to an Exam Series.", null);

        var series = await GetSeriesByIdAsync(seriesId);
        if (series == null)
            return (false, 404, "Exam Series not found.", null);

        if (string.IsNullOrWhiteSpace(request.TeacherUserId))
            return (false, 400, "TeacherUserId is required.", null);

        var teacherId = request.TeacherUserId.Trim();
        if (!await IsTeacherEligibleInternalAsync(actorUserId, actorRole, teacherId, ct))
            return (false, 403, $"Teacher '{teacherId}' is not eligible. Assign only Teachers created by you or connected via Teacher-Admin Connections.", null);

        if (_relationalDbFactory == null)
            return (false, 500, "Relational persistence is not configured.", null);

        await EnsureSeriesCatalogRowExistsAsync(series, ct);

        await using var db = await _relationalDbFactory.CreateDbContextAsync(ct);
        var existing = await db.SeriesTeacherAssignments
            .FirstOrDefaultAsync(a => a.SeriesId == series.SeriesId && a.TeacherUserId == teacherId, ct);

        string action;
        if (existing == null)
        {
            existing = new SqlSeriesTeacherAssignment
            {
                SeriesId = series.SeriesId,
                TeacherUserId = teacherId,
                AssignedByUserId = actorUserId,
                CanManageExams = request.CanManageExams,
                CanManageMaterials = request.CanManageMaterials,
                CanEditSettings = request.CanEditSettings,
                IsActive = true,
                AssignedAtUtc = DateTime.UtcNow,
                RevokedAtUtc = null
            };
            db.SeriesTeacherAssignments.Add(existing);
            action = "Assigned";
        }
        else
        {
            action = existing.IsActive ? "PermissionsUpdated" : "Assigned";
            existing.AssignedByUserId = actorUserId;
            existing.CanManageExams = request.CanManageExams;
            existing.CanManageMaterials = request.CanManageMaterials;
            existing.CanEditSettings = request.CanEditSettings;
            existing.IsActive = true;
            existing.RevokedAtUtc = null;
            if (action == "Assigned") existing.AssignedAtUtc = DateTime.UtcNow;
        }

        db.TeacherAssignmentHistory.Add(new SqlTeacherAssignmentHistory
        {
            TargetType = "ExamSeries",
            TargetId = series.SeriesId,
            TeacherUserId = teacherId,
            ActorUserId = actorUserId,
            Action = action,
            PermissionsJson = JsonSerializer.Serialize(new
            {
                request.CanManageExams,
                request.CanManageMaterials,
                request.CanEditSettings
            }),
            Note = request.Note?.Trim(),
            CreatedAtUtc = DateTime.UtcNow
        });

        await db.SaveChangesAsync(ct);

        await _mongoDb.ExamSeries.UpdateOneAsync(
            s => s.Id == series.Id,
            Builders<ExamSeries>.Update
                .AddToSet(s => s.AssignedTeacherIds, teacherId)
                .Set(s => s.UpdatedAt, DateTime.UtcNow),
            cancellationToken: ct);

        var user = await db.UserDirectory.AsNoTracking().FirstOrDefaultAsync(u => u.UserId == teacherId, ct);
        return (true, 200, $"Teacher {action.ToLowerInvariant()} successfully.", new SeriesTeacherAssignmentDto(
            series.SeriesId,
            teacherId,
            user?.FullName ?? teacherId,
            user?.EmailNormalized ?? string.Empty,
            actorUserId,
            existing.CanManageExams,
            existing.CanManageMaterials,
            existing.CanEditSettings,
            true,
            existing.AssignedAtUtc));
    }

    public async Task<(bool Success, int StatusCode, string Message, SeriesTeacherAssignmentDto? Assignment)> UpdateSeriesTeacherPermissionsAsync(
        string seriesId,
        string teacherUserId,
        UpdateSeriesTeacherPermissionsRequest request,
        string actorUserId,
        string? actorRole,
        CancellationToken ct = default)
    {
        return await AssignOrUpdateSeriesTeacherAsync(
            seriesId,
            new AssignSeriesTeacherRequest
            {
                TeacherUserId = teacherUserId,
                CanManageExams = request.CanManageExams,
                CanManageMaterials = request.CanManageMaterials,
                CanEditSettings = request.CanEditSettings,
                Note = request.Note
            },
            actorUserId,
            actorRole,
            ct);
    }

    public async Task<(bool Success, int StatusCode, string Message)> RemoveSeriesTeacherAsync(
        string seriesId,
        string teacherUserId,
        string actorUserId,
        string? actorRole,
        string? note = null,
        CancellationToken ct = default)
    {
        if (!IsAdminOrSuperAdmin(actorRole))
            return (false, 403, "Only Admins or SuperAdmins can remove teacher assignments.");

        var series = await GetSeriesByIdAsync(seriesId);
        if (series == null)
            return (false, 404, "Exam Series not found.");

        if (_relationalDbFactory != null)
        {
            await EnsureSeriesCatalogRowExistsAsync(series, ct);
            await using var db = await _relationalDbFactory.CreateDbContextAsync(ct);
            var existing = await db.SeriesTeacherAssignments
                .FirstOrDefaultAsync(a => a.SeriesId == series.SeriesId && a.TeacherUserId == teacherUserId && a.IsActive, ct);

            if (existing != null)
            {
                existing.IsActive = false;
                existing.RevokedAtUtc = DateTime.UtcNow;
            }

            db.TeacherAssignmentHistory.Add(new SqlTeacherAssignmentHistory
            {
                TargetType = "ExamSeries",
                TargetId = series.SeriesId,
                TeacherUserId = teacherUserId,
                ActorUserId = actorUserId,
                Action = "Removed",
                PermissionsJson = "{}",
                Note = note?.Trim(),
                CreatedAtUtc = DateTime.UtcNow
            });

            await db.SaveChangesAsync(ct);
        }

        await _mongoDb.ExamSeries.UpdateOneAsync(
            s => s.Id == series.Id,
            Builders<ExamSeries>.Update
                .Pull(s => s.AssignedTeacherIds, teacherUserId)
                .Set(s => s.UpdatedAt, DateTime.UtcNow),
            cancellationToken: ct);

        return (true, 200, "Teacher removed from Exam Series.");
    }

    public async Task<List<SeriesTeacherHistoryDto>> GetSeriesTeacherHistoryAsync(
        string seriesId,
        CancellationToken ct = default)
    {
        if (_relationalDbFactory == null)
            return new List<SeriesTeacherHistoryDto>();

        await using var db = await _relationalDbFactory.CreateDbContextAsync(ct);
        var rows = await db.TeacherAssignmentHistory.AsNoTracking()
            .Where(h => h.TargetType == "ExamSeries" && h.TargetId == seriesId)
            .OrderByDescending(h => h.CreatedAtUtc)
            .Take(100)
            .ToListAsync(ct);

        var ids = rows.Select(r => r.TeacherUserId).Distinct(StringComparer.Ordinal).ToList();
        var names = ids.Count > 0
            ? await db.UserDirectory.AsNoTracking()
                .Where(u => ids.Contains(u.UserId))
                .ToDictionaryAsync(u => u.UserId, u => u.FullName, StringComparer.Ordinal, ct)
            : new Dictionary<string, string>(StringComparer.Ordinal);

        return rows.Select(r => new SeriesTeacherHistoryDto(
            r.Id,
            r.TargetType,
            r.TargetId,
            r.TeacherUserId,
            names.TryGetValue(r.TeacherUserId, out var name) ? name : r.TeacherUserId,
            r.ActorUserId,
            r.Action,
            r.PermissionsJson,
            r.Note,
            r.CreatedAtUtc)).ToList();
    }

    private async Task PersistSeriesTeacherAssignmentsAsync(
        string seriesId,
        List<SeriesTeacherPermissionInput> assignments,
        string actorUserId,
        bool isInitialCreate,
        CancellationToken ct)
    {
        if (_relationalDbFactory == null || assignments.Count == 0) return;

        await using var db = await _relationalDbFactory.CreateDbContextAsync(ct);
        foreach (var item in assignments)
        {
            db.SeriesTeacherAssignments.Add(new SqlSeriesTeacherAssignment
            {
                SeriesId = seriesId,
                TeacherUserId = item.TeacherUserId,
                AssignedByUserId = actorUserId,
                CanManageExams = item.CanManageExams,
                CanManageMaterials = item.CanManageMaterials,
                CanEditSettings = item.CanEditSettings,
                IsActive = true,
                AssignedAtUtc = DateTime.UtcNow
            });

            db.TeacherAssignmentHistory.Add(new SqlTeacherAssignmentHistory
            {
                TargetType = "ExamSeries",
                TargetId = seriesId,
                TeacherUserId = item.TeacherUserId,
                ActorUserId = actorUserId,
                Action = "Assigned",
                PermissionsJson = JsonSerializer.Serialize(new
                {
                    item.CanManageExams,
                    item.CanManageMaterials,
                    item.CanEditSettings
                }),
                Note = isInitialCreate ? "Assigned at series creation" : null,
                CreatedAtUtc = DateTime.UtcNow
            });
        }
        await db.SaveChangesAsync(ct);
    }

    private async Task ReplaceSeriesTeacherAssignmentsAsync(
        string seriesId,
        List<SeriesTeacherPermissionInput> desired,
        string actorUserId,
        CancellationToken ct)
    {
        if (_relationalDbFactory == null) return;

        var series = await GetSeriesByIdAsync(seriesId);
        if (series != null) await EnsureSeriesCatalogRowExistsAsync(series, ct);

        await using var db = await _relationalDbFactory.CreateDbContextAsync(ct);
        var existingRows = await db.SeriesTeacherAssignments
            .Where(a => a.SeriesId == seriesId)
            .ToListAsync(ct);

        var desiredMap = desired.ToDictionary(x => x.TeacherUserId, StringComparer.Ordinal);
        foreach (var row in existingRows.Where(r => r.IsActive && !desiredMap.ContainsKey(r.TeacherUserId)))
        {
            row.IsActive = false;
            row.RevokedAtUtc = DateTime.UtcNow;
            db.TeacherAssignmentHistory.Add(new SqlTeacherAssignmentHistory
            {
                TargetType = "ExamSeries",
                TargetId = seriesId,
                TeacherUserId = row.TeacherUserId,
                ActorUserId = actorUserId,
                Action = "Removed",
                PermissionsJson = "{}",
                CreatedAtUtc = DateTime.UtcNow
            });
        }

        foreach (var item in desired)
        {
            var row = existingRows.FirstOrDefault(r => r.TeacherUserId == item.TeacherUserId);
            if (row == null)
            {
                db.SeriesTeacherAssignments.Add(new SqlSeriesTeacherAssignment
                {
                    SeriesId = seriesId,
                    TeacherUserId = item.TeacherUserId,
                    AssignedByUserId = actorUserId,
                    CanManageExams = item.CanManageExams,
                    CanManageMaterials = item.CanManageMaterials,
                    CanEditSettings = item.CanEditSettings,
                    IsActive = true,
                    AssignedAtUtc = DateTime.UtcNow
                });
                db.TeacherAssignmentHistory.Add(new SqlTeacherAssignmentHistory
                {
                    TargetType = "ExamSeries",
                    TargetId = seriesId,
                    TeacherUserId = item.TeacherUserId,
                    ActorUserId = actorUserId,
                    Action = "Assigned",
                    PermissionsJson = JsonSerializer.Serialize(new { item.CanManageExams, item.CanManageMaterials, item.CanEditSettings }),
                    CreatedAtUtc = DateTime.UtcNow
                });
            }
            else if (!row.IsActive || row.CanManageExams != item.CanManageExams || row.CanManageMaterials != item.CanManageMaterials || row.CanEditSettings != item.CanEditSettings)
            {
                var action = row.IsActive ? "PermissionsUpdated" : "Assigned";
                row.IsActive = true;
                row.RevokedAtUtc = null;
                row.AssignedByUserId = actorUserId;
                row.CanManageExams = item.CanManageExams;
                row.CanManageMaterials = item.CanManageMaterials;
                row.CanEditSettings = item.CanEditSettings;
                db.TeacherAssignmentHistory.Add(new SqlTeacherAssignmentHistory
                {
                    TargetType = "ExamSeries",
                    TargetId = seriesId,
                    TeacherUserId = item.TeacherUserId,
                    ActorUserId = actorUserId,
                    Action = action,
                    PermissionsJson = JsonSerializer.Serialize(new { item.CanManageExams, item.CanManageMaterials, item.CanEditSettings }),
                    CreatedAtUtc = DateTime.UtcNow
                });
            }
        }

        await db.SaveChangesAsync(ct);
    }

    private async Task EnsureSeriesCatalogRowExistsAsync(ExamSeries series, CancellationToken ct)
    {
        if (_seriesPort != null)
            await _seriesPort.SyncSeriesCatalogSqlAsync(series, ct);
    }

    private async Task<bool> IsTeacherEligibleInternalAsync(string adminUserId, string? adminRole, string teacherUserId, CancellationToken ct)
    {
        if (_scopeAuth != null)
            return await _scopeAuth.IsTeacherEligibleForAdminAsync(adminUserId, adminRole, teacherUserId, ct);

        if (_relationalDbFactory == null) return false;
        await using var db = await _relationalDbFactory.CreateDbContextAsync(ct);
        var teacher = await db.UserDirectory.AsNoTracking()
            .FirstOrDefaultAsync(u => u.UserId == teacherUserId && u.Role == "Teacher" && !u.IsDeleted && u.IsActive, ct);
        if (teacher == null) return false;
        if (string.Equals(adminRole, "SuperAdmin", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(teacher.CreatedByUserId, adminUserId, StringComparison.Ordinal)) return true;
        return await db.TeacherAdminConnections.AsNoTracking()
            .AnyAsync(c => c.AdminUserId == adminUserId && c.TeacherUserId == teacherUserId && c.Status == "Accepted", ct);
    }

    private static bool IsAdminOrSuperAdmin(string? role) =>
        string.Equals(role, "Admin", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(role, "SuperAdmin", StringComparison.OrdinalIgnoreCase);

    private static List<SeriesTeacherPermissionInput> MergeSeriesTeacherInputs(
        List<string>? assignedIds,
        List<SeriesTeacherPermissionInput>? assignments)
    {
        var map = new Dictionary<string, SeriesTeacherPermissionInput>(StringComparer.Ordinal);
        if (assignedIds != null)
        {
            foreach (var raw in assignedIds.Where(x => !string.IsNullOrWhiteSpace(x)))
            {
                var id = raw.Trim();
                map[id] = new SeriesTeacherPermissionInput
                {
                    TeacherUserId = id,
                    CanManageExams = true,
                    CanManageMaterials = true,
                    CanEditSettings = false
                };
            }
        }

        if (assignments != null)
        {
            foreach (var item in assignments.Where(a => !string.IsNullOrWhiteSpace(a.TeacherUserId)))
            {
                var id = item.TeacherUserId.Trim();
                map[id] = new SeriesTeacherPermissionInput
                {
                    TeacherUserId = id,
                    CanManageExams = item.CanManageExams,
                    CanManageMaterials = item.CanManageMaterials,
                    CanEditSettings = item.CanEditSettings
                };
            }
        }

        return map.Values.ToList();
    }
}
