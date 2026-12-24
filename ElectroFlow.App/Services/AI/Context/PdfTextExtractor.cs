using System.IO;
using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace ElectroFlow.App.Services.AI.Context;

public sealed record ExtractedDocumentPage(int PageNumber, string Text);

public static class PdfTextExtractor
{
    public static IReadOnlyList<ExtractedDocumentPage> ExtractPages(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string ext = Path.GetExtension(filePath).ToLowerInvariant();

        if (ext == ".pdf")
            return ExtractPdfPages(filePath);

        return ExtractPlainTextPages(filePath);
    }

    private static IReadOnlyList<ExtractedDocumentPage> ExtractPdfPages(string filePath)
    {
        var pages = new List<ExtractedDocumentPage>();
        using var document = PdfDocument.Open(filePath);
        foreach (var page in document.GetPages())
        {
            string text = ContentOrderTextExtractor.GetText(page);
            if (string.IsNullOrWhiteSpace(text))
                text = page.Text ?? "";
            pages.Add(new ExtractedDocumentPage(page.Number, NormalizeWhitespace(text)));
        }
        return pages;
    }

    private static IReadOnlyList<ExtractedDocumentPage> ExtractPlainTextPages(string filePath)
    {
        string raw = File.ReadAllText(filePath, Encoding.UTF8);
        string normalized = NormalizeWhitespace(raw);
        if (string.IsNullOrWhiteSpace(normalized))
            return [];

        const int charsPerPage = 3200;
        var pages = new List<ExtractedDocumentPage>();
        int idx = 0;
        int pageNum = 1;
        while (idx < normalized.Length)
        {
            int len = Math.Min(charsPerPage, normalized.Length - idx);
            if (idx + len < normalized.Length)
            {
                int lastBreak = normalized.LastIndexOf('\n', idx + len - 1, Math.Min(len, 400));
                if (lastBreak > idx + 400)
                    len = lastBreak - idx + 1;
            }
            pages.Add(new ExtractedDocumentPage(pageNum++, normalized.Substring(idx, len).Trim()));
            idx += len;
        }
        return pages;
    }

    private static string NormalizeWhitespace(string input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        return input.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
    }
}
