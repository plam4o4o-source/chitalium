using Chitalium.Core;
using Chitalium.Services;
using MimeKit;

namespace Chitalium.Reports;

/// <summary>Прочетено писмо (.eml): данни за регистъра и прикачените файлове.</summary>
public record ReceivedEmail(string FromName, string FromAddress, string Subject, DateTime? Date, string Text, IReadOnlyList<string> AttachmentNames)
{
    /// <summary>Подател за регистъра: име, ако има, иначе адрес.</summary>
    public string Correspondent => FromName.Length > 0 ? FromName : FromAddress;
}

/// <summary>Регистрира получено по имейл писмо като входящ документ: подател, относно, дата, писмото и прикачените файлове.</summary>
public class EmailImportService(DocumentService docs, AttachmentService files, ContactService contacts)
{
    private const long MaxSize = 50 * 1024 * 1024;

    /// <summary>Писма от български податели още идват в windows-1251; .NET не чете тази кодировка без регистрация.</summary>
    static EmailImportService() => EnsureEncodings();
    internal static void EnsureEncodings() => System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

    public static bool IsEmail(string file) => Path.GetExtension(file).Equals(".eml", StringComparison.OrdinalIgnoreCase);

    /// <summary>Чете писмото без да променя нищо (за потвърждение от потребителя).</summary>
    public static ReceivedEmail Read(string file)
    {
        var message = Load(file);
        var from = message.From.Mailboxes.FirstOrDefault();
        var text = (message.TextBody ?? HtmlToText(message.HtmlBody) ?? "").Trim();
        return new ReceivedEmail(
            (from?.Name ?? "").Trim(),
            (from?.Address ?? "").Trim(),
            string.IsNullOrWhiteSpace(message.Subject) ? "(без тема)" : message.Subject.Trim(),
            message.Date == DateTimeOffset.MinValue ? null : message.Date.LocalDateTime,
            text,
            Parts(message).Select((p, i) => FileName(p, i)).ToList());
    }

    /// <summary>Регистрира входящ документ и прикачва писмото (.eml) и файловете от него.</summary>
    public async Task<Document> ImportAsync(string file)
    {
        var message = Load(file);
        var mail = Read(file);
        var contact = mail.FromAddress.Length == 0
            ? null
            : (await contacts.SearchAsync()).FirstOrDefault(c => string.Equals(c.Email?.Trim(), mail.FromAddress, StringComparison.OrdinalIgnoreCase));

        var notes = mail.Text.Length > 0 ? Shorten(mail.Text, 1500) : null;

        // Писмото и файловете от него се подготвят ПРЕДИ регистрацията – повреден прикачен файл
        // или заключено писмо не бива да оставят регистриран номер без файлове.
        var folder = Path.Combine(Path.GetTempPath(), "chitalium-mail-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var prepared = new List<string>();
            var eml = Path.Combine(folder, Path.GetFileName(file));
            WritableFile.Copy(file, eml);
            prepared.Add(eml);
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { eml };
            foreach (var (part, i) in Parts(message).Select((p, i) => (p, i)))
            {
                var name = FileName(part, i);
                var target = Path.Combine(folder, name);
                for (var n = 2; !used.Add(target); n++)
                    target = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(name)} ({n}){Path.GetExtension(name)}");
                await using (var s = File.Create(target))
                    if (part is MessagePart forwarded) await forwarded.Message!.WriteToAsync(s);
                    else await ((MimePart)part).Content!.DecodeToAsync(s);
                prepared.Add(target);
            }

            var doc = await docs.RegisterAsync(new Document
            {
                Direction = DocumentDirection.Incoming,
                Subject = Shorten(mail.Subject, 500),
                DocumentType = "Имейл",
                Correspondent = contact?.Name ?? Shorten(mail.Correspondent, 300),
                ContactId = contact?.Id,
                ExternalDate = mail.Date?.Date,
                DeliveryMethod = DeliveryMethod.Email,
                Notes = mail.FromAddress.Length > 0 ? $"От: {mail.FromAddress}" + (notes is null ? "" : "\n\n" + notes) : notes
            });
            try
            {
                foreach (var f in prepared) await files.AddAsync(doc.Id, f);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new ValidationException($"Писмото е регистрирано с № {doc.RegIndex}, но не всички файлове бяха прикачени: {ex.Message}\n" +
                                              "Не го импортирайте отново – прикачете липсващите файлове към този номер от регистъра.");
            }
            return await docs.GetAsync(doc.Id) ?? doc;
        }
        catch (IOException ex)
        {
            throw new ValidationException("Писмото или файл от него не може да бъде прочетен: " + ex.Message);
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch { /* временни файлове */ }
        }
    }

    private static MimeMessage Load(string file)
    {
        var info = new FileInfo(file);
        if (!info.Exists) throw new ValidationException("Файлът не съществува.");
        if (!IsEmail(file)) throw new ValidationException("Изберете писмо във формат .eml. От Outlook писмото може да се запише като .eml чрез „Запиши като“ в новия Outlook или в Outlook в браузъра.");
        if (info.Length > MaxSize) throw new ValidationException("Писмото е по-голямо от 50 MB.");
        try
        {
            return MimeMessage.Load(file);
        }
        catch (Exception ex) when (ex is FormatException or ParseException)
        {
            throw new ValidationException("Файлът не може да бъде прочетен като имейл (.eml).");
        }
    }

    /// <summary>
    /// Всички файлове в писмото: и вмъкнатите в текста (iPhone и Apple Mail изпращат така PDF и снимки), и препратените
    /// като прикачени писма. Картинките от подписа (рисуват се в самия текст) не се броят.
    /// </summary>
    private static IEnumerable<MimeEntity> Parts(MimeMessage message)
    {
        var html = message.HtmlBody ?? "";
        return message.BodyParts.Where(e => e switch
        {
            MessagePart m => m.Message is not null,
            MimePart { Content: null } => false,
            MimePart p when p.IsAttachment => true,
            MimePart p when p.ContentType.IsMimeType("image", "*") && p.ContentId is { Length: > 0 } cid => !html.Contains("cid:" + cid, StringComparison.OrdinalIgnoreCase),
            MimePart p => !string.IsNullOrEmpty(p.FileName) || p is not TextPart && p.ContentType.IsMimeType("image", "*"),
            _ => false
        });
    }

    private static string FileName(MimeEntity part, int index)
    {
        var name = Path.GetFileName((part as MimePart)?.FileName ?? part.ContentDisposition?.FileName ?? part.ContentType.Name ?? "");
        if (part is MessagePart fwd)
        {
            if (name.Length == 0) name = string.IsNullOrWhiteSpace(fwd.Message?.Subject) ? "Препратено писмо" : fwd.Message.Subject.Trim();
            if (!name.EndsWith(".eml", StringComparison.OrdinalIgnoreCase)) name = (name.Length > 100 ? name[..100] : name) + ".eml";
        }
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        name = name.Trim(' ', '.');
        if (name.Length == 0) name = $"Прикачен файл {index + 1}" + (MimeTypes.TryGetExtension(part.ContentType.MimeType, out var ext) ? ext : ".bin");
        return name.Length > 120 ? name[..100] + Path.GetExtension(name) : name;
    }

    private static string? HtmlToText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        var s = System.Text.RegularExpressions.Regex.Replace(html, @"<(script|style)[^>]*>.*?</\1>", " ", System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"<br\s*/?>|</p>|</div>", "\n", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, "<[^>]+>", " ");
        s = System.Net.WebUtility.HtmlDecode(s);
        return System.Text.RegularExpressions.Regex.Replace(s, @"[ \t]+", " ");
    }

    private static string Shorten(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}
