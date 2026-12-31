using System.IO.Compression;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;

namespace Chitalium.Updater;

public enum SignatureStatus
{
    /// <summary>Файлът няма цифров подпис.</summary>
    NotSigned,
    /// <summary>Има подпис, но той не е валиден: файлът е променен, сертификатът е оттеглен, изтекъл или недоверен.</summary>
    Invalid,
    Valid
}

public sealed record SignatureInfo(SignatureStatus Status, string? Signer = null)
{
    public static readonly SignatureInfo None = new(SignatureStatus.NotSigned);
}

/// <summary>
/// Кога новата версия се приема според цифровия подпис (Authenticode). Правилата са изрични и се проверяват с тестове:
/// <list type="bullet">
/// <item>невалиден подпис на файл на CHITALIUM – отказ, без значение каква е инсталираната версия;</item>
/// <item>инсталираната версия е подписана (дори подписът ѝ вече да не е валиден) – новата трябва да е изцяло подписана,
/// а файловете на CHITALIUM – от същия издател. Неподписана версия не може да замени подписана;</item>
/// <item>инсталираната версия не е подписана – приема се и неподписан пакет: издателят още няма сертификат. Тогава
/// защитата е само SHA-256 от хранилището с версиите и HTTPS, а в дневника се записва предупреждение.</item>
/// </list>
/// Настройка, с която потребителят да изключи проверката, няма.
/// </summary>
public static class SignaturePolicy
{
    /// <param name="inspect">Проверка на подписа на един файл на диска (WinVerifyTrust; в тестовете – подменена).</param>
    public static void Verify(string packagePath, string exeName, SignatureInfo current, Func<string, SignatureInfo> inspect, string tempDir, ILogger log)
    {
        var signedInstall = current.Status != SignatureStatus.NotSigned;
        if (signedInstall && string.IsNullOrWhiteSpace(current.Signer))
            throw new UpdateIntegrityException("Издателят на инсталираната програма не може да бъде определен от подписа ѝ. Изтеглете новата версия от страницата с версиите.");

        Directory.CreateDirectory(tempDir);
        try
        {
            using var zip = ZipFile.OpenRead(packagePath);
            var mainFound = false;
            string? signer = null;
            var index = 0;
            foreach (var entry in zip.Entries)
            {
                if (!entry.FullName.StartsWith("lib/", StringComparison.OrdinalIgnoreCase)) continue;
                var ext = Path.GetExtension(entry.Name).ToLowerInvariant();
                if (ext is not (".exe" or ".dll")) continue;
                var own = entry.Name.StartsWith("Chitalium", StringComparison.OrdinalIgnoreCase);
                var main = entry.Name.Equals(exeName, StringComparison.OrdinalIgnoreCase);
                mainFound |= main;
                // При неподписано разпространение се гледат само нашите файлове: чужда библиотека с особен подпис
                // не бива да спре обновяването на всички потребители.
                if (!signedInstall && !own && !main) continue;

                // Името във временната папка е наше – име от пакета не бива да определя къде се записва.
                var temp = Path.Combine(tempDir, $"{index++}{ext}");
                entry.ExtractToFile(temp, true);
                var info = inspect(temp);
                File.Delete(temp);

                if (info.Status == SignatureStatus.Invalid)
                    throw new UpdateIntegrityException($"Цифровият подпис на „{entry.Name}“ в новата версия не е валиден. Обновяването е отказано.");
                if (signedInstall && info.Status == SignatureStatus.NotSigned)
                    throw new UpdateIntegrityException($"Инсталираната програма е с цифров подпис, а „{entry.Name}“ в новата версия няма такъв. Обновяването е отказано.");
                if (signedInstall && (own || main) && !SamePublisher(info.Signer, current.Signer))
                    throw new UpdateIntegrityException($"„{entry.Name}“ в новата версия е подписан от друг издател ({info.Signer}). Обновяването е отказано.");
                if (main) signer = info.Signer;
            }
            if (!mainFound) throw new UpdateIntegrityException("В пакета липсва изпълнимият файл на програмата.");
            if (signer is not null) log.LogInformation("Цифровият подпис на пакета е валиден: {Signer}", signer);
            else log.LogWarning("Новата версия няма цифров подпис на издателя – проверена е само по SHA-256");
        }
        catch (InvalidDataException ex)
        {
            throw new UpdateIntegrityException("Изтегленият пакет е повреден: " + ex.Message);
        }
        finally
        {
            try
            {
                Directory.Delete(tempDir, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.LogDebug(ex, "Временната папка от проверката не е изтрита"); // изчиства се при следващо стартиране
            }
        }
    }

    /// <summary>
    /// Същият издател: еднакви име (CN), организация (O) и държава (C). Серийният номер и адресът може да се променят
    /// при подновяване на сертификата и не се сравняват.
    /// </summary>
    public static bool SamePublisher(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        var (x, y) = (Parts(a), Parts(b));
        return x.Cn is { Length: > 0 } && x == y;
    }

    private static (string? Cn, string? O, string? C) Parts(string subject)
    {
        string? cn = null, o = null, c = null;
        try
        {
            foreach (var rdn in new X500DistinguishedName(subject).EnumerateRelativeDistinguishedNames())
            {
                if (rdn.HasMultipleElements) continue;
                switch (rdn.GetSingleElementType().Value)
                {
                    case "2.5.4.3": cn = rdn.GetSingleElementValue(); break;
                    case "2.5.4.10": o = rdn.GetSingleElementValue(); break;
                    case "2.5.4.6": c = rdn.GetSingleElementValue(); break;
                }
            }
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return default;
        }
        return (cn, o, c);
    }
}
