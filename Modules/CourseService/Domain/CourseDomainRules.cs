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
        if (string.IsNullOrWhiteSpace(contentUrl))
            throw new ArgumentException("ContentUrl is required.");

        var trimmed = contentUrl.Trim();
        if (type == CurriculumType.Video)
        {
            return YouTubeUrlHelper.RequireValidWatchUrl(trimmed, nameof(CurriculumItem.ContentUrl));
        }

        return trimmed;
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

        return new CourseSection
        {
            Id = source.Id,
            Title = source.Title,
            OrderIndex = source.OrderIndex,
            Items = (source.Items ?? new List<CurriculumItem>()).Select(i => new CurriculumItem
            {
                Id = i.Id,
                Title = i.Title,
                Type = i.Type,
                ContentUrl = (includeFreePreviewUrls && i.IsFreePreview) ? i.ContentUrl : string.Empty,
                OrderIndex = i.OrderIndex,
                IsFreePreview = i.IsFreePreview,
                DurationSeconds = i.DurationSeconds
            }).ToList()
        };
    }
}
