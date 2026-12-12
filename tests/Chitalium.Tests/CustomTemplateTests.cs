using Chitalium.Core;
using Chitalium.Reports;
using Chitalium.Services;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace Chitalium.Tests;

public class CustomTemplateTests
{
    private static string MakeTemplate(string folder, string name, params string[] paragraphs)
    {
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, name + ".docx");
        using var doc = WordprocessingDocument.Create(file, DocumentFormat.OpenXml.WordprocessingDocumentType.Document);
        var main = doc.AddMainDocumentPart();
        var body = new Body();
        foreach (var p in paragraphs)
        {
            // Полето е разделено на две части, както често го записва Word.
            var mid = p.Length / 2;
            body.Append(new Paragraph(new Run(new Text(p[..mid]) { Space = DocumentFormat.OpenXml.SpaceProcessingModeValues.Preserve }),
                new Run(new Text(p[mid..]) { Space = DocumentFormat.OpenXml.SpaceProcessingModeValues.Preserve })));
        }
        main.Document = new W.Document(body);
        main.Document.Save();
        return file;
    }

    private static string Text(string file)
    {
        using var doc = WordprocessingDocument.Open(file, false);
        return string.Join("\n", doc.MainDocumentPart!.Document!.Body!.Elements<Paragraph>()
            .Select(p => string.Concat(p.Descendants().Select(e => e switch { Text t => t.Text, Break => "|", _ => "" }))));
    }

    [Fact]
    public async Task Import_DetectsFields_GeneratesAndRegisters()
    {
        using var env = new TestEnvironment();
        await env.Get<SettingsService>().SetAsync(SettingKeys.OrgName, "НЧ „Васил Левски – 1922“");
        var source = MakeTemplate(Path.Combine(env.Root, "in"), "Удостоверение за участие",
            "{ЧИТАЛИЩЕ} удостоверява, че {ИМЕ_НА_УЧАСТНИКА} участва в {ПРОЯВА}.",
            "{ПОЛУЧАТЕЛ}",
            "Изх. № {НОМЕР}, {ДНЕС}");

        var svc = env.Get<CustomTemplateService>();
        var t = await svc.ImportAsync(source);
        Assert.True(t.IsCustom);
        Assert.True(t.HasRecipient);
        Assert.Equal(["ИМЕ_НА_УЧАСТНИКА", "ПРОЯВА", "recipient"], t.Fields.Select(f => f.Key));
        Assert.Equal("Име на участника", t.Fields[0].Label);
        Assert.True(t.Fields[2].Multiline);
        Assert.Single(svc.List());

        var gen = env.Get<DocumentGenerator>();
        await Assert.ThrowsAsync<ValidationException>(() => gen.GenerateAsync(t, new Dictionary<string, string> { ["ПРОЯВА"] = "събора" }, null));

        var file = await gen.GenerateAsync(t, new Dictionary<string, string>
        {
            ["ИМЕ_НА_УЧАСТНИКА"] = "Мария Петрова",
            ["ПРОЯВА"] = "събора",
            ["recipient"] = "Община Яворец\nул. Първа 1"
        }, "ИЗХ-0007/12.12.2026 г.");
        var text = Text(file);
        Assert.Contains("НЧ „Васил Левски – 1922“ удостоверява, че Мария Петрова участва в събора.", text);
        Assert.Contains("Община Яворец|ул. Първа 1", text);
        Assert.Contains("Изх. № 0007/12.12.2026 г., 12.12.2026 г.", text);
        Assert.DoesNotContain("{", text);

        await svc.DeleteAsync(t);
        Assert.Empty(svc.List());
    }

    [Fact]
    public async Task Import_RequiresAdmin_RejectsOldWord()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<CustomTemplateService>();
        var doc = env.CreateFile("стар.doc", "x");
        await Assert.ThrowsAsync<ValidationException>(() => svc.ImportAsync(doc));
        env.LoginAs(UserRole.Clerk);
        var source = MakeTemplate(Path.Combine(env.Root, "in"), "Покана", "{ИМЕ}");
        await Assert.ThrowsAsync<AccessDeniedException>(() => svc.ImportAsync(source));
    }

    [Fact]
    public async Task Backup_IncludesTemplates()
    {
        using var env = new TestEnvironment();
        var svc = env.Get<CustomTemplateService>();
        var t = await svc.ImportAsync(MakeTemplate(Path.Combine(env.Root, "in"), "Покана", "{ИМЕ}"));
        var backup = await env.Get<BackupService>().CreateAsync(false);
        File.Delete(t.SourceFile!);
        Assert.Empty(svc.List());
        await env.Get<BackupService>().RestoreAsync(backup.FilePath);
        Assert.Single(svc.List());
    }
}
