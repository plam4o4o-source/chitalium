using Chitalium.Core;
using Chitalium.Services;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace Chitalium.Reports;

public enum MailSecurity { Auto = 0, SslOnConnect = 1, StartTls = 2 }

/// <summary>Настройки на изходящата поща (SMTP). Паролата се пази шифрована за текущия потребител на Windows.</summary>
public record MailSettings(string Host, int Port, MailSecurity Security, string User, string Password, string FromAddress, string FromName)
{
    public bool IsConfigured => Host.Length > 0 && FromAddress.Length > 0;

    public const string KeyHost = "mail.host";
    public const string KeyPort = "mail.port";
    public const string KeySecurity = "mail.security";
    public const string KeyUser = "mail.user";
    public const string KeyPassword = "mail.password";
    public const string KeyFrom = "mail.from";
    public const string KeyFromName = "mail.fromName";

    public static async Task<MailSettings> LoadAsync(SettingsService s, ISecretProtector protector)
    {
        var stored = await s.GetAsync(KeyPassword);
        return new MailSettings(
            await s.GetAsync(KeyHost, ""),
            await s.GetIntAsync(KeyPort, 587),
            (MailSecurity)await s.GetIntAsync(KeySecurity, 0),
            await s.GetAsync(KeyUser, ""),
            stored is { Length: > 0 } ? protector.Unprotect(stored) ?? "" : "",
            await s.GetAsync(KeyFrom, ""),
            await s.GetAsync(KeyFromName, ""));
    }

    public async Task SaveAsync(SettingsService s, ISecretProtector protector)
    {
        await s.SetAsync(KeyHost, Host.Trim());
        await s.SetAsync(KeyPort, Port);
        await s.SetAsync(KeySecurity, (int)Security);
        await s.SetAsync(KeyUser, User.Trim());
        await s.SetAsync(KeyPassword, Password.Length > 0 ? protector.Protect(Password) : "");
        await s.SetAsync(KeyFrom, FromAddress.Trim());
        await s.SetAsync(KeyFromName, FromName.Trim());
    }
}

/// <summary>Изпращане на изходящ документ по имейл с прикачените му файлове.</summary>
public class EmailSender(SettingsService settings, ISecretProtector protector, AttachmentService files, AuditService audit, ICurrentUser currentUser)
{
    private const long MaxTotalSize = 20 * 1024 * 1024;

    public Task<MailSettings> LoadSettingsAsync() => MailSettings.LoadAsync(settings, protector);

    public async Task SaveSettingsAsync(MailSettings value)
    {
        if (!currentUser.IsAdmin) throw new AccessDeniedException("Само администратор може да променя настройките на пощата.");
        if (value.Port is < 1 or > 65535) throw new ValidationException("Невалиден порт.");
        if (value.FromAddress.Length > 0 && !MailboxAddress.TryParse(value.FromAddress, out _))
            throw new ValidationException("Невалиден адрес на подателя.");
        await value.SaveAsync(settings, protector);
    }

    /// <summary>Проверява връзката и паролата, без да изпраща писмо.</summary>
    public async Task TestAsync(MailSettings value, CancellationToken ct = default)
    {
        // Проверката изпраща записаната парола до посочения сървър – само за администратор.
        if (!currentUser.IsAdmin) throw new AccessDeniedException("Само администратор може да проверява настройките на пощата.");
        using var client = await ConnectAsync(value, ct);
        await client.DisconnectAsync(true, ct);
    }

    public async Task SendAsync(Document doc, string to, string subject, string body, IReadOnlyList<Attachment> attachments, CancellationToken ct = default)
    {
        if (!currentUser.CanEdit) throw new AccessDeniedException("Нямате права да изпращате документи.");
        var cfg = await LoadSettingsAsync();
        if (!cfg.IsConfigured) throw new ValidationException("Пощата не е настроена. Попълнете „Имейл (SMTP)“ в Настройки.");

        var recipients = to.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (recipients.Length == 0) throw new ValidationException("Въведете имейл на получателя.");
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(cfg.FromName, cfg.FromAddress));
        foreach (var r in recipients)
        {
            if (!MailboxAddress.TryParse(r, out var address)) throw new ValidationException($"Невалиден имейл адрес: {r}");
            message.To.Add(address);
        }
        message.Subject = string.IsNullOrWhiteSpace(subject) ? doc.Subject : subject.Trim();

        var builder = new BodyBuilder { TextBody = body };
        long total = 0;
        foreach (var a in attachments)
        {
            var path = files.GetFullPath(a);
            if (!File.Exists(path)) throw new ValidationException($"Файлът „{a.FileName}“ липсва.");
            total += new FileInfo(path).Length;
            if (total > MaxTotalSize)
                throw new ValidationException("Прикачените файлове са над 20 MB – повечето пощи ги отказват. Изпратете по-малко файлове.");
            await using var s = File.OpenRead(path);
            await builder.Attachments.AddAsync(a.FileName, s, ct);
        }
        message.Body = builder.ToMessageBody();

        using (var client = await ConnectAsync(cfg, ct))
        {
            await client.SendAsync(new SendRequest(message), ct);
            await client.DisconnectAsync(true, ct);
        }
        await audit.LogAsync("Изпратен по имейл", "Document", doc.Id,
            $"{doc.RegIndex} до {string.Join(", ", recipients)}" + (attachments.Count > 0 ? $" ({attachments.Count} файла)" : ""));
    }

    private static async Task<SmtpClient> ConnectAsync(MailSettings cfg, CancellationToken ct)
    {
        if (cfg.Host.Length == 0) throw new ValidationException("Въведете SMTP сървър.");
        var client = new SmtpClient { Timeout = 30_000 };
        try
        {
            var options = cfg.Security switch
            {
                MailSecurity.SslOnConnect => SecureSocketOptions.SslOnConnect,
                MailSecurity.StartTls => SecureSocketOptions.StartTls,
                // Без некриптирана връзка: паролата никога не се изпраща в чист вид.
                _ => cfg.Port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls
            };
            await client.ConnectAsync(cfg.Host, cfg.Port, options, ct);
            if (cfg.User.Length > 0) await client.AuthenticateAsync(cfg.User, cfg.Password, ct);
            return client;
        }
        catch (AuthenticationException)
        {
            client.Dispose();
            throw new ValidationException("Сървърът отказа потребителя или паролата. За Gmail и Outlook.com е нужна „парола за приложение“, не обичайната парола.");
        }
        catch (Exception ex) when (ex is SmtpCommandException or SmtpProtocolException or SslHandshakeException or System.Net.Sockets.SocketException or IOException or TimeoutException)
        {
            client.Dispose();
            throw new ValidationException("Няма връзка със сървъра за поща: " + ex.Message);
        }
    }
}
