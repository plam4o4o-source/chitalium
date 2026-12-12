using System.Net;
using System.Net.Sockets;
using Chitalium.Core;
using Chitalium.Reports;
using Chitalium.Services;
using MimeKit;

namespace Chitalium.Tests;

public class EmailTests
{
    private static string MakeEml(string folder, string fromName, string fromAddress, string subject, params (string Name, byte[] Data)[] files)
    {
        Directory.CreateDirectory(folder);
        var m = new MimeMessage();
        m.From.Add(new MailboxAddress(fromName, fromAddress));
        m.To.Add(new MailboxAddress("Читалище", "chitalishte@example.org"));
        m.Subject = subject;
        m.Date = new DateTimeOffset(2026, 12, 10, 9, 30, 0, TimeSpan.FromHours(2));
        var b = new BodyBuilder { TextBody = "Уважаеми колеги,\nМоля да ни изпратите отчета." };
        foreach (var (name, data) in files) b.Attachments.Add(name, data);
        m.Body = b.ToMessageBody();
        var file = Path.Combine(folder, "писмо.eml");
        m.WriteTo(file);
        return file;
    }

    [Fact]
    public async Task Import_RegistersIncomingWithAttachments_MatchesContact()
    {
        using var env = new TestEnvironment();
        var contact = await env.Get<ContactService>().SaveAsync(new Contact { Name = "Община Яворец", Email = "obshtina@example.org" });
        var eml = MakeEml(Path.Combine(env.Root, "in"), "Иван Иванов", "OBSHTINA@example.org", "Искане на отчет",
            ("искане.txt", "Текст на искането"u8.ToArray()), ("снимка.jpg", [1, 2, 3]));

        var preview = EmailImportService.Read(eml);
        Assert.Equal("Иван Иванов", preview.Correspondent);
        Assert.Equal(["искане.txt", "снимка.jpg"], preview.AttachmentNames);

        var doc = await env.Get<EmailImportService>().ImportAsync(eml);
        Assert.Equal(DocumentDirection.Incoming, doc.Direction);
        Assert.Equal(DeliveryMethod.Email, doc.DeliveryMethod);
        Assert.Equal("Искане на отчет", doc.Subject);
        Assert.Equal(contact.Id, doc.ContactId);
        Assert.Equal("Община Яворец", doc.Correspondent);
        Assert.Equal(new DateTime(2026, 12, 10), doc.ExternalDate);
        Assert.Contains("Моля да ни изпратите отчета.", doc.Notes);
        Assert.Equal(["искане.txt", "писмо.eml", "снимка.jpg"], doc.Attachments.Select(a => a.FileName).Order());

        // Текстът на писмото и на прикачения файл влиза в търсенето.
        var found = await env.Get<DocumentService>().SearchAsync(new DocumentFilter { Text = "текст на искането" });
        Assert.Contains(found, d => d.Id == doc.Id);
    }

    [Fact]
    public async Task Import_RejectsOtherFiles()
    {
        using var env = new TestEnvironment();
        var txt = env.CreateFile("писмо.msg", "x");
        await Assert.ThrowsAsync<ValidationException>(() => env.Get<EmailImportService>().ImportAsync(txt));
        var bad = env.CreateFile("повредено.eml", "");
        await Assert.ThrowsAsync<ValidationException>(() => env.Get<EmailImportService>().ImportAsync(bad));
    }

    [Fact]
    public async Task Settings_PasswordStoredProtected_SendValidates()
    {
        using var env = new TestEnvironment();
        var sender = env.Get<EmailSender>();
        var doc = await env.Get<DocumentService>().RegisterAsync(env.NewDoc(DocumentDirection.Outgoing));

        await Assert.ThrowsAsync<ValidationException>(() => sender.SendAsync(doc, "a@example.org", "", "", []));

        // Затворен порт: грешката е разбираема, без изключение от мрежовата библиотека.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        await sender.SaveSettingsAsync(new MailSettings("127.0.0.1", port, MailSecurity.StartTls, "user", "тайна", "chitalishte@example.org", "Читалище"));
        Assert.Equal("enc:тайна", await env.Get<SettingsService>().GetAsync(MailSettings.KeyPassword));
        Assert.Equal("тайна", (await sender.LoadSettingsAsync()).Password);

        await Assert.ThrowsAsync<ValidationException>(() => sender.SendAsync(doc, "не-е-адрес", "", "", []));
        await Assert.ThrowsAsync<ValidationException>(() => sender.SendAsync(doc, "a@example.org", "", "", []));

        env.LoginAs(UserRole.Clerk);
        await Assert.ThrowsAsync<AccessDeniedException>(() => sender.SaveSettingsAsync(new MailSettings("x", 25, MailSecurity.Auto, "", "", "a@b.bg", "")));
    }
}
