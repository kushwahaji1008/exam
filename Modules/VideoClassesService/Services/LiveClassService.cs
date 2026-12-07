using ExamPlatform.BuildingBlocks.Security;
using MongoDB.Driver;
using VideoClassesService.Models;

namespace VideoClassesService.Services
{
    public class LiveClassService
    {
        private readonly MongoDbService _mongoDb;
        private readonly ILogger<LiveClassService> _logger;

        public LiveClassService(MongoDbService mongoDb, ILogger<LiveClassService> logger)
        {
            _mongoDb = mongoDb;
            _logger = logger;
        }

        public async Task<LiveClass> CreateLiveClassAsync(LiveClass liveClass)
        {
            await _mongoDb.LiveClasses.InsertOneAsync(liveClass);

            // Update lesson
            var update = Builders<Lesson>.Update
                .Set(l => l.ScheduledStartTime, liveClass.ScheduledStartTime)
                .Set(l => l.ScheduledEndTime, liveClass.ScheduledStartTime.AddMinutes(60)); // Default 1 hour

            await _mongoDb.Lessons.UpdateOneAsync(l => l.Id == liveClass.LessonId, update);

            return liveClass;
        }

        public async Task<LiveClass?> GetLiveClassAsync(string liveClassId)
        {
            return await _mongoDb.LiveClasses.Find(l => l.Id == liveClassId).FirstOrDefaultAsync();
        }

        public async Task<LiveClass?> GetLiveClassByLessonAsync(string lessonId)
        {
            return await _mongoDb.LiveClasses.Find(l => l.LessonId == lessonId).FirstOrDefaultAsync();
        }

        public async Task<List<LiveClass>> GetUpcomingLiveClassesAsync()
        {
            var now = DateTime.UtcNow;
            return await _mongoDb.LiveClasses
                .Find(l => l.Status == LiveClassStatus.Scheduled && l.ScheduledStartTime > now)
                .SortBy(l => l.ScheduledStartTime)
                .ToListAsync();
        }

        public async Task<List<LiveClass>> GetActiveLiveClassesAsync()
        {
            return await _mongoDb.LiveClasses
                .Find(l => l.Status == LiveClassStatus.Live)
                .ToListAsync();
        }

        public async Task<bool> StartLiveClassAsync(string liveClassId)
        {
            var update = Builders<LiveClass>.Update
                .Set(l => l.Status, LiveClassStatus.Live)
                .Set(l => l.ActualStartTime, DateTime.UtcNow);

            var result = await _mongoDb.LiveClasses.UpdateOneAsync(l => l.Id == liveClassId, update);

            if (result.ModifiedCount > 0)
            {
                var liveClass = await GetLiveClassAsync(liveClassId);
                if (liveClass != null)
                {
                    var lessonUpdate = Builders<Lesson>.Update.Set(l => l.IsLive, true);
                    await _mongoDb.Lessons.UpdateOneAsync(l => l.Id == liveClass.LessonId, lessonUpdate);
                }
            }

            return result.ModifiedCount > 0;
        }

        public async Task<bool> EndLiveClassAsync(string liveClassId, string? recordingUrl)
        {
            string? normalizedRecordingUrl = null;
            if (!string.IsNullOrWhiteSpace(recordingUrl))
            {
                normalizedRecordingUrl = YouTubeUrlHelper.RequireValidWatchUrl(
                    recordingUrl,
                    nameof(LiveClass.RecordingUrl));
            }

            var update = Builders<LiveClass>.Update
                .Set(l => l.Status, LiveClassStatus.Completed)
                .Set(l => l.EndTime, DateTime.UtcNow)
                .Set(l => l.RecordingUrl, normalizedRecordingUrl);

            var result = await _mongoDb.LiveClasses.UpdateOneAsync(l => l.Id == liveClassId, update);

            if (result.ModifiedCount > 0)
            {
                var liveClass = await GetLiveClassAsync(liveClassId);
                if (liveClass != null)
                {
                    var lessonUpdate = Builders<Lesson>.Update
                        .Set(l => l.IsLive, false)
                        .Set(l => l.RecordingUrl, normalizedRecordingUrl);
                    await _mongoDb.Lessons.UpdateOneAsync(l => l.Id == liveClass.LessonId, lessonUpdate);
                }
            }

            return result.ModifiedCount > 0;
        }

        public async Task<(bool Allowed, string? Reason, LiveClass? LiveClass)> CanUserAccessLiveClassAsync(
            string liveClassId,
            string userId,
            bool isStaff)
        {
            if (string.IsNullOrWhiteSpace(liveClassId) || string.IsNullOrWhiteSpace(userId))
                return (false, "Invalid live class or user identifier.", null);

            var liveClass = await GetLiveClassAsync(liveClassId);
            if (liveClass == null)
                return (false, "Live class not found.", null);

            if (liveClass.Status == LiveClassStatus.Cancelled)
                return (false, "This live class has been cancelled.", liveClass);

            if (isStaff || string.Equals(liveClass.InstructorId, userId, StringComparison.Ordinal))
                return (true, null, liveClass);

            if (!string.IsNullOrWhiteSpace(liveClass.LessonId))
            {
                var lesson = await _mongoDb.Lessons.Find(l => l.Id == liveClass.LessonId).FirstOrDefaultAsync();
                if (lesson != null && !string.IsNullOrWhiteSpace(lesson.ChapterId))
                {
                    var chapter = await _mongoDb.Chapters.Find(c => c.Id == lesson.ChapterId).FirstOrDefaultAsync();
                    if (chapter != null && !string.IsNullOrWhiteSpace(chapter.CourseId))
                    {
                        var course = await _mongoDb.Courses.Find(c => c.Id == chapter.CourseId).FirstOrDefaultAsync();
                        if (course != null && !course.IsFree)
                        {
                            var isEnrolled = await _mongoDb.StudentProgress
                                .Find(p => p.StudentId == userId && p.CourseId == course.Id)
                                .AnyAsync();

                            if (!isEnrolled)
                                return (false, "Paid course enrollment is required to join this live class.", liveClass);
                        }
                    }
                }
            }

            return (true, null, liveClass);
        }

        public async Task<bool> JoinLiveClassAsync(string liveClassId, string studentId)
        {
            var liveClass = await GetLiveClassAsync(liveClassId);
            if (liveClass == null || liveClass.Status == LiveClassStatus.Cancelled) return false;

            if (liveClass.AttendeeIds.Contains(studentId))
            {
                return true; // Already joined
            }

            if (liveClass.AttendeeIds.Count >= liveClass.MaxAttendees)
            {
                return false; // Full
            }

            var fb = Builders<LiveClass>.Filter;
            var filter = fb.And(
                fb.Eq(l => l.Id, liveClassId),
                fb.Ne(l => l.Status, LiveClassStatus.Cancelled),
                fb.Or(
                    fb.AnyEq(l => l.AttendeeIds, studentId),
                    fb.SizeLt(l => l.AttendeeIds, liveClass.MaxAttendees)));

            var update = Builders<LiveClass>.Update.AddToSet(l => l.AttendeeIds, studentId);
            var result = await _mongoDb.LiveClasses.UpdateOneAsync(filter, update);

            return result.MatchedCount > 0;
        }

        public async Task<bool> AddChatMessageAsync(string liveClassId, ChatMessage message)
        {
            var record = new LiveClassChatRecord
            {
                Id = message.Id,
                LiveClassId = liveClassId,
                SenderId = message.SenderId,
                SenderName = message.SenderName,
                Message = message.Message,
                Timestamp = message.Timestamp,
                Type = message.Type
            };
            await _mongoDb.LiveClassMessages.InsertOneAsync(record);

            var update = Builders<LiveClass>.Update.PushEach(
                l => l.ChatMessages,
                new[] { message },
                slice: -200);
            var result = await _mongoDb.LiveClasses.UpdateOneAsync(l => l.Id == liveClassId, update);
            return result.ModifiedCount > 0;
        }

        public async Task<bool> CreatePollAsync(string liveClassId, Poll poll)
        {
            var update = Builders<LiveClass>.Update.Push(l => l.Polls, poll);
            var result = await _mongoDb.LiveClasses.UpdateOneAsync(l => l.Id == liveClassId, update);
            return result.ModifiedCount > 0;
        }

        public async Task<bool> VotePollAsync(string liveClassId, string pollId, string optionId, string studentId)
        {
            var liveClass = await GetLiveClassAsync(liveClassId);
            if (liveClass == null) return false;

            var poll = liveClass.Polls.FirstOrDefault(p => p.Id == pollId);
            if (poll == null || !poll.IsActive) return false;

            var option = poll.Options.FirstOrDefault(o => o.Id == optionId);
            if (option == null) return false;

            // FIX: Remove previous vote first (using LINQ for correctness, not nested foreach)
            var previousVote = poll.Options.FirstOrDefault(o => o.VotedBy.Contains(studentId));
            if (previousVote != null)
            {
                previousVote.VotedBy.Remove(studentId);
                previousVote.Votes = Math.Max(0, previousVote.Votes - 1); // Guard: never go below 0
            }

            // Add vote to new option (only if not already the same)
            if (previousVote?.Id != optionId)
            {
                option.VotedBy.Add(studentId);
                option.Votes++;
            }

            var fb = Builders<LiveClass>.Filter;
            var pollFilter = fb.And(
                fb.Eq(l => l.Id, liveClassId),
                fb.ElemMatch(l => l.Polls, p => p.Id == pollId && p.IsActive));
            var update = Builders<LiveClass>.Update.Set("Polls.$.Options", poll.Options);
            var result = await _mongoDb.LiveClasses.UpdateOneAsync(pollFilter, update);

            return result.MatchedCount > 0;
        }
    }
}