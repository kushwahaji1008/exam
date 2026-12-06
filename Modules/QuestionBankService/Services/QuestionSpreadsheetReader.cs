using System.Data;
using System.Text;
using ClosedXML.Excel;
using ExcelDataReader;
using ExamPlatform.BuildingBlocks.Security;
using QuestionBankService.Models;

namespace QuestionBankService.Services;

/// <summary>
/// Reads bilingual question spreadsheets (.csv, .xlsx, .xls), generates downloadable bilingual templates,
/// and builds row-wise validation error reports without losing UTF-8 / Devanagari characters.
/// </summary>
public static class QuestionSpreadsheetReader
{
    static QuestionSpreadsheetReader()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private static readonly string[] TemplateHeaders =
    {
        "QuestionText_En", "QuestionText_Hi",
        "Instructions_En", "Instructions_Hi",
        "Type",
        "OptionA_En", "OptionA_Hi",
        "OptionB_En", "OptionB_Hi",
        "OptionC_En", "OptionC_Hi",
        "OptionD_En", "OptionD_Hi",
        "OptionE_En", "OptionE_Hi",
        "OptionF_En", "OptionF_Hi",
        "CorrectOption",
        "Explanation_En", "Explanation_Hi",
        "Difficulty", "Category", "Subject", "Topic", "Subtopic", "Chapter",
        "Marks", "NegativeMarks",
        "MatchPairs",
        "Assertion_En", "Assertion_Hi",
        "Reason_En", "Reason_Hi",
        "NumericalAnswer", "NumericalTolerance", "NumericalUnit",
        "Passage_En", "Passage_Hi",
        "CodeSnippet", "Tags", "Status"
    };

    public static List<List<string>> ParseSpreadsheetRows(
        byte[] fileBytes,
        string fileName,
        Func<string, List<List<string>>> csvParser)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (ext == ".csv" || string.IsNullOrEmpty(ext))
        {
            var text = new UTF8Encoding(false, false).GetString(fileBytes);
            if (text.StartsWith('\uFEFF'))
                text = text[1..];
            return csvParser(text);
        }

        if (ext == ".xlsx")
        {
            using var ms = new MemoryStream(fileBytes, writable: false);
            using var wb = new XLWorkbook(ms);
            var ws = wb.Worksheets.FirstOrDefault();
            if (ws == null) return new List<List<string>>();

            var range = ws.RangeUsed();
            if (range == null) return new List<List<string>>();

            int maxCol = range.LastColumn().ColumnNumber();
            int maxRow = range.LastRow().RowNumber();
            var rows = new List<List<string>>(maxRow);

            for (int r = range.FirstRow().RowNumber(); r <= maxRow; r++)
            {
                var rowList = new List<string>(maxCol);
                bool anyNonEmpty = false;
                for (int c = range.FirstColumn().ColumnNumber(); c <= maxCol; c++)
                {
                    var cellText = ws.Cell(r, c).GetFormattedString()?.Trim() ?? string.Empty;
                    if (!string.IsNullOrEmpty(cellText)) anyNonEmpty = true;
                    rowList.Add(cellText);
                }
                if (anyNonEmpty)
                    rows.Add(rowList);
            }
            return rows;
        }

        if (ext == ".xls")
        {
            using var ms = new MemoryStream(fileBytes, writable: false);
            using var reader = ExcelReaderFactory.CreateReader(ms);
            var ds = reader.AsDataSet();
            if (ds.Tables.Count == 0) return new List<List<string>>();
            var table = ds.Tables[0];
            var rows = new List<List<string>>(table.Rows.Count);
            foreach (DataRow dr in table.Rows)
            {
                var rowList = new List<string>(table.Columns.Count);
                bool anyNonEmpty = false;
                for (int c = 0; c < table.Columns.Count; c++)
                {
                    var val = dr[c]?.ToString()?.Trim() ?? string.Empty;
                    if (!string.IsNullOrEmpty(val)) anyNonEmpty = true;
                    rowList.Add(val);
                }
                if (anyNonEmpty)
                    rows.Add(rowList);
            }
            return rows;
        }

        throw new InvalidOperationException($"Unsupported file extension '{ext}'. Supported extensions: .csv, .xlsx, .xls.");
    }

    public static (byte[] Bytes, string ContentType, string FileName) GenerateBilingualCsvTemplate()
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", TemplateHeaders.Select(CsvSecuritySanitizer.EscapeCell)));
        sb.AppendLine(string.Join(",",
            CsvSecuritySanitizer.EscapeCell("What is the SI unit of Force?"),
            CsvSecuritySanitizer.EscapeCell("बल का SI मात्रक क्या है?"),
            CsvSecuritySanitizer.EscapeCell("Choose the single correct option."),
            CsvSecuritySanitizer.EscapeCell("सही विकल्प चुनें।"),
            CsvSecuritySanitizer.EscapeCell("MCQ"),
            CsvSecuritySanitizer.EscapeCell("Joule"), CsvSecuritySanitizer.EscapeCell("जूल"),
            CsvSecuritySanitizer.EscapeCell("Newton"), CsvSecuritySanitizer.EscapeCell("न्यूटन"),
            CsvSecuritySanitizer.EscapeCell("Watt"), CsvSecuritySanitizer.EscapeCell("वाट"),
            CsvSecuritySanitizer.EscapeCell("Pascal"), CsvSecuritySanitizer.EscapeCell("पास्कल"),
            "", "", "", "",
            CsvSecuritySanitizer.EscapeCell("B"),
            CsvSecuritySanitizer.EscapeCell("Newton (N) is the SI unit of force."),
            CsvSecuritySanitizer.EscapeCell("न्यूटन (N) बल का SI मात्रक है।"),
            CsvSecuritySanitizer.EscapeCell("Easy"),
            CsvSecuritySanitizer.EscapeCell("Physics"),
            CsvSecuritySanitizer.EscapeCell("Mechanics"),
            CsvSecuritySanitizer.EscapeCell("Laws of Motion"),
            CsvSecuritySanitizer.EscapeCell("Units"),
            CsvSecuritySanitizer.EscapeCell("Chapter 1"),
            "1", "0.25", "", "", "", "", "", "", "", "", "", "", "",
            CsvSecuritySanitizer.EscapeCell("si-unit;mechanics"),
            CsvSecuritySanitizer.EscapeCell("Published")));

        var bom = Encoding.UTF8.GetPreamble();
        var body = Encoding.UTF8.GetBytes(sb.ToString());
        var bytes = new byte[bom.Length + body.Length];
        Buffer.BlockCopy(bom, 0, bytes, 0, bom.Length);
        Buffer.BlockCopy(body, 0, bytes, bom.Length, body.Length);
        return (bytes, "text/csv; charset=utf-8", "questions_bilingual_template.csv");
    }

    public static (byte[] Bytes, string ContentType, string FileName) GenerateBilingualExcelTemplate()
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Questions");
        for (int i = 0; i < TemplateHeaders.Length; i++)
        {
            var cell = ws.Cell(1, i + 1);
            cell.Value = TemplateHeaders[i];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#EEF2FF");
        }

        var sample = new string[]
        {
            "What is the SI unit of Force?", "बल का SI मात्रक क्या है?",
            "Choose the single correct option.", "सही विकल्प चुनें।",
            "MCQ",
            "Joule", "जूल",
            "Newton", "न्यूटन",
            "Watt", "वाट",
            "Pascal", "पास्कल",
            "", "", "", "",
            "B",
            "Newton (N) is the SI unit of force.", "न्यूटन (N) बल का SI मात्रक है।",
            "Easy", "Physics", "Mechanics", "Laws of Motion", "Units", "Chapter 1",
            "1", "0.25", "", "", "", "", "", "", "", "", "", "", "", "si-unit;mechanics", "Published"
        };
        for (int i = 0; i < sample.Length; i++)
        {
            ws.Cell(2, i + 1).Value = sample[i];
        }
        ws.Columns().AdjustToContents(1, 35);

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return (ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "questions_bilingual_template.xlsx");
    }

    public static string BuildErrorReportCsv(IEnumerable<CsvImportErrorDto> items)
    {
        var sb = new StringBuilder();
        sb.AppendLine("RowNumber,Severity,Field,QuestionPreview,Message");
        foreach (var item in items)
        {
            sb.AppendLine(string.Join(",",
                item.RowNumber.ToString(),
                CsvSecuritySanitizer.EscapeCell(item.Severity),
                CsvSecuritySanitizer.EscapeCell(item.Field ?? string.Empty),
                CsvSecuritySanitizer.EscapeCell(item.QuestionPreview),
                CsvSecuritySanitizer.EscapeCell(item.Error)));
        }
        return sb.ToString();
    }
}
