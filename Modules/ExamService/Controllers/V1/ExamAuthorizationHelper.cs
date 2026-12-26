using System.Security.Claims;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamService.Models;

namespace ExamService.Controllers.V1
{
    /// <summary>
    /// Shared controller-level authorization and student response projection helper for Examination endpoints.
    /// </summary>
    internal static class ExamAuthorizationHelper
    {
        public static string? GetUserId(ClaimsPrincipal user) =>
            user.FindFirst("userId")?.Value
            ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? user.FindFirst("sub")?.Value;

        public static string? GetUserRole(ClaimsPrincipal user) =>
            user.FindAll(ClaimTypes.Role).Select(c => c.Value).FirstOrDefault(v => !int.TryParse(v, out _))
            ?? user.FindFirst(ClaimTypes.Role)?.Value;

        public static bool IsAdmin(ClaimsPrincipal user) =>
            user.IsInRole("Admin") || user.IsInRole("SuperAdmin");

        public static bool IsStaff(ClaimsPrincipal user) =>
            user.IsInRole("Teacher") || IsAdmin(user);

        public static bool CanManage(ClaimsPrincipal user, string? createdBy)
        {
            if (IsAdmin(user)) return true;
            if (!user.IsInRole("Teacher")) return false;

            var userId = GetUserId(user);
            return !string.IsNullOrWhiteSpace(userId)
                   && !string.IsNullOrWhiteSpace(createdBy)
                   && string.Equals(createdBy, userId, StringComparison.Ordinal);
        }

        public static async Task<bool> CanManageExamAsync(
            ClaimsPrincipal user,
            Exam exam,
            IStaffScopeAuthorizationPort? scopeAuth,
            CancellationToken ct = default)
        {
            if (user.IsInRole("SuperAdmin")) return true;

            var userId = GetUserId(user);
            var role = GetUserRole(user);

            if (user.IsInRole("Admin"))
            {
                if (scopeAuth != null)
                    return await scopeAuth.CanAccessExamAsync(exam.ExamId, userId, "Admin", ct);
                return true;
            }

            if (CanManage(user, exam.CreatedBy)) return true;
            if (!user.IsInRole("Teacher") || scopeAuth == null)
                return false;

            return await scopeAuth.CanAccessExamAsync(exam.ExamId, userId, role, ct);
        }

        public static bool CanStudentView(Exam exam, string? userId)
        {
            bool isVisibleStatus = exam.Status is ExamStatus.Published or ExamStatus.Scheduled or ExamStatus.Active or ExamStatus.Completed;
            if (!isVisibleStatus) return false;

            var normalizedUserId = userId ?? string.Empty;
            if (exam.BlockedStudents.Contains(normalizedUserId)) return false;
            return exam.AllowedStudents.Count == 0 || exam.AllowedStudents.Contains(normalizedUserId);
        }

        public static object ToStudentSafeSection(ExamSection section) => new
        {
            section.Id,
            section.Title,
            section.Description,
            section.OrderIndex,
            section.MarksPerQuestion,
            section.NegativeMarksPerQuestion,
            questionCount = section.QuestionIds.Count,
            totalMarks = Math.Round(section.QuestionIds.Count * (section.MarksPerQuestion > 0 ? section.MarksPerQuestion : 1.0), 2, MidpointRounding.AwayFromZero),
            questionIds = Array.Empty<string>()
        };

        public static object ToStudentSafeExam(Exam exam) => new
        {
            exam.Id,
            exam.ExamId,
            exam.CourseId,
            exam.ExamSeriesId,
            exam.ExamSeriesSectionId,
            exam.IsFreePreview,
            exam.Title,
            exam.Description,
            exam.ThumbnailUrl,
            exam.DurationMinutes,
            exam.ScheduledStartTime,
            exam.ScheduledEndTime,
            exam.Type,
            exam.Status,
            exam.CreatedBy,
            exam.CreatedAt,
            questionCount = exam.QuestionIds.Count + exam.Sections.Sum(s => s.QuestionIds.Count),
            questionIds = Array.Empty<string>(),
            sections = exam.Sections.OrderBy(s => s.OrderIndex).Select(ToStudentSafeSection).ToList(),
            exam.Settings,
            exam.Grading,
            exam.InstructionsHtml,
            exam.DefaultMarksPerQuestion,
            exam.DefaultNegativeMarksPerQuestion,
            exam.TotalMarks,
            exam.PassingMarks,
            hasAnswerKey = exam.AnswerKey.Count > 0,
            exam.AnswerKeyUploadedAt,
            exam.Version
        };
    }
}
