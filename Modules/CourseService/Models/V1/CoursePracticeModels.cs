using System.Security.Cryptography;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace CourseService.Models.V1;

[BsonIgnoreExtraElements]
public class CoursePracticeTestSession
{
    [BsonId]
    [BsonRepresentation(BsonType.String)]
    public string Id { get; set; } = Guid.NewGuid().ToString();

    public string SessionId { get; set; } = $"PRC-{RandomNumberGenerator.GetInt32(100_000, 1_000_000)}";
    public string CourseId { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;

    public string? SubjectId { get; set; }
    public List<string> SubjectIds { get; set; } = new();
    public string? SubjectName { get; set; }
    public string? TopicId { get; set; }
    public List<string> TopicIds { get; set; } = new();
    public string? TopicName { get; set; }
    public string? DifficultyId { get; set; }

    public string Status { get; set; } = "InProgress"; // InProgress | Completed
    public string DefaultLanguage { get; set; } = "en";
    public Dictionary<string, string> QuestionLanguagePreferences { get; set; } = new();
    public int TotalQuestions { get; set; }
    public int CorrectCount { get; set; }
    public int Score { get; set; }
    public int MaxScore { get; set; }
    public double Percentage { get; set; }

    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? SubmittedAtUtc { get; set; }

    public List<CoursePracticeQuestionItem> Items { get; set; } = new();
}

[BsonIgnoreExtraElements]
public class CoursePracticeQuestionItem
{
    public string QuestionId { get; set; } = string.Empty;
    public int QuestionNo { get; set; }
    public string QuestionText { get; set; } = string.Empty;
    public string? QuestionTextHi { get; set; }
    public string? Instructions { get; set; }
    public string? InstructionsHi { get; set; }
    public List<string> AvailableLanguages { get; set; } = new() { "en" };
    public string Type { get; set; } = "MCQ";
    public List<CoursePracticeOptionItem> Options { get; set; } = new();
    public string? CodeSnippet { get; set; }
    public string? ImageUrl { get; set; }

    // Stored server-side; stripped from student API responses until SubmittedAtUtc != null
    public string? CorrectAnswer { get; set; }
    public List<string> CorrectOptions { get; set; } = new();
    public string? Explanation { get; set; }
    public string? ExplanationHi { get; set; }
    public double Marks { get; set; } = 1.0;
    public double NegativeMarks { get; set; } = 0.0;
    public double EarnedMarks { get; set; } = 0.0;

    // Student submitted state
    public string? SelectedOption { get; set; }
    public List<string> SelectedOptions { get; set; } = new();
    public string? TextAnswer { get; set; }
    public bool IsCorrect { get; set; }
}

public class CoursePracticeOptionItem
{
    public string Id { get; set; } = string.Empty;
    public int OptionNo { get; set; }
    public string Text { get; set; } = string.Empty;
    public string? TextHi { get; set; }
}

public class StartCoursePracticeRequest
{
    public string? SubjectId { get; set; }
    public List<string>? SubjectIds { get; set; }
    public string? TopicId { get; set; }
    public List<string>? TopicIds { get; set; }
    public string? DifficultyId { get; set; }
    public int QuestionCount { get; set; } = 10;
    public string? Language { get; set; }
}

public class SubmitCoursePracticeAnswerItem
{
    public string QuestionId { get; set; } = string.Empty;
    public string? SelectedOption { get; set; }
    public List<string> SelectedOptions { get; set; } = new();
    public string? TextAnswer { get; set; }
}

public class SubmitCoursePracticeRequest
{
    public List<SubmitCoursePracticeAnswerItem> Answers { get; set; } = new();
}
