using System.Globalization;
using System.Text;

namespace ExamPlatform.BuildingBlocks.Common;

/// <summary>
/// Shared, specification-compliant multi-page PDF 1.4 generator for certificates,
/// result reports, and analytics exports without external native dependencies.
/// </summary>
public static class PdfDocumentBuilder
{
    private const int LinesPerPage = 42;
    private const int StartY = 760;
    private const int LeadingPoints = 15;
    private const int MaxCharsPerLine = 92;

    public static byte[] BuildDocument(string title, IEnumerable<string> bodyLines)
    {
        var wrappedLines = new List<string>();
        foreach (var raw in bodyLines ?? Array.Empty<string>())
        {
            var text = raw ?? string.Empty;
            if (text.Length <= MaxCharsPerLine)
            {
                wrappedLines.Add(text);
                continue;
            }

            for (int offset = 0; offset < text.Length; offset += MaxCharsPerLine)
            {
                int len = Math.Min(MaxCharsPerLine, text.Length - offset);
                wrappedLines.Add(text.Substring(offset, len));
            }
        }

        var pages = ChunkPages(wrappedLines, LinesPerPage);
        if (pages.Count == 0)
        {
            pages.Add(new List<string>());
        }

        // Object layout:
        // 1 = Catalog, 2 = Pages, 3 = Helvetica Font
        // For each page i (0-based): pageObjId = 4 + i * 2, contentObjId = 5 + i * 2
        int pageCount = pages.Count;
        var pageKids = new StringBuilder();
        for (int i = 0; i < pageCount; i++)
        {
            if (i > 0) pageKids.Append(' ');
            pageKids.Append(4 + i * 2).Append(" 0 R");
        }

        var objects = new List<string>
        {
            "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n",
            $"2 0 obj\n<< /Type /Pages /Kids [{pageKids}] /Count {pageCount} >>\nendobj\n",
            "3 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n"
        };

        var safeTitle = EscapePdfText(string.IsNullOrWhiteSpace(title) ? "Report" : title);
        for (int i = 0; i < pageCount; i++)
        {
            int pageObjId = 4 + i * 2;
            int contentObjId = 5 + i * 2;

            var streamBuilder = new StringBuilder();
            streamBuilder.AppendLine("BT");
            streamBuilder.AppendLine("/F1 16 Tf");
            streamBuilder.AppendLine($"50 {StartY} Td");
            var heading = pageCount > 1
                ? $"{safeTitle} (Page {i + 1}/{pageCount})"
                : safeTitle;
            streamBuilder.AppendLine($"({heading}) Tj");
            streamBuilder.AppendLine("/F1 11 Tf");
            streamBuilder.AppendLine("0 -26 Td");

            foreach (var line in pages[i])
            {
                streamBuilder.AppendLine($"({EscapePdfText(line)}) Tj");
                streamBuilder.AppendLine($"0 -{LeadingPoints} Td");
            }
            streamBuilder.AppendLine("ET");

            var streamContent = streamBuilder.ToString();
            int streamByteLength = Encoding.ASCII.GetByteCount(streamContent);

            objects.Add(
                $"{pageObjId} 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents {contentObjId} 0 R /Resources << /Font << /F1 3 0 R >> >> >>\nendobj\n");
            objects.Add(
                $"{contentObjId} 0 obj\n<< /Length {streamByteLength} >>\nstream\n{streamContent}endstream\nendobj\n");
        }

        using var ms = new MemoryStream();
        void WriteAscii(string text)
        {
            var bytes = Encoding.ASCII.GetBytes(text);
            ms.Write(bytes, 0, bytes.Length);
        }

        WriteAscii("%PDF-1.4\n");

        var offsets = new List<long> { 0 };
        foreach (var obj in objects)
        {
            offsets.Add(ms.Position);
            WriteAscii(obj);
        }

        long xrefPosition = ms.Position;
        WriteAscii($"xref\n0 {objects.Count + 1}\n");
        WriteAscii("0000000000 65535 f \n");
        for (int i = 1; i < offsets.Count; i++)
        {
            WriteAscii(offsets[i].ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n");
        }

        WriteAscii($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\n");
        WriteAscii($"startxref\n{xrefPosition}\n%%EOF");

        return ms.ToArray();
    }

    private static List<List<string>> ChunkPages(List<string> lines, int pageSize)
    {
        var result = new List<List<string>>();
        for (int i = 0; i < lines.Count; i += pageSize)
        {
            result.Add(lines.GetRange(i, Math.Min(pageSize, lines.Count - i)));
        }
        return result;
    }

    private static string EscapePdfText(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (char ch in input)
        {
            char safe = ch <= 126 && ch >= 32 ? ch : '?';
            switch (safe)
            {
                case '\\': sb.Append(@"\\"); break;
                case '(': sb.Append(@"\("); break;
                case ')': sb.Append(@"\)"); break;
                default: sb.Append(safe); break;
            }
        }
        return sb.ToString();
    }
}
