using System.Security.Cryptography;
using CourseService.Domain;
using CourseService.Models.V1;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Common;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using Microsoft.EntityFrameworkCore;
using MongoDB.Driver;

namespace CourseService.Services;

public partial class CourseManagementService
{
    public static void NormalizeCourseHierarchy(Course course)
    {
        course.Sections ??= new List<CourseSection>();
        course.Sections = course.Sections.OrderBy(s => s.OrderIndex).ToList();

        for (int sIdx = 0; sIdx < course.Sections.Count; sIdx++)
        {
            var section = course.Sections[sIdx];
            section.OrderIndex = sIdx;
            section.Items ??= new List<CurriculumItem>();
            section.Chapters ??= new List<CourseChapter>();

            // Upgrade legacy flat section items into a default chapter without modifying Item.Id (preserves progress!)
            if (section.Chapters.Count == 0 && section.Items.Count > 0)
            {
                section.Chapters.Add(new CourseChapter
                {
                    Id = $"ch-default-{section.Id}",
                    Title = "General Chapter",
                    Description = "Course content items",
                    OrderIndex = 0,
                    Contents = section.Items.OrderBy(i => i.OrderIndex).ToList(),
                    CreatedAt = course.CreatedAt
                });
            }

            section.Chapters = section.Chapters.OrderBy(ch => ch.OrderIndex).ToList();
            var chapterItemIds = new HashSet<string>(StringComparer.Ordinal);
            for (int cIdx = 0; cIdx < section.Chapters.Count; cIdx++)
            {
                var ch = section.Chapters[cIdx];
                ch.OrderIndex = cIdx;
                ch.Contents ??= new List<CurriculumItem>();
                ch.Contents = ch.Contents.OrderBy(i => i.OrderIndex).ToList();
                for (int iIdx = 0; iIdx < ch.Contents.Count; iIdx++)
                {
                    ch.Contents[iIdx].ChapterId = ch.Id;
                    ch.Contents[iIdx].OrderIndex = iIdx;
                    chapterItemIds.Add(ch.Contents[iIdx].Id);
                }
            }

            // Capture any stray legacy items not yet placed inside a chapter
            var strayItems = section.Items.Where(i => !chapterItemIds.Contains(i.Id)).OrderBy(i => i.OrderIndex).ToList();
            if (strayItems.Count > 0)
            {
                var targetChapter = section.Chapters.FirstOrDefault();
                if (targetChapter == null)
                {
                    targetChapter = new CourseChapter
                    {
                        Id = $"ch-default-{section.Id}",
                        Title = "General Chapter",
                        OrderIndex = 0
                    };
                    section.Chapters.Add(targetChapter);
                }

                int nextOrder = targetChapter.Contents.Count;
                foreach (var stray in strayItems)
                {
                    stray.ChapterId = targetChapter.Id;
                    stray.OrderIndex = nextOrder++;
                    targetChapter.Contents.Add(stray);
                }
            }

            // Re-flatten section.Items cleanly for backward-compatible readers & progress tracking
            var flattened = new List<CurriculumItem>();
            int flatOrder = 0;
            foreach (var ch in section.Chapters)
            {
                foreach (var item in ch.Contents)
                {
                    item.OrderIndex = flatOrder++;
                    flattened.Add(item);
                }
            }
            section.Items = flattened;
        }
    }

    public async Task SyncCourseHierarchySqlAsync(Course course, CancellationToken ct = default)
    {
        if (_relationalDbFactory == null || string.IsNullOrWhiteSpace(course.CourseId))
            return;

        NormalizeCourseHierarchy(course);
        await using var db = await _relationalDbFactory.CreateDbContextAsync(ct);

        var catalog = await db.CourseCatalog.FirstOrDefaultAsync(c => c.CourseId == course.CourseId, ct);
        if (catalog == null)
        {
            db.CourseCatalog.Add(new SqlCourseCatalog
            {
                CourseId = course.CourseId,
                Title = course.Title.Length > 250 ? course.Title[..250] : course.Title,
                CreatedBy = course.CreatedBy,
                Status = course.Status.ToString(),
                CreatedAtUtc = course.CreatedAt,
                UpdatedAtUtc = DateTime.UtcNow
            });
        }
        else
        {
            catalog.Title = course.Title.Length > 250 ? course.Title[..250] : course.Title;
            catalog.CreatedBy = course.CreatedBy;
            catalog.Status = course.Status.ToString();
            catalog.UpdatedAtUtc = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);

        // Replace section/chapter/content child nodes cleanly using remove-missing + upsert pattern
        var existingSections = await db.CourseSections.Where(s => s.CourseId == course.CourseId).ToListAsync(ct);
        var existingChapters = await db.CourseChapters.Where(c => c.CourseId == course.CourseId).ToListAsync(ct);
        var existingContents = await db.CourseContents.Where(c => c.CourseId == course.CourseId).ToListAsync(ct);

        var desiredSectionIds = course.Sections.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var desiredChapterIds = course.Sections.SelectMany(s => s.Chapters).Select(ch => ch.Id).ToHashSet(StringComparer.Ordinal);
        var desiredContentIds = course.Sections.SelectMany(s => s.Chapters).SelectMany(ch => ch.Contents).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        db.CourseContents.RemoveRange(existingContents.Where(c => !desiredContentIds.Contains(c.ItemId)));
        db.CourseChapters.RemoveRange(existingChapters.Where(c => !desiredChapterIds.Contains(c.Id)));
        db.CourseSections.RemoveRange(existingSections.Where(s => !desiredSectionIds.Contains(s.Id)));

        var secMap = existingSections.Where(s => desiredSectionIds.Contains(s.Id)).ToDictionary(s => s.Id, StringComparer.Ordinal);
        var chapMap = existingChapters.Where(c => desiredChapterIds.Contains(c.Id)).ToDictionary(c => c.Id, StringComparer.Ordinal);
        var contentMap = existingContents.Where(c => desiredContentIds.Contains(c.ItemId)).ToDictionary(c => c.ItemId, StringComparer.Ordinal);

        foreach (var sec in course.Sections)
        {
            var secTitle = sec.Title.Length > 250 ? sec.Title[..250] : sec.Title;
            if (!secMap.TryGetValue(sec.Id, out var sqlSec))
            {
                db.CourseSections.Add(new SqlCourseSectionNode
                {
                    Id = sec.Id,
                    CourseId = course.CourseId,
                    Title = secTitle,
                    OrderIndex = sec.OrderIndex,
                    UpdatedAtUtc = DateTime.UtcNow
                });
            }
            else
            {
                sqlSec.Title = secTitle;
                sqlSec.OrderIndex = sec.OrderIndex;
                sqlSec.UpdatedAtUtc = DateTime.UtcNow;
            }
        }

        foreach (var sec in course.Sections)
        {
            foreach (var ch in sec.Chapters)
            {
                var chTitle = ch.Title.Length > 250 ? ch.Title[..250] : ch.Title;
                var chDesc = ch.Description.Length > 1000 ? ch.Description[..1000] : ch.Description;
                if (!chapMap.TryGetValue(ch.Id, out var sqlCh))
                {
                    db.CourseChapters.Add(new SqlCourseChapterNode
                    {
                        Id = ch.Id,
                        CourseId = course.CourseId,
                        SectionId = sec.Id,
                        Title = chTitle,
                        Description = chDesc,
                        OrderIndex = ch.OrderIndex,
                        UpdatedAtUtc = DateTime.UtcNow
                    });
                }
                else
                {
                    sqlCh.SectionId = sec.Id;
                    sqlCh.Title = chTitle;
                    sqlCh.Description = chDesc;
                    sqlCh.OrderIndex = ch.OrderIndex;
                    sqlCh.UpdatedAtUtc = DateTime.UtcNow;
                }
            }
        }

        foreach (var sec in course.Sections)
        {
            foreach (var ch in sec.Chapters)
            {
                foreach (var item in ch.Contents)
                {
                    var itemTitle = item.Title.Length > 250 ? item.Title[..250] : item.Title;
                    if (!contentMap.TryGetValue(item.Id, out var sqlItem))
                    {
                        db.CourseContents.Add(new SqlCourseContentNode
                        {
                            ItemId = item.Id,
                            CourseId = course.CourseId,
                            SectionId = sec.Id,
                            ChapterId = ch.Id,
                            Title = itemTitle,
                            ContentType = item.Type.ToString(),
                            AssessmentId = item.AssessmentId,
                            DurationSeconds = item.DurationSeconds,
                            OrderIndex = item.OrderIndex,
                            IsDeleted = false,
                            UpdatedAtUtc = DateTime.UtcNow
                        });
                    }
                    else
                    {
                        sqlItem.SectionId = sec.Id;
                        sqlItem.ChapterId = ch.Id;
                        sqlItem.Title = itemTitle;
                        sqlItem.ContentType = item.Type.ToString();
                        sqlItem.AssessmentId = item.AssessmentId;
                        sqlItem.DurationSeconds = item.DurationSeconds;
                        sqlItem.OrderIndex = item.OrderIndex;
                        sqlItem.IsDeleted = false;
                        sqlItem.UpdatedAtUtc = DateTime.UtcNow;
                    }
                }
            }
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<object?> GetCourseTreeAsync(
        string courseId,
        string? userId,
        bool hasFullAccess,
        bool includeFreePreviewUrls,
        bool isStaff,
        CancellationToken ct = default)
    {
        var course = await GetCourseByIdAsync(courseId);
        if (course == null) return null;
        return await GetCourseTreeAsync(course, userId, hasFullAccess, includeFreePreviewUrls, isStaff, null, ct);
    }

    public async Task<object?> GetCourseTreeAsync(
        Course course,
        string? userId,
        bool hasFullAccess,
        bool includeFreePreviewUrls,
        bool isStaff,
        Func<string, string>? urlSigner = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(course);

        NormalizeCourseHierarchy(course);
        var sanitized = CourseDomainRules.CreateSanitizedCourseView(course, hasFullAccess, includeFreePreviewUrls);
        if (!hasFullAccess) NormalizeCourseHierarchy(sanitized);

        var assessments = await _mongoDb.CourseAssessments
            .Find(a => a.CourseId == course.CourseId && !a.IsArchived && (isStaff || a.IsPublished))
            .ToListAsync(ct);
        var assessmentMap = assessments.ToDictionary(a => a.AssessmentId, StringComparer.Ordinal);

        string ResolveSignedUrl(string? rawUrl)
        {
            if (string.IsNullOrWhiteSpace(rawUrl)) return string.Empty;
            return urlSigner != null ? urlSigner(rawUrl) : rawUrl;
        }

        var allSectionIds = sanitized.Sections.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var childrenLookup = sanitized.Sections
            .GroupBy(s => !string.IsNullOrWhiteSpace(s.ParentSectionId) && allSectionIds.Contains(s.ParentSectionId)
                ? s.ParentSectionId!
                : string.Empty, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderBy(s => s.OrderIndex).ToList(), StringComparer.Ordinal);

        object BuildSectionNode(CourseSection s, HashSet<string> visited)
        {
            var chapters = s.Chapters.OrderBy(ch => ch.OrderIndex).Select(ch => new
            {
                id = ch.Id,
                title = ch.Title,
                description = ch.Description,
                orderIndex = ch.OrderIndex,
                contents = ch.Contents.OrderBy(i => i.OrderIndex).Select(i =>
                {
                    assessmentMap.TryGetValue(i.AssessmentId ?? string.Empty, out var assessment);
                    return new
                    {
                        id = i.Id,
                        chapterId = ch.Id,
                        sectionId = s.Id,
                        title = i.Title,
                        description = i.Description,
                        type = i.Type.ToString(),
                        contentUrl = ResolveSignedUrl(i.ContentUrl),
                        localStoragePath = isStaff ? CourseDomainRules.ResolveLocalStoragePath(i.ContentUrl, i.LocalStoragePath) : null,
                        assessmentId = i.AssessmentId,
                        assessmentSummary = assessment == null ? null : new
                        {
                            assessment.AssessmentId,
                            assessment.AssessmentType,
                            assessment.DurationMinutes,
                            questionCount = assessment.QuestionIds.Count,
                            assessment.TotalMarks,
                            assessment.PassingMarks,
                            assessment.IsPublished
                        },
                        orderIndex = i.OrderIndex,
                        isFreePreview = i.IsFreePreview,
                        durationSeconds = i.DurationSeconds
                    };
                }).ToList()
            }).ToList();

            var subSections = new List<object>();
            if (childrenLookup.TryGetValue(s.Id, out var kids))
            {
                foreach (var kid in kids)
                {
                    if (visited.Add(kid.Id))
                        subSections.Add(BuildSectionNode(kid, visited));
                }
            }

            return new
            {
                id = s.Id,
                title = s.Title,
                parentSectionId = s.ParentSectionId,
                orderIndex = s.OrderIndex,
                chapters,
                subSections
            };
        }

        var rootVisited = new HashSet<string>(StringComparer.Ordinal);
        var rootSections = childrenLookup.TryGetValue(string.Empty, out var roots)
            ? roots.Select(r =>
            {
                rootVisited.Add(r.Id);
                return BuildSectionNode(r, rootVisited);
            }).ToList()
            : new List<object>();

        return new
        {
            courseId = sanitized.CourseId,
            title = sanitized.Title,
            description = sanitized.Description,
            thumbnailUrl = sanitized.ThumbnailUrl,
            status = sanitized.Status,
            level = sanitized.Level,
            hasAccess = hasFullAccess,
            createdBy = sanitized.CreatedBy,
            sections = rootSections
        };
    }

    public async Task<(bool Success, string Message, CourseChapter? Chapter)> AddChapterAsync(
        string courseId,
        string sectionId,
        CreateChapterRequest request,
        CancellationToken ct = default)
    {
        var course = await GetCourseByIdAsync(courseId);
        if (course == null) return (false, "Course not found.", null);

        NormalizeCourseHierarchy(course);
        var section = course.Sections.FirstOrDefault(s => s.Id == sectionId);
        if (section == null) return (false, "Section not found.", null);

        var chapter = new CourseChapter
        {
            Title = request.Title.Trim(),
            Description = request.Description?.Trim() ?? string.Empty,
            OrderIndex = request.OrderIndex ?? section.Chapters.Count,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        section.Chapters.Add(chapter);
        NormalizeCourseHierarchy(course);

        if (!await SaveCourseHierarchyAtomicAsync(course, ct))
            return (false, "Failed to save chapter due to concurrent update.", null);

        return (true, "Chapter added successfully.", chapter);
    }

    public async Task<(bool Success, string Message, CourseChapter? Chapter)> UpdateChapterAsync(
        string courseId,
        string sectionId,
        string chapterId,
        UpdateChapterRequest request,
        CancellationToken ct = default)
    {
        var course = await GetCourseByIdAsync(courseId);
        if (course == null) return (false, "Course not found.", null);

        NormalizeCourseHierarchy(course);
        var section = course.Sections.FirstOrDefault(s => s.Id == sectionId);
        var chapter = section?.Chapters.FirstOrDefault(ch => ch.Id == chapterId);
        if (section == null || chapter == null) return (false, "Chapter not found.", null);

        if (!string.IsNullOrWhiteSpace(request.Title))
            chapter.Title = request.Title.Trim();
        if (request.Description != null)
            chapter.Description = request.Description.Trim();
        if (request.OrderIndex.HasValue)
            chapter.OrderIndex = Math.Max(0, request.OrderIndex.Value);
        chapter.UpdatedAt = DateTime.UtcNow;

        NormalizeCourseHierarchy(course);
        if (!await SaveCourseHierarchyAtomicAsync(course, ct))
            return (false, "Failed to update chapter.", null);

        return (true, "Chapter updated successfully.", chapter);
    }

    public async Task<(bool Success, string Message)> DeleteChapterAsync(
        string courseId,
        string sectionId,
        string chapterId,
        string? moveContentsToChapterId = null,
        CancellationToken ct = default)
    {
        var course = await GetCourseByIdAsync(courseId);
        if (course == null) return (false, "Course not found.");

        NormalizeCourseHierarchy(course);
        var section = course.Sections.FirstOrDefault(s => s.Id == sectionId);
        var chapter = section?.Chapters.FirstOrDefault(ch => ch.Id == chapterId);
        if (section == null || chapter == null) return (false, "Chapter not found.");

        CourseChapter? moveDest = null;
        if (!string.IsNullOrWhiteSpace(moveContentsToChapterId))
        {
            moveDest = course.Sections.SelectMany(s => s.Chapters)
                .FirstOrDefault(ch => ch.Id == moveContentsToChapterId && ch.Id != chapterId);
            if (moveDest == null) return (false, "Destination chapter not found.");
        }

        List<string> archiveAssessmentIds = new();
        if (moveDest == null && chapter.Contents.Count > 0)
        {
            archiveAssessmentIds = chapter.Contents
                .Where(c => !string.IsNullOrWhiteSpace(c.AssessmentId))
                .Select(c => c.AssessmentId!)
                .ToList();
        }
        else if (moveDest != null && chapter.Contents.Count > 0)
        {
            foreach (var content in chapter.Contents)
            {
                content.ChapterId = moveDest.Id;
                content.OrderIndex = moveDest.Contents.Count;
                moveDest.Contents.Add(content);
            }
        }

        section.Chapters.RemoveAll(ch => ch.Id == chapterId);
        NormalizeCourseHierarchy(course);

        if (!await SaveCourseHierarchyAtomicAsync(course, ct))
            return (false, "Failed to delete chapter.");

        if (archiveAssessmentIds.Count > 0)
        {
            await _mongoDb.CourseAssessments.UpdateManyAsync(
                a => archiveAssessmentIds.Contains(a.AssessmentId) && a.CourseId == courseId,
                Builders<CourseAssessment>.Update.Set(a => a.IsArchived, true).Set(a => a.UpdatedAtUtc, DateTime.UtcNow),
                cancellationToken: ct);
        }

        return (true, "Chapter deleted.");
    }

    public async Task<(bool Success, string Message)> ReorderChaptersAsync(
        string courseId,
        string sectionId,
        List<string> orderedChapterIds,
        CancellationToken ct = default)
    {
        var course = await GetCourseByIdAsync(courseId);
        if (course == null) return (false, "Course not found.");

        NormalizeCourseHierarchy(course);
        var section = course.Sections.FirstOrDefault(s => s.Id == sectionId);
        if (section == null) return (false, "Section not found.");

        section.Chapters = CourseDomainRules.ReorderChapters(section.Chapters, orderedChapterIds);
        NormalizeCourseHierarchy(course);

        return await SaveCourseHierarchyAtomicAsync(course, ct)
            ? (true, "Chapters reordered.")
            : (false, "Concurrent modification detected while reordering chapters.");
    }

    public async Task<(bool Success, string Message)> MoveChapterAsync(
        string courseId,
        string sectionId,
        string chapterId,
        MoveChapterRequest request,
        CancellationToken ct = default)
    {
        var course = await GetCourseByIdAsync(courseId);
        if (course == null) return (false, "Course not found.");

        NormalizeCourseHierarchy(course);
        var sourceSec = course.Sections.FirstOrDefault(s => s.Id == sectionId);
        var chapter = sourceSec?.Chapters.FirstOrDefault(ch => ch.Id == chapterId);
        var targetSec = course.Sections.FirstOrDefault(s => s.Id == request.TargetSectionId);
        if (sourceSec == null || chapter == null || targetSec == null)
            return (false, "Source chapter or target section not found.");

        sourceSec.Chapters.RemoveAll(ch => ch.Id == chapterId);
        int insertAt = request.TargetOrderIndex.HasValue
            ? Math.Clamp(request.TargetOrderIndex.Value, 0, targetSec.Chapters.Count)
            : targetSec.Chapters.Count;
        targetSec.Chapters.Insert(insertAt, chapter);
        for (int i = 0; i < targetSec.Chapters.Count; i++) targetSec.Chapters[i].OrderIndex = i;
        for (int i = 0; i < sourceSec.Chapters.Count; i++) sourceSec.Chapters[i].OrderIndex = i;
        chapter.UpdatedAt = DateTime.UtcNow;

        NormalizeCourseHierarchy(course);
        return await SaveCourseHierarchyAtomicAsync(course, ct)
            ? (true, "Chapter moved successfully.")
            : (false, "Concurrent modification detected while moving chapter.");
    }

    public async Task<(bool Success, string Message, CurriculumItem? Item)> AddChapterContentAsync(
        string courseId,
        string sectionId,
        string chapterId,
        ChapterContentRequest request,
        CancellationToken ct = default)
    {
        var course = await GetCourseByIdAsync(courseId);
        if (course == null) return (false, "Course not found.", null);

        NormalizeCourseHierarchy(course);
        var section = course.Sections.FirstOrDefault(s => s.Id == sectionId);
        var chapter = section?.Chapters.FirstOrDefault(ch => ch.Id == chapterId);
        if (section == null || chapter == null)
            return (false, "Section or Chapter not found.", null);

        var normalizedUrl = CourseDomainRules.ValidateAndNormalizeContentUrl(request.Type, request.ContentUrl);
        var item = new CurriculumItem
        {
            Title = request.Title.Trim(),
            Description = request.Description?.Trim(),
            Type = request.Type,
            ContentUrl = normalizedUrl,
            LocalStoragePath = CourseDomainRules.ResolveLocalStoragePath(normalizedUrl, request.LocalStoragePath),
            ChapterId = chapter.Id,
            AssessmentId = request.AssessmentId?.Trim(),
            IsFreePreview = request.IsFreePreview,
            DurationSeconds = Math.Max(0, request.DurationSeconds),
            OrderIndex = request.OrderIndex ?? chapter.Contents.Count
        };

        chapter.Contents.Add(item);
        chapter.UpdatedAt = DateTime.UtcNow;
        NormalizeCourseHierarchy(course);

        if (!await SaveCourseHierarchyAtomicAsync(course, ct))
            return (false, "Failed to save chapter content.", null);

        return (true, "Content added to chapter.", item);
    }

    public async Task<(bool Success, string Message, CurriculumItem? Item)> UpdateChapterContentAsync(
        string courseId,
        string sectionId,
        string chapterId,
        string itemId,
        ChapterContentRequest request,
        CancellationToken ct = default)
    {
        var course = await GetCourseByIdAsync(courseId);
        if (course == null) return (false, "Course not found.", null);

        NormalizeCourseHierarchy(course);
        var section = course.Sections.FirstOrDefault(s => s.Id == sectionId);
        var chapter = section?.Chapters.FirstOrDefault(ch => ch.Id == chapterId);
        var item = chapter?.Contents.FirstOrDefault(i => i.Id == itemId);
        if (section == null || chapter == null || item == null)
            return (false, "Content item not found.", null);

        item.Type = request.Type;
        item.ContentUrl = CourseDomainRules.ValidateAndNormalizeContentUrl(request.Type, request.ContentUrl);
        item.LocalStoragePath = CourseDomainRules.ResolveLocalStoragePath(item.ContentUrl, request.LocalStoragePath);
        if (!string.IsNullOrWhiteSpace(request.Title))
            item.Title = request.Title.Trim();
        if (request.Description != null)
            item.Description = request.Description.Trim();
        if (request.AssessmentId != null)
            item.AssessmentId = request.AssessmentId.Trim();
        item.IsFreePreview = request.IsFreePreview;
        item.DurationSeconds = Math.Max(0, request.DurationSeconds);
        if (request.OrderIndex.HasValue)
            item.OrderIndex = Math.Max(0, request.OrderIndex.Value);

        chapter.UpdatedAt = DateTime.UtcNow;
        NormalizeCourseHierarchy(course);

        if (!await SaveCourseHierarchyAtomicAsync(course, ct))
            return (false, "Failed to update content item.", null);

        return (true, "Content updated.", item);
    }

    public async Task<(bool Success, string Message)> DeleteChapterContentAsync(
        string courseId,
        string sectionId,
        string chapterId,
        string itemId,
        CancellationToken ct = default)
    {
        var course = await GetCourseByIdAsync(courseId);
        if (course == null) return (false, "Course not found.");

        NormalizeCourseHierarchy(course);
        var section = course.Sections.FirstOrDefault(s => s.Id == sectionId);
        var chapter = section?.Chapters.FirstOrDefault(ch => ch.Id == chapterId);
        if (section == null || chapter == null) return (false, "Chapter not found.");

        var item = chapter.Contents.FirstOrDefault(i => i.Id == itemId);
        if (item == null) return (false, "Content item not found.");

        var archivedAssessmentId = item.AssessmentId;
        chapter.Contents.RemoveAll(i => i.Id == itemId);
        chapter.UpdatedAt = DateTime.UtcNow;
        NormalizeCourseHierarchy(course);

        if (!await SaveCourseHierarchyAtomicAsync(course, ct))
            return (false, "Failed to delete content item.");

        if (!string.IsNullOrWhiteSpace(archivedAssessmentId))
        {
            await _mongoDb.CourseAssessments.UpdateOneAsync(
                a => a.AssessmentId == archivedAssessmentId && a.CourseId == courseId,
                Builders<CourseAssessment>.Update.Set(a => a.IsArchived, true).Set(a => a.UpdatedAtUtc, DateTime.UtcNow),
                cancellationToken: ct);
        }

        return (true, "Content removed from chapter.");
    }

    public async Task<(bool Success, string Message)> ReorderChapterContentsAsync(
        string courseId,
        string sectionId,
        string chapterId,
        List<string> orderedContentIds,
        CancellationToken ct = default)
    {
        var course = await GetCourseByIdAsync(courseId);
        if (course == null) return (false, "Course not found.");

        NormalizeCourseHierarchy(course);
        var section = course.Sections.FirstOrDefault(s => s.Id == sectionId);
        var chapter = section?.Chapters.FirstOrDefault(ch => ch.Id == chapterId);
        if (section == null || chapter == null) return (false, "Chapter not found.");

        chapter.Contents = CourseDomainRules.ReorderItems(chapter.Contents, orderedContentIds);
        chapter.UpdatedAt = DateTime.UtcNow;
        NormalizeCourseHierarchy(course);

        return await SaveCourseHierarchyAtomicAsync(course, ct)
            ? (true, "Chapter contents reordered.")
            : (false, "Concurrent update detected while reordering contents.");
    }

    public async Task<(bool Success, string Message)> MoveContentItemAsync(
        string courseId,
        string itemId,
        MoveContentItemRequest request,
        CancellationToken ct = default)
    {
        var course = await GetCourseByIdAsync(courseId);
        if (course == null) return (false, "Course not found.");

        NormalizeCourseHierarchy(course);
        CourseChapter? sourceChapter = null;
        CurriculumItem? item = null;
        foreach (var sec in course.Sections)
        {
            foreach (var ch in sec.Chapters)
            {
                var found = ch.Contents.FirstOrDefault(i => i.Id == itemId);
                if (found != null)
                {
                    sourceChapter = ch;
                    item = found;
                    break;
                }
            }
            if (item != null) break;
        }

        var targetSec = course.Sections.FirstOrDefault(s => s.Id == request.TargetSectionId);
        var targetCh = targetSec?.Chapters.FirstOrDefault(ch => ch.Id == request.TargetChapterId);
        if (item == null || sourceChapter == null || targetSec == null || targetCh == null)
            return (false, "Source content or target chapter not found.");

        sourceChapter.Contents.RemoveAll(i => i.Id == itemId);
        item.ChapterId = targetCh.Id;
        int insertAt = request.TargetOrderIndex.HasValue
            ? Math.Clamp(request.TargetOrderIndex.Value, 0, targetCh.Contents.Count)
            : targetCh.Contents.Count;
        targetCh.Contents.Insert(insertAt, item);
        for (int i = 0; i < targetCh.Contents.Count; i++) targetCh.Contents[i].OrderIndex = i;
        for (int i = 0; i < sourceChapter.Contents.Count; i++) sourceChapter.Contents[i].OrderIndex = i;

        NormalizeCourseHierarchy(course);
        if (!await SaveCourseHierarchyAtomicAsync(course, ct))
            return (false, "Failed to move content.");

        if (!string.IsNullOrWhiteSpace(item.AssessmentId))
        {
            await _mongoDb.CourseAssessments.UpdateOneAsync(
                a => a.AssessmentId == item.AssessmentId && a.CourseId == courseId,
                Builders<CourseAssessment>.Update
                    .Set(a => a.SectionId, targetSec.Id)
                    .Set(a => a.ChapterId, targetCh.Id)
                    .Set(a => a.UpdatedAtUtc, DateTime.UtcNow),
                cancellationToken: ct);
        }

        return (true, "Content moved to target chapter.");
    }

    private async Task<bool> SaveCourseHierarchyAtomicAsync(Course course, CancellationToken ct)
    {
        long expectedVersion = course.Version;
        course.UpdatedAt = DateTime.UtcNow;
        course.Version++;

        var res = await _mongoDb.Courses.ReplaceOneAsync(
            c => c.CourseId == course.CourseId && c.Version == expectedVersion,
            course,
            cancellationToken: ct);
        if (res.MatchedCount == 0) return false;

        await SyncCourseHierarchySqlAsync(course, ct);
        return true;
    }

    // =========================================================================
    // COURSE CHAPTER ASSESSMENTS (UnitTest, PracticeTest, Test) & BILINGUAL
    // =========================================================================

    public Task<List<PracticeSourceQuestion>> SearchQuestionBankForAssessmentAsync(
        string? categoryId,
        string? subjectId,
        string? topicId,
        string? difficultyId,
        string? search,
        int limit = 60,
        CancellationToken ct = default)
    {
        if (_practicePort == null) return Task.FromResult(new List<PracticeSourceQuestion>());
        return _practicePort.SearchQuestionBankForAssessmentAsync(categoryId, subjectId, topicId, difficultyId, search, limit, ct);
    }

    public async Task<List<CourseAssessment>> GetCourseAssessmentsAsync(
        string courseId,
        bool publishedOnly,
        CancellationToken ct = default)
    {
        var filter = publishedOnly
            ? Builders<CourseAssessment>.Filter.Where(a => a.CourseId == courseId && !a.IsArchived && a.IsPublished)
            : Builders<CourseAssessment>.Filter.Where(a => a.CourseId == courseId && !a.IsArchived);

        return await _mongoDb.CourseAssessments
            .Find(filter)
            .SortByDescending(a => a.CreatedAtUtc)
            .ToListAsync(ct);
    }

    public async Task<(bool Success, string Message, CourseAssessment? Assessment, CurriculumItem? ContentItem)> CreateChapterAssessmentAsync(
        string courseId,
        string sectionId,
        string chapterId,
        CreateCourseAssessmentRequest request,
        string createdBy,
        CancellationToken ct = default)
    {
        var course = await GetCourseByIdAsync(courseId);
        if (course == null) return (false, "Course not found.", null, null);

        NormalizeCourseHierarchy(course);
        var section = course.Sections.FirstOrDefault(s => s.Id == sectionId);
        var chapter = section?.Chapters.FirstOrDefault(ch => ch.Id == chapterId);
        if (section == null || chapter == null) return (false, "Section or Chapter not found.", null, null);

        if (_practicePort == null)
            return (false, "Question Bank integration is not configured.", null, null);

        var selectedIds = (request.QuestionIds ?? new List<string>())
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (selectedIds.Count == 0 && request.AutoGenerateCount > 0)
        {
            var autoQs = await _practicePort.SelectPracticeQuestionsAsync(
                request.SubjectId,
                request.TopicId,
                request.DifficultyId,
                request.AutoGenerateCount,
                ct);
            selectedIds = autoQs.Select(q => q.Id).Distinct(StringComparer.Ordinal).ToList();
        }

        if (selectedIds.Count == 0)
            return (false, "Select at least one Question Bank question or specify AutoGenerateCount > 0.", null, null);

        var resolvedQuestions = await _practicePort.GetQuestionsByIdsAsync(selectedIds, ct);
        if (resolvedQuestions.Count == 0)
            return (false, "None of the selected Question Bank IDs are active.", null, null);

        var validIds = resolvedQuestions.Select(q => q.Id).ToList();
        var assessmentType = NormalizeAssessmentType(request.AssessmentType);
        var itemType = assessmentType switch
        {
            "PracticeTest" => CurriculumType.PracticeTest,
            "Test" => CurriculumType.Test,
            _ => CurriculumType.UnitTest
        };

        var assessment = new CourseAssessment
        {
            CourseId = course.CourseId,
            SectionId = section.Id,
            ChapterId = chapter.Id,
            Title = request.Title.Trim(),
            Description = request.Description?.Trim() ?? string.Empty,
            AssessmentType = assessmentType,
            SubjectId = request.SubjectId?.Trim(),
            TopicId = request.TopicId?.Trim(),
            DifficultyId = request.DifficultyId?.Trim(),
            QuestionIds = validIds,
            DurationMinutes = Math.Clamp(request.DurationMinutes, 1, 300),
            MarksPerQuestion = request.MarksPerQuestion > 0 ? request.MarksPerQuestion : 1.0,
            NegativeMarksPerQuestion = Math.Clamp(request.NegativeMarksPerQuestion, 0, request.MarksPerQuestion > 0 ? request.MarksPerQuestion : 1.0),
            TotalMarks = Math.Round(validIds.Count * (request.MarksPerQuestion > 0 ? request.MarksPerQuestion : 1.0), 2),
            PassingMarks = Math.Max(0, request.PassingMarks),
            ShuffleQuestions = request.ShuffleQuestions,
            ShowExplanations = request.ShowExplanations,
            MaxAttempts = Math.Max(0, request.MaxAttempts),
            IsFreePreview = request.IsFreePreview,
            IsPublished = request.IsPublished,
            Instructions = request.Instructions?.Trim(),
            InstructionsHi = request.InstructionsHi?.Trim(),
            CreatedBy = createdBy,
            CreatedAtUtc = DateTime.UtcNow
        };

        var item = new CurriculumItem
        {
            Title = assessment.Title,
            Description = assessment.Description,
            Type = itemType,
            ContentUrl = string.Empty,
            ChapterId = chapter.Id,
            AssessmentId = assessment.AssessmentId,
            IsFreePreview = assessment.IsFreePreview,
            DurationSeconds = assessment.DurationMinutes * 60,
            OrderIndex = chapter.Contents.Count
        };
        assessment.ContentItemId = item.Id;

        await _mongoDb.CourseAssessments.InsertOneAsync(assessment, cancellationToken: ct);
        chapter.Contents.Add(item);
        chapter.UpdatedAt = DateTime.UtcNow;
        NormalizeCourseHierarchy(course);

        if (!await SaveCourseHierarchyAtomicAsync(course, ct))
        {
            await _mongoDb.CourseAssessments.DeleteOneAsync(a => a.AssessmentId == assessment.AssessmentId, ct);
            return (false, "Failed to attach assessment to chapter.", null, null);
        }

        return (true, "Chapter assessment created successfully.", assessment, item);
    }

    public async Task<(bool Success, string Message, CourseAssessment? Assessment)> UpdateCourseAssessmentAsync(
        string courseId,
        string assessmentId,
        UpdateCourseAssessmentRequest request,
        CancellationToken ct = default)
    {
        var assessment = await _mongoDb.CourseAssessments
            .Find(a => a.CourseId == courseId && a.AssessmentId == assessmentId && !a.IsArchived)
            .FirstOrDefaultAsync(ct);
        if (assessment == null) return (false, "Assessment not found.", null);

        if (!string.IsNullOrWhiteSpace(request.Title)) assessment.Title = request.Title.Trim();
        if (request.Description != null) assessment.Description = request.Description.Trim();
        if (!string.IsNullOrWhiteSpace(request.AssessmentType))
            assessment.AssessmentType = NormalizeAssessmentType(request.AssessmentType);
        if (request.DurationMinutes.HasValue && request.DurationMinutes.Value > 0)
            assessment.DurationMinutes = Math.Clamp(request.DurationMinutes.Value, 1, 300);
        if (request.MarksPerQuestion.HasValue && request.MarksPerQuestion.Value > 0)
            assessment.MarksPerQuestion = request.MarksPerQuestion.Value;
        if (request.NegativeMarksPerQuestion.HasValue && request.NegativeMarksPerQuestion.Value >= 0)
            assessment.NegativeMarksPerQuestion = Math.Clamp(request.NegativeMarksPerQuestion.Value, 0, assessment.MarksPerQuestion);
        if (request.PassingMarks.HasValue && request.PassingMarks.Value >= 0)
            assessment.PassingMarks = request.PassingMarks.Value;
        if (request.ShuffleQuestions.HasValue) assessment.ShuffleQuestions = request.ShuffleQuestions.Value;
        if (request.ShowExplanations.HasValue) assessment.ShowExplanations = request.ShowExplanations.Value;
        if (request.MaxAttempts.HasValue) assessment.MaxAttempts = Math.Max(0, request.MaxAttempts.Value);
        if (request.IsFreePreview.HasValue) assessment.IsFreePreview = request.IsFreePreview.Value;
        if (request.IsPublished.HasValue) assessment.IsPublished = request.IsPublished.Value;
        if (request.Instructions != null) assessment.Instructions = request.Instructions.Trim();
        if (request.InstructionsHi != null) assessment.InstructionsHi = request.InstructionsHi.Trim();

        if (request.QuestionIds != null && _practicePort != null)
        {
            var resolved = await _practicePort.GetQuestionsByIdsAsync(request.QuestionIds, ct);
            if (resolved.Count > 0)
                assessment.QuestionIds = resolved.Select(q => q.Id).ToList();
        }

        assessment.TotalMarks = Math.Round(assessment.QuestionIds.Count * assessment.MarksPerQuestion, 2);
        assessment.UpdatedAtUtc = DateTime.UtcNow;

        await _mongoDb.CourseAssessments.ReplaceOneAsync(a => a.Id == assessment.Id, assessment, cancellationToken: ct);

        // Sync linked curriculum item title/preview/duration
        var course = await GetCourseByIdAsync(courseId);
        if (course != null)
        {
            NormalizeCourseHierarchy(course);
            var item = course.Sections.SelectMany(s => s.Chapters).SelectMany(c => c.Contents)
                .FirstOrDefault(i => i.AssessmentId == assessment.AssessmentId || i.Id == assessment.ContentItemId);
            if (item != null)
            {
                item.Title = assessment.Title;
                item.Description = assessment.Description;
                item.IsFreePreview = assessment.IsFreePreview;
                item.DurationSeconds = assessment.DurationMinutes * 60;
                item.Type = assessment.AssessmentType switch
                {
                    "PracticeTest" => CurriculumType.PracticeTest,
                    "Test" => CurriculumType.Test,
                    _ => CurriculumType.UnitTest
                };
                NormalizeCourseHierarchy(course);
                await SaveCourseHierarchyAtomicAsync(course, ct);
            }
        }

        return (true, "Assessment updated successfully.", assessment);
    }

    public async Task<(bool Success, string Message)> DeleteCourseAssessmentAsync(
        string courseId,
        string assessmentId,
        CancellationToken ct = default)
    {
        var assessment = await _mongoDb.CourseAssessments
            .Find(a => a.CourseId == courseId && a.AssessmentId == assessmentId && !a.IsArchived)
            .FirstOrDefaultAsync(ct);
        if (assessment == null) return (false, "Assessment not found.");

        await _mongoDb.CourseAssessments.UpdateOneAsync(
            a => a.Id == assessment.Id,
            Builders<CourseAssessment>.Update.Set(a => a.IsArchived, true).Set(a => a.UpdatedAtUtc, DateTime.UtcNow),
            cancellationToken: ct);

        var course = await GetCourseByIdAsync(courseId);
        if (course != null)
        {
            NormalizeCourseHierarchy(course);
            foreach (var sec in course.Sections)
                foreach (var ch in sec.Chapters)
                    ch.Contents.RemoveAll(i => i.AssessmentId == assessment.AssessmentId || i.Id == assessment.ContentItemId);
            NormalizeCourseHierarchy(course);
            await SaveCourseHierarchyAtomicAsync(course, ct);
        }

        return (true, "Assessment removed.");
    }

    public async Task<object?> GetAssessmentDetailForStudentAsync(
        string courseId,
        string assessmentId,
        string? userId,
        bool isStaff = false,
        CancellationToken ct = default)
    {
        var assessment = await _mongoDb.CourseAssessments
            .Find(a => a.CourseId == courseId && a.AssessmentId == assessmentId && !a.IsArchived && (isStaff || a.IsPublished))
            .FirstOrDefaultAsync(ct);
        if (assessment == null) return null;

        var attempts = !string.IsNullOrWhiteSpace(userId)
            ? await _mongoDb.CourseAssessmentAttempts
                .Find(x => x.CourseId == courseId && x.AssessmentId == assessment.AssessmentId && x.UserId == userId)
                .SortByDescending(x => x.StartedAtUtc)
                .Limit(20)
                .ToListAsync(ct)
            : new List<CourseAssessmentAttempt>();

        return new
        {
            assessment.AssessmentId,
            assessment.CourseId,
            assessment.SectionId,
            assessment.ChapterId,
            assessment.ContentItemId,
            assessment.Title,
            assessment.Description,
            assessment.AssessmentType,
            questionCount = assessment.QuestionIds.Count,
            assessment.DurationMinutes,
            assessment.MarksPerQuestion,
            assessment.NegativeMarksPerQuestion,
            assessment.TotalMarks,
            assessment.PassingMarks,
            assessment.ShuffleQuestions,
            assessment.ShowExplanations,
            assessment.MaxAttempts,
            assessment.IsFreePreview,
            assessment.IsPublished,
            assessment.Instructions,
            assessment.InstructionsHi,
            attempts = attempts.Select(a => new
            {
                a.AttemptId,
                a.Status,
                a.DefaultLanguage,
                a.StartedAtUtc,
                a.SubmittedAtUtc,
                a.Score,
                a.MaxScore,
                a.Percentage,
                a.Passed,
                a.CorrectCount,
                a.WrongCount,
                a.SkippedCount
            }).ToList()
        };
    }

    public async Task<(bool Success, int StatusCode, string Message, object? Attempt)> StartAssessmentAttemptAsync(
        string courseId,
        string assessmentId,
        string userId,
        string? requestedLanguage,
        CancellationToken ct = default)
    {
        var assessment = await _mongoDb.CourseAssessments
            .Find(a => a.CourseId == courseId && a.AssessmentId == assessmentId && !a.IsArchived && a.IsPublished)
            .FirstOrDefaultAsync(ct);
        if (assessment == null)
            return (false, 404, "Assessment not found or not published.", null);

        if (_practicePort == null)
            return (false, 500, "Question Bank integration is not configured.", null);

        // Resume active in-progress attempt if not expired
        var active = await _mongoDb.CourseAssessmentAttempts
            .Find(a => a.AssessmentId == assessment.AssessmentId && a.UserId == userId && a.Status == "InProgress")
            .FirstOrDefaultAsync(ct);

        if (active != null)
        {
            if (DateTime.UtcNow <= active.ExpiresAtUtc)
                return (true, 200, "Resumed active attempt.", ToAssessmentAttemptView(active, false));

            await _mongoDb.CourseAssessmentAttempts.UpdateOneAsync(
                a => a.Id == active.Id && a.Status == "InProgress",
                Builders<CourseAssessmentAttempt>.Update.Set(a => a.Status, "Expired"),
                cancellationToken: ct);
        }

        if (assessment.MaxAttempts > 0)
        {
            var priorCount = await _mongoDb.CourseAssessmentAttempts
                .CountDocumentsAsync(a => a.AssessmentId == assessment.AssessmentId && a.UserId == userId, cancellationToken: ct);
            if (priorCount >= assessment.MaxAttempts)
                return (false, 400, $"Maximum attempts ({assessment.MaxAttempts}) reached for this test.", null);
        }

        var sourceQuestions = await _practicePort.GetQuestionsByIdsAsync(assessment.QuestionIds, ct);
        if (sourceQuestions.Count == 0)
            return (false, 400, "No active questions remain for this assessment.", null);

        if (assessment.ShuffleQuestions && sourceQuestions.Count > 1)
        {
            var arr = sourceQuestions.ToArray();
            RandomNumberGenerator.Shuffle(arr.AsSpan());
            sourceQuestions = arr.ToList();
        }

        var defaultLang = await ResolveStudentPreferredLanguageAsync(userId, requestedLanguage, ct);
        var now = DateTime.UtcNow;
        var attempt = new CourseAssessmentAttempt
        {
            AssessmentId = assessment.AssessmentId,
            CourseId = courseId,
            SectionId = assessment.SectionId,
            ChapterId = assessment.ChapterId,
            UserId = userId,
            AssessmentType = assessment.AssessmentType,
            DefaultLanguage = defaultLang,
            Status = "InProgress",
            StartedAtUtc = now,
            ExpiresAtUtc = now.AddMinutes(assessment.DurationMinutes),
            TotalQuestions = sourceQuestions.Count,
            MaxScore = Math.Round(sourceQuestions.Count * assessment.MarksPerQuestion, 2),
            PassingMarks = assessment.PassingMarks,
            Items = sourceQuestions.Select((q, idx) =>
                MapPracticeItem(q, idx + 1, assessment.MarksPerQuestion, assessment.NegativeMarksPerQuestion)).ToList()
        };

        await _mongoDb.CourseAssessmentAttempts.InsertOneAsync(attempt, cancellationToken: ct);
        return (true, 200, "Assessment started.", ToAssessmentAttemptView(attempt, false));
    }

    public async Task<(bool Found, bool Forbidden, string? NormalizedLanguage)> UpdateAssessmentQuestionLanguageAsync(
        string courseId,
        string assessmentId,
        string attemptId,
        string questionId,
        string language,
        string userId,
        CancellationToken ct = default)
    {
        var attempt = await _mongoDb.CourseAssessmentAttempts
            .Find(a => a.CourseId == courseId && a.AssessmentId == assessmentId && (a.AttemptId == attemptId || a.Id == attemptId))
            .FirstOrDefaultAsync(ct);
        if (attempt == null) return (false, false, null);
        if (!string.Equals(attempt.UserId, userId, StringComparison.Ordinal)) return (true, true, null);

        var norm = LanguageNormalizer.Normalize(language, attempt.DefaultLanguage);
        attempt.QuestionLanguagePreferences ??= new Dictionary<string, string>();
        attempt.QuestionLanguagePreferences[questionId] = norm;

        await _mongoDb.CourseAssessmentAttempts.UpdateOneAsync(
            a => a.Id == attempt.Id,
            Builders<CourseAssessmentAttempt>.Update.Set(a => a.QuestionLanguagePreferences, attempt.QuestionLanguagePreferences),
            cancellationToken: ct);

        return (true, false, norm);
    }

    public async Task<(bool Found, bool Forbidden, object? Graded)> SubmitAssessmentAttemptAsync(
        string courseId,
        string assessmentId,
        string attemptId,
        SubmitCourseAssessmentRequest request,
        string userId,
        CancellationToken ct = default)
    {
        var attempt = await _mongoDb.CourseAssessmentAttempts
            .Find(a => a.CourseId == courseId && a.AssessmentId == assessmentId && (a.AttemptId == attemptId || a.Id == attemptId))
            .FirstOrDefaultAsync(ct);
        if (attempt == null) return (false, false, null);
        if (!string.Equals(attempt.UserId, userId, StringComparison.Ordinal)) return (true, true, null);

        if (attempt.Status is "Submitted" or "Expired")
            return (true, false, ToAssessmentAttemptView(attempt, true));

        if (DateTime.UtcNow > attempt.ExpiresAtUtc.AddSeconds(15))
        {
            attempt.Status = "Expired";
            attempt.SubmittedAtUtc = attempt.ExpiresAtUtc;
            attempt.Score = 0;
            attempt.Percentage = 0;
            attempt.Passed = false;
            await _mongoDb.CourseAssessmentAttempts.ReplaceOneAsync(a => a.Id == attempt.Id, attempt, cancellationToken: ct);
            return (true, false, ToAssessmentAttemptView(attempt, false));
        }

        var assessment = await _mongoDb.CourseAssessments
            .Find(a => a.AssessmentId == assessmentId && a.CourseId == courseId)
            .FirstOrDefaultAsync(ct);

        var answerMap = (request.Answers ?? new List<SubmitCoursePracticeAnswerItem>())
            .Where(a => !string.IsNullOrWhiteSpace(a.QuestionId))
            .GroupBy(a => a.QuestionId.Trim(), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        int correctCount = 0;
        int wrongCount = 0;
        int skippedCount = 0;
        double score = 0;

        foreach (var item in attempt.Items)
        {
            if (answerMap.TryGetValue(item.QuestionId, out var submitted))
            {
                item.SelectedOption = submitted.SelectedOption?.Trim();
                item.SelectedOptions = (submitted.SelectedOptions ?? new List<string>())
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(x => x.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                item.TextAnswer = submitted.TextAnswer?.Trim();
            }

            bool isAnswered = !string.IsNullOrWhiteSpace(item.SelectedOption)
                || item.SelectedOptions.Count > 0
                || !string.IsNullOrWhiteSpace(item.TextAnswer);

            if (!isAnswered)
            {
                item.IsCorrect = false;
                item.EarnedMarks = 0;
                skippedCount++;
                continue;
            }

            bool isRight = EvaluateItemCorrectness(item);
            item.IsCorrect = isRight;
            if (isRight)
            {
                item.EarnedMarks = item.Marks;
                score += item.Marks;
                correctCount++;
            }
            else
            {
                item.EarnedMarks = -item.NegativeMarks;
                score -= item.NegativeMarks;
                wrongCount++;
            }
        }

        var now = DateTime.UtcNow;
        attempt.Status = "Submitted";
        attempt.SubmittedAtUtc = now;
        attempt.CorrectCount = correctCount;
        attempt.WrongCount = wrongCount;
        attempt.SkippedCount = skippedCount;
        attempt.Score = Math.Round(Math.Max(0, score), 2);
        attempt.Percentage = attempt.MaxScore > 0 ? Math.Round(attempt.Score * 100.0 / attempt.MaxScore, 2) : 0;
        attempt.Passed = attempt.PassingMarks > 0 ? attempt.Score >= attempt.PassingMarks : attempt.Percentage >= 40.0;

        await _mongoDb.CourseAssessmentAttempts.ReplaceOneAsync(a => a.Id == attempt.Id, attempt, cancellationToken: ct);

        if (_studyRecorder != null)
        {
            var eventType = string.Equals(attempt.AssessmentType, "PracticeTest", StringComparison.OrdinalIgnoreCase)
                ? "PracticeTestCompleted"
                : "UnitTestSubmitted";
            await _studyRecorder.RecordPlatformActivityAsync(new RecordPlatformActivityCommand(
                UserId: userId,
                EventType: eventType,
                SourceModule: "CourseService",
                SourceEntityId: attempt.AttemptId,
                CourseId: courseId,
                DurationSeconds: (int)Math.Clamp((now - attempt.StartedAtUtc).TotalSeconds, 30, 7200),
                QuestionsCount: attempt.TotalQuestions,
                CorrectCount: correctCount,
                DedupeKey: $"course_assessment:{attempt.AttemptId}"), ct);
        }

        bool showExplanations = assessment?.ShowExplanations ?? true;
        return (true, false, ToAssessmentAttemptView(attempt, true, showExplanations));
    }

    public async Task<object?> GetAssessmentAttemptViewAsync(
        string courseId,
        string assessmentId,
        string attemptId,
        string userId,
        bool isStaff,
        CancellationToken ct = default)
    {
        var attempt = await _mongoDb.CourseAssessmentAttempts
            .Find(a => a.CourseId == courseId && a.AssessmentId == assessmentId && (a.AttemptId == attemptId || a.Id == attemptId))
            .FirstOrDefaultAsync(ct);
        if (attempt == null) return null;
        if (!isStaff && !string.Equals(attempt.UserId, userId, StringComparison.Ordinal))
            return null;

        bool includeAnswers = attempt.Status == "Submitted";
        return ToAssessmentAttemptView(attempt, includeAnswers);
    }

    public async Task<(bool Found, bool Forbidden, string? NormalizedLanguage)> UpdatePracticeQuestionLanguageAsync(
        string courseId,
        string sessionId,
        string questionId,
        string language,
        string userId,
        CancellationToken ct = default)
    {
        var session = await _mongoDb.PracticeTestSessions
            .Find(s => s.CourseId == courseId && (s.SessionId == sessionId || s.Id == sessionId))
            .FirstOrDefaultAsync(ct);
        if (session == null) return (false, false, null);
        if (!string.Equals(session.UserId, userId, StringComparison.Ordinal)) return (true, true, null);

        var norm = LanguageNormalizer.Normalize(language, session.DefaultLanguage);
        session.QuestionLanguagePreferences ??= new Dictionary<string, string>();
        session.QuestionLanguagePreferences[questionId] = norm;

        await _mongoDb.PracticeTestSessions.UpdateOneAsync(
            s => s.Id == session.Id,
            Builders<CoursePracticeTestSession>.Update.Set(s => s.QuestionLanguagePreferences, session.QuestionLanguagePreferences),
            cancellationToken: ct);

        return (true, false, norm);
    }

    private async Task<string> ResolveStudentPreferredLanguageAsync(string userId, string? explicitOverride, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(explicitOverride))
            return LanguageNormalizer.Normalize(explicitOverride);

        if (_relationalDbFactory != null && !string.IsNullOrWhiteSpace(userId))
        {
            await using var db = await _relationalDbFactory.CreateDbContextAsync(ct);
            var pref = await db.UserDirectory.AsNoTracking()
                .Where(u => u.UserId == userId)
                .Select(u => u.PreferredExamLanguage)
                .FirstOrDefaultAsync(ct);
            if (!string.IsNullOrWhiteSpace(pref))
                return LanguageNormalizer.Normalize(pref);
        }

        return LanguageNormalizer.English;
    }

    private static CoursePracticeQuestionItem MapPracticeItem(
        PracticeSourceQuestion q,
        int questionNo,
        double marks = 1.0,
        double negativeMarks = 0.0) => new()
        {
            QuestionId = q.Id,
            QuestionNo = questionNo,
            QuestionText = q.QuestionText,
            QuestionTextHi = q.QuestionTextHi,
            Instructions = q.Instructions,
            InstructionsHi = q.InstructionsHi,
            AvailableLanguages = q.AvailableLanguages ?? new List<string> { "en" },
            Type = q.Type,
            Options = q.Options.Select((o, oIdx) => new CoursePracticeOptionItem
            {
                Id = o.Id,
                OptionNo = oIdx + 1,
                Text = o.Text,
                TextHi = o.TextHi
            }).ToList(),
            CodeSnippet = q.CodeSnippet,
            ImageUrl = q.ImageUrl,
            CorrectAnswer = q.CorrectAnswer,
            CorrectOptions = q.CorrectOptions ?? new List<string>(),
            Explanation = q.Explanation,
            ExplanationHi = q.ExplanationHi,
            Marks = marks,
            NegativeMarks = negativeMarks
        };

    private static bool EvaluateItemCorrectness(CoursePracticeQuestionItem item)
    {
        if (item.Type.Equals("MultipleCorrect", StringComparison.OrdinalIgnoreCase))
        {
            var expected = (item.CorrectOptions ?? new List<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (expected.Count == 0 && !string.IsNullOrWhiteSpace(item.CorrectAnswer))
                expected.Add(item.CorrectAnswer);
            var chosen = (item.SelectedOptions ?? new List<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return expected.Count > 0 && expected.SetEquals(chosen);
        }

        if (item.Type.Equals("FillInTheBlanks", StringComparison.OrdinalIgnoreCase) ||
            item.Type.Equals("Numerical", StringComparison.OrdinalIgnoreCase))
        {
            var expectedText = item.CorrectAnswer?.Trim();
            var actualText = (item.TextAnswer ?? item.SelectedOption)?.Trim();
            return !string.IsNullOrWhiteSpace(expectedText) &&
                   !string.IsNullOrWhiteSpace(actualText) &&
                   string.Equals(expectedText, actualText, StringComparison.OrdinalIgnoreCase);
        }

        var expectedOpt = !string.IsNullOrWhiteSpace(item.CorrectAnswer)
            ? item.CorrectAnswer.Trim()
            : item.CorrectOptions.FirstOrDefault()?.Trim();
        var chosenOpt = item.SelectedOption?.Trim() ?? item.SelectedOptions.FirstOrDefault()?.Trim();
        return !string.IsNullOrWhiteSpace(expectedOpt) &&
               !string.IsNullOrWhiteSpace(chosenOpt) &&
               string.Equals(expectedOpt, chosenOpt, StringComparison.OrdinalIgnoreCase);
    }

    private static object ToAssessmentAttemptView(
        CourseAssessmentAttempt a,
        bool includeAnswers,
        bool includeExplanations = true) => new
        {
            a.Id,
            a.AttemptId,
            a.AssessmentId,
            a.CourseId,
            a.SectionId,
            a.ChapterId,
            a.UserId,
            a.AssessmentType,
            defaultLanguage = LanguageNormalizer.Normalize(a.DefaultLanguage),
            questionLanguagePreferences = a.QuestionLanguagePreferences ?? new Dictionary<string, string>(),
            a.Status,
            a.StartedAtUtc,
            a.ExpiresAtUtc,
            a.SubmittedAtUtc,
            a.TotalQuestions,
            a.CorrectCount,
            a.WrongCount,
            a.SkippedCount,
            a.Score,
            a.MaxScore,
            a.PassingMarks,
            a.Passed,
            a.Percentage,
            items = a.Items.Select(item =>
            {
                var qLang = (a.QuestionLanguagePreferences != null && a.QuestionLanguagePreferences.TryGetValue(item.QuestionId, out var pref))
                    ? LanguageNormalizer.Normalize(pref, a.DefaultLanguage)
                    : LanguageNormalizer.Normalize(a.DefaultLanguage);
                return new
                {
                    item.QuestionId,
                    item.QuestionNo,
                    selectedLanguage = qLang,
                    item.QuestionText,
                    item.QuestionTextHi,
                    item.Instructions,
                    item.InstructionsHi,
                    availableLanguages = item.AvailableLanguages ?? new List<string> { "en" },
                    item.Type,
                    item.Options,
                    item.CodeSnippet,
                    item.ImageUrl,
                    item.Marks,
                    item.NegativeMarks,
                    earnedMarks = includeAnswers ? item.EarnedMarks : 0,
                    item.SelectedOption,
                    item.SelectedOptions,
                    item.TextAnswer,
                    isCorrect = includeAnswers ? item.IsCorrect : false,
                    correctAnswer = includeAnswers ? item.CorrectAnswer : null,
                    correctOptions = includeAnswers ? item.CorrectOptions : new List<string>(),
                    explanation = includeAnswers && includeExplanations ? item.Explanation : null,
                    explanationHi = includeAnswers && includeExplanations ? item.ExplanationHi : null
                };
            }).ToList()
        };

    private static string NormalizeAssessmentType(string? raw)
    {
        return raw?.Trim().ToLowerInvariant() switch
        {
            "practicetest" or "practice" or "practice_test" => "PracticeTest",
            "test" => "Test",
            _ => "UnitTest"
        };
    }
}
