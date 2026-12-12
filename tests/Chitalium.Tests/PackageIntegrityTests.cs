using System.IO.Compression;
using System.Security.Cryptography;
using Chitalium.Updater;

namespace Chitalium.Tests;

public class PackageIntegrityTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "chitalium-pkg-" + Guid.NewGuid().ToString("N"));

    public PackageIntegrityTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, true);

    private string Package(string name, string content = "exe")
    {
        var path = Path.Combine(_dir, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var w = new StreamWriter(zip.CreateEntry("lib/app/Chitalium.exe").Open())) w.Write(content);
        return path;
    }

    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    [Fact]
    public async Task FullDownload_WithMatchingHash_Passes()
    {
        var p = Package("full.nupkg");
        await PackageIntegrity.VerifyAsync(p, new(p, Sha(p), null), []);
    }

    [Fact]
    public async Task FullDownload_WithDifferentHash_IsRejected()
    {
        var p = Package("full.nupkg");
        await Assert.ThrowsAsync<UpdateIntegrityException>(() => PackageIntegrity.VerifyAsync(p, new(p, new string('A', 64), null), []));
    }

    [Fact]
    public async Task RebuiltFromVerifiedDeltas_IsAccepted_EvenIfNotByteIdentical()
    {
        // Публикуваният пълен пакет и локално сглобеният се различават байт по байт.
        var published = Package("published.nupkg", "exe-v2");
        var rebuilt = Package("rebuilt.nupkg", "exe-v2 ");
        var delta = Package("delta.nupkg", "patch");
        Assert.NotEqual(Sha(published), Sha(rebuilt));

        await PackageIntegrity.VerifyAsync(rebuilt, new(rebuilt, Sha(published), null), [new(delta, Sha(delta), null)]);
    }

    [Fact]
    public async Task Rebuilt_WithTamperedDelta_IsRejected()
    {
        var rebuilt = Package("rebuilt.nupkg");
        var delta = Package("delta.nupkg", "patch");
        await Assert.ThrowsAsync<UpdateIntegrityException>(() =>
            PackageIntegrity.VerifyAsync(rebuilt, new(rebuilt, new string('A', 64), null), [new(delta, new string('B', 64), null)]));
    }

    [Fact]
    public async Task CorruptPackage_IsRejected()
    {
        var p = Path.Combine(_dir, "bad.nupkg");
        File.WriteAllText(p, "not a zip");
        await Assert.ThrowsAsync<UpdateIntegrityException>(() => PackageIntegrity.VerifyAsync(p, new(p, Sha(p), null), []));
    }
}
