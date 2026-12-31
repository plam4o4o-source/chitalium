using System.ComponentModel;
using System.IO;
using System.Windows;
using Chitalium.App.Infrastructure;
using Chitalium.Core;
using Chitalium.Services;

namespace Chitalium.App.Views;

public enum RecoveryChoice
{
    Exit,
    /// <summary>Базата е възстановена – стартирането продължава нормално.</summary>
    Restored,
    /// <summary>Да се отвори както е (или да се започне с празна база, ако файлът липсва).</summary>
    Continue
}

/// <summary>
/// Базата е повредена или липсва: предлага най-новото копие, което е минало проверка. Нищо не се променя без избор,
/// а повредените файлове винаги се запазват в отделна папка.
/// </summary>
public partial class DatabaseRecoveryWindow : Window
{
    private readonly BackupService _backups;
    private readonly IDialogService _dialogs;
    private readonly bool _missing;
    private BackupInfo? _usable;
    private bool _busy;

    public RecoveryChoice Choice { get; private set; }
    /// <summary>Къде са запазени предишните файлове на базата.</summary>
    public string? KeptFolder { get; private set; }

    public DatabaseRecoveryWindow(BackupService backups, IDialogService dialogs, bool missing)
    {
        InitializeComponent();
        ThemeManager.ScaleWindow(this);
        (_backups, _dialogs, _missing) = (backups, dialogs, missing);
        TitleText.Text = missing ? "Базата данни липсва" : "Базата данни е повредена";
        Message.Text = missing
            ? "Файлът с данните на читалището липсва или е празен, а има резервни копия. Най-честите причини са токов удар, повреден диск или изтриване от друга програма."
            : "Файлът с данните не премина проверката за цялост. Най-честите причини са токов удар или повреден диск. Нищо не е променено.";
        ContinueButton.Content = missing ? "Започни с празна база…" : "Отвори без възстановяване…";
        Loaded += async (_, _) => await FindBackupAsync();
    }

    private async Task FindBackupAsync()
    {
        _busy = true;
        try
        {
            (_usable, var rejected) = await Task.Run(_backups.FindNewestUsableAsync);
            var skipped = rejected == 0 ? "" : $" По-новите копия, които не преминаха проверката: {rejected}.";
            if (_usable is { } b)
            {
                BackupText.Text = $"Проверено резервно копие от {b.Manifest.CreatedAt:dd.MM.yyyy HH:mm} ({b.ReasonText.ToLowerInvariant()}).{skipped}\n" +
                                  "Въведеното след този момент трябва да се въведе отново. Прикачените файлове остават.";
                RestoreButton.Content = $"Възстанови копието от {b.Manifest.CreatedAt:dd.MM.yyyy HH:mm}";
                RestoreButton.IsEnabled = true;
                RestoreButton.IsDefault = true;
                RestoreButton.Focus();
            }
            else BackupText.Text = $"На този компютър няма годно резервно копие.{skipped} Ако имате копие на USB памет или друг диск, изберете „Друго копие…“.";
        }
        catch (Exception ex)
        {
            BackupText.Text = "Резервните копия не могат да бъдат проверени: " + Infrastructure.ErrorText.Describe(ex);
        }
        finally
        {
            _busy = false;
        }
    }

    private async void OnRestore(object sender, RoutedEventArgs e)
    {
        if (_usable is { } b) await RestoreAsync(b.FilePath, null);
    }

    private async void OnOther(object sender, RoutedEventArgs e)
    {
        if (_busy || _dialogs.OpenFile("Резервно копие на CHITALIUM|*.zip;*.zip.enc", "Избор на резервно копие") is not { } file) return;
        string? password = null;
        if (EncryptedArchive.IsEncrypted(file) &&
            (password = _dialogs.AskPassword("Криптирано копие", "Въведете паролата, с която е криптирано копието.")) is null) return;
        await RestoreAsync(file, password);
    }

    private async Task RestoreAsync(string file, string? password)
    {
        if (_busy) return;
        _busy = true;
        RestoreButton.IsEnabled = OtherButton.IsEnabled = ContinueButton.IsEnabled = ExitButton.IsEnabled = false;
        ErrorText.Visibility = Visibility.Collapsed;
        try
        {
            KeptFolder = await Task.Run(() => _backups.RecoverFromBackupAsync(file, password));
            _busy = false;
            Choice = RecoveryChoice.Restored;
            DialogResult = true;
        }
        catch (Exception ex)
        {
            ErrorText.Text = "Възстановяването не успя: " + Infrastructure.ErrorText.Describe(ex);
            ErrorText.Visibility = Visibility.Visible;
        }
        finally
        {
            _busy = false;
            OtherButton.IsEnabled = ContinueButton.IsEnabled = ExitButton.IsEnabled = true;
            RestoreButton.IsEnabled = _usable is not null;
        }
    }

    private void OnContinue(object sender, RoutedEventArgs e)
    {
        if (_busy || !_dialogs.Confirm(_missing
                    ? "Ще бъде създадена нова празна база. Регистрите ще са празни и номерацията ще започне отначало. Резервните копия и прикачените файлове остават на диска.\n\nДа започне ли програмата с празна база?"
                    : "Част от записите може да липсват или да са грешни, а новите промени може да влошат повредата. Използвайте това само за да прегледате или отпечатате данни.\n\nДа бъде ли отворена повредената база?",
                TitleText.Text, danger: true, yes: _missing ? "Празна база" : "Отвори")) return;
        Choice = RecoveryChoice.Continue;
        DialogResult = true;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_busy && Choice == RecoveryChoice.Exit && !ExitButton.IsEnabled) e.Cancel = true; // възстановяването не се прекъсва по средата
        base.OnClosing(e);
    }
}
