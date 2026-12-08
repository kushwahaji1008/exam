using ExamPlatform.BuildingBlocks.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NotificationService.Models;
using NotificationService.Services;

namespace NotificationService.Controllers
{
    [ApiVersion("1.0")]
    [ApiController]
    [Route("api/v{version:apiVersion}/notifications")]
    public class NotificationsController : ControllerBase
    {
        private readonly NotificationManagementService _notificationService;
        private readonly ILogger<NotificationsController> _logger;
        private readonly IBackgroundJobQueue? _jobQueue;

        public NotificationsController(
            NotificationManagementService notificationService,
            ILogger<NotificationsController> logger,
            IBackgroundJobQueue? jobQueue = null)
        {
            _notificationService = notificationService;
            _logger = logger;
            _jobQueue = jobQueue;
        }

        private string? GetUserId() => User.FindFirst("userId")?.Value;
        private bool IsStaff() => User.IsInRole("Teacher") || User.IsInRole("Admin") || User.IsInRole("SuperAdmin");
        private bool IsSuperAdmin() => User.IsInRole("SuperAdmin");

        [HttpPost]
        [Authorize]
        public async Task<IActionResult> SendNotification([FromBody] SendNotificationRequest request)
        {
            var callerId = GetUserId();
            if (string.IsNullOrWhiteSpace(callerId)) return Unauthorized();
            if (!IsStaff() && !string.Equals(request.UserId, callerId, StringComparison.Ordinal))
                return Forbid();

            var notification = await _notificationService.SendNotificationAsync(request);
            return Ok(new { message = "Notification sent", notification });
        }

        [HttpPost("bulk")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> SendBulkNotification(
            [FromBody] SendNotificationRequest request,
            [FromQuery] bool asyncMode = false)
        {
            if (!IsSuperAdmin())
            {
                var targetRole = request.Role?.Trim() ?? string.Empty;
                if (!string.IsNullOrEmpty(targetRole) &&
                    !string.Equals(targetRole, "Student", StringComparison.OrdinalIgnoreCase))
                {
                    return Forbid();
                }
            }

            var (result, jobId) = await _notificationService.SendBulkNotificationWithJobAsync(request, asyncMode);
            if (!string.IsNullOrEmpty(jobId))
                return Accepted(new { message = "Bulk notification job queued", jobId, status = "Pending" });

            return Ok(new { message = "Bulk notifications sent", result });
        }

        [HttpGet("bulk/jobs/{jobId}")]
        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task<IActionResult> GetBulkNotificationJobStatus(string jobId)
        {
            if (_jobQueue == null)
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Background job queue not configured" });

            var status = await _jobQueue.GetStatusAsync(jobId);
            return status == null ? NotFound(new { message = "Job not found" }) : Ok(status);
        }

        [HttpGet("my-notifications")]
        [Authorize]
        public async Task<IActionResult> GetMyNotifications([FromQuery] bool unreadOnly = false, [FromQuery] int limit = 50)
        {
            var userId = GetUserId();
            if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();
            var notifications = await _notificationService.GetUserNotificationsAsync(userId, unreadOnly, limit);
            return Ok(notifications);
        }

        [HttpGet("unread-count")]
        [Authorize]
        public async Task<IActionResult> GetUnreadCount()
        {
            var userId = GetUserId();
            if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();
            var count = await _notificationService.GetUnreadCountAsync(userId);
            return Ok(new { count });
        }

        [HttpPost("{notificationId}/read")]
        [Authorize]
        public async Task<IActionResult> MarkAsRead(string notificationId)
        {
            var callerId = GetUserId();
            if (string.IsNullOrWhiteSpace(callerId)) return Unauthorized();

            var existing = await _notificationService.GetNotificationByIdAsync(notificationId);
            if (existing == null) return NotFound(new { message = "Notification not found" });
            if (!IsSuperAdmin() && !string.Equals(existing.UserId, callerId, StringComparison.Ordinal))
                return Forbid();

            var success = await _notificationService.MarkAsReadAsync(notificationId, IsSuperAdmin() ? null : callerId);
            return success ? Ok(new { message = "Marked as read" }) : BadRequest(new { message = "Failed to mark as read" });
        }

        [HttpPost("mark-all-read")]
        [Authorize]
        public async Task<IActionResult> MarkAllAsRead()
        {
            var userId = GetUserId();
            if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();
            var success = await _notificationService.MarkAllAsReadAsync(userId);
            return Ok(new { message = "All notifications marked as read", success });
        }

        [HttpDelete("{notificationId}")]
        [Authorize]
        public async Task<IActionResult> DeleteNotification(string notificationId)
        {
            var callerId = GetUserId();
            if (string.IsNullOrWhiteSpace(callerId)) return Unauthorized();

            var existing = await _notificationService.GetNotificationByIdAsync(notificationId);
            if (existing == null) return NotFound(new { message = "Notification not found" });
            if (!IsSuperAdmin() && !string.Equals(existing.UserId, callerId, StringComparison.Ordinal))
                return Forbid();

            var success = await _notificationService.DeleteNotificationAsync(notificationId, IsSuperAdmin() ? null : callerId);
            return success ? Ok(new { message = "Notification deleted" }) : BadRequest(new { message = "Failed to delete notification" });
        }

        [HttpDelete("delete-all")]
        [Authorize]
        public async Task<IActionResult> DeleteAllNotifications()
        {
            var userId = GetUserId();
            if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();
            var success = await _notificationService.DeleteAllNotificationsAsync(userId);
            return Ok(new { message = "All notifications deleted", success });
        }

        [HttpGet("preferences")]
        [Authorize]
        public async Task<IActionResult> GetPreferences()
        {
            var userId = GetUserId();
            if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();
            var preferences = await _notificationService.GetUserPreferencesAsync(userId);
            return Ok(preferences);
        }

        [HttpPut("preferences")]
        [Authorize]
        public async Task<IActionResult> UpdatePreferences([FromBody] UserNotificationPreferences preferences)
        {
            var userId = GetUserId();
            if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();
            var success = await _notificationService.UpdateUserPreferencesAsync(userId, preferences);
            if (!success) return BadRequest(new { message = "Failed to update preferences" });

            return Ok(new { message = "Preferences updated" });
        }

        [HttpGet("health")]
        public IActionResult Health()
        {
            return Ok(new { status = "healthy", service = "NotificationService", timestamp = DateTime.UtcNow });
        }
    }
}
