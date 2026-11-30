using System.Security.Claims;
using ExamPlatform.BuildingBlocks.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using ProctoringService.Models;
using ProctoringService.Services;

namespace ProctoringService.Hubs
{
    [Authorize]
    public class ProctoringHub : Hub
    {
        private const string ConnectedKey = "TelemetryConnected";
        private const int MaxLiveFrameBase64Length = 786_432; // ~512 KB raw image
        private readonly ILogger<ProctoringHub> _logger;
        private readonly ProctoringManagementService _proctoringService;

        public ProctoringHub(ILogger<ProctoringHub> logger, ProctoringManagementService proctoringService)
        {
            _logger = logger;
            _proctoringService = proctoringService;
        }

        private string? GetUserId() => Context.User?.FindFirst("userId")?.Value;
        private bool IsStaff() => Context.User != null &&
            (Context.User.IsInRole("Teacher") || Context.User.IsInRole("Admin") || Context.User.IsInRole("SuperAdmin"));

        public override async Task OnConnectedAsync()
        {
            var userId = GetUserId();
            if (string.IsNullOrWhiteSpace(userId))
            {
                _logger.LogWarning("Rejected ProctoringHub connection {ConnectionId}: missing userId claim.", Context.ConnectionId);
                Context.Abort();
                return;
            }

            Context.Items[ConnectedKey] = true;
            ExamPlatformTelemetry.RecordSignalRConnectionDelta("proctoring", 1);

            _logger.LogInformation("User {UserId} connected to proctoring hub", userId);

            if (IsStaff())
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, "proctors");
            }
            else if (Context.User?.IsInRole("Student") == true)
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, $"student_{userId}");
            }

            await base.OnConnectedAsync();
        }

        public override async Task OnDisconnectedAsync(Exception? exception)
        {
            if (Context.Items.Remove(ConnectedKey))
            {
                ExamPlatformTelemetry.RecordSignalRConnectionDelta("proctoring", -1);
            }

            var userId = GetUserId();
            _logger.LogInformation("User {UserId} disconnected from proctoring hub", userId);
            await base.OnDisconnectedAsync(exception);
        }

        private async Task<ProctoringSession> AuthorizeSessionParticipantAsync(string sessionId)
        {
            var userId = GetUserId();
            if (string.IsNullOrWhiteSpace(userId))
                throw new HubException("Unauthorized connection.");

            var session = await _proctoringService.GetSessionAsync(sessionId);
            if (session == null)
                throw new HubException("Proctoring session not found.");

            if (!IsStaff() && !string.Equals(session.StudentId, userId, StringComparison.Ordinal))
                throw new HubException("Forbidden: you do not own this proctoring session.");

            return session;
        }

        public async Task ReportViolation(string sessionId, string violationType, string description)
        {
            var session = await AuthorizeSessionParticipantAsync(sessionId);
            var payload = new
            {
                sessionId = session.Id,
                examId = session.ExamId,
                studentId = session.StudentId,
                violationType,
                description,
                timestamp = DateTime.UtcNow
            };

            await Clients.Group($"monitoring_{session.Id}").SendAsync("ViolationReported", payload);
            await Clients.Group("proctors").SendAsync("ViolationReported", payload);
        }

        public async Task SendFrame(string sessionId, string frameBase64)
        {
            if (string.IsNullOrWhiteSpace(frameBase64) || frameBase64.Length > MaxLiveFrameBase64Length)
                throw new HubException("Invalid or oversized live video frame.");

            var session = await AuthorizeSessionParticipantAsync(sessionId);
            var payload = new
            {
                sessionId = session.Id,
                studentId = session.StudentId,
                frame = frameBase64,
                timestamp = DateTime.UtcNow
            };

            // Deliver live video frames only to proctors explicitly monitoring this session (prevents cross-exam broadcast amplification)
            await Clients.Group($"monitoring_{session.Id}").SendAsync("LiveFrame", payload);
        }

        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task MonitorStudent(string sessionId)
        {
            var proctorId = GetUserId();
            if (string.IsNullOrWhiteSpace(proctorId))
                throw new HubException("Unauthorized.");

            var session = await _proctoringService.GetSessionAsync(sessionId);
            if (session == null)
                throw new HubException("Proctoring session not found.");

            await Groups.AddToGroupAsync(Context.ConnectionId, $"monitoring_{session.Id}");
            await _proctoringService.SetMonitoringStateAsync(session.Id, true, proctorId);
            _logger.LogInformation("Proctor {ProctorId} monitoring session {SessionId}", proctorId, session.Id);
        }

        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task StopMonitoring(string sessionId)
        {
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, $"monitoring_{sessionId}");
            await _proctoringService.SetMonitoringStateAsync(sessionId, false, null);
        }

        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task SendAlertToStudent(string studentId, string message)
        {
            if (string.IsNullOrWhiteSpace(studentId) || string.IsNullOrWhiteSpace(message))
                throw new HubException("StudentId and message are required.");

            var bounded = message.Length > 1000 ? message[..1000] : message;
            await Clients.Group($"student_{studentId}").SendAsync("ProctorAlert", bounded);
        }

        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task SuspendStudent(string sessionId, string studentId, string reason)
        {
            var session = await _proctoringService.GetSessionAsync(sessionId);
            if (session == null)
                throw new HubException("Proctoring session not found.");

            var resolvedStudentId = !string.IsNullOrWhiteSpace(session.StudentId) ? session.StudentId : studentId;
            await _proctoringService.SuspendSessionAsync(session.Id, reason);
            await Clients.Group($"student_{resolvedStudentId}").SendAsync("ExamSuspended", new
            {
                sessionId = session.Id,
                reason,
                timestamp = DateTime.UtcNow
            });
        }
    }
}
