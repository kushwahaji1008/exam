using System.Text.Json;
using ExamService.Domain;
using ExamService.Models;
using ExamService.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace ExamService.Controllers.V1
{
    [ApiVersion("1.0")]
    [ApiController]
    [Route("api/v{version:apiVersion}/exams")]
    public class ExamsController : ControllerBase
    {
        private readonly ExamManagementService _examService;
        private readonly ILogger<ExamsController> _logger;

        public ExamsController(ExamManagementService examService, ILogger<ExamsController> logger)
        {
            _examService = examService;
            _logger = logger;
        }

        private string? GetCurrentUserId() => ExamAuthorizationHelper.GetUserId(User);
        private string? GetCurrentUserRole() => ExamAuthorizationHelper.GetUserRole(User);
        private bool IsStaff() => ExamAuthorizationHelper.IsStaff(User);

        private async Task<(Exam? Exam, IActionResult? Error)> LoadOwnedExamOrErrorAsync(string examId)
        {
            var exam = await _examService.GetExamByIdAsync(examId);
            if (exam == null) return (null, NotFound(new { message = "Exam not found" }));
            if (!ExamAuthorizationHelper.CanManage(User, exam.CreatedBy)) return (null, Forbid());
            return (exam, null);
        }

        // ==========================================
        // CORE CRUD
        // ==========================================

        [HttpGet]
        [Authorize]
        public async Task<IActionResult> GetAllExams()
        {
            var exams = await _examService.GetAllExamsAsync(GetCurrentUserId(), GetCurrentUserRole());
            return Ok(exams.Select(ExamManagementService.ToExamDto));
        }

        [HttpPost]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> CreateExam([FromBody] CreateExamRequest request)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);
            var (valid, err) = ExamDomainRules.ValidateScheduleAndScoring(
                request.ScheduledStartTime,
                request.ScheduledEndTime,
                request.TotalMarks,
                request.PassingMarks,
                request.Sections,
                request.DefaultMarksPerQuestion,
                request.DefaultNegativeMarksPerQuestion);
            if (!valid) return BadRequest(new { message = err });

            try
            {
                var exam = await _examService.CreateExamAsync(request, GetCurrentUserId() ?? "SYSTEM");
                return Ok(new { message = "Exam created", exam = ExamManagementService.ToExamDto(exam) });
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
        }

        [HttpGet("{examId}")]
        [Authorize]
        public async Task<IActionResult> GetExamById(string examId)
        {
            var exam = await _examService.GetExamByIdAsync(examId);
            if (exam == null) return NotFound();

            if (!IsStaff())
            {
                if (!ExamAuthorizationHelper.CanStudentView(exam, GetCurrentUserId()))
                    return Forbid();

                // Strip candidate PII, AnswerKey, and questionIds arrays for non-staff callers
                return Ok(ExamAuthorizationHelper.ToStudentSafeExam(exam));
            }

            if (exam.Status == ExamStatus.Draft && !ExamAuthorizationHelper.CanManage(User, exam.CreatedBy))
                return Forbid();

            return Ok(exam);
        }

        [HttpPut("{examId}")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> UpdateExam(string examId, [FromBody] Exam updatedExam)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);
            var (_, authError) = await LoadOwnedExamOrErrorAsync(examId);
            if (authError != null) return authError;

            var (valid, err) = ExamDomainRules.ValidateScheduleAndScoring(
                updatedExam.ScheduledStartTime,
                updatedExam.ScheduledEndTime,
                updatedExam.TotalMarks,
                updatedExam.PassingMarks,
                updatedExam.Sections,
                updatedExam.DefaultMarksPerQuestion,
                updatedExam.DefaultNegativeMarksPerQuestion);
            if (!valid) return BadRequest(new { message = err });

            var success = await _examService.UpdateExamAsync(examId, updatedExam);
            return success ? Ok(new { message = "Exam updated" }) : NotFound(new { message = "Exam not found" });
        }

        [HttpPatch("{examId}")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> PatchExam(string examId, [FromBody] object patchData)
        {
            var (_, authError) = await LoadOwnedExamOrErrorAsync(examId);
            if (authError != null) return authError;

            var success = await _examService.PatchExamAsync(examId, patchData);
            return success ? Ok(new { message = "Exam patched" }) : NotFound(new { message = "Exam not found or invalid patch payload" });
        }

        [HttpDelete("{examId}")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> DeleteExam(string examId)
        {
            var (_, authError) = await LoadOwnedExamOrErrorAsync(examId);
            if (authError != null) return authError;

            var success = await _examService.DeleteExamAsync(examId);
            return success ? Ok(new { message = "Exam deleted" }) : NotFound();
        }

        // ==========================================
        // LIFECYCLE MANAGEMENT
        // ==========================================

        [HttpPost("{examId}/publish")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> PublishExam(string examId)
        {
            var (_, authError) = await LoadOwnedExamOrErrorAsync(examId);
            if (authError != null) return authError;

            var success = await _examService.ChangeExamStatusAsync(examId, ExamStatus.Published);
            return success ? Ok(new { message = "Exam published" }) : NotFound(new { message = "Exam not found" });
        }

        [HttpPost("{examId}/unpublish")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> UnpublishExam(string examId)
        {
            var (_, authError) = await LoadOwnedExamOrErrorAsync(examId);
            if (authError != null) return authError;

            var success = await _examService.ChangeExamStatusAsync(examId, ExamStatus.Draft);
            return success ? Ok(new { message = "Exam unpublished" }) : NotFound(new { message = "Exam not found" });
        }

        [HttpPost("{examId}/activate")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> ActivateExam(string examId)
        {
            var (_, authError) = await LoadOwnedExamOrErrorAsync(examId);
            if (authError != null) return authError;

            var success = await _examService.ActivateExamAsync(examId);
            return success ? Ok(new { message = "Exam activated" }) : NotFound(new { message = "Exam not found" });
        }

        [HttpPost("{examId}/deactivate")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> DeactivateExam(string examId)
        {
            var (_, authError) = await LoadOwnedExamOrErrorAsync(examId);
            if (authError != null) return authError;

            var success = await _examService.ChangeExamStatusAsync(examId, ExamStatus.Published);
            return success ? Ok(new { message = "Exam deactivated" }) : NotFound(new { message = "Exam not found" });
        }

        [HttpPost("{examId}/archive")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> ArchiveExam(string examId)
        {
            var (_, authError) = await LoadOwnedExamOrErrorAsync(examId);
            if (authError != null) return authError;

            var success = await _examService.ChangeExamStatusAsync(examId, ExamStatus.Archived);
            return success ? Ok(new { message = "Exam archived" }) : NotFound(new { message = "Exam not found" });
        }

        [HttpPost("{examId}/restore")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> RestoreExam(string examId)
        {
            var (_, authError) = await LoadOwnedExamOrErrorAsync(examId);
            if (authError != null) return authError;

            var success = await _examService.ChangeExamStatusAsync(examId, ExamStatus.Draft);
            return success ? Ok(new { message = "Exam restored" }) : NotFound(new { message = "Exam not found" });
        }

        [HttpPost("{examId}/duplicate")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> DuplicateExam(string examId)
        {
            var (_, authError) = await LoadOwnedExamOrErrorAsync(examId);
            if (authError != null) return authError;

            var newExamId = await _examService.CloneExamAsync(examId, GetCurrentUserId()!);
            return newExamId != null ? Ok(new { message = "Exam duplicated", newExamId }) : NotFound(new { message = "Exam not found" });
        }

        [HttpPost("{examId}/clone")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> CloneExam(string examId)
        {
            var (_, authError) = await LoadOwnedExamOrErrorAsync(examId);
            if (authError != null) return authError;

            var newExamId = await _examService.CloneExamAsync(examId, GetCurrentUserId()!);
            return newExamId != null ? Ok(new { message = "Exam cloned", newExamId }) : NotFound(new { message = "Exam not found" });
        }

        // ==========================================
        // CONFIGURATION
        // ==========================================

        [HttpGet("{examId}/settings")]
        [Authorize]
        public async Task<IActionResult> GetExamSettings(string examId)
        {
            var exam = await _examService.GetExamByIdAsync(examId);
            if (exam == null) return NotFound();
            if (!IsStaff() && !ExamAuthorizationHelper.CanStudentView(exam, GetCurrentUserId())) return Forbid();
            if (IsStaff() && exam.Status == ExamStatus.Draft && !ExamAuthorizationHelper.CanManage(User, exam.CreatedBy)) return Forbid();
            return Ok(new { settings = exam.Settings });
        }

        [HttpPut("{examId}/settings")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> UpdateExamSettings(string examId, [FromBody] ExamSettings settings)
        {
            var (_, authError) = await LoadOwnedExamOrErrorAsync(examId);
            if (authError != null) return authError;

            var success = await _examService.UpdateExamSettingsAsync(examId, settings);
            return success ? Ok(new { message = "Settings updated" }) : NotFound(new { message = "Exam not found" });
        }

        [HttpGet("{examId}/schedule")]
        [Authorize]
        public async Task<IActionResult> GetExamSchedule(string examId)
        {
            var exam = await _examService.GetExamByIdAsync(examId);
            if (exam == null) return NotFound();
            if (!IsStaff() && !ExamAuthorizationHelper.CanStudentView(exam, GetCurrentUserId())) return Forbid();
            if (IsStaff() && exam.Status == ExamStatus.Draft && !ExamAuthorizationHelper.CanManage(User, exam.CreatedBy)) return Forbid();

            return Ok(new
            {
                schedule = new
                {
                    startTime = exam.ScheduledStartTime,
                    endTime = exam.ScheduledEndTime,
                    durationMinutes = exam.DurationMinutes
                }
            });
        }

        [HttpPut("{examId}/schedule")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> UpdateExamSchedule(string examId, [FromBody] ScheduleRequest request)
        {
            if (request.EndTime.HasValue && request.EndTime.Value < request.StartTime)
                return BadRequest(new { message = "Scheduled end time must be after scheduled start time." });

            var (_, authError) = await LoadOwnedExamOrErrorAsync(examId);
            if (authError != null) return authError;

            var success = await _examService.UpdateExamScheduleAsync(examId, request);
            return success ? Ok(new { message = "Schedule updated" }) : NotFound(new { message = "Exam not found" });
        }

        [HttpGet("{examId}/instructions")]
        [Authorize]
        public async Task<IActionResult> GetExamInstructions(string examId)
        {
            var exam = await _examService.GetExamByIdAsync(examId);
            if (exam == null) return NotFound();
            if (!IsStaff() && !ExamAuthorizationHelper.CanStudentView(exam, GetCurrentUserId())) return Forbid();
            if (IsStaff() && exam.Status == ExamStatus.Draft && !ExamAuthorizationHelper.CanManage(User, exam.CreatedBy)) return Forbid();
            return Ok(new { instructions = exam.InstructionsHtml ?? string.Empty });
        }

        [HttpPut("{examId}/instructions")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> UpdateExamInstructions(string examId, [FromBody] JsonElement request)
        {
            var (_, authError) = await LoadOwnedExamOrErrorAsync(examId);
            if (authError != null) return authError;

            string instructionsHtml = string.Empty;
            if (request.ValueKind == JsonValueKind.Object)
            {
                if (request.TryGetProperty("instructionsHtml", out var h)) instructionsHtml = h.GetString() ?? string.Empty;
                else if (request.TryGetProperty("instructions", out var i)) instructionsHtml = i.GetString() ?? string.Empty;
                else if (request.TryGetProperty("InstructionsHtml", out var p)) instructionsHtml = p.GetString() ?? string.Empty;
            }

            var success = await _examService.UpdateExamInstructionsAsync(examId, instructionsHtml);
            return success ? Ok(new { message = "Instructions updated" }) : NotFound(new { message = "Exam not found" });
        }

        [HttpGet("{examId}/grading")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> GetExamGrading(string examId)
        {
            var (exam, authError) = await LoadOwnedExamOrErrorAsync(examId);
            if (authError != null) return authError;
            return Ok(new { grading = exam!.Grading });
        }

        [HttpPut("{examId}/grading")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> UpdateExamGrading(string examId, [FromBody] ExamGrading request)
        {
            var (_, authError) = await LoadOwnedExamOrErrorAsync(examId);
            if (authError != null) return authError;

            var success = await _examService.UpdateExamGradingAsync(examId, request);
            return success ? Ok(new { message = "Grading rules updated" }) : NotFound(new { message = "Exam not found" });
        }

        [HttpGet("health")]
        public IActionResult Health() => Ok(new { status = "healthy", service = "ExamService", timestamp = DateTime.UtcNow });

        // ==========================================
        // CUSTOM EXAM VIEWS & STATES
        // ==========================================

        [HttpPost("{examId}/complete")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> CompleteExam(string examId)
        {
            var (_, authError) = await LoadOwnedExamOrErrorAsync(examId);
            if (authError != null) return authError;

            var success = await _examService.CompleteExamAsync(examId);
            return success ? Ok(new { message = "Exam completed successfully" }) : BadRequest(new { message = "Failed to complete exam" });
        }

        [HttpGet("upcoming")]
        [Authorize]
        public async Task<IActionResult> GetUpcomingExams()
        {
            var exams = await _examService.GetUpcomingExamsAsync(GetCurrentUserId(), GetCurrentUserRole());
            return Ok(exams.Select(ExamManagementService.ToExamDto));
        }

        [HttpGet("active")]
        [Authorize]
        public async Task<IActionResult> GetActiveExams()
        {
            var exams = await _examService.GetActiveExamsAsync(GetCurrentUserId(), GetCurrentUserRole());
            return Ok(exams.Select(ExamManagementService.ToExamDto));
        }

        [HttpGet("by-course/{courseId}")]
        [AllowAnonymous]
        public async Task<IActionResult> GetExamsByCourse(string courseId)
        {
            var exams = await _examService.GetExamsByCourseAsync(courseId, GetCurrentUserId(), GetCurrentUserRole());
            if (!IsStaff())
                return Ok(exams.Select(ExamAuthorizationHelper.ToStudentSafeExam));

            return Ok(exams.Select(ExamManagementService.ToExamDto));
        }

        [HttpPost("{examId}/course")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> LinkExamCourse(string examId, [FromBody] LinkExamCourseRequest request)
        {
            var (_, authError) = await LoadOwnedExamOrErrorAsync(examId);
            if (authError != null) return authError;

            var success = await _examService.SetExamCourseAsync(examId, request?.CourseId);
            if (!success)
            {
                var exam = await _examService.GetExamByIdAsync(examId);
                if (exam != null && !string.IsNullOrWhiteSpace(exam.ExamSeriesId))
                    return BadRequest(new { message = "Exams belonging to an Exam Series cannot be attached to a Course." });
                return NotFound(new { message = "Exam not found" });
            }
            return Ok(new { message = string.IsNullOrWhiteSpace(request?.CourseId) ? "Exam unlinked from course" : "Exam linked to course" });
        }

        public sealed record LinkExamCourseRequest(string? CourseId);

        // ==========================================
        // EXAM-ONLY SECTION CSV & RANDOM AUTO-GENERATION
        // ==========================================

        private const long MaxExamCsvBytes = 10 * 1024 * 1024; // 10 MB

        [HttpGet("import-questions-template")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public IActionResult DownloadExamSectionCsvTemplate()
        {
            var (bytes, contentType, fileName) = _examService.GetExamSectionCsvTemplate();
            return File(bytes, contentType, fileName);
        }

        [HttpPost("import-questions-csv")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        [Consumes("multipart/form-data")]
        [RequestSizeLimit(MaxExamCsvBytes)]
        public async Task<IActionResult> ImportExamQuestionsCsv(
            IFormFile? file,
            [FromQuery] string? examId = null,
            [FromQuery] string? targetSectionTitle = null,
            [FromQuery] bool dryRun = false,
            [FromQuery] bool skipInvalidRows = true,
            [FromQuery] bool attachToExam = false)
        {
            if (attachToExam && !string.IsNullOrWhiteSpace(examId))
            {
                var (_, authError) = await LoadOwnedExamOrErrorAsync(examId);
                if (authError != null) return authError;
            }

            if (file == null || file.Length == 0)
                return BadRequest(new { message = "Please upload a non-empty CSV file." });

            if (file.Length > MaxExamCsvBytes)
                return BadRequest(new { message = "CSV file exceeds the 10 MB upload limit." });

            if (!string.Equals(Path.GetExtension(file.FileName), ".csv", StringComparison.OrdinalIgnoreCase))
                return BadRequest(new { message = "Only .csv files are supported." });

            string csvContent;
            using (var stream = file.OpenReadStream())
            using (var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            {
                csvContent = await reader.ReadToEndAsync();
            }

            if (csvContent.Contains('\0'))
                return BadRequest(new { message = "Invalid CSV file: binary content detected." });

            var result = await _examService.ImportExamCsvAsync(
                csvContent,
                GetCurrentUserId() ?? "SYSTEM",
                examId,
                targetSectionTitle,
                dryRun,
                skipInvalidRows,
                attachToExam);

            if (result.TotalRows == 0 || (result.ImportedCount == 0 && result.FailedCount > 0 && result.Errors.Any(e => e.RowNumber == 1)))
                return BadRequest(result);

            if (!dryRun && ((!skipInvalidRows && result.Errors.Count > 0) || (result.ImportedCount == 0 && result.FailedCount > 0)))
                return BadRequest(result);

            return Ok(result);
        }

        [HttpPost("auto-generate-questions")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> AutoGenerateExamQuestions([FromBody] AutoGenerateExamQuestionsRequest request)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);
            var result = await _examService.AutoGenerateQuestionsAsync(request);
            if (!result.Success)
                return BadRequest(new { message = result.Message, result });

            return Ok(result);
        }

        [HttpPost("auto-create")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> AutoCreateExam([FromBody] AutoCreateExamRequest request)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);
            var (success, message, exam, generation) = await _examService.AutoCreateExamAsync(request, GetCurrentUserId() ?? "SYSTEM");
            if (!success || exam == null)
                return BadRequest(new { message, generation });

            return Ok(new
            {
                message,
                exam = ExamManagementService.ToExamDto(exam),
                generation
            });
        }

        // ==========================================
        // POST-EXAM ANSWER KEY UPLOAD & AUTO-MATCHING
        // ==========================================

        [HttpGet("{examId}/answer-key")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> GetAnswerKeyWorkspace(string examId)
        {
            var (_, authError) = await LoadOwnedExamOrErrorAsync(examId);
            if (authError != null) return authError;

            var workspace = await _examService.GetAnswerKeyWorkspaceAsync(examId);
            return workspace != null ? Ok(workspace) : NotFound(new { message = "Exam not found." });
        }

        [HttpPut("{examId}/answer-key")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> SaveAnswerKey(
            string examId,
            [FromBody] SaveExamAnswerKeyRequest request,
            CancellationToken cancellationToken = default)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);
            var (_, authError) = await LoadOwnedExamOrErrorAsync(examId);
            if (authError != null) return authError;

            var (success, message, savedEntries, evaluation) = await _examService.SaveAnswerKeyAsync(
                examId, request, GetCurrentUserId() ?? "SYSTEM", cancellationToken);
            if (!success) return BadRequest(new { message });

            return Ok(new { message, savedEntries, evaluation });
        }

        [HttpGet("{examId}/answer-key/template")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> DownloadAnswerKeyCsvTemplate(string examId)
        {
            var (_, authError) = await LoadOwnedExamOrErrorAsync(examId);
            if (authError != null) return authError;

            var file = await _examService.GenerateAnswerKeyCsvTemplateAsync(examId);
            if (file == null) return NotFound(new { message = "Exam not found." });
            return File(file.Value.Bytes, file.Value.ContentType, file.Value.FileName);
        }

        [HttpPost("{examId}/answer-key/import-csv")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        [Consumes("multipart/form-data")]
        [RequestSizeLimit(MaxExamCsvBytes)]
        public async Task<IActionResult> ImportAnswerKeyCsv(
            string examId,
            IFormFile? file,
            [FromQuery] bool autoEvaluate = true,
            [FromQuery] bool publishResults = false,
            CancellationToken cancellationToken = default)
        {
            var (_, authError) = await LoadOwnedExamOrErrorAsync(examId);
            if (authError != null) return authError;

            if (file == null || file.Length == 0)
                return BadRequest(new { message = "Please upload a non-empty CSV file." });
            if (!string.Equals(Path.GetExtension(file.FileName), ".csv", StringComparison.OrdinalIgnoreCase))
                return BadRequest(new { message = "Only .csv files are supported." });

            string csvContent;
            using (var stream = file.OpenReadStream())
            using (var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            {
                csvContent = await reader.ReadToEndAsync(cancellationToken);
            }

            if (csvContent.Contains('\0'))
                return BadRequest(new { message = "Invalid CSV file: binary content detected." });

            var result = await _examService.ImportAnswerKeyCsvAsync(
                examId, csvContent, GetCurrentUserId() ?? "SYSTEM", autoEvaluate, publishResults, cancellationToken);
            if (result.MatchedCount == 0 && result.FailedCount > 0)
                return BadRequest(result);

            return Ok(result);
        }

        [HttpPost("{examId}/evaluate-all")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> EvaluateAllAttempts(
            string examId,
            [FromBody] EvaluateExamWithAnswerKeyRequest? request = null,
            CancellationToken cancellationToken = default)
        {
            var (_, authError) = await LoadOwnedExamOrErrorAsync(examId);
            if (authError != null) return authError;

            var summary = await _examService.EvaluateExamWithAnswerKeyAsync(
                examId, request?.PublishResults ?? false, cancellationToken);
            return summary != null ? Ok(summary) : NotFound(new { message = "Exam or evaluation port not available." });
        }
    }
}
