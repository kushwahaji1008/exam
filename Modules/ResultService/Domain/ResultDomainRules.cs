using System.Globalization;
using ResultService.Models;
using ResultService.Services;

namespace ResultService.Domain
{
    /// <summary>
    /// Pure domain rules for exam evaluation, negative marking, percentage calculation,
    /// and result publication lifecycle transitions.
    /// </summary>
    public static class ResultDomainRules
    {
        public static double ComputePercentage(double totalScore, double maxScore)
        {
            if (maxScore <= 0) return 0;
            return Math.Round((totalScore / maxScore) * 100.0, 2, MidpointRounding.AwayFromZero);
        }

        public static double ResolvePassingScore(double maxScore, double configuredPassingMarks, bool hasExplicitZero = false)
        {
            if (hasExplicitZero && configuredPassingMarks <= 0)
            {
                return 0;
            }

            return configuredPassingMarks > 0
                ? configuredPassingMarks
                : Math.Round(maxScore * 0.4, 2, MidpointRounding.AwayFromZero);
        }

        public static bool CanTransition(ResultStatus current, ResultStatus target, bool hasPendingManualGrading)
        {
            if (hasPendingManualGrading && target is ResultStatus.Calculated or ResultStatus.Finalized or ResultStatus.Published)
            {
                return false;
            }

            if (current == target) return true;

            return (current, target) switch
            {
                (ResultStatus.PendingCalculation, ResultStatus.AwaitingManualGrading) => hasPendingManualGrading,
                (ResultStatus.PendingCalculation, ResultStatus.Calculated) => true,
                (ResultStatus.AwaitingManualGrading, ResultStatus.Calculated) => true,
                (ResultStatus.AwaitingManualGrading, ResultStatus.PendingCalculation) => true,
                (ResultStatus.Calculated, ResultStatus.Finalized) => true,
                (ResultStatus.Calculated, ResultStatus.Published) => true,
                (ResultStatus.Calculated, ResultStatus.PendingCalculation) => true,
                (ResultStatus.Finalized, ResultStatus.Calculated) => true,
                (ResultStatus.Finalized, ResultStatus.Published) => true,
                (ResultStatus.Finalized, ResultStatus.PendingCalculation) => true,
                (ResultStatus.Published, ResultStatus.Finalized) => true,
                (ResultStatus.Published, ResultStatus.Calculated) => true,
                (ResultStatus.Published, ResultStatus.PendingCalculation) => true,
                _ => false
            };
        }

        public static QuestionGrade EvaluateQuestion(
            EvaluationQuestionInput q,
            bool examNegativeMarking,
            double examNegativePct)
        {
            double marksPerQuestion = q.Marks > 0 ? q.Marks : 1.0;
            double negativePerQuestion = q.NegativeMarks.HasValue ? Math.Max(0, q.NegativeMarks.Value) : 0.0;

            var grade = new QuestionGrade
            {
                QuestionId = q.QuestionId,
                DisplayQuestionId = q.DisplayQuestionId,
                SectionId = q.SectionId,
                SectionTitle = q.SectionTitle,
                SectionOrderIndex = q.SectionOrderIndex,
                MarksPerQuestion = marksPerQuestion,
                NegativeMarksPerQuestion = negativePerQuestion,
                MaxScore = q.Marks,
                Score = 0,
                IsCorrect = false,
                Attempted = false,
                NeedsManualGrading = false,
                SubjectId = q.SubjectId,
                TopicId = q.TopicId,
                ChapterId = q.ChapterId,
                TimeSpentSeconds = Math.Max(0, q.TimeSpentSeconds)
            };

            var qType = q.QuestionType?.Trim() ?? string.Empty;
            var hasMultipleOptions = (q.SelectedOptions ?? new List<string>())
                .Any(o => !string.IsNullOrWhiteSpace(o));

            bool attempted = !string.IsNullOrWhiteSpace(q.SelectedOption)
                          || hasMultipleOptions
                          || !string.IsNullOrWhiteSpace(q.TextAnswer)
                          || !string.IsNullOrWhiteSpace(q.CodeAnswer);

            grade.Attempted = attempted;
            if (!attempted)
            {
                return grade;
            }

            if (qType.Equals("Subjective", StringComparison.OrdinalIgnoreCase)
                || qType.Equals("LongAnswer", StringComparison.OrdinalIgnoreCase)
                || qType.Equals("Essay", StringComparison.OrdinalIgnoreCase)
                || qType.Equals("CodeEvaluation", StringComparison.OrdinalIgnoreCase)
                || qType.Equals("Code", StringComparison.OrdinalIgnoreCase))
            {
                grade.NeedsManualGrading = true;
                return grade;
            }

            bool isCorrect = false;

            if (qType.Equals("MultipleCorrect", StringComparison.OrdinalIgnoreCase))
            {
                var expected = (q.CorrectOptions ?? new List<string>())
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(x => x.Trim())
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var actual = (q.SelectedOptions ?? new List<string>())
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(x => x.Trim())
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                if (expected.Count == 0 && !string.IsNullOrWhiteSpace(q.CorrectAnswer))
                {
                    foreach (var part in q.CorrectAnswer.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        expected.Add(part);
                    }
                }

                isCorrect = expected.Count > 0 && expected.SetEquals(actual);
            }
            else if (qType.Equals("Numerical", StringComparison.OrdinalIgnoreCase))
            {
                var ansText = (q.TextAnswer ?? q.SelectedOption ?? string.Empty).Trim();
                if (double.TryParse(q.CorrectAnswer?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var expectedNum)
                    && double.TryParse(ansText, NumberStyles.Float, CultureInfo.InvariantCulture, out var actualNum))
                {
                    isCorrect = Math.Abs(expectedNum - actualNum) <= 0.0001;
                }
            }
            else
            {
                var actual = (q.SelectedOption ?? q.TextAnswer ?? string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(q.CorrectAnswer))
                {
                    isCorrect = string.Equals(actual, q.CorrectAnswer.Trim(), StringComparison.OrdinalIgnoreCase);
                }
                else if (q.CorrectOptions != null && q.CorrectOptions.Count > 0)
                {
                    isCorrect = string.Equals(actual, q.CorrectOptions[0].Trim(), StringComparison.OrdinalIgnoreCase);
                }
            }

            if (isCorrect)
            {
                grade.IsCorrect = true;
                grade.Score = q.Marks;
            }
            else if (examNegativeMarking)
            {
                double penalty = q.NegativeMarks is > 0
                    ? q.NegativeMarks.Value
                    : q.Marks * examNegativePct;

                grade.Score = -Math.Round(Math.Max(0, penalty), 2, MidpointRounding.AwayFromZero);
            }

            return grade;
        }

        public static List<SectionGrade> ComputeSectionBreakdown(IReadOnlyList<QuestionGrade> breakdown)
        {
            if (breakdown == null || breakdown.Count == 0)
                return new List<SectionGrade>();

            return breakdown
                .GroupBy(b => new
                {
                    SectionId = string.IsNullOrWhiteSpace(b.SectionId) ? "general" : b.SectionId,
                    SectionTitle = string.IsNullOrWhiteSpace(b.SectionTitle) ? "General" : b.SectionTitle,
                    b.SectionOrderIndex
                })
                .OrderBy(g => g.Key.SectionOrderIndex)
                .ThenBy(g => g.Key.SectionTitle, StringComparer.Ordinal)
                .Select(g =>
                {
                    int totalQs = g.Count();
                    int attempted = g.Count(x => x.Attempted || x.IsCorrect || x.Score != 0 || x.NeedsManualGrading);
                    int correct = g.Count(x => x.IsCorrect);
                    int wrong = g.Count(x => !x.IsCorrect && !x.NeedsManualGrading && (x.Attempted || x.Score < 0));
                    int unattempted = Math.Max(0, totalQs - attempted);
                    double positive = Math.Round(g.Where(x => x.Score > 0).Sum(x => x.Score), 2, MidpointRounding.AwayFromZero);
                    double negative = Math.Round(g.Where(x => x.Score < 0).Sum(x => -x.Score), 2, MidpointRounding.AwayFromZero);
                    double netScore = Math.Round(g.Sum(x => x.Score), 2, MidpointRounding.AwayFromZero);
                    double maxScore = Math.Round(g.Sum(x => x.MaxScore), 2, MidpointRounding.AwayFromZero);
                    double mpq = g.Select(x => x.MarksPerQuestion > 0 ? x.MarksPerQuestion : x.MaxScore).FirstOrDefault();
                    double nmpq = g.Select(x => x.NegativeMarksPerQuestion).FirstOrDefault();

                    return new SectionGrade
                    {
                        SectionId = g.Key.SectionId,
                        SectionTitle = g.Key.SectionTitle,
                        OrderIndex = g.Key.SectionOrderIndex,
                        MarksPerQuestion = Math.Round(mpq, 2, MidpointRounding.AwayFromZero),
                        NegativeMarksPerQuestion = Math.Round(nmpq, 2, MidpointRounding.AwayFromZero),
                        TotalQuestions = totalQs,
                        AttemptedQuestions = attempted,
                        CorrectCount = correct,
                        WrongCount = wrong,
                        UnattemptedCount = unattempted,
                        PositiveScore = positive,
                        NegativeDeduction = negative,
                        TotalScore = netScore,
                        MaxScore = maxScore,
                        Percentage = ComputePercentage(Math.Max(0, netScore), maxScore)
                    };
                })
                .ToList();
        }
    }
}
