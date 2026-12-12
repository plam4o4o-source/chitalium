using Chitalium.Core;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace Chitalium.Reports;

/// <summary>Сглобява сканираните страници (JPEG/PNG) в един PDF файл – всяка страница е A4, а изображението е вписано в нея.</summary>
public static class ScanPdf
{
    private const double A4Width = 595.28, A4Height = 841.89, Margin = 0;

    public static void ImagesToPdf(IReadOnlyList<string> images, string target)
    {
        if (images.Count == 0) throw new ValidationException("Няма сканирани страници.");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(target))!);
        using var pdf = new PdfDocument();
        pdf.Info.Title = Path.GetFileNameWithoutExtension(target);
        pdf.Info.Creator = "CHITALIUM";
        foreach (var file in images)
        {
            using var img = XImage.FromFile(file);
            var landscape = img.PixelWidth > img.PixelHeight;
            var page = pdf.AddPage();
            page.Width = XUnit.FromPoint(landscape ? A4Height : A4Width);
            page.Height = XUnit.FromPoint(landscape ? A4Width : A4Height);
            var w = page.Width.Point - 2 * Margin;
            var h = page.Height.Point - 2 * Margin;
            var scale = Math.Min(w / img.PixelWidth, h / img.PixelHeight);
            var dw = img.PixelWidth * scale;
            var dh = img.PixelHeight * scale;
            using var g = XGraphics.FromPdfPage(page);
            g.DrawImage(img, Margin + (w - dw) / 2, Margin + (h - dh) / 2, dw, dh);
        }
        pdf.Save(target);
    }
}
