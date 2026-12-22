using System.Text;
using Chitalium.Core;
using DocumentFormat.OpenXml.Wordprocessing;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace Chitalium.Reports;

/// <param name="File">Новият файл с вписан номер (оригиналът не се променя).</param>
/// <param name="UsedPlaceholder">Номерът е поставен на мястото на поле {НОМЕР}/{РЕГ_ИНДЕКС} (иначе – в горния десен ъгъл).</param>
/// <param name="Warning">Предупреждение за потребителя (напр. премахнат електронен подпис).</param>
public sealed record StampResult(string File, bool UsedPlaceholder, string? Warning);

/// <summary>
/// Вписва регистрационния номер във външен документ – Word (.docx) или PDF.
/// <list type="bullet">
/// <item>Word: на мястото на полетата {НОМЕР}, {РЕГ_ИНДЕКС}, {ДАТА}; ако ги няма – абзац горе вдясно.</item>
/// <item>PDF: регистрационен щемпел в горния десен ъгъл на първата страница.</item>
/// </list>
/// Създава се нов файл – оригиналът остава непроменен.
/// </summary>
public class DocumentStamper
{
    public static readonly string[] SupportedExtensions = [".docx", ".pdf"];

    public static bool IsSupported(string fileName) =>
        SupportedExtensions.Contains(Path.GetExtension(fileName).ToLowerInvariant());

    public StampResult Stamp(string sourceFile, string regIndex, DocumentDirection direction, string targetFile, string? organization = null)
    {
        if (!File.Exists(sourceFile)) throw new ValidationException("Файлът не съществува.");
        var ext = Path.GetExtension(sourceFile).ToLowerInvariant();
        if (Path.GetFullPath(sourceFile) == Path.GetFullPath(targetFile)) throw new ArgumentException("Новият файл трябва да е различен от оригинала.");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(targetFile))!);
        return ext switch
        {
            ".docx" => StampWord(sourceFile, regIndex, direction, targetFile),
            ".pdf" => StampPdf(sourceFile, regIndex, direction, targetFile, organization),
            ".doc" => throw new ValidationException("Старият формат на Word (.doc) не се поддържа. Запишете файла като .docx в Word и опитайте отново."),
            _ => throw new ValidationException("Номер може да се впише само в документи Word (.docx) и PDF."),
        };
    }

    public static string Label(DocumentDirection direction) => direction == DocumentDirection.Incoming ? "Вх. №" : "Изх. №";

    /// <summary>Име за файла с вписан номер: „Писмо (ИЗХ-0001-2026).pdf“.</summary>
    public static string StampedFileName(string original, string regIndex)
    {
        var tag = regIndex.Replace(" г.", "").Replace('/', '-').Replace(".", "");
        var tagParts = tag.Split('-');
        var shortTag = tagParts.Length >= 3 ? $"{tagParts[0]}-{tagParts[1]}-{tagParts[^1][^4..]}" : tag;
        return $"{Path.GetFileNameWithoutExtension(original)} ({shortTag}){Path.GetExtension(original)}";
    }

    // ------------------------------------------------------------ Word

    private static StampResult StampWord(string source, string regIndex, DocumentDirection direction, string target)
    {
        WritableFile.Copy(source, target);
        try
        {
            using var doc = WordPlaceholders.OpenEditable(target);
            var replaced = WordPlaceholders.ReplaceAll(doc, new Dictionary<string, string>
            {
                [WordPlaceholders.Number] = DocumentGenerator.NumberPart(regIndex),
                [WordPlaceholders.RegIndex] = regIndex,
                [WordPlaceholders.Date] = DocumentGenerator.DatePart(regIndex) ?? "",
            });
            if (replaced == 0)
            {
                var body = doc.MainDocumentPart!.Document!.Body ?? throw new ValidationException("Документът няма текст.");
                var p = WordText.Para($"{Label(direction)} {DocumentGenerator.NumberPart(regIndex)}", bold: true, size: 22,
                    align: JustificationValues.Right, spaceAfter: 200);
                var first = body.Elements<Paragraph>().FirstOrDefault() ?? (DocumentFormat.OpenXml.OpenXmlElement?)body.FirstChild;
                if (first is not null) first.InsertBeforeSelf(p);
                else body.Append(p);
                doc.MainDocumentPart.Document.Save();
            }
            return new StampResult(target, replaced > 0, null);
        }
        catch
        {
            TryDelete(target);
            throw;
        }
    }

    // ------------------------------------------------------------ PDF

    private static StampResult StampPdf(string source, string regIndex, DocumentDirection direction, string target, string? organization)
    {
        PdfFonts.EnsureResolver();
        string? warning = null;
        if (ContainsAscii(source, "/ByteRange"))
            warning = "PDF файлът е подписан с електронен подпис. Във файла с вписан номер подписът вече не е валиден, " +
                      "затова оригиналът също е запазен без промяна.";

        PdfDocument pdf;
        try
        {
            pdf = PdfReader.Open(source, PdfDocumentOpenMode.Modify);
        }
        catch (Exception ex) when (ex is not ValidationException)
        {
            throw new ValidationException(ex.Message.Contains("password", StringComparison.OrdinalIgnoreCase)
                ? "PDF файлът е защитен с парола и не може да бъде променян."
                : "PDF файлът не може да бъде отворен (повреден или неподдържан): " + ex.Message);
        }

        using (pdf)
        {
            if (pdf.PageCount == 0) throw new ValidationException("PDF файлът няма страници.");
            var page = pdf.Pages[0];
            // Рисува се в собствените координати на страницата, а завъртането (/Rotate – типично за скенери и телефони)
            // и видимата област (CropBox) се отчитат тук; иначе печатът пада настрани или извън видимото.
            var rotate = ((page.Rotate % 360) + 360) % 360;
            page.Rotate = 0;
            page.Orientation = PdfSharp.PageOrientation.Portrait;
            var media = page.MediaBox;
            var box = Visible(page.CropBox, media);
            using (var gfx = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append))
            {
                var title = new XFont(PdfFonts.Family, 7, XFontStyleEx.Regular);
                var main = new XFont(PdfFonts.Family, 10, XFontStyleEx.Bold);
                var lines = new List<(string Text, XFont Font)>();
                if (!string.IsNullOrWhiteSpace(organization)) lines.Add((Truncate(organization.Trim(), 48), title));
                lines.Add(($"{Label(direction)} {regIndex}", main));

                const double pad = 5, margin = 14;
                var width = lines.Max(l => gfx.MeasureString(l.Text, l.Font).Width) + 2 * pad;
                var height = lines.Sum(l => l.Font.GetHeight()) + 2 * pad;
                // Горният десен ъгъл, както го вижда читателят, става начало на координатите (y – надолу).
                var (cornerX, cornerY) = rotate switch
                {
                    90 => (box.X1, box.Y2),
                    180 => (box.X1, box.Y1),
                    270 => (box.X2, box.Y1),
                    _ => (box.X2, box.Y2)
                };
                gfx.TranslateTransform(cornerX, page.Height.Point - cornerY);
                gfx.RotateTransform(-rotate);
                var x = -width - margin;
                var y = margin;
                var blue = XColor.FromArgb(31, 78, 121);
                gfx.DrawRectangle(new XPen(blue, 1), new XSolidBrush(XColor.FromArgb(235, 255, 255, 255)), x, y, width, height);
                var cy = y + pad;
                foreach (var (text, font) in lines)
                {
                    gfx.DrawString(text, font, new XSolidBrush(blue), new XRect(x, cy, width, font.GetHeight()), XStringFormats.TopCenter);
                    cy += font.GetHeight();
                }
            }
            page.Rotate = rotate;
            try
            {
                pdf.Save(target);
            }
            catch
            {
                TryDelete(target);
                throw;
            }
        }
        return new StampResult(target, false, warning);
    }

    private static PdfRectangle Visible(PdfRectangle crop, PdfRectangle media)
    {
        if (crop.IsZero || crop.Width <= 0 || crop.Height <= 0) return media;
        // CropBox може да излиза извън листа – вижда се само общата част.
        double x1 = Math.Max(crop.X1, media.X1), y1 = Math.Max(crop.Y1, media.Y1), x2 = Math.Min(crop.X2, media.X2), y2 = Math.Min(crop.Y2, media.Y2);
        return x2 > x1 && y2 > y1 ? new PdfRectangle(new XPoint(x1, y1), new XPoint(x2, y2)) : media;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    private static bool ContainsAscii(string file, string token)
    {
        var bytes = File.ReadAllBytes(file);
        var t = Encoding.ASCII.GetBytes(token);
        return bytes.AsSpan().IndexOf(t) >= 0;
    }

    private static void TryDelete(string f)
    {
        try
        {
            if (File.Exists(f)) File.Delete(f);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>Шрифт с кирилица за PDF: Arial в Windows, Liberation Sans/DejaVu Sans в Linux (за тестовете).</summary>
internal sealed class PdfFonts : IFontResolver
{
    public const string Family = "ChitaliumSans";
    private static readonly object Gate = new();

    private static readonly string[][] Candidates =
    [
        [@"%WINDIR%\Fonts\arial.ttf", "/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf", "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf"],
        [@"%WINDIR%\Fonts\arialbd.ttf", "/usr/share/fonts/truetype/liberation/LiberationSans-Bold.ttf", "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf"],
    ];

    public static void EnsureResolver()
    {
        lock (Gate)
        {
            if (GlobalFontSettings.FontResolver is PdfFonts) return;
            GlobalFontSettings.FontResolver = new PdfFonts();
        }
    }

    public FontResolverInfo? ResolveTypeface(string familyName, bool bold, bool italic) =>
        new(bold ? "bold" : "regular");

    public byte[]? GetFont(string faceName)
    {
        var list = Candidates[faceName == "bold" ? 1 : 0];
        foreach (var c in list)
        {
            var path = Environment.ExpandEnvironmentVariables(c);
            if (File.Exists(path)) return File.ReadAllBytes(path);
        }
        throw new ValidationException("Не е намерен шрифт с кирилица (Arial) за вписване на номера в PDF.");
    }
}
