using System.IO.Compression;
using System.Security.Cryptography;
using Chitalium.Updater;

namespace Chitalium.Tests;

public class PackageIntegrityTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "chitalium-pkg-" + Guid.NewGuid().ToString("N"));

    public PackageIntegrityTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, true);

    private string Package(string name, string content = "exe", string version = "1.5.0")
    {
        var path = Path.Combine(_dir, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var w = new StreamWriter(zip.CreateEntry("lib/app/Chitalium.exe").Open())) w.Write(content);
        using (var w = new StreamWriter(zip.CreateEntry("Chitalium.nuspec").Open()))
            w.Write($"<?xml version=\"1.0\"?><package xmlns=\"http://schemas.microsoft.com/packaging/2010/07/nuspec.xsd\"><metadata><id>Chitalium</id><version>{version}</version></metadata></package>");
        return path;
    }

    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    [Fact]
    public async Task FullDownload_WithMatchingHash_Passes()
    {
        var p = Package("full.nupkg");
        await PackageIntegrity.VerifyAsync(p, new(p, Sha(p)), []);
    }

    [Fact]
    public async Task FullDownload_WithDifferentHash_IsRejected()
    {
        var p = Package("full.nupkg");
        await Assert.ThrowsAsync<UpdateIntegrityException>(() => PackageIntegrity.VerifyAsync(p, new(p, new string('A', 64)), []));
    }

    [Fact]
    public async Task RebuiltFromVerifiedDeltas_IsAccepted_EvenIfNotByteIdentical()
    {
        // Публикуваният пълен пакет и локално сглобеният се различават байт по байт.
        var published = Package("published.nupkg", "exe-v2");
        var rebuilt = Package("rebuilt.nupkg", "exe-v2 ");
        var delta = Package("delta.nupkg", "patch");
        Assert.NotEqual(Sha(published), Sha(rebuilt));

        await PackageIntegrity.VerifyAsync(rebuilt, new(rebuilt, Sha(published)), [new(delta, Sha(delta))]);
    }

    [Fact]
    public async Task Rebuilt_WithTamperedDelta_IsRejected()
    {
        var rebuilt = Package("rebuilt.nupkg");
        var delta = Package("delta.nupkg", "patch");
        await Assert.ThrowsAsync<UpdateIntegrityException>(() =>
            PackageIntegrity.VerifyAsync(rebuilt, new(rebuilt, new string('A', 64)), [new(delta, new string('B', 64))]));
    }

    [Fact]
    public async Task CorruptPackage_IsRejected()
    {
        var p = Path.Combine(_dir, "bad.nupkg");
        File.WriteAllText(p, "not a zip");
        await Assert.ThrowsAsync<UpdateIntegrityException>(() => PackageIntegrity.VerifyAsync(p, new(p, Sha(p)), []));
    }

    [Fact]
    public async Task Rebuilt_AfterVelopackDeletedVerifiedDeltas_IsAccepted()
    {
        // Velopack проверява delta файловете, прилага ги и ги изтрива – проверката разчита на версията в сглобения пакет.
        var rebuilt = Package("rebuilt.nupkg", "exe-v2 ", "1.5.0");
        var missingDelta = Path.Combine(_dir, "Chitalium-1.5.0-delta.nupkg");
        await PackageIntegrity.VerifyAsync(rebuilt, new(rebuilt, new string('A', 64)), [new(missingDelta, new string('B', 64))],
            expectedVersion: "1.5.0");
    }

    [Fact]
    public async Task MissingPublishedHash_IsRejected()
    {
        // Преди липсващата сума се приемаше за съвпадение.
        var p = Package("full.nupkg");
        await Assert.ThrowsAsync<UpdateIntegrityException>(() => PackageIntegrity.VerifyAsync(p, new(p, null), []));
        await Assert.ThrowsAsync<UpdateIntegrityException>(() => PackageIntegrity.VerifyAsync(p, new(p, ""), []));
        await Assert.ThrowsAsync<UpdateIntegrityException>(() =>
            PackageIntegrity.VerifyAsync(p, new(p, new string('A', 64)), [new(Path.Combine(_dir, "missing.nupkg"), null)], expectedVersion: "1.5.0"));
    }

    [Fact]
    public async Task Rebuilt_WithDamagedFileInside_IsRejected()
    {
        var p = Path.Combine(_dir, "rebuilt.nupkg");
        using (var zip = ZipFile.Open(p, ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(zip.CreateEntry("lib/app/Chitalium.exe", CompressionLevel.NoCompression).Open())) w.Write(new string('x', 5000));
            using (var w = new StreamWriter(zip.CreateEntry("Chitalium.nuspec").Open())) w.Write("<package><metadata><version>1.5.0</version></metadata></package>");
        }
        var delta = new PackageIntegrity.Part(Path.Combine(_dir, "applied-delta.nupkg"), new string('B', 64));
        await PackageIntegrity.VerifyAsync(p, new(p, new string('A', 64)), [delta], expectedVersion: "1.5.0");

        var bytes = File.ReadAllBytes(p);
        bytes[2000] ^= 0x01; // един бит в програмата
        File.WriteAllBytes(p, bytes);
        var ex = await Assert.ThrowsAsync<UpdateIntegrityException>(() =>
            PackageIntegrity.VerifyAsync(p, new(p, new string('A', 64)), [delta], expectedVersion: "1.5.0"));
        Assert.Contains("Chitalium.exe", ex.Message);
    }

    [Fact]
    public async Task Rebuilt_WithWrongVersion_IsRejected()
    {
        var rebuilt = Package("rebuilt.nupkg", "exe", "1.4.0");
        var missingDelta = Path.Combine(_dir, "Chitalium-1.5.0-delta.nupkg");
        var ex = await Assert.ThrowsAsync<UpdateIntegrityException>(() =>
            PackageIntegrity.VerifyAsync(rebuilt, new(rebuilt, new string('A', 64)), [new(missingDelta, new string('B', 64))], expectedVersion: "1.5.0"));
        Assert.Contains("1.4.0", ex.Message);
    }
}
