using ExamPlatform.BuildingBlocks.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace NotificationService.Hubs
{
    [Authorize]
    public class NotificationHub : Hub
    {
        private const string ConnectedKey = "TelemetryConnected";
        private readonly ILogger<NotificationHub> _logger;

        public NotificationHub(ILogger<NotificationHub> logger)
        {
            _logger = logger;
        }

        public override async Task OnConnectedAsync()
        {
            var userId = Context.User?.FindFirst("userId")?.Value;
            if (string.IsNullOrWhiteSpace(userId))
            {
                _logger.LogWarning("Rejected NotificationHub connection {ConnectionId}: missing userId claim.", Context.ConnectionId);
                Context.Abort();
                return;
            }

            Context.Items[ConnectedKey] = true;
            ExamPlatformTelemetry.RecordSignalRConnectionDelta("notifications", 1);

            await Groups.AddToGroupAsync(Context.ConnectionId, $"user_{userId}");
            _logger.LogInformation("User {UserId} connected to notification hub", userId);

            await base.OnConnectedAsync();
        }

        public override async Task OnDisconnectedAsync(Exception? exception)
        {
            if (Context.Items.Remove(ConnectedKey))
            {
                ExamPlatformTelemetry.RecordSignalRConnectionDelta("notifications", -1);
            }

            var userId = Context.User?.FindFirst("userId")?.Value;
            if (!string.IsNullOrWhiteSpace(userId))
            {
                await Groups.RemoveFromGroupAsync(Context.ConnectionId, $"user_{userId}");
                _logger.LogInformation("User {UserId} disconnected from notification hub", userId);
            }

            await base.OnDisconnectedAsync(exception);
        }
    }
}
