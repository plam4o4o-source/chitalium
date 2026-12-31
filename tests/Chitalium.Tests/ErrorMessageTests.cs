using System.Net.Http;
using System.Net.Sockets;
using Chitalium.Core;
using Chitalium.Services;
using Chitalium.Updater;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Chitalium.Tests;

public class ErrorMessageTests
{
    private static IOException Io(int win32, string message = "The process cannot access the file 'C:\\Users\\Мария\\Покана.docx' because it is being used by another process.") =>
        new(message, unchecked((int)0x80070000) | win32);

    [Fact]
    public void SystemErrors_AreExplainedInBulgarian()
    {
        (Exception Error, string Expected)[] cases =
        [
            (Io(0x20), "„Покана.docx“ се ползва от друга програма"),
            (Io(0x70), "свободно място"),
            (Io(0x35), "мрежовата папка"),
            (Io(0x13), "защитен от запис"),
            (Io(0x9999, "Weird"), "не може да бъде прочетен"),
            (new FileNotFoundException("Could not find file 'C:\\a\\б.pdf'.", "C:\\a\\б.pdf"), "„б.pdf“ не е намерен"),
            (new DirectoryNotFoundException("Could not find a part of the path 'D:\\копие'."), "„копие“ не е намерен"),
            (new UnauthorizedAccessException("Access to the path 'C:\\a\\x.docx' is denied."), "файла „x.docx“"),
            (new SqliteException("database is locked", 5), "заета"),
            (new SqliteException("disk full", 13), "свободно място"),
            (new SqliteException("malformed", 11), "повредена"),
            (new DbUpdateException("An error occurred while saving.", new SqliteException("UNIQUE constraint failed", 19)), "противоречи"),
            (new DbUpdateConcurrencyException("x"), "променен междувременно"),
            (new HttpRequestException("No such host is known."), "интернет"),
            (new SocketException(10061), "интернет"),
            (new AggregateException(Io(0x70)), "свободно място"),
            (new NullReferenceException("Object reference not set to an instance of an object."), "дневника")
        ];
        foreach (var (error, expected) in cases)
        {
            var text = ErrorMessage.Describe(error);
            Assert.Contains(expected, text);
            Assert.True(text[0] is >= 'А' and <= 'я' or '„', text);
            Assert.DoesNotContain("The ", text);
        }
    }

    [Fact]
    public void ProgramMessages_AreShownAsWritten()
    {
        foreach (var e in new Exception[]
                 {
                     new ValidationException("Въведете име."), new AccessDeniedException("Само администратор."),
                     new DiskSpaceException("Няма място на D:"), new InvalidOperationException("„Архив“ е зает.")
                 })
            Assert.Equal(e.Message, ErrorMessage.Describe(e));
    }

    /// <summary>Регресия: пълен диск при изтегляне се съобщаваше като „няма връзка“ и се опитваше отново до безкрай.</summary>
    [Fact]
    public void FullDisk_IsNotANetworkError()
    {
        Assert.False(UpdateManager.IsTransient(Io(0x70)));
        Assert.False(UpdateManager.IsTransient(new HttpRequestException("Error while copying content to a stream.", Io(0x70))));
        Assert.True(UpdateManager.IsTransient(new IOException("The response ended prematurely.")));
        Assert.True(UpdateManager.IsTransient(new HttpRequestException("x")));
    }
}
