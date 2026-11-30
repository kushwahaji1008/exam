using ExamPlatform.BuildingBlocks.Common;

namespace AnalyticsService.Services
{
    public static class AnalyticsPdfHelper
    {
        public static byte[] BuildReportPdf(string title, IEnumerable<string> lines) =>
            PdfDocumentBuilder.BuildDocument(title, lines);
    }
}
