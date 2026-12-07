using ExamPlatform.BuildingBlocks.Abstractions;
using MongoDB.Driver;
using VideoClassesService.Models;

namespace VideoClassesService.Services
{
    public interface IVideoCoursePaymentHandler
    {
        Task<(bool Success, string Message)> DebitForVideoCourseAsync(
            string userId, string courseId, string courseTitle, decimal price);
    }

    public class ProgressTrackingService
    {
        private readonly MongoDbService _mongoDb;
        private readonly ILogger<ProgressTrackingService> _logger;
        private readonly IVideoCoursePaymentHandler? _paymentHandler;
        private readonly IStudyActivityRecorderPort? _studyRecorder;

        public ProgressTrackingService(
            MongoDbService mongoDb,
            ILogger<ProgressTrackingService> logger,
            IVideoCoursePaymentHandler? paymentHandler = null,
            IStudyActivityRecorderPort? studyRecorder = null)
        {
            _mongoDb = mongoDb;
            _logger = logger;
            _paymentHandler = paymentHandler;
            _studyRecorder = studyRecorder;
        }

        private async Task<int> CountCourseLessonsAsync(string courseId)
        {
            var chapterIds = await _mongoDb.Chapters
                .Find(c => c.CourseId == courseId)
                .Project(c => c.Id)
                .ToListAsync();

            if (chapterIds.Count == 0) return 0;

            return (int)await _mongoDb.Lessons
                .CountDocumentsAsync(l => chapterIds.Contains(l.ChapterId));
        }

        public async Task<StudentProgress> EnrollStudentAsync(string studentId, string courseId)
        {
            var existing = await GetStudentProgressAsync(studentId, courseId);
            if (existing != null)
            {
                return existing;
            }

            var course = await _mongoDb.Courses.Find(c => c.Id == courseId).FirstOrDefaultAsync();
            if (course == null || course.Status != CourseStatus.Published)
                throw new InvalidOperationException("Video course not found or is not published.");

            if (!course.IsFree)
            {
                if (!course.Price.HasValue || course.Price.Value <= 0 || _paymentHandler == null)
                    throw new InvalidOperationException("Paid video course enrollment requires a configured payment handler and valid price.");

                var (paid, payMessage) = await _paymentHandler.DebitForVideoCourseAsync(
                    studentId, courseId, course.Title, course.Price.Value);
                if (!paid)
                    throw new InvalidOperationException(payMessage);
            }

            int totalLessons = await CountCourseLessonsAsync(courseId);

            var progress = new StudentProgress
            {
                StudentId = studentId,
                CourseId = courseId,
                TotalLessons = totalLessons,
                EnrolledAt = DateTime.UtcNow,
                LastAccessedAt = DateTime.UtcNow
            };

            try
            {
                await _mongoDb.StudentProgress.InsertOneAsync(progress);
            }
            catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
            {
                var duplicate = await GetStudentProgressAsync(studentId, courseId);
                if (duplicate != null) return duplicate;
                throw;
            }

            var update = Builders<Course>.Update.Inc(c => c.TotalStudentsEnrolled, 1);
            await _mongoDb.Courses.UpdateOneAsync(c => c.Id == courseId, update);

            return progress;
        }

        public async Task<StudentProgress?> GetStudentProgressAsync(string studentId, string courseId)
        {
            return await _mongoDb.StudentProgress
                .Find(p => p.StudentId == studentId && p.CourseId == courseId)
                .FirstOrDefaultAsync();
        }

        public async Task<List<StudentProgress>> GetStudentCoursesAsync(string studentId)
        {
            return await _mongoDb.StudentProgress
                .Find(p => p.StudentId == studentId)
                .SortByDescending(p => p.LastAccessedAt)
                .ToListAsync();
        }

        private async Task<bool> IsLessonInCourseAsync(string courseId, string lessonId)
        {
            if (string.IsNullOrWhiteSpace(courseId) || string.IsNullOrWhiteSpace(lessonId))
                return false;
            var lesson = await _mongoDb.Lessons.Find(l => l.Id == lessonId).FirstOrDefaultAsync();
            if (lesson == null) return false;
            return await _mongoDb.Chapters.Find(c => c.Id == lesson.ChapterId && c.CourseId == courseId).AnyAsync();
        }

        public async Task<bool> UpdateLessonProgressAsync(
            string studentId,
            string courseId,
            string lessonId,
            int watchedSeconds,
            int totalSeconds)
        {
            if (lessonId.Contains('.') || lessonId.Contains('$') || !await IsLessonInCourseAsync(courseId, lessonId))
                return false;

            var progress = await GetStudentProgressAsync(studentId, courseId);
            if (progress == null)
            {
                var course = await _mongoDb.Courses.Find(c => c.Id == courseId).FirstOrDefaultAsync();
                if (course == null || course.Status != CourseStatus.Published || !course.IsFree)
                    return false;

                progress = await EnrollStudentAsync(studentId, courseId);
            }

            int totalLessons = await CountCourseLessonsAsync(courseId);
            if (totalLessons > 0)
                progress.TotalLessons = totalLessons;

            var lessonProgress = progress.LessonProgress.GetValueOrDefault(lessonId, new LessonProgress
            {
                LessonId = lessonId,
                TotalSeconds = totalSeconds
            });

            lessonProgress.WatchedSeconds = Math.Max(lessonProgress.WatchedSeconds, watchedSeconds);
            lessonProgress.TotalSeconds = totalSeconds > 0 ? totalSeconds : lessonProgress.TotalSeconds;
            lessonProgress.ProgressPercentage = lessonProgress.TotalSeconds > 0
                ? Math.Min(100.0, (lessonProgress.WatchedSeconds / (double)lessonProgress.TotalSeconds) * 100)
                : 100.0;
            lessonProgress.LastWatchedAt = DateTime.UtcNow;

            if (lessonProgress.ProgressPercentage >= 90 && !lessonProgress.IsCompleted)
            {
                lessonProgress.IsCompleted = true;
                lessonProgress.CompletedAt = DateTime.UtcNow;

                if (_studyRecorder != null && !string.IsNullOrWhiteSpace(studentId))
                {
                    await _studyRecorder.RecordPlatformActivityAsync(new RecordPlatformActivityCommand(
                        UserId: studentId,
                        EventType: "VideoWatched",
                        SourceModule: "VideoClassesService",
                        SourceEntityId: lessonId,
                        CourseId: courseId,
                        DurationSeconds: Math.Clamp(watchedSeconds, 60, 7200),
                        DedupeKey: $"video_lesson_done:{studentId}:{courseId}:{lessonId}"));
                }
            }

            // Update only this lesson's key atomically so parallel updates on other lessons do not overwrite notes/bookmarks/other lessons.
            var updateLesson = Builders<StudentProgress>.Update
                .Set($"LessonProgress.{lessonId}", lessonProgress)
                .Set(p => p.TotalLessons, progress.TotalLessons)
                .Set(p => p.LastAccessedAt, DateTime.UtcNow)
                .Set(p => p.CurrentLessonId, lessonId);

            var updatedDoc = await _mongoDb.StudentProgress.FindOneAndUpdateAsync(
                p => p.StudentId == studentId && p.CourseId == courseId,
                updateLesson,
                new FindOneAndUpdateOptions<StudentProgress> { ReturnDocument = ReturnDocument.After });

            if (updatedDoc == null) return false;

            int completedCount = updatedDoc.LessonProgress.Values.Count(lp => lp.IsCompleted);
            double completionPct = updatedDoc.TotalLessons > 0
                ? Math.Min(100.0, Math.Round((completedCount / (double)updatedDoc.TotalLessons) * 100, 2))
                : (lessonProgress.IsCompleted ? 100.0 : lessonProgress.ProgressPercentage);

            await _mongoDb.StudentProgress.UpdateOneAsync(
                p => p.Id == updatedDoc.Id,
                Builders<StudentProgress>.Update
                    .Set(p => p.TotalLessonsCompleted, completedCount)
                    .Set(p => p.CompletionPercentage, completionPct));

            return true;
        }

        public async Task<bool> AddNoteAsync(string studentId, string courseId, string lessonId, Note note)
        {
            if (lessonId.Contains('.') || lessonId.Contains('$') || !await IsLessonInCourseAsync(courseId, lessonId))
                return false;

            var progress = await GetStudentProgressAsync(studentId, courseId);
            if (progress == null) return false;

            UpdateDefinition<StudentProgress> update = progress.LessonProgress.ContainsKey(lessonId)
                ? Builders<StudentProgress>.Update.Push($"LessonProgress.{lessonId}.Notes", note)
                : Builders<StudentProgress>.Update.Set($"LessonProgress.{lessonId}", new LessonProgress
                {
                    LessonId = lessonId,
                    Notes = new List<Note> { note }
                });

            var result = await _mongoDb.StudentProgress.UpdateOneAsync(p => p.StudentId == studentId && p.CourseId == courseId, update);
            return result.MatchedCount > 0;
        }

        public async Task<bool> AddBookmarkAsync(string studentId, string courseId, string lessonId, int timestamp)
        {
            if (lessonId.Contains('.') || lessonId.Contains('$') || !await IsLessonInCourseAsync(courseId, lessonId))
                return false;

            var progress = await GetStudentProgressAsync(studentId, courseId);
            if (progress == null) return false;

            UpdateDefinition<StudentProgress> update = progress.LessonProgress.ContainsKey(lessonId)
                ? Builders<StudentProgress>.Update.AddToSet($"LessonProgress.{lessonId}.Bookmarks", timestamp)
                : Builders<StudentProgress>.Update.Set($"LessonProgress.{lessonId}", new LessonProgress
                {
                    LessonId = lessonId,
                    Bookmarks = new List<int> { timestamp }
                });

            var result = await _mongoDb.StudentProgress.UpdateOneAsync(p => p.StudentId == studentId && p.CourseId == courseId, update);
            return result.MatchedCount > 0;
        }

        public async Task<bool> RateCourseAsync(string studentId, string courseId, int rating, string? review)
        {
            if (rating < 1 || rating > 5) return false;

            var progress = await GetStudentProgressAsync(studentId, courseId);
            if (progress == null) return false;

            var oldRating = progress.Rating;
            var update = Builders<StudentProgress>.Update
                .Set(p => p.Rating, rating)
                .Set(p => p.Review, review);

            await _mongoDb.StudentProgress.UpdateOneAsync(p => p.StudentId == studentId && p.CourseId == courseId, update);

            var course = await _mongoDb.Courses.Find(c => c.Id == courseId).FirstOrDefaultAsync();
            if (course != null)
            {
                if (oldRating.HasValue && course.TotalRatings > 0)
                {
                    course.AverageRating = ((course.AverageRating * course.TotalRatings) - oldRating.Value + rating) / course.TotalRatings;
                }
                else
                {
                    course.TotalRatings++;
                    course.AverageRating = ((course.AverageRating * (course.TotalRatings - 1)) + rating) / course.TotalRatings;
                }

                var courseUpdate = Builders<Course>.Update
                    .Set(c => c.AverageRating, Math.Round(course.AverageRating, 2))
                    .Set(c => c.TotalRatings, course.TotalRatings);

                await _mongoDb.Courses.UpdateOneAsync(c => c.Id == courseId, courseUpdate);
            }

            return true;
        }
    }
}
