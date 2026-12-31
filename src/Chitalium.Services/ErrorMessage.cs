using System.Net.Http;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Chitalium.Core;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Chitalium.Services;

/// <summary>
/// Грешката на разбираем български: какво се е случило и какво да се направи. Съобщенията на Windows, .NET и SQLite са на
/// английски и не казват нищо на служителя; пълният им текст остава в дневника.
/// </summary>
public static partial class ErrorMessage
{
    /// <summary>
    /// Запис в дневника; задава се при стартиране. Текстът, който обещава подробности в дневника, ги записва сам –
    /// иначе обещанието зависи от това дали всеки екран се е сетил да го направи.
    /// </summary>
    public static Action<Exception>? Log { get; set; }

    private static string Logged(Exception ex)
    {
        if (Log is null) return "";
        Log(ex);
        return " Подробностите са записани в дневника на програмата.";
    }

    public static string Describe(Exception ex)
    {
        // Съобщенията на програмата са написани за потребителя и се показват дословно.
        if (IsOurs(ex)) return ex.Message;
        return ex switch
        {
            DbUpdateConcurrencyException => "Записът е променен междувременно от друго действие. Отворете го отново и повторете промяната.",
            DbUpdateException { InnerException: { } inner } => Describe(inner),
            SqliteException s => Database(s),
            FileNotFoundException or DirectoryNotFoundException => $"{File(ex)} не е намерен. Може да е преместен, преименуван или изтрит.",
            UnauthorizedAccessException => $"Няма достъп до {FileLower(ex)}. Проверете дали не е отворен в друга програма, дали е „само за четене“ и дали имате права за папката.",
            PathTooLongException => "Името на файла или пътят до него е твърде дълъг. Изберете по-кратко име или друга папка.",
            IOException io => Disk(io),
            HttpRequestException or SocketException => "Няма връзка със сървъра. Проверете интернет връзката и опитайте отново.",
            TimeoutException or TaskCanceledException => "Действието не завърши навреме. Опитайте отново.",
            OutOfMemoryException => "Паметта на компютъра не достига. Затворете други програми и опитайте отново.",
            AggregateException { InnerExceptions: [{ } single] } => Describe(single),
            // Без текста на грешката човекът не може да каже какво се е случило, когато потърси помощ.
            _ => $"Неочаквана грешка: {ex.Message.Trim().TrimEnd('.')}.{Logged(ex)}"
        };
    }

    /// <summary>Пълен диск – не е мрежова грешка и повторен опит няма да помогне.</summary>
    public static bool IsDiskFull(Exception ex) =>
        ex is DiskSpaceException || ex is IOException && Win32(ex) is 0x70 or 0x27 || ex is SqliteException { SqliteErrorCode: 13 };

    private const string DiskFull = "Няма достатъчно свободно място на диска. Освободете място и опитайте отново.";

    private static string Database(SqliteException ex) => ex.SqliteErrorCode switch
    {
        5 or 6 => "Базата данни е заета от друго действие. Изчакайте малко и опитайте отново.",
        8 => "Базата данни е „само за четене“. Проверете правата за папката с данните.",
        10 => "Базата данни не може да бъде прочетена или записана – възможен е проблем с диска. Направете резервно копие на друг носител.",
        11 or 26 => "Базата данни е повредена. Не въвеждайте нови записи: рестартирайте програмата – тя ще предложи проверено резервно копие.",
        13 => DiskFull,
        14 => "Базата данни не може да бъде отворена. Проверете дали папката с данните е достъпна.",
        19 => "Записът противоречи на вече съществуващ (напр. същия номер) или се ползва другаде, затова не е направен.",
        _ => $"Грешка в базата данни (код {ex.SqliteErrorCode}).{Logged(ex)}"
    };

    private static string Disk(IOException ex) => Win32(ex) switch
    {
        0x20 or 0x21 => $"{File(ex)} се ползва от друга програма (напр. Word). Затворете го там и опитайте отново.",
        0x70 or 0x27 => DiskFull,
        0x13 => "Носителят е защитен от запис.",
        0x15 or 0x35 or 0x37 or 0x40 or 0x43 or 0x79 or 0x48F => "Дискът или мрежовата папка не е достъпна. Проверете дали е включена и опитайте отново.",
        0x17 or 0x1E or 0x1D or 0x45D => "Дискът не може да бъде прочетен или записан – възможно е да е повреден. Направете резервно копие на друг носител.",
        0x50 or 0xB7 => $"{File(ex)} вече съществува.",
        _ => $"{File(ex)} не може да бъде прочетен или записан.{Logged(ex)}"
    };

    /// <summary>Кодът на Windows (FACILITY_WIN32); 0 – друга грешка.</summary>
    private static int Win32(Exception ex) => (uint)ex.HResult >> 16 == 0x8007 ? ex.HResult & 0xFFFF : 0;

    private static bool IsOurs(Exception ex) =>
        ex is ValidationException or AccessDeniedException || ex.GetType().Namespace?.StartsWith("Chitalium", StringComparison.Ordinal) == true
        || ex.Message.TrimStart('„', ' ') is { Length: > 0 } text && text[0] is >= '\u0400' and <= '\u04FF';

    private static string File(Exception ex) => Name(ex) is { } name ? $"Файлът „{name}“" : "Файлът";
    private static string FileLower(Exception ex) => Name(ex) is { } name ? $"файла „{name}“" : "файла";

    private static string? Name(Exception ex)
    {
        var path = (ex as FileNotFoundException)?.FileName ?? Quoted().Match(ex.Message).Groups[1].Value;
        var name = path.TrimEnd('\\', '/').Split('\\', '/')[^1];
        return name.Length > 0 ? name : null;
    }

    [GeneratedRegex("'([^']+)'")]
    private static partial Regex Quoted();
}
