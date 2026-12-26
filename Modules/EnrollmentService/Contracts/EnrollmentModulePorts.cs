using ExamPlatform.BuildingBlocks.Abstractions;

namespace EnrollmentService.Services
{
    public class PurchaseableCourseInfo
    {
        public string CourseId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public decimal CoursePrice { get; set; }
        public decimal DiscountCoursePrice { get; set; }
        public decimal EffectivePrice => DiscountCoursePrice > 0 && DiscountCoursePrice < CoursePrice
            ? DiscountCoursePrice
            : CoursePrice;
        public bool HasValidPricing => CoursePrice >= 0 && DiscountCoursePrice >= 0 && DiscountCoursePrice <= CoursePrice;
        public bool IsPublished { get; set; }
        public string CreatedBy { get; set; } = string.Empty;
        public List<string> InstructorIds { get; set; } = new();

        public bool IsInstructor(string userId) =>
            !string.IsNullOrWhiteSpace(userId) &&
            (string.Equals(CreatedBy, userId, StringComparison.Ordinal) || InstructorIds.Contains(userId));
    }

    public class PurchaseableSeriesSummary
    {
        public string SeriesId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public decimal Price { get; set; }
        public decimal DiscountPrice { get; set; }
        public decimal EffectivePrice => DiscountPrice > 0 && DiscountPrice < Price ? DiscountPrice : Price;
        public bool IsPublished { get; set; }
    }

    public class PurchaseableExamInfo
    {
        public string ExamId { get; set; } = string.Empty;
        public string CourseId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public bool IsOpenForPurchase { get; set; }
        public bool IsFreePreview { get; set; } = false;
        public List<string> BlockedStudents { get; set; } = new();
        public List<PurchaseableSeriesSummary> ContainingSeries { get; set; } = new();
    }

    public class PurchaseableSeriesInfo
    {
        public string SeriesId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public decimal Price { get; set; }
        public decimal DiscountPrice { get; set; }
        public decimal EffectivePrice => DiscountPrice > 0 && DiscountPrice < Price ? DiscountPrice : Price;
        public bool HasValidPricing => Price >= 0 && DiscountPrice >= 0 && DiscountPrice <= Price;
        public bool IsArchived { get; set; }
        public int? MaxEnrollments { get; set; }
        public DateTime? AccessStartUtc { get; set; }
        public DateTime? AccessEndUtc { get; set; }
        public List<string> ExamIds { get; set; } = new();
    }

    public interface IExamPurchaseCatalog
    {
        Task<PurchaseableExamInfo?> GetExamInfoAsync(string examId);
        Task<PurchaseableSeriesInfo?> GetSeriesInfoAsync(string seriesId);
        Task<HashSet<string>> GetSeriesExamIdsAsync(IEnumerable<string> seriesIds);
    }

    public interface ICoursePurchaseCatalog
    {
        Task<PurchaseableCourseInfo?> GetCourseInfoAsync(string courseId);
        Task<bool> IncrementEnrollmentCountAsync(string courseId);
    }

    public interface IWalletPaymentPort
    {
        Task<(bool Success, string Message)> DebitAsync(
            string userId,
            decimal amount,
            string idempotencyKey,
            string referenceId,
            string sourceService,
            string? description = null);

        Task<(bool Success, string Message)> CreditRefundAsync(
            string userId,
            decimal amount,
            string idempotencyKey,
            string referenceId,
            string description);
    }

    public sealed record EnrollmentActivatedIntegrationEvent(
        string EnrollmentId,
        string UserId,
        string ItemType,
        string ItemId,
        decimal CoinsPaid,
        string WalletTransactionId,
        DateTime OccurredAtUtc) : IntegrationEventBase;
}
