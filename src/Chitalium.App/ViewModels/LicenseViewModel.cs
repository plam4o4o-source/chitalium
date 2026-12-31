using System.Diagnostics;
using System.IO;
using System.Windows;
using Chitalium.App.Infrastructure;
using Chitalium.Core;
using Chitalium.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace Chitalium.App.ViewModels;

/// <summary>Страница „Лиценз“: състояние, код на инсталацията и активиране с ключ.</summary>
public partial class LicenseViewModel(IShell shell, ILogger<LicenseViewModel> log, LicenseService license, AppInfo app)
    : ViewModelBase(shell, log)
{
    public override string Title => "Лиценз";

    [ObservableProperty] private LicenseStatus? _status;
    [ObservableProperty] private string _keyText = "";

    public string InstallationCode => license.InstallationCode ?? "не може да бъде определен";
    public bool IsConfigured => license.IsConfigured;
    public string? PublicKeyFingerprint => license.PublicKeyFingerprint;
    public string SalesEmail => LicensingConfig.SalesEmail;
    public bool IsActivated => Status?.State == LicenseState.Activated;
    public bool IsWarning => Status is { AllowsEditing: false };
    public string? LicensedTo => Status?.License?.Customer;
    public string? Serial => Status?.License?.SerialText;
    public string? IssuedOn => Status?.License?.IssuedOn.ToString("dd.MM.yyyy") + " г.";
    public string ValidUntil => Status?.License?.ExpiresOn is { } e ? e.ToString("dd.MM.yyyy") + " г." : "безсрочен";
    public override bool HasUnsavedChanges => false;

    public override Task OnNavigatedToAsync(object? parameter)
    {
        Status = license.Refresh();
        return Task.CompletedTask;
    }

    partial void OnStatusChanged(LicenseStatus? value)
    {
        foreach (var p in new[] { nameof(IsActivated), nameof(IsWarning), nameof(LicensedTo), nameof(Serial), nameof(IssuedOn), nameof(ValidUntil) })
            OnPropertyChanged(p);
    }

    [RelayCommand]
    private void CopyCode()
    {
        if (license.InstallationCode is not { } code) return;
        try
        {
            Clipboard.SetText(code);
            Shell.Toast("Кодът на инсталацията е копиран.");
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Клипбордът е зает");
            Dialogs.Warn("Кодът не можа да бъде копиран (клипбордът е зает от друга програма). Опитайте отново.");
        }
    }

    [RelayCommand]
    private void RequestKey()
    {
        if (license.InstallationCode is not { } code) return;
        var subject = Uri.EscapeDataString("Заявка за лицензионен ключ CHITALIUM");
        var body = Uri.EscapeDataString(
            "Здравейте,\n\nМоля, издайте лицензионен ключ за CHITALIUM.\n\n" +
            $"Код на инсталацията: {code}\nВерсия на програмата: {app.Version}\n" +
            "Организация (както да бъде изписана в лиценза): \nЕИК/БУЛСТАТ: \nЛице за контакт и телефон: \n");
        try
        {
            Process.Start(new ProcessStartInfo($"mailto:{SalesEmail}?subject={subject}&body={body}") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Няма програма за електронна поща");
            Dialogs.Info($"Не е намерена програма за електронна поща.\n\nИзпратете кода на инсталацията\n{code}\nна {SalesEmail}.", "Заявка за ключ");
        }
    }

    [RelayCommand]
    private void LoadFile()
    {
        var file = Dialogs.OpenFile("Лицензионен ключ (*.lic;*.txt)|*.lic;*.txt|Всички файлове|*.*", "Изберете файла с лицензионния ключ");
        if (file is null) return;
        try
        {
            var info = new FileInfo(file);
            if (info.Length > 64 * 1024)
            {
                Dialogs.Warn("Файлът е твърде голям, за да е лицензионен ключ.");
                return;
            }
            KeyText = File.ReadAllText(file);
        }
        catch (IOException ex)
        {
            Dialogs.Error("Файлът не може да бъде прочетен: " + ErrorMessage.Describe(ex));
            return;
        }
        _ = ActivateAsync();
    }

    [RelayCommand]
    private async Task ActivateAsync()
    {
        if (string.IsNullOrWhiteSpace(KeyText))
        {
            Dialogs.Warn("Поставете лицензионния ключ в полето или изберете файла .lic.");
            return;
        }
        var ok = await RunAsync(async () => Status = await license.ActivateAsync(KeyText));
        if (!ok) return;
        KeyText = "";
        if (Shell is MainViewModel m) m.RefreshLicense();
        Dialogs.Info($"CHITALIUM е активиран.\n\nЛицензиран на: {LicensedTo}\nСериен №: {Serial}\nВалиден: {ValidUntil}", "Активиране");
    }
}
