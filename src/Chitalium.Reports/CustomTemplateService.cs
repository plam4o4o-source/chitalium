using System.Globalization;
using System.Text.RegularExpressions;
using Chitalium.Core;
using Chitalium.Services;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.Extensions.Logging;

namespace Chitalium.Reports;

/// <summary>
/// Собствени шаблони на читалището: Word документи с полета във фигурни скоби, напр. {ИМЕ_НА_УЧАСТНИКА}.
/// Програмата открива полетата сама и при генериране ги замества с въведените стойности; останалото
/// (лого, таблици, стилове) остава точно както е в шаблона.
/// </summary>
public partial class CustomTemplateService(IAppPaths paths, ICurrentUser currentUser, AuditService audit, ILogger<CustomTemplateService> log)
{
    private const long MaxSize = 20 * 1024 * 1024;

    /// <summary>Попълват се автоматично и не се питат.</summary>
    public const string OrgName = "{ЧИТАЛИЩЕ}";
    public const string OrgHead = "{ПРЕДСЕДАТЕЛ}";
    public const string OrgEik = "{ЕИК}";
    public const string OrgAddress = "{АДРЕС_ЧИТАЛИЩЕ}";
    public const string Today = "{ДНЕС}";

    /// <summary>Полета със специално значение: получател (за регистъра) и относно (за темата на документа).</summary>
    public const string Recipient = "ПОЛУЧАТЕЛ";
    public const string Subject = "ОТНОСНО";

    private static readonly HashSet<string> Automatic =
    [
        WordPlaceholders.Number, WordPlaceholders.RegIndex, WordPlaceholders.Date, WordPlaceholders.Content,
        OrgName, OrgHead, OrgEik, OrgAddress, Today
    ];

    public string Dir => Path.Combine(paths.Root, "Templates", "Custom");

    [GeneratedRegex(@"\{([\p{L}\p{N}_]{2,40})\}")]
    private static partial Regex FieldPattern();

    /// <summary>Всички собствени шаблони (повредените файлове се пропускат).</summary>
    public IReadOnlyList<DocumentTemplate> List()
    {
        if (!Directory.Exists(Dir)) return [];
        var list = new List<DocumentTemplate>();
        foreach (var f in Directory.EnumerateFiles(Dir, "*.docx").Order(StringComparer.CurrentCultureIgnoreCase))
        {
            try
            {
                list.Add(Read(f));
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Шаблонът {File} не може да бъде прочетен", f);
            }
        }
        return list;
    }

    /// <summary>Чете шаблона и открива полетата в него.</summary>
    public static DocumentTemplate Read(string file)
    {
        var fields = new List<TemplateField>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        using (var doc = WordprocessingDocumentReadOnly(file))
        {
            foreach (var p in WordPlaceholders.Roots(doc).SelectMany(r => r.Descendants<Paragraph>()))
            {
                var text = WordPlaceholders.TextOf(p);
                foreach (Match m in FieldPattern().Matches(text))
                {
                    if (Automatic.Contains(m.Value) || !seen.Add(m.Groups[1].Value)) continue;
                    var name = m.Groups[1].Value;
                    // Поле, което е самостоятелно в абзаца, може да съдържа няколко реда.
                    var multiline = text.Trim() == m.Value || name == Recipient;
                    fields.Add(new TemplateField(KeyFor(name), LabelFor(name), multiline));
                }
            }
        }
        var title = Path.GetFileNameWithoutExtension(file);
        var description = fields.Count == 0
            ? "Ваш шаблон без полета за попълване"
            : $"Ваш шаблон • {fields.Count} {(fields.Count == 1 ? "поле" : "полета")}";
        return new DocumentTemplate("custom:" + title, title, description, "", fields, "",
            HasRecipient: fields.Any(f => f.Key == "recipient"), SourceFile: file);
    }

    /// <summary>Добавя шаблон от Word файл. Връща прочетения шаблон.</summary>
    public async Task<DocumentTemplate> ImportAsync(string sourceFile)
    {
        RequireAdmin();
        var info = new FileInfo(sourceFile);
        if (!info.Exists) throw new ValidationException("Файлът не съществува.");
        if (info.Length > MaxSize) throw new ValidationException("Файлът е по-голям от 20 MB.");
        var ext = info.Extension.ToLowerInvariant();
        if (ext is ".doc" or ".dot")
            throw new ValidationException("Старият формат на Word (.doc) не се поддържа. Отворете файла в Word и го запишете като „Документ на Word (.docx)“.");
        if (ext is not (".docx" or ".dotx")) throw new ValidationException("Изберете Word документ (.docx или .dotx).");

        Directory.CreateDirectory(Dir);
        var name = SafeName(Path.GetFileNameWithoutExtension(info.Name));
        var target = Path.Combine(Dir, name + ".docx");
        for (var i = 2; File.Exists(target); i++) target = Path.Combine(Dir, $"{name} ({i}).docx");

        var temp = target + ".new";
        WritableFile.Copy(sourceFile, temp);
        try
        {
            using (var doc = WordPlaceholders.OpenEditable(temp)) // .dotx → .docx и проверка, че се отваря
            {
                if (doc.MainDocumentPart?.Document?.Body is null) throw new ValidationException("Файлът не съдържа текст на документ.");
            }
            File.Move(temp, target);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
        await audit.LogAsync("Добавен шаблон", "Template", null, Path.GetFileName(target));
        return Read(target);
    }

    public async Task DeleteAsync(DocumentTemplate template)
    {
        RequireAdmin();
        if (template.SourceFile is null) throw new ValidationException("Вградените шаблони не могат да бъдат премахвани.");
        var full = Path.GetFullPath(template.SourceFile);
        if (!full.StartsWith(Path.GetFullPath(Dir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ValidationException("Файлът не е в папката с шаблони.");
        if (File.Exists(full)) File.Delete(full);
        await audit.LogAsync("Премахнат шаблон", "Template", null, Path.GetFileName(full));
    }

    /// <summary>Стойностите за заместване: въведените полета + автоматичните данни на читалището.</summary>
    public static Dictionary<string, string> Values(DocumentTemplate template, IReadOnlyDictionary<string, string> values, OrganizationInfo org, DateTime today)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [OrgName] = org.Name,
            [OrgHead] = org.Head,
            [OrgEik] = org.Eik,
            [OrgAddress] = string.Join(", ", new[] { org.City, org.Address }.Where(s => s.Length > 0)),
            [Today] = today.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture) + " г."
        };
        foreach (var f in template.Fields)
            result["{" + PlaceholderFor(f.Key) + "}"] = values.GetValueOrDefault(f.Key)?.Trim() ?? "";
        return result;
    }

    private static string KeyFor(string name) => name switch
    {
        Recipient => "recipient",
        Subject => "subject",
        _ => name
    };

    private static string PlaceholderFor(string key) => key switch
    {
        "recipient" => Recipient,
        "subject" => Subject,
        _ => key
    };

    /// <summary>„ИМЕ_НА_УЧАСТНИКА“ → „Име на участника“.</summary>
    public static string LabelFor(string name)
    {
        var s = name.Replace('_', ' ').Trim().ToLower(CultureInfo.GetCultureInfo("bg-BG"));
        return s.Length == 0 ? name : char.ToUpper(s[0], CultureInfo.GetCultureInfo("bg-BG")) + s[1..];
    }

    private static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(['/', '\\', ':', '*', '?', '"', '<', '>', '|']).ToHashSet();
        var s = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim(' ', '.');
        return s.Length == 0 ? "Шаблон" : s.Length > 80 ? s[..80] : s;
    }

    private static DocumentFormat.OpenXml.Packaging.WordprocessingDocument WordprocessingDocumentReadOnly(string file)
    {
        try
        {
            return DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(file, false);
        }
        catch (Exception ex) when (ex is DocumentFormat.OpenXml.Packaging.OpenXmlPackageException or InvalidDataException or FileFormatException)
        {
            throw new ValidationException("Файлът не може да бъде отворен като Word документ (.docx).");
        }
    }

    private void RequireAdmin()
    {
        if (!currentUser.IsAdmin) throw new AccessDeniedException("Само администратор може да добавя и премахва шаблони.");
    }
}
