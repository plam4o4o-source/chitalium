using Chitalium.Core;
using Chitalium.Services;

namespace Chitalium.Reports;

/// <param name="Document">Регистрираният документ.</param>
/// <param name="StampedFile">Файлът с вписан номер (прикачен към документа) или null, ако номерът не е вписан.</param>
/// <param name="Message">Предупреждение или причина номерът да не е вписан.</param>
public sealed record ExternalRegistration(Document Document, string? StampedFile, string? Message);

/// <summary>Регистриране на готов документ (Word или PDF) и вписване на регистрационния номер в него.</summary>
public class ExternalDocumentService(DocumentService docs, AttachmentService files, DocumentStamper stamper, SettingsService settings, IAppPaths paths)
{
    /// <summary>
    /// Регистрира документа, прикачва оригинала и копие с вписан номер. Ако вписването е невъзможно
    /// (напр. защитен PDF), документът остава регистриран с прикачен оригинал, а причината се връща в Message.
    /// </summary>
    public async Task<ExternalRegistration> RegisterAsync(string file, Document draft)
    {
        if (!File.Exists(file)) throw new ValidationException("Изберете файла на документа.");
        if (!DocumentStamper.IsSupported(file))
            throw new ValidationException("Номер може да се впише в документи Word (.docx) и PDF. За други файлове регистрирайте документа и го прикачете.");

        // Първо копие на файла: ако е отворен и заключен (напр. в Word), грешката идва преди да се вземе номер.
        var tempDir = Path.Combine(Path.GetTempPath(), "chitalium-reg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var copy = Path.Combine(tempDir, Path.GetFileName(file));
        try
        {
            return await RegisterCopyAsync(file, copy, draft);
        }
        finally
        {
            TryDeleteDir(tempDir); // копие с лични данни не остава във временната папка
        }
    }

    private async Task<ExternalRegistration> RegisterCopyAsync(string file, string copy, Document draft)
    {
        try
        {
            WritableFile.Copy(file, copy);
        }
        catch (IOException ex)
        {
            throw new ValidationException($"Файлът не може да бъде прочетен – вероятно е отворен в друга програма. Затворете го и опитайте отново.\n\n{ex.Message}");
        }

        var doc = await docs.RegisterAsync(draft);
        try
        {
            await files.AddAsync(doc.Id, copy);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ExternalRegistration(doc, null, $"Документът е регистриран с № {doc.RegIndex}, но файлът не беше прикачен: {ex.Message}\n" +
                                                       "Не регистрирайте отново – прикачете файла към този номер от регистъра.");
        }
        try
        {
            var stamped = await StampToFileAsync(copy, doc);
            await files.AddAsync(doc.Id, stamped.File);
            return new ExternalRegistration(doc, stamped.File, stamped.Warning);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ExternalRegistration(doc, null, $"Документът е регистриран с № {doc.RegIndex} и оригиналът е прикачен, но номерът не можа да бъде вписан: {ex.Message}\n" +
                                                       "Не регистрирайте отново – впишете номера на ръка върху документа.");
        }
    }

    /// <summary>Вписва номера на документа във вече прикачен файл и прикачва новото копие.</summary>
    public async Task<(Attachment Attachment, string? Warning)> StampAttachmentAsync(Document doc, Attachment attachment)
    {
        if (!DocumentStamper.IsSupported(attachment.FileName)) throw new ValidationException("Номер може да се впише само в Word (.docx) и PDF файлове.");
        if (!await files.VerifyAsync(attachment)) throw new ValidationException("Файлът липсва или е променен след прикачването.");

        // Временно копие с оригиналното име – за четимо име на новия файл.
        var temp = Path.Combine(Path.GetTempPath(), "chitalium-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var source = Path.Combine(temp, attachment.FileName);
            WritableFile.Copy(files.GetFullPath(attachment), source);
            var stamped = await StampToFileAsync(source, doc, temp);
            return (await files.AddAsync(doc.Id, stamped.File), stamped.Warning);
        }
        finally
        {
            TryDeleteDir(temp);
        }
    }

    private async Task<StampResult> StampToFileAsync(string file, Document doc, string? folder = null)
    {
        var org = await OrganizationInfo.LoadAsync(settings);
        var dir = folder ?? paths.GeneratedDir;
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, DocumentStamper.StampedFileName(Path.GetFileName(file), doc.RegIndex));
        if (File.Exists(target) && folder is null)
            target = Path.Combine(dir, Path.GetFileNameWithoutExtension(target) + $" {DateTime.Now:HHmmss}" + Path.GetExtension(target));
        return await Task.Run(() => stamper.Stamp(file, doc.RegIndex, doc.Direction, target, org.Name));
    }

    private static void TryDeleteDir(string dir)
    {
        try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
