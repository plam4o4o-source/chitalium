using System.Collections.ObjectModel;
using Chitalium.App.Infrastructure;
using Chitalium.Core;
using Chitalium.Reports;
using Chitalium.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace Chitalium.App.ViewModels;

/// <summary>Ред от годишния преглед на касовата книга.</summary>
public sealed record CashYearRow(string Month, decimal CashOpening, decimal CashIncome, decimal CashExpense, decimal CashClosing,
    decimal BankOpening, decimal BankIncome, decimal BankExpense, decimal BankClosing, bool Locked);

// ---------------------------------------------------------------- Касова книга

public partial class CashBookViewModel(IShell shell, ILogger<CashBookViewModel> log, CashService cash, ProjectService projects,
    SettingsService settings, IClock clock) : ListEditorViewModel<CashEntry>(shell, log)
{
    public override string Title => "Касова книга";

    public IReadOnlyList<Option<CashAccount>> AccountOptions { get; } =
        [new(CashAccount.Cash, "Каса (в брой)"), new(CashAccount.Bank, "Банкова сметка")];
    public IReadOnlyList<Option<int>> MonthOptions { get; } =
        Enumerable.Range(1, 12).Select(m => new Option<int>(m, CashService.MonthName(m))).ToList();
    public ObservableCollection<int> YearOptions { get; } = [];
    public ObservableCollection<string> Categories { get; } = [];
    public ObservableCollection<Option<int?>> ProjectOptions { get; } = [];
    public ObservableCollection<CashYearRow> YearRows { get; } = [];
    public ObservableCollection<CashCategoryTotal> YearCategories { get; } = [];
    public IReadOnlyList<Option<bool>> ExportScopes { get; } = [new(false, "Избрания месец"), new(true, "Цялата година")];

    [ObservableProperty] private CashAccount _account = CashAccount.Cash;
    [ObservableProperty] private int _year = clock.Today.Year;
    [ObservableProperty] private int _month = clock.Today.Month;
    [ObservableProperty] private bool _exportYear;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OpeningText), nameof(IncomeText), nameof(ExpenseText), nameof(ClosingText), nameof(IsLocked),
        nameof(CanCloseMonth), nameof(CanReopenMonth), nameof(MonthTitle), nameof(LockText))]
    private CashMonth? _current;

    [ObservableProperty] private string _summaryText = "";

    public string MonthTitle => Current is { } m ? $"{m.Account.Text()} · {m.Title}" : "";
    public string OpeningText => Current is { } m ? ReportService.Money(m.Opening) + " €" : "";
    public string IncomeText => Current is { } m ? ReportService.Money(m.Income) + " €" : "";
    public string ExpenseText => Current is { } m ? ReportService.Money(m.Expense) + " €" : "";
    public string ClosingText => Current is { } m ? ReportService.Money(m.Closing) + " €" : "";
    public bool IsLocked => Current?.IsLocked == true;
    public string LockText => IsLocked
        ? "Месецът е приключен – записите не могат да се променят."
        : "Месецът е отворен. След проверка го приключете, за да не може да се променя.";
    public bool CanCloseMonth => CanEdit && Current is { IsLocked: false } m && m.Start <= clock.Today;
    public bool CanReopenMonth => CanEdit && IsAdmin && IsLocked;

    private bool _loading;

    partial void OnCurrentChanged(CashMonth? value)
    {
        OnPropertyChanged(nameof(EditingIsEditable));
        OnPropertyChanged(nameof(EditingAmountEditable));
        OnPropertyChanged(nameof(CanRemoveEntry));
    }

    partial void OnAccountChanged(CashAccount value) => Reload();
    partial void OnYearChanged(int value) => Reload();
    partial void OnMonthChanged(int value) => Reload();

    private void Reload()
    {
        if (_loading) return;
        if (Editing is { Id: 0 })
        {
            // ново въвеждане за друг месец/сметка се отказва – но не без потвърждение
            if (HasUnsavedChanges && !Dialogs.Confirm("Новият запис не е запазен. Да бъде ли отхвърлен?", "Незаписани промени", true, "Отхвърли"))
            {
                Editing.Account = Account; // остава в текущата форма; записът се запазва в избраните сметка и дата
            }
            else Editing = null;
        }
        OnPropertyChanged(nameof(IsEditing));
        _ = ReloadAsync();
    }

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        _loading = true;
        try
        {
            YearOptions.Clear();
            foreach (var y in (await cash.YearsAsync()).Concat(Years.Around(clock.Today.Year)).Distinct().OrderDescending()) YearOptions.Add(y);
            if (!YearOptions.Contains(Year)) Year = clock.Today.Year;
        }
        finally
        {
            _loading = false;
        }
        await LoadProjectsAsync(null);
        await LoadCategoriesAsync();
        if (parameter is int id && await cash.GetAsync(id) is { } entry)
        {
            _loading = true;
            Account = entry.Account;
            Year = entry.Date.Year;
            Month = entry.Date.Month;
            _loading = false;
            await SelectByIdAsync(id);
        }
        else await ReloadAsync();
    }

    protected override async Task<IEnumerable<CashEntry>> LoadAsync()
    {
        Current = await cash.MonthAsync(Account, Year, Month);
        SummaryText = $"Наличност сега: каса {ReportService.Money(await cash.BalanceAsync(CashAccount.Cash))} € · " +
                      $"банка {ReportService.Money(await cash.BalanceAsync(CashAccount.Bank))} €";
        if (IsYearOpen) await LoadYearAsync(); // отвореният годишен преглед следва записите и избраната година
        var text = SearchText.Trim();
        return text.Length == 0
            ? Current.Entries
            : Current.Entries.Where(e => $"{e.DocumentNumber} {e.Description} {e.Counterparty} {e.Category}".Contains(text, StringComparison.CurrentCultureIgnoreCase));
    }

    private async Task LoadProjectsAsync(int? keep)
    {
        var list = await projects.SearchAsync(openOnly: true);
        if (keep is { } k && list.All(p => p.Id != k) && await projects.GetAsync(k) is { } extra) list.Add(extra);
        ProjectOptions.Clear();
        ProjectOptions.Add(new(null, "— без проект —"));
        foreach (var p in list) ProjectOptions.Add(new(p.Id, p.Name));
    }

    [RelayCommand]
    private void PreviousMonth()
    {
        if (Month == 1)
        {
            _loading = true;
            Month = 12;
            _loading = false;
            Year--;
            if (!YearOptions.Contains(Year)) YearOptions.Add(Year);
        }
        else Month--;
    }

    [RelayCommand]
    private void NextMonth()
    {
        if (Month == 12)
        {
            _loading = true;
            Month = 1;
            _loading = false;
            Year++;
            if (!YearOptions.Contains(Year)) YearOptions.Insert(0, Year);
        }
        else Month++;
    }

    // ---------------------------------------------------------------- въвеждане

    private CashDirection _newDirection;
    private string? _newDocument;

    public bool EditingIsIncome => Editing?.Direction == CashDirection.Income;
    public string CounterpartyLabel => EditingIsIncome ? "От кого" : "На кого";
    public string EditorTitle => Editing switch
    {
        null => "",
        { IsTransfer: true } => "Вътрешен трансфер",
        { Id: 0, Direction: CashDirection.Income } => "Нов приход",
        { Id: 0 } => "Нов разход",
        { Direction: CashDirection.Income } => "Приход",
        _ => "Разход"
    };
    public string? EditingNote => Editing switch
    {
        { IsTransfer: true } => "Трансферът между каса и банка не се редактира. Ако е грешен, изтрийте го (изтриват се и двата записа) и въведете нов.",
        { DuesPaymentId: not null } => "Записът е създаден от плащане на членски внос. Сумата, датата, сметката и видът се променят оттам.",
        { DonationId: not null } => "Записът е създаден от дарение. Сумата, датата и сметката се променят от „Дарения“.",
        { BookingId: not null } => "Записът е създаден от платен наем на зала. Сумата, датата, сметката и видът се променят от „Зали и наеми“.",
        _ => null
    };
    /// <summary>Записът може да се редактира: месецът не е приключен и не е трансфер.</summary>
    public bool EditingIsEditable => CanEdit && Editing is { IsTransfer: false } && !IsLocked;
    public bool EditingAmountEditable => EditingIsEditable && Editing is { IsLinked: false };
    public bool CanRemoveEntry => CanEdit && Editing is { Id: > 0, IsLinked: false } && !IsLocked;

    protected override CashEntry CreateNew()
    {
        var monthEnd = new DateTime(Year, Month, 1).AddMonths(1).AddDays(-1);
        ShowCategories(_newDirection);
        return new CashEntry
        {
            Account = Account, Direction = _newDirection, Date = monthEnd < clock.Today ? monthEnd : clock.Today < new DateTime(Year, Month, 1) ? new DateTime(Year, Month, 1) : clock.Today,
            DocumentNumber = _newDocument
        };
    }

    [RelayCommand]
    private async Task NewIncomeAsync() => await StartNewAsync(CashDirection.Income);

    [RelayCommand]
    private async Task NewExpenseAsync() => await StartNewAsync(CashDirection.Expense);

    private async Task StartNewAsync(CashDirection direction)
    {
        if (!CanEdit) return;
        if (IsLocked)
        {
            Dialogs.Error($"{Current?.Title} е приключен. Изберете отворен месец или помолете администратора да го отвори.");
            return;
        }
        _newDirection = direction;
        _newDocument = await cash.SuggestDocumentNumberAsync(Account, direction, Year) is { Length: > 0 } s ? s : null;
        New();
    }

    protected override async void AttachEditor(CashEntry item)
    {
        foreach (var p in new[] { nameof(EditingIsIncome), nameof(CounterpartyLabel), nameof(EditorTitle), nameof(EditingNote), nameof(EditingIsEditable), nameof(EditingAmountEditable), nameof(CanRemoveEntry) })
            OnPropertyChanged(p);
        try
        {
            if (item.ProjectId is { } pid && ProjectOptions.All(o => o.Value != pid)) await LoadProjectsAsync(pid);
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Проектите не са заредени");
        }
    }

    // Видовете се сменят ПРЕДИ формата да се свърже с новия запис: ако списъкът се смени, докато е свързан,
    // редактируемият ComboBox може да изчисти полето „Вид“.
    private List<string> _incomeCategories = [.. CashService.IncomeCategories];
    private List<string> _expenseCategories = [.. CashService.ExpenseCategories];

    private async Task LoadCategoriesAsync()
    {
        _incomeCategories = await cash.CategoriesAsync(CashDirection.Income);
        _expenseCategories = await cash.CategoriesAsync(CashDirection.Expense);
    }

    private void ShowCategories(CashDirection direction)
    {
        var list = direction == CashDirection.Income ? _incomeCategories : _expenseCategories;
        if (Categories.SequenceEqual(list)) return;
        Categories.Clear();
        foreach (var c in list) Categories.Add(c);
    }

    protected override CashEntry Clone(CashEntry e)
    {
        ShowCategories(e.Direction);
        return Copy(e);
    }

    private static CashEntry Copy(CashEntry e) => new()
    {
        Id = e.Id, Account = e.Account, Date = e.Date, Direction = e.Direction, Amount = e.Amount, DocumentNumber = e.DocumentNumber,
        Description = e.Description, Counterparty = e.Counterparty, Category = e.Category, ProjectId = e.ProjectId,
        DuesPaymentId = e.DuesPaymentId, DonationId = e.DonationId, BookingId = e.BookingId, TransferId = e.TransferId, CreatedAt = e.CreatedAt, UpdatedAt = e.UpdatedAt,
        RowNumber = e.RowNumber, Balance = e.Balance
    };

    protected override async Task<CashEntry> SaveItemAsync(CashEntry item)
    {
        var saved = await cash.SaveAsync(item);
        await LoadCategoriesAsync();
        // Ако датата е в друг месец или сметка – показва се там.
        if (saved.Date.Year != Year || saved.Date.Month != Month || saved.Account != Account)
        {
            _loading = true;
            Account = saved.Account;
            if (!YearOptions.Contains(saved.Date.Year)) YearOptions.Add(saved.Date.Year);
            Year = saved.Date.Year;
            Month = saved.Date.Month;
            _loading = false;
        }
        return saved;
    }

    protected override Task DeleteItemAsync(CashEntry item) => cash.DeleteAsync(item.Id);

    protected override string Describe(CashEntry e) =>
        $"{e.Date:dd.MM.yyyy} {e.Direction.Text().ToLowerInvariant()} {ReportService.Money(e.Amount)} € – {e.Description}" + (e.IsTransfer ? " (и двата записа на трансфера)" : "");

    // ---------------------------------------------------------------- приключване на месеца

    [RelayCommand]
    private async Task CloseMonthAsync()
    {
        if (Current is not { } m || !CanCloseMonth) return;
        if (!Dialogs.Confirm($"Да бъде ли приключен {m.Title} ({m.Account.Text()})?\n\nНаличност в края: {ClosingText}. " +
                             "След приключване записите в месеца и в предходните месеци не могат да се добавят, променят или изтриват. " +
                             "Препоръчваме първо да отпечатате месеца и да го подпишете.", "Приключване на месеца", false, "Приключи")) return;
        if (await RunAsync(() => cash.CloseMonthAsync(m.Account, m.Year, m.Month), $"{m.Title} е приключен."))
            await ReloadAsync();
    }

    [RelayCommand]
    private async Task ReopenMonthAsync()
    {
        if (Current is not { } m || !CanReopenMonth) return;
        if (!Dialogs.Confirm($"Да бъде ли отворен отново {m.Title} ({m.Account.Text()})? Отварят се и всички следващи приключени месеци. " +
                             "Действието се записва в историята.", "Отваряне на приключен месец", true, "Отвори")) return;
        if (await RunAsync(() => cash.ReopenMonthAsync(m.Account, m.Year, m.Month), $"{m.Title} е отворен за поправки."))
            await ReloadAsync();
    }

    // ---------------------------------------------------------------- трансфер каса ↔ банка

    public IReadOnlyList<Option<CashAccount>> TransferOptions { get; } =
        [new(CashAccount.Cash, "Внасяне от касата в банката"), new(CashAccount.Bank, "Теглене от банката в касата")];
    [ObservableProperty] private bool _isTransferOpen;
    [ObservableProperty] private CashAccount _transferFrom = CashAccount.Cash;
    [ObservableProperty] private DateTime? _transferDate;
    [ObservableProperty] private string _transferAmount = "";
    [ObservableProperty] private string _transferDocument = "";

    [RelayCommand]
    private void ToggleTransfer()
    {
        IsTransferOpen = !IsTransferOpen;
        if (!IsTransferOpen) return;
        IsOpeningOpen = false;
        TransferFrom = Account;
        TransferDate = clock.Today;
        TransferAmount = "";
        TransferDocument = "";
    }

    [RelayCommand]
    private async Task ConfirmTransferAsync()
    {
        if (!Years.TryMoney(TransferAmount, out var amount))
        {
            Dialogs.Error("Въведете сумата, напр. 250,00.");
            return;
        }
        if (TransferDate is not { } date)
        {
            Dialogs.Error("Изберете дата.");
            return;
        }
        if (await RunAsync(() => cash.TransferAsync(TransferFrom, date, amount, TransferDocument, null), "Трансферът е записан в касата и в банката."))
        {
            IsTransferOpen = false;
            await ReloadAsync();
        }
    }

    // ---------------------------------------------------------------- начална наличност

    [ObservableProperty] private bool _isOpeningOpen;
    [ObservableProperty] private string _openingCash = "";
    [ObservableProperty] private string _openingBank = "";

    [RelayCommand]
    private async Task ToggleOpeningAsync()
    {
        IsOpeningOpen = !IsOpeningOpen;
        if (!IsOpeningOpen) return;
        IsTransferOpen = false;
        OpeningCash = ReportService.Money(await cash.OpeningBalanceAsync(CashAccount.Cash));
        OpeningBank = ReportService.Money(await cash.OpeningBalanceAsync(CashAccount.Bank));
    }

    [RelayCommand]
    private async Task SaveOpeningAsync()
    {
        if (!Years.TryMoney(OpeningCash, out var c) || !Years.TryMoney(OpeningBank, out var b))
        {
            Dialogs.Error("Въведете сумите, напр. 1250,00 (0, ако няма).");
            return;
        }
        if (await RunAsync(async () =>
            {
                if (c != await cash.OpeningBalanceAsync(CashAccount.Cash)) await cash.SetOpeningBalanceAsync(CashAccount.Cash, c);
                if (b != await cash.OpeningBalanceAsync(CashAccount.Bank)) await cash.SetOpeningBalanceAsync(CashAccount.Bank, b);
            }, "Началната наличност е запазена."))
        {
            IsOpeningOpen = false;
            await ReloadAsync();
        }
    }

    // ---------------------------------------------------------------- годишен преглед и експорт

    [ObservableProperty] private bool _isYearOpen;
    [ObservableProperty] private string _yearTotals = "";

    [RelayCommand]
    private async Task ToggleYearAsync()
    {
        IsYearOpen = !IsYearOpen;
        if (IsYearOpen) await LoadYearAsync();
    }

    private async Task LoadYearAsync()
    {
        await RunAsync(async () =>
        {
            var y = await cash.YearAsync(Year);
            YearRows.Clear();
            for (var i = 0; i < 12; i++)
            {
                var c = y.Cash[i];
                var b = y.Bank[i];
                YearRows.Add(new CashYearRow(CashService.MonthName(i + 1), c.Opening, c.Income, c.Expense, c.Closing, b.Opening, b.Income, b.Expense, b.Closing,
                    c.IsLocked && b.IsLocked));
            }
            YearCategories.Clear();
            foreach (var c in y.Categories) YearCategories.Add(c);
            YearTotals = $"{Year} г.: приходи {ReportService.Money(y.TotalIncome)} € · разходи {ReportService.Money(y.TotalExpense)} € (без трансферите между каса и банка)";
        });
    }

    private async Task<(IReadOnlyList<CashMonth> Months, CashYear? Year)> ExportDataAsync()
    {
        if (!ExportYear) return ([await cash.MonthAsync(Account, Year, Month)], null);
        var y = await cash.YearAsync(Year);
        var last = Year < clock.Today.Year ? 12 : Year == clock.Today.Year ? clock.Today.Month : 0;
        if (last == 0) throw new ValidationException("Годината още не е започнала.");
        return (y.For(Account).Take(last).ToList(), y);
    }

    private string ExportName(string ext) =>
        $"Касова книга {(Account == CashAccount.Cash ? "каса" : "банка")} {(ExportYear ? $"{Year}" : $"{Year}-{Month:00}")}.{ext}";

    [RelayCommand]
    private async Task ExportExcelAsync()
    {
        var file = Dialogs.SaveFile(ExportName("xlsx"), "Excel|*.xlsx");
        if (file is null) return;
        await RunAsync(async () =>
        {
            var (months, year) = await ExportDataAsync();
            var org = await OrganizationInfo.LoadAsync(settings);
            await Task.Run(() => CashBookExport.Xlsx(months, year, org, file));
            Dialogs.OpenPath(file);
        }, "Касовата книга е експортирана в Excel.");
    }

    [RelayCommand]
    private async Task ExportPdfAsync()
    {
        var file = Dialogs.SaveFile(ExportName("pdf"), "PDF|*.pdf");
        if (file is null) return;
        await RunAsync(async () =>
        {
            var (months, year) = await ExportDataAsync();
            var org = await OrganizationInfo.LoadAsync(settings);
            await Task.Run(() => CashBookExport.Pdf(months, year, org, file));
            Dialogs.OpenPath(file);
        }, "Касовата книга е експортирана в PDF.");
    }
}

// ---------------------------------------------------------------- Проекти

public partial class ProjectsViewModel(IShell shell, ILogger<ProjectsViewModel> log, ProjectService projects, IClock clock)
    : ListEditorViewModel<Project>(shell, log)
{
    public override string Title => "Проекти";
    public IReadOnlyList<Option<ProjectStatus>> StatusOptions { get; } =
        Enum.GetValues<ProjectStatus>().Select(s => new Option<ProjectStatus>(s, s.Text())).ToList();
    public ObservableCollection<CashEntry> ProjectEntries { get; } = [];

    [ObservableProperty] private bool _openOnly = true;
    [ObservableProperty] private string _summaryText = "";
    [ObservableProperty] private string _moneyText = "";

    partial void OnOpenOnlyChanged(bool value) => _ = ReloadAsync();

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        if (parameter is int id)
        {
            OpenOnly = false;
            await SelectByIdAsync(id);
        }
        else await ReloadAsync();
    }

    protected override async Task<IEnumerable<Project>> LoadAsync()
    {
        var list = await projects.SearchAsync(SearchText, OpenOnly);
        var due = await projects.DueReportsAsync(clock.Today.AddDays(30));
        SummaryText = $"{list.Count} {(list.Count == 1 ? "проект" : "проекта")}" + (due.Count > 0 ? $" · отчети със срок до 30 дни: {due.Count}" : "");
        return list;
    }

    protected override Project CreateNew() => new() { Status = ProjectStatus.Preparing };

    protected override Project Clone(Project p) => new()
    {
        Id = p.Id, Name = p.Name, Funder = p.Funder, ContractNumber = p.ContractNumber, Status = p.Status, SubmittedOn = p.SubmittedOn,
        StartDate = p.StartDate, EndDate = p.EndDate, ReportDeadline = p.ReportDeadline, ReportSubmittedOn = p.ReportSubmittedOn,
        Budget = p.Budget, Grant = p.Grant, Responsible = p.Responsible, Notes = p.Notes, CreatedAt = p.CreatedAt, UpdatedAt = p.UpdatedAt,
        Received = p.Received, Spent = p.Spent
    };

    protected override async void AttachEditor(Project item)
    {
        ProjectEntries.Clear();
        MoneyText = item.Id == 0 ? "" : $"Получени: {ReportService.Money(item.Received)} € · изразходвани: {ReportService.Money(item.Spent)} €" +
                                        (item.Grant > 0 ? $" · остатък от финансирането: {ReportService.Money(item.Grant - item.Spent)} €" : "");
        if (item.Id == 0) return;
        try
        {
            foreach (var e in await projects.EntriesAsync(item.Id)) ProjectEntries.Add(e);
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Касовите записи по проекта не са заредени");
        }
    }

    protected override Task<Project> SaveItemAsync(Project item) => projects.SaveAsync(item);
    protected override Task DeleteItemAsync(Project item) => projects.DeleteAsync(item.Id);
    protected override string Describe(Project p) => p.Name;

    [RelayCommand]
    private Task OpenEntryAsync(CashEntry? e) => e is null ? Task.CompletedTask : Shell.NavigateAsync(typeof(CashBookViewModel), e.Id);
}

// ---------------------------------------------------------------- Дарения

public partial class DonationsViewModel(IShell shell, ILogger<DonationsViewModel> log, DonationService donations, ChitalishteDocuments documents,
    SettingsService settings, IClock clock) : ListEditorViewModel<Donation>(shell, log)
{
    public override string Title => "Дарения";
    public IReadOnlyList<Option<DonationKind>> KindOptions { get; } =
        Enum.GetValues<DonationKind>().Select(s => new Option<DonationKind>(s, s.Text())).ToList();
    public IReadOnlyList<Option<DonorType>> DonorTypeOptions { get; } =
        Enum.GetValues<DonorType>().Select(s => new Option<DonorType>(s, s.Text())).ToList();
    public IReadOnlyList<Option<CashAccount>> AccountOptions { get; } =
        [new(CashAccount.Cash, "В брой (каса)"), new(CashAccount.Bank, "По банковата сметка")];
    public ObservableCollection<Option<int?>> YearFilterOptions { get; } = [];

    [ObservableProperty] private int? _yearFilter = clock.Today.Year;
    [ObservableProperty] private string _summaryText = "";

    partial void OnYearFilterChanged(int? value) => _ = ReloadAsync();

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        var selected = YearFilter;
        YearFilterOptions.Clear();
        YearFilterOptions.Add(new(null, "Всички години"));
        foreach (var y in await donations.YearsAsync()) YearFilterOptions.Add(new(y, $"{y} г."));
        if (parameter is int id)
        {
            YearFilter = null;
            await SelectByIdAsync(id);
        }
        else
        {
            YearFilter = selected;
            await ReloadAsync();
        }
    }

    protected override async Task<IEnumerable<Donation>> LoadAsync()
    {
        var list = await donations.SearchAsync(SearchText, YearFilter);
        SummaryText = $"{list.Count} дарения · парични {ReportService.Money(list.Where(d => d.Kind == DonationKind.Money).Sum(d => d.Amount))} € · " +
                      $"в натура {ReportService.Money(list.Where(d => d.Kind == DonationKind.InKind).Sum(d => d.Amount))} €";
        return list;
    }

    protected override Donation CreateNew() => new() { Date = clock.Today, Purpose = DonationService.DefaultPurpose, Account = CashAccount.Cash };

    protected override Donation Clone(Donation d) => new()
    {
        Id = d.Id, Year = d.Year, Number = d.Number, Date = d.Date, DonorName = d.DonorName, DonorType = d.DonorType, DonorId = d.DonorId,
        DonorAddress = d.DonorAddress, Kind = d.Kind, Amount = d.Amount, Items = d.Items, Purpose = d.Purpose, Account = d.Account, Notes = d.Notes,
        CreatedAt = d.CreatedAt, UpdatedAt = d.UpdatedAt
    };

    protected override void AttachEditor(Donation item) => OnPropertyChanged(nameof(CanCertificate));

    protected override Task<Donation> SaveItemAsync(Donation item) => donations.SaveAsync(item);
    protected override Task DeleteItemAsync(Donation item) => donations.DeleteAsync(item.Id);
    protected override string Describe(Donation d) => $"№ {d.CertificateNumber} от {d.DonorName}" + (d.Kind == DonationKind.Money ? " (и приходът в касовата книга)" : "");

    public bool CanCertificate => Editing is { Id: > 0 };

    [RelayCommand]
    private async Task CertificateAsync()
    {
        if (Editing is not { Id: > 0 } d) return;
        if (HasUnsavedChanges)
        {
            Dialogs.Error("Първо запазете промените по дарението.");
            return;
        }
        await RunAsync(async () =>
        {
            var file = await documents.DonationCertificateAsync(d);
            Dialogs.OpenPath(file);
        }, "Удостоверението е създадено в Word.");
    }

    [RelayCommand]
    private async Task ExportAsync()
    {
        var file = Dialogs.SaveFile($"Регистър на даренията {(YearFilter is { } y ? y.ToString() : "")}.xlsx".Replace(" .", "."), "Excel|*.xlsx");
        if (file is null) return;
        await RunAsync(async () =>
        {
            var org = await OrganizationInfo.LoadAsync(settings);
            var table = new ReportTable
            {
                Title = "Регистър на даренията", Organization = org.Name, GeneratedAt = clock.Now,
                Subtitle = YearFilter is { } yy ? $"за {yy} г." : "всички години",
                Columns = ["№ на удостоверението", "Дата", "Дарител", "ЕИК / ЕГН", "Вид", "Сума / оценка, €", "Вещи", "Предназначение", "Постъпило"]
            };
            foreach (var d in Items.OrderBy(d => d.Year).ThenBy(d => d.Number))
                table.Rows.Add([d.CertificateNumber, d.Date.ToString("dd.MM.yyyy"), d.DonorName, d.DonorId ?? "", d.Kind.Text(), ReportService.Money(d.Amount),
                    d.Items ?? "", d.Purpose, d.Kind == DonationKind.Money ? d.Account.Text() : "—"]);
            await Task.Run(() => ReportService.ExportXlsx(table, file));
            Dialogs.OpenPath(file);
        }, "Регистърът на даренията е експортиран.");
    }
}
