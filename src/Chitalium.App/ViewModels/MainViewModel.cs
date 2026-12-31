using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using Chitalium.App.Infrastructure;
using Chitalium.App.Views;
using Chitalium.Core;
using Chitalium.Services;
using Chitalium.Updater;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Chitalium.App.ViewModels;

public partial class NavItem(string title, string icon, Type viewModel, object? parameter = null, string? section = null) : ObservableObject
{
    public string Title { get; } = title;
    public string Icon { get; } = icon;
    public Type ViewModel { get; } = viewModel;
    public object? Parameter { get; } = parameter;
    public string? Section { get; } = section;
    public bool HasSection => Section is not null;

    [ObservableProperty] private bool _isSelected;

    /// <summary>Препраща състоянието към бутона в менюто (след отказана навигация бутонът може да е останал натиснат).</summary>
    public void Resync() => OnPropertyChanged(nameof(IsSelected));
}

public partial class MainViewModel : ObservableObject, IShell
{
    private readonly IServiceProvider _sp;
    private readonly ILogger<MainViewModel> _log;
    private readonly DashboardService _dashboard;
    private readonly SettingsService _settings;
    private readonly DispatcherTimer _searchTimer;
    private bool _updateWindowOpen;

    public MainViewModel(IServiceProvider sp, IDialogService dialogs, ICurrentUser user, ToastHost toasts, UpdateManager updates,
        DashboardService dashboard, SettingsService settings, AppInfo appInfo, LicenseService license, ILogger<MainViewModel> log)
    {
        License = license;
        _sp = sp;
        _log = log;
        _dashboard = dashboard;
        _settings = settings;
        Dialogs = dialogs;
        User = user;
        Toasts = toasts;
        Updates = updates;
        Version = appInfo.Version;

        NavItems =
        [
            new("Начално табло", Icons.Home, typeof(DashboardViewModel)),
            new("Входяща кореспонденция", Icons.Mail, typeof(RegisterViewModel), DocumentDirection.Incoming, "ДЕЛОВОДСТВО"),
            new("Изходяща кореспонденция", Icons.Send, typeof(RegisterViewModel), DocumentDirection.Outgoing),
            new("Обратни разписки", Icons.Package, typeof(ReceiptsViewModel)),
            new("Контакти", Icons.People, typeof(ContactsViewModel)),
            new("Документи по шаблон", Icons.Document, typeof(GeneratorViewModel)),
            new("Електронен архив", Icons.Library, typeof(ArchiveViewModel)),
            new("Членове и членски внос", Icons.Members, typeof(MembersViewModel), null, "ЧИТАЛИЩЕ"),
            new("Събрания и решения", Icons.Meetings, typeof(MeetingsViewModel)),
            new("Дейности и прояви", Icons.Activities, typeof(ActivitiesViewModel)),
            new("Зали и наеми", Icons.Hall, typeof(HallsViewModel)),
            new("Доброволен труд", Icons.Volunteer, typeof(VolunteersViewModel)),
            new("Касова книга", Icons.Money, typeof(CashBookViewModel), null, "ФИНАНСИ"),
            new("Проекти", Icons.Project, typeof(ProjectsViewModel)),
            new("Дарения", Icons.Gift, typeof(DonationsViewModel)),
            new("Срокове и напомняния", Icons.Calendar, typeof(DeadlinesViewModel), null, "ОРГАНИЗАЦИЯ"),
            new("Резолюции и задачи", Icons.CheckList, typeof(TasksViewModel)),
            new("Номенклатура на делата", Icons.List, typeof(NomenclatureViewModel)),
            new("Инвентарна книга", Icons.Bank, typeof(InventoryViewModel)),
            new("Справки и отчети", Icons.Report, typeof(ReportsViewModel)),
            new("Отчет към НСИ", Icons.Nsi, typeof(NsiReportViewModel)),
            new("Резервни копия", Icons.SaveCopy, typeof(BackupViewModel), null, "СИСТЕМА"),
            new("Обновявания", Icons.Sync, typeof(UpdatesViewModel)),
            new("Настройки", Icons.Settings, typeof(SettingsViewModel)),
            new("Потребители и права", Icons.Shield, typeof(UsersViewModel)),
            new("Лиценз", Icons.Key, typeof(LicenseViewModel)),
        ];
        _usersItem = NavItems.First(n => n.ViewModel == typeof(UsersViewModel));
        _usersIndex = NavItems.IndexOf(_usersItem);

        _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _searchTimer.Tick += async (_, _) =>
        {
            _searchTimer.Stop();
            await RunSearchAsync();
        };

        License.Changed += _ => Application.Current?.Dispatcher.BeginInvoke(RefreshLicense);
        Updates.Changed += () => Application.Current?.Dispatcher.BeginInvoke(() => OnPropertyChanged(nameof(UpdateBadge)));
        Updates.UpdateFound += r => Application.Current?.Dispatcher.BeginInvoke(() => ShowUpdateWindow(r));
    }

    public IDialogService Dialogs { get; }
    public LongOperation Operation { get; } = new();
    public ICurrentUser User { get; }
    public ToastHost Toasts { get; }
    public UpdateManager Updates { get; }
    public string Version { get; }
    public ObservableCollection<NavItem> NavItems { get; }
    public ObservableCollection<SearchHit> SearchResults { get; } = [];

    [ObservableProperty] private ViewModelBase? _currentPage;
    [ObservableProperty] private string _organization = "";

    /// <summary>Демонстрационен режим (Chitalium.exe --demo): примерни данни в отделна временна папка.</summary>
    public bool IsDemo => App.IsDemo;
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private bool _isSearchOpen;
    [ObservableProperty] private bool _isUserMenuOpen;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ThemeIcon))]
    private bool _isDark;

    /// <summary>Слънце в тъмната тема (към светла), луна в светлата.</summary>
    public string ThemeIcon => IsDark ? "\uE706" : "\uE708";

    public string UserName => User.User?.FullName ?? "";
    public string UserRole => User.Role.Text();
    public string UserInitials => string.Concat((User.User?.FullName ?? "?").Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(s => char.ToUpper(s[0])));
    public LicenseService License { get; }

    /// <summary>Надпис в страничната лента, когато програмата не е активирана.</summary>
    public string? LicenseBadge => License.Status.State switch
    {
        LicenseState.Activated => null,
        LicenseState.Trial => $"Пробен период: {License.Status.TrialDaysLeft} {(License.Status.TrialDaysLeft == 1 ? "ден" : "дни")}",
        _ => "Само за преглед – въведете ключ",
    };

    public bool LicenseBadgeWarning => License.Status.State is not (LicenseState.Activated or LicenseState.Trial);

    public void RefreshLicense()
    {
        OnPropertyChanged(nameof(LicenseBadge));
        OnPropertyChanged(nameof(LicenseBadgeWarning));
    }

    [RelayCommand]
    private Task OpenLicenseAsync() => NavigateAsync(typeof(LicenseViewModel));

    public string? UpdateBadge => Updates.Available is { } a ? $"Нова версия {a.Version}" : null;

    private readonly NavItem _usersItem;
    private readonly int _usersIndex;

    /// <summary>
    /// „Потребители и права“ се вижда само от администратор. Проверява се при всяко отваряне на главния прозорец,
    /// защото моделът се създава преди входа и остава същият след смяна на потребителя.
    /// </summary>
    private void ApplyUserRights()
    {
        var shown = NavItems.Contains(_usersItem);
        if (User.IsAdmin && !shown) NavItems.Insert(Math.Min(_usersIndex, NavItems.Count), _usersItem);
        else if (!User.IsAdmin && shown) NavItems.Remove(_usersItem);
    }

    public async Task InitializeAsync()
    {
        ApplyUserRights();
        Organization = (await OrganizationInfo.LoadAsync(_settings)).Name;
        IsDark = ThemeManager.Current == ThemeManager.Dark;
        await GoAsync(NavItems[0]);
    }

    public Task NavigateAsync(Type viewModel, object? parameter = null)
    {
        var item = NavItems.FirstOrDefault(n => n.ViewModel == viewModel && (n.Parameter is null || Equals(n.Parameter, parameter) ||
                                                                             parameter is DocumentNavigation dn && Equals(n.Parameter, dn.Direction)));
        return NavigateCoreAsync(viewModel, parameter, item);
    }

    [RelayCommand]
    private Task GoAsync(NavItem item) => NavigateCoreAsync(item.ViewModel, item.Parameter, item);

    private async Task NavigateCoreAsync(Type viewModel, object? parameter, NavItem? item)
    {
        if (CurrentPage is { HasUnsavedChanges: true } &&
            !Dialogs.Confirm("Имате незаписани промени. Да бъдат ли отхвърлени?", "Незаписани промени", danger: true, yes: "Отхвърли"))
        {
            foreach (var n in NavItems)
            {
                n.IsSelected = n.ViewModel == CurrentPage.GetType() && SameParameter(n, CurrentPage);
                n.Resync();
            }
            return;
        }

        foreach (var n in NavItems) n.IsSelected = n == item;
        License.Refresh(); // напр. изтекъл пробен период при работеща програма
        RefreshLicense();
        var vm = (ViewModelBase)_sp.GetRequiredService(viewModel);
        CurrentPage?.OnNavigatedFrom();
        CurrentPage = vm;
        try
        {
            await vm.OnNavigatedToAsync(parameter);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Грешка при отваряне на {View}", viewModel.Name);
            Dialogs.Error(ErrorMessage.Describe(ex));
        }
    }

    private static bool SameParameter(NavItem n, ViewModelBase page) =>
        page is not RegisterViewModel r || Equals(n.Parameter, r.Direction);

    public void Toast(string message, ToastKind kind = ToastKind.Success) => Toasts.Show(message, kind);

    /// <summary>Дали програмата може да се затвори без загуба на данни (за обновяването).</summary>
    public bool CanCloseSafely() => CurrentPage is not { HasUnsavedChanges: true } && CurrentPage is not { IsBusy: true };

    partial void OnSearchTextChanged(string value)
    {
        _searchTimer.Stop();
        if (string.IsNullOrWhiteSpace(value))
        {
            SearchResults.Clear();
            IsSearchOpen = false;
            return;
        }
        _searchTimer.Start();
    }

    private async Task RunSearchAsync()
    {
        try
        {
            var text = SearchText;
            var hits = await _dashboard.SearchAsync(text);
            if (text != SearchText || string.IsNullOrWhiteSpace(text)) return; // текстът вече е друг – резултатът е остарял
            SearchResults.Clear();
            foreach (var h in hits) SearchResults.Add(h);
            IsSearchOpen = true;
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Грешка при търсене");
        }
    }

    /// <summary>Enter в полето за търсене отваря първия резултат.</summary>
    public void OpenFirstHit()
    {
        if (IsSearchOpen && SearchResults.Count > 0) OpenSearchHitCommand.Execute(SearchResults[0]);
    }

    [RelayCommand]
    private async Task OpenSearchHitAsync(SearchHit? hit)
    {
        if (hit is null) return;
        IsSearchOpen = false;
        SearchText = "";
        switch (hit.Kind)
        {
            case "Контакт":
                await NavigateAsync(typeof(ContactsViewModel), hit.RefId);
                break;
            case "Задача":
                await NavigateAsync(typeof(TasksViewModel), hit.RefId);
                break;
            case "Архив":
                await NavigateAsync(typeof(ArchiveViewModel), hit.RefId);
                break;
            default:
                await NavigateAsync(typeof(RegisterViewModel), new DocumentNavigation(hit.Direction ?? DocumentDirection.Incoming, hit.RefId));
                break;
        }
    }

    /// <summary>Командите в „Бързи команди“ (Ctrl+K): всички раздели и честите действия.</summary>
    public IReadOnlyList<PaletteItem> BuildPaletteCommands()
    {
        var list = new List<PaletteItem>
        {
            new("Нов входящ документ", "Регистрира входяща кореспонденция", Icons.Mail,
                () => NavigateAsync(typeof(RegisterViewModel), new DocumentNavigation(DocumentDirection.Incoming, 0, true)), "регистрирай входящо писмо"),
            new("Нов изходящ документ", "Регистрира изходяща кореспонденция", Icons.Send,
                () => NavigateAsync(typeof(RegisterViewModel), new DocumentNavigation(DocumentDirection.Outgoing, 0, true)), "регистрирай изходящо писмо"),
        };
        list.AddRange(NavItems.Select(n => new PaletteItem(n.Title, "Отвори раздела", n.Icon, () => GoAsync(n))));
        list.Add(new(IsDark ? "Светла тема" : "Тъмна тема", "Смяна на темата", Icons.Settings, ToggleThemeAsync, "тема тъмна светла dark"));
        if (LoginRequired) list.Add(new("Заключи програмата", "Ctrl+L – продължава се с паролата на вписания потребител", "\uE72E", () =>
        {
            Lock();
            return Task.CompletedTask;
        }, "заключване парола"));
        list.Add(new("Обновявания", "Отваря „Обновявания“ – проверка за нова версия", Icons.Sync, () => NavigateAsync(typeof(UpdatesViewModel)), "версия update"));
        return list;
    }

    [RelayCommand]
    private void OpenPalette()
    {
        if (Application.Current.MainWindow is not MainWindow main) return;
        var vm = new CommandPaletteViewModel(BuildPaletteCommands(), async q => await _dashboard.SearchAsync(q, 5), h => OpenSearchHitAsync(h));
        new CommandPaletteWindow(vm) { Owner = main }.ShowDialog();
    }

    [RelayCommand]
    private async Task ToggleThemeAsync()
    {
        IsUserMenuOpen = false;
        var theme = ThemeManager.Current == ThemeManager.Dark ? ThemeManager.Light : ThemeManager.Dark;
        ThemeChanging?.Invoke();
        ThemeManager.Apply(theme);
        IsDark = theme == ThemeManager.Dark;
        ThemeChanged?.Invoke();
        await _settings.SetAsync(SettingKeys.Theme, theme);
    }

    public event Action? ThemeChanged;

    /// <summary>Непосредствено преди смяната – прозорецът запазва картината си за плавен преход.</summary>
    public event Action? ThemeChanging;

    [RelayCommand]
    private void ChangePassword()
    {
        IsUserMenuOpen = false;
        if (User.User is null) return;
        var w = new ChangePasswordWindow(_sp.GetRequiredService<UserService>(), User.User, forced: false) { Owner = Application.Current.MainWindow };
        if (w.ShowDialog() == true) Toast("Паролата е сменена.");
    }

    /// <summary>Входът с парола е включен – тогава има смисъл от „Изход от профила“ и „Смяна на паролата“.</summary>
    [ObservableProperty] private bool _loginRequired = true;

    /// <summary>Заключва програмата веднага (Ctrl+L) – отворената страница остава, но не се вижда.</summary>
    [RelayCommand]
    private void Lock()
    {
        IsUserMenuOpen = false;
        if (LoginRequired) _sp.GetRequiredService<SessionLock>().Lock(afterInactivity: false);
    }

    [RelayCommand]
    private void Logout()
    {
        IsUserMenuOpen = false;
        if (ConfirmLeave()) LogoutNow();
    }

    /// <summary>Пита само ако има незаписани промени.</summary>
    public bool ConfirmLeave() => CurrentPage is not { HasUnsavedChanges: true } ||
        Dialogs.Confirm("Има незаписани промени. Да бъдат ли отхвърлени и да се влезе с друг потребител?", "Изход", danger: true, yes: "Изход");

    public void LogoutNow()
    {
        // Следващият потребител не бива да вижда страницата и незаписаното на предишния.
        CurrentPage = null;
        SearchText = "";
        ((App)Application.Current).Logout();
    }

    [RelayCommand]
    private void ShowUpdate()
    {
        if (Updates.Available is { } r) ShowUpdateWindow(r);
        else _ = NavigateAsync(typeof(UpdatesViewModel));
    }

    private void ShowUpdateWindow(ReleaseInfo release)
    {
        if (_updateWindowOpen || Application.Current.MainWindow is not MainWindow main || !main.IsVisible) return;
        _updateWindowOpen = true;
        try
        {
            new UpdateAvailableWindow(Updates, release, this) { Owner = main }.ShowDialog();
        }
        finally
        {
            _updateWindowOpen = false;
        }
    }
}

/// <summary>Параметър за отваряне на конкретен документ в регистъра.</summary>
public record DocumentNavigation(DocumentDirection Direction, int DocumentId, bool CreateNew = false)
{
    /// <summary>Входящ документ, на който новият изходящ е отговор.</summary>
    public Document? ReplyTo { get; init; }

    /// <summary>Списъкът се показва с подразбиращите се филтри (текущата година), за да съвпада с картата на началната страница.</summary>
    public bool ResetFilters { get; init; }

    /// <summary>Само неприключени документи.</summary>
    public bool OpenOnly { get; init; }
}
