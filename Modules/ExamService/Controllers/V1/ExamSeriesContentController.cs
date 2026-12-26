using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Security;
using ExamService.Domain;
using ExamService.Models;
using ExamService.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace ExamService.Controllers.V1;

[ApiVersion("1.0")]
[ApiController]
[Route("api/v{version:apiVersion}/exam-series")]
public class ExamSeriesContentController : ControllerBase
{
    private readonly ExamSeriesManagementService _seriesService;
    private readonly ExamManagementService _examService;
    private readonly IExamSeriesAccessAndContentPort? _seriesPort;
    private readonly IStudyActivityRecorderPort? _studyRecorder;
    private readonly IStaffScopeAuthorizationPort? _scopeAuth;

    public ExamSeriesContentController(
        ExamSeriesManagementService seriesService,
        ExamManagementService examService,
        IExamSeriesAccessAndContentPort? seriesPort = null,
        IStudyActivityRecorderPort? studyRecorder = null,
        IStaffScopeAuthorizationPort? scopeAuth = null)
    {
        _seriesService = seriesService;
        _examService = examService;
        _seriesPort = seriesPort;
        _studyRecorder = studyRecorder;
        _scopeAuth = scopeAuth;
    }

    private string? GetUserId() => ExamAuthorizationHelper.GetUserId(User);
    private string? GetUserRole() => ExamAuthorizationHelper.GetUserRole(User);
    private bool IsStaff() => ExamAuthorizationHelper.IsStaff(User);

    private async Task<(ExamSeries? Series, IActionResult? Error)> LoadManagedSeriesAsync(
        string seriesId,
        string? requiredPermission = null,
        CancellationToken ct = default)
    {
        var series = await _seriesService.GetSeriesByIdAsync(seriesId);
        if (series == null) return (null, NotFound(new { success = false, message = "Exam Series not found." }));
        var userId = GetUserId();
        var role = GetUserRole();
        if (ExamAuthorizationHelper.CanManage(User, series.CreatedBy))
            return (series, null);

        if (_scopeAuth != null && await _scopeAuth.CanManageSeriesAsync(series.SeriesId, userId, role, requiredPermission, ct))
            return (series, null);

        return (null, Forbid());
    }

    [HttpPost("{seriesId}/exams")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> CreateExamInsideSeries(string seriesId, [FromBody] CreateExamRequest request, CancellationToken ct)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var (series, err) = await LoadManagedSeriesAsync(seriesId, "exams", ct);
        if (err != null) return err;
        if (series!.IsArchived)
            return BadRequest(new { success = false, message = "Cannot create exams inside an archived Exam Series." });

        // Force strict containment inside this series only
        request.ExamSeriesId = series.SeriesId;
        request.CourseId = string.Empty;

        var (valid, validationErr) = ExamDomainRules.ValidateScheduleAndScoring(
            request.ScheduledStartTime,
            request.ScheduledEndTime,
            request.TotalMarks,
            request.PassingMarks,
            request.Sections,
            request.DefaultMarksPerQuestion,
            request.DefaultNegativeMarksPerQuestion);
        if (!valid)
            return BadRequest(new { success = false, message = validationErr });

        var exam = await _examService.CreateExamAsync(request, GetUserId()!);
        if (_seriesPort != null)
            await _seriesPort.SyncSeriesCatalogSqlAsync(series);

        return CreatedAtAction(
            nameof(ExamsController.GetExamById),
            "Exams",
            new { examId = exam.ExamId },
            new { success = true, message = "Exam created inside Exam Series.", exam = ExamManagementService.ToExamDto(exam) });
    }

    [HttpPost("{seriesId}/exams/auto-create")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> AutoCreateExamInsideSeries(string seriesId, [FromBody] AutoCreateExamRequest request, CancellationToken ct)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var (series, err) = await LoadManagedSeriesAsync(seriesId, "exams", ct);
        if (err != null) return err;
        if (series!.IsArchived)
            return BadRequest(new { success = false, message = "Cannot create exams inside an archived Exam Series." });

        request.ExamSeriesId = series.SeriesId;
        request.CourseId = string.Empty;

        var (success, message, exam, generation) = await _examService.AutoCreateExamAsync(request, GetUserId() ?? "SYSTEM");
        if (!success || exam == null)
            return BadRequest(new { success = false, message, generation });

        if (_seriesPort != null)
            await _seriesPort.SyncSeriesCatalogSqlAsync(series);

        return Ok(new
        {
            success = true,
            message,
            exam = ExamManagementService.ToExamDto(exam),
            generation
        });
    }

    [HttpPost("{seriesId}/archive")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> ArchiveSeries(string seriesId, CancellationToken ct)
    {
        var (_, err) = await LoadManagedSeriesAsync(seriesId, "settings", ct);
        if (err != null) return err;

        var (success, message) = await _seriesService.SetArchivedStatusAsync(seriesId, true, ct);
        return success ? Ok(new { success = true, message }) : NotFound(new { success = false, message });
    }

    [HttpPost("{seriesId}/restore")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> RestoreSeries(string seriesId, CancellationToken ct)
    {
        var (_, err) = await LoadManagedSeriesAsync(seriesId, "settings", ct);
        if (err != null) return err;

        var (success, message) = await _seriesService.SetArchivedStatusAsync(seriesId, false, ct);
        return success ? Ok(new { success = true, message }) : NotFound(new { success = false, message });
    }

    [HttpPut("{seriesId}/rules")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> UpdateSeriesRules(
        string seriesId,
        [FromBody] UpdateSeriesRulesRequest request,
        CancellationToken ct)
    {
        var (_, err) = await LoadManagedSeriesAsync(seriesId, "settings", ct);
        if (err != null) return err;

        var (success, message, updated) = await _seriesService.UpdateSeriesRulesAsync(seriesId, request, ct);
        return success ? Ok(new { success = true, message, data = updated }) : BadRequest(new { success = false, message });
    }

    [HttpGet("{seriesId}/materials")]
    [AllowAnonymous]
    public async Task<IActionResult> GetSeriesMaterials(string seriesId, CancellationToken ct)
    {
        var series = await _seriesService.GetSeriesByIdAsync(seriesId);
        if (series == null) return NotFound(new { success = false, message = "Exam Series not found." });

        var userId = GetUserId();
        var role = GetUserRole();
        var staff = IsStaff();
        var hasAccess = await _seriesService.UserCanAccessSeriesContentAsync(series, userId, staff, ct);

        if (!series.IsPublished && (!staff || !await _seriesService.CanUserManageSeriesAsync(series, userId, role, null, ct)))
            return Forbid();

        var materials = (series.Materials ?? new List<ExamSeriesMaterial>())
            .OrderBy(m => m.OrderIndex)
            .ThenBy(m => m.CreatedAt)
            .Select(m => new
            {
                m.Id,
                m.Title,
                m.Description,
                m.Type,
                m.DurationSeconds,
                m.OrderIndex,
                m.SectionId,
                m.IsFreePreview,
                m.CreatedAt,
                isLocked = !hasAccess && !m.IsFreePreview,
                contentHtml = (hasAccess || m.IsFreePreview) ? m.ContentHtml : string.Empty,
                hasResourceUrl = !string.IsNullOrWhiteSpace(m.ContentUrl)
            })
            .ToList();

        return Ok(new { success = true, hasAccess, materials });
    }

    [HttpGet("{seriesId}/tree")]
    [AllowAnonymous]
    public async Task<IActionResult> GetSeriesTree(string seriesId, CancellationToken ct)
    {
        var series = await _seriesService.GetSeriesByIdAsync(seriesId);
        if (series == null) return NotFound(new { success = false, message = "Exam Series not found." });

        var userId = GetUserId();
        var role = GetUserRole();
        var staff = IsStaff();
        var hasAccess = await _seriesService.UserCanAccessSeriesContentAsync(series, userId, staff, ct);

        if (!series.IsPublished && (!staff || !await _seriesService.CanUserManageSeriesAsync(series, userId, role, null, ct)))
            return Forbid();

        var rawExams = await _seriesService.GetSeriesExamsScopedAsync(series, ct);
        bool canManageSeriesExams = staff && await _seriesService.CanUserManageSeriesAsync(series, userId, role, "exams", ct);
        var examDtos = staff
            ? rawExams
                .Where(e => e.Status != ExamStatus.Draft || ExamAuthorizationHelper.CanManage(User, e.CreatedBy) || canManageSeriesExams)
                .Select(ExamManagementService.ToExamDto)
                .Cast<object>()
                .ToList()
            : rawExams
                .Where(e => ExamAuthorizationHelper.CanStudentView(e, userId))
                .Select(ExamAuthorizationHelper.ToStudentSafeExam)
                .ToList();

        var tree = await _seriesService.GetSeriesTreeAsync(series, examDtos, userId, staff, hasAccess, ct);
        return Ok(new { success = true, data = tree });
    }

    [HttpPost("{seriesId}/sections")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> CreateSeriesSection(
        string seriesId,
        [FromBody] CreateSeriesSectionRequest request,
        CancellationToken ct)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var (_, err) = await LoadManagedSeriesAsync(seriesId, "exams", ct);
        if (err != null) return err;

        var (ok, message, section) = await _seriesService.CreateSeriesSectionAsync(seriesId, request, ct);
        return ok ? Ok(new { success = true, message, section }) : BadRequest(new { success = false, message });
    }

    [HttpPut("{seriesId}/sections/{sectionId}")]
    [HttpPatch("{seriesId}/sections/{sectionId}")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> UpdateSeriesSection(
        string seriesId,
        string sectionId,
        [FromBody] UpdateSeriesSectionRequest request,
        CancellationToken ct)
    {
        var (_, err) = await LoadManagedSeriesAsync(seriesId, "exams", ct);
        if (err != null) return err;

        var (ok, message, section) = await _seriesService.UpdateSeriesSectionAsync(seriesId, sectionId, request, ct);
        return ok ? Ok(new { success = true, message, section }) : BadRequest(new { success = false, message });
    }

    [HttpDelete("{seriesId}/sections/{sectionId}")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> DeleteSeriesSection(string seriesId, string sectionId, CancellationToken ct)
    {
        var (_, err) = await LoadManagedSeriesAsync(seriesId, "exams", ct);
        if (err != null) return err;

        var (ok, message) = await _seriesService.DeleteSeriesSectionAsync(seriesId, sectionId, ct);
        return ok ? Ok(new { success = true, message }) : NotFound(new { success = false, message });
    }

    [HttpPut("{seriesId}/exams/{examId}/section")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> AssignExamSection(
        string seriesId,
        string examId,
        [FromBody] AssignSeriesExamSectionRequest request,
        CancellationToken ct)
    {
        var (_, err) = await LoadManagedSeriesAsync(seriesId, "exams", ct);
        if (err != null) return err;

        var (ok, message) = await _seriesService.AssignExamToSeriesSectionAsync(seriesId, examId, request?.SectionId, ct);
        return ok ? Ok(new { success = true, message }) : BadRequest(new { success = false, message });
    }

    [HttpPut("{seriesId}/exams/{examId}/free-preview")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> SetExamFreePreview(
        string seriesId,
        string examId,
        [FromBody] SetSeriesExamFreePreviewRequest request,
        CancellationToken ct)
    {
        var (_, err) = await LoadManagedSeriesAsync(seriesId, "exams", ct);
        if (err != null) return err;

        var (ok, message, isFreePreview) = await _seriesService.SetExamFreePreviewInSeriesAsync(
            seriesId, examId, request?.IsFreePreview ?? false, ct);
        if (ok)
            await _examService.InvalidateExamCacheAsync(examId);
        return ok
            ? Ok(new { success = true, message, isFreePreview })
            : BadRequest(new { success = false, message });
    }

    [HttpPost("{seriesId}/materials")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> AddMaterial(
        string seriesId,
        [FromBody] AddExamSeriesMaterialRequest request,
        CancellationToken ct)
    {
        var (_, err) = await LoadManagedSeriesAsync(seriesId, "materials", ct);
        if (err != null) return err;

        var (success, message, mat) = await _seriesService.AddMaterialAsync(seriesId, request, ct);
        return success ? Ok(new { success = true, message, material = mat }) : BadRequest(new { success = false, message });
    }

    [HttpPut("{seriesId}/materials/{materialId}")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> UpdateMaterial(
        string seriesId,
        string materialId,
        [FromBody] UpdateExamSeriesMaterialRequest request,
        CancellationToken ct)
    {
        var (_, err) = await LoadManagedSeriesAsync(seriesId, "materials", ct);
        if (err != null) return err;

        var (success, message, mat) = await _seriesService.UpdateMaterialAsync(seriesId, materialId, request, ct);
        return success ? Ok(new { success = true, message, material = mat }) : BadRequest(new { success = false, message });
    }

    [HttpDelete("{seriesId}/materials/{materialId}")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> DeleteMaterial(string seriesId, string materialId, CancellationToken ct)
    {
        var (_, err) = await LoadManagedSeriesAsync(seriesId, "materials", ct);
        if (err != null) return err;

        var (success, message) = await _seriesService.DeleteMaterialAsync(seriesId, materialId, ct);
        return success ? Ok(new { success = true, message }) : NotFound(new { success = false, message });
    }

    [HttpPost("{seriesId}/materials/{materialId}/media-access")]
    [Authorize]
    public async Task<IActionResult> GetMaterialMediaAccess(string seriesId, string materialId, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var series = await _seriesService.GetSeriesByIdAsync(seriesId);
        if (series == null) return NotFound(new { message = "Exam Series not found." });

        var mat = (series.Materials ?? new List<ExamSeriesMaterial>()).FirstOrDefault(m => m.Id == materialId);
        if (mat == null) return NotFound(new { message = "Material not found." });

        var hasAccess = await _seriesService.UserCanAccessSeriesContentAsync(series, userId, IsStaff(), ct)
                        || (series.IsPublished && mat.IsFreePreview);
        if (!hasAccess)
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Enroll in this Exam Series to access this material." });

        if (_studyRecorder != null && !IsStaff())
        {
            await _studyRecorder.RecordPlatformActivityAsync(new RecordPlatformActivityCommand(
                UserId: userId,
                EventType: string.Equals(mat.Type, "Video", StringComparison.OrdinalIgnoreCase) ? "VideoWatched" : "MaterialAccessed",
                SourceModule: "ExamService",
                SourceEntityId: mat.Id,
                SeriesId: series.SeriesId,
                DurationSeconds: Math.Min(600, Math.Max(60, mat.DurationSeconds)),
                DedupeKey: $"series_mat:{userId}:{series.SeriesId}:{mat.Id}:{DateTime.UtcNow:yyyyMMddHH}"), ct);
        }

        var identityLabel = User.FindFirst(ClaimTypes.Email)?.Value
            ?? User.FindFirst(ClaimTypes.Name)?.Value
            ?? userId;

        if (string.Equals(mat.Type, "Note", StringComparison.OrdinalIgnoreCase))
        {
            return Ok(new
            {
                materialType = mat.Type,
                title = mat.Title,
                contentHtml = mat.ContentHtml,
                streamUrl = string.IsNullOrWhiteSpace(mat.ContentUrl) ? null : (_seriesPort?.SignMediaUrl(mat.ContentUrl, userId) ?? mat.ContentUrl),
                watermarkText = $"{identityLabel} · ID:{userId}"
            });
        }

        if (string.IsNullOrWhiteSpace(mat.ContentUrl))
            return NotFound(new { message = "No media resource attached to this material." });

        if (string.Equals(mat.Type, "Video", StringComparison.OrdinalIgnoreCase))
        {
            if (!YouTubeUrlHelper.TryBuildEmbedUrl(mat.ContentUrl, out var embedUrl))
                return BadRequest(new { message = "Video materials must use a valid YouTube URL." });

            return Ok(new
            {
                streamUrl = embedUrl,
                isLocalHosted = false,
                provider = "youtube",
                materialType = mat.Type,
                title = mat.Title,
                durationSeconds = mat.DurationSeconds,
                watermarkText = $"{identityLabel} · ID:{userId}",
                expiresAt = DateTime.UtcNow.AddMinutes(15)
            });
        }

        bool isLocal = _seriesPort?.IsLocalPlatformMedia(mat.ContentUrl)
            ?? mat.ContentUrl.StartsWith("/api/v1/files/download/", StringComparison.OrdinalIgnoreCase);
        var streamUrl = _seriesPort != null
            ? _seriesPort.SignMediaUrl(mat.ContentUrl, userId)
            : mat.ContentUrl;

        return Ok(new
        {
            streamUrl,
            isLocalHosted = isLocal,
            provider = isLocal ? "platform" : "external",
            materialType = mat.Type,
            title = mat.Title,
            watermarkText = $"{identityLabel} · ID:{userId}",
            expiresAt = DateTime.UtcNow.AddMinutes(15)
        });
    }

    [HttpGet("{seriesId}/analytics")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> GetSeriesAnalytics(string seriesId, CancellationToken ct)
    {
        var (series, err) = await LoadManagedSeriesAsync(seriesId, null, ct);
        if (err != null) return err;

        var analytics = await _seriesService.GetSeriesAnalyticsAsync(series!, ct);
        return Ok(new { success = true, analytics });
    }

    [HttpGet("{seriesId}/practice/catalog")]
    [Authorize]
    public async Task<IActionResult> GetSeriesPracticeCatalog(string seriesId, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var series = await _seriesService.GetSeriesByIdAsync(seriesId);
        if (series == null) return NotFound(new { message = "Exam Series not found." });
        if (!await _seriesService.UserCanAccessSeriesContentAsync(series, userId, IsStaff(), ct))
            return Forbid();

        return Ok(await _seriesService.GetPracticeCatalogAsync(series, ct));
    }

    [HttpPost("{seriesId}/practice/start")]
    [Authorize]
    public async Task<IActionResult> StartSeriesPractice(
        string seriesId,
        [FromBody] StartSeriesPracticeRequest? request,
        CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var series = await _seriesService.GetSeriesByIdAsync(seriesId);
        if (series == null) return NotFound(new { message = "Exam Series not found." });
        if (!await _seriesService.UserCanAccessSeriesContentAsync(series, userId, IsStaff(), ct))
            return Forbid();

        var (success, message, session) = await _seriesService.StartSeriesPracticeTestAsync(
            series.SeriesId,
            userId,
            request ?? new StartSeriesPracticeRequest(),
            ct);
        if (!success || session == null) return BadRequest(new { message });

        return Ok(new { message, session });
    }

    [HttpGet("{seriesId}/practice/history")]
    [Authorize]
    public async Task<IActionResult> GetSeriesPracticeHistory(string seriesId, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var series = await _seriesService.GetSeriesByIdAsync(seriesId);
        if (series == null) return NotFound(new { message = "Exam Series not found." });
        if (!await _seriesService.UserCanAccessSeriesContentAsync(series, userId, IsStaff(), ct))
            return Forbid();

        return Ok(await _seriesService.GetUserSeriesPracticeHistoryAsync(series.SeriesId, userId, ct));
    }

    [HttpGet("{seriesId}/practice/{sessionId}")]
    [Authorize]
    public async Task<IActionResult> GetSeriesPracticeSession(string seriesId, string sessionId, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var series = await _seriesService.GetSeriesByIdAsync(seriesId);
        if (series == null) return NotFound(new { message = "Exam Series not found." });
        if (!await _seriesService.UserCanAccessSeriesContentAsync(series, userId, IsStaff(), ct))
            return Forbid();

        var session = await _seriesService.GetSeriesPracticeSessionAsync(series.SeriesId, sessionId, userId, ct);
        return session != null ? Ok(session) : NotFound(new { message = "Practice test session not found." });
    }

    [HttpPost("{seriesId}/practice/{sessionId}/submit")]
    [Authorize]
    public async Task<IActionResult> SubmitSeriesPractice(
        string seriesId,
        string sessionId,
        [FromBody] SubmitSeriesPracticeRequest? request,
        CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var series = await _seriesService.GetSeriesByIdAsync(seriesId);
        if (series == null) return NotFound(new { message = "Exam Series not found." });
        if (!await _seriesService.UserCanAccessSeriesContentAsync(series, userId, IsStaff(), ct))
            return Forbid();

        var (found, forbidden, graded) = await _seriesService.SubmitSeriesPracticeTestAsync(
            series.SeriesId,
            sessionId,
            userId,
            request ?? new SubmitSeriesPracticeRequest(),
            ct);

        if (!found) return NotFound(new { message = "Practice test session not found." });
        if (forbidden) return Forbid();
        return Ok(new { message = "Practice test submitted.", session = graded });
    }
}
