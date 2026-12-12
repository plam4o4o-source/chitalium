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

    public static AppPaths Default() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Chitalium"));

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
