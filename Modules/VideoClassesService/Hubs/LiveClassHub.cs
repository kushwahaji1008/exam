using ExamPlatform.BuildingBlocks.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using VideoClassesService.Models;
using VideoClassesService.Services;

namespace VideoClassesService.Hubs
{
    [Authorize]
    public class LiveClassHub : Hub
    {
        private const string ConnectedKey = "TelemetryConnected";
        private const int MaxChatMessageLength = 2000;
        private readonly LiveClassService _liveClassService;
        private readonly ILogger<LiveClassHub> _logger;

        public LiveClassHub(LiveClassService liveClassService, ILogger<LiveClassHub> logger)
        {
            _liveClassService = liveClassService;
            _logger = logger;
        }

        private string? GetUserId() =>
            Context.User?.FindFirst("userId")?.Value ??
            Context.User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        private string GetUserName() => Context.User?.FindFirst(System.Security.Claims.ClaimTypes.Name)?.Value ?? "Unknown";
        private bool IsAdmin() => Context.User != null &&
            (Context.User.IsInRole("Admin") || Context.User.IsInRole("SuperAdmin"));

        public override async Task OnConnectedAsync()
        {
            var userId = GetUserId();
            if (string.IsNullOrWhiteSpace(userId))
            {
                _logger.LogWarning("Rejected LiveClassHub connection {ConnectionId}: missing userId claim.", Context.ConnectionId);
                Context.Abort();
                return;
            }

            Context.Items[ConnectedKey] = true;
            ExamPlatformTelemetry.RecordSignalRConnectionDelta("liveclass", 1);

            _logger.LogInformation("User {UserId} connected to live class hub", userId);
            await base.OnConnectedAsync();
        }

        public override async Task OnDisconnectedAsync(Exception? exception)
        {
            if (Context.Items.TryGetValue("JoinedRooms", out var rawRooms) && rawRooms is HashSet<string> rooms)
            {
                var userId = GetUserId();
                var userName = GetUserName();
                foreach (var roomId in rooms.ToList())
                {
                    await Groups.RemoveFromGroupAsync(Context.ConnectionId, $"liveclass_{roomId}");
                    await Clients.Group($"liveclass_{roomId}").SendAsync("UserLeft", new
                    {
                        userId,
                        userName,
                        timestamp = DateTime.UtcNow
                    });
                }
                rooms.Clear();
            }

            if (Context.Items.Remove(ConnectedKey))
            {
                ExamPlatformTelemetry.RecordSignalRConnectionDelta("liveclass", -1);
            }

            await base.OnDisconnectedAsync(exception);
        }

        private async Task<LiveClass> AuthorizeRoomAccessAsync(string liveClassId, bool requireActiveSession = false)
        {
            var userId = GetUserId();
            if (string.IsNullOrWhiteSpace(userId))
                throw new HubException("Unauthorized connection.");

            var (allowed, reason, liveClass) = await _liveClassService.CanUserAccessLiveClassAsync(
                liveClassId,
                userId,
                IsAdmin());

            if (!allowed || liveClass == null)
                throw new HubException(reason ?? "Access denied.");

            if (requireActiveSession && liveClass.Status is LiveClassStatus.Completed or LiveClassStatus.Cancelled)
                throw new HubException("This live class session is closed.");

            return liveClass;
        }

        public async Task JoinClass(string liveClassId)
        {
            var userId = GetUserId()!;
            var liveClass = await AuthorizeRoomAccessAsync(liveClassId);

            if (!IsAdmin() && !string.Equals(liveClass.InstructorId, userId, StringComparison.Ordinal))
            {
                var joined = await _liveClassService.JoinLiveClassAsync(liveClass.Id, userId);
                if (!joined)
                    throw new HubException("Live class has reached maximum attendee capacity or is closed.");
            }

            await Groups.AddToGroupAsync(Context.ConnectionId, $"liveclass_{liveClass.Id}");
            var joinedRooms = Context.Items.TryGetValue("JoinedRooms", out var existingObj) && existingObj is HashSet<string> set
                ? set
                : (HashSet<string>)(Context.Items["JoinedRooms"] = new HashSet<string>(StringComparer.Ordinal));
            joinedRooms.Add(liveClass.Id);

            await Clients.Group($"liveclass_{liveClass.Id}").SendAsync("UserJoined", new
            {
                userId,
                userName = GetUserName(),
                timestamp = DateTime.UtcNow
            });
        }

        public async Task LeaveClass(string liveClassId)
        {
            if (string.IsNullOrWhiteSpace(liveClassId)) return;
            var joinedRooms = Context.Items.TryGetValue("JoinedRooms", out var existingObj) ? existingObj as HashSet<string> : null;
            if (joinedRooms == null || !joinedRooms.Remove(liveClassId))
                return;

            await Groups.RemoveFromGroupAsync(Context.ConnectionId, $"liveclass_{liveClassId}");

            await Clients.Group($"liveclass_{liveClassId}").SendAsync("UserLeft", new
            {
                userId = GetUserId(),
                userName = GetUserName(),
                timestamp = DateTime.UtcNow
            });
        }

        public async Task SendMessage(string liveClassId, string message)
        {
            var trimmed = message?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(trimmed) || trimmed.Length > MaxChatMessageLength)
                throw new HubException($"Chat messages must be between 1 and {MaxChatMessageLength} characters.");

            var liveClass = await AuthorizeRoomAccessAsync(liveClassId, requireActiveSession: true);
            if (!liveClass.EnableChat)
                throw new HubException("Chat is disabled for this live class.");

            var chatMessage = new ChatMessage
            {
                SenderId = GetUserId()!,
                SenderName = GetUserName(),
                Message = trimmed,
                Timestamp = DateTime.UtcNow,
                Type = MessageType.Text
            };

            await _liveClassService.AddChatMessageAsync(liveClass.Id, chatMessage);
            await Clients.Group($"liveclass_{liveClass.Id}").SendAsync("NewMessage", chatMessage);
        }

        public async Task RaiseHand(string liveClassId)
        {
            var liveClass = await AuthorizeRoomAccessAsync(liveClassId, requireActiveSession: true);
            if (!liveClass.EnableQA)
                throw new HubException("Q&A / raise hand is disabled for this live class.");

            var userId = GetUserId()!;
            var userName = GetUserName();

            var chatMessage = new ChatMessage
            {
                SenderId = userId,
                SenderName = userName,
                Message = "Raised hand",
                Timestamp = DateTime.UtcNow,
                Type = MessageType.RaisedHand
            };

            await _liveClassService.AddChatMessageAsync(liveClass.Id, chatMessage);

            await Clients.Group($"liveclass_{liveClass.Id}").SendAsync("HandRaised", new
            {
                userId,
                userName,
                timestamp = DateTime.UtcNow
            });
        }

        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task CreatePoll(string liveClassId, Poll poll)
        {
            var liveClass = await AuthorizeRoomAccessAsync(liveClassId, requireActiveSession: true);
            if (!IsAdmin() && !string.Equals(liveClass.InstructorId, GetUserId(), StringComparison.Ordinal))
                throw new HubException("Only the class instructor or admin can create polls.");
            if (poll == null || string.IsNullOrWhiteSpace(poll.Question) || poll.Options.Count < 2)
                throw new HubException("Poll must include a question and at least 2 options.");

            await _liveClassService.CreatePollAsync(liveClass.Id, poll);
            await Clients.Group($"liveclass_{liveClass.Id}").SendAsync("NewPoll", poll);
        }

        public async Task VotePoll(string liveClassId, string pollId, string optionId)
        {
            var liveClass = await AuthorizeRoomAccessAsync(liveClassId, requireActiveSession: true);
            var userId = GetUserId()!;
            var success = await _liveClassService.VotePollAsync(liveClass.Id, pollId, optionId, userId);

            if (success)
            {
                var refreshed = await _liveClassService.GetLiveClassAsync(liveClass.Id);
                var poll = refreshed?.Polls.FirstOrDefault(p => p.Id == pollId);

                await Clients.Group($"liveclass_{liveClass.Id}").SendAsync("PollUpdated", poll);
            }
        }

        [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
        public async Task ShareScreen(string liveClassId, bool isSharing)
        {
            var liveClass = await AuthorizeRoomAccessAsync(liveClassId, requireActiveSession: true);
            if (!IsAdmin() && !string.Equals(liveClass.InstructorId, GetUserId(), StringComparison.Ordinal))
                throw new HubException("Only the class instructor or admin can share screen.");

            await Clients.Group($"liveclass_{liveClass.Id}").SendAsync("ScreenShareUpdate", new
            {
                userId = GetUserId(),
                userName = GetUserName(),
                isSharing,
                timestamp = DateTime.UtcNow
            });
        }
    }
}
