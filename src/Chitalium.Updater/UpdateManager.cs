using System.Net.Sockets;
using Chitalium.Core;
using Chitalium.Data;
using Chitalium.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Chitalium.Updater;

/// <summary>
/// Управлява целия процес на обновяване: проверка, изтегляне, защита на базата данни,
/// прилагане и отчитане на резултата след рестартиране.
/// </summary>
public class UpdateManager(IUpdateBackend backend, SettingsService settings, ISecretProtector protector, BackupService backups,
    IDbFactory dbFactory, IClock clock, ILogger<UpdateManager> log)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource? _periodicCts;

    /// <summary>Паузи между повторните опити при временна мрежова грешка.</summary>
    public TimeSpan[] RetryDelays { get; set; } = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60)];

    public UpdateState State { get; private set; } = UpdateState.Idle;
    public ReleaseInfo? Available { get; private set; }
    public int Progress { get; private set; }
    private readonly Lock _progressLock = new();
    public string? LastError { get; private set; }
    public SemVersion CurrentVersion => backend.CurrentVersion;
    public bool IsInstalled => backend.IsInstalled;

    /// <summary>Възниква при всяка промяна на състоянието (може да е от фонова нишка).</summary>
    public event Action? Changed;

    /// <summary>Възниква, когато автоматична проверка открие нова версия.</summary>
    public event Action<ReleaseInfo>? UpdateFound;

    public Task<UpdateSettings> GetSettingsAsync() => UpdateSettings.LoadAsync(settings, protector);

    public Task SaveSettingsAsync(UpdateSettings s) => s.SaveAsync(settings, protector);

    public Task<DateTime?> GetLastCheckAsync() => settings.GetDateAsync(SettingKeys.UpdateLastCheck);

    public Task<string?> GetLastAvailableVersionAsync() => settings.GetAsync(SettingKeys.UpdateLastAvailable);

    /// <summary>Проверява за нова версия. Не хвърля изключение при липса на интернет.</summary>
    public async Task<UpdateCheckResult> CheckAsync(bool manual, CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct))
            return new UpdateCheckResult(false, Available, "В момента се изпълнява друга операция по обновяване.");
        try
        {
            if (State is UpdateState.Downloading or UpdateState.Installing)
                return new UpdateCheckResult(true, Available, null);

            var previous = State;
            SetState(UpdateState.Checking);
            var s = await GetSettingsAsync();
            try
            {
                var latest = await WithRetryAsync(() => FindLatestAsync(s, ct), manual ? 1 : 2, ct);
                await settings.SetAsync(SettingKeys.UpdateLastCheck, clock.Now);
                await settings.SetAsync(SettingKeys.UpdateLastAvailable, latest?.Version.ToString());

                // Никога не се предлага версия, която не е по-нова от инсталираната.
                if (latest is null || latest.Version <= backend.CurrentVersion)
                {
                    Available = null;
                    LastError = null;
                    SetState(UpdateState.UpToDate);
                    return new UpdateCheckResult(true, null, null);
                }

                var isNew = Available?.Version != latest.Version;
                Available = latest;
                LastError = null;
                SetState(previous == UpdateState.ReadyToInstall && !isNew ? UpdateState.ReadyToInstall : UpdateState.Available);
                if (isNew)
                    await AddHistoryAsync(UpdateHistoryStatus.Checked, latest.Version.ToString(), s.Channel, "Открита е нова версия.");
                return new UpdateCheckResult(true, latest, null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogWarning(ex, "Проверката за обновяване е неуспешна");
                LastError = Describe(ex);
                // Вече изтеглената версия остава готова за инсталиране и без интернет.
                SetState(Available is null ? UpdateState.Error : previous == UpdateState.ReadyToInstall ? UpdateState.ReadyToInstall : UpdateState.Available);
                return new UpdateCheckResult(false, Available, LastError);
            }
            catch (OperationCanceledException)
            {
                SetState(previous);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// В стабилния канал се гледат само стабилните версии. В тестовия канал се гледат и двата,
    /// за да получи потребителят и стабилна версия, ако тя е по-нова от последната тестова.
    /// </summary>
    private async Task<ReleaseInfo?> FindLatestAsync(UpdateSettings s, CancellationToken ct)
    {
        var best = await backend.GetLatestAsync(s, UpdateChannel.Stable, ct);
        if (best is { Version.IsPrerelease: true }) best = null;
        if (s.Channel == UpdateChannel.Beta)
        {
            var beta = await backend.GetLatestAsync(s, UpdateChannel.Beta, ct);
            if (beta is not null && (best is null || beta.Version > best.Version)) best = beta;
        }
        return best;
    }

    /// <summary>Изтегля наличната версия във фонов режим с повторни опити при временни мрежови грешки.</summary>
    public async Task<bool> DownloadAsync(CancellationToken ct = default)
    {
        var release = Available;
        if (release is null || !release.CanInstall) return false;
        if (State == UpdateState.ReadyToInstall) return true;
        await _gate.WaitAsync(ct);
        UpdateSettings s;
        try
        {
            s = await GetSettingsAsync();
        }
        catch
        {
            _gate.Release(); // иначе обновяването остава заключено до рестарт
            throw;
        }
        try
        {
            Progress = 0;
            SetState(UpdateState.Downloading);
            // Progress<T> съобщава със закъснение и без ред: остаряла стойност не бива да върне лентата назад или да смени готовото 100 %.
            var progress = new Progress<int>(p =>
            {
                lock (_progressLock)
                {
                    if (State != UpdateState.Downloading || p <= Progress) return;
                    Progress = p;
                }
                Changed?.Invoke();
            });
            await WithRetryAsync(async () =>
            {
                await backend.DownloadAsync(s, release, progress, ct);
                return true;
            }, RetryDelays.Length, ct);
            await backend.VerifyAsync(s, release, ct);
            lock (_progressLock) Progress = 100;
            LastError = null;
            SetState(UpdateState.ReadyToInstall);
            await AddHistoryAsync(UpdateHistoryStatus.Downloaded, release.Version.ToString(), release.Channel, "Пакетът е изтеглен и проверен.");
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SetState(UpdateState.Available);
            return false;
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Изтеглянето на обновяването е неуспешно");
            LastError = Describe(ex);
            SetState(UpdateState.Available);
            await AddHistoryAsync(UpdateHistoryStatus.Failed, release.Version.ToString(), release.Channel, "Изтегляне: " + LastError);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Защитава данните и подготвя инсталирането. След успешно връщане приложението трябва да се затвори –
    /// обновяването се прилага след изхода и програмата се стартира отново.
    /// </summary>
    /// <param name="canCloseSafely">Проверка от интерфейса дали няма незаписана работа.</param>
    public async Task<(bool Ok, string? Error)> PrepareInstallAsync(Func<Task<bool>> canCloseSafely)
    {
        var release = Available;
        if (release is null || State != UpdateState.ReadyToInstall) return (false, "Няма изтеглено обновяване.");
        if (!await canCloseSafely()) return (false, "Има незавършена работа. Запишете я и опитайте отново.");

        await _gate.WaitAsync();
        UpdateSettings s;
        try
        {
            s = await GetSettingsAsync();
        }
        catch
        {
            _gate.Release(); // иначе обновяването остава заключено до рестарт
            throw;
        }
        var packageOk = false;
        try
        {
            SetState(UpdateState.Installing);

            // Между изтеглянето и инсталирането може да са минали дни – пакетът се проверява отново непосредствено преди прилагане.
            await backend.VerifyAsync(s, release, CancellationToken.None);
            packageOk = true;

            var integrity = await backups.CheckIntegrityAsync();
            if (integrity != "ok")
                throw new UpdateIntegrityException("Базата данни не преминава проверката за цялост. Обновяването е спряно, за да не се влоши състоянието ѝ: " + integrity);

            var backup = await backups.CreateInternalAsync(BackupReasons.PreUpdate, false);

            await settings.SetAsync(SettingKeys.UpdatePendingVersion, release.Version.ToString());
            await settings.SetAsync(SettingKeys.UpdatePendingFrom, backend.CurrentVersion.ToString());
            await settings.SetAsync(SettingKeys.UpdatePendingBackup, backup.FilePath);

            backend.ApplyOnExitAndRestart(s, release);
            return (true, null);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Подготовката за инсталиране е неуспешна");
            await ClearPendingAsync();
            LastError = Describe(ex);
            SetState(ex is UpdateIntegrityException && !packageOk ? UpdateState.Available : UpdateState.ReadyToInstall); // отхвърленият пакет е изтрит и се тегли наново
            await AddHistoryAsync(UpdateHistoryStatus.Failed, release.Version.ToString(), release.Channel, "Инсталиране: " + LastError);
            return (false, LastError);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Извиква се при стартиране: отчита дали подготвеното обновяване е приложено и записва резултата в историята.
    /// </summary>
    /// <param name="databaseRolledBack">true, ако миграцията след обновяването е била неуспешна и базата е възстановена от копие.</param>
    public async Task<UpdateHistoryEntry?> CompletePendingAsync(bool databaseRolledBack = false)
    {
        var pending = await settings.GetAsync(SettingKeys.UpdatePendingVersion);
        if (string.IsNullOrEmpty(pending)) return null;
        var from = await settings.GetAsync(SettingKeys.UpdatePendingFrom) ?? "";
        var channel = (await GetSettingsAsync()).Channel;
        var current = backend.CurrentVersion.ToString();
        await ClearPendingAsync();

        if (databaseRolledBack)
            return await AddHistoryAsync(UpdateHistoryStatus.RolledBack, pending, channel,
                "Миграцията на базата данни е неуспешна. Данните са възстановени от копието преди обновяването.", from);
        if (SemVersion.TryParse(pending, out var target) && target == backend.CurrentVersion)
            return await AddHistoryAsync(UpdateHistoryStatus.Installed, pending, channel, "Обновяването е инсталирано успешно.", from);
        return await AddHistoryAsync(UpdateHistoryStatus.Failed, pending, channel,
            $"Обновяването не беше приложено. Програмата продължава да работи с версия {current}; данните не са засегнати.", from);
    }

    /// <summary>Пътят до резервното копие, направено преди чакащото обновяване (ако има такова).</summary>
    public Task<string?> GetPendingBackupAsync() => settings.GetAsync(SettingKeys.UpdatePendingBackup);

    private async Task ClearPendingAsync()
    {
        await settings.SetAsync(SettingKeys.UpdatePendingVersion, null);
        await settings.SetAsync(SettingKeys.UpdatePendingFrom, null);
        await settings.SetAsync(SettingKeys.UpdatePendingBackup, null);
    }

    public async Task<List<UpdateHistoryEntry>> GetHistoryAsync(int take = 200)
    {
        await using var db = dbFactory.Create();
        return await db.UpdateHistory.AsNoTracking().OrderByDescending(h => h.Id).Take(take).ToListAsync();
    }

    private async Task<UpdateHistoryEntry> AddHistoryAsync(UpdateHistoryStatus status, string? toVersion, UpdateChannel channel, string message, string? from = null)
    {
        var entry = new UpdateHistoryEntry
        {
            Timestamp = clock.Now,
            FromVersion = from ?? backend.CurrentVersion.ToString(),
            ToVersion = toVersion,
            Channel = channel,
            Status = status,
            Message = message
        };
        await using var db = dbFactory.Create();
        db.UpdateHistory.Add(entry);
        await db.SaveChangesAsync();
        return entry;
    }

    /// <summary>Стартира проверка при стартиране и периодични проверки според настройките.</summary>
    public void StartPeriodicChecks(TimeSpan? initialDelay = null)
    {
        StopPeriodicChecks();
        var cts = _periodicCts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(initialDelay ?? TimeSpan.FromSeconds(5), cts.Token);
                while (!cts.IsCancellationRequested)
                {
                    var s = await GetSettingsAsync();
                    if (s.AutoCheck) await RunAutomaticCycleAsync(s, cts.Token);
                    await Task.Delay(TimeSpan.FromHours(Math.Clamp(s.IntervalHours, 1, 168)), cts.Token);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Периодичната проверка за обновявания спря неочаквано");
            }
        });
    }

    public void StopPeriodicChecks()
    {
        _periodicCts?.Cancel();
        _periodicCts = null;
    }

    /// <summary>Една автоматична проверка: при нова версия известява и при включена настройка я изтегля.</summary>
    public async Task RunAutomaticCycleAsync(UpdateSettings s, CancellationToken ct = default)
    {
        var before = Available?.Version;
        var result = await CheckAsync(false, ct);
        if (result.Release is not { } release) return;
        if (s.AutoDownload && release.CanInstall && State == UpdateState.Available)
            await DownloadAsync(ct);
        if (before != release.Version || State == UpdateState.ReadyToInstall)
            UpdateFound?.Invoke(release);
    }

    private async Task<T> WithRetryAsync<T>(Func<Task<T>> action, int retries, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await action();
            }
            catch (Exception ex) when (IsTransient(ex) && attempt < retries && attempt < RetryDelays.Length && !ct.IsCancellationRequested)
            {
                log.LogInformation("Временна мрежова грешка ({Message}); нов опит след {Delay}", ex.Message, RetryDelays[attempt]);
                await Task.Delay(RetryDelays[attempt], ct);
            }
        }
    }

    /// <summary>Временни са мрежовите грешки; грешка в контролната сума или подписа не е.</summary>
    public static bool IsTransient(Exception ex) => ex switch
    {
        UpdateIntegrityException => false,
        _ when IsDiskFull(ex) => false,
        HttpRequestException h => h.StatusCode is null || (int)h.StatusCode >= 500 || (int)h.StatusCode is 408 or 429,
        SocketException or IOException or TimeoutException => true,
        TaskCanceledException => true, // изтекло време за HTTP заявка
        AggregateException a => a.InnerExceptions.All(IsTransient),
        _ => ex.InnerException is { } inner && IsTransient(inner)
    };

    private static bool IsDiskFull(Exception? ex) => ex is not null && (ErrorMessage.IsDiskFull(ex) || IsDiskFull(ex.InnerException));

    private static string Describe(Exception ex) => ex switch
    {
        UpdateIntegrityException => ex.Message,
        _ when IsDiskFull(ex) => "Няма достатъчно свободно място за новата версия. Освободете място на диска и опитайте отново.",
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound } =>
            "Не са намерени публикувани версии. Проверете собственика и името на хранилището. Ако хранилището е частно, е нужен токен за достъп.",
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden } =>
            "Достъпът до GitHub е отказан. Проверете токена за достъп или опитайте по-късно.",
        _ when IsTransient(ex) => "Няма връзка със сървъра за обновяване. Проверете интернет връзката – програмата ще опита отново по-късно.",
        _ => ErrorMessage.Describe(ex)
    };

    private void SetState(UpdateState state)
    {
        State = state;
        Changed?.Invoke();
    }
}
