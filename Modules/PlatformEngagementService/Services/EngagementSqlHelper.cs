using System.Globalization;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using Microsoft.EntityFrameworkCore;
using PlatformEngagementService.Contracts;

namespace PlatformEngagementService.Services;

internal static class EngagementSqlHelper
{
    public static async Task EnsureUsersExistAsync(
        PlatformRelationalDbContext db,
        IEngagementDirectoryAndCatalogPort? directory,
        IEnumerable<string?> rawUserIds,
        CancellationToken ct = default)
    {
        var ids = rawUserIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (ids.Count == 0) return;

        var existingIds = await db.UserDirectory
            .Where(u => ids.Contains(u.UserId))
            .Select(u => u.UserId)
            .ToListAsync(ct);

        var missing = ids.Except(existingIds, StringComparer.Ordinal).ToList();
        if (missing.Count == 0) return;

        var fetched = directory != null
            ? await directory.GetUsersByIdsAsync(missing, ct)
            : new Dictionary<string, Models.ConnectionUserSummaryDto>(StringComparer.Ordinal);

        // Preload existing normalized emails to avoid unique collision
        var candidateEmails = fetched.Values
            .Select(v => (v.Email ?? string.Empty).Trim().ToLowerInvariant())
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Distinct()
            .ToList();

        var takenEmails = candidateEmails.Count > 0
            ? (await db.UserDirectory
                .Where(u => candidateEmails.Contains(u.EmailNormalized))
                .Select(u => u.EmailNormalized)
                .ToListAsync(ct))
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var uid in missing)
        {
            fetched.TryGetValue(uid, out var info);
            var email = (info?.Email ?? string.Empty).Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(email) || !takenEmails.Add(email))
                email = $"{uid.ToLowerInvariant()}+{Guid.NewGuid():N}@sync.local";

            db.UserDirectory.Add(new SqlUserDirectory
            {
                UserId = uid,
                EmailNormalized = email,
                FullName = !string.IsNullOrWhiteSpace(info?.FullName) ? info.FullName : uid,
                Role = !string.IsNullOrWhiteSpace(info?.Role) ? info.Role : "Student",
                ProfilePicture = info?.ProfilePicture,
                IsActive = info?.IsActive ?? true,
                IsApproved = true,
                IsDeleted = false,
                UpdatedAtUtc = DateTime.UtcNow
            });
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Another concurrent request may have inserted the same user directory row; detach failed additions cleanly
            foreach (var entry in db.ChangeTracker.Entries<SqlUserDirectory>().Where(e => e.State == EntityState.Added).ToList())
                entry.State = EntityState.Detached;
        }
    }

    public static TimeZoneInfo ResolveTimeZone(string? tzId)
    {
        if (string.IsNullOrWhiteSpace(tzId)) return TimeZoneInfo.Utc;
        var trimmed = tzId.Trim();
        if (TimeZoneInfo.TryFindSystemTimeZoneById(trimmed, out var tz))
            return tz;
        return TimeZoneInfo.Utc;
    }

    public static string ToLocalDateString(DateTime utcNow, string? tzId)
    {
        var tz = ResolveTimeZone(tzId);
        var utc = utcNow.Kind == DateTimeKind.Utc ? utcNow : DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);
        var local = TimeZoneInfo.ConvertTimeFromUtc(utc, tz);
        return local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    public static (string LocalDate, int IsoYear, int IsoWeek, string WeekKey, string MonthKey) GetCalendarKeys(
        DateTime utcNow,
        string? tzId)
    {
        var tz = ResolveTimeZone(tzId);
        var utc = utcNow.Kind == DateTimeKind.Utc ? utcNow : DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);
        var local = TimeZoneInfo.ConvertTimeFromUtc(utc, tz);
        var localDate = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        int isoYear = ISOWeek.GetYear(local);
        int isoWeek = ISOWeek.GetWeekOfYear(local);
        string weekKey = string.Create(CultureInfo.InvariantCulture, $"{isoYear}-W{isoWeek:D2}");
        string monthKey = local.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        return (localDate, isoYear, isoWeek, weekKey, monthKey);
    }

    public static DateTime GetLocalDayStartUtc(DateTime utcNow, string? tzId)
    {
        var tz = ResolveTimeZone(tzId);
        var utc = utcNow.Kind == DateTimeKind.Utc ? utcNow : DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);
        var localDate = TimeZoneInfo.ConvertTimeFromUtc(utc, tz).Date;
        var localMidnight = DateTime.SpecifyKind(localDate, DateTimeKind.Unspecified);
        return TimeZoneInfo.ConvertTimeToUtc(localMidnight, tz);
    }
}
