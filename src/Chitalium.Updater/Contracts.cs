using Chitalium.Core;
using Chitalium.Services;

namespace Chitalium.Updater;

public record UpdateSettings
{
    public const string DefaultOwner = "plam4o4o-source";
    /// <summary>Публично хранилище само с версиите (без изходния код) – клиентите обновяват без токен.</summary>
    public const string DefaultRepo = "chitalium-releases";

    public string Owner { get; init; } = DefaultOwner;
    public string Repo { get; init; } = DefaultRepo;
    public UpdateChannel Channel { get; init; } = UpdateChannel.Stable;
    public bool AutoCheck { get; init; } = true;
    public int IntervalHours { get; init; } = 6;
    public bool AutoDownload { get; init; }
    public bool AutoInstall { get; init; }
    /// <summary>Незадължителен токен само за четене – нужен единствено ако хранилището с версиите е частно.</summary>
    public string? AccessToken { get; init; }

    public string RepoUrl => $"https://github.com/{Owner}/{Repo}";
    public string ReleasesUrl => RepoUrl + "/releases";

    public static async Task<UpdateSettings> LoadAsync(SettingsService s, ISecretProtector protector)
    {
        var all = await s.GetAllAsync("update.");
        string? G(string k) => all.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;
        var token = G(SettingKeys.UpdateToken) is { } t ? protector.Unprotect(t) : null;
        return new UpdateSettings
        {
            Owner = G(SettingKeys.UpdateOwner) ?? DefaultOwner,
            Repo = G(SettingKeys.UpdateRepo) ?? DefaultRepo,
            Channel = Enum.TryParse<UpdateChannel>(G(SettingKeys.UpdateChannel), out var c) ? c : UpdateChannel.Stable,
            AutoCheck = !bool.TryParse(G(SettingKeys.UpdateAutoCheck), out var ac) || ac,
            IntervalHours = int.TryParse(G(SettingKeys.UpdateIntervalHours), out var h) ? Math.Clamp(h, 1, 168) : 6,
            AutoDownload = bool.TryParse(G(SettingKeys.UpdateAutoDownload), out var ad) && ad,
            AutoInstall = bool.TryParse(G(SettingKeys.UpdateAutoInstall), out var ai) && ai,
            AccessToken = string.IsNullOrWhiteSpace(token) ? null : token
        };
    }

    public async Task SaveAsync(SettingsService s, ISecretProtector protector)
    {
        await s.SetAsync(SettingKeys.UpdateOwner, Owner.Trim());
        await s.SetAsync(SettingKeys.UpdateRepo, Repo.Trim());
        await s.SetAsync(SettingKeys.UpdateChannel, Channel.ToString());
        await s.SetAsync(SettingKeys.UpdateAutoCheck, AutoCheck);
        await s.SetAsync(SettingKeys.UpdateIntervalHours, Math.Clamp(IntervalHours, 1, 168));
        await s.SetAsync(SettingKeys.UpdateAutoDownload, AutoDownload);
        await s.SetAsync(SettingKeys.UpdateAutoInstall, AutoInstall);
        await s.SetAsync(SettingKeys.UpdateToken, string.IsNullOrWhiteSpace(AccessToken) ? null : protector.Protect(AccessToken.Trim()));
    }
}

/// <summary>Публикувана версия, открита в GitHub Releases.</summary>
public record ReleaseInfo(SemVersion Version, UpdateChannel Channel)
{
    public DateTime? PublishedAt { get; init; }
    public string? Notes { get; init; }
    public long? Size { get; init; }
    public string? PageUrl { get; init; }
    /// <summary>false, когато програмата не е инсталирана чрез инсталатора и може само да покаже известие.</summary>
    public bool CanInstall { get; init; } = true;
    /// <summary>Вътрешен обект на механизма за обновяване (Velopack UpdateInfo).</summary>
    public object? Native { get; init; }

    public string SizeText => Size is { } s and > 0 ? $"{s / 1024.0 / 1024.0:F1} MB" : "—";
}

/// <summary>Механизъм за обновяване. Реалната реализация е Velopack; в тестовете се подменя.</summary>
public interface IUpdateBackend
{
    /// <summary>Дали програмата е инсталирана чрез инсталатора и може да се обновява на място.</summary>
    bool IsInstalled { get; }
    SemVersion CurrentVersion { get; }

    /// <summary>Връща последната публикувана версия в канала или null, ако няма публикации.</summary>
    Task<ReleaseInfo?> GetLatestAsync(UpdateSettings settings, UpdateChannel channel, CancellationToken ct);

    /// <summary>Изтегля пакета. Хвърля изключение при мрежова грешка или несъвпадаща контролна сума.</summary>
    Task DownloadAsync(UpdateSettings settings, ReleaseInfo release, IProgress<int> progress, CancellationToken ct);

    /// <summary>Повторна проверка на целостта (и на подписа, ако има) на изтегления пакет.</summary>
    Task VerifyAsync(UpdateSettings settings, ReleaseInfo release, CancellationToken ct);

    /// <summary>Подготвя прилагането на обновяването след затваряне на програмата и последващо рестартиране.</summary>
    void ApplyOnExitAndRestart(UpdateSettings settings, ReleaseInfo release);
}

public enum UpdateState { Idle, Checking, UpToDate, Available, Downloading, ReadyToInstall, Installing, Error }

public record UpdateCheckResult(bool Success, ReleaseInfo? Release, string? Error)
{
    public bool HasUpdate => Release is not null;
}

public class UpdateIntegrityException(string message) : Exception(message);
