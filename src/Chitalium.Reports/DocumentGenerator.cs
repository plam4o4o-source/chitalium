using Chitalium.Core;
using Chitalium.Services;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace Chitalium.Reports;

public record TemplateField(string Key, string Label, bool Multiline = false, string Default = "");

public record DocumentTemplate(string Id, string Name, string Description, string Heading, IReadOnlyList<TemplateField> Fields, string Body, bool HasRecipient = true);

/// <summary>Генерира официални документи във формат Word (.docx) с бланката на организацията.</summary>
public class DocumentGenerator(SettingsService settings, IAppPaths paths, IClock clock)
{
    public static readonly IReadOnlyList<DocumentTemplate> Templates =
    [
        new("letter", "Официално писмо", "Писмо до институция, организация или гражданин", "",
        [
            new("recipient", "До (получател)", true),
            new("subject", "Относно"),
            new("salutation", "Обръщение", false, "Уважаеми господине/госпожо,"),
            new("text", "Текст на писмото", true)
        ], "ОТНОСНО: {subject}\n\n{salutation}\n\n{text}\n\nС уважение,"),
        new("note", "Служебна бележка", "Удостоверява обстоятелство пред трета страна", "СЛУЖЕБНА БЕЛЕЖКА",
        [
            new("person", "Име на лицето"),
            new("fact", "Обстоятелство, което се удостоверява", true),
            new("purpose", "Да послужи пред", false, "където е необходимо")
        ], "Настоящата служебна бележка се издава на {person} в уверение на това, че {fact}\n\nБележката се издава, за да послужи пред {purpose}.", false),
        new("certificate", "Удостоверение", "Удостоверение за членство, участие или заемана длъжност", "УДОСТОВЕРЕНИЕ",
        [
            new("person", "Име на лицето"),
            new("text", "Текст на удостоверението", true),
            new("purpose", "Да послужи пред", false, "където е необходимо")
        ], "{org} удостоверява, че {person} {text}\n\nНастоящото удостоверение се издава, за да послужи пред {purpose}.", false),
        new("invitation", "Покана", "Покана за събрание, заседание или събитие", "ПОКАНА",
        [
            new("recipient", "До (получател)", true),
            new("event", "Събитие", false, "Общо отчетно събрание"),
            new("when", "Дата и час"),
            new("place", "Място"),
            new("agenda", "Дневен ред / програма", true)
        ], "Имаме удоволствието да Ви поканим на {event}, което ще се проведе на {when} в {place}.\n\nДНЕВЕН РЕД:\n{agenda}\n\nРазчитаме на Вашето присъствие."),
        new("order", "Заповед", "Заповед на председателя / ръководителя", "ЗАПОВЕД",
        [
            new("basis", "На основание", true, "чл. … от Устава на читалището"),
            new("orders", "Нареждам", true),
            new("control", "Контрол по изпълнението", false, "Контролът по изпълнението на заповедта възлагам на …")
        ], "На основание {basis}\n\nН А Р Е Ж Д А М:\n\n{orders}\n\n{control}\n\nЗаповедта да се доведе до знанието на заинтересованите лица за сведение и изпълнение.", false),
        new("protocol", "Протокол", "Протокол от заседание или събрание", "ПРОТОКОЛ",
        [
            new("meeting", "Вид на заседанието", false, "заседание на читалищното настоятелство"),
            new("when", "Дата и място"),
            new("present", "Присъстващи", true),
            new("agenda", "Дневен ред", true),
            new("decisions", "Разисквания и решения", true)
        ], "Днес, {when}, се проведе {meeting}.\n\nПРИСЪСТВАХА:\n{present}\n\nДНЕВЕН РЕД:\n{agenda}\n\nРАЗИСКВАНИЯ И РЕШЕНИЯ:\n{decisions}\n\nПротоколчик: ………………………", false),
    ];

    /// <summary>Попълва шаблона и записва документа. Връща пътя до създадения файл.</summary>
    public async Task<string> GenerateAsync(DocumentTemplate template, IReadOnlyDictionary<string, string> values, string? regIndex, string? targetFile = null)
    {
        var org = await OrganizationInfo.LoadAsync(settings);
        var missing = template.Fields.FirstOrDefault(f => f.Default.Length == 0 && string.IsNullOrWhiteSpace(values.GetValueOrDefault(f.Key)));
        if (missing is not null) throw new ValidationException($"Попълнете полето „{missing.Label}“.");

        string V(string key) => values.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v)
            ? v.Trim()
            : template.Fields.FirstOrDefault(f => f.Key == key)?.Default ?? "";

        var body = template.Body.Replace("{org}", org.Name);
        foreach (var f in template.Fields) body = body.Replace("{" + f.Key + "}", V(f.Key));

        var file = targetFile ?? Path.Combine(paths.GeneratedDir, $"{template.Name} {clock.Now:yyyy-MM-dd HHmmss}.docx");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);

        using var doc = WordprocessingDocument.Create(file, WordprocessingDocumentType.Document);
        var main = doc.AddMainDocumentPart();
        var b = new Body();
        main.Document = new DocumentFormat.OpenXml.Wordprocessing.Document(b);

        // Бланка на организацията
        b.Append(Para(org.Name.ToUpperInvariant(), bold: true, size: 30, align: JustificationValues.Center));
        var contact = string.Join("  •  ", new[]
        {
            string.Join(", ", new[] { org.City, org.Address }.Where(s => s.Length > 0)),
            org.Phone.Length > 0 ? "тел. " + org.Phone : "",
            org.Email,
            org.Eik.Length > 0 ? "ЕИК " + org.Eik : ""
        }.Where(s => s.Length > 0));
        if (contact.Length > 0) b.Append(Para(contact, size: 18, align: JustificationValues.Center));
        b.Append(Rule());

        b.Append(Para(regIndex is { Length: > 0 } ? "Изх. № " + regIndex.Replace(RegistryIndex.OutgoingPrefix + "-", "") : $"Изх. № ………… / {clock.Today:dd.MM.yyyy} г.", size: 22, spaceBefore: 200));

        if (template.HasRecipient)
        {
            b.Append(Para("ДО", bold: true, spaceBefore: 300));
            foreach (var line in Lines(V("recipient"))) b.Append(Para(line, bold: true));
        }
        if (template.Heading.Length > 0)
            b.Append(Para(template.Heading, bold: true, size: 32, align: JustificationValues.Center, spaceBefore: 500, spaceAfter: 300));

        var first = true;
        foreach (var line in Lines(body, keepEmpty: true))
        {
            if (line.Length == 0)
            {
                b.Append(Para(""));
                continue;
            }
            b.Append(Para(line, align: JustificationValues.Both, firstLineIndent: true, spaceBefore: first ? 300 : 0));
            first = false;
        }

        b.Append(Para(org.HeadTitle.ToUpperInvariant() + ":  ……………………", bold: true, spaceBefore: 700));
        if (org.Head.Length > 0) b.Append(Para("/" + org.Head + "/", indentLeft: 2200));

        b.Append(new SectionProperties(
            new PageSize { Width = 11906, Height = 16838 },
            new PageMargin { Top = 1134, Bottom = 1134, Left = 1417, Right = 1134 }));
        main.Document.Save();
        return file;
    }

    private static IEnumerable<string> Lines(string text, bool keepEmpty = false) =>
        text.Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd()).Where(l => keepEmpty || l.Length > 0);

    private static Paragraph Para(string text, bool bold = false, int size = 24, JustificationValues? align = null,
        int spaceBefore = 0, int spaceAfter = 80, bool firstLineIndent = false, int indentLeft = 0)
    {
        var props = new ParagraphProperties(
            new SpacingBetweenLines { Before = spaceBefore.ToString(), After = spaceAfter.ToString(), Line = "300", LineRule = LineSpacingRuleValues.Auto });
        if (firstLineIndent || indentLeft > 0)
            props.Append(new Indentation { FirstLine = firstLineIndent ? "709" : null, Left = indentLeft > 0 ? indentLeft.ToString() : null });
        if (align is { } a) props.Append(new Justification { Val = a });

        var runProps = new RunProperties(
            new RunFonts { Ascii = "Times New Roman", HighAnsi = "Times New Roman", ComplexScript = "Times New Roman" });
        if (bold) runProps.Append(new Bold());
        runProps.Append(new FontSize { Val = size.ToString() });
        runProps.Append(new Languages { Val = "bg-BG" });

        return new Paragraph(props, new Run(runProps, new Text(text) { Space = SpaceProcessingModeValues.Preserve }));
    }

    private static Paragraph Rule() => new(new ParagraphProperties(
        new ParagraphBorders(new BottomBorder { Val = BorderValues.Single, Size = 12, Space = 1, Color = "1F4E79" }),
        new SpacingBetweenLines { After = "120" }));
}
