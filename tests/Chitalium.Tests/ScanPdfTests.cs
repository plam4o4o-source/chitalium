using Chitalium.Reports;

namespace Chitalium.Tests;

public class ScanPdfTests : IDisposable
{
    // Малки изображения, каквито връща скенерът (JPEG 40×60 – портрет) и PNG 80×50 (пейзаж).
    private const string Jpeg = "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAoHBwgHBgoICAgLCgoLDhgQDg0NDh0VFhEYIx8lJCIfIiEmKzcvJik0KSEiMEExNDk7Pj4+JS5ESUM8SDc9Pjv/2wBDAQoLCw4NDhwQEBw7KCIoOzs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozv/wAARCAA8ACgDASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwDmaKKK8g/RAooooAKKKKACiiigAooooAKKKKACiiigAooooAKKKKACiiigAooooAKKKKAP/9k=";
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAFAAAAAyCAIAAABET8urAAAAWElEQVR4nO3PAQ3AIADAMEAI/qUgCxcn2VsF29z7jD9ZrwO+ZrjOcJ3hOsN1husM1xmuM1xnuM5wneE6w3WG6wzXGa4zXGe4znCd4TrDdYbrDNcZrjNcdwEvgwFoo1nxJgAAAABJRU5ErkJggg==";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "chitalium-scan-" + Guid.NewGuid().ToString("N"));
    public ScanPdfTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void Pages_BecomeOnePdf_WithA4PagesInRightOrientation()
    {
        var a = Path.Combine(_dir, "1.jpg");
        var b = Path.Combine(_dir, "2.png");
        File.WriteAllBytes(a, Convert.FromBase64String(Jpeg));
        File.WriteAllBytes(b, Convert.FromBase64String(Png));
        var target = Path.Combine(_dir, "out", "Сканиран.pdf");

        ScanPdf.ImagesToPdf([a, b], target);

        using var pdf = PdfSharp.Pdf.IO.PdfReader.Open(target, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        Assert.Equal(2, pdf.PageCount);
        Assert.True(pdf.Pages[0].Height.Point > pdf.Pages[0].Width.Point);
        Assert.True(pdf.Pages[1].Width.Point > pdf.Pages[1].Height.Point);
        Assert.Equal(595.28, Math.Min(pdf.Pages[1].Width.Point, pdf.Pages[1].Height.Point), 1);
    }

    [Fact]
    public void NoPages_IsRejected() =>
        Assert.Throws<Chitalium.Core.ValidationException>(() => ScanPdf.ImagesToPdf([], Path.Combine(_dir, "x.pdf")));
}
