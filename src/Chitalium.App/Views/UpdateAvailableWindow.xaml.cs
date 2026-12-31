using System.Windows;
using System.Windows.Input;
using Chitalium.Services;
using Chitalium.App.Infrastructure;
using Chitalium.App.ViewModels;
using Chitalium.Updater;

namespace Chitalium.App.Views;

public partial class UpdateAvailableWindow : Window
{
    private readonly UpdateManager _updates;
    private readonly ReleaseInfo _release;
    private readonly MainViewModel _main;
    private CancellationTokenSource? _cts;

    public UpdateAvailableWindow(UpdateManager updates, ReleaseInfo release, MainViewModel main)
    {
        InitializeComponent();
        Infrastructure.ThemeManager.ScaleWindow(this);
        _updates = updates;
        _release = release;
        _main = main;
        CurrentText.Text = updates.CurrentVersion.ToString();
        NewText.Text = release.Version + (release.Version.IsPrerelease ? "  (тестова)" : "");
        DateText.Text = release.PublishedAt?.ToString("dd.MM.yyyy") ?? "—";
        SizeText.Text = release.SizeText;
        NotesText.Text = string.IsNullOrWhiteSpace(release.Notes) ? "Няма описание на промените." : release.Notes.Trim();
        if (!release.CanInstall)
        {
            UpdateButton.Content = "Изтегли инсталатора";
            ShowStatus("Това копие на програмата не е инсталирано чрез инсталатора и не може да се обнови автоматично. " +
                       "Изтеглете новия инсталатор от страницата на версията.", false);
        }
        else if (updates.State == UpdateState.ReadyToInstall) SetReady();

        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        };
        updates.Changed += OnChanged;
        Closed += (_, _) => updates.Changed -= OnChanged;
    }

    private void OnChanged() => Dispatcher.BeginInvoke(() =>
    {
        if (_updates.State != UpdateState.Downloading) return;
        Progress.Value = _updates.Progress;
        ProgressPercent.Text = _updates.Progress + " %";
    });

    private async void OnUpdate(object sender, RoutedEventArgs e)
    {
        if (!_release.CanInstall)
        {
            OpenReleasePage();
            return;
        }

        if (_updates.State != UpdateState.ReadyToInstall)
        {
            UpdateButton.IsEnabled = false;
            ProgressPanel.Visibility = Visibility.Visible;
            StatusText.Visibility = Visibility.Collapsed;
            LaterButton.Content = "Продължи във фонов режим";
            _cts = new CancellationTokenSource();
            var ok = await _updates.DownloadAsync(_cts.Token);
            if (!IsLoaded) return;
            UpdateButton.IsEnabled = true;
            LaterButton.Content = "По-късно";
            if (!ok)
            {
                ProgressPanel.Visibility = Visibility.Collapsed;
                ShowStatus(_updates.LastError ?? "Изтеглянето е прекъснато. Опитайте отново по-късно.", true);
                return;
            }
            SetReady();
            if (!(await _updates.GetSettingsAsync()).AutoInstall) return;
        }

        if (!_main.Dialogs.Confirm("Програмата ще се затвори, обновяването ще бъде инсталирано и CHITALIUM ще се стартира отново. " +
                                   "Преди това ще бъде направено резервно копие на базата данни.\n\nПродължавате ли?",
                "Инсталиране на обновяването", yes: "Рестартирай и обнови")) return;

        UpdateButton.IsEnabled = false;
        ShowStatus("Създаване на резервно копие и подготовка за инсталиране…", false);
        var (success, error) = await _updates.PrepareInstallAsync(() => Task.FromResult(_main.CanCloseSafely()));
        if (!success)
        {
            UpdateButton.IsEnabled = true;
            ShowStatus(error ?? "Инсталирането не е възможно в момента.", true);
            return;
        }

        // Velopack изчаква изхода на програмата, прилага обновяването и я стартира отново.
        if (Application.Current.MainWindow is MainWindow mw) mw.CloseWithoutPrompt();
        Application.Current.Shutdown();
    }

    private void SetReady()
    {
        ProgressPanel.Visibility = Visibility.Visible;
        Progress.Value = 100;
        ProgressPercent.Text = "100 %";
        ProgressLabel.Text = "Обновяването е изтеглено и проверено.";
        UpdateButton.Content = "Рестартирай и инсталирай";
    }

    private void ShowStatus(string text, bool error)
    {
        StatusText.Text = text;
        StatusText.Foreground = (System.Windows.Media.Brush)FindResource(error ? "Brush.DangerText" : "Brush.TextSecondary");
        StatusText.Visibility = Visibility.Visible;
    }

    private void OnNotes(object sender, RoutedEventArgs e) => OpenReleasePage();

    private async void OpenReleasePage()
    {
        try
        {
            _main.Dialogs.OpenUrl(_release.PageUrl ?? (await _updates.GetSettingsAsync()).ReleasesUrl);
        }
        catch (Exception ex)
        {
            ShowStatus(ErrorMessage.Describe(ex), true);
        }
    }

    private void OnLater(object sender, RoutedEventArgs e) => Close();
}
