using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Common;
using ExamPlatform.BuildingBlocks.Persistence.Relational;
using MongoDB.Driver;
using ResultService.Models;

namespace ResultService.Services;

public sealed record ResponseSheetQuestionDto(
    int QuestionNumber,
    string QuestionId,
    string DisplayQuestionId,
    string SectionTitle,
    string QuestionType,
    string SelectedLanguage,
    bool TranslationUnavailable,
    List<string> AvailableLanguages,
    string QuestionText,
    string? Instructions,
    string? PassageText,
    string? AssertionText,
    string? ReasonText,
    List<ResponseSheetOptionDto> Options,
    string SubmittedAnswerText,
    string CorrectAnswerText,
    double MarksAwarded,
    double MaxScore,
    bool IsCorrect,
    bool Attempted,
    bool NeedsManualGrading,
    string? Explanation);

public sealed record ResponseSheetOptionDto(
    string Id,
    string OptionLabel,
    string Text,
    bool IsSelected,
    bool IsCorrect);

public sealed record StudentResponseSheetDto(
    string ResultId,
    string AttemptId,
    string ExamId,
    string ExamName,
    string SubjectName,
    DateTime ExamDateUtc,
    DateTime? DeclaredAtUtc,
    string UserId,
    string StudentName,
    string RollNumber,
    string DefaultLanguage,
    int TotalQuestions,
    int AttemptedQuestions,
    int UnattemptedQuestions,
    int CorrectAnswers,
    int IncorrectAnswers,
    double MarksObtained,
    double MaximumMarks,
    double PassingMarks,
    double Percentage,
    bool IsPassed,
    List<ResponseSheetQuestionDto> Questions);

public partial class EvaluationService
{
    private async Task RecordPublishedExamPerformancePointsAsync(ExamResult result, string? seriesId, string? courseId)
    {
        if (_studyRecorder == null || string.IsNullOrWhiteSpace(result.UserId))
            return;

        // Deduplicated deterministic key ensures re-publishing or reopening never double-awards exam points
        var totalQs = result.Breakdown?.Count ?? 0;
        var correctQs = result.Breakdown?.Count(b => b.IsCorrect) ?? 0;
        var scoreInt = Math.Max(0, (int)Math.Round(result.Percentage));

        await _studyRecorder.RecordPlatformActivityAsync(new RecordPlatformActivityCommand(
            UserId: result.UserId,
            EventType: result.IsPassed ? "ExamPassed" : "ExamEvaluated",
            SourceModule: "ResultService",
            SourceEntityId: result.ExamId,
            CourseId: courseId,
            SeriesId: seriesId,
            DurationSeconds: scoreInt,
            QuestionsCount: totalQs,
            CorrectCount: correctQs,
            DedupeKey: $"exam_perf:{result.ExamId}:{result.AttemptId}"));
    }

    private async Task SaveResponseSheetSnapshotAsync(ExamResult result, EvaluationInputData input)
    {
        var gradeByQ = result.Breakdown.ToDictionary(b => b.QuestionId, StringComparer.Ordinal);
        var items = new List<ResponseSheetQuestionSnapshot>(input.Questions.Count);
        int qNo = 1;

        foreach (var q in input.Questions.OrderBy(x => x.SectionOrderIndex))
        {
            gradeByQ.TryGetValue(q.QuestionId, out var g);

            var selectedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(q.SelectedOption))
                selectedIds.Add(q.SelectedOption.Trim());
            foreach (var s in q.SelectedOptions ?? new List<string>())
            {
                if (!string.IsNullOrWhiteSpace(s)) selectedIds.Add(s.Trim());
            }

            var correctIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(q.CorrectAnswer))
                correctIds.Add(q.CorrectAnswer.Trim());
            foreach (var c in q.CorrectOptions ?? new List<string>())
            {
                if (!string.IsNullOrWhiteSpace(c)) correctIds.Add(c.Trim());
            }

            var opts = (q.Options ?? new List<EvaluationOptionInput>())
                .Select(o => new ResponseSheetOptionSnapshot
                {
                    Id = o.Id,
                    OptionLabel = o.Label,
                    Text = o.Text,
                    TextHi = o.TextHi,
                    IsSelected = selectedIds.Contains(o.Id),
                    IsCorrect = correctIds.Contains(o.Id)
                })
                .ToList();

            string ResolveAnswerText(bool forCorrect)
            {
                if (opts.Count > 0)
                {
                    var picked = opts.Where(o => forCorrect ? o.IsCorrect : o.IsSelected)
                        .Select(o => $"({o.OptionLabel}) {(q.SelectedLanguage == LanguageNormalizer.Hindi && !string.IsNullOrWhiteSpace(o.TextHi) ? o.TextHi : o.Text)}")
                        .ToList();
                    if (picked.Count > 0) return string.Join(", ", picked);
                }

                if (forCorrect)
                    return !string.IsNullOrWhiteSpace(q.CorrectAnswer) ? q.CorrectAnswer! : (q.CorrectOptions.Count > 0 ? string.Join(", ", q.CorrectOptions) : "N/A");

                if (!string.IsNullOrWhiteSpace(q.TextAnswer)) return q.TextAnswer!;
                if (!string.IsNullOrWhiteSpace(q.CodeAnswer)) return q.CodeAnswer!;
                return !string.IsNullOrWhiteSpace(q.SelectedOption) ? q.SelectedOption! : "Unattempted";
            }

            bool attempted = g?.Attempted ?? (selectedIds.Count > 0 || !string.IsNullOrWhiteSpace(q.TextAnswer) || !string.IsNullOrWhiteSpace(q.CodeAnswer));
            items.Add(new ResponseSheetQuestionSnapshot
            {
                QuestionNumber = qNo++,
                QuestionId = q.QuestionId,
                DisplayQuestionId = q.DisplayQuestionId,
                SectionTitle = q.SectionTitle,
                QuestionType = q.QuestionType,
                SelectedLanguage = LanguageNormalizer.Normalize(q.SelectedLanguage, input.DefaultLanguage),
                AvailableLanguages = q.AvailableLanguages ?? new List<string> { "en" },
                QuestionText = q.QuestionText,
                QuestionTextHi = q.QuestionTextHi,
                Instructions = q.Instructions,
                InstructionsHi = q.InstructionsHi,
                PassageText = q.PassageText,
                PassageTextHi = q.PassageTextHi,
                AssertionText = q.AssertionText,
                AssertionTextHi = q.AssertionTextHi,
                ReasonText = q.ReasonText,
                ReasonTextHi = q.ReasonTextHi,
                Explanation = q.Explanation,
                ExplanationHi = q.ExplanationHi,
                Options = opts,
                SubmittedAnswerText = attempted ? ResolveAnswerText(false) : "Unattempted",
                CorrectAnswerText = ResolveAnswerText(true),
                MarksAwarded = g?.Score ?? 0,
                MaxScore = g?.MaxScore ?? q.Marks,
                IsCorrect = g?.IsCorrect ?? false,
                Attempted = attempted,
                NeedsManualGrading = g?.NeedsManualGrading ?? false
            });
        }

        int attemptedCount = items.Count(i => i.Attempted);
        int correctCount = items.Count(i => i.IsCorrect);
        int unattemptedCount = Math.Max(0, items.Count - attemptedCount);
        int incorrectCount = Math.Max(0, attemptedCount - correctCount);

        var existingSnap = await _mongoDb.ResponseSheets
            .Find(s => s.ResultId == result.Id || s.AttemptId == result.AttemptId)
            .FirstOrDefaultAsync();

        var snap = new ExamResponseSheetSnapshot
        {
            Id = existingSnap?.Id ?? Guid.NewGuid().ToString(),
            ResultId = result.Id,
            AttemptId = result.AttemptId,
            ExamId = result.ExamId,
            ExamName = input.ExamTitle,
            SubjectName = input.SubjectName,
            ExamDateUtc = input.ExamDateUtc,
            DeclaredAtUtc = result.PublishedAt ?? existingSnap?.DeclaredAtUtc,
            UserId = result.UserId,
            StudentName = string.IsNullOrWhiteSpace(input.StudentName) ? result.UserId : input.StudentName,
            RollNumber = string.IsNullOrWhiteSpace(input.RollNumber) ? $"REG-{result.UserId}" : input.RollNumber,
            DefaultLanguage = LanguageNormalizer.Normalize(input.DefaultLanguage),
            TotalQuestions = items.Count,
            AttemptedQuestions = attemptedCount,
            UnattemptedQuestions = unattemptedCount,
            CorrectAnswers = correctCount,
            IncorrectAnswers = incorrectCount,
            TotalScore = result.TotalScore,
            MaxScore = result.MaxScore,
            PassingScore = result.PassingScore,
            Percentage = Math.Round(result.Percentage, 2),
            IsPassed = result.IsPassed,
            CapturedAtUtc = DateTime.UtcNow,
            Items = items
        };

        await _mongoDb.ResponseSheets.ReplaceOneAsync(
            s => s.Id == snap.Id,
            snap,
            new ReplaceOptions { IsUpsert = true });
    }

    private Task MarkResponseSheetDeclaredAsync(string resultId, DateTime declaredAtUtc) =>
        _mongoDb.ResponseSheets.UpdateOneAsync(
            s => s.ResultId == resultId,
            Builders<ExamResponseSheetSnapshot>.Update.Set(s => s.DeclaredAtUtc, declaredAtUtc));

    public async Task<StudentResponseSheetDto?> GetResponseSheetAsync(string resultId)
    {
        var result = await GetResultByIdAsync(resultId);
        if (result == null) return null;

        var snap = await _mongoDb.ResponseSheets.Find(s => s.ResultId == resultId).FirstOrDefaultAsync();
        if (snap == null && _evaluationSource != null)
        {
            var input = await _evaluationSource.LoadEvaluationDataAsync(result.AttemptId);
            if (input != null)
            {
                await SaveResponseSheetSnapshotAsync(result, input);
                snap = await _mongoDb.ResponseSheets.Find(s => s.ResultId == resultId).FirstOrDefaultAsync();
            }
        }

        if (snap == null) return null;

        var renderedQuestions = snap.Items.Select(item =>
        {
            var desired = LanguageNormalizer.Normalize(item.SelectedLanguage, snap.DefaultLanguage);
            var hasHi = !string.IsNullOrWhiteSpace(item.QuestionTextHi);
            var hasEn = !string.IsNullOrWhiteSpace(item.QuestionText);
            var useHi = desired == LanguageNormalizer.Hindi && hasHi;
            bool translationUnavailable = (desired == LanguageNormalizer.Hindi && !hasHi)
                || (desired == LanguageNormalizer.English && !hasEn && hasHi);
            string resolved = useHi ? LanguageNormalizer.Hindi : (hasEn ? LanguageNormalizer.English : LanguageNormalizer.Hindi);

            string Pick(string? hi, string? en) =>
                resolved == LanguageNormalizer.Hindi
                    ? (!string.IsNullOrWhiteSpace(hi) ? hi! : (en ?? string.Empty))
                    : (!string.IsNullOrWhiteSpace(en) ? en! : (hi ?? string.Empty));

            string? PickNullable(string? hi, string? en)
            {
                var v = resolved == LanguageNormalizer.Hindi ? (hi ?? en) : (en ?? hi);
                return string.IsNullOrWhiteSpace(v) ? null : v;
            }

            var renderedOpts = item.Options.Select(o => new ResponseSheetOptionDto(
                o.Id,
                o.OptionLabel,
                Pick(o.TextHi, o.Text),
                o.IsSelected,
                o.IsCorrect)).ToList();

            return new ResponseSheetQuestionDto(
                item.QuestionNumber,
                item.QuestionId,
                item.DisplayQuestionId,
                item.SectionTitle,
                item.QuestionType,
                resolved,
                translationUnavailable,
                item.AvailableLanguages,
                Pick(item.QuestionTextHi, item.QuestionText),
                PickNullable(item.InstructionsHi, item.Instructions),
                PickNullable(item.PassageTextHi, item.PassageText),
                PickNullable(item.AssertionTextHi, item.AssertionText),
                PickNullable(item.ReasonTextHi, item.ReasonText),
                renderedOpts,
                item.SubmittedAnswerText,
                item.CorrectAnswerText,
                item.MarksAwarded,
                item.MaxScore,
                item.IsCorrect,
                item.Attempted,
                item.NeedsManualGrading,
                PickNullable(item.ExplanationHi, item.Explanation));
        }).ToList();

        return new StudentResponseSheetDto(
            snap.ResultId,
            snap.AttemptId,
            snap.ExamId,
            snap.ExamName,
            snap.SubjectName,
            snap.ExamDateUtc,
            snap.DeclaredAtUtc ?? result.PublishedAt,
            snap.UserId,
            snap.StudentName,
            snap.RollNumber,
            snap.DefaultLanguage,
            snap.TotalQuestions,
            snap.AttemptedQuestions,
            snap.UnattemptedQuestions,
            snap.CorrectAnswers,
            snap.IncorrectAnswers,
            snap.TotalScore,
            snap.MaxScore,
            snap.PassingScore,
            snap.Percentage,
            snap.IsPassed,
            renderedQuestions);
    }

    public async Task<byte[]?> GenerateResponseSheetPdfAsync(string resultId, string callerUserId, bool includeExplanations = true)
    {
        var dto = await GetResponseSheetAsync(resultId);
        if (dto == null) return null;

        var pdfModel = new ResponseSheetPdfModel
        {
            InstitutionName = "ExamPlatform",
            ExamName = dto.ExamName,
            ExamId = dto.ExamId,
            SubjectName = dto.SubjectName,
            ExamDateUtc = dto.ExamDateUtc,
            DeclaredAtUtc = dto.DeclaredAtUtc,
            StudentName = dto.StudentName,
            StudentUserId = dto.UserId,
            RollNumber = dto.RollNumber,
            DefaultLanguage = dto.DefaultLanguage,
            TotalQuestions = dto.TotalQuestions,
            AttemptedQuestions = dto.AttemptedQuestions,
            UnattemptedQuestions = dto.UnattemptedQuestions,
            CorrectAnswers = dto.CorrectAnswers,
            IncorrectAnswers = dto.IncorrectAnswers,
            MarksObtained = dto.MarksObtained,
            MaximumMarks = dto.MaximumMarks,
            PassingMarks = dto.PassingMarks,
            Percentage = dto.Percentage,
            IsPassed = dto.IsPassed,
            IncludeExplanations = includeExplanations,
            Questions = dto.Questions.Select(q => new ResponseSheetQuestionPdfItem
            {
                QuestionNumber = q.QuestionNumber,
                DisplayQuestionId = q.DisplayQuestionId,
                SectionTitle = q.SectionTitle,
                SelectedLanguage = q.SelectedLanguage,
                TranslationUnavailable = q.TranslationUnavailable,
                QuestionType = q.QuestionType,
                Instructions = q.Instructions,
                QuestionText = q.QuestionText,
                PassageText = q.PassageText,
                AssertionText = q.AssertionText,
                ReasonText = q.ReasonText,
                Options = q.Options.Select(o => new ResponseSheetOptionPdfItem
                {
                    OptionLabel = o.OptionLabel,
                    Text = o.Text,
                    IsSelected = o.IsSelected,
                    IsCorrect = o.IsCorrect
                }).ToList(),
                SubmittedAnswerText = q.SubmittedAnswerText,
                CorrectAnswerText = q.CorrectAnswerText,
                MarksAwarded = q.MarksAwarded,
                MaxMarks = q.MaxScore,
                IsCorrect = q.IsCorrect,
                Attempted = q.Attempted,
                Explanation = q.Explanation
            }).ToList()
        };

        var pdfBytes = PdfDocumentHelper.BuildResponseSheetPdf(pdfModel);

        if (_relationalDbFactory != null)
        {
            try
            {
                await using var db = await _relationalDbFactory.CreateDbContextAsync();
                db.ResponseSheetDownloadLogs.Add(new SqlResponseSheetDownloadLog
                {
                    ResultId = resultId,
                    ExamId = dto.ExamId,
                    UserId = callerUserId,
                    IncludedExplanations = includeExplanations,
                    DownloadedAtUtc = DateTime.UtcNow
                });
                await db.SaveChangesAsync();
            }
            catch
            {
                // Non-critical download log
            }
        }

        return pdfBytes;
    }
}
