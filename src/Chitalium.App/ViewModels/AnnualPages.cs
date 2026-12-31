using System.Collections.ObjectModel;
using System.Globalization;
using Chitalium.App.Infrastructure;
using Chitalium.Core;
using Chitalium.Reports;
using Chitalium.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace Chitalium.App.ViewModels;

// ---------------------------------------------------------------- Зали и наеми

public partial class HallsViewModel(IShell shell, ILogger<HallsViewModel> log, HallService halls, SettingsService settings, IClock clock)
    : ListEditorViewModel<HallBooking>(shell, log)
{
    private static readonly CultureInfo Bg = CultureInfo.GetCultureInfo("bg-BG");
    public override string Title => "Зали и наеми";

    public IReadOnlyList<Option<BookingKind>> KindOptions { get; } =
        Enum.GetValues<BookingKind>().Select(k => new Option<BookingKind>(k, k.Text())).ToList();
    public IReadOnlyList<Option<CashAccount>> AccountOptions { get; } =
        [new(CashAccount.Cash, "В брой (каса)"), new(CashAccount.Bank, "По банковата сметка")];
    public IReadOnlyList<Option<int>> RangeOptions { get; } =
        [new(7, "Една седмица"), new(14, "Две седмици"), new(31, "Един месец"), new(92, "Три месеца")];
    public ObservableCollection<Option<int?>> HallFilterOptions { get; } = [];
    public ObservableCollection<Hall> HallList { get; } = [];
    public ObservableCollection<Hall> ActiveHalls { get; } = [];
    public ObservableCollection<HallBooking> Unpaid { get; } = [];

    [ObservableProperty] private DateTime _from = Monday(clock.Today);
    [ObservableProperty] private int _rangeDays = 14;
    [ObservableProperty] private int? _hallFilter;
    [ObservableProperty] private string _summaryText = "";

    // форма: дата и часове отделно
    [ObservableProperty] private DateTime? _editDate;
    [ObservableProperty] private string _editFrom = "";
    [ObservableProperty] private string _editTo = "";
    [ObservableProperty] private string _priceHint = "";
    [ObservableProperty] private BookingKind _editKind;
    [ObservableProperty] private int _editHallId;
    [ObservableProperty] private string _editPrice = "";

    // повторение
    [ObservableProperty] private DateTime? _repeatUntil;

    // плащане
    [ObservableProperty] private bool _isPaying;
    [ObservableProperty] private DateTime? _payDate;
    [ObservableProperty] private CashAccount _payAccount = CashAccount.Cash;
    [ObservableProperty] private string _payDocument = "";

    // управление на залите
    [ObservableProperty] private bool _isManagingHalls;
    [ObservableProperty] private Hall? _selectedHall;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHallEditing), nameof(CanRemoveHall))]
    private Hall? _hallEditing;
    public bool HasHallEditing => HallEditing is not null;
    [ObservableProperty] private string _hallRateText = "";
    [ObservableProperty] private string _hallCapacityText = "";
    public bool CanRemoveHall => CanEdit && HallEditing is { Id: > 0 };

    partial void OnHallEditingChanged(Hall? value) => TrackSide(value);

    // Цената и местата се въвеждат като текст; отразяват се и в записа, за да се усети незаписаната промяна.
    partial void OnHallRateTextChanged(string value)
    {
        var rate = 0m;
        if (HallEditing is { } h && (string.IsNullOrWhiteSpace(value) || Years.TryMoney(value, out rate)) && h.HourlyRate != rate) h.HourlyRate = rate;
    }

    partial void OnHallCapacityTextChanged(string value)
    {
        if (HallEditing is { } h) h.Capacity = int.TryParse(value.Trim(), out var c) ? c : null;
    }

    private bool _syncing;

    public DateTime To => From.AddDays(RangeDays - 1);
    public string PeriodText => $"{From:dd.MM.yyyy} – {To:dd.MM.yyyy}";
    public bool HasHalls => ActiveHalls.Count > 0;
    public bool HasNoHalls => !HasHalls;
    public bool HasUnpaid => Unpaid.Count > 0;
    public string UnpaidText => $"Неплатени наеми: {Unpaid.Count} за {ReportService.Money(Unpaid.Sum(b => b.Price))} €";

    public bool EditingIsRental => EditKind == BookingKind.Rental;
    public bool EditingIsPaid => Editing?.IsPaid == true;
    public bool EditingPriceEditable => Editing is { IsPaid: false };
    public bool CanPay => CanEdit && Editing is { Id: > 0, IsPaid: false, Kind: BookingKind.Rental, Price: > 0 } && !HasUnsavedChanges;
    public bool CanCancelPayment => CanEdit && Editing is { Id: > 0, IsPaid: true };
    public bool ShowPayHint => CanEdit && Editing is { IsPaid: false } && !CanPay;
    public bool CanRepeat => CanEdit && Editing is { Id: > 0 };
    public string PaidText => Editing is { PaidOn: { } p } ? $"Платено на {p:dd.MM.yyyy} г. – приходът е в касовата книга (категория „{HallService.RentCategory}“)." : "";

    private static DateTime Monday(DateTime d) => d.Date.AddDays(-(((int)d.DayOfWeek + 6) % 7));

    partial void OnFromChanged(DateTime value) => PeriodChanged();
    partial void OnRangeDaysChanged(int value) => PeriodChanged();
    partial void OnHallFilterChanged(int? value) => _ = ReloadAsync();

    private void PeriodChanged()
    {
        OnPropertyChanged(nameof(To));
        OnPropertyChanged(nameof(PeriodText));
        _ = ReloadAsync();
    }

    [RelayCommand] private void PrevPeriod() => From = From.AddDays(-RangeDays);
    [RelayCommand] private void NextPeriod() => From = From.AddDays(RangeDays);
    [RelayCommand] private void ThisWeek() => From = Monday(clock.Today);

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        await LoadHallsAsync();
        if (parameter is int id && await halls.GetAsync(id) is { } b)
        {
            From = Monday(b.Start);
            await SelectByIdAsync(id);
        }
        else await ReloadAsync();
    }

    private async Task LoadHallsAsync()
    {
        var all = await halls.HallsAsync(includeInactive: true);
        var filter = HallFilter;
        HallList.Clear();
        ActiveHalls.Clear();
        foreach (var h in all)
        {
            HallList.Add(h);
            if (h.IsActive) ActiveHalls.Add(h);
        }
        HallFilterOptions.Sync([new(null, "Всички зали"), .. all.Where(h => h.IsActive).Select(h => new Option<int?>(h.Id, h.Name))]);
        OnPropertyChanged(nameof(EditHallId)); // залите в списъка са нови обекти – показва отново избраната
        HallFilter = filter is { } f && all.Any(h => h.Id == f) ? filter : null;
        OnPropertyChanged(nameof(HasHalls));
        OnPropertyChanged(nameof(HasNoHalls));
    }

    protected override async Task<IEnumerable<HallBooking>> LoadAsync()
    {
        var list = await halls.BookingsAsync(From, To, HallFilter, SearchText);
        Unpaid.Clear();
        foreach (var u in await halls.UnpaidAsync()) Unpaid.Add(u);
        OnPropertyChanged(nameof(HasUnpaid));
        OnPropertyChanged(nameof(UnpaidText));
        var rentals = list.Where(b => b.IsRental).ToList();
        SummaryText = $"{PeriodText}: {list.Count} резервации, {list.Sum(b => b.Hours).ToString("0.#", Bg)} часа · наеми {rentals.Count} за {ReportService.Money(rentals.Sum(b => b.Price))} €";
        return list;
    }

    protected override HallBooking CreateNew()
    {
        var start = clock.Today.AddDays(1).AddHours(18);
        var hall = HallFilter is { } id ? ActiveHalls.FirstOrDefault(h => h.Id == id) : ActiveHalls.FirstOrDefault();
        return new HallBooking { HallId = hall?.Id ?? 0, Hall = hall, Start = start, End = start.AddHours(2), Kind = BookingKind.Internal };
    }

    protected override HallBooking Clone(HallBooking b) => new()
    {
        Id = b.Id, HallId = b.HallId, Hall = b.Hall, Start = b.Start, End = b.End, Kind = b.Kind, Title = b.Title, Organizer = b.Organizer,
        Phone = b.Phone, Price = b.Price, PaidOn = b.PaidOn, Notes = b.Notes, CreatedAt = b.CreatedAt, UpdatedAt = b.UpdatedAt
    };

    protected override void AttachEditor(HallBooking item)
    {
        _syncing = true;
        EditDate = item.Start.Date;
        EditFrom = item.Start.ToString("HH:mm");
        EditTo = item.End.ToString("HH:mm");
        EditKind = item.Kind;
        EditHallId = item.HallId;
        EditPrice = item.Price == 0 ? "" : item.Price.ToString("0.00", Bg);
        _syncing = false;
        IsPaying = false;
        RepeatUntil = null;
        RefreshEditor();
    }

    partial void OnEditKindChanged(BookingKind value)
    {
        if (_syncing || Editing is null) return;
        Editing.Kind = value;
        RefreshEditor();
    }

    partial void OnEditHallIdChanged(int value)
    {
        if (_syncing || Editing is null) return;
        Editing.HallId = value;
        Editing.Hall = HallList.FirstOrDefault(h => h.Id == value);
        RefreshEditor();
    }

    partial void OnEditPriceChanged(string value)
    {
        if (_syncing || Editing is null) return;
        if (string.IsNullOrWhiteSpace(value)) Editing.Price = 0;
        else if (Years.TryMoney(value, out var p)) Editing.Price = p;
        OnPropertyChanged(nameof(CanPay));
    }

    private void RefreshEditor()
    {
        foreach (var p in new[] { nameof(EditingIsRental), nameof(EditingIsPaid), nameof(EditingPriceEditable), nameof(CanPay), nameof(ShowPayHint), nameof(CanCancelPayment), nameof(CanRepeat), nameof(PaidText) })
            OnPropertyChanged(p);
        UpdatePriceHint();
    }

    partial void OnEditDateChanged(DateTime? value) => SyncTimes();
    partial void OnEditFromChanged(string value) => SyncTimes();
    partial void OnEditToChanged(string value) => SyncTimes();

    private void SyncTimes()
    {
        if (_syncing || Editing is not { } b || EditDate is not { } d) return;
        if (HallService.TryParseTime(EditFrom, out var f)) b.Start = d.Date + f;
        if (HallService.TryParseTime(EditTo, out var t))
        {
            // Край преди началото (напр. 20:00–02:00) – резервацията продължава след полунощ.
            var start = HallService.TryParseTime(EditFrom, out var from) ? from : TimeSpan.Zero;
            b.End = d.Date + t + (t < start ? TimeSpan.FromDays(1) : TimeSpan.Zero);
        }
        UpdatePriceHint();
        OnPropertyChanged(nameof(CanPay));
        OnPropertyChanged(nameof(ShowPayHint));
    }

    private void UpdatePriceHint()
    {
        var hall = Editing is { } b ? HallList.FirstOrDefault(h => h.Id == b.HallId) : null;
        PriceHint = Editing is { Kind: BookingKind.Rental } e && hall is { HourlyRate: > 0 } && e.End > e.Start
            ? $"По тарифата на залата ({ReportService.Money(hall.HourlyRate)} €/час): {ReportService.Money(HallService.SuggestedPrice(hall, e.Start, e.End))} €"
            : "";
    }

    [RelayCommand]
    private void ApplySuggestedPrice()
    {
        if (Editing is not { IsPaid: false } b) return;
        var hall = HallList.FirstOrDefault(h => h.Id == b.HallId);
        if (hall is null || b.End <= b.Start) return;
        EditPrice = HallService.SuggestedPrice(hall, b.Start, b.End).ToString("0.00", Bg);
    }

    protected override Task<HallBooking> SaveItemAsync(HallBooking item)
    {
        if (EditDate is null) throw new ValidationException("Изберете дата.");
        if (!HallService.TryParseTime(EditFrom, out _) || !HallService.TryParseTime(EditTo, out _)) throw new ValidationException("Въведете часовете във вида 18:00.");
        if (EditKind == BookingKind.Rental && !string.IsNullOrWhiteSpace(EditPrice) && !Years.TryMoney(EditPrice, out _))
            throw new ValidationException("Цената е невалидна (напр. 40 или 37,50).");
        SyncTimes();
        return halls.SaveBookingAsync(item);
    }

    protected override Task DeleteItemAsync(HallBooking item) => halls.DeleteBookingAsync(item.Id);
    protected override string Describe(HallBooking b) => $"{b.HallName}, {b.TimeText}: {b.Title}";

    [RelayCommand]
    private async Task RepeatAsync()
    {
        if (Editing is not { Id: > 0 } b) return;
        if (RepeatUntil is not { } until)
        {
            Dialogs.Warn("Изберете до коя дата да се повтаря резервацията.");
            return;
        }
        if (HasUnsavedChanges)
        {
            Dialogs.Error("Първо запазете промените по резервацията.");
            return;
        }
        (int Created, List<DateTime> Skipped) result = (0, []);
        if (await RunAsync(async () => result = await halls.RepeatWeeklyAsync(b.Id, until)))
        {
            var msg = $"Създадени са {result.Created} резервации всяка седмица до {until:dd.MM.yyyy}.";
            if (result.Skipped.Count > 0)
                Dialogs.Warn(msg + "\n\nПропуснати поради заетост на залата: " + string.Join(", ", result.Skipped.Select(d => d.ToString("dd.MM"))) + ".");
            else Shell.Toast(msg);
            RepeatUntil = null;
            await ReloadAsync();
        }
    }

    [RelayCommand]
    private void StartPay()
    {
        if (HasUnsavedChanges)
        {
            Dialogs.Error("Първо запазете промените по резервацията, после отбележете плащането.");
            return;
        }
        if (!CanPay) return;
        PayDate = clock.Today;
        PayAccount = CashAccount.Cash;
        PayDocument = "";
        IsPaying = true;
    }

    [RelayCommand] private void CancelPay() => IsPaying = false;

    [RelayCommand]
    private async Task ConfirmPayAsync()
    {
        if (Editing is not { Id: > 0 } b || PayDate is not { } date) return;
        if (HasUnsavedChanges)
        {
            Dialogs.Error("Резервацията е променена след отварянето на плащането. Запазете я и опитайте отново.");
            return;
        }
        if (await RunAsync(() => halls.PayAsync(b.Id, date, PayAccount, PayDocument), "Наемът е платен и записан в касовата книга."))
        {
            IsPaying = false;
            await ReloadAsync();
            if (Items.FirstOrDefault(i => i.Id == b.Id) is { } fresh) BeginEdit(Clone(fresh));
        }
    }

    [RelayCommand]
    private async Task CancelPaymentAsync()
    {
        if (Editing is not { Id: > 0, IsPaid: true } b) return;
        if (!Dialogs.Confirm($"Да бъде ли анулирано плащането на наема ({ReportService.Money(b.Price)} €) и приходът в касовата книга?", "Анулиране", true, "Анулирай")) return;
        if (await RunAsync(() => halls.CancelPaymentAsync(b.Id), "Плащането е анулирано."))
        {
            await ReloadAsync();
            if (Items.FirstOrDefault(i => i.Id == b.Id) is { } fresh) BeginEdit(Clone(fresh));
        }
    }

    [RelayCommand]
    private async Task OpenUnpaidAsync(HallBooking? b)
    {
        if (b is null) return;
        // Филтърът по зала или търсенето може да скриват точно този наем.
        HallFilter = null;
        SearchText = "";
        From = Monday(b.Start);
        await SelectByIdAsync(b.Id);
    }

    [RelayCommand]
    private async Task ExportAsync()
    {
        var file = Dialogs.SaveFile($"График на залите {From:dd.MM.yyyy}-{To:dd.MM.yyyy}.xlsx", "Excel|*.xlsx");
        if (file is null) return;
        await RunAsync(async () =>
        {
            var org = await OrganizationInfo.LoadAsync(settings);
            var list = Items.ToList();
            var (from, to) = (From, To);
            await Task.Run(() => AnnualExports.Bookings(list, org, from, to, file));
            Dialogs.OpenPath(file);
        }, "Графикът е експортиран.");
    }

    // ---- зали

    [RelayCommand]
    private void ManageHalls()
    {
        IsManagingHalls = !IsManagingHalls;
        if (IsManagingHalls && HallEditing is null) EditHall(SelectedHall ?? HallList.FirstOrDefault() ?? new Hall());
    }

    partial void OnSelectedHallChanged(Hall? value)
    {
        if (value is null || value.Id == HallEditing?.Id && !_reloadHall) return;
        if (_reloadHall || ConfirmReplaceSide()) EditHall(value);
    }

    private bool _reloadHall;

    private void EditHall(Hall h)
    {
        HallEditing = new Hall { Id = h.Id, Name = h.Name, Capacity = h.Capacity, HourlyRate = h.HourlyRate, IsActive = h.IsActive, Notes = h.Notes };
        HallRateText = h.HourlyRate == 0 ? "" : h.HourlyRate.ToString("0.00", Bg);
        HallCapacityText = h.Capacity?.ToString() ?? "";
    }

    [RelayCommand]
    private void NewHall()
    {
        if (!ConfirmReplaceSide()) return;
        SelectedHall = null;
        EditHall(new Hall());
    }

    [RelayCommand]
    private async Task SaveHallAsync()
    {
        if (HallEditing is not { } h) return;
        var rate = 0m;
        if (!string.IsNullOrWhiteSpace(HallRateText) && !Years.TryMoney(HallRateText, out rate))
        {
            Dialogs.Error("Цената на час е невалидна (напр. 15 или 12,50).");
            return;
        }
        int? cap = null;
        if (!string.IsNullOrWhiteSpace(HallCapacityText))
        {
            if (!int.TryParse(HallCapacityText.Trim(), out var c) || c < 0)
            {
                Dialogs.Error("Местата трябва да са цяло положително число.");
                return;
            }
            cap = c;
        }
        h.HourlyRate = rate;
        h.Capacity = cap;
        Hall? saved = null;
        if (await RunAsync(async () => saved = await halls.SaveHallAsync(h), "Залата е записана."))
        {
            await LoadHallsAsync();
            _reloadHall = true;
            SelectedHall = HallList.FirstOrDefault(x => x.Id == saved!.Id);
            _reloadHall = false;
            await ReloadAsync();
        }
    }

    [RelayCommand]
    private async Task DeleteHallAsync()
    {
        if (HallEditing is not { Id: > 0 } h) return;
        if (!Dialogs.Confirm($"Да бъде ли изтрита зала „{h.Name}“?", "Изтриване", true, "Изтрий")) return;
        if (await RunAsync(() => halls.DeleteHallAsync(h.Id), "Залата е изтрита."))
        {
            HallEditing = null;
            await LoadHallsAsync();
        }
    }
}

// ---------------------------------------------------------------- Доброволен труд

public partial class VolunteersViewModel(IShell shell, ILogger<VolunteersViewModel> log, VolunteerService volunteers, ActivityService activities,
    ChitalishteDocuments documents, SettingsService settings, IClock clock) : ListEditorViewModel<VolunteerWork>(shell, log)
{
    private static readonly CultureInfo Bg = CultureInfo.GetCultureInfo("bg-BG");
    public override string Title => "Доброволен труд";

    public ObservableCollection<string> Names { get; } = [];
    public ObservableCollection<Option<int?>> EventOptions { get; } = [];
    public ObservableCollection<VolunteerTotal> Totals { get; } = [];

    [ObservableProperty] private DateTime? _from = new DateTime(clock.Today.Year, 1, 1);
    [ObservableProperty] private DateTime? _to = clock.Today;
    [ObservableProperty] private string _summaryText = "";
    [ObservableProperty] private string _hoursText = "";
    [ObservableProperty] private VolunteerTotal? _selectedTotal;

    private DateTime FromDate => (From ?? new DateTime(clock.Today.Year, 1, 1)).Date;
    private DateTime ToDate => (To is { } t && t.Date < clock.Today ? t : clock.Today).Date; // трудът не може да е в бъдещето

    partial void OnFromChanged(DateTime? value) => _ = ReloadAsync();
    partial void OnToChanged(DateTime? value) => _ = ReloadAsync();
    partial void OnHoursTextChanged(string value)
    {
        if (Editing is { } w && Years.TryMoney(value, out var h)) w.Hours = h;
    }

    [RelayCommand]
    private void ThisYear()
    {
        From = new DateTime(clock.Today.Year, 1, 1);
        To = clock.Today;
    }

    [RelayCommand]
    private void LastYear()
    {
        From = new DateTime(clock.Today.Year - 1, 1, 1);
        To = new DateTime(clock.Today.Year - 1, 12, 31);
    }

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        await LoadListsAsync();
        await ReloadAsync();
    }

    private async Task LoadListsAsync()
    {
        Names.Sync(await volunteers.NamesAsync());
        var events = (await activities.EventsAsync(clock.Today.Year)).Concat(await activities.EventsAsync(clock.Today.Year - 1));
        EventOptions.Sync([new(null, "— без връзка с проява —"), .. events.OrderByDescending(e => e.Date).Select(e => new Option<int?>(e.Id, $"{e.Date:dd.MM.yyyy} {e.Title}"))]);
    }

    protected override async Task<IEnumerable<VolunteerWork>> LoadAsync()
    {
        var list = await volunteers.SearchAsync(SearchText, FromDate, ToDate);
        Totals.Clear();
        foreach (var t in await volunteers.TotalsAsync(FromDate, ToDate)) Totals.Add(t);
        SummaryText = $"{FromDate:dd.MM.yyyy} – {ToDate:dd.MM.yyyy}: {Totals.Count} доброволци, {Totals.Sum(t => t.Hours).ToString("0.##", Bg)} часа" +
                      (string.IsNullOrWhiteSpace(SearchText) ? "" : $" · по търсенето: {list.Count} записа");
        return list;
    }

    protected override VolunteerWork CreateNew() => new() { Date = clock.Today, Hours = 2 };

    protected override VolunteerWork Clone(VolunteerWork w) => new()
    {
        Id = w.Id, Date = w.Date, VolunteerName = w.VolunteerName, Hours = w.Hours, Activity = w.Activity, EventId = w.EventId, Notes = w.Notes,
        CreatedAt = w.CreatedAt, SearchText = w.SearchText
    };

    protected override void AttachEditor(VolunteerWork item)
    {
        HoursText = item.Hours.ToString("0.##", Bg);
        AcceptSnapshot();
    }

    protected override async Task<VolunteerWork> SaveItemAsync(VolunteerWork item)
    {
        if (!Years.TryMoney(HoursText, out var h)) throw new ValidationException("Въведете часовете като число (напр. 2 или 1,5).");
        item.Hours = h;
        var saved = await volunteers.SaveAsync(item);
        if (!Names.Contains(saved.VolunteerName)) await LoadListsAsync();
        return saved;
    }

    protected override Task DeleteItemAsync(VolunteerWork item) => volunteers.DeleteAsync(item.Id);
    protected override string Describe(VolunteerWork w) => $"{w.VolunteerName}, {w.Date:dd.MM.yyyy}, {w.Hours.ToString("0.##", Bg)} ч.";

    [RelayCommand]
    private async Task ExportAsync()
    {
        var file = Dialogs.SaveFile($"Доброволен труд {FromDate:dd.MM.yyyy}-{ToDate:dd.MM.yyyy}.xlsx", "Excel|*.xlsx");
        if (file is null) return;
        await RunAsync(async () =>
        {
            var org = await OrganizationInfo.LoadAsync(settings);
            var (from, to) = (FromDate, ToDate);
            var all = await volunteers.SearchAsync(null, from, to);
            var totals = Totals.ToList();
            await Task.Run(() => AnnualExports.Volunteers(totals, all, org, from, to, file));
            Dialogs.OpenPath(file);
        }, "Справката е експортирана.");
    }

    [RelayCommand]
    private async Task CertificateAsync(VolunteerTotal? total)
    {
        var name = (total ?? SelectedTotal)?.Name ?? Editing?.VolunteerName;
        if (string.IsNullOrWhiteSpace(name))
        {
            Dialogs.Error("Изберете доброволец от таблицата с часовете.");
            return;
        }
        await RunAsync(async () =>
        {
            var work = await volunteers.ForVolunteerAsync(name, FromDate, ToDate);
            var file = await documents.VolunteerCertificateAsync(name, work, FromDate, ToDate);
            Dialogs.OpenPath(file);
        }, "Удостоверението е създадено в Word.");
    }
}

// ---------------------------------------------------------------- Отчет към НСИ

public sealed partial class NsiManualValue(NsiManualField field, string value) : ObservableObject
{
    public NsiManualField Field { get; } = field;
    public string Section => Field.Section;
    public string Label => Field.Label;
    [ObservableProperty] private string _value = value;
}

public partial class NsiReportViewModel(IShell shell, ILogger<NsiReportViewModel> log, NsiReportService nsi, SettingsService settings, IClock clock)
    : ViewModelBase(shell, log)
{
    public override string Title => "Отчет към НСИ";

    public ObservableCollection<int> YearOptions { get; } = [];
    public ObservableCollection<NsiSection> Sections { get; } = [];
    public ObservableCollection<NsiManualValue> ManualValues { get; } = [];

    [ObservableProperty] private int _year = clock.Today.Month <= 3 ? clock.Today.Year - 1 : clock.Today.Year;
    [ObservableProperty] private bool _isEditingManual;

    private string _savedManual = "";
    private bool _loading;

    public override bool HasUnsavedChanges => IsEditingManual && CanEdit && ManualSignature() != _savedManual;

    private string ManualSignature() => string.Join("|", ManualValues.Select(v => v.Value.Trim()));

    private int _shownYear;

    partial void OnYearChanged(int value)
    {
        if (_loading || value == _shownYear) return;
        if (HasUnsavedChanges && !Dialogs.Confirm($"Ръчните данни за {_shownYear} г. не са запазени. Да бъдат ли отхвърлени?", "Незаписани промени", true, "Отхвърли"))
        {
            _loading = true;
            Year = _shownYear;
            _loading = false;
            return;
        }
        IsEditingManual = false;
        _ = LoadAsync();
    }

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        _loading = true;
        YearOptions.Clear();
        for (var y = clock.Today.Year; y >= clock.Today.Year - 5; y--) YearOptions.Add(y);
        _loading = false;
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        BeginBusy();
        try
        {
            var report = await nsi.BuildAsync(Year);
            Sections.Clear();
            foreach (var s in report.Sections) Sections.Add(s);
            var values = await nsi.ManualValuesAsync(Year);
            ManualValues.Clear();
            foreach (var f in NsiReportService.ManualFields) ManualValues.Add(new NsiManualValue(f, values.GetValueOrDefault(f.Key) ?? ""));
            _savedManual = ManualSignature();
            _shownYear = Year;
        }
        catch (Exception ex)
        {
            Log.LogError(ex, "Грешка при изготвяне на отчета към НСИ");
            Dialogs.Error(ErrorMessage.Describe(ex));
        }
        finally
        {
            EndBusy();
        }
    }

    [RelayCommand] private void EditManual() => IsEditingManual = true;

    [RelayCommand]
    private async Task CancelManualAsync()
    {
        IsEditingManual = false;
        await LoadAsync();
    }

    [RelayCommand]
    private async Task SaveManualAsync()
    {
        var values = ManualValues.ToDictionary(v => v.Field.Key, v => v.Value);
        if (await RunAsync(() => nsi.SaveManualValuesAsync(Year, values), "Данните са записани."))
        {
            IsEditingManual = false;
            await LoadAsync();
        }
    }

    [RelayCommand]
    private async Task ExportAsync()
    {
        var file = Dialogs.SaveFile($"Данни за НСИ {Year}.xlsx", "Excel|*.xlsx");
        if (file is null) return;
        await RunAsync(async () =>
        {
            var org = await OrganizationInfo.LoadAsync(settings);
            var report = await nsi.BuildAsync(Year);
            await Task.Run(() => AnnualExports.Nsi(report, org, file));
            Dialogs.OpenPath(file);
        }, "Справката за НСИ е експортирана.");
    }

    [RelayCommand] private void OpenNsi() => Dialogs.OpenUrl("https://www.nsi.bg/");
}
