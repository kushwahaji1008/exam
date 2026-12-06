using ExamPlatform.BuildingBlocks.Common;

namespace ResultService.Services
{
    /// <summary>
    /// Backward-compatible wrapper delegating PDF rendering to shared BuildingBlocks.Common.PdfDocumentBuilder.
    /// </summary>
    public static class PdfDocumentHelper
    {
        public static byte[] BuildDocument(string title, IEnumerable<string> bodyLines) =>
            PdfDocumentBuilder.BuildDocument(title, bodyLines);

        public static byte[] BuildResponseSheetPdf(ResponseSheetPdfModel model) =>
            PdfDocumentBuilder.BuildResponseSheetPdf(model);
    }
}
