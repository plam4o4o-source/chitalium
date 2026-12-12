using Chitalium.Core;
using Chitalium.Services;
using Microsoft.Win32;

namespace Chitalium.App.Infrastructure;

/// <summary>Настройки на лицензирането, вградени при компилация.</summary>
public static class LicensingConfig
{
    /// <summary>
    /// Публичен ключ (ECDSA P-256, SubjectPublicKeyInfo, Base64) от „Chitalium.KeyGen init“.
    /// Той НЕ е тайна – с него може само да се провери ключ, не и да се създаде.
    /// Вграден е в кода (а не във файл до програмата), за да не може да бъде подменен лесно.
    /// Работният поток за публикуване отказва да издаде версия, ако е празен.
    /// </summary>
    public const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEnvBs4CAO2mfXeqLHJY2sZK1Qx3BTG3FGjoYN3O16Q2YxEuQlh3ztk0P/m3h72NkD/PwAtcnyWv1suNM18dCZPw==";

    /// <summary>Контакт за закупуване на лиценз.</summary>
    public const string SalesEmail = "plam4o.4o@outlook.com";
}

/// <summary>
/// Отпечатък на компютъра: MachineGuid на Windows (създава се при инсталиране на Windows и е уникален за инсталацията).
/// Сменя се само при преинсталиране на Windows – тогава клиентът получава нов ключ.
/// </summary>
public sealed class WindowsMachineFingerprint : IMachineFingerprint
{
    public string Get()
    {
        // Винаги 64-битовият изглед – иначе 32-битов процес би прочел друг ключ.
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
        return key?.GetValue("MachineGuid") as string is { Length: > 0 } guid
            ? guid
            : throw new InvalidOperationException("Идентификаторът на Windows (MachineGuid) липсва.");
    }
}

/// <summary>
/// Лицензът се пази във файл в папката с данни (запазва се при обновяване), а началото на пробния период
/// се дублира и в регистъра на потребителя, за да не се рестартира чрез изтриване на файла.
/// </summary>
public sealed class WindowsLicenseStore(IAppPaths paths) : ILicenseStore
{
    private const string RegPath = @"Software\Chitalium\License";
    private readonly FileLicenseStore _file = new(paths.Root);

    public LicenseStoreData Load()
    {
        var data = _file.Load();
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegPath);
            if (ReadDate(key, "TrialStarted") is { } reg && (data.TrialStarted is null || reg < data.TrialStarted)) data.TrialStarted = reg;
            if (ReadDate(key, "LastSeen") is { } seen && (data.LastSeen is null || seen > data.LastSeen)) data.LastSeen = seen;
        }
        catch (Exception)
        {
            // Регистърът е само допълнителна защита.
        }
        return data;
    }

    public void Save(LicenseStoreData data)
    {
        _file.Save(data);
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegPath);
            if (data.TrialStarted is { } t) key.SetValue("TrialStarted", t.ToBinary(), RegistryValueKind.QWord);
            if (data.LastSeen is { } s) key.SetValue("LastSeen", s.ToBinary(), RegistryValueKind.QWord);
        }
        catch (Exception)
        {
        }
    }

    private static DateTime? ReadDate(RegistryKey? key, string name) =>
        key?.GetValue(name) is long raw ? DateTime.FromBinary(raw) : null;
}
