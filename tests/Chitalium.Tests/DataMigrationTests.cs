using Chitalium.Core;

namespace Chitalium.Tests;

public class DataMigrationTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "chitalium-migr-" + Guid.NewGuid().ToString("N"));
    private string Legacy => Path.Combine(_base, "Chitalium");
    private string New => Path.Combine(_base, "ChitaliumData");

    public void Dispose()
    {
        if (Directory.Exists(_base)) Directory.Delete(_base, true);
    }

    private void Write(string root, string rel, string content = "x")
    {
        var p = Path.Combine(root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content);
    }

    [Fact]
    public void MovesDataItems_LeavesProgramFiles()
    {
        Write(Legacy, "chitalium.db", "DB");
        Write(Legacy, "license.json", "{}");
        Write(Legacy, Path.Combine("Attachments", "2026", "a.pdf"), "PDF");
        Write(Legacy, Path.Combine("Backups", "b.zip"));
        Write(Legacy, Path.Combine("Templates", "letterhead.docx"));
        Write(Legacy, Path.Combine("current", "Chitalium.exe"), "EXE");
        Write(Legacy, "Update.exe", "UPD");

        var r = DataMigration.Run(Legacy, New);

        Assert.True(r.Moved);
        Assert.Equal("DB", File.ReadAllText(Path.Combine(New, "chitalium.db")));
        Assert.Equal("PDF", File.ReadAllText(Path.Combine(New, "Attachments", "2026", "a.pdf")));
        Assert.True(File.Exists(Path.Combine(New, "license.json")));
        Assert.True(File.Exists(Path.Combine(New, "Backups", "b.zip")));
        Assert.True(File.Exists(Path.Combine(New, "Templates", "letterhead.docx")));
        // Програмата остава, данните ги няма в инсталационната папка.
        Assert.True(File.Exists(Path.Combine(Legacy, "current", "Chitalium.exe")));
        Assert.True(File.Exists(Path.Combine(Legacy, "Update.exe")));
        Assert.False(File.Exists(Path.Combine(Legacy, "chitalium.db")));
        Assert.False(Directory.Exists(Path.Combine(Legacy, "Attachments")));
        Assert.True(File.Exists(Path.Combine(Legacy, DataMigration.NoticeFile)));
    }

    [Fact]
    public void MergesIntoExistingEmptyFolders()
    {
        Write(Legacy, "chitalium.db");
        Write(Legacy, Path.Combine("Logs", "old.log"), "OLD");
        Directory.CreateDirectory(Path.Combine(New, "Logs"));

        Assert.True(DataMigration.Run(Legacy, New).Moved);
        Assert.Equal("OLD", File.ReadAllText(Path.Combine(New, "Logs", "old.log")));
    }

    [Fact]
    public void NothingToMove_WhenNoLegacyDatabase()
    {
        Write(Legacy, Path.Combine("current", "Chitalium.exe"));
        var r = DataMigration.Run(Legacy, New);
        Assert.False(r.Moved);
        Assert.False(Directory.Exists(New));
    }

    [Fact]
    public void DoesNotOverwrite_WhenNewLocationAlreadyHasDatabase()
    {
        Write(Legacy, "chitalium.db", "OLD");
        Write(New, "chitalium.db", "NEW");
        var r = DataMigration.Run(Legacy, New);
        Assert.False(r.Moved);
        Assert.NotNull(r.Note);
        Assert.Equal("OLD", File.ReadAllText(Path.Combine(Legacy, "chitalium.db")));
        Assert.Equal("NEW", File.ReadAllText(Path.Combine(New, "chitalium.db")));
    }

    [Fact]
    public void RollsBack_WhenAMoveFails()
    {
        Write(Legacy, "chitalium.db", "DB");
        Write(Legacy, "license.json", "{}");
        Write(Legacy, Path.Combine("Attachments", "a.pdf"));
        // „Attachments“ в новата папка е файл, а не папка – преместването на папката ще се провали.
        Directory.CreateDirectory(New);
        File.WriteAllText(Path.Combine(New, "Attachments"), "блокира");

        Assert.Throws<IOException>(() => DataMigration.Run(Legacy, New));
        Assert.Equal("DB", File.ReadAllText(Path.Combine(Legacy, "chitalium.db")));
        Assert.True(File.Exists(Path.Combine(Legacy, "license.json")));
        Assert.True(File.Exists(Path.Combine(Legacy, "Attachments", "a.pdf")));
        Assert.False(File.Exists(Path.Combine(New, "chitalium.db")));
    }
}
