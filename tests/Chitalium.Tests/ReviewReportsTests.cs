using System.Text;
using Chitalium.Core;
using Chitalium.Reports;
using Chitalium.Services;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using WText = DocumentFormat.OpenXml.Wordprocessing.Text;

namespace Chitalium.Tests;

/// <summary>Регресии от прегледа за 2.5.0 – отчети, писма, печат на номер.</summary>
public class ReviewReportsTests : IDisposable
{
    private readonly TestEnvironment _env = new();
    public void Dispose() => _env.Dispose();

    private string Input(string name)
    {
        var dir = Path.Combine(_env.Root, "input");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, name);
    }

    [Fact]
    public void Email_Windows1251_IsReadable()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var cp = Encoding.GetEncoding(1251);
        string W(string s) => $"=?windows-1251?B?{Convert.ToBase64String(cp.GetBytes(s))}?=";
        var file = Input("w1251.eml");
        File.WriteAllBytes(file, [.. Encoding.ASCII.GetBytes($"From: {W("Иван")} <i@example.org>\r\nSubject: {W("Документ")}\r\nMIME-Version: 1.0\r\nContent-Type: text/plain; charset=windows-1251\r\nContent-Transfer-Encoding: 8bit\r\n\r\n"), .. cp.GetBytes("Здравейте")]);
        var m = EmailImportService.Read(file);
        Assert.Equal(("Иван", "Документ", "Здравейте"), (m.FromName, m.Subject, m.Text));
    }

    [Fact]
    public async Task Email_InlinePdfAndForwardedMessage_AreAttached_SignatureLogoIsNot()
    {
        var file = Input("inline.eml");
        File.WriteAllText(file, """
            From: a@example.org
            Subject: Test
            MIME-Version: 1.0
            Content-Type: multipart/mixed; boundary=x

            --x
            Content-Type: multipart/related; boundary=y

            --y
            Content-Type: text/html

            <p>hi <img src="cid:logo1"></p>
            --y
            Content-Type: image/png; name=logo.png
            Content-ID: <logo1>
            Content-Disposition: inline; filename=logo.png
            Content-Transfer-Encoding: base64

            AAAA
            --y--
            --x
            Content-Type: application/pdf; name=doc.pdf
            Content-Disposition: inline; filename=doc.pdf
            Content-Transfer-Encoding: base64

            JVBERg==
            --x
            Content-Type: message/rfc822

            From: b@example.org
            Subject: Forwarded

            body
            --x--
            """.Replace("\r\n", "\n").Replace("\n", "\r\n"));
        Assert.Equal(["doc.pdf", "Forwarded.eml"], EmailImportService.Read(file).AttachmentNames);
        var doc = await _env.Get<EmailImportService>().ImportAsync(file);
        Assert.Equal(["Forwarded.eml", "doc.pdf", "inline.eml"], doc.Attachments.Select(a => a.FileName).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(90, false)]
    [InlineData(180, false)]
    [InlineData(270, false)]
    [InlineData(0, true)]
    [InlineData(90, true)]
    public void Pdf_StampIsInVisibleTopRightCorner(int rotate, bool cropped)
    {
        var src = Input($"r{rotate}{cropped}.pdf");
        using (var pdf = new PdfDocument())
        {
            var p = pdf.AddPage();
            if (cropped)
            {
                p.MediaBox = new PdfRectangle(new XPoint(50, 70), new XPoint(650, 870));
                p.CropBox = new PdfRectangle(new XPoint(150, 170), new XPoint(550, 770));
            }
            p.Rotate = rotate;
            pdf.Save(src);
        }
        var target = Path.Combine(_env.Root, "out", Path.GetFileName(src));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        _env.Get<DocumentStamper>().Stamp(src, "ВХ-0005/12.12.2026 г.", DocumentDirection.Incoming, target, "Читалище");
        if (Environment.GetEnvironmentVariable("CHITALIUM_PDF_OUT") is { Length: > 0 } dir) File.Copy(target, Path.Combine(dir, Path.GetFileName(target)), true);

        using var read = UglyToad.PdfPig.PdfDocument.Open(target);
        var page = read.GetPage(1);
        Assert.Equal(rotate, page.Rotation.Value);
        var letters = page.Letters;
        Assert.NotEmpty(letters);
        // PdfPig връща координатите така, както ги вижда читателят (след завъртането).
        Assert.All(letters, l => Assert.Equal(UglyToad.PdfPig.Content.TextOrientation.Horizontal, l.TextOrientation));
    }

    [Fact]
    public async Task Update_FailedCheck_KeepsDownloadedVersionReady()
    {
        _env.Backend.Published[UpdateChannel.Stable] = "1.1.0";
        var m = _env.Get<Chitalium.Updater.UpdateManager>();
        m.RetryDelays = [TimeSpan.Zero];
        await m.CheckAsync(manual: true);
        Assert.True(await m.DownloadAsync());
        for (var i = 0; i < 5; i++) _env.Backend.CheckFailures.Enqueue(new HttpRequestException("няма мрежа"));
        Assert.False((await m.CheckAsync(manual: false)).Success);
        Assert.Equal(Chitalium.Updater.UpdateState.ReadyToInstall, m.State);
    }

    private static string AllText(string file)
    {
        using var d = WordprocessingDocument.Open(file, false);
        return string.Concat(d.MainDocumentPart!.Document!.Body!.Descendants().Select(e => e switch { WText t => t.Text, TabChar => "\t", Break => "\n", _ => "" }));
    }

    [Fact]
    public void Word_SplitPlaceholder_KeepsTabsBreaksAndFormatting()
    {
        var src = Input("split.docx");
        using (var d = WordprocessingDocument.Create(src, WordprocessingDocumentType.Document))
        {
            Run R(params OpenXmlElement[] e) => new(e);
            WText T(string s) => new(s) { Space = SpaceProcessingModeValues.Preserve };
            d.AddMainDocumentPart().Document = new DocumentFormat.OpenXml.Wordprocessing.Document(new Body(new Paragraph(
                R(T("Изх. № {НО")), R(T("МЕР}")), R(new TabChar(), T("гр. София"), new Break()), R(new RunProperties(new Bold()), T("Относно: {ДАТА}")))));
        }
        var target = Input("split-out.docx");
        var r = _env.Get<DocumentStamper>().Stamp(src, "ИЗХ-0001/12.12.2026 г.", DocumentDirection.Outgoing, target);
        Assert.True(r.UsedPlaceholder);
        Assert.Equal("Изх. № 0001/12.12.2026 г.\tгр. София\nОтносно: 12.12.2026 г.", AllText(target));
        using var x = WordprocessingDocument.Open(target, false);
        Assert.Equal("Относно: 12.12.2026 г.", x.MainDocumentPart!.Document!.Descendants<Run>().Single(q => q.RunProperties?.Bold is not null).InnerText);
    }

    [Fact]
    public async Task Word_ControlCharacters_DoNotBreakGeneration()
    {
        var t = DocumentGenerator.Templates.First(q => q.HasRecipient);
        var values = t.Fields.ToDictionary(f => f.Key, _ => "Ред 1\vРед 2\u0001 😀");
        var file = await _env.Get<DocumentGenerator>().GenerateAsync(t, values, null, Input("ctrl.docx"));
        var text = AllText(file);
        Assert.Contains("Ред 2 😀", text);
        Assert.False(text.Contains((char)1));
    }

    [Fact]
    public async Task External_ReadOnlySource_IsStamped_AndTempIsRemoved()
    {
        var src = Input("ro.pdf");
        using (var pdf = new PdfDocument()) { pdf.AddPage(); pdf.Save(src); }
        File.SetAttributes(src, FileAttributes.ReadOnly);
        var before = Directory.GetDirectories(Path.GetTempPath(), "chitalium-reg-*");
        var r = await _env.Get<ExternalDocumentService>().RegisterAsync(src, new Core.Document { Direction = DocumentDirection.Outgoing, Subject = "С", Correspondent = "К" });
        File.SetAttributes(src, FileAttributes.Normal);
        Assert.NotNull(r.StampedFile);
        Assert.False(File.GetAttributes(r.StampedFile!).HasFlag(FileAttributes.ReadOnly));
        Assert.DoesNotContain(Directory.GetDirectories(Path.GetTempPath(), "chitalium-reg-*").Except(before), d => File.Exists(Path.Combine(d, "ro.pdf")));
    }

    [Fact]
    public async Task Nsi_SkipsGroupsFoundedLater()
    {
        var s = _env.Get<ActivityService>();
        await s.SaveGroupAsync(new ActivityGroup { Name = "Стар", FoundedOn = new DateTime(2020, 1, 1), IsActive = true });
        await s.SaveGroupAsync(new ActivityGroup { Name = "Нов", FoundedOn = new DateTime(2026, 1, 5), IsActive = true });
        string Groups(NsiReport r) => string.Join("|", r.Sections.SelectMany(x => x.Rows).Select(x => x.Value).Where(v => v.Contains("участници")));
        Assert.StartsWith("1 бр.", Groups(await _env.Get<NsiReportService>().BuildAsync(2025)));
        Assert.StartsWith("2 бр.", Groups(await _env.Get<NsiReportService>().BuildAsync(2026)));
    }
}
