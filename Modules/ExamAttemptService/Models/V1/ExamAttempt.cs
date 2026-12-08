using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using System.ComponentModel.DataAnnotations;
using ExamPlatform.BuildingBlocks.Security;

namespace ExamAttemptService.Models
{
    #region Entities (Database Models)

    [BsonIgnoreExtraElements]
    public class ExamAttempt : IOwnedResource
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = Guid.NewGuid().ToString();

        [BsonIgnore]
        string? IOwnedResource.OwnerId => StudentId;

        [Required]
        public string ExamId { get; set; } = string.Empty;

        [Required]
        public string StudentId { get; set; } = string.Empty;

        public string StudentName { get; set; } = string.Empty;

        // Lifecycle & Timing
        public DateTime StartedAt { get; set; } = DateTime.UtcNow;
        public DateTime? ExpiresAt { get; set; }
        public DateTime? ScheduledEndTime { get; set; }
        public int BaseDurationMinutes { get; set; } = 60;
        public int GracePeriodMinutes { get; set; } = 0;
        public bool AutoSubmitOnExpiry { get; set; } = true;
        public DateTime? SubmittedAt { get; set; }
        public DateTime? ActualEndTime { get; set; }
        public DateTime? LastSyncedAt { get; set; }

        // Pause/Resume tracking
        public DateTime? LastPausedAt { get; set; }
        public int TotalPausedSeconds { get; set; } = 0;

        // Admin overrides
        public int ExtraTimeGrantedMinutes { get; set; } = 0;
        public string? TerminationReason { get; set; }
        public string? InvalidationReason { get; set; }

        public AttemptStatus Status { get; set; } = AttemptStatus.InProgress;

        // Frozen Question Snapshot (closes cross-exam question injection)
        public List<string> AllowedQuestionIds { get; set; } = new();

        // Multilingual Examination Preferences (per-attempt default + per-question overrides)
        public string DefaultLanguage { get; set; } = "en";
        public Dictionary<string, string> QuestionLanguagePreferences { get; set; } = new();

        // Examination Data
        public List<Answer> Answers { get; set; } = new();
        public Dictionary<string, bool> QuestionFlags { get; set; } = new();

        // Navigation tracking
        public HashSet<string> VisitedQuestions { get; set; } = new();
        public Dictionary<string, int> QuestionTimeSpentSeconds { get; set; } = new();

        // Evaluation
        public int TimeSpentMinutes { get; set; }
        public double? Score { get; set; }
        public double? Percentage { get; set; }
        public string? Result { get; set; }
        public bool AutoSubmitted { get; set; } = false;

        // Advanced Activity Logging
        public List<AttemptEvent> ActivityLog { get; set; } = new();
    }

    [BsonIgnoreExtraElements]
    public class AttemptResponse
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = Guid.NewGuid().ToString();

        [Required]
        public string AttemptId { get; set; } = string.Empty;

        [Required]
        public string StudentId { get; set; } = string.Empty;

        [Required]
        public string ExamId { get; set; } = string.Empty;

        [Required]
        public string QuestionId { get; set; } = string.Empty;

        public string? SelectedOption { get; set; }
        public List<string> SelectedOptions { get; set; } = new();
        public string? TextAnswer { get; set; }
        public string? CodeAnswer { get; set; }

        public long Revision { get; set; } = 1;

        [BsonIgnoreIfNull]
        public string? ClientRequestId { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }

    [BsonIgnoreExtraElements]
    public class AttemptActivityLog
    {
        [BsonId]
        [BsonRepresentation(BsonType.String)]
        public string Id { get; set; } = Guid.NewGuid().ToString();

        [Required]
        public string AttemptId { get; set; } = string.Empty;

        public string StudentId { get; set; } = string.Empty;
        public string ExamId { get; set; } = string.Empty;
        public EventType Type { get; set; }
        public string Description { get; set; } = string.Empty;
        public string? QuestionId { get; set; }
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    }

    public class Answer
    {
        public string QuestionId { get; set; } = string.Empty;
        public string? SelectedOption { get; set; }
        public List<string> SelectedOptions { get; set; } = new();
        public string? TextAnswer { get; set; }
        public string? CodeAnswer { get; set; }
        public DateTime? AnsweredAt { get; set; }
        public DateTime? LastModifiedAt { get; set; }

        public bool IsCorrect { get; set; } = false;
        public double MarksAwarded { get; set; } = 0;
    }

    public class AttemptEvent
    {
        public EventType Type { get; set; }
        public string Description { get; set; } = string.Empty;
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
        public string? QuestionId { get; set; }
    }

    #endregion

    #region Enums

    public enum AttemptStatus
    {
        NotStarted,
        InProgress,
        Paused,
        Submitted,
        Evaluated,
        Expired,
        Terminated,
        Invalidated,
        Submitting
    }

    public enum EventType
    {
        Started,
        Paused,
        Resumed,
        Submitted,
        ForceSubmitted,
        Terminated,
        Invalidated,
        Restored,
        TimeExtended,
        AnswerSaved,
        FlagToggled,
        Navigation,
        WindowBlurred,
        WindowFocused,
        Disconnected,
        Reconnected,
        Sync
    }

    #endregion

    #region Request DTOs

    public class StartExamRequest
    {
        [Required]
        public string ExamId { get; set; } = string.Empty;
    }

    public class SubmitAnswerRequest
    {
        public string? SelectedOption { get; set; }
        public List<string> SelectedOptions { get; set; } = new();
        public string? TextAnswer { get; set; }
        public string? CodeAnswer { get; set; }
        public long? Revision { get; set; }
        public string? ClientRequestId { get; set; }
        public int? TimeSpentSecondsDelta { get; set; }
    }

    public class SaveResponseRequest
    {
        public string? SelectedOption { get; set; }
        public List<string> SelectedOptions { get; set; } = new();
        public string? TextAnswer { get; set; }
        public string? CodeAnswer { get; set; }
        public long? Revision { get; set; }
        public string? ClientRequestId { get; set; }
        public int? TimeSpentSecondsDelta { get; set; }
    }

    public class SaveResponseResult
    {
        public bool Success { get; set; }
        public bool Conflict { get; set; }
        public bool IdempotentReplay { get; set; }
        public string Status { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public string QuestionId { get; set; } = string.Empty;
        public long Revision { get; set; }
        public DateTime SavedAtUtc { get; set; }
        public int TimeRemainingSeconds { get; set; }
    }

    public class SubmitExamRequest
    {
        [Required]
        public string AttemptId { get; set; } = string.Empty;
    }

    public class TimerSyncRequest
    {
        public int ClientRemainingSeconds { get; set; }
        public string? CurrentQuestionId { get; set; }
        public int? TimeSpentSecondsDelta { get; set; }
    }

    public class ExtendTimeRequest
    {
        [Required]
        [Range(1, 300)]
        public int ExtraMinutes { get; set; }
        public string Reason { get; set; } = string.Empty;
    }

    public class ActivityLogRequest
    {
        [Required]
        public string Activity { get; set; } = string.Empty;
        public EventType? EventType { get; set; }
        public string? QuestionId { get; set; }
    }

    public class SwitchQuestionLanguageRequest
    {
        [Required] public string Language { get; set; } = "en";
    }

    public class SyncAttemptRequest
    {
        public List<SyncAnswerItem> Answers { get; set; } = new();
        public string? CurrentQuestionId { get; set; }
    }

    public class SyncAnswerItem
    {
        [Required]
        public string QuestionId { get; set; } = string.Empty;
        public string? SelectedOption { get; set; }
        public List<string> SelectedOptions { get; set; } = new();
        public string? TextAnswer { get; set; }
        public string? CodeAnswer { get; set; }
        public int? TimeSpentSecondsDelta { get; set; }
    }

    #endregion

    #region Response & Cross-Service Contracts

    public class AttemptDto
    {
        public string Id { get; set; } = string.Empty;
        public string ExamId { get; set; } = string.Empty;
        public string StudentId { get; set; } = string.Empty;
        public string StudentName { get; set; } = string.Empty;

        public DateTime StartedAt { get; set; }
        public DateTime? SubmittedAt { get; set; }
        public AttemptStatus Status { get; set; }

        public int TimeSpentMinutes { get; set; }
        public int ExtraTimeGrantedMinutes { get; set; }

        public double? Score { get; set; }
        public double? Percentage { get; set; }
        public string? Result { get; set; }

        public int TotalQuestions { get; set; }
        public int AnsweredQuestions { get; set; }
        public int FlaggedQuestions { get; set; }
        public string DefaultLanguage { get; set; } = "en";
        public Dictionary<string, string> QuestionLanguagePreferences { get; set; } = new();
    }

    public class NavigationStateDto
    {
        public string AttemptId { get; set; } = string.Empty;
        public int TotalTimeRemainingSeconds { get; set; }
        public List<QuestionNavigationInfo> Questions { get; set; } = new();
    }

    public class QuestionNavigationInfo
    {
        public string QuestionId { get; set; } = string.Empty;
        public bool IsAnswered { get; set; }
        public bool IsFlagged { get; set; }
        public bool IsVisited { get; set; }
    }

    public class AttemptExamSectionMetadata
    {
        public string Id { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public int OrderIndex { get; set; }
        public double MarksPerQuestion { get; set; } = 1.0;
        public double NegativeMarksPerQuestion { get; set; } = 0.0;
        public List<string> QuestionIds { get; set; } = new();
    }

    public class AttemptExamMetadata
    {
        public string ExamId { get; set; } = string.Empty;
        public int DurationMinutes { get; set; } = 60;
        public string Status { get; set; } = string.Empty;
        public DateTime? ScheduledStartTime { get; set; }
        public DateTime? ScheduledEndTime { get; set; }
        public List<string> QuestionIds { get; set; } = new();
        public List<AttemptExamSectionMetadata> Sections { get; set; } = new();
        public List<string> AllowedStudents { get; set; } = new();
        public List<string> BlockedStudents { get; set; } = new();
        public bool RandomizeQuestions { get; set; }
        public bool EnableAutoSubmit { get; set; } = true;
        public int GracePeriodMinutes { get; set; } = 0;
        public decimal EffectivePrice { get; set; } = 0m;
    }

    public class AttemptQuestionDto
    {
        public string Id { get; set; } = string.Empty;
        public string DisplayQuestionId { get; set; } = string.Empty;
        public string QuestionText { get; set; } = string.Empty;
        public string? QuestionTextHi { get; set; }
        public string? Instructions { get; set; }
        public string? InstructionsHi { get; set; }
        public string ActiveLanguage { get; set; } = "en";
        public List<string> AvailableLanguages { get; set; } = new() { "en" };
        public bool TranslationUnavailable { get; set; }
        public string Type { get; set; } = "MCQ";
        public List<AttemptQuestionOptionDto> Options { get; set; } = new();
        public List<AttemptMatchPairDto>? MatchPairs { get; set; }
        public string? AssertionText { get; set; }
        public string? AssertionTextHi { get; set; }
        public string? ReasonText { get; set; }
        public string? ReasonTextHi { get; set; }
        public string? NumericalUnit { get; set; }
        public string? PassageText { get; set; }
        public string? PassageTextHi { get; set; }
        public string? SectionId { get; set; }
        public string? SectionTitle { get; set; }
        public double Marks { get; set; }
        public double? NegativeMarks { get; set; }
        public string? ImageUrl { get; set; }
        public string? CodeSnippet { get; set; }
    }

    public class AttemptQuestionOptionDto
    {
        public string Id { get; set; } = string.Empty;
        public string DisplayId { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
        public string? TextHi { get; set; }
        public string? ImageUrl { get; set; }
    }

    public class AttemptMatchPairDto
    {
        public string Id { get; set; } = string.Empty;
        public string LeftText { get; set; } = string.Empty;
        public string RightText { get; set; } = string.Empty;
        public string? LeftTextHi { get; set; }
        public string? RightTextHi { get; set; }
    }

    #endregion
}
