using System.Security.Claims;
using ExamPlatform.BuildingBlocks.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using PlatformEngagementService.Models;
using PlatformEngagementService.Services;

namespace PlatformEngagementService.Hubs;

[Authorize]
public sealed class PresenceHub : Hub
{
    private const string ConnectedKey = "PresenceTelemetryConnected";
    private readonly PresenceAndMonitoringService _presence;
    private readonly ILogger<PresenceHub> _logger;

    public PresenceHub(
        PresenceAndMonitoringService presence,
        ILogger<PresenceHub> logger)
    {
        _presence = presence;
        _logger = logger;
    }

    private string? GetUserId() =>
        Context.User?.FindFirst("userId")?.Value
        ?? Context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;

    private string GetUserRole() =>
        Context.User?.FindFirst(ClaimTypes.Role)?.Value
        ?? Context.User?.FindFirst("role")?.Value
        ?? "Student";

    public override async Task OnConnectedAsync()
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId))
        {
            Context.Abort();
            return;
        }

        var role = GetUserRole();
        Context.Items[ConnectedKey] = true;
        ExamPlatformTelemetry.RecordSignalRConnectionDelta("presence", 1);

        await Groups.AddToGroupAsync(Context.ConnectionId, $"user_{userId}");
        await Groups.AddToGroupAsync(Context.ConnectionId, $"role_{role}");
        if (role is "Admin" or "SuperAdmin")
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, "staff_monitors");
        }

        var defaultActivity = role switch
        {
            "Teacher" => "Teaching",
            "Admin" or "SuperAdmin" => "Administering",
            _ => "Online"
        };

        await _presence.RecordHeartbeatAsync(
            userId,
            role,
            new PresenceHeartbeatRequest { CurrentActivity = defaultActivity, IsTabActive = true },
            Context.GetHttpContext()?.Connection.RemoteIpAddress?.ToString(),
            connectionDelta: 1);

        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        if (Context.Items.Remove(ConnectedKey))
        {
            ExamPlatformTelemetry.RecordSignalRConnectionDelta("presence", -1);
        }

        var userId = GetUserId();
        if (!string.IsNullOrWhiteSpace(userId))
        {
            await _presence.MarkDisconnectedAsync(userId);
        }

        await base.OnDisconnectedAsync(exception);
    }

    public async Task SendHeartbeat(PresenceHeartbeatRequest request)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return;

        await _presence.RecordHeartbeatAsync(
            userId,
            GetUserRole(),
            request ?? new PresenceHeartbeatRequest(),
            Context.GetHttpContext()?.Connection.RemoteIpAddress?.ToString(),
            connectionDelta: 0);
    }
}
