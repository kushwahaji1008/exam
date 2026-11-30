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
            var grade = new QuestionGrade
            {
                QuestionId = q.QuestionId,
                MaxScore = q.Marks,
                Score = 0,
                IsCorrect = false,
                NeedsManualGrading = false
            };

            var qType = q.QuestionType?.Trim() ?? string.Empty;
            var hasMultipleOptions = (q.SelectedOptions ?? new List<string>())
                .Any(o => !string.IsNullOrWhiteSpace(o));

            bool attempted = !string.IsNullOrWhiteSpace(q.SelectedOption)
                          || hasMultipleOptions
                          || !string.IsNullOrWhiteSpace(q.TextAnswer)
                          || !string.IsNullOrWhiteSpace(q.CodeAnswer);

            if (!attempted)
            {
                return grade;
            }

            if (qType.Equals("Subjective", StringComparison.OrdinalIgnoreCase)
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
    }
}
