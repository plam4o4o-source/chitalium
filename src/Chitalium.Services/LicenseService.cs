using System.Text.Json;
using Chitalium.Core;
using Microsoft.Extensions.Logging;

namespace Chitalium.Services;

public enum LicenseState
{
    /// <summary>Активиран лиценз за тази инсталация.</summary>
    Activated,
    /// <summary>Пробен период – пълна функционалност.</summary>
    Trial,
    /// <summary>Пробният период е изтекъл – само преглед.</summary>
    TrialExpired,
    /// <summary>Срочният лиценз е изтекъл – само преглед.</summary>
    LicenseExpired,
}

public sealed record LicenseStatus(
    LicenseState State,
    string? InstallationCode,
    LicenseData? License,
    int TrialDaysLeft,
    DateOnly? TrialEndsOn,
    string? Problem)
{
    public bool AllowsEditing => State is LicenseState.Activated or LicenseState.Trial;

    public string Title => State switch
    {
        LicenseState.Activated => "Лицензът е активиран",
        LicenseState.Trial => $"Пробен период – остават {TrialDaysLeft} {(TrialDaysLeft == 1 ? "ден" : "дни")}",
        LicenseState.TrialExpired => "Пробният период изтече",
        _ => "Лицензът е изтекъл",
    };

    public string Description => State switch
    {
        LicenseState.Activated => License!.ExpiresOn is { } e
            ? $"Лицензиран на {License.Customer}. Валиден до {e:dd.MM.yyyy} г."
            : $"Лицензиран на {License.Customer}. Безсрочен лиценз.",
        LicenseState.Trial => $"Всички функции са достъпни до {TrialEndsOn:dd.MM.yyyy} г. След това програмата остава достъпна само за преглед, " +
                              "докато не бъде въведен лицензионен ключ.",
        _ => "Програмата работи само за преглед: можете да разглеждате, търсите, печатате справки и да правите резервни копия, " +
             "но не и да въвеждате нови документи. Данните ви са запазени. Въведете лицензионен ключ, за да продължите работа.",
    };
}

/// <summary>Съхранено състояние на лиценза.</summary>
public sealed class LicenseStoreData
{
    public string? Key { get; set; }
    public DateTime? TrialStarted { get; set; }
    public DateTime? LastSeen { get; set; }
}

/// <summary>Къде се пази лицензът. В Windows се допълва със системния регистър (виж App).</summary>
public interface ILicenseStore
{
    LicenseStoreData Load();
    void Save(LicenseStoreData data);
}

/// <summary>Файл в папката с данни – запазва се при обновяване и преинсталиране на програмата.</summary>
public sealed class FileLicenseStore(string root) : ILicenseStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public string FilePath => Path.Combine(root, "license.json");

    public LicenseStoreData Load()
    {
        try
        {
            return File.Exists(FilePath) ? JsonSerializer.Deserialize<LicenseStoreData>(File.ReadAllText(FilePath)) ?? new() : new();
        }
        catch (JsonException)
        {
            return new LicenseStoreData();
        }
    }

    public void Save(LicenseStoreData data)
    {
        Directory.CreateDirectory(root);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(data, Json));
        File.Move(tmp, FilePath, true);
    }
}

/// <summary>Публичен ключ за проверка на лицензите (вграден при компилация).</summary>
public sealed record LicenseOptions(string PublicKey)
{
    public bool IsConfigured => !string.IsNullOrWhiteSpace(PublicKey);
}

/// <summary>
/// Активиране и проверка на лиценза.
/// <list type="bullet">
/// <item>Всяка инсталация има собствен код (хеш от идентификатора на Windows).</item>
/// <item>Ключът е подписан от издателя за конкретния код и не работи на друг компютър.</item>
/// <item>Без ключ: 30 дни пробен период, след това – само преглед (данните никога не се заключват и не се изтриват).</item>
/// </list>
/// </summary>
public sealed class LicenseService(
    LicenseOptions options,
    ILicenseStore store,
    IMachineFingerprint machine,
    IClock clock,
    CurrentUser currentUser,
    AuditService audit,
    ILogger<LicenseService> log)
{
    public const int TrialDays = 30;

    /// <summary>Допустимо връщане на системния часовник назад (смяна на часова зона, синхронизация).</summary>
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromHours(36);

    private readonly object _gate = new();
    private string? _installationCode;
    private byte[]? _installationId;
    private string? _machineProblem;

    public LicenseStatus Status { get; private set; } = new(LicenseState.Trial, null, null, TrialDays, null, null);

    /// <summary>Вика се при всяка промяна на състоянието.</summary>
    public event Action<LicenseStatus>? Changed;

    public bool IsConfigured => options.IsConfigured;

    /// <summary>Отпечатък на вградения публичен ключ – за сверяване с KeyGen.</summary>
    public string? PublicKeyFingerprint => options.IsConfigured ? LicenseVerifier.Fingerprint(options.PublicKey) : null;

    /// <summary>Код на тази инсталация, който клиентът изпраща на издателя.</summary>
    public string? InstallationCode
    {
        get
        {
            EnsureInstallationId();
            return _installationCode;
        }
    }

    /// <summary>Преизчислява състоянието и прилага ограниченията за редактиране.</summary>
    public LicenseStatus Refresh()
    {
        LicenseStatus status;
        lock (_gate)
        {
            EnsureInstallationId();
            var data = store.Load();
            var now = clock.Now;
            var changed = false;

            if (data.TrialStarted is null)
            {
                data.TrialStarted = now;
                changed = true;
            }
            var clockMovedBack = data.LastSeen is { } last && now + ClockTolerance < last;
            if (data.LastSeen is null || now > data.LastSeen)
            {
                data.LastSeen = now;
                changed = true;
            }
            if (changed) TrySave(data);

            status = Evaluate(data, now, clockMovedBack);
        }
        Apply(status);
        return status;
    }

    /// <summary>Активира лиценз. Ключът се проверява изцяло преди да бъде записан.</summary>
    /// <exception cref="ValidationException">Ключът не е валиден за тази инсталация (с разбираемо обяснение).</exception>
    public async Task<LicenseStatus> ActivateAsync(string keyText)
    {
        if (!((ICurrentUser)currentUser).IsAdmin) throw new AccessDeniedException("Само администратор може да активира лиценза.");
        LicenseData license;
        lock (_gate)
        {
            license = Check(keyText, clock.Now);
            var data = store.Load();
            // Ако часовникът някога е бил погрешно напред, „последното използване“ е в бъдещето и всеки ключ със срок
            // би изглеждал изтекъл. По-нов от записания ключ изчиства грешката; повторното въвеждане на стария – не
            // (иначе с връщане на датата би се удължавал срокът му).
            var previous = LastIssued(data.Key);
            if (data.LastSeen > clock.Now && DateOnly.FromDateTime(clock.Now) >= license.IssuedOn && (previous is null || license.IssuedOn > previous))
                data.LastSeen = clock.Now;
            data.Key = Normalize(keyText);
            store.Save(data);
        }
        var status = Refresh();
        await audit.LogAsync("Активиран лиценз", "License", null, $"{license.SerialText}, {license.Customer}");
        log.LogInformation("Активиран лиценз {Serial} за {Customer}", license.SerialText, license.Customer);
        return status;
    }

    /// <summary>Проверява ключ, без да го записва.</summary>
    /// <exception cref="ValidationException">Ключът не е валиден за тази инсталация.</exception>
    public LicenseData Check(string keyText, DateTime now)
    {
        if (!options.IsConfigured)
            throw new ValidationException("Тази компилация на програмата няма вграден публичен ключ и не може да активира лицензи. " +
                                          "Използвайте официалния инсталатор.");
        EnsureInstallationId();
        if (_installationId is null) throw new ValidationException(_machineProblem ?? "Кодът на инсталацията не може да бъде определен.");

        LicenseData license;
        try
        {
            license = LicenseVerifier.Verify(keyText, options.PublicKey);
        }
        catch (FormatException ex)
        {
            throw new ValidationException(ex.Message);
        }
        catch (System.Security.Cryptography.CryptographicException ex)
        {
            log.LogError(ex, "Невалиден вграден публичен ключ");
            throw new ValidationException("Вграденият публичен ключ за проверка на лицензи е невалиден. Използвайте официалния инсталатор.");
        }

        if (!license.InstallationId.AsSpan().SequenceEqual(_installationId))
            throw new ValidationException($"Ключът е издаден за друга инсталация ({license.InstallationCode}), а кодът на този компютър е {_installationCode}.\n\n" +
                                          "Всеки ключ работи само на компютъра, за който е издаден. Изпратете кода на този компютър, за да получите ключ за него.");
        if (license.ExpiresOn is { } exp && DateOnly.FromDateTime(now) > exp)
            throw new ValidationException($"Ключът е изтекъл на {exp:dd.MM.yyyy} г.");
        return license;
    }

    private LicenseStatus Evaluate(LicenseStoreData data, DateTime now, bool clockMovedBack)
    {
        string? problem = null;
        if (!string.IsNullOrWhiteSpace(data.Key))
        {
            try
            {
                var lic = Check(data.Key, now);
                // Ключ със срок не се удължава с връщане на датата назад; безсрочният не се засяга.
                if (clockMovedBack && lic.ExpiresOn is not null)
                    return new LicenseStatus(LicenseState.LicenseExpired, _installationCode, lic, 0, null,
                        "Системната дата на компютъра е по-ранна от датата на последното използване. Проверете датата и часа в Windows.");
                return new LicenseStatus(LicenseState.Activated, _installationCode, lic, 0, null, null);
            }
            catch (ValidationException ex) when (TryReadExpired(data.Key) is { } expired)
            {
                log.LogWarning("Лицензът е изтекъл: {Message}", ex.Message);
                return new LicenseStatus(LicenseState.LicenseExpired, _installationCode, expired, 0, null, ex.Message);
            }
            catch (ValidationException ex)
            {
                // Напр. дискът е пренесен на друг компютър – връщаме се към пробния режим.
                log.LogWarning("Записаният лиценз не е валиден: {Message}", ex.Message);
                problem = "Записаният лицензионен ключ не е валиден за тази инсталация: " + ex.Message;
            }
        }
        problem ??= _machineProblem;

        var start = DateOnly.FromDateTime(data.TrialStarted ?? now);
        var ends = start.AddDays(TrialDays);
        var left = ends.DayNumber - DateOnly.FromDateTime(now).DayNumber;
        if (clockMovedBack)
            return new LicenseStatus(LicenseState.TrialExpired, _installationCode, null, 0, ends,
                "Системната дата на компютъра е по-ранна от датата на последното използване. Проверете датата и часа в Windows.");
        return left > 0
            ? new LicenseStatus(LicenseState.Trial, _installationCode, null, Math.Min(left, TrialDays), ends, problem)
            : new LicenseStatus(LicenseState.TrialExpired, _installationCode, null, 0, ends, problem);
    }

    /// <summary>Ако ключът е валиден за тази инсталация, но с изтекъл срок – връща данните му.</summary>
    private LicenseData? TryReadExpired(string key)
    {
        try
        {
            var lic = LicenseVerifier.Verify(key, options.PublicKey);
            return _installationId is not null && lic.InstallationId.AsSpan().SequenceEqual(_installationId) && lic.ExpiresOn is not null ? lic : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private DateOnly? LastIssued(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        try
        {
            return LicenseVerifier.Verify(key, options.PublicKey).IssuedOn;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void Apply(LicenseStatus status)
    {
        var before = Status;
        Status = status;
        currentUser.LicenseAllowsEditing = status.AllowsEditing;
        if (before.State != status.State || before.TrialDaysLeft != status.TrialDaysLeft ||
            before.License?.Serial != status.License?.Serial || before.Problem != status.Problem)
            Changed?.Invoke(status);
    }

    private void EnsureInstallationId()
    {
        if (_installationId is not null || _machineProblem is not null) return;
        try
        {
            _installationId = LicenseCodec.ComputeInstallationId(machine.Get());
            _installationCode = LicenseCodec.FormatInstallationCode(_installationId);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Кодът на инсталацията не може да бъде определен");
            _machineProblem = "Кодът на инсталацията не може да бъде определен: " + ex.Message;
        }
    }

    private void TrySave(LicenseStoreData data)
    {
        try
        {
            store.Save(data);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Състоянието на лиценза не може да бъде записано");
        }
    }

    private static string Normalize(string keyText)
    {
        var (payload, signature) = LicenseCodec.SplitKey(keyText);
        return LicenseCodec.FormatKey(payload, signature);
    }
}
