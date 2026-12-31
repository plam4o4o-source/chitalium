using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using Chitalium.App.Infrastructure;
using Chitalium.Core;
using Chitalium.Services;
using Chitalium.Updater;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace Chitalium.App.ViewModels;

// ---------------------------------------------------------------- Настройки

public partial class SettingsViewModel(IShell shell, ILogger<SettingsViewModel> log, SettingsService settings, IAppPaths paths, AppInfo app,
    Chitalium.Reports.LetterheadService letterhead, Chitalium.Reports.EmailSender mail,
    IOcrEngine ocr, AttachmentService attachments, BackgroundIndexer indexer, MemberCardService cards, MemberCardSync cardSync, IClock clock, AccessControlService access)
    : ViewModelBase(shell, log)
{
    // ------------------------------------------------------------ Електронна членска карта

    [ObservableProperty] private bool _cardEnabled;
    [ObservableProperty] private string _cardUrl = "";
    [ObservableProperty] private string _cardActivation = "";
    [ObservableProperty] private string _cardIban = "";
    [ObservableProperty] private string _cardHolder = "";
    [ObservableProperty] private string _cardBank = "";
    [ObservableProperty] private string _cardReason = "";
    [ObservableProperty] private string _cardStatus = "";
    [ObservableProperty] private bool _cardActivated;
    /// <summary>На сървъра има данни на членове – бутонът за изтриването им се вижда и при изключено изпращане.</summary>
    [ObservableProperty] private bool _cardOnServer;
    /// <summary>Ключът за качване от полето (празно – остава запазеният).</summary>
    public string CardKey { get; set; } = "";
    private string _storedCardKey = "";
    /// <summary>Изгледът изчиства полето за ключа (PasswordBox не се свързва с данни).</summary>
    public event Action? CardKeyCleared;
    private void ClearCardKey() { CardKey = ""; CardKeyCleared?.Invoke(); }

    private async Task LoadCardAsync()
    {
        var c = await cards.LoadSettingsAsync();
        CardEnabled = c.Enabled;
        CardUrl = c.Url;
        CardActivation = c.Activation;
        CardIban = c.Iban;
        CardHolder = c.Holder.Length > 0 ? c.Holder : OrgName;
        CardBank = c.Bank;
        CardReason = c.Reason;
        _storedCardKey = c.UploadKey;
        await LoadVerifiersAsync();
        var st = await cards.StatusAsync();
        CardActivated = st.Activation.IsValid;
        var parts = new List<string>
        {
            st.Activation.IsValid
                ? $"Активирана за „{st.Activation.Org}“ до {st.Activation.Expires:dd.MM.yyyy}."
                : "Не е активирана: " + st.Activation.Problem
        };
        if (st.Activation is { IsValid: true, Expires: { } exp } && exp.DayNumber - DateOnly.FromDateTime(clock.Today).DayNumber is var left
            && left <= ReminderService.MemberCardRenewDays)
            parts.Add($"Внимание: кодът изтича след {left} дни – направете нов с KeyGen (т. 7) и го въведете тук.");
        CardOnServer = st.HasServerData;
        if (!st.Enabled && st.HasServerData)
            parts.Add($"Автоматичното изпращане е изключено, но на сървъра има данни на {st.LastCount} членове" +
                      (st.LastSync is { } sent ? $" от {sent:dd.MM.yyyy HH:mm}" : "") + ". Премахват се с „Изключи и изтрий от сървъра“.");
        else if (!st.Enabled) parts.Add("Синхронизацията е изключена.");
        else if (st.LastError is { } err) parts.Add("Последен опит: " + err);
        else if (st.LastSync is { } last) parts.Add($"Последно изпращане: {last.ToLocalTime():dd.MM.yyyy HH:mm} ({st.LastCount} членове).");
        else parts.Add("Още не е изпращано.");
        if (st.PendingRemovals > 0)
            parts.Add($"Чакат изтриване от сървъра: {st.PendingRemovals}." + (st is { Enabled: false, LastError: { } why } ? " Последен опит: " + why : ""));
        if (_storedCardKey.Length > 0)
        {
            // Първите знаци от SHA-256 на ключа – за сравнение с „keySha256“ на сървъра, без да се показва ключът.
            var print = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(_storedCardKey)))[..8].ToLowerInvariant();
            parts.Add($"Отпечатък на ключа: {print}…");
        }
        if (_storedCardKey.Length == 0 && st.Enabled) parts.Add("Ключът за качване липсва (запазен е за друг потребител на Windows) – въведете го отново.");
        CardStatus = string.Join(" ", parts);
        _loadedCard = CardState;
    }

    private MemberCardSettings CardFromForm(bool? enabled = null) =>
        new(enabled ?? CardEnabled, CardUrl, CardKey.Length > 0 ? CardKey : _storedCardKey, CardActivation, CardIban, CardHolder, CardBank, CardReason);

    [RelayCommand]
    private async Task SaveCardAsync()
    {
        if (await RunAsync(() => cards.SaveSettingsAsync(CardFromForm()), "Настройките на електронната членска карта са запазени."))
        {
            ClearCardKey();
            if (CardEnabled) cardSync.Kick();
            await LoadCardAsync();
        }
    }

    [RelayCommand]
    private async Task SyncCardNowAsync()
    {
        MemberCardSyncResult? r = null;
        if (!await RunAsync(async () =>
            {
                await cards.SaveSettingsAsync(CardFromForm());
                r = await cards.SyncAsync(force: true);
            })) return;
        ClearCardKey();
        await LoadCardAsync();
        switch (r?.Outcome)
        {
            case MemberCardSyncOutcome.Sent:
                Shell.Toast($"Изпратени са {r.Members} членове.");
                break;
            case MemberCardSyncOutcome.Failed:
                Dialogs.Error(r.Message ?? "Изпращането е неуспешно.");
                break;
            case MemberCardSyncOutcome.NotConfigured:
                Dialogs.Warn("Включете синхронизацията и въведете кода за активация и ключа за качване.");
                break;
        }
    }

    [RelayCommand]
    private async Task DisableCardAsync()
    {
        if (!Dialogs.Confirm("Синхронизацията ще бъде изключена, а данните на членовете – изтрити от сървъра. " +
                             "Членовете няма да могат да отварят картата в приложението, докато не я включите отново.\n\nПродължаване?",
                "Изключване на електронната членска карта", true, "Изключи и изтрий")) return;
        MemberCardSyncResult? r = null;
        if (!await RunAsync(async () => r = await cards.DisableAndClearAsync())) return;
        await LoadCardAsync();
        if (r?.Outcome == MemberCardSyncOutcome.Failed)
            Dialogs.Error((r.Message ?? "") + "\n\nДанните още са на сървъра – опитайте отново, когато има връзка.");
        else Shell.Toast("Електронната членска карта е изключена.");
    }

    // ---- проверяващи (служители, които проверяват QR кода на членската карта)

    public ObservableCollection<MemberCardVerifier> Verifiers { get; } = [];
    [ObservableProperty] private string _newVerifierName = "";

    private async Task LoadVerifiersAsync()
    {
        var list = await cards.ListVerifiersAsync();
        Verifiers.Clear();
        foreach (var v in list) Verifiers.Add(v);
    }

    [RelayCommand]
    private async Task AddVerifierAsync()
    {
        (MemberCardVerifier Verifier, string Code)? added = null;
        if (!await RunAsync(async () => added = await cards.AddVerifierAsync(NewVerifierName)) || added is not { } r) return;
        NewVerifierName = "";
        await LoadVerifiersAsync();
        cardSync.Kick();
        var code = MemberCardCrypto.FormatVerifierCode(r.Code);
        var text = $"Код за проверка на {r.Verifier.Name}:\n\n{code}\n\n" +
                   "Кодът се показва само сега и не се пази в програмата. Служителят го въвежда в приложението „Читалище Яворец“ → " +
                   "„Проверка на членска карта“. Кодът важи, след като регистърът бъде изпратен към сървъра (до 15 минути).";
        if (Dialogs.Confirm(text, "Нов проверяващ", false, "Копирай кода", "Затвори"))
        {
            try
            {
                Clipboard.SetText(code);
                Shell.Toast("Кодът е копиран.");
            }
            catch (Exception ex)
            {
                Dialogs.Error("Копирането е неуспешно: " + ErrorMessage.Describe(ex));
            }
        }
    }

    [RelayCommand]
    private async Task RemoveVerifierAsync(MemberCardVerifier? v)
    {
        if (v is null) return;
        if (!Dialogs.Confirm($"{v.Name} няма да може да проверява членски карти. Устройствата, на които е влязъл, спират да проверяват " +
                             "след следващото изпращане на регистъра.\n\nПродължаване?", "Премахване на проверяващ", true, "Премахни")) return;
        if (!await RunAsync(() => cards.RemoveVerifierAsync(v.Id))) return;
        await LoadVerifiersAsync();
        cardSync.Kick();
        Shell.Toast("Проверяващият е премахнат.");
    }

    [ObservableProperty] private string _ocrStatus = "";

    [ObservableProperty] private bool _ocrRunning;
    [ObservableProperty] private bool _ocrPaused;

    private async Task LoadOcrStatusAsync()
    {
        var available = await Task.Run(() => ocr.IsAvailable); // първото зареждане на библиотеките отнема около секунда
        if (!available)
        {
            OcrStatus = "Не работи: " + ocr.Problem;
            return;
        }
        var pending = await attachments.PendingCountAsync();
        OcrRunning = indexer.IsRunning && !indexer.IsPaused && pending > 0;
        OcrPaused = indexer.IsPaused && pending > 0;
        OcrStatus = pending == 0
            ? "Работи (български). Всички файлове са обработени за търсене."
            : OcrPaused ? $"Спряна. Чакащи за обработка: {pending} файла." : $"Работи (български). Чакащи за обработка: {pending} файла.";
    }

    private void OnIndexerChanged() => System.Windows.Application.Current?.Dispatcher.BeginInvoke(async () =>
    {
        try
        {
            await LoadOcrStatusAsync();
        }
        catch (Exception ex)
        {
            Log.LogError(ex, "Състоянието на обработката не може да бъде прочетено");
        }
    });

    /// <summary>Спира фоновата обработка след текущата страница; недовършеният файл остава чакащ.</summary>
    [RelayCommand]
    private void PauseOcr() => indexer.Pause();

    [RelayCommand]
    private void ResumeOcr() => indexer.Resume();

    public override void OnNavigatedFrom() => indexer.Changed -= OnIndexerChanged;

    private string _loaded = "";
    private bool _loadingSecurity;

    public override string Title => "Настройки";
    public string DataFolder => paths.Root;
    public string Version => app.Version;

    [ObservableProperty] private string _orgName = "";
    [ObservableProperty] private string _orgAddress = "";
    [ObservableProperty] private string _orgCity = "";
    [ObservableProperty] private string _orgPhone = "";
    [ObservableProperty] private string _orgEmail = "";
    [ObservableProperty] private string _orgEik = "";
    [ObservableProperty] private string _orgHead = "";
    [ObservableProperty] private string _orgHeadTitle = "";
    [ObservableProperty] private bool _isDark;
    [ObservableProperty] private bool _requireLogin;
    [ObservableProperty] private AccentOption _accent = ThemeManager.Accent;
    [ObservableProperty] private Option<int> _textScale = TextScales[0];
    [ObservableProperty] private bool _reducedMotion = ThemeManager.ReducedMotion;
    private bool _loadingLook;

    public IReadOnlyList<AccentOption> Accents => ThemeManager.Accents;
    public static IReadOnlyList<Option<int>> TextScales { get; } =
        [new(100, "Нормален (100 %)"), new(115, "Едър (115 %)"), new(130, "Много едър (130 %)")];

    partial void OnAccentChanged(AccentOption value)
    {
        if (_loadingLook || value is null) return;
        ThemeManager.SetAccent(value.Key);
        _ = settings.SetAsync(SettingKeys.Accent, value.Key);
    }

    partial void OnTextScaleChanged(Option<int> value)
    {
        if (_loadingLook || value is null) return;
        ThemeManager.SetScale(value.Value);
        _ = settings.SetAsync(SettingKeys.TextScale, value.Value);
    }

    partial void OnReducedMotionChanged(bool value)
    {
        if (_loadingLook) return;
        ThemeManager.SaveReducedMotion(value);
        _ = settings.SetAsync(SettingKeys.ReducedMotion, value);
        Shell.Toast("Промяната на анимациите важи след рестартиране на програмата.");
    }

    private string State => string.Join('|', OrgName, OrgAddress, OrgCity, OrgPhone, OrgEmail, OrgEik, OrgHead, OrgHeadTitle);
    private string MailState => string.Join('|', MailHost, MailPort, MailSecurity.Value, MailUser, MailFrom, MailFromName, MailPassword);
    private string CardState => string.Join('|', CardEnabled, CardUrl, CardActivation, CardIban, CardHolder, CardBank, CardReason, CardKey);
    private string? _loadedMail, _loadedCard;

    public override bool HasUnsavedChanges => CanEdit && (State != _loaded
        || _loadedMail is not null && MailState != _loadedMail || _loadedCard is not null && CardState != _loadedCard);

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        var o = await OrganizationInfo.LoadAsync(settings);
        OrgName = o.Name;
        OrgAddress = o.Address;
        OrgCity = o.City;
        OrgPhone = o.Phone;
        OrgEmail = o.Email;
        OrgEik = o.Eik;
        OrgHead = o.Head;
        OrgHeadTitle = o.HeadTitle;
        _loaded = State;
        IsDark = ThemeManager.Current == ThemeManager.Dark;
        await LoadAccessAsync();
        _loadingLook = true;
        Accent = ThemeManager.Accent;
        TextScale = TextScales.MinBy(t => Math.Abs(t.Value - ThemeManager.Scale * 100)) ?? TextScales[0];
        ReducedMotion = ThemeManager.ReadReducedMotion();
        _loadingLook = false;
        RefreshLetterhead();
        await LoadMailAsync();
        await LoadCardAsync();
        indexer.Changed -= OnIndexerChanged; // „Помощник за настройка“ зарежда страницата повторно
        indexer.Changed += OnIndexerChanged;
        await LoadOcrStatusAsync();
    }

    [RelayCommand]
    private async Task OpenSetupWizardAsync()
    {
        if (Application.Current is App app) await app.ShowSetupWizardAsync();
        await OnNavigatedToAsync(null);
    }

    [RelayCommand]
    private void OpenDemo() => App.StartDemo();

    // ---------------------------------------------------------------- Имейл (SMTP)

    public static IReadOnlyList<Option<Chitalium.Reports.MailSecurity>> MailSecurities { get; } =
    [
        new(Chitalium.Reports.MailSecurity.Auto, "Автоматично според порта"),
        new(Chitalium.Reports.MailSecurity.StartTls, "STARTTLS (обикновено порт 587)"),
        new(Chitalium.Reports.MailSecurity.SslOnConnect, "SSL/TLS (обикновено порт 465)")
    ];

    [ObservableProperty] private string _mailHost = "";
    [ObservableProperty] private string _mailPort = "587";
    [ObservableProperty] private Option<Chitalium.Reports.MailSecurity> _mailSecurity = MailSecurities[0];
    [ObservableProperty] private string _mailUser = "";
    [ObservableProperty] private string _mailFrom = "";
    [ObservableProperty] private string _mailFromName = "";
    [ObservableProperty] private string _mailStatus = "";
    /// <summary>Нова парола от полето (празно = остава запазената).</summary>
    public string MailPassword { get; set; } = "";
    private string _storedMailPassword = "";
    /// <summary>Изгледът изчиства полето за паролата (PasswordBox не се свързва с данни).</summary>
    public event Action? MailPasswordCleared;
    private void ClearMailPassword() { MailPassword = ""; MailPasswordCleared?.Invoke(); }

    private async Task LoadMailAsync()
    {
        var m = await mail.LoadSettingsAsync();
        MailHost = m.Host;
        MailPort = m.Port.ToString(CultureInfo.InvariantCulture);
        MailSecurity = MailSecurities.FirstOrDefault(o => o.Value == m.Security) ?? MailSecurities[0];
        MailUser = m.User;
        MailFrom = m.FromAddress;
        MailFromName = m.FromName.Length > 0 ? m.FromName : OrgName;
        _storedMailPassword = m.Password;
        MailStatus = m.IsConfigured
            ? $"Настроено: документите се изпращат от {m.FromAddress}." + (m.Password.Length > 0 ? " Паролата е запазена шифрована." : "")
            : "Не е настроено. Попълнете данните от вашия доставчик на поща.";
        _loadedMail = MailState;
    }

    private Chitalium.Reports.MailSettings MailFromForm()
    {
        if (!int.TryParse(MailPort.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port))
            throw new ValidationException("Портът трябва да е число (обикновено 587 или 465).");
        return new(MailHost.Trim(), port, MailSecurity.Value, MailUser.Trim(), MailPassword.Length > 0 ? MailPassword : _storedMailPassword,
            MailFrom.Trim(), MailFromName.Trim());
    }

    [RelayCommand]
    private async Task SaveMailAsync()
    {
        if (await RunAsync(() => mail.SaveSettingsAsync(MailFromForm()), "Настройките на пощата са запазени."))
        {
            ClearMailPassword();
            await LoadMailAsync();
        }
    }

    [RelayCommand]
    private async Task TestMailAsync()
    {
        if (await RunAsync(() => mail.TestAsync(MailFromForm())))
            Dialogs.Info("Връзката със сървъра и паролата са наред.", "Проверка на пощата");
    }

    // ---------------------------------------------------------------- Вход

    partial void OnRequireLoginChanged(bool value)
    {
        if (_loadingSecurity) return;
        _ = SaveRequireLoginAsync(value);
    }

    private async Task SaveRequireLoginAsync(bool value)
    {
        if (!IsAdmin)
        {
            Revert(!value);
            return;
        }
        if (value)
        {
            // Паролата се задава сега: който е работил без нея, може да е забравил старата и сам да се заключи.
            var enabled = Application.Current is App app && Shell.User.User is { } user && app.EnableLogin(Views.AccessSetupMode.Enable, user.UserName);
            if (!enabled) Revert(false);
            await LoadAccessAsync();
            return;
        }
        if (!Dialogs.Confirm("Програмата ще стартира директно като администратор, без потребител и парола. Всеки, който има достъп до този компютър (профила в Windows), ще може да работи с всички данни, а историята няма да показва кой какво е направил.\n\nДа бъде ли включен еднопотребителският режим?",
                "Еднопотребителски режим", true, "Без парола"))
        {
            Revert(true);
            return;
        }
        if (await RunAsync(access.EnableSingleUserAsync, "Програмата ще стартира без вход."))
        {
            if (Shell is MainViewModel m) m.LoginRequired = false;
        }
        else Revert(true);
        await LoadAccessAsync();
    }

    public static IReadOnlyList<Option<int>> AutoLockOptions { get; } =
    [
        new(0, "Не се заключва"), new(5, "След 5 минути"), new(10, "След 10 минути"), new(15, "След 15 минути"),
        new(30, "След 30 минути"), new(60, "След 1 час"), new(120, "След 2 часа")
    ];

    [ObservableProperty] private Option<int> _autoLock = AutoLockOptions[3];
    [ObservableProperty] private string _recoveryStatus = "";

    private async Task LoadAccessAsync()
    {
        _loadingSecurity = true;
        RequireLogin = await access.GetModeAsync() == AccessMode.Password;
        var minutes = await access.GetAutoLockMinutesAsync();
        AutoLock = minutes == 0 ? AutoLockOptions[0] : AutoLockOptions.Skip(1).MinBy(o => Math.Abs(o.Value - minutes))!;
        RecoveryStatus = await access.HasRecoveryCodeAsync()
            ? "Създаден е код за възстановяване. Ако сте го изгубили, създайте нов – старият спира да важи."
            : "Няма код за възстановяване. Създайте и запишете код – без него забравена парола на единствения администратор не може да се смени.";
        _loadingSecurity = false;
    }

    partial void OnAutoLockChanged(Option<int> value)
    {
        if (_loadingSecurity || value is null) return;
        _ = SaveAutoLockAsync(value.Value);
    }

    private async Task SaveAutoLockAsync(int minutes)
    {
        if (!await RunAsync(() => access.SetAutoLockMinutesAsync(minutes), minutes == 0 ? "Автоматичното заключване е изключено." : "Автоматичното заключване е променено."))
            await LoadAccessAsync();
    }

    [RelayCommand]
    private async Task CreateRecoveryCodeAsync()
    {
        if (await access.HasRecoveryCodeAsync() &&
            !Dialogs.Confirm("Предишният код спира да важи веднага. Да бъде ли създаден нов?", "Код за възстановяване", yes: "Нов код")) return;
        string? code = null;
        if (!await RunAsync(async () => code = await access.CreateRecoveryCodeAsync())) return;
        var w = new Views.AccessSetupWindow(access, Dialogs, Views.AccessSetupMode.Enable) { Owner = Application.Current.MainWindow };
        w.ShowCode(code!);
        w.ShowDialog();
        await LoadAccessAsync();
    }

    private void Revert(bool value)
    {
        _loadingSecurity = true;
        RequireLogin = value;
        _loadingSecurity = false;
    }

    // ---------------------------------------------------------------- Бланка

    public bool HasLetterhead => letterhead.Exists;

    public string LetterheadStatus => letterhead.Modified is { } m
        ? $"Използва се вашата бланка (последна промяна {m:dd.MM.yyyy HH:mm})."
        : "Използва се вградената бланка (наименование и контакти на организацията). Заредете своя бланка от Word, за да добавите лого.";

    private void RefreshLetterhead()
    {
        OnPropertyChanged(nameof(HasLetterhead));
        OnPropertyChanged(nameof(LetterheadStatus));
    }

    [RelayCommand]
    private async Task ImportLetterheadAsync()
    {
        var file = Dialogs.OpenFile("Документ на Word (*.docx;*.dotx)|*.docx;*.dotx", "Изберете бланката");
        if (file is null) return;
        if (letterhead.Exists && !Dialogs.Confirm("Текущата бланка ще бъде заменена. Продължаване?", "Бланка", yes: "Замени")) return;
        await RunAsync(() => letterhead.ImportAsync(file), "Бланката е заредена.");
        RefreshLetterhead();
    }

    [RelayCommand]
    private async Task CreateLetterheadAsync()
    {
        if (letterhead.Exists && !Dialogs.Confirm("Текущата бланка ще бъде заменена с нова, създадена от данните на организацията. Продължаване?",
                "Бланка", danger: true, yes: "Замени")) return;
        if (await RunAsync(() => letterhead.CreateFromOrganizationAsync()))
        {
            RefreshLetterhead();
            Dialogs.Info("Бланката е създадена и ще се отвори в Word. Добавете логото си в горния колонтитул (Вмъкване → Картина), " +
                         "запишете файла и го затворете – промените се използват веднага.", "Бланка");
            Dialogs.OpenPath(letterhead.FilePath);
        }
    }

    [RelayCommand]
    private void EditLetterhead()
    {
        if (!letterhead.Exists) return;
        Dialogs.OpenPath(letterhead.FilePath);
    }

    [RelayCommand]
    private async Task RemoveLetterheadAsync()
    {
        if (!Dialogs.Confirm("Бланката ще бъде премахната и документите ще се създават с вградената бланка.", "Бланка", danger: true, yes: "Премахни")) return;
        await RunAsync(() => letterhead.RemoveAsync(), "Бланката е премахната.");
        RefreshLetterhead();
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (!IsAdmin)
        {
            Dialogs.Warn("Само администратор може да променя данните на организацията.");
            return;
        }
        if (string.IsNullOrWhiteSpace(OrgName))
        {
            Dialogs.Warn("Въведете наименование на организацията.");
            return;
        }
        await RunAsync(async () =>
        {
            await settings.SetAsync(SettingKeys.OrgName, OrgName.Trim());
            await settings.SetAsync(SettingKeys.OrgAddress, OrgAddress.Trim());
            await settings.SetAsync(SettingKeys.OrgCity, OrgCity.Trim());
            await settings.SetAsync(SettingKeys.OrgPhone, OrgPhone.Trim());
            await settings.SetAsync(SettingKeys.OrgEmail, OrgEmail.Trim());
            await settings.SetAsync(SettingKeys.OrgEik, OrgEik.Trim());
            await settings.SetAsync(SettingKeys.OrgHead, OrgHead.Trim());
            await settings.SetAsync(SettingKeys.OrgHeadTitle, OrgHeadTitle.Trim());
            _loaded = State;
            if (Shell is MainViewModel m) m.Organization = OrgName.Trim();
        }, "Данните на организацията са записани.");
    }

    partial void OnIsDarkChanged(bool value)
    {
        var theme = value ? ThemeManager.Dark : ThemeManager.Light;
        if (theme == ThemeManager.Current) return;
        if (Shell is MainViewModel m) m.ToggleThemeCommand.Execute(null);
    }

    [RelayCommand]
    private void OpenDataFolder() => Dialogs.OpenPath(paths.Root);

    [RelayCommand]
    private void OpenLogs() => Dialogs.OpenPath(paths.LogsDir);

    [RelayCommand]
    private void OpenLicense()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "LICENSE.txt");
        if (File.Exists(file)) Dialogs.OpenPath(file);
        else Dialogs.Warn("Файлът с лицензионното споразумение липсва в папката на програмата. Преинсталирайте програмата.");
    }

    [RelayCommand]
    private Task OpenUpdatesAsync() => Shell.NavigateAsync(typeof(UpdatesViewModel));

    [RelayCommand]
    private Task OpenBackupsAsync() => Shell.NavigateAsync(typeof(BackupViewModel));
}

// ---------------------------------------------------------------- Резервни копия

public partial class BackupViewModel(IShell shell, ILogger<BackupViewModel> log, BackupService backups, SettingsService settings, IAppPaths paths,
    BackupMirrorService mirror)
    : ViewModelBase(shell, log)
{
    public override string Title => "Резервни копия";
    public ObservableCollection<BackupInfo> Backups { get; } = [];
    public string BackupFolder => paths.BackupsDir;

    [ObservableProperty] private BackupInfo? _selected;
    [ObservableProperty] private bool _includeAttachments = true;
    [ObservableProperty] private bool _autoBackup = true;
    [ObservableProperty] private int _intervalDays = 1;
    [ObservableProperty] private int _keep = 30;
    [ObservableProperty] private string? _lastAuto;
    [ObservableProperty] private string? _integrity;
    [ObservableProperty] private bool _integrityOk = true;
    [ObservableProperty] private string _restoreTestStatus = "";
    [ObservableProperty] private bool _restoreTestOk = true;

    private async Task LoadRestoreTestAsync()
    {
        var t = await backups.LastRestoreTestAsync();
        RestoreTestOk = t?.Ok ?? true;
        RestoreTestStatus = t is null
            ? "Пробно възстановяване още не е правено. Програмата го прави автоматично веднъж месечно."
            : $"Последна проверка {t.TestedAt:dd.MM.yyyy HH:mm}. {t.Summary}";
    }

    /// <summary>Пробно възстановяване на избраното копие (текущите данни не се променят).</summary>
    [RelayCommand]
    private async Task TestRestoreAsync()
    {
        if (Selected is not { } b) return;
        RestoreTestResult? r = null;
        if (!await RunLongAsync("Пробно възстановяване", async (_, ct) => r = await backups.TestRestoreAsync(b.FilePath, ct)) || r is null) return;
        await LoadRestoreTestAsync();
        if (r.Ok) Dialogs.Info(r.Summary + "\n\nТекущите данни не са променяни.", "Пробно възстановяване");
        else Dialogs.Warn(r.Summary, "Пробно възстановяване");
    }

    // Копие извън компютъра
    [ObservableProperty] private string _mirrorFolder = "";
    [ObservableProperty] private int _mirrorKeep = 10;
    [ObservableProperty] private string _mirrorStatus = "";
    [ObservableProperty] private bool _mirrorOk;
    [ObservableProperty] private bool _mirrorConfigured;
    [ObservableProperty] private bool _mirrorEncrypted;
    [ObservableProperty] private string _mirrorProtection = "";
    public string? MirrorWarning => mirror.Warning(MirrorFolder);

    partial void OnMirrorFolderChanged(string value) => OnPropertyChanged(nameof(MirrorWarning));

    private async Task LoadMirrorAsync()
    {
        var st = await mirror.GetStatusAsync();
        MirrorFolder = st.Folder ?? "";
        MirrorKeep = await settings.GetIntAsync(SettingKeys.BackupMirrorKeep, 10);
        MirrorConfigured = st.Configured;
        MirrorEncrypted = st.Encrypted;
        MirrorProtection = st.Encrypted
            ? "Файловете там са криптирани с парола (AES-256)."
            : "Файловете там не са криптирани: който намери носителя, може да прочете личните данни на членовете.";
        MirrorOk = st.Configured && st.LastError is null && !st.Overdue;
        MirrorStatus = !st.Configured ? "Не е настроено. Резервните копия са само на този диск."
            : st.LastError is { } e ? e + (st.LastSuccess is { } l ? $" Последно успешно: {l:dd.MM.yyyy HH:mm}." : "")
            : st.LastSuccess is { } last ? $"Последно синхронизиране: {last:dd.MM.yyyy HH:mm}."
            : "Още не е синхронизирано.";
    }

    [RelayCommand]
    private void PickMirrorFolder()
    {
        if (Dialogs.PickFolder("Папка за копие извън компютъра (USB памет, външен диск, мрежова папка, OneDrive)") is { } f) MirrorFolder = f;
    }

    [RelayCommand]
    private async Task SaveMirrorAsync()
    {
        if (DemoBlocked()) return;
        if (!IsAdmin)
        {
            Dialogs.Warn("Само администратор може да променя настройките за резервни копия.");
            return;
        }
        if (MirrorWarning is { } w && !Dialogs.Confirm(w + "\n\nДа бъде ли запазена въпреки това?", "Копие извън компютъра")) return;
        if (await RunAsync(() => mirror.SetFolderAsync(MirrorFolder, MirrorKeep)))
        {
            if (!string.IsNullOrWhiteSpace(MirrorFolder)) await SyncMirrorAsync();
            else
            {
                Shell.Toast("Копието извън компютъра е изключено.");
                await LoadMirrorAsync();
            }
        }
    }

    [RelayCommand]
    private async Task SyncMirrorAsync()
    {
        if (DemoBlocked()) return;
        MirrorResult? r = null;
        await RunLongAsync("Копие извън компютъра", async (progress, ct) => r = await mirror.SyncAsync(ct, progress));
        if (r is { OldPassword: > 0 })
            Dialogs.Warn($"{r.OldPassword} файла на носителя остават с предишната парола, защото оригиналите им на този компютър липсват или са променени. " +
                         "Пазете и предишната парола и проверете файловете от „Проверка на базата“ и „Архив“.", "Копие извън компютъра");
        else if (r is not null)
            Shell.Toast(r.BackupsCopied + r.AttachmentsCopied == 0
                ? "Копието извън компютъра е актуално."
                : $"Копирани: {r.BackupsCopied} резервни копия и {r.AttachmentsCopied} прикачени файла.");
        await LoadMirrorAsync();
    }

    /// <summary>Включва криптирането на носителя или сменя паролата; после файловете се копират криптирани.</summary>
    [RelayCommand]
    private async Task SetMirrorPasswordAsync()
    {
        if (DemoBlocked()) return;
        var password = Dialogs.AskPassword(MirrorEncrypted ? "Нова парола за копието" : "Криптиране на копието",
            "Без тази парола копието не може да бъде отворено – нито на друг компютър, нито от нас. Запишете я и я пазете отделно от носителя. " +
            "На този компютър тя се помни защитена от Windows и не се иска при всяко копиране.", BackupService.ValidateArchivePassword);
        if (password is null || !await RunAsync(() => mirror.SetPasswordAsync(password))) return;
        await SyncMirrorAsync();
        await OfferPlainRemovalAsync();
    }

    [RelayCommand]
    private async Task RemoveMirrorPasswordAsync()
    {
        if (DemoBlocked()) return;
        if (!Dialogs.Confirm("Следващите копия ще са без парола и всеки, който намери носителя, ще може да ги прочете. Вече криптираните файлове остават криптирани – пазете паролата им.\n\nДа бъде ли изключено криптирането?",
                "Копие извън компютъра", danger: true, yes: "Изключи")) return;
        if (await RunAsync(() => mirror.SetPasswordAsync(null))) await SyncMirrorAsync();
    }

    /// <summary>Файловете отпреди паролата остават четими – предлага премахването им (всеки – само след проверка на криптирания).</summary>
    private async Task OfferPlainRemovalAsync()
    {
        IReadOnlyList<string> plain = [];
        if (!await RunAsync(async () => plain = await Task.Run(mirror.FindPlainAsync)) || plain.Count == 0) return;
        if (!Dialogs.Confirm($"На носителя има {plain.Count} некриптирани файла отпреди паролата. Докато са там, данните могат да бъдат прочетени.\n\n" +
                             "Всеки файл се изтрива само след като криптираното му копие бъде отворено и сравнено с него.\n\nДа бъдат ли премахнати от носителя?",
                "Некриптирани файлове", danger: true, yes: "Премахни")) return;
        (int Removed, int Kept) result = default;
        if (await RunLongAsync("Премахване на некриптираните файлове", async (_, ct) => result = await mirror.RemovePlainAsync(ct)))
            Shell.Toast($"Премахнати: {result.Removed}." + (result.Kept > 0 ? $" Останали (непроверени): {result.Kept}." : ""));
    }

    /// <summary>Пълно възстановяване от носителя – напр. на нов компютър: прикачените файлове и базата.</summary>
    [RelayCommand]
    private async Task RestoreFromMirrorAsync()
    {
        if (DemoBlocked() || Dialogs.PickFolder("Папката или дискът с копието на CHITALIUM") is not { } folder) return;
        MirrorContents? contents = null;
        if (!await RunAsync(async () => contents = await Task.Run(() => BackupMirrorService.Inspect(folder)))) return;
        if (contents is not { Backups.Count: > 0 })
        {
            Dialogs.Warn($"В избраната папка няма копие на CHITALIUM. Изберете диска или папката, в която е „{BackupMirrorService.FolderName}“.");
            return;
        }
        var backup = contents.Backups[0];
        string? password = null;
        if (backup.Encrypted && (password = Dialogs.AskPassword("Криптирано копие", "Въведете паролата, с която е криптирано копието.")) is null) return;
        if (!Dialogs.Confirm($"Ще бъде възстановено най-новото копие: {backup.Text}.\n\n" +
                             $"Прикачени файлове на носителя: {contents.Attachments}. Ще се върнат само липсващите тук – съществуващите не се презаписват.\n\n" +
                             "Базата данни се заменя при рестартирането на програмата. Преди това автоматично се прави копие на текущото състояние.\n\n" +
                             "По-старо копие може да се избере от „Възстанови от файл…“.\n\nПродължавате ли?", "Възстановяване от копие извън компютъра", true, "Възстанови")) return;
        var restored = 0;
        if (await RunLongAsync("Възстановяване от носителя", async (progress, ct) => restored = await mirror.RestoreAsync(contents, backup, password, progress, ct)))
            RestartForRestore($"Върнати са {restored} прикачени файла, а копието на базата е проверено.");
    }

    [RelayCommand]
    private void OpenMirrorFolder()
    {
        if (!string.IsNullOrWhiteSpace(MirrorFolder))
            Dialogs.OpenPath(Directory.Exists(Path.Combine(MirrorFolder, BackupMirrorService.FolderName)) ? Path.Combine(MirrorFolder, BackupMirrorService.FolderName) : MirrorFolder);
    }

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        await LoadMirrorAsync();
        AutoBackup = await settings.GetBoolAsync(SettingKeys.BackupAuto, true);
        IntervalDays = await settings.GetIntAsync(SettingKeys.BackupIntervalDays, 1);
        Keep = await settings.GetIntAsync(SettingKeys.BackupKeep, 30);
        LastAuto = (await settings.GetDateAsync(SettingKeys.BackupLastAuto))?.ToString("dd.MM.yyyy HH:mm") ?? "още не е правено";
        await LoadRestoreTestAsync();
        Load();
    }

    private void Load()
    {
        Backups.Clear();
        foreach (var b in backups.List()) Backups.Add(b);
    }

    [RelayCommand]
    private async Task CreateAsync()
    {
        BackupInfo? info = null;
        if (await RunLongAsync("Създаване на резервно копие", async (progress, ct) => info = await backups.CreateAsync(IncludeAttachments, progress, ct)))
        {
            Load();
            Shell.Toast($"Създадено е резервно копие ({info!.SizeText}).");
            if (MirrorConfigured) await SyncMirrorAsync();
        }
    }

    [RelayCommand]
    private async Task ExportAsync()
    {
        if (Selected is not { } b) return;
        var target = Dialogs.SaveFile(b.FileName, "ZIP архив|*.zip", "Копиране на резервното копие (напр. на USB памет)");
        if (target is null || string.Equals(Path.GetFullPath(target), Path.GetFullPath(b.FilePath), StringComparison.OrdinalIgnoreCase)) return;
        await RunLongAsync("Копиране на резервното копие", (_, ct) => backups.ExportAsync(b.FilePath, target, ct), "Копието е записано и проверено.");
    }

    [RelayCommand]
    private async Task ExportEncryptedAsync()
    {
        if (Selected is not { } b) return;
        var password = Dialogs.AskPassword("Криптирано резервно копие",
            "Копието ще може да се отвори само с тази парола – от „Възстанови от файл…“ на който и да е компютър с CHITALIUM. Подходящо е за изпращане, облак и USB памет.",
            BackupService.ValidateArchivePassword);
        if (password is null || Dialogs.SaveFile(b.FileName + EncryptedArchive.Extension, "Криптирано копие|*.enc", "Запис на криптирано копие") is not { } target) return;
        await RunLongAsync("Криптиране на резервното копие", (_, ct) => backups.ExportEncryptedAsync(b.FilePath, target, password, ct), "Криптираното копие е записано и проверено.");
    }

    [RelayCommand]
    private async Task RestoreAsync()
    {
        if (Selected is not { } b) return;
        await RestoreFromAsync(b.FilePath, b.Manifest.CreatedAt.ToString("dd.MM.yyyy HH:mm"), null);
    }

    [RelayCommand]
    private async Task RestoreFromFileAsync()
    {
        var file = Dialogs.OpenFile("Резервно копие на CHITALIUM|*.zip;*.zip.enc", "Избор на резервно копие");
        if (file is null) return;
        string? password = null;
        if (EncryptedArchive.IsEncrypted(file) && (password = Dialogs.AskPassword("Криптирано копие", "Въведете паролата, с която е криптирано копието.")) is null) return;
        BackupManifest m;
        BeginBusy();
        try
        {
            m = await Task.Run(() => backups.ReadManifestAsync(file, password));
        }
        catch (ArchiveDecryptionException ex)
        {
            Dialogs.Warn(ex.Message, "Криптирано копие");
            return;
        }
        catch (Exception ex)
        {
            Dialogs.Error("Файлът не е валидно резервно копие: " + ErrorMessage.Describe(ex));
            return;
        }
        finally
        {
            EndBusy();
        }
        await RestoreFromAsync(file, m.CreatedAt.ToString("dd.MM.yyyy HH:mm"), password);
    }

    /// <summary>В демонстрацията копие на USB или възстановяване биха засегнали истински носител/данни.</summary>
    private bool DemoBlocked()
    {
        if (!App.IsDemo) return false;
        Dialogs.Info("В демонстрацията възстановяването и копието извън компютъра са изключени, за да не се засегнат истинските ви данни и носители.");
        return true;
    }

    private async Task RestoreFromAsync(string file, string when, string? password)
    {
        if (DemoBlocked()) return;
        if (!Dialogs.Confirm($"Текущите данни ще бъдат заменени със състоянието от {when}.\n\n" +
                             "Копието се проверява сега, а самото възстановяване става при рестартирането на програмата, преди базата да бъде отворена. " +
                             "Преди това автоматично ще бъде направено копие на текущото състояние.\n\n" +
                             "Настройките на този компютър (обновяване, поща, копие извън компютъра) не се променят.\n\nПродължавате ли?",
                             "Възстановяване от резервно копие", true, "Възстанови")) return;
        if (await RunLongAsync("Проверка на копието", (_, _) => backups.ScheduleRestoreAsync(file, password), canCancel: false))
            RestartForRestore("Копието е проверено.");
    }

    private void RestartForRestore(string result)
    {
        Dialogs.Info(result + " Програмата ще се затвори и ще стартира отново, за да възстанови данните.");
        if (Environment.ProcessPath is { } exe) Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
        if (Application.Current.MainWindow is Views.MainWindow mw) mw.CloseWithoutPrompt();
        Application.Current.Shutdown();
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (Selected is not { } b) return;
        if (!Dialogs.Confirm($"Да бъде ли изтрито копието {b.FileName}?", "Изтриване", true, "Изтрий")) return;
        if (await RunAsync(() => backups.DeleteAsync(b.FilePath), "Копието е изтрито.")) Load();
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        if (!IsAdmin)
        {
            Dialogs.Warn("Само администратор може да променя настройките за резервни копия.");
            return;
        }
        await RunAsync(async () =>
        {
            await settings.SetAsync(SettingKeys.BackupAuto, AutoBackup);
            await settings.SetAsync(SettingKeys.BackupIntervalDays, Math.Clamp(IntervalDays, 1, 30));
            await settings.SetAsync(SettingKeys.BackupKeep, Math.Clamp(Keep, 3, 365));
        }, "Настройките са записани.");
    }

    [RelayCommand]
    private async Task CheckIntegrityAsync()
    {
        await RunAsync(async () =>
        {
            var r = await backups.CheckIntegrityAsync();
            IntegrityOk = r == "ok";
            Integrity = IntegrityOk ? "Базата данни е в изправност (PRAGMA integrity_check: ok)." : "Открити са проблеми в базата данни: " + r;
        });
    }

    [RelayCommand]
    private void OpenFolder() => Dialogs.OpenPath(paths.BackupsDir);
}

// ---------------------------------------------------------------- Обновявания

public partial class UpdatesViewModel : ViewModelBase
{
    private readonly UpdateManager _updates;
    private readonly MainViewModel _main;

    public UpdatesViewModel(IShell shell, ILogger<UpdatesViewModel> log, UpdateManager updates, MainViewModel main) : base(shell, log)
    {
        _updates = updates;
        _main = main;
        updates.Changed += OnUpdaterChanged;
    }

    public override string Title => "Обновяване на програмата";

    /// <summary>Услугата живее колкото програмата – без това всяко отваряне на страницата оставя по един изглед в паметта.</summary>
    public override void OnNavigatedFrom() => _updates.Changed -= OnUpdaterChanged;

    public ObservableCollection<UpdateHistoryEntry> History { get; } = [];
    public IReadOnlyList<Option<UpdateChannel>> ChannelOptions => Options.UpdateChannels;
    public IReadOnlyList<int> IntervalOptions { get; } = [1, 2, 3, 6, 12, 24];

    public string CurrentVersion => _updates.CurrentVersion.ToString();
    public bool IsInstalled => _updates.IsInstalled;
    public UpdateState State => _updates.State;
    public int Progress => _updates.Progress;
    public bool IsDownloading => State == UpdateState.Downloading;
    public bool IsChecking => State == UpdateState.Checking;
    public bool CanDownload => State == UpdateState.Available && _updates.Available?.CanInstall == true;
    public bool CanInstall => State == UpdateState.ReadyToInstall;
    public bool HasUpdate => _updates.Available is not null;
    public string? Error => _updates.LastError;
    public string StatusText => State switch
    {
        UpdateState.Checking => "Проверка за нова версия…",
        UpdateState.UpToDate => "Използвате най-новата версия.",
        UpdateState.Available => $"Налична е версия {_updates.Available?.Version}.",
        UpdateState.Downloading => $"Изтегляне… {Progress} %",
        UpdateState.ReadyToInstall => $"Версия {_updates.Available?.Version} е изтеглена и готова за инсталиране.",
        UpdateState.Installing => "Подготовка за инсталиране…",
        UpdateState.Error => "Проверката е неуспешна.",
        _ => "Не е правена проверка в тази сесия."
    };
    public string StatusTone => State switch
    {
        UpdateState.UpToDate => "green",
        UpdateState.Available or UpdateState.ReadyToInstall => "blue",
        UpdateState.Error => "red",
        _ => "gray"
    };

    [ObservableProperty] private string _latestVersion = "—";
    [ObservableProperty] private string _lastCheck = "—";
    [ObservableProperty] private UpdateChannel _channel;
    [ObservableProperty] private bool _autoCheck;
    [ObservableProperty] private int _intervalHours;
    [ObservableProperty] private bool _autoDownload;
    [ObservableProperty] private bool _autoInstall;
    [ObservableProperty] private string _owner = "";
    [ObservableProperty] private string _repo = "";
    [ObservableProperty] private string _token = "";
    [ObservableProperty] private bool _hasToken;

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        var s = await _updates.GetSettingsAsync();
        Channel = s.Channel;
        AutoCheck = s.AutoCheck;
        IntervalHours = s.IntervalHours;
        AutoDownload = s.AutoDownload;
        AutoInstall = s.AutoInstall;
        Owner = s.Owner;
        Repo = s.Repo;
        HasToken = s.AccessToken is not null;
        Token = "";
        await LoadInfoAsync();
    }

    private async Task LoadInfoAsync()
    {
        LatestVersion = _updates.Available?.Version.ToString() ?? await _updates.GetLastAvailableVersionAsync() ?? "—";
        LastCheck = (await _updates.GetLastCheckAsync())?.ToString("dd.MM.yyyy HH:mm") ?? "—";
        History.Clear();
        foreach (var h in await _updates.GetHistoryAsync()) History.Add(h);
    }

    private void OnUpdaterChanged() => Application.Current?.Dispatcher.BeginInvoke(() =>
    {
        if (_main.CurrentPage != this)
        {
            _updates.Changed -= OnUpdaterChanged;
            return;
        }
        foreach (var p in new[]
                 {
                     nameof(State), nameof(Progress), nameof(IsDownloading), nameof(IsChecking), nameof(CanDownload), nameof(CanInstall),
                     nameof(HasUpdate), nameof(Error), nameof(StatusText), nameof(StatusTone)
                 })
            OnPropertyChanged(p);
    });

    [RelayCommand]
    private async Task CheckAsync()
    {
        var r = await _updates.CheckAsync(manual: true);
        await LoadInfoAsync();
        if (!r.Success) Shell.Toast(r.Error ?? "Проверката е неуспешна.", ToastKind.Warning);
        else if (r.Release is null) Shell.Toast("Използвате най-новата версия.", ToastKind.Info);
        else _main.ShowUpdateCommand.Execute(null);
    }

    [RelayCommand]
    private async Task DownloadAsync()
    {
        if (await _updates.DownloadAsync()) Shell.Toast("Обновяването е изтеглено и проверено.");
        else if (_updates.LastError is { } e) Shell.Toast(e, ToastKind.Error);
        await LoadInfoAsync();
    }

    [RelayCommand]
    private void Install() => _main.ShowUpdateCommand.Execute(null);

    [RelayCommand]
    private async Task ViewChangesAsync()
    {
        var s = await _updates.GetSettingsAsync();
        Dialogs.OpenUrl(_updates.Available?.PageUrl ?? s.ReleasesUrl);
    }

    [RelayCommand]
    private void OpenChangelog()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "CHANGELOG.md");
        if (File.Exists(file)) Dialogs.OpenPath(file);
        else _ = ViewChangesAsync();
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (!IsAdmin)
        {
            Dialogs.Warn("Само администратор може да променя настройките за обновяване.");
            return;
        }
        if (string.IsNullOrWhiteSpace(Owner) || string.IsNullOrWhiteSpace(Repo))
        {
            Dialogs.Warn("Въведете собственик и име на хранилището в GitHub.");
            return;
        }
        await RunAsync(async () =>
        {
            var current = await _updates.GetSettingsAsync();
            await _updates.SaveSettingsAsync(current with
            {
                Channel = Channel, AutoCheck = AutoCheck, IntervalHours = IntervalHours, AutoDownload = AutoDownload, AutoInstall = AutoInstall,
                Owner = Owner.Trim(), Repo = Repo.Trim(),
                AccessToken = Token.Length > 0 ? Token.Trim() : current.AccessToken
            });
            Token = "";
            HasToken = (await _updates.GetSettingsAsync()).AccessToken is not null;
            _updates.StartPeriodicChecks(TimeSpan.FromSeconds(2));
        }, "Настройките за обновяване са записани.");
    }

    [RelayCommand]
    private async Task RemoveTokenAsync()
    {
        if (!IsAdmin) return;
        var current = await _updates.GetSettingsAsync();
        await _updates.SaveSettingsAsync(current with { AccessToken = null });
        HasToken = false;
        Shell.Toast("Токенът за достъп е премахнат.");
    }
}
