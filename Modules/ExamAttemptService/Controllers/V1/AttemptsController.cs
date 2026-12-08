using System.Security.Claims;
using ExamAttemptService.Models;
using ExamAttemptService.Services;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ExamAttemptService.Controllers
{
    [ApiController]
    [Route("api/v1/attempts")]
    public class AttemptsController : ControllerBase
    {
        private readonly AttemptManagementService _attemptService;
        private readonly ILogger<AttemptsController> _logger;
        private readonly IDateTimeProvider _dateTimeProvider;
        private readonly ICurrentUser? _currentUser;
        private readonly IStaffScopeAuthorizationPort? _scopeAuth;

        public AttemptsController(
            AttemptManagementService attemptService,
            ILogger<AttemptsController> logger,
            IDateTimeProvider? dateTimeProvider = null,
            ICurrentUser? currentUser = null,
            IStaffScopeAuthorizationPort? scopeAuth = null)
        {
            _attemptService = attemptService;
            _logger = logger;
            _dateTimeProvider = dateTimeProvider ?? new SystemDateTimeProvider();
            _currentUser = currentUser;
            _scopeAuth = scopeAuth;
        }

        private string? GetUserId() =>
            _currentUser?.UserId
            ?? User.FindFirst("userId")?.Value
            ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;

        private string? GetUserRole() =>
            User.FindFirst(ClaimTypes.Role)?.Value
            ?? User.FindFirst("role")?.Value;

        private bool IsStaff() =>
            _currentUser?.IsStaff
            ?? (User.IsInRole("Teacher") || User.IsInRole("Admin") || User.IsInRole("SuperAdmin"));

        private async Task<IActionResult?> AuthorizeStaffExamAsync(string examId)
        {
            if (!IsStaff() || _scopeAuth == null || User.IsInRole("SuperAdmin")) return null;
            return await _scopeAuth.CanAccessExamAsync(examId, GetUserId(), GetUserRole())
                ? null
                : Forbid();
        }

        private async Task<(ExamAttempt? Attempt, IActionResult? Error)> LoadAuthorizedAttemptMetaAsync(
            string attemptId, bool allowStaff = true, bool hydrateAnswers = false)
        {
            var attempt = hydrateAnswers
                ? await _attemptService.GetAttemptByIdAsync(attemptId)
                : await _attemptService.GetAttemptMetadataOnlyAsync(attemptId);
            if (attempt == null) return (null, NotFound(new { message = "Attempt not found" }));

            var userId = GetUserId();
            if (string.IsNullOrEmpty(userId)) return (null, Unauthorized());

            if (attempt.StudentId != userId)
            {
                if (!allowStaff || !IsStaff())
                    return (null, Forbid());
                var scopeErr = await AuthorizeStaffExamAsync(attempt.ExamId);
                if (scopeErr != null) return (null, scopeErr);
            }

            return (attempt, null);
        }

        #region 1. Attempts (CRUD)

        [HttpGet]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> GetAllAttempts()
        {
            var attempts = await _attemptService.GetAllAttemptsAsync();
            if (_scopeAuth != null && !User.IsInRole("SuperAdmin"))
            {
                var userId = GetUserId();
                var role = GetUserRole();
                var cache = new Dictionary<string, bool>(StringComparer.Ordinal);
                var filtered = new List<ExamAttempt>();
                foreach (var a in attempts)
                {
                    if (!cache.TryGetValue(a.ExamId, out var allowed))
                    {
                        allowed = await _scopeAuth.CanAccessExamAsync(a.ExamId, userId, role);
                        cache[a.ExamId] = allowed;
                    }
                    if (allowed) filtered.Add(a);
                }
                attempts = filtered;
            }
            return Ok(await _attemptService.ToAttemptDtosAsync(attempts));
        }

        [HttpPost]
        [Authorize(Roles = "Student,Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> CreateAttempt([FromBody] StartExamRequest request)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);
            var userId = GetUserId();
            if (string.IsNullOrEmpty(userId)) return Unauthorized();
            var userName = User.FindFirst(ClaimTypes.Name)?.Value ?? "Unknown";

            var (success, message, attempt) = await _attemptService.CreateAndValidateAttemptAsync(
                request.ExamId, userId, userName, skipPurchaseCheck: IsStaff());
            if (!success || attempt == null)
                return BadRequest(new { message });

            return Ok(new
            {
                message,
                attempt,
                serverUtcNow = _dateTimeProvider.UtcNow,
                expiresAt = attempt.ExpiresAt
            });
        }

        [HttpGet("{attemptId}")]
        [Authorize]
        public async Task<IActionResult> GetAttempt(string attemptId)
        {
            var (attempt, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: true, hydrateAnswers: true);
            if (error != null) return error;
            return Ok(attempt);
        }

        [HttpDelete("{attemptId}")]
        [Authorize(Roles = "Admin,SuperAdmin")]
        public async Task<IActionResult> DeleteAttempt(string attemptId)
        {
            var attempt = await _attemptService.GetAttemptMetadataOnlyAsync(attemptId);
            if (attempt == null) return NotFound(new { message = "Attempt not found" });

            var authError = await AuthorizeStaffExamAsync(attempt.ExamId);
            if (authError != null) return authError;

            var deleted = await _attemptService.DeleteAttemptAsync(attemptId);
            return deleted ? Ok(new { message = $"Attempt {attemptId} deleted successfully" }) : NotFound(new { message = "Attempt not found" });
        }

        #endregion

        #region 2. Start/End Lifecycle

        [HttpPost("{attemptId}/start")]
        [Authorize]
        public async Task<IActionResult> StartExam(string attemptId)
        {
            var (attempt, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: true);
            if (error != null) return error;

            var ok = await _attemptService.MarkAttemptStartedAsync(attemptId);
            return ok ? Ok(new { message = "Exam session started", startedAt = attempt!.StartedAt, serverUtcNow = _dateTimeProvider.UtcNow, expiresAt = attempt.ExpiresAt }) : BadRequest(new { message = "Attempt cannot be started" });
        }

        [HttpPost("{attemptId}/pause")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> PauseAttempt(string attemptId)
        {
            var (_, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: true);
            if (error != null) return error;

            var success = await _attemptService.PauseAttemptAsync(attemptId);
            return success ? Ok(new { message = "Exam paused" }) : BadRequest(new { message = "Attempt is not currently in progress" });
        }

        [HttpPost("{attemptId}/resume")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> ResumeAttempt(string attemptId)
        {
            var (_, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: true);
            if (error != null) return error;

            var success = await _attemptService.ResumeAttemptAsync(attemptId);
            return success ? Ok(new { message = "Exam resumed" }) : BadRequest(new { message = "Attempt is not paused" });
        }

        [HttpPost("{attemptId}/submit")]
        [Authorize]
        public async Task<IActionResult> SubmitExam(string attemptId)
        {
            var (_, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: true);
            if (error != null) return error;

            var (succeeded, alreadySubmitted) = await _attemptService.SubmitExamDetailedAsync(attemptId);
            if (!succeeded && !alreadySubmitted)
                return BadRequest(new { message = "Attempt cannot be submitted in its current state" });

            var updated = await _attemptService.GetAttemptByIdAsync(attemptId);
            return Ok(new
            {
                message = alreadySubmitted ? "Exam already submitted" : "Exam submitted successfully",
                alreadySubmitted,
                attempt = updated != null ? AttemptManagementService.ToAttemptDto(updated) : null
            });
        }

        [HttpPost("{attemptId}/force-submit")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> ForceSubmitExam(string attemptId)
        {
            var (_, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: true);
            if (error != null) return error;

            var success = await _attemptService.SubmitExamAsync(attemptId, autoSubmit: true);
            return success ? Ok(new { message = "Exam force-submitted" }) : BadRequest(new { message = "Attempt already in a terminal state" });
        }

        [HttpPost("{attemptId}/terminate")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> TerminateExam(string attemptId, [FromQuery] string? reason = null)
        {
            var (_, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: true);
            if (error != null) return error;

            var success = await _attemptService.TerminateAttemptAsync(attemptId, reason ?? "Terminated by proctor/admin");
            return success ? Ok(new { message = "Exam terminated" }) : NotFound(new { message = "Attempt not found" });
        }

        #endregion

        #region 3. Questions & Idempotent Revision-Guarded Responses

        [HttpGet("{attemptId}/questions")]
        [Authorize]
        public async Task<IActionResult> GetQuestions(string attemptId)
        {
            var (_, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: true);
            if (error != null) return error;

            var (_, questions) = await _attemptService.GetAttemptQuestionsAsync(attemptId);
            return Ok(questions);
        }

        [HttpPut("{attemptId}/questions/{questionId}/language")]
        [Authorize]
        public async Task<IActionResult> SwitchQuestionLanguage(
            string attemptId,
            string questionId,
            [FromBody] SwitchQuestionLanguageRequest request)
        {
            var (_, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: true);
            if (error != null) return error;

            var (success, normalized) = await _attemptService.SetQuestionLanguagePreferenceAsync(
                attemptId, questionId, request.Language);
            if (!success)
                return BadRequest(new { success = false, message = "Cannot switch language on inactive or finalized attempt." });

            return Ok(new { success = true, questionId, language = normalized });
        }

        [HttpPut("{attemptId}/language")]
        [Authorize]
        public async Task<IActionResult> SwitchDefaultLanguage(
            string attemptId,
            [FromBody] SwitchQuestionLanguageRequest request)
        {
            var (_, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: true);
            if (error != null) return error;

            var (success, normalized) = await _attemptService.SetDefaultLanguageAsync(attemptId, request.Language);
            if (!success)
                return BadRequest(new { success = false, message = "Cannot update attempt language." });

            return Ok(new { success = true, defaultLanguage = normalized });
        }

        [HttpGet("{attemptId}/questions/{questionId}")]
        [Authorize]
        public async Task<IActionResult> GetQuestion(string attemptId, string questionId)
        {
            var (_, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: true);
            if (error != null) return error;

            var question = await _attemptService.GetAttemptQuestionAsync(attemptId, questionId);
            return question != null ? Ok(question) : NotFound(new { message = "Question not found in this attempt" });
        }

        [HttpPut("{attemptId}/responses/{questionId}")]
        [Authorize]
        public async Task<IActionResult> SaveResponse(string attemptId, string questionId, [FromBody] SaveResponseRequest request)
        {
            var userId = GetUserId();
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var result = await _attemptService.SaveResponseAsync(attemptId, userId, questionId, request ?? new SaveResponseRequest());
            if (result.Status == "NOT_FOUND") return NotFound(new { message = result.Message });
            if (result.Status == "FORBIDDEN") return Forbid();
            if (result.Conflict) return Conflict(result);
            if (!result.Success) return BadRequest(result);

            return Ok(result);
        }

        [HttpPost("{attemptId}/questions/{questionId}/answer")]
        [Authorize]
        public async Task<IActionResult> SaveAnswer(string attemptId, string questionId, [FromBody] SubmitAnswerRequest request)
        {
            var userId = GetUserId();
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var result = await _attemptService.SaveResponseAsync(attemptId, userId, questionId, new SaveResponseRequest
            {
                SelectedOption = request.SelectedOption,
                SelectedOptions = request.SelectedOptions ?? new List<string>(),
                TextAnswer = request.TextAnswer,
                CodeAnswer = request.CodeAnswer,
                Revision = request.Revision,
                ClientRequestId = request.ClientRequestId,
                TimeSpentSecondsDelta = request.TimeSpentSecondsDelta
            });

            if (result.Status == "NOT_FOUND") return NotFound(new { message = result.Message });
            if (result.Status == "FORBIDDEN") return Forbid();
            if (result.Conflict) return Conflict(result);
            if (!result.Success) return BadRequest(new { message = result.Message, status = result.Status });

            return Ok(new
            {
                message = "Answer saved successfully",
                revision = result.Revision,
                savedAtUtc = result.SavedAtUtc,
                idempotentReplay = result.IdempotentReplay
            });
        }

        [HttpPut("{attemptId}/questions/{questionId}/answer")]
        [Authorize]
        public Task<IActionResult> UpdateAnswer(string attemptId, string questionId, [FromBody] SubmitAnswerRequest request)
            => SaveAnswer(attemptId, questionId, request);

        [HttpDelete("{attemptId}/questions/{questionId}/answer")]
        [Authorize]
        public async Task<IActionResult> ClearAnswer(string attemptId, string questionId)
        {
            var (attempt, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: false);
            if (error != null) return error;
            if (attempt!.Status != AttemptStatus.InProgress)
                return BadRequest(new { message = "Cannot modify answers after submission" });

            var success = await _attemptService.ClearAnswerAsync(attemptId, questionId);
            return success ? Ok(new { message = "Answer cleared successfully" }) : BadRequest(new { message = "Failed to clear answer" });
        }

        #endregion

        #region 4. Navigation

        [HttpPost("{attemptId}/questions/{questionId}/next")]
        [Authorize]
        public async Task<IActionResult> NextQuestion(string attemptId, string questionId)
        {
            var (_, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: true);
            if (error != null) return error;

            var nextQuestionId = await _attemptService.NavigateQuestionAsync(attemptId, questionId, +1);
            return Ok(new { message = "Moved to next question", nextQuestionId });
        }

        [HttpPost("{attemptId}/questions/{questionId}/previous")]
        [Authorize]
        public async Task<IActionResult> PreviousQuestion(string attemptId, string questionId)
        {
            var (_, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: true);
            if (error != null) return error;

            var previousQuestionId = await _attemptService.NavigateQuestionAsync(attemptId, questionId, -1);
            return Ok(new { message = "Moved to previous question", previousQuestionId });
        }

        [HttpPost("{attemptId}/questions/{questionId}/mark-review")]
        [Authorize]
        public async Task<IActionResult> MarkForReview(string attemptId, string questionId)
        {
            var (_, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: false);
            if (error != null) return error;

            var success = await _attemptService.ToggleFlagAsync(attemptId, questionId, true);
            return success ? Ok(new { message = "Question marked for review" }) : BadRequest(new { message = "Failed to mark for review" });
        }

        [HttpPost("{attemptId}/questions/{questionId}/unmark-review")]
        [Authorize]
        public async Task<IActionResult> UnmarkForReview(string attemptId, string questionId)
        {
            var (_, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: false);
            if (error != null) return error;

            var success = await _attemptService.ToggleFlagAsync(attemptId, questionId, false);
            return success ? Ok(new { message = "Question review mark removed" }) : BadRequest(new { message = "Failed to unmark for review" });
        }

        [HttpGet("{attemptId}/navigation")]
        [Authorize]
        public async Task<IActionResult> GetNavigationState(string attemptId)
        {
            var (_, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: true);
            if (error != null) return error;

            var nav = await _attemptService.GetNavigationStateAsync(attemptId);
            return nav != null ? Ok(nav) : NotFound(new { message = "Attempt not found" });
        }

        #endregion

        #region 5. Timer

        [HttpGet("{attemptId}/timer")]
        [Authorize]
        public async Task<IActionResult> GetTimer(string attemptId)
        {
            var (attempt, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: true);
            if (error != null) return error;

            var remaining = await _attemptService.CalculateTimeRemainingSecondsAsync(attempt!);
            return Ok(new
            {
                attemptId,
                timeRemainingSeconds = remaining,
                extraTimeGrantedMinutes = attempt!.ExtraTimeGrantedMinutes,
                status = attempt.Status.ToString(),
                serverUtcNow = _dateTimeProvider.UtcNow,
                expiresAt = attempt.ExpiresAt,
                isExpired = remaining <= 0 && attempt.Status == AttemptStatus.InProgress
            });
        }

        [HttpPost("{attemptId}/timer/sync")]
        [Authorize]
        public async Task<IActionResult> SyncTimer(string attemptId, [FromBody] TimerSyncRequest request)
        {
            var (attempt, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: false);
            if (error != null) return error;

            await _attemptService.SyncTimerAsync(
                attemptId,
                request.ClientRemainingSeconds,
                request.CurrentQuestionId,
                request.TimeSpentSecondsDelta);
            var serverRemaining = await _attemptService.CalculateTimeRemainingSecondsAsync(attempt!);
            return Ok(new
            {
                message = "Timer synchronized",
                timeRemainingSeconds = serverRemaining,
                serverUtcNow = _dateTimeProvider.UtcNow,
                expiresAt = attempt!.ExpiresAt
            });
        }

        [HttpPost("{attemptId}/extend-time")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> ExtendTime(string attemptId, [FromBody] ExtendTimeRequest request)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);
            var (_, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: true);
            if (error != null) return error;

            var success = await _attemptService.ExtendTimeAsync(attemptId, request.ExtraMinutes, request.Reason);
            return success ? Ok(new { message = $"Added {request.ExtraMinutes} minutes" }) : NotFound(new { message = "Attempt not found" });
        }

        #endregion

        #region 6. Candidate Attempts

        [HttpGet("~/api/v1/users/{userId}/attempts")]
        [Authorize]
        public async Task<IActionResult> GetUserAttempts(string userId)
        {
            if (!IsStaff() && GetUserId() != userId) return Forbid();

            var attempts = await _attemptService.GetStudentAttemptsAsync(userId);
            if (IsStaff() && _scopeAuth != null && !User.IsInRole("SuperAdmin"))
            {
                var callerId = GetUserId();
                var role = GetUserRole();
                var cache = new Dictionary<string, bool>(StringComparer.Ordinal);
                var filtered = new List<ExamAttempt>();
                foreach (var a in attempts)
                {
                    if (!cache.TryGetValue(a.ExamId, out var allowed))
                    {
                        allowed = await _scopeAuth.CanAccessExamAsync(a.ExamId, callerId, role);
                        cache[a.ExamId] = allowed;
                    }
                    if (allowed) filtered.Add(a);
                }
                attempts = filtered;
            }
            return Ok(await _attemptService.ToAttemptDtosAsync(attempts));
        }

        [HttpGet("~/api/v1/exams/{examId}/attempts")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> GetExamAttempts(string examId)
        {
            var scopeErr = await AuthorizeStaffExamAsync(examId);
            if (scopeErr != null) return scopeErr;

            var attempts = await _attemptService.GetExamAttemptsAsync(examId);
            return Ok(await _attemptService.ToAttemptDtosAsync(attempts));
        }

        [HttpGet("{attemptId}/events")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> GetAttemptEvents(string attemptId)
        {
            var (_, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: true);
            if (error != null) return error;

            var events = await _attemptService.GetAttemptEventsAsync(attemptId);
            if (events == null) return NotFound(new { message = "Attempt not found" });
            return Ok(events);
        }

        [HttpPost("{attemptId}/log")]
        [Authorize]
        public async Task<IActionResult> LogActivity(string attemptId, [FromBody] ActivityLogRequest request)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);
            var (attempt, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: true);
            if (error != null) return error;

            var success = await _attemptService.LogActivityAsync(attemptId, request.Activity, request.EventType, request.QuestionId);
            return success ? Ok(new { message = "Activity logged" }) : BadRequest(new { message = "Failed to log activity" });
        }

        #endregion

        #region 7. Recovery

        [HttpPost("{attemptId}/recover")]
        [Authorize]
        public async Task<IActionResult> RecoverAttempt(string attemptId)
        {
            var (attempt, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: true, hydrateAnswers: true);
            if (error != null) return error;

            await _attemptService.LogActivityEventAsync(attemptId, EventType.Reconnected, "Session recovered", null, attempt!.ExamId, attempt.StudentId);
            var remaining = await _attemptService.CalculateTimeRemainingSecondsAsync(attempt);
            return Ok(new
            {
                message = "Session recovered",
                attempt,
                timeRemainingSeconds = remaining,
                serverUtcNow = _dateTimeProvider.UtcNow,
                expiresAt = attempt.ExpiresAt
            });
        }

        [HttpPost("{attemptId}/resume-session")]
        [Authorize]
        public async Task<IActionResult> ResumeSession(string attemptId)
        {
            var (attempt, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: true, hydrateAnswers: true);
            if (error != null) return error;

            var remaining = await _attemptService.CalculateTimeRemainingSecondsAsync(attempt!);
            return Ok(new
            {
                message = "Session resumed",
                attempt,
                timeRemainingSeconds = remaining,
                serverUtcNow = _dateTimeProvider.UtcNow,
                expiresAt = attempt!.ExpiresAt
            });
        }

        [HttpPost("{attemptId}/sync")]
        [Authorize]
        public async Task<IActionResult> SyncAttempt(string attemptId, [FromBody] SyncAttemptRequest? request = null)
        {
            var (attempt, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: false);
            if (error != null) return error;
            if (attempt!.Status != AttemptStatus.InProgress)
                return BadRequest(new { message = "Attempt is not in progress" });

            var items = request?.Answers ?? new List<SyncAnswerItem>();
            var synced = await _attemptService.SyncAnswersBulkAsync(attemptId, items, request?.CurrentQuestionId);
            if (!synced)
                return BadRequest(new { message = "One or more answers were rejected (invalid question or expired deadline)." });

            var remaining = await _attemptService.CalculateTimeRemainingSecondsAsync(attempt);
            return Ok(new
            {
                message = "Attempt state synchronized",
                syncedCount = items.Count,
                timeRemainingSeconds = remaining,
                serverUtcNow = _dateTimeProvider.UtcNow
            });
        }

        #endregion

        #region 8. Admin Interventions

        [HttpPost("{attemptId}/invalidate")]
        [Authorize(Roles = "Admin,SuperAdmin")]
        public async Task<IActionResult> InvalidateAttempt(string attemptId, [FromQuery] string? reason = null)
        {
            var (_, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: true);
            if (error != null) return error;

            var success = await _attemptService.InvalidateAttemptAsync(attemptId, reason ?? "Invalidated by administrator");
            return success ? Ok(new { message = "Attempt invalidated" }) : NotFound(new { message = "Attempt not found" });
        }

        [HttpPost("{attemptId}/restore")]
        [Authorize(Roles = "Admin,SuperAdmin")]
        public async Task<IActionResult> RestoreAttempt(string attemptId)
        {
            var (_, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: true);
            if (error != null) return error;

            var success = await _attemptService.RestoreAttemptAsync(attemptId);
            return success ? Ok(new { message = "Attempt restored" }) : NotFound(new { message = "Attempt not found" });
        }

        [HttpPost("{attemptId}/reopen")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> ReopenAttempt(string attemptId)
        {
            var (_, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: true);
            if (error != null) return error;

            var success = await _attemptService.ReopenAttemptAsync(attemptId);
            return success ? Ok(new { message = "Attempt reopened for modifications" }) : NotFound(new { message = "Attempt not found" });
        }

        [HttpPost("{attemptId}/grant-extra-time")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> GrantExtraTime(string attemptId, [FromBody] ExtendTimeRequest request)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);
            var (_, error) = await LoadAuthorizedAttemptMetaAsync(attemptId, allowStaff: true);
            if (error != null) return error;

            var success = await _attemptService.ExtendTimeAsync(attemptId, request.ExtraMinutes, request.Reason);
            return success ? Ok(new { message = $"Granted {request.ExtraMinutes} extra minutes" }) : NotFound(new { message = "Attempt not found" });
        }

        #endregion

        [HttpGet("~/api/v1/attempts/health")]
        public IActionResult Health()
        {
            return Ok(new { status = "healthy", service = "ExamAttemptService", version = "v1", timestamp = DateTime.UtcNow });
        }
    }
}
