using Chitalium.App.Infrastructure;
using Chitalium.Core;
using Chitalium.Reports;
using Chitalium.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Chitalium.App.ViewModels;

public enum LetterheadChoice { FromOrganization, FromFile, Later }

/// <summary>
/// Помощник при първо стартиране: данни на читалището, бланка и копие извън компютъра.
/// Може да се пусне отново от Настройки. Нищо не се записва до „Готово“, освен ако не се затвори.
/// </summary>
public partial class SetupWizardViewModel(SettingsService settings, LetterheadService letterhead, BackupMirrorService mirror,
    IDialogService dialogs) : ObservableObject
{
    public const int LastStep = 4;
    public static IReadOnlyList<string> StepTitles { get; } = ["Добре дошли", "Читалището", "Бланка", "Резервно копие", "Готово"];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWelcome), nameof(IsOrganization), nameof(IsLetterhead), nameof(IsMirror), nameof(IsDone),
        nameof(CanGoBack), nameof(NextText), nameof(StepText))]
    private int _step;

    public bool IsWelcome => Step == 0;
    public bool IsOrganization => Step == 1;
    public bool IsLetterhead => Step == 2;
    public bool IsMirror => Step == 3;
    public bool IsDone => Step == LastStep;
    public bool CanGoBack => Step is > 0 and < LastStep + 1;
    public string NextText => Step switch { 0 => "Започни настройката", LastStep => "Към програмата", 3 => "Готово", _ => "Напред" };
    public string StepText => $"Стъпка {Step + 1} от {LastStep + 1}: {StepTitles[Step]}";

    [ObservableProperty] private string _orgName = "";
    [ObservableProperty] private string _orgCity = "";
    [ObservableProperty] private string _orgAddress = "";
    [ObservableProperty] private string _orgEik = "";
    [ObservableProperty] private string _orgPhone = "";
    [ObservableProperty] private string _orgEmail = "";
    [ObservableProperty] private string _orgHead = "";
    [ObservableProperty] private string _orgHeadTitle = "Председател";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LetterheadFromOrg), nameof(LetterheadFromFile), nameof(LetterheadLater))]
    private LetterheadChoice _letterhead = LetterheadChoice.FromOrganization;
    [ObservableProperty] private string? _letterheadFile;

    public bool LetterheadFromOrg { get => Letterhead == LetterheadChoice.FromOrganization; set { if (value) Letterhead = LetterheadChoice.FromOrganization; } }
    public bool LetterheadFromFile { get => Letterhead == LetterheadChoice.FromFile; set { if (value) Letterhead = LetterheadChoice.FromFile; } }
    public bool LetterheadLater { get => Letterhead == LetterheadChoice.Later; set { if (value) Letterhead = LetterheadChoice.Later; } }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MirrorWarning))]
    private string _mirrorFolder = "";
    public string? MirrorWarning => string.IsNullOrWhiteSpace(MirrorFolder) ? null : mirror.Warning(MirrorFolder);

    [ObservableProperty] private string? _error;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _summary = "";

    /// <summary>Затваряне на прозореца (true = завършен).</summary>
    public event Action<bool>? CloseRequested;

    public async Task LoadAsync()
    {
        var o = await OrganizationInfo.LoadAsync(settings);
        if (await settings.GetAsync(SettingKeys.OrgName) is { Length: > 0 }) OrgName = o.Name;
        OrgCity = o.City;
        OrgAddress = o.Address;
        OrgEik = o.Eik;
        OrgPhone = o.Phone;
        OrgEmail = o.Email;
        OrgHead = o.Head;
        OrgHeadTitle = o.HeadTitle;
        MirrorFolder = (await mirror.GetStatusAsync()).Folder ?? "";
        if (letterhead.Exists) Letterhead = LetterheadChoice.Later;
    }

    private OrganizationInfo Organization => new(OrgName.Trim(), OrgAddress.Trim(), OrgCity.Trim(), OrgPhone.Trim(), OrgEmail.Trim(), OrgEik.Trim(),
        OrgHead.Trim(), OrgHeadTitle.Trim());

    [RelayCommand]
    private void Back()
    {
        Error = null;
        if (Step > 0) Step--;
    }

    [RelayCommand]
    private async Task NextAsync()
    {
        Error = null;
        switch (Step)
        {
            case 1 when string.IsNullOrWhiteSpace(OrgName):
                Error = "Въведете наименованието на читалището – то се появява в бланките и справките.";
                return;
            case 1 when OrgEik.Trim() is { Length: > 0 } eik && !System.Text.RegularExpressions.Regex.IsMatch(eik, @"^\d{9}(\d{4})?$"):
                Error = "ЕИК (БУЛСТАТ) трябва да е 9 или 13 цифри.";
                return;
            case 2 when Letterhead == LetterheadChoice.FromFile && LetterheadFile is null:
                Error = "Изберете Word файла с бланката или друг вариант.";
                return;
            case 3:
                if (MirrorWarning is { } w && !dialogs.Confirm(w + "\n\nДа бъде ли използвана въпреки това?", "Копие извън компютъра")) return;
                if (await FinishAsync()) Step = LastStep;
                return;
            case LastStep:
                CloseRequested?.Invoke(true);
                return;
        }
        Step++;
    }

    /// <summary>Записва всичко. Връща false при грешка (съобщението е в <see cref="Error"/>).</summary>
    public async Task<bool> FinishAsync()
    {
        IsBusy = true;
        var notes = new List<string>();
        try
        {
            await Organization.SaveAsync(settings);
            notes.Add($"Данните на „{OrgName.Trim()}“ са записани.");
            switch (Letterhead)
            {
                case LetterheadChoice.FromOrganization:
                    await letterhead.CreateFromOrganizationAsync();
                    notes.Add("Създадена е бланка от данните на читалището – може да добавите лого в Настройки → „Редактирай в Word“.");
                    break;
                case LetterheadChoice.FromFile when LetterheadFile is not null:
                    await letterhead.ImportAsync(LetterheadFile);
                    notes.Add("Заредена е вашата бланка.");
                    break;
                default:
                    notes.Add("Бланка: може да я добавите по-късно от Настройки.");
                    break;
            }
            if (!string.IsNullOrWhiteSpace(MirrorFolder))
            {
                await mirror.SetFolderAsync(MirrorFolder, 10);
                try
                {
                    await mirror.SyncAsync();
                    notes.Add($"Резервните копия ще се копират и в {MirrorFolder}.");
                }
                catch (Exception ex)
                {
                    notes.Add($"Папката за копия е запазена, но първото копиране не успя: {ErrorMessage.Describe(ex)} Програмата ще опита отново при следващото стартиране.");
                }
            }
            else notes.Add("Копие извън компютъра не е настроено – препоръчваме да го включите от „Резервни копия“.");

            await settings.SetAsync(SettingKeys.SetupDone, true);
            Summary = string.Join("\n", notes.Select(n => "• " + n));
            return true;
        }
        catch (Exception ex) when (ex is ValidationException or AccessDeniedException or IOException or InvalidOperationException)
        {
            Error = ErrorMessage.Describe(ex);
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Затваряне без завършване: помощникът не се показва отново (наличен е от Настройки).</summary>
    public async Task SkipAsync() => await settings.SetAsync(SettingKeys.SetupDone, true);

    [RelayCommand]
    private void PickLetterhead()
    {
        if (dialogs.OpenFile("Word (*.docx;*.dotx)|*.docx;*.dotx", "Изберете бланката на читалището") is { } f)
        {
            LetterheadFile = f;
            Letterhead = LetterheadChoice.FromFile;
        }
    }

    [RelayCommand]
    private void PickMirror()
    {
        if (dialogs.PickFolder("Папка за копие извън компютъра (USB памет, външен диск, мрежова папка, OneDrive)") is { } f) MirrorFolder = f;
    }

    [RelayCommand]
    private void StartDemo() => App.StartDemo();
}
