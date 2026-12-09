using CourseService.Models.V1;
using ExamPlatform.BuildingBlocks.Security;

namespace CourseService.Domain;

/// <summary>
/// Pure domain invariants for Course curriculum, YouTube-only video URL delivery, and duplicate-free reordering.
/// </summary>
public static class CourseDomainRules
{
    public static string ValidateAndNormalizeContentUrl(CurriculumType type, string? contentUrl)
    {
        var trimmed = contentUrl?.Trim() ?? string.Empty;
        if (type == CurriculumType.Video)
        {
            if (string.IsNullOrWhiteSpace(trimmed))
                throw new ArgumentException("ContentUrl is required.");
            return YouTubeUrlHelper.RequireValidWatchUrl(trimmed, nameof(CurriculumItem.ContentUrl));
        }

        if (type is CurriculumType.PracticeTest or CurriculumType.UnitTest or CurriculumType.Test or CurriculumType.Quiz or CurriculumType.StudyNotes)
        {
            return string.IsNullOrWhiteSpace(trimmed) ? trimmed : NormalizeLocalDocumentUrl(trimmed);
        }

        if (string.IsNullOrWhiteSpace(trimmed))
            throw new ArgumentException("ContentUrl is required.");

        return NormalizeLocalDocumentUrl(trimmed);
    }

    public static string NormalizeLocalDocumentUrl(string trimmed)
    {
        var normalized = trimmed.Trim();
        var cleanRel = normalized.Replace('\\', '/').TrimStart('/');
        if (cleanRel.StartsWith("storage/uploads/", StringComparison.OrdinalIgnoreCase))
        {
            var relParts = cleanRel["storage/uploads/".Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (relParts.Length == 2)
                return $"/api/v1/files/download/{relParts[0]}/{relParts[1]}";
        }

        const string downloadMarker = "/api/v1/files/download/";
        var idx = normalized.IndexOf(downloadMarker, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            var qIdx = normalized.IndexOf('?', idx);
            if (qIdx >= 0)
                return normalized[..qIdx];
        }

        return normalized;
    }

    public static string? ResolveLocalStoragePath(string? contentUrl, string? explicitLocalPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitLocalPath))
            return explicitLocalPath.Trim().Replace('\\', '/');

        if (string.IsNullOrWhiteSpace(contentUrl))
            return null;

        var trimmed = contentUrl.Trim();
        var qIdx = trimmed.IndexOf('?', StringComparison.Ordinal);
        if (qIdx >= 0) trimmed = trimmed[..qIdx];

        const string marker = "/api/v1/files/download/";
        var idx = trimmed.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;

        var relative = trimmed[(idx + marker.Length)..].Trim('/');
        var parts = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2) return null;

        return $"storage/uploads/{parts[0]}/{parts[1]}";
    }

    public static List<CourseChapter> ReorderChapters(
        IReadOnlyCollection<CourseChapter> existingChapters,
        IReadOnlyList<string> orderedChapterIds)
    {
        if (orderedChapterIds == null || orderedChapterIds.Count == 0)
            throw new ArgumentException("OrderedIds must contain at least one chapter ID.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in orderedChapterIds)
        {
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id))
                throw new ArgumentException("Duplicate or empty chapter ID in reorder request.");
        }

        var map = existingChapters.ToDictionary(c => c.Id, StringComparer.Ordinal);
        var reordered = new List<CourseChapter>(existingChapters.Count);

        foreach (var id in orderedChapterIds)
        {
            if (!map.TryGetValue(id, out var chapter))
                throw new ArgumentException($"Unknown chapter ID '{id}' in reorder request.");

            reordered.Add(chapter);
        }

        if (reordered.Count != existingChapters.Count)
            throw new ArgumentException("OrderedIds must include every chapter ID in the section.");

        for (int i = 0; i < reordered.Count; i++)
        {
            reordered[i].OrderIndex = i;
        }

        return reordered;
    }

    public static List<CourseSection> ReorderSections(
        IReadOnlyCollection<CourseSection> existingSections,
        IReadOnlyList<string> orderedSectionIds)
    {
        if (orderedSectionIds == null || orderedSectionIds.Count == 0)
            throw new ArgumentException("OrderedIds must contain at least one section ID.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in orderedSectionIds)
        {
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id))
                throw new ArgumentException("Duplicate or empty section ID in reorder request.");
        }

        var map = existingSections.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var reordered = new List<CourseSection>(existingSections.Count);

        foreach (var id in orderedSectionIds)
        {
            if (!map.TryGetValue(id, out var section))
                throw new ArgumentException($"Unknown section ID '{id}' in reorder request.");

            reordered.Add(section);
        }

        if (reordered.Count != existingSections.Count)
            throw new ArgumentException("OrderedIds must include every section ID in the course.");

        for (int i = 0; i < reordered.Count; i++)
        {
            reordered[i].OrderIndex = i;
        }

        return reordered;
    }

    public static List<CurriculumItem> ReorderItems(
        IReadOnlyCollection<CurriculumItem> existingItems,
        IReadOnlyList<string> orderedItemIds)
    {
        if (orderedItemIds == null || orderedItemIds.Count == 0)
            throw new ArgumentException("OrderedIds must contain at least one curriculum item ID.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in orderedItemIds)
        {
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id))
                throw new ArgumentException("Duplicate or empty item ID in reorder request.");
        }

        var map = existingItems.ToDictionary(i => i.Id, StringComparer.Ordinal);
        var reordered = new List<CurriculumItem>(existingItems.Count);

        foreach (var id in orderedItemIds)
        {
            if (!map.TryGetValue(id, out var item))
                throw new ArgumentException($"Unknown curriculum item ID '{id}' in reorder request.");

            reordered.Add(item);
        }

        if (reordered.Count != existingItems.Count)
            throw new ArgumentException("OrderedIds must include every curriculum item ID in the section.");

        for (int i = 0; i < reordered.Count; i++)
        {
            reordered[i].OrderIndex = i;
        }

        return reordered;
    }

    public static Course CreateSanitizedCourseView(Course source, bool hasFullCurriculumAccess, bool includeFreePreviewUrls)
    {
        if (hasFullCurriculumAccess)
            return source;

        return new Course
        {
            Id = source.Id,
            CourseId = source.CourseId,
            Title = source.Title,
            Description = source.Description,
            ThumbnailUrl = source.ThumbnailUrl,
            Status = source.Status,
            Level = source.Level,
            CoursePrice = source.CoursePrice,
            DiscountCoursePrice = source.DiscountCoursePrice,
            EnrollmentCount = source.EnrollmentCount,
            CreatedBy = source.CreatedBy,
            InstructorIds = source.InstructorIds ?? new List<string>(),
            CreatedAt = source.CreatedAt,
            UpdatedAt = source.UpdatedAt,
            Version = source.Version,
            Sections = (source.Sections ?? new List<CourseSection>()).Select(s => CreateSanitizedSectionView(s, hasFullCurriculumAccess, includeFreePreviewUrls)).ToList()
        };
    }

    public static CourseSection CreateSanitizedSectionView(CourseSection source, bool hasFullCurriculumAccess, bool includeFreePreviewUrls)
    {
        if (hasFullCurriculumAccess)
            return source;

        static CurriculumItem SanitizeItem(CurriculumItem i, bool includePreview) => new()
        {
            Id = i.Id,
            Title = i.Title,
            Description = i.Description,
            Type = i.Type,
            ContentUrl = (includePreview && i.IsFreePreview) ? i.ContentUrl : string.Empty,
            LocalStoragePath = null,
            ChapterId = i.ChapterId,
            AssessmentId = i.AssessmentId,
            OrderIndex = i.OrderIndex,
            IsFreePreview = i.IsFreePreview,
            DurationSeconds = i.DurationSeconds
        };

        return new CourseSection
        {
            Id = source.Id,
            Title = source.Title,
            OrderIndex = source.OrderIndex,
            Items = (source.Items ?? new List<CurriculumItem>()).Select(i => SanitizeItem(i, includeFreePreviewUrls)).ToList(),
            Chapters = (source.Chapters ?? new List<CourseChapter>()).Select(ch => new CourseChapter
            {
                Id = ch.Id,
                Title = ch.Title,
                Description = ch.Description,
                OrderIndex = ch.OrderIndex,
                CreatedAt = ch.CreatedAt,
                UpdatedAt = ch.UpdatedAt,
                Contents = (ch.Contents ?? new List<CurriculumItem>()).Select(i => SanitizeItem(i, includeFreePreviewUrls)).ToList()
            }).ToList()
        };
    }
}
