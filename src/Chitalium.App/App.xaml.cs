using System.Globalization;
using System.Net.Http;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;
using Chitalium.App.Infrastructure;
using Chitalium.App.ViewModels;
using Chitalium.App.Views;
using Chitalium.Core;
using Chitalium.Data;
using Chitalium.Reports;
using Chitalium.Services;
using Chitalium.Updater;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;

namespace Chitalium.App;

public partial class App : Application
{
    private ServiceProvider? _services;
    private Microsoft.Extensions.Logging.ILogger? _log;

    public static IServiceProvider Services => ((App)Current)._services ?? throw new InvalidOperationException("Услугите не са инициализирани.");

    /// <summary>Регистрира всички услуги. Използва се и от тестовете на интерфейса.</summary>
    public static ServiceProvider BuildServices(IAppPaths paths, Action<IServiceCollection>? configure = null)
    {
        var sc = new ServiceCollection();
        sc.AddLogging(b => b.AddSerilog(dispose: true).SetMinimumLevel(LogLevel.Information));
        sc.AddSingleton(paths);
        sc.AddSingleton<IClock, SystemClock>();
        sc.AddSingleton<CurrentUser>();
        sc.AddSingleton<ICurrentUser>(sp => sp.GetRequiredService<CurrentUser>());
        sc.AddSingleton<IDbFactory>(new DbFactory(paths.DatabaseFile));
        sc.AddSingleton<ISecretProtector, DpapiProtector>();
        sc.AddSingleton(new HttpClient { Timeout = TimeSpan.FromSeconds(30) });

        foreach (var t in new[]
                 {
                     typeof(AuditService), typeof(UserService), typeof(AccessControlService), typeof(SettingsService), typeof(DocumentService), typeof(AttachmentService),
                     typeof(ContactService), typeof(InventoryService), typeof(CashService), typeof(ProjectService), typeof(DonationService), typeof(HallService), typeof(VolunteerService), typeof(NsiReportService), typeof(MemberService), typeof(MeetingService), typeof(ActivityService), typeof(ChitalishteDocuments), typeof(ReceiptService), typeof(TaskService), typeof(ReminderService), typeof(CaseFileService),
                     typeof(DashboardService), typeof(BackupService), typeof(BackupMirrorService), typeof(DatabaseInitializer), typeof(DemoDataService), typeof(ReportService), typeof(DocumentGenerator), typeof(LetterheadService), typeof(CustomTemplateService), typeof(EmailImportService), typeof(EmailSender), typeof(DocumentStamper), typeof(ExternalDocumentService),
                     typeof(GitHubReleaseClient), typeof(UpdateManager), typeof(ToastHost), typeof(MemberCardService)
                 })
            sc.AddSingleton(t);
        sc.AddSingleton<IUpdateBackend, VelopackUpdateBackend>();
        sc.AddSingleton<IOcrEngine>(sp => new TesseractOcr(sp.GetRequiredService<ILogger<TesseractOcr>>()));
        sc.AddSingleton<ITextExtractor, TextExtractor>();
        sc.AddSingleton<BackgroundIndexer>();
        sc.AddSingleton<MemberCardSync>();
        sc.AddSingleton<SessionLock>();
        sc.AddTransient<SetupWizardViewModel>();
        sc.AddSingleton(new LicenseOptions(LicensingConfig.PublicKey));
        sc.AddSingleton<ILicenseStore, WindowsLicenseStore>();
        sc.AddSingleton<IMachineFingerprint, WindowsMachineFingerprint>();
        sc.AddSingleton<LicenseService>();
        sc.AddSingleton(sp => new AppInfo(sp.GetRequiredService<IUpdateBackend>().CurrentVersion.ToString()));

        sc.AddSingleton<IDialogService, DialogService>();
        sc.AddSingleton<MainViewModel>();
        sc.AddSingleton<IShell>(sp => sp.GetRequiredService<MainViewModel>());
        foreach (var vm in typeof(ViewModelBase).Assembly.GetTypes()
                     .Where(t => t.IsSubclassOf(typeof(ViewModelBase)) && !t.IsAbstract && t != typeof(MainViewModel)))
            sc.AddTransient(vm);
        configure?.Invoke(sc);
        return sc.BuildServiceProvider();
    }

    /// <summary>
    /// За тестовете на интерфейса: WPF поставя OnStartup в опашката още в конструктора на Application,
    /// затова тестовете изключват нормалното стартиране (вход, база в %LOCALAPPDATA%, фонови проверки).
    /// </summary>
    internal static bool SuppressStartup { get; set; }

    /// <summary>За тестовете на интерфейса – използва подадените услуги без OnStartup.</summary>
    internal void UseServices(ServiceProvider services) => _services = services;

    /// <summary>Демонстрационен режим: примерни данни в отделна временна папка, без фонови задачи и обновяване.</summary>
    public static bool IsDemo { get; private set; }
    public const string DemoArgument = "--demo";
    private static string? _demoDir;

    /// <summary>Стартира отделно копие на програмата с примерни данни.</summary>
    public static void StartDemo()
    {
        if (Environment.ProcessPath is { } exe)
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, DemoArgument) { UseShellExecute = false });
    }

    /// <summary>Отделна временна папка за демонстрацията; старите папки от предишни демонстрации се изтриват.</summary>
    private static string PrepareDemoDir()
    {
        foreach (var old in Directory.EnumerateDirectories(Path.GetTempPath(), "ChitaliumDemo-*"))
        {
            try { Directory.Delete(old, true); } catch { /* използва се от друга отворена демонстрация */ }
        }
        return Path.Combine(Path.GetTempPath(), $"ChitaliumDemo-{Environment.ProcessId}");
    }

    /// <summary>
    /// Изтрива оставените във временната папка страници за печат и копия (имена, адреси, телефони) по-стари от ден.
    /// Веднага след печат не може – браузърът още ги чете.
    /// </summary>
    private static void CleanTempFiles()
    {
        try
        {
            foreach (var item in new DirectoryInfo(Path.GetTempPath()).EnumerateFileSystemInfos("chitalium-*"))
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(item.Name, @"^chitalium-([a-z]+-)?[0-9a-f]{32}(\.\w+)?$")
                    || item.LastWriteTimeUtc > DateTime.UtcNow.AddDays(-1)) continue;
                try
                {
                    if (item is DirectoryInfo dir) dir.Delete(true);
                    else item.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* отворен е – следващия път */ }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* временната папка е недостъпна */ }
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (SuppressStartup) return;
        var culture = CultureInfo.GetCultureInfo("bg-BG");
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture = culture;
        Thread.CurrentThread.CurrentCulture = Thread.CurrentThread.CurrentUICulture = culture;
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement), new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(culture.IetfLanguageTag)));

        IsDemo = e.Args.Contains(DemoArgument);
        var dataDir = IsDemo ? _demoDir = PrepareDemoDir() : Environment.GetEnvironmentVariable("CHITALIUM_DATA");
        DataMigrationResult? migration = null;
        if (string.IsNullOrWhiteSpace(dataDir))
        {
            // До 1.3.0 данните бяха в инсталационната папка – премества ги, преди да бъдат отворени.
            try
            {
                migration = DataMigration.Run(AppPaths.LegacyRoot, AppPaths.DefaultRoot);
            }
            catch (Exception ex)
            {
                new DialogService().Error(ErrorMessage.Describe(ex), "Преместване на данните");
                Shutdown(1);
                return;
            }
        }
        var paths = string.IsNullOrWhiteSpace(dataDir) ? AppPaths.Default() : new AppPaths(dataDir);

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(Path.Combine(paths.LogsDir, "chitalium-.log"), rollingInterval: RollingInterval.Day, retainedFileCountLimit: 30)
            .CreateLogger();

        _services = BuildServices(paths);
        _log = _services.GetRequiredService<ILogger<App>>();
        ErrorMessage.Log = ex => _log.LogError(ex, "Грешка, показана на потребителя");
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, a) => _log.LogCritical(a.ExceptionObject as Exception, "Необработена грешка");
        TaskScheduler.UnobservedTaskException += (_, a) =>
        {
            _log.LogError(a.Exception, "Ненаблюдавана грешка във фонова задача");
            a.SetObserved();
        };

        _log.LogInformation("Стартиране на CHITALIUM {Version}", _services.GetRequiredService<AppInfo>().Version);
        if (migration is { Moved: true })
            _log.LogInformation("Данните са преместени от {Old} в {New}: {Items}", AppPaths.LegacyRoot, paths.Root, string.Join(", ", migration.Items));
        else if (migration?.Note is { } note)
            _log.LogWarning("{Note}", note);
        try
        {
            await StartAsync();
        }
        catch (Exception ex)
        {
            _log.LogCritical(ex, "Програмата не може да стартира");
            new DialogService().Error("Програмата не може да стартира:\n\n" + ErrorMessage.Describe(ex) + "\n\nПодробности има в дневника: " + paths.LogsDir);
            Shutdown(1);
        }
    }

    private async Task StartAsync()
    {
        var sp = _services!;
        var settings = sp.GetRequiredService<SettingsService>();
        var updates = sp.GetRequiredService<UpdateManager>();
        var dialogs = sp.GetRequiredService<IDialogService>();

        // 0. Заявено възстановяване от резервно копие – преди базата да бъде отворена от каквото и да е.
        RestoreOutcome? restored = null;
        if (!IsDemo) restored = await sp.GetRequiredService<BackupService>().ApplyScheduledRestoreAsync();

        // 1. База данни: миграции с резервно копие и автоматично възстановяване при неуспех.
        var rolledBack = false;
        try
        {
            if (!await OpenDatabaseAsync(sp, dialogs)) return;
        }
        catch (DatabaseUpgradeException ex) when (ex.Restored)
        {
            rolledBack = true;
            _log!.LogError(ex, "Неуспешна миграция – данните са възстановени");
        }

        ThemeManager.SetAccent(await settings.GetAsync(SettingKeys.Accent, ThemeManager.Accents[0].Key));
        ThemeManager.SetScale(await settings.GetIntAsync(SettingKeys.TextScale, 100));
        ThemeManager.Apply(await settings.GetAsync(SettingKeys.Theme, ThemeManager.Light));
        var license = sp.GetRequiredService<LicenseService>().Refresh();
        _log!.LogInformation("Лиценз: {State}", license.State);

        if (restored is { } r)
        {
            if (r.Ok)
            {
                await sp.GetRequiredService<AuditService>().LogAsync("Възстановяване от резервно копие", "Backup", null,
                    $"{r.Request.Source} (заявено от {r.Request.RequestedBy} на {r.Request.RequestedAt:dd.MM.yyyy HH:mm})", "Система");
                dialogs.Info(r.Message, "Възстановяване от резервно копие");
            }
            else
            {
                if (!r.Keep)
                    await sp.GetRequiredService<AuditService>().LogAsync("Неуспешно възстановяване от резервно копие", "Backup", null, r.Message, "Система");
                dialogs.Error(r.Message, "Възстановяване от резервно копие");
                if (r.Keep)
                {
                    Shutdown(3);
                    return;
                }
            }
        }

        // 2. Резултат от обновяване, подготвено при предишното изпълнение.
        var pending = await updates.CompletePendingAsync(rolledBack);
        if (rolledBack)
        {
            dialogs.Error("Новата версия не успя да обнови базата данни. Данните са възстановени от резервното копие, " +
                          "направено преди обновяването, и не са загубени.\n\nМоля, инсталирайте предишната версия от GitHub Releases " +
                          "или изчакайте коригирана версия. Подробности има в „Обновяване на програмата“.", "Обновяването е отменено");
            Shutdown(2);
            return;
        }

        if (IsDemo)
        {
            // Демонстрация: примерни данни, без обновяване, копия и други фонови задачи.
            // Примерните данни се въвеждат от името на администратора на временната база
            // и независимо от лиценза на компютъра (демонстрацията не пипа истинските данни).
            var demoUser = sp.GetRequiredService<CurrentUser>();
            demoUser.LicenseAllowsEditing = true;
            // Временната база е само с примерни данни – изрично без парола.
            await settings.SetAsync(SettingKeys.RequireLogin, false);
            demoUser.User = await sp.GetRequiredService<UserService>().AutoLoginAsync()
                            ?? throw new InvalidOperationException("Временната база няма администратор.");
            await sp.GetRequiredService<DemoDataService>().SeedAsync();
            await ShowLoginAsync();
            return;
        }

        // 3. Вход.
        if (!await ShowLoginAsync()) return;

        if (pending is { Status: UpdateHistoryStatus.Installed })
            sp.GetRequiredService<ToastHost>().Show($"CHITALIUM е обновен до версия {pending.ToVersion}.", ToastKind.Success);
        else if (pending is { Status: UpdateHistoryStatus.Failed })
            dialogs.Warn(pending.Message ?? "Обновяването не беше приложено.", "Обновяване");
        ShowLicenseNotice(license);

        // 4. Фонови задачи: автоматично резервно копие и проверка за обновявания.
        _ = Task.Run(async () =>
        {
            try
            {
                await sp.GetRequiredService<BackupService>().RunAutoBackupIfDueAsync();
            }
            catch (Exception ex)
            {
                _log!.LogError(ex, "Автоматичното резервно копие е неуспешно");
                sp.GetRequiredService<ToastHost>().Show("Автоматичното резервно копие е неуспешно: " + ErrorMessage.Describe(ex), ToastKind.Warning);
            }

            // Веднъж месечно: пробно възстановяване на най-новото копие (без да се променят текущите данни).
            try
            {
                if (await sp.GetRequiredService<BackupService>().RunRestoreTestIfDueAsync() is { } test)
                    sp.GetRequiredService<ToastHost>().Show("Пробно възстановяване: " + test.Summary, test.Ok ? ToastKind.Success : ToastKind.Warning);
            }
            catch (Exception ex)
            {
                _log!.LogError(ex, "Пробното възстановяване е неуспешно");
                sp.GetRequiredService<ToastHost>().Show("Пробното възстановяване на резервното копие е неуспешно: " + ErrorMessage.Describe(ex), ToastKind.Warning);
            }

            // Копие извън компютъра: синхронизира се при всяко стартиране (ако носителят е включен).
            var mirror = sp.GetRequiredService<BackupMirrorService>();
            try
            {
                await mirror.SyncAsync();
            }
            catch (MirrorUnavailableException)
            {
                var status = await mirror.GetStatusAsync();
                if (status.Overdue)
                    sp.GetRequiredService<ToastHost>().Show(status.LastSuccess is { } last
                        ? $"Копието извън компютъра не е обновявано от {status.DaysSinceSuccess} дни (последно {last:dd.MM.yyyy}). Включете USB паметта или проверете папката в „Резервни копия“."
                        : "Копието извън компютъра още не е създадено. Включете USB паметта или проверете папката в „Резервни копия“.", ToastKind.Warning);
            }
            catch (Exception ex)
            {
                _log!.LogError(ex, "Копието извън компютъра е неуспешно");
            }

            // Търсене по съдържание: по-старите файлове и снимките/сканираните PDF, които чакат разпознаване на текст.
            try
            {
                var settings = sp.GetRequiredService<SettingsService>();
                var files = sp.GetRequiredService<AttachmentService>();
                if (!await settings.GetBoolAsync(SettingKeys.OcrQueued, false) && files.CanOcr)
                {
                    var queued = await files.QueueForOcrAsync();
                    await settings.SetAsync(SettingKeys.OcrQueued, true);
                    if (queued > 0) _log!.LogInformation("За разпознаване на текст: {Count} файла", queued);
                }
            }
            catch (Exception ex)
            {
                _log!.LogError(ex, "Подготовката за разпознаване на текст е неуспешна");
            }
            CleanTempFiles();
            sp.GetRequiredService<BackgroundIndexer>().Kick();
        });
        updates.StartPeriodicChecks();
        StartPeriodicBackups(sp);
        sp.GetRequiredService<MemberCardSync>().Start();

        // 5. Помощник при първо стартиране – последен, за да не задържа фоновите задачи, докато е отворен.
        await ShowSetupWizardIfNeededAsync();
        sp.GetRequiredService<SessionLock>().Start();
        await AskForPasswordIfPendingAsync();
    }

    /// <summary>
    /// Отваря базата. Ако е повредена или липсва: първо се пробва поправка на индексите (без загуба на записи), после
    /// потребителят избира копие. Повредените файлове винаги се запазват. false – избран е изход.
    /// </summary>
    private async Task<bool> OpenDatabaseAsync(IServiceProvider sp, IDialogService dialogs)
    {
        var init = sp.GetRequiredService<DatabaseInitializer>();
        var backups = sp.GetRequiredService<BackupService>();
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await init.InitializeAsync();
                return true;
            }
            catch (DatabaseDamagedException ex)
            {
                if (attempt == 0 && !ex.Missing && await Task.Run(backups.TryRepairIndexesAsync) is { } kept)
                {
                    dialogs.Info("При проверката беше открита повреда в индексите на базата данни. Те са изградени наново, а записите са цели.\n\n" +
                                 $"Файловете отпреди поправката са запазени в:\n{kept}\n\nПовредите обикновено идват от токов удар или остаряващ диск – направете резервно копие на друг носител.", "Базата данни е поправена");
                    continue;
                }
                var w = new DatabaseRecoveryWindow(backups, dialogs, ex.Missing);
                w.ShowDialog();
                _log!.LogWarning("Избор при повредена база: {Choice}; предишните файлове: {Kept}", w.Choice, w.KeptFolder);
                switch (w.Choice)
                {
                    case RecoveryChoice.Restored when attempt < 3:
                        continue;
                    case RecoveryChoice.Continue:
                        await init.InitializeAsync(acceptDamaged: true);
                        return true;
                    default:
                        Shutdown(4);
                        return false;
                }
            }
        }
    }

    /// <summary>
    /// Програмата е работила без парола от по-стара версия: пита се дали да се включи входът. Нищо не се променя,
    /// докато администраторът не избере; „По-късно“ пита отново при следващото стартиране.
    /// </summary>
    private async Task AskForPasswordIfPendingAsync()
    {
        var sp = _services!;
        var access = sp.GetRequiredService<AccessControlService>();
        if (sp.GetRequiredService<ICurrentUser>() is not { IsAdmin: true, User: { } user } || !await access.IsChoicePendingAsync()) return;
        EnableLogin(AccessSetupMode.Choice, user.UserName);
    }

    /// <summary>Прозорецът за задаване на парола; при успех входът и заключването важат веднага.</summary>
    public bool EnableLogin(AccessSetupMode mode, string userName)
    {
        var sp = _services!;
        var w = new AccessSetupWindow(sp.GetRequiredService<AccessControlService>(), sp.GetRequiredService<IDialogService>(), mode, userName) { Owner = MainWindow };
        w.ShowDialog();
        if (!w.PasswordSet) return false;
        var main = sp.GetRequiredService<MainViewModel>();
        main.LoginRequired = true;
        main.Toast("Входът с парола е включен.");
        return true;
    }

    /// <summary>Напомняне за лиценза след вход: в последната седмица на пробния период и след изтичането му.</summary>
    private void ShowLicenseNotice(LicenseStatus status)
    {
        var sp = _services!;
        switch (status.State)
        {
            case LicenseState.Trial when status.TrialDaysLeft <= 7:
                sp.GetRequiredService<ToastHost>().Show($"{status.Title}. Въведете лицензионен ключ от „Система → Лиценз“.", ToastKind.Warning);
                break;
            case LicenseState.TrialExpired or LicenseState.LicenseExpired:
                sp.GetRequiredService<IDialogService>().Warn(status.Description + (status.Problem is { } p ? "\n\n" + p : "") +
                                                             "\n\nОтворете „Система → Лиценз“, за да въведете ключ.", status.Title);
                break;
        }
    }

    /// <summary>
    /// Вход и основен прозорец. По подразбиране се иска потребител и парола; при нова инсталация първо се задава
    /// паролата на администратора. Без парола се влиза само ако еднопотребителският режим е избран изрично.
    /// </summary>
    public async Task<bool> ShowLoginAsync()
    {
        var sp = _services!;
        var users = sp.GetRequiredService<UserService>();
        var access = sp.GetRequiredService<AccessControlService>();
        var dialogs = sp.GetRequiredService<IDialogService>();
        if (await access.IsFirstRunAsync())
        {
            var setup = new AccessSetupWindow(access, dialogs, AccessSetupMode.FirstRun);
            LogStartupTime(setup);
            setup.ShowDialog();
            // Паролата може вече да е записана, макар прозорецът да е затворен от екрана с кода – тогава се продължава към входа.
            if (!setup.PasswordSet && !setup.SingleUserChosen)
            {
                Shutdown();
                return false;
            }
        }
        var user = await users.AutoLoginAsync(); // null, освен в изрично избран еднопотребителски режим
        sp.GetRequiredService<MainViewModel>().LoginRequired = user is null;

        if (user is null)
        {
            var login = new LoginWindow(users, access, dialogs, sp.GetRequiredService<AppInfo>());
            LogStartupTime(login);
            if (login.ShowDialog() != true || login.User is null)
            {
                Shutdown();
                return false;
            }
            user = login.User;
        }

        sp.GetRequiredService<CurrentUser>().User = user;
        if (sp.GetRequiredService<MainViewModel>().LoginRequired && user.MustChangePassword)
        {
            var change = new ChangePasswordWindow(users, user, forced: true);
            if (change.ShowDialog() != true)
            {
                Shutdown();
                return false;
            }
        }

        var main = new MainWindow(sp.GetRequiredService<MainViewModel>());
        MainWindow = main;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        LogStartupTime(main);
        main.Show();
        return true;
    }

    private bool _startupLogged;

    /// <summary>Записва в дневника колко време минава от стартирането до първия видим прозорец.</summary>
    private void LogStartupTime(Window window)
    {
        if (_startupLogged) return;
        _startupLogged = true;
        window.ContentRendered += (_, _) =>
        {
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            _log?.LogInformation("Първият прозорец е видим {Ms:F0} ms след стартирането", (DateTime.Now - process.StartTime).TotalMilliseconds);
        };
    }

    private PeriodicTimer? _backupTimer;

    /// <summary>
    /// Програмата често стои отворена с дни. Затова на всеки два часа се проверява дали е време за
    /// автоматично копие (по зададения интервал) и копието извън компютъра се допълва.
    /// </summary>
    private void StartPeriodicBackups(IServiceProvider sp)
    {
        _backupTimer = new PeriodicTimer(TimeSpan.FromHours(2));
        var timer = _backupTimer;
        _ = Task.Run(async () =>
        {
            while (await timer.WaitForNextTickAsync())
            {
                try
                {
                    await sp.GetRequiredService<BackupService>().RunAutoBackupIfDueAsync();
                    await sp.GetRequiredService<BackupMirrorService>().SyncAsync();
                }
                catch (MirrorUnavailableException)
                {
                    // носителят не е включен – напомнянето се показва при стартиране
                }
                catch (Exception ex)
                {
                    _log?.LogError(ex, "Периодичното резервно копие е неуспешно");
                }
            }
        });
    }

    /// <summary>
    /// Помощник при първо стартиране – само за нова инсталация. При обновяване от по-стара версия
    /// (вече има данни на читалището или документи) се отбелязва като преминат, без да се показва.
    /// </summary>
    private async Task ShowSetupWizardIfNeededAsync()
    {
        var sp = _services!;
        var settings = sp.GetRequiredService<SettingsService>();
        if (await settings.GetBoolAsync(SettingKeys.SetupDone, false)) return;
        var hasOrg = await settings.GetAsync(SettingKeys.OrgName) is { Length: > 0 };
        bool hasDocs;
        await using (var db = sp.GetRequiredService<IDbFactory>().Create())
            hasDocs = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.AnyAsync(db.Documents);
        if (hasOrg || hasDocs)
        {
            await settings.SetAsync(SettingKeys.SetupDone, true);
            return;
        }
        if (!sp.GetRequiredService<ICurrentUser>().IsAdmin) return;
        await ShowSetupWizardAsync();
    }

    /// <summary>Показва помощника за настройка (и от Настройки).</summary>
    public async Task ShowSetupWizardAsync()
    {
        var sp = _services!;
        var vm = sp.GetRequiredService<SetupWizardViewModel>();
        await vm.LoadAsync();
        var w = new SetupWizardWindow(vm) { Owner = MainWindow };
        if (w.ShowDialog() == true)
        {
            var main = sp.GetRequiredService<MainViewModel>();
            main.Organization = (await OrganizationInfo.LoadAsync(sp.GetRequiredService<SettingsService>())).Name;
            main.Toast("Настройката е завършена.");
        }
    }

    /// <summary>Изход от профила и показване на прозореца за вход.</summary>
    public void Logout()
    {
        var sp = _services!;
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var old = MainWindow;
        _ = sp.GetRequiredService<AuditService>().LogAsync("Изход от системата");
        sp.GetRequiredService<CurrentUser>().User = null;
        if (old is MainWindow mw) mw.CloseWithoutPrompt();
        _ = ShowLoginAsync();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _log?.LogError(e.Exception, "Грешка в интерфейса");
        e.Handled = true;
        new DialogService().Error("Възникна неочаквана грешка. Работата ви е запазена до последното записване.\n\n" + ErrorMessage.Describe(e.Exception));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _services?.GetService<UpdateManager>()?.StopPeriodicChecks();
        _services?.GetService<SessionLock>()?.Stop();
        _backupTimer?.Dispose();
        _services?.Dispose();
        Log.CloseAndFlush();
        if (_demoDir is not null)
        {
            try
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                Directory.Delete(_demoDir, true);
            }
            catch
            {
                // Изтрива се при следващата демонстрация.
            }
        }
        base.OnExit(e);
    }
}
