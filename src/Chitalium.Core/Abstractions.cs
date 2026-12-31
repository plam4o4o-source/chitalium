namespace Chitalium.Core;

public interface IClock
{
    DateTime Now { get; }
    DateTime Today => Now.Date;
}

public sealed class SystemClock : IClock
{
    public DateTime Now => DateTime.Now;
}

/// <summary>
/// Местоположение на потребителските данни. Те са извън инсталационната папка,
/// за да не бъдат засегнати при обновяване или преинсталиране.
/// </summary>
public interface IAppPaths
{
    string Root { get; }
    string DatabaseFile { get; }
    string AttachmentsDir { get; }
    string BackupsDir { get; }
    string GeneratedDir { get; }
    string LogsDir { get; }
}

public sealed class AppPaths : IAppPaths
{
    public AppPaths(string root)
    {
        Root = root;
        foreach (var d in new[] { Root, AttachmentsDir, BackupsDir, GeneratedDir, LogsDir })
            Directory.CreateDirectory(d);
    }

    /// <summary>
    /// Папката с данни. НЕ трябва да съвпада с инсталационната папка на Velopack (%LOCALAPPDATA%\Chitalium):
    /// деинсталирането и „поправката“ от инсталатора изтриват цялото ѝ съдържание.
    /// </summary>
    public static string DefaultRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChitaliumData");

    /// <summary>Папката с данни до версия 1.3.0 – съвпада с инсталационната папка и се премества при стартиране.</summary>
    public static string LegacyRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Chitalium");

    public static AppPaths Default() => new(DefaultRoot);

    public string Root { get; }
    public string DatabaseFile => Path.Combine(Root, "chitalium.db");
    public string AttachmentsDir => Path.Combine(Root, "Attachments");
    public string BackupsDir => Path.Combine(Root, "Backups");
    public string GeneratedDir => Path.Combine(Root, "Generated");
    public string LogsDir => Path.Combine(Root, "Logs");
}

/// <summary>Текущо вписаният потребител.</summary>
public interface ICurrentUser
{
    User? User { get; }
    string Name => User?.UserName ?? "система";
    UserRole Role => User?.Role ?? UserRole.Reader;
    bool CanEdit => Role >= UserRole.Clerk;
    bool IsAdmin => Role == UserRole.Administrator;
}

public sealed class CurrentUser : ICurrentUser
{
    public User? User { get; set; }

    /// <summary>
    /// Дали лицензът позволява промени (активиран лиценз или пробен период).
    /// След изтичане на пробния период програмата остава достъпна само за преглед, търсене, справки и резервни копия.
    /// </summary>
    public bool LicenseAllowsEditing { get; set; } = true;

    public UserRole Role => User?.Role ?? UserRole.Reader;
    public bool CanEdit => LicenseAllowsEditing && Role >= UserRole.Clerk;
}

/// <summary>Защита на чувствителни настройки (напр. токен за достъп) с ключ на операционната система.</summary>
public interface ISecretProtector
{
    string Protect(string plain);
    string? Unprotect(string protectedText);
}

public class AccessDeniedException(string message) : Exception(message);

public class ValidationException(string message) : Exception(message);

/// <summary>Версия на работещото приложение (Semantic Versioning).</summary>
public sealed record AppInfo(string Version);

/// <summary>Извлича текста от прикачен файл (Word, Excel, PDF, имейл, текстов файл, а с OCR – и снимки и сканирани PDF) за търсене.</summary>
public interface ITextExtractor
{
    /// <param name="ocr">Разрешава разпознаване на текст от изображения (бавно – секунди на страница).</param>
    /// <returns>Текстът или null, ако форматът не се поддържа.</returns>
    string? Extract(string file, bool ocr = true, CancellationToken ct = default);

    /// <summary>Дали разпознаването на текст (OCR) работи на този компютър.</summary>
    bool CanOcr { get; }

    /// <summary>Файл, чийто текст може да се получи само с OCR (снимка или PDF без текстов слой).</summary>
    bool IsOcrCandidate(string file) => Path.GetExtension(file).ToLowerInvariant() is
        ".pdf" or ".jpg" or ".jpeg" or ".png" or ".tif" or ".tiff" or ".bmp" or ".gif";
}

/// <summary>Разпознаване на текст от изображение (OCR).</summary>
public interface IOcrEngine
{
    bool IsAvailable { get; }
    /// <summary>Защо OCR не работи (null, ако работи).</summary>
    string? Problem { get; }
    /// <summary>Разпознава текста в изображение (JPEG, PNG, TIFF, BMP). Многостраничен TIFF – всички страници.</summary>
    string Recognize(byte[] image, CancellationToken ct = default);
}
