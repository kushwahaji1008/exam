using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using CourseService.Domain;
using CourseService.Models.V1;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Common;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using Microsoft.EntityFrameworkCore;
using MongoDB.Bson;
using MongoDB.Driver;

namespace CourseService.Services
{
    public interface ICourseEnrollmentLookup
    {
        Task<bool> IsUserEnrolledAsync(string userId, string courseId);
        Task<List<string>> GetEnrolledCourseIdsAsync(string userId);
    }

    public interface ICourseMediaSigner
    {
        string SignMediaUrl(string rawUrl, string userId);
        bool IsLocalPlatformMedia(string rawUrl);
    }

    public sealed record PracticeSubjectInfo(string Id, string Name, string CategoryId, int QuestionCount);
    public sealed record PracticeTopicInfo(string Id, string Name, string SubjectId, int QuestionCount);
    public sealed record PracticeOptionSource(string Id, string Text, string? TextHi = null);
    public sealed record PracticeSourceQuestion(
        string Id,
        string QuestionText,
        string Type,
        List<PracticeOptionSource> Options,
        string? CodeSnippet,
        string? ImageUrl,
        string? CorrectAnswer,
        List<string> CorrectOptions,
        string? Explanation,
        string? QuestionTextHi = null,
        string? Instructions = null,
        string? InstructionsHi = null,
        string? ExplanationHi = null,
        List<string>? AvailableLanguages = null);

    public sealed record PracticeBankCatalogDto(
        int TotalAvailableQuestions,
        List<PracticeSubjectInfo> Subjects,
        List<PracticeTopicInfo> Topics);

    public interface ICoursePracticeQuestionPort
    {
        Task<PracticeBankCatalogDto> GetPracticeBankCatalogAsync(CancellationToken ct = default);
        Task<PracticeBankCatalogDto> GetPracticeBankCatalogAsync(
            IEnumerable<string>? allowedCategoryIds,
            IEnumerable<string>? allowedSubjectIds,
            CancellationToken ct = default) =>
            GetPracticeBankCatalogAsync(ct);
        Task<List<PracticeSourceQuestion>> SelectPracticeQuestionsAsync(
            string? subjectId,
            string? topicId,
            string? difficultyId,
            int count,
            CancellationToken ct = default);
        Task<List<PracticeSourceQuestion>> SelectPracticeQuestionsAsync(
            IEnumerable<string>? allowedCategoryIds,
            IEnumerable<string>? allowedSubjectIds,
            IEnumerable<string>? subjectIds,
            IEnumerable<string>? topicIds,
            string? difficultyId,
            int count,
            CancellationToken ct = default) =>
            SelectPracticeQuestionsAsync(
                subjectIds?.FirstOrDefault(),
                topicIds?.FirstOrDefault(),
                difficultyId,
                count,
                ct);
        Task<List<PracticeSourceQuestion>> GetQuestionsByIdsAsync(
            IEnumerable<string> questionIds,
            CancellationToken ct = default) =>
            Task.FromResult(new List<PracticeSourceQuestion>());
        Task<List<PracticeSourceQuestion>> SearchQuestionBankForAssessmentAsync(
            string? categoryId,
            string? subjectId,
            string? topicId,
            string? difficultyId,
            string? search,
            int limit = 60,
            CancellationToken ct = default) =>
            Task.FromResult(new List<PracticeSourceQuestion>());
    }

    public partial class CourseManagementService
    {
        private readonly MongoDbService _mongoDb;
        private readonly ICoursePracticeQuestionPort? _practicePort;
        private readonly IStudyActivityRecorderPort? _studyRecorder;
        private readonly IDbContextFactory<PlatformRelationalDbContext>? _relationalDbFactory;
        private readonly IStaffScopeAuthorizationPort? _scopeAuth;

        public CourseManagementService(
            MongoDbService mongoDb,
            ICoursePracticeQuestionPort? practicePort = null,
            IStudyActivityRecorderPort? studyRecorder = null,
            IDbContextFactory<PlatformRelationalDbContext>? relationalDbFactory = null,
            IStaffScopeAuthorizationPort? scopeAuth = null)
        {
            _mongoDb = mongoDb;
            _practicePort = practicePort;
            _studyRecorder = studyRecorder;
            _relationalDbFactory = relationalDbFactory;
            _scopeAuth = scopeAuth;
        }

        // ==========================================
        // COURSE CRUD
        // ==========================================
        public async Task<Course> CreateCourseAsync(CreateCourseRequest request, string userId)
        {
            string courseId = string.Empty;
            for (int i = 0; i < 15; i++)
            {
                var candidate = $"CRS-{RandomNumberGenerator.GetInt32(100_000, 1_000_000)}";
                if (!await _mongoDb.Courses.Find(c => c.CourseId == candidate).AnyAsync())
                {
                    courseId = candidate;
                    break;
                }
            }
            if (string.IsNullOrEmpty(courseId))
                courseId = $"CRS-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";

            if (request.DiscountCoursePrice > request.CoursePrice)
                throw new ArgumentException("Discount course price cannot exceed course price.");

            var course = new Course
            {
                CourseId = courseId,
                Title = request.Title,
                Description = request.Description,
                ThumbnailUrl = request.ThumbnailUrl?.Trim() ?? string.Empty,
                Level = request.Level,
                CoursePrice = request.CoursePrice,
                DiscountCoursePrice = request.DiscountCoursePrice,
                CreatedBy = userId,
                InstructorIds = new List<string> { userId },
                AssignedQuestionCategoryIds = CleanDistinctIds(request.AssignedQuestionCategoryIds),
                AssignedQuestionSubjectIds = CleanDistinctIds(request.AssignedQuestionSubjectIds)
            };

            await _mongoDb.Courses.InsertOneAsync(course);
            await SyncCourseHierarchySqlAsync(course);
            return course;
        }

        private static List<string> CleanDistinctIds(IEnumerable<string>? ids) =>
            (ids ?? Enumerable.Empty<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToList();

        public async Task<bool> UpdateCourseQuestionScopeAsync(
            string courseId,
            IEnumerable<string>? categoryIds,
            IEnumerable<string>? subjectIds,
            CancellationToken ct = default)
        {
            var update = Builders<Course>.Update
                .Set(c => c.AssignedQuestionCategoryIds, CleanDistinctIds(categoryIds))
                .Set(c => c.AssignedQuestionSubjectIds, CleanDistinctIds(subjectIds))
                .Set(c => c.UpdatedAt, DateTime.UtcNow)
                .Inc(c => c.Version, 1);

            var result = await _mongoDb.Courses.UpdateOneAsync(c => c.CourseId == courseId, update, cancellationToken: ct);
            return result.MatchedCount > 0;
        }

        public async Task<List<Course>> GetAllCoursesAsync(string? search = null)
        {
            var builder = Builders<Course>.Filter;
            var filter = builder.Empty;
            if (!string.IsNullOrWhiteSpace(search))
            {
                var escaped = Regex.Escape(search.Trim());
                var regex = new BsonRegularExpression(escaped, "i");
                filter = builder.Or(
                    builder.Regex(c => c.Title, regex),
                    builder.Regex(c => c.CourseId, regex),
                    builder.Regex(c => c.Id, regex),
                    builder.Regex(c => c.Description, regex)
                );
            }

            return await _mongoDb.Courses.Find(filter).SortByDescending(c => c.CreatedAt).ToListAsync();
        }

        public async Task<Course?> GetCourseByIdAsync(string courseId) =>
            await _mongoDb.Courses.Find(c => c.CourseId == courseId || c.Id == courseId).FirstOrDefaultAsync();

        public async Task<bool> DeleteCourseAsync(string courseId)
        {
            var result = await _mongoDb.Courses.DeleteOneAsync(c => c.CourseId == courseId);
            return result.DeletedCount > 0;
        }

        public async Task<bool> ChangeCourseStatusAsync(string courseId, CourseStatus status)
        {
            var update = Builders<Course>.Update
                .Set(c => c.Status, status)
                .Set(c => c.UpdatedAt, DateTime.UtcNow)
                .Inc(c => c.Version, 1);
            var result = await _mongoDb.Courses.UpdateOneAsync(c => c.CourseId == courseId, update);
            if (result.MatchedCount > 0)
            {
                var updated = await GetCourseByIdAsync(courseId);
                if (updated != null) await SyncCourseHierarchySqlAsync(updated);
            }
            return result.MatchedCount > 0;
        }

        public async Task<bool> IncrementEnrollmentCountAsync(string courseId)
        {
            var update = Builders<Course>.Update
                .Inc(c => c.EnrollmentCount, 1)
                .Set(c => c.UpdatedAt, DateTime.UtcNow)
                .Inc(c => c.Version, 1);
            var result = await _mongoDb.Courses.UpdateOneAsync(c => c.CourseId == courseId, update);
            return result.MatchedCount > 0;
        }

        public async Task<bool> PatchCourseAsync(string courseId, object request, string? callerUserId = null, string? callerRole = null)
        {
            if (request == null) return false;

            try
            {
                var existing = await GetCourseByIdAsync(courseId);
                if (existing == null) return false;

                var json = JsonSerializer.Serialize(request);
                var patchDict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);
                if (patchDict == null || patchDict.Count == 0) return false;

                decimal effectiveBasePrice = existing.CoursePrice;
                decimal effectiveDiscountPrice = existing.DiscountCoursePrice;
                var updates = new List<UpdateDefinition<Course>>();
                foreach (var kvp in patchDict)
                {
                    var key = kvp.Key.ToLowerInvariant();
                    var val = kvp.Value;

                    switch (key)
                    {
                        case "title" when val.ValueKind == JsonValueKind.String:
                            var title = val.GetString();
                            if (!string.IsNullOrWhiteSpace(title))
                                updates.Add(Builders<Course>.Update.Set(c => c.Title, title));
                            break;
                        case "description" when val.ValueKind == JsonValueKind.String:
                            updates.Add(Builders<Course>.Update.Set(c => c.Description, val.GetString() ?? string.Empty));
                            break;
                        case "thumbnailurl" when val.ValueKind == JsonValueKind.String:
                            updates.Add(Builders<Course>.Update.Set(c => c.ThumbnailUrl, val.GetString() ?? string.Empty));
                            break;
                        case "courseprice" when val.ValueKind == JsonValueKind.Number && val.TryGetDecimal(out var price) && price >= 0:
                            effectiveBasePrice = price;
                            updates.Add(Builders<Course>.Update.Set(c => c.CoursePrice, price));
                            break;
                        case "discountcourseprice" when val.ValueKind == JsonValueKind.Number && val.TryGetDecimal(out var discount) && discount >= 0:
                            effectiveDiscountPrice = discount;
                            updates.Add(Builders<Course>.Update.Set(c => c.DiscountCoursePrice, discount));
                            break;
                        case "level":
                            if (val.ValueKind == JsonValueKind.String && Enum.TryParse<CourseLevel>(val.GetString(), true, out var lvlStr))
                                updates.Add(Builders<Course>.Update.Set(c => c.Level, lvlStr));
                            else if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out var lvlInt) && Enum.IsDefined(typeof(CourseLevel), lvlInt))
                                updates.Add(Builders<Course>.Update.Set(c => c.Level, (CourseLevel)lvlInt));
                            break;
                        case "status":
                            if (val.ValueKind == JsonValueKind.String && Enum.TryParse<CourseStatus>(val.GetString(), true, out var stStr))
                                updates.Add(Builders<Course>.Update.Set(c => c.Status, stStr));
                            else if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out var stInt) && Enum.IsDefined(typeof(CourseStatus), stInt))
                                updates.Add(Builders<Course>.Update.Set(c => c.Status, (CourseStatus)stInt));
                            break;
                        case "instructorids" when val.ValueKind == JsonValueKind.Array:
                            if (!string.IsNullOrWhiteSpace(callerRole) && !IsAdminOrSuperAdmin(callerRole))
                                return false;
                            var instructors = val.EnumerateArray()
                                .Where(e => e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString()))
                                .Select(e => e.GetString()!)
                                .Distinct()
                                .ToList();
                            if (!string.IsNullOrWhiteSpace(callerRole))
                            {
                                foreach (var tid in instructors)
                                {
                                    if (!string.Equals(tid, existing.CreatedBy, StringComparison.Ordinal) &&
                                        !await IsTeacherEligibleForCourseAdminAsync(callerUserId ?? string.Empty, callerRole, tid, default))
                                    {
                                        return false;
                                    }
                                }
                            }
                            updates.Add(Builders<Course>.Update.Set(c => c.InstructorIds, instructors));
                            break;
                        case "assignedquestioncategoryids" when val.ValueKind == JsonValueKind.Array:
                            var catIds = val.EnumerateArray()
                                .Where(e => e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString()))
                                .Select(e => e.GetString()!.Trim())
                                .Distinct(StringComparer.Ordinal)
                                .ToList();
                            updates.Add(Builders<Course>.Update.Set(c => c.AssignedQuestionCategoryIds, catIds));
                            break;
                        case "assignedquestionsubjectids" when val.ValueKind == JsonValueKind.Array:
                            var subIds = val.EnumerateArray()
                                .Where(e => e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString()))
                                .Select(e => e.GetString()!.Trim())
                                .Distinct(StringComparer.Ordinal)
                                .ToList();
                            updates.Add(Builders<Course>.Update.Set(c => c.AssignedQuestionSubjectIds, subIds));
                            break;
                    }
                }

                if (effectiveDiscountPrice > effectiveBasePrice)
                    return false;

                if (updates.Count == 0) return false;

                updates.Add(Builders<Course>.Update.Set(c => c.UpdatedAt, DateTime.UtcNow));
                updates.Add(Builders<Course>.Update.Inc(c => c.Version, 1));
                var result = await _mongoDb.Courses.UpdateOneAsync(
                    c => c.CourseId == courseId && c.Version == existing.Version,
                    Builders<Course>.Update.Combine(updates));
                if (result.MatchedCount > 0)
                {
                    var updated = await GetCourseByIdAsync(courseId);
                    if (updated != null) await SyncCourseHierarchySqlAsync(updated);
                }
                return result.MatchedCount > 0;
            }
            catch
            {
                return false;
            }
        }

        // ==========================================
        // DISCOVERY, SEARCH & STATS
        // ==========================================
        public async Task<List<Course>> GetFeaturedCoursesAsync(int limit = 10)
        {
            return await _mongoDb.Courses
                .Find(c => c.Status == CourseStatus.Published)
                .SortByDescending(c => c.EnrollmentCount)
                .ThenByDescending(c => c.CreatedAt)
                .Limit(Math.Clamp(limit, 1, 50))
                .ToListAsync();
        }

        public async Task<List<Course>> GetPopularCoursesAsync(int limit = 10)
        {
            return await _mongoDb.Courses
                .Find(c => c.Status == CourseStatus.Published)
                .SortByDescending(c => c.EnrollmentCount)
                .Limit(Math.Clamp(limit, 1, 50))
                .ToListAsync();
        }

        public async Task<List<Course>> GetRecommendedCoursesAsync(IReadOnlyCollection<string>? enrolledCourseIds = null, int limit = 10)
        {
            var builder = Builders<Course>.Filter;
            var filter = builder.Eq(c => c.Status, CourseStatus.Published);
            if (enrolledCourseIds != null && enrolledCourseIds.Count > 0)
                filter &= builder.Nin(c => c.CourseId, enrolledCourseIds);

            return await _mongoDb.Courses
                .Find(filter)
                .SortByDescending(c => c.EnrollmentCount)
                .ThenByDescending(c => c.CreatedAt)
                .Limit(Math.Clamp(limit, 1, 50))
                .ToListAsync();
        }

        public async Task<(List<Course> Results, long Total)> SearchCoursesAsync(string? query, CourseLevel? level = null, int page = 1, int pageSize = 20)
        {
            var safePage = Math.Max(1, page);
            var safeSize = Math.Clamp(pageSize, 1, 100);

            var builder = Builders<Course>.Filter;
            var filter = builder.Eq(c => c.Status, CourseStatus.Published);

            if (!string.IsNullOrWhiteSpace(query))
            {
                var escaped = Regex.Escape(query.Trim());
                filter &= builder.Or(
                    builder.Regex(c => c.Title, new BsonRegularExpression(escaped, "i")),
                    builder.Regex(c => c.Description, new BsonRegularExpression(escaped, "i")),
                    builder.Regex(c => c.CourseId, new BsonRegularExpression(escaped, "i"))
                );
            }

            if (level.HasValue)
                filter &= builder.Eq(c => c.Level, level.Value);

            var total = await _mongoDb.Courses.CountDocumentsAsync(filter);
            var results = await _mongoDb.Courses.Find(filter)
                .SortByDescending(c => c.EnrollmentCount)
                .ThenByDescending(c => c.CreatedAt)
                .Skip((safePage - 1) * safeSize)
                .Limit(safeSize)
                .ToListAsync();

            return (results, total);
        }

        // ==========================================
        // SECTIONS
        // ==========================================
        public async Task<string?> AddSectionAsync(string courseId, CreateSectionRequest request)
        {
            var course = await GetCourseByIdAsync(courseId);
            if (course == null) return null;

            string? parentId = string.IsNullOrWhiteSpace(request.ParentSectionId)
                ? null
                : request.ParentSectionId.Trim();
            if (parentId != null && !course.Sections.Any(s => s.Id == parentId))
                return null;

            var siblingCount = course.Sections.Count(s => string.Equals(s.ParentSectionId, parentId, StringComparison.Ordinal));
            var newSection = new CourseSection
            {
                Title = request.Title.Trim(),
                ParentSectionId = parentId,
                OrderIndex = siblingCount,
                Chapters = new List<CourseChapter>
                {
                    new()
                    {
                        Title = "Chapter 1",
                        Description = "Default chapter",
                        OrderIndex = 0
                    }
                }
            };

            var update = Builders<Course>.Update
                .Push(c => c.Sections, newSection)
                .Inc(c => c.Version, 1)
                .Set(c => c.UpdatedAt, DateTime.UtcNow);
            await _mongoDb.Courses.UpdateOneAsync(c => c.CourseId == course.CourseId, update);
            var reloaded = await GetCourseByIdAsync(courseId);
            if (reloaded != null) await SyncCourseHierarchySqlAsync(reloaded);
            return newSection.Id;
        }

        public async Task<bool> PatchSectionAsync(string courseId, string sectionId, object request)
        {
            var course = await GetCourseByIdAsync(courseId);
            var section = course?.Sections.FirstOrDefault(s => s.Id == sectionId);
            if (course == null || section == null || request == null) return false;

            try
            {
                var json = JsonSerializer.Serialize(request);
                var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);
                if (data == null || data.Count == 0) return false;

                bool changed = false;
                if (data.TryGetValue("title", out var titleEl) && titleEl.ValueKind == JsonValueKind.String)
                {
                    var t = titleEl.GetString();
                    if (!string.IsNullOrWhiteSpace(t)) { section.Title = t; changed = true; }
                }
                else if (data.TryGetValue("Title", out var titlePascal) && titlePascal.ValueKind == JsonValueKind.String)
                {
                    var t = titlePascal.GetString();
                    if (!string.IsNullOrWhiteSpace(t)) { section.Title = t; changed = true; }
                }

                if ((data.TryGetValue("orderIndex", out var idxEl) || data.TryGetValue("OrderIndex", out idxEl)) &&
                    idxEl.ValueKind == JsonValueKind.Number && idxEl.TryGetInt32(out var idx))
                {
                    section.OrderIndex = idx;
                    changed = true;
                }
                if (data.TryGetValue("parentSectionId", out var parentEl) || data.TryGetValue("ParentSectionId", out parentEl))
                {
                    var nextParent = parentEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(parentEl.GetString())
                        ? parentEl.GetString()!.Trim()
                        : null;
                    if (nextParent == sectionId) return false;
                    if (nextParent != null)
                    {
                        if (!course.Sections.Any(s => s.Id == nextParent)) return false;
                        // Prevent cycle: walk up ancestors of nextParent
                        var cursor = nextParent;
                        while (!string.IsNullOrWhiteSpace(cursor))
                        {
                            if (cursor == sectionId) return false;
                            cursor = course.Sections.FirstOrDefault(s => s.Id == cursor)?.ParentSectionId;
                        }
                    }
                    section.ParentSectionId = nextParent;
                    changed = true;
                }

                if (!changed) return false;

                course.UpdatedAt = DateTime.UtcNow;
                long expectedVersion = course.Version;
                course.Version++;
                var result = await _mongoDb.Courses.ReplaceOneAsync(
                    c => c.CourseId == courseId && c.Version == expectedVersion,
                    course);
                if (result.MatchedCount > 0)
                {
                    await SyncCourseHierarchySqlAsync(course);
                    return true;
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        public async Task<bool> DeleteSectionAsync(string courseId, string sectionId)
        {
            var course = await GetCourseByIdAsync(courseId);
            if (course == null) return false;

            var toDelete = new HashSet<string>(StringComparer.Ordinal) { sectionId };
            bool added;
            do
            {
                added = false;
                foreach (var s in course.Sections)
                {
                    if (!string.IsNullOrWhiteSpace(s.ParentSectionId) &&
                        toDelete.Contains(s.ParentSectionId) &&
                        toDelete.Add(s.Id))
                    {
                        added = true;
                    }
                }
            } while (added);

            var update = Builders<Course>.Update
                .PullFilter(c => c.Sections, s => toDelete.Contains(s.Id))
                .Set(c => c.UpdatedAt, DateTime.UtcNow)
                .Inc(c => c.Version, 1);
            var result = await _mongoDb.Courses.UpdateOneAsync(c => c.CourseId == courseId, update);
            if (result.ModifiedCount > 0)
            {
                var reloaded = await GetCourseByIdAsync(courseId);
                if (reloaded != null) await SyncCourseHierarchySqlAsync(reloaded);
            }
            return result.ModifiedCount > 0;
        }

        public async Task<bool> ReorderSectionsAsync(string courseId, List<string> orderedSectionIds)
        {
            var course = await GetCourseByIdAsync(courseId);
            if (course == null) return false;

            var orderedSections = CourseDomainRules.ReorderSections(course.Sections, orderedSectionIds);

            var update = Builders<Course>.Update
                .Set(c => c.Sections, orderedSections)
                .Set(c => c.UpdatedAt, DateTime.UtcNow)
                .Inc(c => c.Version, 1);
            var result = await _mongoDb.Courses.UpdateOneAsync(
                c => c.CourseId == courseId && c.Version == course.Version,
                update);
            if (result.MatchedCount > 0)
            {
                var reloaded = await GetCourseByIdAsync(courseId);
                if (reloaded != null) await SyncCourseHierarchySqlAsync(reloaded);
            }
            return result.MatchedCount > 0;
        }

        // ==========================================
        // CURRICULUM ITEMS
        // ==========================================
        public async Task<string?> AddCurriculumItemAsync(string courseId, string sectionId, CreateCurriculumItemRequest request)
        {
            var course = await GetCourseByIdAsync(courseId);
            var section = course?.Sections.FirstOrDefault(s => s.Id == sectionId);
            if (section == null || course == null) return null;

            NormalizeCourseHierarchy(course);
            section = course.Sections.First(s => s.Id == sectionId);
            var normalizedUrl = CourseDomainRules.ValidateAndNormalizeContentUrl(request.Type, request.ContentUrl);

            var targetChapter = !string.IsNullOrWhiteSpace(request.ChapterId)
                ? section.Chapters.FirstOrDefault(ch => ch.Id == request.ChapterId)
                : section.Chapters.OrderBy(ch => ch.OrderIndex).FirstOrDefault();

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

            var newItem = new CurriculumItem
            {
                Title = request.Title,
                Description = request.Description,
                Type = request.Type,
                ContentUrl = normalizedUrl,
                ChapterId = targetChapter.Id,
                AssessmentId = request.AssessmentId,
                IsFreePreview = request.IsFreePreview,
                DurationSeconds = request.DurationSeconds,
                OrderIndex = targetChapter.Contents.Count
            };

            long expectedVersion = course.Version;
            targetChapter.Contents.Add(newItem);
            targetChapter.UpdatedAt = DateTime.UtcNow;
            NormalizeCourseHierarchy(course);
            course.UpdatedAt = DateTime.UtcNow;
            course.Version++;

            var result = await _mongoDb.Courses.ReplaceOneAsync(
                c => c.CourseId == courseId && c.Version == expectedVersion,
                course);
            if (result.MatchedCount > 0)
            {
                await SyncCourseHierarchySqlAsync(course);
                return newItem.Id;
            }
            return null;
        }

        public async Task<bool> PatchCurriculumItemAsync(string courseId, string sectionId, string itemId, object request)
        {
            var course = await GetCourseByIdAsync(courseId);
            var section = course?.Sections.FirstOrDefault(s => s.Id == sectionId);
            var item = section?.Items.FirstOrDefault(i => i.Id == itemId);
            if (course == null || item == null || request == null) return false;

            try
            {
                var json = JsonSerializer.Serialize(request);
                var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);
                if (data == null || data.Count == 0) return false;

                bool changed = false;
                bool touchedTypeOrUrl = false;
                foreach (var kvp in data)
                {
                    switch (kvp.Key.ToLowerInvariant())
                    {
                        case "title" when kvp.Value.ValueKind == JsonValueKind.String:
                            var t = kvp.Value.GetString();
                            if (!string.IsNullOrWhiteSpace(t)) { item.Title = t; changed = true; }
                            break;
                        case "contenturl" when kvp.Value.ValueKind == JsonValueKind.String:
                            item.ContentUrl = kvp.Value.GetString() ?? string.Empty;
                            changed = true;
                            touchedTypeOrUrl = true;
                            break;
                        case "isfreepreview" when kvp.Value.ValueKind == JsonValueKind.True || kvp.Value.ValueKind == JsonValueKind.False:
                            item.IsFreePreview = kvp.Value.GetBoolean();
                            changed = true;
                            break;
                        case "durationseconds" when kvp.Value.ValueKind == JsonValueKind.Number && kvp.Value.TryGetInt32(out var dur) && dur >= 0:
                            item.DurationSeconds = dur;
                            changed = true;
                            break;
                        case "orderindex" when kvp.Value.ValueKind == JsonValueKind.Number && kvp.Value.TryGetInt32(out var ord):
                            item.OrderIndex = ord;
                            changed = true;
                            break;
                        case "type":
                            if (kvp.Value.ValueKind == JsonValueKind.String && Enum.TryParse<CurriculumType>(kvp.Value.GetString(), true, out var ctStr))
                            { item.Type = ctStr; changed = true; touchedTypeOrUrl = true; }
                            else if (kvp.Value.ValueKind == JsonValueKind.Number && kvp.Value.TryGetInt32(out var ctInt) && Enum.IsDefined(typeof(CurriculumType), ctInt))
                            { item.Type = (CurriculumType)ctInt; changed = true; touchedTypeOrUrl = true; }
                            break;
                    }
                }

                if (!changed) return false;

                if (touchedTypeOrUrl)
                {
                    item.ContentUrl = CourseDomainRules.ValidateAndNormalizeContentUrl(item.Type, item.ContentUrl);
                }

                long expectedVersion = course.Version;
                NormalizeCourseHierarchy(course);
                course.UpdatedAt = DateTime.UtcNow;
                course.Version++;
                var result = await _mongoDb.Courses.ReplaceOneAsync(
                    c => c.CourseId == courseId && c.Version == expectedVersion,
                    course);
                if (result.MatchedCount > 0)
                {
                    await SyncCourseHierarchySqlAsync(course);
                    return true;
                }
                return false;
            }
            catch (ArgumentException)
            {
                throw;
            }
            catch
            {
                return false;
            }
        }

        public async Task<bool> DeleteCurriculumItemAsync(string courseId, string sectionId, string itemId)
        {
            var course = await GetCourseByIdAsync(courseId);
            var section = course?.Sections.FirstOrDefault(s => s.Id == sectionId);
            if (section == null || course == null) return false;

            NormalizeCourseHierarchy(course);
            section = course.Sections.First(s => s.Id == sectionId);
            int removed = 0;
            foreach (var ch in section.Chapters)
            {
                removed += ch.Contents.RemoveAll(i => i.Id == itemId);
            }
            removed += section.Items.RemoveAll(i => i.Id == itemId);
            if (removed == 0) return false;

            NormalizeCourseHierarchy(course);
            long expectedVersion = course.Version;
            course.UpdatedAt = DateTime.UtcNow;
            course.Version++;
            var result = await _mongoDb.Courses.ReplaceOneAsync(
                c => c.CourseId == courseId && c.Version == expectedVersion,
                course);
            if (result.MatchedCount > 0)
            {
                await SyncCourseHierarchySqlAsync(course);
                return true;
            }
            return false;
        }

        public async Task<bool> ReorderCurriculumItemsAsync(string courseId, string sectionId, List<string> orderedItemIds)
        {
            var course = await GetCourseByIdAsync(courseId);
            var section = course?.Sections.FirstOrDefault(s => s.Id == sectionId);
            if (section == null || course == null) return false;

            NormalizeCourseHierarchy(course);
            section = course.Sections.First(s => s.Id == sectionId);
            section.Items = CourseDomainRules.ReorderItems(section.Items, orderedItemIds);
            // Update OrderIndex inside chapters too and avoid overwriting the newly ordered sequence
            var orderMap = section.Items.Select((item, idx) => (item.Id, idx)).ToDictionary(x => x.Id, x => x.idx, StringComparer.Ordinal);
            foreach (var ch in section.Chapters)
            {
                foreach (var content in ch.Contents)
                {
                    if (orderMap.TryGetValue(content.Id, out var newIdx))
                        content.OrderIndex = newIdx;
                }
                ch.Contents = ch.Contents.OrderBy(i => i.OrderIndex).ToList();
            }

            long expectedVersion = course.Version;
            course.UpdatedAt = DateTime.UtcNow;
            course.Version++;

            var result = await _mongoDb.Courses.ReplaceOneAsync(
                c => c.CourseId == courseId && c.Version == expectedVersion,
                course);
            if (result.MatchedCount > 0)
            {
                await SyncCourseHierarchySqlAsync(course);
                return true;
            }
            return false;
        }

        // ==========================================
        // INSTRUCTORS
        // ==========================================
        public async Task<bool> AddInstructorAsync(string courseId, string instructorId)
        {
            var update = Builders<Course>.Update.AddToSet(c => c.InstructorIds, instructorId).Set(c => c.UpdatedAt, DateTime.UtcNow);
            var result = await _mongoDb.Courses.UpdateOneAsync(c => c.CourseId == courseId, update);
            return result.MatchedCount > 0;
        }

        public async Task<bool> RemoveInstructorAsync(string courseId, string instructorId)
        {
            var update = Builders<Course>.Update.Pull(c => c.InstructorIds, instructorId).Set(c => c.UpdatedAt, DateTime.UtcNow);
            var result = await _mongoDb.Courses.UpdateOneAsync(c => c.CourseId == courseId, update);
            return result.ModifiedCount > 0;
        }

        // ==========================================
        // STUDENT PRACTICE TESTS (Auto-generated Topic / Subject-wise)
        // ==========================================
        public Task<PracticeBankCatalogDto> GetPracticeBankCatalogAsync(CancellationToken ct = default) =>
            _practicePort != null
                ? _practicePort.GetPracticeBankCatalogAsync(ct)
                : Task.FromResult(new PracticeBankCatalogDto(0, new List<PracticeSubjectInfo>(), new List<PracticeTopicInfo>()));

        public Task<PracticeBankCatalogDto> GetPracticeBankCatalogAsync(Course course, CancellationToken ct = default) =>
            _practicePort != null
                ? _practicePort.GetPracticeBankCatalogAsync(
                    course.AssignedQuestionCategoryIds,
                    course.AssignedQuestionSubjectIds,
                    ct)
                : Task.FromResult(new PracticeBankCatalogDto(0, new List<PracticeSubjectInfo>(), new List<PracticeTopicInfo>()));

        public async Task<(bool Success, string Message, object? Session)> StartCoursePracticeTestAsync(
            string courseId,
            string userId,
            StartCoursePracticeRequest request,
            CancellationToken ct = default)
        {
            if (_practicePort == null)
                return (false, "Practice Question Bank is not configured.", null);

            var course = await GetCourseByIdAsync(courseId);
            var allowedCategories = course?.AssignedQuestionCategoryIds;
            var allowedSubjects = course?.AssignedQuestionSubjectIds;

            var mergedSubjectIds = CleanDistinctIds(
                (request.SubjectIds ?? Enumerable.Empty<string>())
                .Concat(string.IsNullOrWhiteSpace(request.SubjectId) ? Array.Empty<string>() : new[] { request.SubjectId }));
            var mergedTopicIds = CleanDistinctIds(
                (request.TopicIds ?? Enumerable.Empty<string>())
                .Concat(string.IsNullOrWhiteSpace(request.TopicId) ? Array.Empty<string>() : new[] { request.TopicId }));

            int safeCount = Math.Clamp(request.QuestionCount > 0 ? request.QuestionCount : 10, 1, 50);
            var catalog = await _practicePort.GetPracticeBankCatalogAsync(allowedCategories, allowedSubjects, ct);
            var selected = await _practicePort.SelectPracticeQuestionsAsync(
                allowedCategories,
                allowedSubjects,
                mergedSubjectIds,
                mergedTopicIds,
                request.DifficultyId,
                safeCount,
                ct);

            if (selected.Count == 0)
                return (false, "No practice questions with uploaded correct options match the selected Subject/Topic yet.", null);

            var subNames = mergedSubjectIds
                .Select(id => catalog.Subjects.FirstOrDefault(s => s.Id == id)?.Name)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var topNames = mergedTopicIds
                .Select(id => catalog.Topics.FirstOrDefault(t => t.Id == id)?.Name)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var defaultLang = await ResolveStudentPreferredLanguageAsync(userId, request.Language, ct);
            var session = new CoursePracticeTestSession
            {
                CourseId = courseId,
                UserId = userId,
                SubjectId = mergedSubjectIds.FirstOrDefault(),
                SubjectIds = mergedSubjectIds,
                SubjectName = subNames.Count > 0 ? string.Join(", ", subNames) : null,
                TopicId = mergedTopicIds.FirstOrDefault(),
                TopicIds = mergedTopicIds,
                TopicName = topNames.Count > 0 ? string.Join(", ", topNames) : null,
                DifficultyId = string.IsNullOrWhiteSpace(request.DifficultyId) ? null : request.DifficultyId.Trim(),
                Status = "InProgress",
                DefaultLanguage = defaultLang,
                TotalQuestions = selected.Count,
                MaxScore = selected.Count,
                StartedAtUtc = DateTime.UtcNow,
                Items = selected.Select((q, qIdx) => MapPracticeItem(q, qIdx + 1)).ToList()
            };

            await _mongoDb.PracticeTestSessions.InsertOneAsync(session, cancellationToken: ct);
            return (true, "Practice test generated.", ToPracticeSessionView(session, includeAnswers: false));
        }

        public async Task<object?> GetCoursePracticeSessionAsync(
            string courseId,
            string sessionId,
            string userId,
            CancellationToken ct = default)
        {
            var session = await _mongoDb.PracticeTestSessions
                .Find(s => s.CourseId == courseId && (s.SessionId == sessionId || s.Id == sessionId) && s.UserId == userId)
                .FirstOrDefaultAsync(ct);

            if (session == null) return null;
            return ToPracticeSessionView(session, includeAnswers: session.Status == "Completed");
        }

        public async Task<(bool Found, bool Forbidden, object? GradedSession)> SubmitCoursePracticeTestAsync(
            string courseId,
            string sessionId,
            string userId,
            SubmitCoursePracticeRequest request,
            CancellationToken ct = default)
        {
            var session = await _mongoDb.PracticeTestSessions
                .Find(s => s.CourseId == courseId && (s.SessionId == sessionId || s.Id == sessionId))
                .FirstOrDefaultAsync(ct);

            if (session == null) return (false, false, null);
            if (!string.Equals(session.UserId, userId, StringComparison.Ordinal)) return (true, true, null);

            if (session.Status == "Completed")
                return (true, false, ToPracticeSessionView(session, includeAnswers: true));

            var answerByQ = (request.Answers ?? new List<SubmitCoursePracticeAnswerItem>())
                .Where(a => !string.IsNullOrWhiteSpace(a.QuestionId))
                .GroupBy(a => a.QuestionId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            int correct = 0;
            foreach (var item in session.Items)
            {
                answerByQ.TryGetValue(item.QuestionId, out var sub);
                item.SelectedOption = string.IsNullOrWhiteSpace(sub?.SelectedOption) ? null : sub.SelectedOption.Trim();
                item.SelectedOptions = (sub?.SelectedOptions ?? new List<string>())
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(x => x.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                item.TextAnswer = string.IsNullOrWhiteSpace(sub?.TextAnswer) ? null : sub.TextAnswer.Trim();

                bool isRight = false;
                if (item.Type.Equals("MultipleCorrect", StringComparison.OrdinalIgnoreCase))
                {
                    var expected = (item.CorrectOptions ?? new List<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var actual = item.SelectedOptions.ToHashSet(StringComparer.OrdinalIgnoreCase);
                    isRight = expected.Count > 0 && expected.SetEquals(actual);
                }
                else if (item.Type.Equals("FillInTheBlanks", StringComparison.OrdinalIgnoreCase))
                {
                    var actualText = (item.TextAnswer ?? item.SelectedOption ?? string.Empty).Trim();
                    isRight = !string.IsNullOrWhiteSpace(item.CorrectAnswer) &&
                              string.Equals(actualText, item.CorrectAnswer.Trim(), StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    var actualOpt = (item.SelectedOption
                        ?? (item.SelectedOptions ?? Enumerable.Empty<string>()).FirstOrDefault()
                        ?? item.TextAnswer
                        ?? string.Empty).Trim();
                    var expectedSingle = !string.IsNullOrWhiteSpace(item.CorrectAnswer)
                        ? item.CorrectAnswer.Trim()
                        : (item.CorrectOptions ?? Enumerable.Empty<string>()).FirstOrDefault()?.Trim() ?? string.Empty;
                    isRight = !string.IsNullOrEmpty(expectedSingle) &&
                              string.Equals(actualOpt, expectedSingle, StringComparison.OrdinalIgnoreCase);
                }

                item.IsCorrect = isRight;
                if (isRight) correct++;
            }

            session.CorrectCount = correct;
            session.Score = correct;
            session.MaxScore = session.Items.Count;
            session.Percentage = session.MaxScore > 0
                ? Math.Round(correct * 100.0 / session.MaxScore, 2)
                : 0;
            session.Status = "Completed";
            session.SubmittedAtUtc = DateTime.UtcNow;

            await _mongoDb.PracticeTestSessions.ReplaceOneAsync(s => s.Id == session.Id, session, cancellationToken: ct);
            if (_studyRecorder != null)
            {
                await _studyRecorder.RecordPlatformActivityAsync(new RecordPlatformActivityCommand(
                    UserId: userId,
                    EventType: "PracticeTestCompleted",
                    SourceModule: "CourseService",
                    SourceEntityId: session.SessionId,
                    CourseId: courseId,
                    DurationSeconds: (int)Math.Clamp((session.SubmittedAtUtc.Value - session.StartedAtUtc).TotalSeconds, 30, 3600),
                    QuestionsCount: session.TotalQuestions,
                    CorrectCount: correct,
                    DedupeKey: $"course_practice:{session.SessionId}"), ct);
            }
            return (true, false, ToPracticeSessionView(session, includeAnswers: true));
        }

        public async Task<List<object>> GetUserCoursePracticeHistoryAsync(
            string courseId,
            string userId,
            CancellationToken ct = default)
        {
            var list = await _mongoDb.PracticeTestSessions
                .Find(s => s.CourseId == courseId && s.UserId == userId)
                .SortByDescending(s => s.StartedAtUtc)
                .Limit(25)
                .ToListAsync(ct);

            return list.Select(s => (object)new
            {
                id = s.Id,
                sessionId = s.SessionId,
                courseId = s.CourseId,
                subjectName = s.SubjectName ?? "All Subjects",
                topicName = s.TopicName ?? "All Topics",
                difficultyId = s.DifficultyId ?? "Mixed",
                status = s.Status,
                totalQuestions = s.TotalQuestions,
                score = s.Score,
                maxScore = s.MaxScore,
                percentage = s.Percentage,
                startedAtUtc = s.StartedAtUtc,
                submittedAtUtc = s.SubmittedAtUtc
            }).ToList();
        }

        private static object ToPracticeSessionView(CoursePracticeTestSession s, bool includeAnswers) => new
        {
            id = s.Id,
            sessionId = s.SessionId,
            courseId = s.CourseId,
            subjectId = s.SubjectId,
            subjectName = s.SubjectName ?? "All Subjects",
            topicId = s.TopicId,
            topicName = s.TopicName ?? "All Topics",
            difficultyId = s.DifficultyId,
            status = s.Status,
            defaultLanguage = LanguageNormalizer.Normalize(s.DefaultLanguage),
            questionLanguagePreferences = s.QuestionLanguagePreferences ?? new Dictionary<string, string>(),
            totalQuestions = s.TotalQuestions,
            score = s.Score,
            maxScore = s.MaxScore,
            percentage = s.Percentage,
            startedAtUtc = s.StartedAtUtc,
            submittedAtUtc = s.SubmittedAtUtc,
            items = s.Items.Select(item =>
            {
                var qLang = (s.QuestionLanguagePreferences != null && s.QuestionLanguagePreferences.TryGetValue(item.QuestionId, out var pref))
                    ? LanguageNormalizer.Normalize(pref, s.DefaultLanguage)
                    : LanguageNormalizer.Normalize(s.DefaultLanguage);
                return new
                {
                    questionId = item.QuestionId,
                    questionNo = item.QuestionNo,
                    selectedLanguage = qLang,
                    questionText = item.QuestionText,
                    questionTextHi = item.QuestionTextHi,
                    instructions = item.Instructions,
                    instructionsHi = item.InstructionsHi,
                    availableLanguages = item.AvailableLanguages ?? new List<string> { "en" },
                    type = item.Type,
                    options = item.Options,
                    codeSnippet = item.CodeSnippet,
                    imageUrl = item.ImageUrl,
                    selectedOption = item.SelectedOption,
                    selectedOptions = item.SelectedOptions,
                    textAnswer = item.TextAnswer,
                    isCorrect = includeAnswers ? item.IsCorrect : false,
                    correctAnswer = includeAnswers ? item.CorrectAnswer : null,
                    correctOptions = includeAnswers ? item.CorrectOptions : new List<string>(),
                    explanation = includeAnswers ? item.Explanation : null,
                    explanationHi = includeAnswers ? item.ExplanationHi : null
                };
            }).ToList()
        };
    }
}
