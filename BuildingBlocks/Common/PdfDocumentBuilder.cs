using System.Reflection;
using System.Text;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace ExamPlatform.BuildingBlocks.Common;

public static class LanguageNormalizer
{
    public const string English = "en";
    public const string Hindi = "hi";

    public static string Normalize(string? lang, string fallback = English)
    {
        if (string.IsNullOrWhiteSpace(lang)) return fallback;
        var clean = lang.Trim().ToLowerInvariant();
        if (clean is "hi" or "hindi" or "hi-in" or "devanagari" or "hin")
            return Hindi;
        if (clean is "en" or "english" or "en-us" or "en-gb" or "en-in" or "eng")
            return English;
        return fallback;
    }

    public static bool IsHindi(string? lang) => Normalize(lang) == Hindi;
}

public sealed class ResponseSheetOptionPdfItem
{
    public string OptionLabel { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public bool IsSelected { get; set; }
    public bool IsCorrect { get; set; }
}

public sealed class ResponseSheetQuestionPdfItem
{
    public int QuestionNumber { get; set; }
    public string DisplayQuestionId { get; set; } = string.Empty;
    public string SectionTitle { get; set; } = string.Empty;
    public string SelectedLanguage { get; set; } = LanguageNormalizer.English;
    public bool TranslationUnavailable { get; set; }
    public string QuestionType { get; set; } = "MCQ";
    public string? Instructions { get; set; }
    public string QuestionText { get; set; } = string.Empty;
    public string? PassageText { get; set; }
    public string? AssertionText { get; set; }
    public string? ReasonText { get; set; }
    public List<ResponseSheetOptionPdfItem> Options { get; set; } = new();
    public string SubmittedAnswerText { get; set; } = "Unattempted";
    public string CorrectAnswerText { get; set; } = string.Empty;
    public double MarksAwarded { get; set; }
    public double MaxMarks { get; set; }
    public bool IsCorrect { get; set; }
    public bool Attempted { get; set; }
    public string? Explanation { get; set; }
}

public sealed class ResponseSheetPdfModel
{
    public string InstitutionName { get; set; } = "ExamPlatform";
    public string ExamName { get; set; } = string.Empty;
    public string ExamId { get; set; } = string.Empty;
    public string SubjectName { get; set; } = "General";
    public DateTime ExamDateUtc { get; set; } = DateTime.UtcNow;
    public DateTime? DeclaredAtUtc { get; set; }
    public string StudentName { get; set; } = string.Empty;
    public string StudentUserId { get; set; } = string.Empty;
    public string RollNumber { get; set; } = string.Empty;
    public string DefaultLanguage { get; set; } = LanguageNormalizer.English;
    public int TotalQuestions { get; set; }
    public int AttemptedQuestions { get; set; }
    public int UnattemptedQuestions { get; set; }
    public int CorrectAnswers { get; set; }
    public int IncorrectAnswers { get; set; }
    public double MarksObtained { get; set; }
    public double MaximumMarks { get; set; }
    public double PassingMarks { get; set; }
    public double Percentage { get; set; }
    public bool IsPassed { get; set; }
    public bool IncludeExplanations { get; set; } = true;
    public List<ResponseSheetQuestionPdfItem> Questions { get; set; } = new();
}

/// <summary>
/// Shared, Unicode-capable (English + Hindi Devanagari OpenType shaped via HarfBuzz/QuestPDF)
/// multi-page PDF generator for certificates, result reports, response sheets, and analytics exports.
/// </summary>
public static class PdfDocumentBuilder
{
    private const string PrimaryLatinFont = "Noto Sans";
    private const string PrimaryDevanagariFont = "Noto Sans Devanagari";
    private static readonly Lock InitLock = new();
    private static bool _fontsInitialized;

    static PdfDocumentBuilder()
    {
        EnsureFontsInitialized();
    }

    public static void EnsureFontsInitialized()
    {
        if (_fontsInitialized) return;
        lock (InitLock)
        {
            if (_fontsInitialized) return;
            QuestPDF.Settings.License = LicenseType.Community;

            var asm = Assembly.GetExecutingAssembly();
            var resourceNames = asm.GetManifestResourceNames()
                .Where(n => n.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var name in resourceNames)
            {
                using var stream = asm.GetManifestResourceStream(name);
                if (stream != null)
                    QuestPDF.Drawing.FontManager.RegisterFont(stream);
            }

            // Optional OS fallback on Windows if embedded fonts weren't resolved for any reason
            var winNirmala = @"C:\Windows\Fonts\Nirmala.ttf";
            if (File.Exists(winNirmala))
            {
                using var fs = File.OpenRead(winNirmala);
                QuestPDF.Drawing.FontManager.RegisterFont(fs);
            }

            _fontsInitialized = true;
        }
    }

    private static TextStyle BaseTextStyle(float size = 10f, string colorHex = "#1E293B", bool bold = false)
    {
        var style = TextStyle.Default
            .FontFamily(PrimaryLatinFont)
            .Fallback(x => x.FontFamily(PrimaryDevanagariFont))
            .FontSize(size)
            .FontColor(colorHex);
        return bold ? style.Bold() : style;
    }

    public static byte[] BuildDocument(string title, IEnumerable<string> bodyLines)
    {
        EnsureFontsInitialized();
        var docTitle = string.IsNullOrWhiteSpace(title) ? "Report" : title.Trim();
        var lines = (bodyLines ?? Array.Empty<string>()).Select(l => l ?? string.Empty).ToList();

        return Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(36);
                page.DefaultTextStyle(BaseTextStyle(10.5f));

                page.Header().Column(col =>
                {
                    col.Item().Row(row =>
                    {
                        row.RelativeItem().Text(docTitle).Style(BaseTextStyle(16f, "#0F172A", true));
                        row.ConstantItem(120).AlignRight().Text("ExamPlatform").Style(BaseTextStyle(10f, "#4F46E5", true));
                    });
                    col.Item().PaddingTop(6).LineHorizontal(1).LineColor("#E2E8F0");
                });

                page.Content().PaddingVertical(12).Column(col =>
                {
                    col.Spacing(4);
                    if (lines.Count == 0)
                    {
                        col.Item().Text("No content available.").Style(BaseTextStyle(10f, "#64748B"));
                    }
                    else
                    {
                        foreach (var line in lines)
                        {
                            if (string.IsNullOrWhiteSpace(line))
                                col.Item().Height(6);
                            else
                                col.Item().Text(line).Style(BaseTextStyle(10f));
                        }
                    }
                });

                page.Footer().AlignCenter().Text(text =>
                {
                    text.Span("Page ").Style(BaseTextStyle(9f, "#64748B"));
                    text.CurrentPageNumber().Style(BaseTextStyle(9f, "#64748B", true));
                    text.Span(" of ").Style(BaseTextStyle(9f, "#64748B"));
                    text.TotalPages().Style(BaseTextStyle(9f, "#64748B", true));
                });
            });
        }).GeneratePdf();
    }

    public static byte[] BuildResponseSheetPdf(ResponseSheetPdfModel model)
    {
        EnsureFontsInitialized();
        ArgumentNullException.ThrowIfNull(model);

        const string crestSvg = """
            <svg viewBox="0 0 64 64" xmlns="http://www.w3.org/2000/svg">
              <rect x="4" y="4" width="56" height="56" rx="14" fill="#4F46E5"/>
              <path d="M18 24 L32 16 L46 24 L32 32 Z" fill="#FFFFFF"/>
              <path d="M22 30 V41 C22 44 26.5 47 32 47 C37.5 47 42 44 42 41 V30 L32 35.5 Z" fill="#C7D2FE"/>
            </svg>
            """;

        return Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(28);
                page.DefaultTextStyle(BaseTextStyle(9.5f));

                page.Header().PaddingBottom(8).Column(col =>
                {
                    col.Item().Row(row =>
                    {
                        row.ConstantItem(38).Height(38).Svg(crestSvg);
                        row.Spacing(10);
                        row.RelativeItem().Column(headCol =>
                        {
                            headCol.Item().Text($"{model.InstitutionName} — Official Student Response Sheet")
                                .Style(BaseTextStyle(13.5f, "#0F172A", true));
                            headCol.Item().Text($"{model.ExamName} ({model.ExamId})")
                                .Style(BaseTextStyle(10f, "#4F46E5", true));
                        });
                        row.ConstantItem(115).AlignRight().Column(badgeCol =>
                        {
                            var outcomeColor = model.IsPassed ? "#059669" : "#DC2626";
                            var outcomeLabel = model.IsPassed ? "PASSED" : "NEEDS IMPROVEMENT";
                            badgeCol.Item().Background(model.IsPassed ? "#ECFDF5" : "#FEF2F2")
                                .Border(1).BorderColor(outcomeColor).Padding(4).AlignCenter()
                                .Text(outcomeLabel).Style(BaseTextStyle(8.5f, outcomeColor, true));
                        });
                    });
                    col.Item().PaddingTop(6).LineHorizontal(1).LineColor("#CBD5E1");
                });

                page.Content().PaddingVertical(6).Column(col =>
                {
                    col.Spacing(10);

                    // Candidate & Examination Metadata Grid
                    col.Item().Border(1).BorderColor("#E2E8F0").Background("#F8FAFC").Padding(10).Column(meta =>
                    {
                        meta.Spacing(4);
                        meta.Item().Row(r =>
                        {
                            r.RelativeItem().Text($"Candidate Name: {model.StudentName}").Style(BaseTextStyle(9.5f, "#0F172A", true));
                            r.RelativeItem().Text($"Roll / Reg. No: {model.RollNumber}").Style(BaseTextStyle(9.5f, "#0F172A", true));
                        });
                        meta.Item().Row(r =>
                        {
                            r.RelativeItem().Text($"Student ID: {model.StudentUserId}").Style(BaseTextStyle(9f, "#475569"));
                            r.RelativeItem().Text($"Exam Date (UTC): {model.ExamDateUtc:yyyy-MM-dd HH:mm}").Style(BaseTextStyle(9f, "#475569"));
                        });
                        meta.Item().Row(r =>
                        {
                            r.RelativeItem().Text($"Subjects: {model.SubjectName}").Style(BaseTextStyle(9f, "#475569"));
                            r.RelativeItem().Text($"Default Language: {(model.DefaultLanguage == LanguageNormalizer.Hindi ? "Hindi (हिन्दी)" : "English")}")
                                .Style(BaseTextStyle(9f, "#475569"));
                        });
                    });

                    // Scorecard Summary Table
                    col.Item().Table(table =>
                    {
                        table.ColumnsDefinition(cols =>
                        {
                            cols.RelativeColumn();
                            cols.RelativeColumn();
                            cols.RelativeColumn();
                            cols.RelativeColumn();
                            cols.RelativeColumn();
                            cols.RelativeColumn();
                        });

                        void AddHeader(string label) =>
                            table.Cell().Background("#1E293B").Padding(6).AlignCenter()
                                .Text(label).Style(BaseTextStyle(8f, "#FFFFFF", true));

                        void AddValue(string value, string color = "#0F172A") =>
                            table.Cell().Border(0.5f).BorderColor("#CBD5E1").Padding(6).AlignCenter()
                                .Text(value).Style(BaseTextStyle(9.5f, color, true));

                        AddHeader("Total Qs");
                        AddHeader("Attempted");
                        AddHeader("Unattempted");
                        AddHeader("Correct / Wrong");
                        AddHeader("Marks Obtained");
                        AddHeader("Score %");

                        AddValue(model.TotalQuestions.ToString());
                        AddValue(model.AttemptedQuestions.ToString(), "#2563EB");
                        AddValue(model.UnattemptedQuestions.ToString(), "#64748B");
                        AddValue($"{model.CorrectAnswers} / {model.IncorrectAnswers}", "#059669");
                        AddValue($"{model.MarksObtained:0.##} / {model.MaximumMarks:0.##}", "#4F46E5");
                        AddValue($"{model.Percentage:0.##}%", model.IsPassed ? "#059669" : "#DC2626");
                    });

                    col.Item().PaddingTop(4).Text("Question-by-Question Response Sheet")
                        .Style(BaseTextStyle(11f, "#0F172A", true));

                    foreach (var q in model.Questions)
                    {
                        col.Item().ShowEntire().Border(1).BorderColor("#E2E8F0").Padding(9).Column(qCol =>
                        {
                            qCol.Spacing(4);
                            var langBadge = q.SelectedLanguage == LanguageNormalizer.Hindi ? "हिन्दी (Hindi)" : "English";
                            var statusColor = !q.Attempted ? "#64748B" : (q.IsCorrect ? "#059669" : "#DC2626");
                            var statusText = !q.Attempted ? "UNATTEMPTED" : (q.IsCorrect ? "CORRECT" : "INCORRECT");

                            qCol.Item().Row(r =>
                            {
                                r.RelativeItem().Text($"Q{q.QuestionNumber} ({q.DisplayQuestionId})  •  {q.SectionTitle}  •  [{q.QuestionType}]  •  Language: {langBadge}")
                                    .Style(BaseTextStyle(8.5f, "#475569", true));
                                r.ConstantItem(135).AlignRight().Text($"{statusText}  ({q.MarksAwarded:+0.##;-0.##;0} / {q.MaxMarks:0.##})")
                                    .Style(BaseTextStyle(8.5f, statusColor, true));
                            });

                            if (q.TranslationUnavailable)
                            {
                                qCol.Item().Text("Note: Requested translation unavailable — displaying fallback language.")
                                    .Style(BaseTextStyle(8f, "#D97706"));
                            }

                            if (!string.IsNullOrWhiteSpace(q.Instructions))
                            {
                                qCol.Item().Background("#F1F5F9").Padding(4)
                                    .Text($"Instructions: {q.Instructions}").Style(BaseTextStyle(8.5f, "#334155"));
                            }

                            if (!string.IsNullOrWhiteSpace(q.PassageText))
                            {
                                qCol.Item().Background("#F8FAFC").Padding(5)
                                    .Text($"Passage: {q.PassageText}").Style(BaseTextStyle(8.5f, "#334155"));
                            }

                            qCol.Item().Text(q.QuestionText).Style(BaseTextStyle(10f, "#0F172A", true));

                            if (!string.IsNullOrWhiteSpace(q.AssertionText))
                                qCol.Item().Text($"Assertion (A): {q.AssertionText}").Style(BaseTextStyle(9f, "#1E293B"));
                            if (!string.IsNullOrWhiteSpace(q.ReasonText))
                                qCol.Item().Text($"Reason (R): {q.ReasonText}").Style(BaseTextStyle(9f, "#1E293B"));

                            if (q.Options.Count > 0)
                            {
                                qCol.Item().PaddingLeft(8).Column(optCol =>
                                {
                                    optCol.Spacing(2);
                                    foreach (var opt in q.Options)
                                    {
                                        var tags = new List<string>();
                                        if (opt.IsSelected) tags.Add("Your Choice");
                                        if (opt.IsCorrect) tags.Add("Correct Answer");
                                        var suffix = tags.Count > 0 ? $"  [{string.Join(", ", tags)}]" : string.Empty;
                                        var optColor = opt.IsCorrect ? "#059669" : (opt.IsSelected ? "#DC2626" : "#334155");
                                        optCol.Item().Text($"({opt.OptionLabel}) {opt.Text}{suffix}")
                                            .Style(BaseTextStyle(9f, optColor, opt.IsSelected || opt.IsCorrect));
                                    }
                                });
                            }

                            qCol.Item().PaddingTop(2).Row(ansRow =>
                            {
                                ansRow.RelativeItem().Text($"Submitted: {q.SubmittedAnswerText}")
                                    .Style(BaseTextStyle(8.5f, "#334155", true));
                                ansRow.RelativeItem().Text($"Correct Answer: {q.CorrectAnswerText}")
                                    .Style(BaseTextStyle(8.5f, "#059669", true));
                            });

                            if (model.IncludeExplanations && !string.IsNullOrWhiteSpace(q.Explanation))
                            {
                                qCol.Item().Background("#EEF2FF").Padding(5)
                                    .Text($"Explanation: {q.Explanation}").Style(BaseTextStyle(8.5f, "#312E81"));
                            }
                        });
                    }
                });

                page.Footer().Row(fRow =>
                {
                    fRow.RelativeItem().Text($"Generated UTC: {DateTime.UtcNow:yyyy-MM-dd HH:mm}  •  ExamPlatform Official Record")
                        .Style(BaseTextStyle(8f, "#64748B"));
                    fRow.ConstantItem(90).AlignRight().Text(t =>
                    {
                        t.Span("Page ").Style(BaseTextStyle(8f, "#64748B"));
                        t.CurrentPageNumber().Style(BaseTextStyle(8f, "#64748B", true));
                        t.Span(" / ").Style(BaseTextStyle(8f, "#64748B"));
                        t.TotalPages().Style(BaseTextStyle(8f, "#64748B", true));
                    });
                });
            });
        }).GeneratePdf();
    }
}
