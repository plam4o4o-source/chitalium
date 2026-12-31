using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Chitalium.Core;
using Chitalium.Updater;
using Microsoft.Extensions.Logging.Abstractions;
using Velopack;
using Velopack.Locators;
using Velopack.Sources;

namespace Chitalium.Tests;

/// <summary>Правилата за цифровия подпис – без истински сертификат, с подменена проверка на файловете.</summary>
public class SignaturePolicyTests : IDisposable
{
    private const string Us = "CN=Plamen Hristov, O=Plamen Hristov, C=BG";
    private const string Other = "CN=Somebody Else, O=Somebody Else, C=BG";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "chitalium-sig-" + Guid.NewGuid().ToString("N"));

    public SignaturePolicyTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, true);

    /// <summary>Съдържанието на всеки файл е очакваният резултат от проверката му: „-“ няма подпис, „!“ невалиден, иначе – издателят.</summary>
    private void Verify(string current, params (string Name, string Signature)[] files)
    {
        var package = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".nupkg");
        using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
            foreach (var (name, signature) in files)
            {
                using var w = new StreamWriter(zip.CreateEntry(name).Open());
                w.Write(signature);
            }
        static SignatureInfo Parse(string s) => s switch
        {
            "-" => SignatureInfo.None,
            _ when s.StartsWith('!') => new(SignatureStatus.Invalid, s.Length > 1 ? s[1..] : null),
            _ => new(SignatureStatus.Valid, s)
        };
        var temp = Path.Combine(_dir, "verify");
        try
        {
            SignaturePolicy.Verify(package, "Chitalium.exe", Parse(current), f => Parse(File.ReadAllText(f)), temp, NullLogger.Instance);
        }
        finally
        {
            Assert.False(Directory.Exists(temp)); // нищо не остава във временната папка
        }
    }

    private void Rejected(string expected, string current, params (string, string)[] files) =>
        Assert.Contains(expected, Assert.Throws<UpdateIntegrityException>(() => Verify(current, files)).Message);

    [Fact]
    public void Unsigned_AcceptsUnsigned_AndTheFirstSignedVersion()
    {
        Verify("-", ("lib/app/Chitalium.exe", "-"), ("lib/app/Chitalium.dll", "-"), ("lib/app/other.dll", "!чужд подпис"));
        Verify("-", ("lib/app/Chitalium.exe", Us), ("lib/app/Chitalium.dll", Us));
    }

    [Fact]
    public void BrokenSignature_IsRejected_EvenWhenInstalledVersionIsUnsigned()
    {
        Rejected("не е валиден", "-", ("lib/app/Chitalium.exe", "!" + Us));
        Rejected("не е валиден", "-", ("lib/app/Chitalium.exe", Us), ("lib/app/Chitalium.Services.dll", "!" + Us));
    }

    [Fact]
    public void Signed_RequiresEveryFileSigned_AndOursByTheSamePublisher()
    {
        Verify(Us, ("lib/app/Chitalium.exe", Us), ("lib/app/Chitalium.dll", Us), ("lib/app/System.dll", "CN=Microsoft Corporation, O=Microsoft Corporation, C=US"));
        Rejected("няма такъв", Us, ("lib/app/Chitalium.exe", "-"));
        // Самото Chitalium.exe само зарежда Chitalium.dll – подмяната на библиотека също трябва да се открие.
        Rejected("Chitalium.dll", Us, ("lib/app/Chitalium.exe", Us), ("lib/app/Chitalium.dll", "-"));
        Rejected("evil.dll", Us, ("lib/app/Chitalium.exe", Us), ("lib/app/evil.dll", "-"));
        Rejected("друг издател", Us, ("lib/app/Chitalium.exe", Other));
        Rejected("друг издател", Us, ("lib/app/Chitalium.exe", Us), ("lib/app/Chitalium.Data.dll", Other));
    }

    [Fact]
    public void InstalledWithBrokenSignature_IsNotTreatedAsUnsigned()
    {
        // Преди това проверката тук се прескачаше и минаваше всеки пакет.
        Rejected("няма такъв", "!" + Us, ("lib/app/Chitalium.exe", "-"));
        Rejected("друг издател", "!" + Us, ("lib/app/Chitalium.exe", Other));
        Rejected("не може да бъде определен", "!", ("lib/app/Chitalium.exe", Us));
        Verify("!" + Us, ("lib/app/Chitalium.exe", Us));
    }

    [Fact]
    public void PackageWithoutTheProgram_IsRejected() => Rejected("липсва", "-", ("lib/app/readme.txt", "-"));

    [Theory]
    [InlineData(Us, "SERIALNUMBER=123, CN=Plamen Hristov, L=Sofia, O=Plamen Hristov, C=BG", true)] // подновен сертификат
    [InlineData(Us, "CN=Plamen Hristov, O=Another Ltd, C=BG", false)]
    [InlineData(Us, "CN=Plamen Hristov, O=Plamen Hristov, C=US", false)]
    [InlineData(Us, "O=Plamen Hristov, C=BG", false)]
    [InlineData("O=X", "O=X", false)]
    [InlineData(Us, "O=\"x, CN=Plamen Hristov\", CN=Other, C=BG", false)] // името е вмъкнато в друго поле
    [InlineData(Us, "не е име", false)]
    [InlineData(Us, null, false)]
    public void SamePublisher_ComparesNameOrganizationAndCountry(string a, string? b, bool same) =>
        Assert.Equal(same, SignaturePolicy.SamePublisher(a, b));
}

/// <summary>Истинският Velopack срещу локален сървър: прекъсната връзка, подменен пакет, повреден файл.</summary>
public class InterruptedDownloadTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "chitalium-upd-" + Guid.NewGuid().ToString("N"));
    private readonly string _packages;
    private readonly byte[] _package;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private volatile int _cutConnections;
    private volatile byte[] _served;
    private string _sha256;
    private int _packageRequests;

    public InterruptedDownloadTests()
    {
        _packages = Path.Combine(_root, "packages");
        Directory.CreateDirectory(_packages);
        _package = BuildPackage();
        _served = _package;
        _sha256 = Convert.ToHexString(SHA256.HashData(_package));
        _listener.Start();
        _ = Task.Run(ServeAsync);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        Directory.Delete(_root, true);
    }

    private static byte[] BuildPackage()
    {
        var content = new byte[600_000];
        new Random(7).NextBytes(content);
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            using (var s = zip.CreateEntry("lib/app/Chitalium.exe").Open()) s.Write(content);
            using var w = new StreamWriter(zip.CreateEntry("Chitalium.nuspec").Open());
            w.Write("<?xml version=\"1.0\"?><package xmlns=\"http://schemas.microsoft.com/packaging/2010/07/nuspec.xsd\"><metadata><id>Chitalium</id><title>CHITALIUM</title><version>2.0.0</version><channel>stable</channel></metadata></package>");
        }
        return ms.ToArray();
    }

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception)
            {
                return;
            }
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var buffer = new byte[8192];
                    var request = "";
                    while (!request.Contains("\r\n\r\n"))
                    {
                        var n = await stream.ReadAsync(buffer);
                        if (n == 0) break;
                        request += Encoding.ASCII.GetString(buffer, 0, n);
                    }
                    var feed = request.Contains("releases.stable.json");
                    var body = feed
                        ? Encoding.UTF8.GetBytes($$"""{"Assets":[{"PackageId":"Chitalium","Version":"2.0.0","Type":"Full","FileName":"Chitalium-2.0.0-stable-full.nupkg","SHA1":"{{Convert.ToHexString(SHA1.HashData(_package))}}","SHA256":"{{_sha256}}","Size":{{_package.Length}}}]}""")
                        : _served;
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
                    if (!feed)
                    {
                        Interlocked.Increment(ref _packageRequests);
                        if (_cutConnections > 0)
                        {
                            _cutConnections--;
                            await stream.WriteAsync(body.AsMemory(0, body.Length / 2));
                            client.Client.Close(0); // прекъснат интернет по средата
                            continue;
                        }
                    }
                    await stream.WriteAsync(body);
                }
                catch (Exception ex) when (ex is IOException or SocketException)
                {
                    // клиентът се е отказал
                }
            }
        }
    }

    private Velopack.UpdateManager Manager() => new(
        new SimpleWebSource($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/"),
        new UpdateOptions { ExplicitChannel = "stable" },
        new TestVelopackLocator("Chitalium", "1.0.0", _packages));

    /// <summary>Инсталираната програма е неподписана – както всички издания досега.</summary>
    private async Task VerifyAsync(UpdateInfo update)
    {
        var exe = Path.Combine(_root, "Chitalium.exe");
        await File.WriteAllBytesAsync(exe, [1, 2, 3]);
        await VelopackUpdateBackend.VerifyDownloadedAsync(update, NullLogger.Instance, default, _packages, exe);
    }

    private string Downloaded => Path.Combine(_packages, "Chitalium-2.0.0-stable-full.nupkg");

    [Fact]
    public async Task CutConnection_LeavesNoUsablePackage_AndTheNextTrySucceeds()
    {
        _cutConnections = int.MaxValue; // Velopack сам опитва повторно – тук връзката не се връща
        var mgr = Manager();
        var update = (await mgr.CheckForUpdatesAsync())!;
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => mgr.DownloadUpdatesAsync(update));
        Assert.True(Updater.UpdateManager.IsTransient(ex), ex.ToString()); // програмата ще опита отново сама
        Assert.False(File.Exists(Downloaded));

        Assert.True(_packageRequests >= 1);
        _cutConnections = 0;
        await mgr.DownloadUpdatesAsync(update);
        await VerifyAsync(update);
        Assert.Equal(_package, await File.ReadAllBytesAsync(Downloaded));
    }

    [Fact]
    public async Task ReplacedPackage_IsRejected()
    {
        var other = (byte[])_package.Clone();
        other[other.Length / 2] ^= 0xFF;
        _served = other;
        var mgr = Manager();
        var update = (await mgr.CheckForUpdatesAsync())!;
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => mgr.DownloadUpdatesAsync(update));
        Assert.False(Updater.UpdateManager.IsTransient(ex), ex.ToString());
        Assert.False(File.Exists(Downloaded));
    }

    [Fact]
    public async Task PackageChangedOnDisk_IsRejected_Deleted_AndDownloadedAgain()
    {
        var mgr = Manager();
        var update = (await mgr.CheckForUpdatesAsync())!;
        await mgr.DownloadUpdatesAsync(update);
        await using (var f = File.OpenWrite(Downloaded))
        {
            f.Position = 1000;
            f.WriteByte(0);
            f.WriteByte(1);
        }
        await Assert.ThrowsAsync<UpdateIntegrityException>(() => VerifyAsync(update));
        Assert.False(File.Exists(Downloaded));
        await mgr.DownloadUpdatesAsync(update);
        await VerifyAsync(update);
    }

    [Fact]
    public async Task FeedWithoutSha256_IsRejected()
    {
        _sha256 = "";
        var mgr = Manager();
        var update = (await mgr.CheckForUpdatesAsync())!;
        await mgr.DownloadUpdatesAsync(update); // Velopack се задоволява със SHA-1
        var ex = await Assert.ThrowsAsync<UpdateIntegrityException>(() => VerifyAsync(update));
        Assert.Contains("няма публикувана контролна сума", ex.Message);
    }
}

public class Crc32Tests
{
    [Fact]
    public void KnownValue_AndAnySplit()
    {
        var data = Encoding.ASCII.GetBytes("123456789");
        Assert.Equal(0xCBF43926u, Crc32.Append(0, data));
        for (var i = 0; i <= data.Length; i++)
            Assert.Equal(0xCBF43926u, Crc32.Append(Crc32.Append(0, data.AsSpan(0, i)), data.AsSpan(i)));
        Assert.Equal(0u, Crc32.Append(0, []));
    }
}
