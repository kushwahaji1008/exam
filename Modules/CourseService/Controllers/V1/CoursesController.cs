using System.Security.Claims;
using CourseService.Domain;
using CourseService.Models.V1;
using CourseService.Security;
using CourseService.Services;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CourseService.Controllers.V1
{
    [ApiVersion("1.0")]
    [ApiController]
    [Route("api/v{version:apiVersion}/courses")]
    public class CoursesController : ControllerBase
    {
        private readonly CourseManagementService _courseService;
        private readonly ICourseEnrollmentLookup? _enrollmentLookup;
        private readonly ICourseMediaSigner? _mediaSigner;
        private readonly IStudyActivityRecorderPort? _studyRecorder;
        private readonly IStaffScopeAuthorizationPort? _scopeAuth;

        public CoursesController(
            CourseManagementService courseService,
            ICourseEnrollmentLookup? enrollmentLookup = null,
            ICourseMediaSigner? mediaSigner = null,
            IStudyActivityRecorderPort? studyRecorder = null,
            IStaffScopeAuthorizationPort? scopeAuth = null)
        {
            _courseService = courseService;
            _enrollmentLookup = enrollmentLookup;
            _mediaSigner = mediaSigner;
            _studyRecorder = studyRecorder;
            _scopeAuth = scopeAuth;
        }

        private string? GetCurrentUserId() => CourseAuthorizationHelper.GetUserId(User);
        private string? GetCurrentUserRole() =>
            User.FindAll(ClaimTypes.Role).Select(c => c.Value).FirstOrDefault(v => !int.TryParse(v, out _))
            ?? User.FindFirst(ClaimTypes.Role)?.Value;

        private async Task<bool> HasCourseAccessAsync(Course course, string? userId)
        {
            if (string.IsNullOrEmpty(userId)) return false;

            if (await CourseAuthorizationHelper.CanManageCourseAsync(course, User, _scopeAuth))
                return true;

            if (course.Status == CourseStatus.Published && course.GetEffectivePrice() <= 0m)
                return true;

            return _enrollmentLookup != null && await _enrollmentLookup.IsUserEnrolledAsync(userId, course.CourseId);
        }

        private async Task<List<Course>> SanitizeCoursesForViewerAsync(IEnumerable<Course> courses)
        {
            var userId = GetCurrentUserId();
            var enrolledIds = (!string.IsNullOrEmpty(userId) && _enrollmentLookup != null)
                ? await _enrollmentLookup.GetEnrolledCourseIdsAsync(userId)
                : new List<string>();
            var enrolledSet = enrolledIds.ToHashSet(StringComparer.Ordinal);
            bool includePreviewUrls = !string.IsNullOrEmpty(userId);

            var visible = new List<Course>();
            foreach (var course in courses)
            {
                CourseManagementService.NormalizeCourseHierarchy(course);
                bool canManage = await CourseAuthorizationHelper.CanManageCourseAsync(course, User, _scopeAuth);
                bool isEnrolled = enrolledSet.Contains(course.CourseId);
                if (course.Status != CourseStatus.Published && !canManage && !isEnrolled)
                    continue;

                bool hasFullAccess = canManage ||
                                     isEnrolled ||
                                     (!string.IsNullOrEmpty(userId) && course.Status == CourseStatus.Published && course.GetEffectivePrice() <= 0m);
                visible.Add(CourseDomainRules.CreateSanitizedCourseView(course, hasFullAccess, includePreviewUrls));
            }

            return visible;
        }

        // ==========================================
        // 1. CORE CRUD & LIFECYCLE
        // ==========================================

        [HttpGet]
        public async Task<IActionResult> GetAllCourses([FromQuery] string? search = null)
        {
            var courses = await _courseService.GetAllCoursesAsync(search);
            return Ok(await SanitizeCoursesForViewerAsync(courses));
        }

        [HttpPost]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> CreateCourse([FromBody] CreateCourseRequest request, CancellationToken ct)
        {
            var userId = GetCurrentUserId();
            if (string.IsNullOrEmpty(userId)) return Unauthorized();
            if (request.DiscountCoursePrice > request.CoursePrice)
                return BadRequest(new { message = "Discount course price cannot exceed course price." });

            var role = GetCurrentUserRole();
            var (ok, statusCode, message, course) = await _courseService.CreateCourseWithTeachersAsync(request, userId, role, ct);
            if (!ok || course == null)
                return StatusCode(statusCode, new { message });

            return CreatedAtAction(nameof(GetCourseById), new { courseId = course.CourseId }, course);
        }

        [HttpGet("{courseId}")]
        public async Task<IActionResult> GetCourseById(string courseId)
        {
            var course = await _courseService.GetCourseByIdAsync(courseId);
            if (course == null) return NotFound();

            CourseManagementService.NormalizeCourseHierarchy(course);
            var userId = GetCurrentUserId();
            bool hasCourseAccess = await HasCourseAccessAsync(course, userId);

            if (course.Status != CourseStatus.Published && !hasCourseAccess)
                return NotFound();

            return Ok(CourseDomainRules.CreateSanitizedCourseView(
                course,
                hasCourseAccess,
                includeFreePreviewUrls: !string.IsNullOrEmpty(userId)));
        }

        [HttpPost("{courseId}/items/{itemId}/media-access")]
        [Authorize]
        public async Task<IActionResult> GetItemMediaAccess(string courseId, string itemId)
        {
            var userId = GetCurrentUserId();
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var course = await _courseService.GetCourseByIdAsync(courseId);
            if (course == null) return NotFound(new { message = "Course not found." });

            var item = course.Sections.SelectMany(s => s.Items).FirstOrDefault(i => i.Id == itemId);
            if (item == null) return NotFound(new { message = "Curriculum item not found." });

            bool hasAccess = await HasCourseAccessAsync(course, userId) ||
                             (course.Status == CourseStatus.Published && item.IsFreePreview);

            if (!hasAccess)
                return StatusCode(StatusCodes.Status403Forbidden, new { message = "Enroll in this course to open this material on the platform." });

            if (string.IsNullOrWhiteSpace(item.ContentUrl))
                return NotFound(new { message = "No media content is attached to this item." });

            var identityLabel = User.FindFirst(ClaimTypes.Email)?.Value
                ?? User.FindFirst(ClaimTypes.Name)?.Value
                ?? userId;

            if (_studyRecorder != null && !await CourseAuthorizationHelper.CanManageCourseAsync(course, User, _scopeAuth))
            {
                await _studyRecorder.RecordPlatformActivityAsync(new RecordPlatformActivityCommand(
                    UserId: userId,
                    EventType: item.Type == CurriculumType.Video ? "VideoWatched" : "MaterialAccessed",
                    SourceModule: "CourseService",
                    SourceEntityId: item.Id,
                    CourseId: course.CourseId,
                    DurationSeconds: Math.Clamp(item.DurationSeconds, 60, 600),
                    DedupeKey: $"course_media:{userId}:{course.CourseId}:{item.Id}:{DateTime.UtcNow:yyyyMMddHH}"));
            }

            if (item.Type == CurriculumType.Video)
            {
                if (!YouTubeUrlHelper.TryBuildEmbedUrl(item.ContentUrl, out var embedUrl))
                {
                    return BadRequest(new
                    {
                        message = "Video lessons must use a valid YouTube URL. Direct video hosting is disabled."
                    });
                }

                return Ok(new
                {
                    streamUrl = embedUrl,
                    isLocalHosted = false,
                    provider = "youtube",
                    itemType = item.Type,
                    title = item.Title,
                    durationSeconds = item.DurationSeconds,
                    watermarkText = $"{identityLabel} · ID:{userId}",
                    expiresAt = DateTime.UtcNow.AddMinutes(15)
                });
            }

            bool isLocal = _mediaSigner?.IsLocalPlatformMedia(item.ContentUrl)
                ?? item.ContentUrl.StartsWith("/api/v1/files/download/", StringComparison.OrdinalIgnoreCase);
            string streamUrl = _mediaSigner != null
                ? _mediaSigner.SignMediaUrl(item.ContentUrl, userId)
                : item.ContentUrl;

            return Ok(new
            {
                streamUrl,
                isLocalHosted = isLocal,
                provider = isLocal ? "platform-local" : "external",
                itemType = item.Type,
                title = item.Title,
                durationSeconds = item.DurationSeconds,
                watermarkText = $"{identityLabel} · ID:{userId}",
                expiresAt = DateTime.UtcNow.AddMinutes(15)
            });
        }

        [HttpPatch("{courseId}")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> UpdateCourse(string courseId, [FromBody] object request)
        {
            var existing = await _courseService.GetCourseByIdAsync(courseId);
            if (existing == null) return NotFound(new { message = "Course not found" });
            if (!await CourseAuthorizationHelper.CanManageCourseAsync(existing, User, _scopeAuth, "settings")) return Forbid();

            var success = await _courseService.PatchCourseAsync(courseId, request, GetCurrentUserId(), GetCurrentUserRole());
            return success ? Ok(new { message = "Course updated" }) : BadRequest(new { message = "Invalid update payload or concurrent modification detected" });
        }

        [HttpDelete("{courseId}")]
        [Authorize(Roles = "Admin,SuperAdmin")]
        public async Task<IActionResult> DeleteCourse(string courseId)
        {
            var success = await _courseService.DeleteCourseAsync(courseId);
            return success ? Ok(new { message = "Course deleted" }) : NotFound();
        }

        [HttpPost("{courseId}/publish")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> PublishCourse(string courseId)
        {
            var existing = await _courseService.GetCourseByIdAsync(courseId);
            if (existing == null) return NotFound(new { message = "Course not found" });
            if (!await CourseAuthorizationHelper.CanManageCourseAsync(existing, User, _scopeAuth, "settings")) return Forbid();

            var success = await _courseService.ChangeCourseStatusAsync(courseId, CourseStatus.Published);
            return success ? Ok(new { message = "Course published" }) : NotFound(new { message = "Course not found" });
        }

        [HttpPost("{courseId}/unpublish")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> UnpublishCourse(string courseId)
        {
            var existing = await _courseService.GetCourseByIdAsync(courseId);
            if (existing == null) return NotFound(new { message = "Course not found" });
            if (!await CourseAuthorizationHelper.CanManageCourseAsync(existing, User, _scopeAuth, "settings")) return Forbid();

            var success = await _courseService.ChangeCourseStatusAsync(courseId, CourseStatus.Draft);
            return success ? Ok(new { message = "Course unpublished" }) : NotFound(new { message = "Course not found" });
        }

        // ==========================================
        // 2. DISCOVERY (Public)
        // ==========================================

        [HttpGet("featured")]
        public async Task<IActionResult> GetFeaturedCourses([FromQuery] int limit = 10)
        {
            var courses = await _courseService.GetFeaturedCoursesAsync(limit);
            return Ok(new { courses = await SanitizeCoursesForViewerAsync(courses) });
        }

        [HttpGet("popular")]
        public async Task<IActionResult> GetPopularCourses([FromQuery] int limit = 10)
        {
            var courses = await _courseService.GetPopularCoursesAsync(limit);
            return Ok(new { courses = await SanitizeCoursesForViewerAsync(courses) });
        }

        [HttpGet("recommended")]
        public async Task<IActionResult> GetRecommendedCourses([FromQuery] int limit = 10)
        {
            var userId = GetCurrentUserId();
            var enrolledIds = (!string.IsNullOrEmpty(userId) && _enrollmentLookup != null)
                ? await _enrollmentLookup.GetEnrolledCourseIdsAsync(userId)
                : new List<string>();

            var courses = await _courseService.GetRecommendedCoursesAsync(enrolledIds, limit);
            return Ok(new { courses = await SanitizeCoursesForViewerAsync(courses) });
        }

        [HttpGet("search")]
        public async Task<IActionResult> SearchCourses(
            [FromQuery] string? query = null,
            [FromQuery] CourseLevel? level = null,
            [FromQuery] int page = 1,
            [FromQuery] int pageSize = 20)
        {
            var (results, total) = await _courseService.SearchCoursesAsync(query, level, page, pageSize);
            return Ok(new
            {
                results = await SanitizeCoursesForViewerAsync(results),
                total,
                page = Math.Max(1, page),
                pageSize = Math.Clamp(pageSize, 1, 100),
                query
            });
        }

        // ==========================================
        // 3. STUDENT PORTAL
        // ==========================================

        [HttpGet("{courseId}/overview")]
        public async Task<IActionResult> GetCourseOverview(string courseId)
        {
            var course = await _courseService.GetCourseByIdAsync(courseId);
            if (course == null) return NotFound(new { message = "Course not found" });

            var userId = GetCurrentUserId();
            bool hasCourseAccess = await HasCourseAccessAsync(course, userId);
            if (course.Status != CourseStatus.Published && !hasCourseAccess)
                return NotFound(new { message = "Course not found" });

            var totalItems = course.Sections.Sum(s => s.Items.Count);
            var totalDurationSeconds = course.Sections.SelectMany(s => s.Items).Sum(i => i.DurationSeconds);
            CourseManagementService.NormalizeCourseHierarchy(course);

            return Ok(new
            {
                courseId = course.CourseId,
                title = course.Title,
                description = course.Description,
                thumbnailUrl = course.ThumbnailUrl,
                level = course.Level,
                status = course.Status,
                coursePrice = course.CoursePrice,
                discountCoursePrice = course.DiscountCoursePrice,
                enrollmentCount = course.EnrollmentCount,
                sectionCount = course.Sections.Count,
                totalItems = course.Sections.Sum(s => s.Items.Count),
                totalDurationSeconds = course.Sections.SelectMany(s => s.Items).Sum(i => i.DurationSeconds),
                syllabus = course.Sections.OrderBy(s => s.OrderIndex).Select(s => new
                {
                    s.Id,
                    s.Title,
                    s.OrderIndex,
                    itemCount = s.Items.Count,
                    chapters = s.Chapters.OrderBy(ch => ch.OrderIndex).Select(ch => new
                    {
                        ch.Id,
                        ch.Title,
                        ch.Description,
                        ch.OrderIndex,
                        contents = ch.Contents.OrderBy(i => i.OrderIndex).Select(i => new
                        {
                            i.Id,
                            i.Title,
                            i.Description,
                            i.Type,
                            i.ChapterId,
                            i.AssessmentId,
                            i.IsFreePreview,
                            i.DurationSeconds,
                            i.OrderIndex
                        })
                    }),
                    items = s.Items.OrderBy(i => i.OrderIndex).Select(i => new
                    {
                        i.Id,
                        i.Title,
                        i.Description,
                        i.Type,
                        i.ChapterId,
                        i.AssessmentId,
                        i.IsFreePreview,
                        i.DurationSeconds,
                        i.OrderIndex
                    })
                })
            });
        }

        [HttpGet("{courseId}/dashboard")]
        [Authorize]
        public async Task<IActionResult> GetStudentDashboard(string courseId)
        {
            var userId = GetCurrentUserId();
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var course = await _courseService.GetCourseByIdAsync(courseId);
            if (course == null) return NotFound(new { message = "Course not found" });

            bool isEnrolled = await HasCourseAccessAsync(course, userId);

            var orderedItems = course.Sections
                .OrderBy(s => s.OrderIndex)
                .SelectMany(s => s.Items.OrderBy(i => i.OrderIndex))
                .ToList();

            return Ok(new
            {
                courseId = course.CourseId,
                title = course.Title,
                hasAccess = isEnrolled,
                totalSections = course.Sections.Count,
                totalItems = orderedItems.Count,
                totalDurationSeconds = orderedItems.Sum(i => i.DurationSeconds),
                nextItem = orderedItems.FirstOrDefault()?.Title
            });
        }

        [HttpGet("{courseId}/access")]
        [Authorize]
        public async Task<IActionResult> CheckCourseAccess(string courseId)
        {
            var userId = GetCurrentUserId();
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var course = await _courseService.GetCourseByIdAsync(courseId);
            if (course == null) return NotFound(new { message = "Course not found" });

            var role = GetCurrentUserRole();
            bool hasAccess = await HasCourseAccessAsync(course, userId);

            return Ok(new { hasAccess, role = role ?? "Student" });
        }

        // ==========================================
        // 4. ADMIN & ANALYTICS
        // ==========================================

        [HttpGet("{courseId}/stats")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> GetCourseStats(string courseId)
        {
            var course = await _courseService.GetCourseByIdAsync(courseId);
            if (course == null) return NotFound(new { message = "Course not found" });
            if (!await CourseAuthorizationHelper.CanManageCourseAsync(course, User, _scopeAuth)) return Forbid();

            var effectivePrice = course.GetEffectivePrice();

            return Ok(new
            {
                courseId = course.CourseId,
                title = course.Title,
                status = course.Status.ToString(),
                enrolledStudents = course.EnrollmentCount,
                effectivePrice,
                estimatedRevenue = course.EnrollmentCount * effectivePrice,
                sectionCount = course.Sections.Count,
                totalItems = course.Sections.Sum(s => s.Items.Count)
            });
        }

        // ==========================================
        // 5. COURSE PRACTICE TESTS (Topic / Subject Auto-Generated from Question Bank)
        // ==========================================

        [HttpPut("{courseId}/question-scope")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> UpdateCourseQuestionScope(
            string courseId,
            [FromBody] UpdateCourseQuestionScopeRequest request,
            CancellationToken ct)
        {
            var existing = await _courseService.GetCourseByIdAsync(courseId);
            if (existing == null) return NotFound(new { message = "Course not found." });
            if (!await CourseAuthorizationHelper.CanManageCourseAsync(existing, User, _scopeAuth, "settings", ct))
                return Forbid();

            var updated = await _courseService.UpdateCourseQuestionScopeAsync(
                existing.CourseId,
                request?.CategoryIds,
                request?.SubjectIds,
                ct);
            return updated
                ? Ok(new { message = "Course practice question scope updated." })
                : NotFound(new { message = "Course not found." });
        }

        [HttpGet("{courseId}/practice/catalog")]
        [Authorize]
        public async Task<IActionResult> GetPracticeCatalog(string courseId, CancellationToken ct)
        {
            var userId = GetCurrentUserId();
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var course = await _courseService.GetCourseByIdAsync(courseId);
            if (course == null) return NotFound(new { message = "Course not found." });
            if (!await HasCourseAccessAsync(course, userId)) return Forbid();

            var catalog = await _courseService.GetPracticeBankCatalogAsync(course, ct);
            return Ok(catalog);
        }

        [HttpPost("{courseId}/practice/start")]
        [Authorize]
        public async Task<IActionResult> StartPracticeTest(
            string courseId,
            [FromBody] StartCoursePracticeRequest? request,
            CancellationToken ct)
        {
            var userId = GetCurrentUserId();
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var course = await _courseService.GetCourseByIdAsync(courseId);
            if (course == null) return NotFound(new { message = "Course not found." });
            if (!await HasCourseAccessAsync(course, userId)) return Forbid();

            var (success, message, session) = await _courseService.StartCoursePracticeTestAsync(
                course.CourseId,
                userId,
                request ?? new StartCoursePracticeRequest(),
                ct);
            if (!success || session == null) return BadRequest(new { message });

            return Ok(new { message, session });
        }

        [HttpGet("{courseId}/practice/history")]
        [Authorize]
        public async Task<IActionResult> GetPracticeHistory(string courseId, CancellationToken ct)
        {
            var userId = GetCurrentUserId();
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var course = await _courseService.GetCourseByIdAsync(courseId);
            if (course == null) return NotFound(new { message = "Course not found." });
            if (!await HasCourseAccessAsync(course, userId)) return Forbid();

            return Ok(await _courseService.GetUserCoursePracticeHistoryAsync(course.CourseId, userId, ct));
        }

        [HttpGet("{courseId}/practice/{sessionId}")]
        [Authorize]
        public async Task<IActionResult> GetPracticeSession(string courseId, string sessionId, CancellationToken ct)
        {
            var userId = GetCurrentUserId();
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var course = await _courseService.GetCourseByIdAsync(courseId);
            if (course == null) return NotFound(new { message = "Course not found." });
            if (!await HasCourseAccessAsync(course, userId)) return Forbid();

            var session = await _courseService.GetCoursePracticeSessionAsync(course.CourseId, sessionId, userId, ct);
            return session != null ? Ok(session) : NotFound(new { message = "Practice test session not found." });
        }

        [HttpPost("{courseId}/practice/{sessionId}/submit")]
        [Authorize]
        public async Task<IActionResult> SubmitPracticeTest(
            string courseId,
            string sessionId,
            [FromBody] SubmitCoursePracticeRequest request,
            CancellationToken ct)
        {
            var userId = GetCurrentUserId();
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var course = await _courseService.GetCourseByIdAsync(courseId);
            if (course == null) return NotFound(new { message = "Course not found." });
            if (!await HasCourseAccessAsync(course, userId)) return Forbid();

            var (found, forbidden, graded) = await _courseService.SubmitCoursePracticeTestAsync(
                course.CourseId,
                sessionId,
                userId,
                request ?? new SubmitCoursePracticeRequest(),
                ct);

            if (!found) return NotFound(new { message = "Practice test session not found." });
            if (forbidden) return Forbid();

            return Ok(new { message = "Practice test submitted.", session = graded });
        }
    }
}
