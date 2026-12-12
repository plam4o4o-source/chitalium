using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Chitalium.Data;

/// <summary>Създава краткоживущи контексти към файла на базата данни.</summary>
public interface IDbFactory
{
    string DatabaseFile { get; }
    string ConnectionString { get; }
    ChitaliumDbContext Create();
}

public sealed class DbFactory(string databaseFile) : IDbFactory
{
    public string DatabaseFile { get; } = databaseFile;

    public string ConnectionString { get; } = new SqliteConnectionStringBuilder
    {
        DataSource = databaseFile,
        ForeignKeys = true,
        // Без пул: файлът трябва да може да бъде заменен при възстановяване от резервно копие.
        Pooling = false
    }.ToString();

    public ChitaliumDbContext Create() =>
        new(new DbContextOptionsBuilder<ChitaliumDbContext>().UseSqlite(ConnectionString).Options);
}

/// <summary>Използва се само от инструментите на EF Core при създаване на миграции.</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<ChitaliumDbContext>
{
    public ChitaliumDbContext CreateDbContext(string[] args) =>
        new DbFactory(Path.Combine(Path.GetTempPath(), "chitalium-design.db")).Create();
}
