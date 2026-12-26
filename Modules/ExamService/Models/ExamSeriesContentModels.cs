using System.Security.Cryptography;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace ExamService.Models;

[BsonIgnoreExtraElements]
public class ExamSeriesMaterial
{
    [BsonId]
    [BsonRepresentation(BsonType.String)]
    public string Id { get; set; } = Guid.NewGuid().ToString();

    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;

    /// <summary>
    /// Supported types: Note, Pdf, Video, StudyMaterial
    /// </summary>
    public string Type { get; set; } = "Note";

    public string ContentUrl { get; set; } = string.Empty;
    public string ContentHtml { get; set; } = string.Empty;
    public int DurationSeconds { get; set; }
    public int OrderIndex { get; set; }
    public string? SectionId { get; set; }
    public bool IsFreePreview { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }
}

public class AddExamSeriesMaterialRequest
{
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Type { get; set; } = "Note";
    public string? ContentUrl { get; set; }
    public string? ContentHtml { get; set; }
    public int DurationSeconds { get; set; }
    public int OrderIndex { get; set; }
    public string? SectionId { get; set; }
    public bool IsFreePreview { get; set; }
}

public class UpdateExamSeriesMaterialRequest
{
    public string? Title { get; set; }
    public string? Description { get; set; }
    public string? Type { get; set; }
    public string? ContentUrl { get; set; }
    public string? ContentHtml { get; set; }
    public int? DurationSeconds { get; set; }
    public int? OrderIndex { get; set; }
    public string? SectionId { get; set; }
    public bool? IsFreePreview { get; set; }
}

public class UpdateSeriesRulesRequest
{
    public int? MaxEnrollments { get; set; }
    public DateTime? AccessStartUtc { get; set; }
    public DateTime? AccessEndUtc { get; set; }
    public bool? RequireEnrollment { get; set; }
    public bool? IsArchived { get; set; }
}

public class SetSeriesExamFreePreviewRequest
{
    public bool IsFreePreview { get; set; }
}

[BsonIgnoreExtraElements]
public class ExamSeriesPracticeSession
{
    [BsonId]
    [BsonRepresentation(BsonType.String)]
    public string Id { get; set; } = Guid.NewGuid().ToString();

    public string SessionId { get; set; } = $"SPR-{RandomNumberGenerator.GetInt32(100_000, 1_000_000)}";
    public string SeriesId { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;

    public string? SubjectId { get; set; }
    public List<string> SubjectIds { get; set; } = new();
    public string? SubjectName { get; set; }
    public string? TopicId { get; set; }
    public List<string> TopicIds { get; set; } = new();
    public string? TopicName { get; set; }
    public string? DifficultyId { get; set; }

    public string Status { get; set; } = "InProgress";
    public int TotalQuestions { get; set; }
    public int CorrectCount { get; set; }
    public int Score { get; set; }
    public int MaxScore { get; set; }
    public double Percentage { get; set; }

    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? SubmittedAtUtc { get; set; }

    public List<ExamSeriesPracticeQuestionItem> Items { get; set; } = new();
}

[BsonIgnoreExtraElements]
public class ExamSeriesPracticeQuestionItem
{
    public string QuestionId { get; set; } = string.Empty;
    public int QuestionNo { get; set; }
    public string QuestionText { get; set; } = string.Empty;
    public string Type { get; set; } = "MCQ";
    public List<ExamSeriesPracticeOptionItem> Options { get; set; } = new();
    public string? CodeSnippet { get; set; }
    public string? ImageUrl { get; set; }

    public string? CorrectAnswer { get; set; }
    public List<string> CorrectOptions { get; set; } = new();
    public string? Explanation { get; set; }

    public string? SelectedOption { get; set; }
    public List<string> SelectedOptions { get; set; } = new();
    public string? TextAnswer { get; set; }
    public bool IsCorrect { get; set; }
}

public class ExamSeriesPracticeOptionItem
{
    public string Id { get; set; } = string.Empty;
    public int OptionNo { get; set; }
    public string Text { get; set; } = string.Empty;
}

public class StartSeriesPracticeRequest
{
    public string? SubjectId { get; set; }
    public List<string>? SubjectIds { get; set; }
    public string? TopicId { get; set; }
    public List<string>? TopicIds { get; set; }
    public string? DifficultyId { get; set; }
    public int QuestionCount { get; set; } = 10;
}

public class SubmitSeriesPracticeAnswerItem
{
    public string QuestionId { get; set; } = string.Empty;
    public string? SelectedOption { get; set; }
    public List<string> SelectedOptions { get; set; } = new();
    public string? TextAnswer { get; set; }
}

public class SubmitSeriesPracticeRequest
{
    public List<SubmitSeriesPracticeAnswerItem> Answers { get; set; } = new();
}
