using System.Text;
using Chitalium.Core;
using ClosedXML.Excel;
using DocumentFormat.OpenXml.Packaging;
using MimeKit;
using UglyToad.PdfPig;

namespace Chitalium.Reports;

/// <summary>
/// Текст от прикачени файлове за търсене по съдържание: Word (.docx), Excel (.xlsx), PDF, имейл (.eml) и текстови файлове.
/// С OCR – и снимки (JPEG, PNG, TIFF, BMP) и сканирани PDF без текстов слой.
/// </summary>
public sealed class TextExtractor(IOcrEngine? engine = null) : ITextExtractor
{
    /// <summary>Най-много толкова страници от един сканиран PDF се разпознават (около 2–5 секунди на страница).</summary>
    public const int MaxOcrPages = 60;

    public bool CanOcr => engine?.IsAvailable == true;

    public string? Extract(string file, bool ocr = true, CancellationToken ct = default) => Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".docx" or ".docm" or ".dotx" => Docx(file),
        ".xlsx" or ".xlsm" => Xlsx(file),
        ".pdf" => Pdf(file, ocr && CanOcr, ct),
        ".eml" => Eml(file),
        ".txt" or ".csv" or ".md" => File.ReadAllText(file),
        ".jpg" or ".jpeg" or ".png" or ".tif" or ".tiff" or ".bmp" or ".gif" => ocr && CanOcr ? engine!.Recognize(File.ReadAllBytes(file), ct) : null,
        _ => null
    };

    private IOcrEngine? Ocr => engine;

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

    private string Pdf(string file, bool withOcr, CancellationToken ct)
    {
        using var pdf = PdfDocument.Open(file);
        var sb = new StringBuilder();
        var ocrPages = 0;
        foreach (var page in pdf.GetPages())
        {
            var text = string.Join(' ', page.GetWords().Select(w => w.Text));
            sb.Append(text).Append(' ');
            // Страница без текстов слой (сканирана) – разпознаване на изображенията в нея.
            if (withOcr && text.Count(char.IsLetter) < 20 && ocrPages < MaxOcrPages)
            {
                foreach (var image in page.GetImages())
                {
                    if (image.WidthInSamples < 300 || image.HeightInSamples < 300) continue; // лога, печати, дребни елементи
                    var bytes = ImageBytes(image);
                    if (bytes is null) continue;
                    try
                    {
                        sb.Append(Ocr!.Recognize(bytes, ct)).Append(' ');
                    }
                    // Спряна обработка не е „страница без текст“: иначе половината документ остава завинаги извън търсенето.
                    catch (Exception ex) when (ex is not (OperationCanceledException or ObjectDisposedException))
                    {
                        // Формат, който библиотеката не разчита – страницата остава без текст.
                    }
                }
                ocrPages++;
            }
            if (sb.Length > Chitalium.Services.AttachmentService.MaxContentChars) break;
        }
        return sb.ToString();
    }

    /// <summary>JPEG се подава както е; останалите формати – като PNG, ако PdfPig може да ги декодира.</summary>
    private static byte[]? ImageBytes(UglyToad.PdfPig.Content.IPdfImage image)
    {
        var raw = image.RawBytes;
        if (raw.Length > 3 && raw[0] == 0xFF && raw[1] == 0xD8 && raw[2] == 0xFF) return raw.ToArray(); // JPEG (DCTDecode)
        return image.TryGetPng(out var png) ? png : null;
    }

    private static string Eml(string file)
    {
        EmailImportService.EnsureEncodings();
        var msg = MimeMessage.Load(file);
        return string.Join(' ', msg.From.ToString(), msg.To.ToString(), msg.Subject, msg.TextBody ?? HtmlToText(msg.HtmlBody));
    }

    private static string HtmlToText(string? html) =>
        html is null ? "" : System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(html, "<[^>]+>", " "));
}
