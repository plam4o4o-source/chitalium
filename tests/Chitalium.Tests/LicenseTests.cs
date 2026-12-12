using System.Security.Cryptography;
using Chitalium.Core;
using Chitalium.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Chitalium.Tests;

public sealed class FakeMachine(string fingerprint) : IMachineFingerprint
{
    public string Fingerprint { get; set; } = fingerprint;
    public string Get() => Fingerprint;
}

public sealed class MemoryLicenseStore : ILicenseStore
{
    public LicenseStoreData Data { get; set; } = new();
    public LicenseStoreData Load() => new() { Key = Data.Key, TrialStarted = Data.TrialStarted, LastSeen = Data.LastSeen };
    public void Save(LicenseStoreData data) => Data = data;
}

/// <summary>Тестова двойка ключове – създава се за всеки тест; реалният таен ключ е само при издателя.</summary>
public sealed class TestIssuer : IDisposable
{
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private uint _serial;
    public string PublicKey => Convert.ToBase64String(_key.ExportSubjectPublicKeyInfo());

    public string Issue(string machineFingerprint, string customer = "НЧ „Васил Левски – 1922“", DateOnly? expires = null, DateOnly? issued = null) =>
        IssueFor(LicenseCodec.ComputeInstallationId(machineFingerprint), customer, expires, issued);

    public string IssueFor(byte[] installationId, string customer = "Читалище", DateOnly? expires = null, DateOnly? issued = null)
    {
        var payload = LicenseCodec.EncodePayload(new LicenseData(installationId, ++_serial, issued ?? new DateOnly(2026, 12, 1), expires, customer));
        var sig = _key.SignData(LicenseCodec.SigningInput(payload), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return LicenseCodec.FormatKey(payload, sig);
    }

    public void Dispose() => _key.Dispose();
}

public class LicenseTests : IDisposable
{
    private const string MachineA = "6f1c2a3e-1111-4c4c-9a9a-000000000001";
    private const string MachineB = "6f1c2a3e-2222-4c4c-9a9a-000000000002";

    private readonly TestEnvironment _env = new();
    private readonly TestIssuer _issuer = new();
    private readonly MemoryLicenseStore _store = new();
    private readonly FakeMachine _machine = new(MachineA);
    private readonly CurrentUser _user = new();

    public LicenseTests() => _user.User = new User { Id = 1, UserName = "admin", FullName = "Админ", Role = UserRole.Administrator };

    private LicenseService Create(string? publicKey = null) =>
        new(new LicenseOptions(publicKey ?? _issuer.PublicKey), _store, _machine, _env.Clock, _user, _env.Get<AuditService>(), NullLogger<LicenseService>.Instance);

    public void Dispose()
    {
        _issuer.Dispose();
        _env.Dispose();
    }

    // ------------------------------------------------------------ Формат

    [Fact]
    public void InstallationCode_IsStablePerMachine_AndDiffersBetweenMachines()
    {
        var a1 = LicenseCodec.FormatInstallationCode(LicenseCodec.ComputeInstallationId(MachineA));
        var a2 = LicenseCodec.FormatInstallationCode(LicenseCodec.ComputeInstallationId(MachineA.ToUpperInvariant()));
        var b = LicenseCodec.FormatInstallationCode(LicenseCodec.ComputeInstallationId(MachineB));
        Assert.Equal(a1, a2);
        Assert.NotEqual(a1, b);
        Assert.Matches("^[0-9A-Z]{4}-[0-9A-Z]{4}-[0-9A-Z]{4}-[0-9A-Z]{4}$", a1);
    }

    [Fact]
    public void InstallationCode_ChecksumCatchesTypos_AndIsCaseInsensitive()
    {
        var code = LicenseCodec.FormatInstallationCode(LicenseCodec.ComputeInstallationId(MachineA));
        Assert.Equal(LicenseCodec.ComputeInstallationId(MachineA), LicenseCodec.ParseInstallationCode(code.ToLowerInvariant().Replace("-", " ")));

        var typo = (code[0] == 'A' ? 'B' : 'A') + code[1..];
        Assert.Throws<FormatException>(() => LicenseCodec.ParseInstallationCode(typo));
        Assert.Throws<FormatException>(() => LicenseCodec.ParseInstallationCode("ABCD-EFGH"));
    }

    [Fact]
    public void Key_RoundTrips_AllFields()
    {
        var key = _issuer.Issue(MachineA, "НЧ „Христо Ботев – 1898“, гр. Яворец", new DateOnly(2027, 12, 31));
        var lic = LicenseVerifier.Verify(key, _issuer.PublicKey);
        Assert.Equal("НЧ „Христо Ботев – 1898“, гр. Яворец", lic.Customer);
        Assert.Equal(new DateOnly(2027, 12, 31), lic.ExpiresOn);
        Assert.Equal(new DateOnly(2026, 12, 1), lic.IssuedOn);
        Assert.Equal(LicenseCodec.ComputeInstallationId(MachineA), lic.InstallationId);
        Assert.StartsWith("CHT1-", key);
    }

    [Fact]
    public void Key_IsAcceptedWithWhitespaceLowercaseAndLicFileComments()
    {
        var key = _issuer.Issue(MachineA);
        var lic = "# CHITALIUM – лицензионен ключ\r\n# Лицензиран на: X\r\n" + string.Join("\r\n", key.ToLowerInvariant().Chunk(50).Select(c => new string(c))) + "\r\n";
        Assert.Equal(1u, LicenseVerifier.Verify(lic, _issuer.PublicKey).Serial);
    }

    [Fact]
    public void Key_TamperedInAnyCharacter_IsRejected()
    {
        var key = _issuer.Issue(MachineA);
        // Промяна на по един знак в данните и в подписа.
        foreach (var pos in new[] { 8, key.Length / 2, key.Length - 3 })
        {
            if (key[pos] == '-') continue;
            var tampered = key[..pos] + (key[pos] == 'Z' ? 'Y' : 'Z') + key[(pos + 1)..];
            Assert.Throws<FormatException>(() => LicenseVerifier.Verify(tampered, _issuer.PublicKey));
        }
    }

    [Fact]
    public void Key_SignedWithAnotherPrivateKey_IsRejected()
    {
        using var forger = new TestIssuer();
        var forged = forger.Issue(MachineA);
        Assert.Throws<FormatException>(() => LicenseVerifier.Verify(forged, _issuer.PublicKey));
    }

    [Fact]
    public void Key_GarbageInput_GivesClearMessage()
    {
        Assert.Contains("CHT1", Assert.Throws<FormatException>(() => LicenseVerifier.Verify("ABCDE-12345", _issuer.PublicKey)).Message);
        Assert.Throws<FormatException>(() => LicenseVerifier.Verify("", _issuer.PublicKey));
        Assert.Throws<FormatException>(() => LicenseVerifier.Verify("CHT1-ABCDE", _issuer.PublicKey));
        Assert.Throws<FormatException>(() => LicenseVerifier.Verify("CHT1-ÄÖÜ!!", _issuer.PublicKey));
    }

    // ------------------------------------------------------------ Активиране

    [Fact]
    public async Task Activate_ValidKeyForThisMachine_Activates_AndPersists()
    {
        var svc = Create();
        Assert.Equal(LicenseState.Trial, svc.Refresh().State);

        var status = await svc.ActivateAsync(_issuer.Issue(MachineA, "НЧ Тест"));
        Assert.Equal(LicenseState.Activated, status.State);
        Assert.Equal("НЧ Тест", status.License!.Customer);
        Assert.True(_user.LicenseAllowsEditing);

        // След рестарт (нова услуга, същото хранилище) лицензът е активен.
        Assert.Equal(LicenseState.Activated, Create().Refresh().State);
    }

    [Fact]
    public async Task Activate_KeyForAnotherInstallation_IsRejected_WithBothCodes()
    {
        var svc = Create();
        svc.Refresh();
        var ex = await Assert.ThrowsAsync<ValidationException>(() => svc.ActivateAsync(_issuer.Issue(MachineB)));
        Assert.Contains("друга инсталация", ex.Message);
        Assert.Contains(svc.InstallationCode!, ex.Message);
        Assert.Null(_store.Data.Key);
        Assert.Equal(LicenseState.Trial, svc.Status.State);
    }

    [Fact]
    public async Task ActivatedKey_CopiedToAnotherComputer_StopsWorking()
    {
        var svc = Create();
        await svc.ActivateAsync(_issuer.Issue(MachineA));

        // Папката с данни (с license.json) е копирана на друг компютър.
        _machine.Fingerprint = MachineB;
        var status = Create().Refresh();
        Assert.NotEqual(LicenseState.Activated, status.State);
        Assert.Contains("друга инсталация", status.Problem);
    }

    [Fact]
    public async Task Activate_RequiresAdministrator()
    {
        _user.User!.Role = UserRole.Clerk;
        await Assert.ThrowsAsync<AccessDeniedException>(() => Create().ActivateAsync(_issuer.Issue(MachineA)));
    }

    [Fact]
    public async Task Activate_ExpiredKey_IsRejected_AndExpiryLaterMakesReadOnly()
    {
        var svc = Create();
        await Assert.ThrowsAsync<ValidationException>(() => svc.ActivateAsync(_issuer.Issue(MachineA, expires: new DateOnly(2026, 11, 30), issued: new DateOnly(2026, 11, 1))));

        await svc.ActivateAsync(_issuer.Issue(MachineA, expires: new DateOnly(2027, 1, 31)));
        Assert.Equal(LicenseState.Activated, svc.Status.State);

        _env.Clock.Now = new DateTime(2027, 2, 1, 9, 0, 0);
        var status = svc.Refresh();
        Assert.Equal(LicenseState.LicenseExpired, status.State);
        Assert.False(_user.CanEdit);
    }

    [Fact]
    public async Task Build_WithoutPublicKey_CannotActivate_ButTrialWorks()
    {
        var svc = Create(publicKey: "");
        Assert.Equal(LicenseState.Trial, svc.Refresh().State);
        Assert.False(svc.IsConfigured);
        await Assert.ThrowsAsync<ValidationException>(() => svc.ActivateAsync(_issuer.Issue(MachineA)));
    }

    // ------------------------------------------------------------ Пробен период

    [Fact]
    public void Trial_Lasts30Days_ThenReadOnly()
    {
        var svc = Create();
        var s = svc.Refresh();
        Assert.Equal(LicenseState.Trial, s.State);
        Assert.Equal(30, s.TrialDaysLeft);
        Assert.True(_user.CanEdit);

        _env.Clock.Now = _env.Clock.Now.AddDays(29);
        Assert.Equal(1, svc.Refresh().TrialDaysLeft);
        Assert.True(_user.CanEdit);

        _env.Clock.Now = _env.Clock.Now.AddDays(1);
        Assert.Equal(LicenseState.TrialExpired, svc.Refresh().State);
        Assert.False(_user.CanEdit);
        Assert.True(((ICurrentUser)_user).IsAdmin); // администраторът може да въведе ключ
    }

    [Fact]
    public void Trial_ClockMovedBack_DoesNotExtendTrial()
    {
        var svc = Create();
        svc.Refresh();
        _env.Clock.Now = _env.Clock.Now.AddDays(20);
        svc.Refresh();
        _env.Clock.Now = _env.Clock.Now.AddDays(-15);
        var s = svc.Refresh();
        Assert.Equal(LicenseState.TrialExpired, s.State);
        Assert.Contains("дата", s.Problem);
    }

    [Fact]
    public async Task ReadOnlyMode_IsEnforcedByServices_ButBackupsAndReadingStillWork()
    {
        // Услугите в тестовата среда използват същия CurrentUser.
        var user = _env.CurrentUser;
        var doc = await _env.Get<DocumentService>().RegisterAsync(_env.NewDoc(DocumentDirection.Incoming));
        user.LicenseAllowsEditing = false;

        await Assert.ThrowsAsync<AccessDeniedException>(() => _env.Get<DocumentService>().RegisterAsync(_env.NewDoc(DocumentDirection.Incoming)));
        await Assert.ThrowsAsync<AccessDeniedException>(() => _env.Get<ContactService>().SaveAsync(new Contact { Name = "Нов" }));

        Assert.NotNull(await _env.Get<DocumentService>().GetAsync(doc.Id));
        var backup = await _env.Get<BackupService>().CreateAsync(includeAttachments: false);
        Assert.True(File.Exists(backup.FilePath));
    }

    // ------------------------------------------------------------ KeyGen

    [Fact]
    public async Task KeyGen_InitIssueVerifyList_EndToEnd()
    {
        var dir = Path.Combine(_env.Root, "keygen");
        Environment.SetEnvironmentVariable("CHITALIUM_KEYGEN_PASSWORD", "много-дълга-тестова-парола");
        try
        {
            Assert.Equal(0, KeyGen.Program.Main(["init", "--dir", dir]));
            Assert.NotEqual(0, KeyGen.Program.Main(["init", "--dir", dir])); // не презаписва тайния ключ
            Assert.Contains("ENCRYPTED PRIVATE KEY", File.ReadAllText(Path.Combine(dir, "private-key.pem")));

            var code = LicenseCodec.FormatInstallationCode(LicenseCodec.ComputeInstallationId(MachineA));
            Assert.Equal(0, KeyGen.Program.Main(["issue", "--dir", dir, "--code", code, "--customer", "НЧ „Пробуда“; Тест", "--note", "фактура 12"]));
            Assert.NotEqual(0, KeyGen.Program.Main(["issue", "--dir", dir, "--code", code, "--customer", "Друг"])); // повторно без --force
            Assert.Equal(0, KeyGen.Program.Main(["issue", "--dir", dir, "--code", code, "--customer", "Друг", "--force", "--expires", "2030-01-01"]));

            var lic = Directory.GetFiles(Path.Combine(dir, "licenses"), "*.lic").Order().First();
            Assert.Equal(0, KeyGen.Program.Main(["verify", "--dir", dir, "--file", lic, "--code", code]));
            Assert.Equal(0, KeyGen.Program.Main(["list", "--dir", dir]));
            Assert.Equal(3, File.ReadAllLines(Path.Combine(dir, "issued-licenses.csv")).Length);

            // Издаденият файл се приема от програмата на същия компютър.
            var publicKey = File.ReadAllText(Path.Combine(dir, "public-key.txt")).Trim();
            var svc = Create(publicKey);
            Assert.Equal(LicenseState.Activated, (await svc.ActivateAsync(File.ReadAllText(lic))).State);
            Assert.Equal("НЧ „Пробуда“; Тест", svc.Status.License!.Customer);
            Assert.Equal("CHT-000001", svc.Status.License.SerialText);

            // Грешна парола.
            Environment.SetEnvironmentVariable("CHITALIUM_KEYGEN_PASSWORD", "грешна-парола-123");
            Assert.NotEqual(0, KeyGen.Program.Main(["issue", "--dir", dir, "--code", code, "--customer", "X", "--force"]));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CHITALIUM_KEYGEN_PASSWORD", null);
        }
    }

    [Fact]
    public void FileLicenseStore_RoundTrips_AndSurvivesCorruptFile()
    {
        var store = new FileLicenseStore(_env.Root);
        store.Save(new LicenseStoreData { Key = "CHT1-X", TrialStarted = new DateTime(2026, 1, 2) });
        Assert.Equal("CHT1-X", store.Load().Key);
        File.WriteAllText(store.FilePath, "{ повреден");
        Assert.Null(store.Load().Key);
    }
}

public class EmbeddedPublicKeyTests
{
    /// <summary>Вграденият в програмата публичен ключ трябва да е валиден ECDSA P-256 и да съвпада с отпечатъка от KeyGen.</summary>
    [Fact]
    public void EmbeddedPublicKey_IsValidP256_WithExpectedFingerprint()
    {
        var src = File.ReadAllText(Path.Combine(FindRoot(), "src", "Chitalium.App", "Infrastructure", "Licensing.cs"));
        var key = System.Text.RegularExpressions.Regex.Match(src, "PublicKey = \"([^\"]+)\"").Groups[1].Value;
        using var ecdsa = LicenseVerifier.ImportPublicKey(key);
        Assert.Equal("E021EEC3CB113660", LicenseVerifier.Fingerprint(key));
    }

    private static string FindRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Chitalium.slnx"))) d = d.Parent;
        return d?.FullName ?? throw new DirectoryNotFoundException("Chitalium.slnx");
    }
}
