using System.Text;
using Chitalium.Core;
using ClosedXML.Excel;
using DocumentFormat.OpenXml.Packaging;
using MimeKit;
using UglyToad.PdfPig;

namespace Chitalium.Reports;

/// <summary>
/// Текст от прикачени файлове за търсене по съдържание: Word (.docx), Excel (.xlsx), PDF с текстов слой,
/// имейл (.eml) и текстови файлове. Снимки и сканирани PDF без текстов слой не се разчитат (няма OCR).
/// </summary>
public sealed class TextExtractor : ITextExtractor
{
    public string? Extract(string file) => Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".docx" or ".docm" or ".dotx" => Docx(file),
        ".xlsx" or ".xlsm" => Xlsx(file),
        ".pdf" => Pdf(file),
        ".eml" => Eml(file),
        ".txt" or ".csv" or ".md" => File.ReadAllText(file),
        _ => null
    };

    private static string Docx(string file)
    {
        using var doc = WordprocessingDocument.Open(file, false);
        var sb = new StringBuilder();
        foreach (var root in WordPlaceholders.Roots(doc))
            sb.Append(' ').Append(string.Join(' ', root.Descendants<DocumentFormat.OpenXml.Wordprocessing.Paragraph>().Select(p => p.InnerText)));
        return sb.ToString();
    }

    private static string Xlsx(string file)
    {
        using var wb = new XLWorkbook(file);
        var sb = new StringBuilder();
        foreach (var ws in wb.Worksheets)
        foreach (var cell in ws.CellsUsed())
            sb.Append(cell.GetFormattedString()).Append(' ');
        return sb.ToString();
    }

    private static string Pdf(string file)
    {
        using var pdf = PdfDocument.Open(file);
        var sb = new StringBuilder();
        foreach (var page in pdf.GetPages())
        {
            sb.Append(string.Join(' ', page.GetWords().Select(w => w.Text))).Append(' ');
            if (sb.Length > Chitalium.Services.AttachmentService.MaxContentChars) break;
        }
        return sb.ToString();
    }

    private static string Eml(string file)
    {
        var msg = MimeMessage.Load(file);
        return string.Join(' ', msg.From.ToString(), msg.To.ToString(), msg.Subject, msg.TextBody ?? HtmlToText(msg.HtmlBody));
    }

    private static string HtmlToText(string? html) =>
        html is null ? "" : System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(html, "<[^>]+>", " "));
}
