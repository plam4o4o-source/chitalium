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

public record MeetingNavigation(int? DecisionId = null, bool ShowComposition = false);

public record ActivitiesNavigation(int? ReportYear = null);

internal static class Years
{
    public static List<int> Around(int year) => Enumerable.Range(year - 6, 8).Reverse().ToList();

    public static bool TryMoney(string text, out decimal value) =>
        decimal.TryParse(text.Replace(" ", "").Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out value);
}

// ---------------------------------------------------------------- Членове и членски внос

public partial class MembersViewModel(IShell shell, ILogger<MembersViewModel> log, MemberService members, ReportService reports, IClock clock,
    MemberCardService cards, MemberCardSync cardSync, SettingsService settings)
    : ListEditorViewModel<Member>(shell, log)
{
    // Електронна членска карта (само ако модулът е активиран с код)
    [ObservableProperty] private bool _cardActivated;
    [ObservableProperty] private bool _hasConsent;
    [ObservableProperty] private bool _hasPin;
    [ObservableProperty] private string _accessText = "";
    [ObservableProperty] private DateTime? _consentDate;
    [ObservableProperty] private string _guardianName = "";
    public bool ShowCard => CardActivated && Editing is { Id: > 0 } && !EditingHasLeft;
    partial void OnCardActivatedChanged(bool value) => OnPropertyChanged(nameof(ShowCard));

    public override string Title => "Членове и членски внос";
    public IReadOnlyList<Option<MemberKind>> KindOptions => Options.MemberKinds;
    public IReadOnlyList<Option<MemberFilter>> FilterOptions { get; } =
    [
        new(MemberFilter.Active, "Всички членове"), new(MemberFilter.Unpaid, "Неплатили за годината"),
        new(MemberFilter.Paid, "Платили за годината"), new(MemberFilter.Left, "Отписани"), new(MemberFilter.All, "Всички, вкл. отписани")
    ];
    public List<int> YearOptions { get; } = Years.Around(clock.Today.Year);
    public ObservableCollection<DuesPayment> Payments { get; } = [];

    [ObservableProperty] private MemberFilter _filter = MemberFilter.Active;
    [ObservableProperty] private int _year = clock.Today.Year;
    [ObservableProperty] private string _summaryText = "";
    [ObservableProperty] private string _duesAmount = "";

    // Плащане на членски внос за избрания член
    [ObservableProperty] private int _payYear = clock.Today.Year;
    [ObservableProperty] private string _payAmount = "";
    [ObservableProperty] private DateTime? _payDate = clock.Today;
    [ObservableProperty] private string _payReceipt = "";
    [ObservableProperty] private bool _payByBank;

    public bool CanRemove => CanDelete && IsAdmin;
    public bool CanPay => CanEdit && Editing is { Id: > 0 } && HasUnsavedChanges == false;
    public bool EditingHasLeft => Editing?.LeftOn is not null;

    partial void OnFilterChanged(MemberFilter value) => _ = ReloadAsync();
    partial void OnYearChanged(int value)
    {
        PayYear = value;
        _ = ReloadAsync();
    }

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        CardActivated = await cards.IsActivatedAsync();
        var amount = await members.DefaultDuesAsync();
        DuesAmount = amount > 0 ? amount.ToString("0.00", CultureInfo.GetCultureInfo("bg-BG")) : "";
        if (parameter is int id) await SelectByIdAsync(id);
        else await ReloadAsync();
    }

    protected override async Task<IEnumerable<Member>> LoadAsync()
    {
        var list = await members.SearchAsync(SearchText, Filter, Year);
        var s = await members.SummaryAsync(Year);
        SummaryText = $"{s.Active} членове · платили за {Year} г.: {s.Paid}, неплатили: {s.Unpaid} · събрани {ReportService.Money(s.Collected)} €";
        return list;
    }

    protected override Member CreateNew() => new() { JoinedOn = clock.Today, Kind = MemberKind.Regular };

    protected override Member Clone(Member m) => new()
    {
        Id = m.Id, Number = m.Number, FullName = m.FullName, Kind = m.Kind, Address = m.Address, Phone = m.Phone, Email = m.Email,
        JoinedOn = m.JoinedOn, LeftOn = m.LeftOn, LeftReason = m.LeftReason, Notes = m.Notes, CreatedAt = m.CreatedAt, UpdatedAt = m.UpdatedAt,
        PaidForYear = m.PaidForYear
    };

    protected override async Task<Member> SaveItemAsync(Member item)
    {
        var saved = await members.SaveAsync(item);
        cardSync.Kick(); // отписан член или ново име – мостът се обновява веднага
        return saved;
    }

    protected override async Task DeleteItemAsync(Member item)
    {
        await members.DeleteAsync(item.Id);
        cardSync.Kick();
    }
    protected override string Describe(Member item) => $"№ {item.Number} {item.FullName}";

    protected override void AttachEditor(Member item)
    {
        Payments.Clear();
        PayYear = Year;
        PayDate = clock.Today;
        PayReceipt = "";
        PayAmount = DuesAmount;
        OnPropertyChanged(nameof(CanRemove));
        OnPropertyChanged(nameof(CanPay));
        OnPropertyChanged(nameof(EditingHasLeft));
        OnPropertyChanged(nameof(ShowCard));
        HasConsent = HasPin = false;
        AccessText = "";
        ConsentDate = clock.Today;
        GuardianName = "";
        if (item.Id > 0)
        {
            _ = LoadPaymentsAsync(item.Id);
            if (CardActivated) _ = LoadAccessAsync(item.Id);
        }
    }

    private async Task LoadAccessAsync(int id)
    {
        var a = await cards.GetAccessAsync(id);
        if (Editing?.Id != id) return;
        HasConsent = a.HasConsent;
        HasPin = a.HasPin;
        ConsentDate = a.ConsentOn ?? clock.Today;
        GuardianName = a.Guardian ?? "";
        AccessText = !a.HasConsent
            ? "Няма записано съгласие – членът не може да ползва картата в приложението."
            : $"Съгласие от {a.ConsentOn:dd.MM.yyyy}" + (a.Guardian is { } g ? $" (дадено от {g})" : "") + $", записано от {a.RecordedBy}. " +
              (a.HasPin ? $"ПИН издаден на {a.PinIssuedOn:dd.MM.yyyy}." : "ПИН още не е издаден.");
    }

    [RelayCommand]
    private async Task RecordConsentAsync()
    {
        if (Editing is not { Id: > 0 } m) return;
        if (ConsentDate is null)
        {
            Dialogs.Error("Изберете датата на писменото съгласие.");
            return;
        }
        if (await RunAsync(() => cards.RecordConsentAsync(m.Id, ConsentDate.Value, GuardianName), "Съгласието е записано."))
        {
            await LoadAccessAsync(m.Id);
            cardSync.Kick();
        }
    }

    /// <summary>Декларация за съгласие с имената и номера на члена – за подпис преди „Запиши съгласието“.</summary>
    [RelayCommand]
    private async Task PrintConsentAsync()
    {
        if (Editing is not { Id: > 0 } m) return;
        try
        {
            ConsentForm.Print(await OrganizationInfo.LoadAsync(settings), m.Number, m.FullName);
        }
        catch (Exception ex)
        {
            Dialogs.Error("Печатът е неуспешен: " + ErrorMessage.Describe(ex));
        }
    }

    [RelayCommand]
    private async Task WithdrawConsentAsync()
    {
        if (Editing is not { Id: > 0 } m) return;
        if (!Dialogs.Confirm($"Съгласието на {m.FullName} ще бъде оттеглено, ПИН-ът – изтрит, а картата в приложението спира да работи при следващата синхронизация.",
                "Оттегляне на съгласието", true, "Оттегли")) return;
        if (await RunAsync(() => cards.WithdrawConsentAsync(m.Id), "Съгласието е оттеглено."))
        {
            await LoadAccessAsync(m.Id);
            cardSync.Kick();
        }
    }

    [RelayCommand]
    private async Task IssuePinAsync()
    {
        if (Editing is not { Id: > 0 } m) return;
        if (HasPin && !Dialogs.Confirm("Ще бъде издаден нов ПИН. Старият спира да важи и членът ще трябва да влезе отново в приложението.",
                "Нов ПИН", false, "Издай нов")) return;
        string? pin = null;
        if (!await RunAsync(async () => pin = await cards.IssuePinAsync(m.Id))) return;
        await LoadAccessAsync(m.Id);
        cardSync.Kick();
        var text = $"ПИН за {m.FullName} (членски № {m.Number}):\n\n{pin}\n\nПИН-ът се показва само сега и не се пази в програмата. " +
                   "Дайте го лично на члена или отпечатайте бележка.";
        if (Dialogs.Confirm(text, "Издаден ПИН", false, "Печат на бележка", "Затвори"))
        {
            var org = await settings.GetAsync(SettingKeys.OrgName, "");
            try
            {
                PinSlip.Print(org, m.Number, m.FullName, pin!);
            }
            catch (Exception ex)
            {
                Dialogs.Error("Печатът е неуспешен: " + ErrorMessage.Describe(ex));
            }
        }
    }

    private async Task LoadPaymentsAsync(int id)
    {
        var list = await members.PaymentsAsync(id);
        if (Editing?.Id != id) return;
        Payments.Clear();
        foreach (var p in list) Payments.Add(p);
    }

    [RelayCommand]
    private async Task SaveDuesAmountAsync()
    {
        if (!Years.TryMoney(DuesAmount, out var v))
        {
            Dialogs.Error("Въведете сума, напр. 10,00.");
            return;
        }
        await RunAsync(() => members.SetDefaultDuesAsync(v), "Размерът на членския внос е запазен.");
    }

    [RelayCommand]
    private async Task PayAsync()
    {
        if (Editing is not { Id: > 0 } m) return;
        if (HasUnsavedChanges)
        {
            Dialogs.Error("Първо запазете промените по данните на члена.");
            return;
        }
        if (!Years.TryMoney(PayAmount, out var amount))
        {
            Dialogs.Error("Въведете платената сума, напр. 10,00.");
            return;
        }
        if (PayDate is null)
        {
            Dialogs.Error("Изберете дата на плащане.");
            return;
        }
        if (await RunAsync(() => members.PayAsync(m.Id, PayYear, amount, PayDate.Value, PayReceipt, PayByBank ? CashAccount.Bank : CashAccount.Cash), $"Членският внос за {PayYear} г. е отбелязан."))
        {
            cardSync.Kick();
            PayReceipt = "";
            await ReloadAsync();
            await LoadPaymentsAsync(m.Id);
        }
    }

    [RelayCommand]
    private async Task RemovePaymentAsync(DuesPayment? p)
    {
        if (p is null || Editing is not { Id: > 0 } m) return;
        if (!Dialogs.Confirm($"Да бъде ли анулирано плащането за {p.Year} г. ({p.Amount:N2} €)?", "Анулиране", true, "Анулирай")) return;
        if (await RunAsync(() => members.RemovePaymentAsync(p.Id), "Плащането е анулирано."))
        {
            cardSync.Kick();
            await ReloadAsync();
            await LoadPaymentsAsync(m.Id);
        }
    }

    [RelayCommand]
    private async Task ExportAsync()
    {
        var file = Dialogs.SaveFile($"Книга на членовете {clock.Today:yyyy-MM-dd}.xlsx", "Excel|*.xlsx");
        if (file is null) return;
        await RunAsync(async () =>
        {
            var table = await reports.BuildAsync(ReportKind.Members, clock.Today, clock.Today);
            await Task.Run(() => ReportService.ExportXlsx(table, file));
            Dialogs.OpenPath(file);
        }, "Книгата на членовете е експортирана.");
    }

    [RelayCommand]
    private async Task PrintAsync()
    {
        await RunAsync(async () =>
        {
            var table = await reports.BuildAsync(ReportKind.Members, clock.Today, clock.Today);
            var file = Path.Combine(Path.GetTempPath(), $"chitalium-members-{Guid.NewGuid():N}.html");
            ReportService.ExportHtml(table, file);
            Dialogs.OpenPath(file);
        });
    }
}

// ---------------------------------------------------------------- Събрания и решения

public partial class MeetingsViewModel(IShell shell, ILogger<MeetingsViewModel> log, MeetingService meetings, ChitalishteDocuments documents, IClock clock)
    : ListEditorViewModel<Meeting>(shell, log)
{
    public override string Title => "Събрания и решения";
    public IReadOnlyList<Option<GoverningBody>> BodyOptions => Options.Bodies;
    public IReadOnlyList<Option<GoverningBody?>> BodyFilterOptions => Options.BodyFilter;
    public IReadOnlyList<Option<GoverningBody>> ElectedBodyOptions => Options.ElectedBodies;
    public IReadOnlyList<Option<MeetingStatus>> StatusOptions => Options.MeetingStatuses;
    public IReadOnlyList<Option<int?>> YearOptions { get; } =
        [new(null, "Всички години"), .. Years.Around(clock.Today.Year + 1).Select(y => new Option<int?>(y, $"{y} г."))];

    public ObservableCollection<MeetingDecision> Decisions { get; } = [];
    public ObservableCollection<BodyMember> Composition { get; } = [];

    [ObservableProperty] private GoverningBody? _bodyFilter;
    [ObservableProperty] private int? _yearFilter = clock.Today.Year;
    [ObservableProperty] private DateTime? _meetingDay;
    [ObservableProperty] private string _meetingTime = "18:00";

    // Състав на органите
    [ObservableProperty] private bool _isCompositionOpen;
    [ObservableProperty] private BodyMember? _selectedMember;
    [ObservableProperty] private BodyMember? _editingMember;

    public bool IsHeld => Editing?.Status == MeetingStatus.Held;
    public bool CanDocuments => Editing is { Id: > 0 };
    public bool CanProtocol => Editing is { Id: > 0, ProtocolNumber: not null };

    /// <summary>Състоянието на заседанието – през свойство, за да се показва/скрива веднага частта с решенията.</summary>
    public MeetingStatus EditingStatus
    {
        get => Editing?.Status ?? MeetingStatus.Planned;
        set
        {
            if (Editing is null || Editing.Status == value) return;
            Editing.Status = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsHeld));
        }
    }

    partial void OnBodyFilterChanged(GoverningBody? value) => _ = ReloadAsync();
    partial void OnYearFilterChanged(int? value) => _ = ReloadAsync();

    partial void OnMeetingDayChanged(DateTime? value) => ApplyDateTime();
    partial void OnMeetingTimeChanged(string value) => ApplyDateTime();

    private void ApplyDateTime()
    {
        if (Editing is null || MeetingDay is null) return;
        var time = TimeSpan.TryParse(MeetingTime.Replace('.', ':'), CultureInfo.InvariantCulture, out var t) && t >= TimeSpan.Zero && t < TimeSpan.FromDays(1)
            ? t : Editing.Date.TimeOfDay;
        Editing.Date = MeetingDay.Value.Date + time;
    }

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        await LoadCompositionAsync();
        switch (parameter)
        {
            case MeetingNavigation { DecisionId: { } decisionId }:
                YearFilter = null;
                await ReloadAsync();
                var meeting = Items.FirstOrDefault(m => m.Decisions.Any(d => d.Id == decisionId));
                if (meeting is not null) Selected = meeting;
                break;
            case MeetingNavigation { ShowComposition: true }:
                IsCompositionOpen = true;
                await ReloadAsync();
                break;
            default:
                await ReloadAsync();
                break;
        }
    }

    // ContinueWith(…Result) опаковаше грешката в AggregateException и потребителят виждаше неразбираемо съобщение.
    protected override async Task<IEnumerable<Meeting>> LoadAsync() => await meetings.SearchAsync(BodyFilter, YearFilter, SearchText);

    protected override Meeting CreateNew()
    {
        var day = clock.Today.AddDays(7);
        return new Meeting
        {
            Body = BodyFilter ?? GoverningBody.Board,
            Date = day.Date.AddHours(18),
            Status = MeetingStatus.Planned,
            Agenda = "1. \n2. Разни"
        };
    }

    protected override Meeting Clone(Meeting m) => new()
    {
        Id = m.Id, Body = m.Body, IsExtraordinary = m.IsExtraordinary, Date = m.Date, Place = m.Place, Agenda = m.Agenda, Status = m.Status,
        ProtocolNumber = m.ProtocolNumber, Present = m.Present, Members = m.Members, Chair = m.Chair, Secretary = m.Secretary, Notes = m.Notes,
        CreatedAt = m.CreatedAt, UpdatedAt = m.UpdatedAt,
        Decisions = m.Decisions.Select(d => new MeetingDecision
        {
            Id = d.Id, MeetingId = d.MeetingId, Number = d.Number, Text = d.Text, Vote = d.Vote, Responsible = d.Responsible, DueDate = d.DueDate, IsDone = d.IsDone
        }).ToList()
    };

    protected override string SnapshotExtra(Meeting m) => string.Join('\u001e', m.Decisions.Select(d =>
        string.Join('\u001f', d.Text, d.Vote, d.Responsible, d.DueDate?.ToString("yyyyMMdd", CultureInfo.InvariantCulture), d.IsDone)));

    protected override Task<Meeting> SaveItemAsync(Meeting item) => meetings.SaveAsync(item);
    protected override Task DeleteItemAsync(Meeting item) => meetings.DeleteAsync(item.Id);
    protected override string Describe(Meeting item) => MeetingService.Describe(item);

    protected override void AttachEditor(Meeting item)
    {
        Decisions.Clear();
        foreach (var d in item.Decisions) Decisions.Add(d);
#pragma warning disable MVVMTK0034 // нарочно без известяване: то би записало датата обратно в току-що отворения запис
        _meetingDay = item.Date.Date;
        _meetingTime = item.Date.ToString("HH:mm", CultureInfo.InvariantCulture);
#pragma warning restore MVVMTK0034
        OnPropertyChanged(nameof(MeetingDay));
        OnPropertyChanged(nameof(MeetingTime));
        OnPropertyChanged(nameof(EditingStatus));
        OnPropertyChanged(nameof(IsHeld));
        OnPropertyChanged(nameof(CanDocuments));
        OnPropertyChanged(nameof(CanProtocol));
    }

    [RelayCommand]
    private void AddDecision()
    {
        if (Editing is null || !CanEdit) return;
        if (Editing.Status != MeetingStatus.Held)
        {
            Dialogs.Error("Решения се въвеждат за проведено заседание. Изберете състояние „Проведено“.");
            return;
        }
        var d = new MeetingDecision { Number = Decisions.Count + 1 };
        Decisions.Add(d);
        Editing.Decisions.Add(d);
    }

    [RelayCommand]
    private void RemoveDecision(MeetingDecision? d)
    {
        if (d is null || Editing is null) return;
        Decisions.Remove(d);
        Editing.Decisions.Remove(d);
        for (var i = 0; i < Decisions.Count; i++) Decisions[i].Number = i + 1;
        var copy = Decisions.ToList();
        Decisions.Clear();
        foreach (var x in copy) Decisions.Add(x);
    }

    [RelayCommand]
    private Task InvitationAsync() => GenerateAsync(m => documents.InvitationAsync(m));

    [RelayCommand]
    private Task ProtocolAsync() => GenerateAsync(m => documents.ProtocolAsync(m));

    private async Task GenerateAsync(Func<Meeting, Task<string>> make)
    {
        if (Editing is not { Id: > 0 } m) return;
        if (HasUnsavedChanges)
        {
            Dialogs.Error("Първо запазете заседанието.");
            return;
        }
        await RunAsync(async () =>
        {
            var fresh = await meetings.GetAsync(m.Id) ?? m;
            Dialogs.OpenPath(await make(fresh));
        }, "Документът е създаден в папка „Generated“ и е отворен за редакция.");
    }

    // ---------- Състав на органите

    [RelayCommand]
    private void ToggleComposition() => IsCompositionOpen = !IsCompositionOpen;

    private async Task LoadCompositionAsync()
    {
        var list = await meetings.CompositionAsync();
        Composition.Clear();
        foreach (var b in list) Composition.Add(b);
    }

    public bool CanRemoveMember => EditingMember is { Id: > 0 };

    partial void OnEditingMemberChanged(BodyMember? value)
    {
        TrackSide(value);
        OnPropertyChanged(nameof(CanRemoveMember));
    }

    partial void OnSelectedMemberChanged(BodyMember? value)
    {
        if (value is null || value.Id == EditingMember?.Id || !ConfirmReplaceSide()) return;
        EditingMember = new BodyMember
        {
            Id = value.Id, Body = value.Body, Name = value.Name, Position = value.Position, MandateFrom = value.MandateFrom,
            MandateTo = value.MandateTo, Phone = value.Phone, Notes = value.Notes
        };
    }

    [RelayCommand]
    private void NewMember()
    {
        if (!CanEdit || !ConfirmReplaceSide()) return;
        SelectedMember = null;
        var last = Composition.FirstOrDefault(b => b.MandateTo is null || b.MandateTo >= clock.Today);
        EditingMember = new BodyMember
        {
            Body = GoverningBody.Board, Position = "Член",
            MandateFrom = last?.MandateFrom ?? clock.Today, MandateTo = last?.MandateTo
        };
    }

    [RelayCommand]
    private async Task SaveMemberAsync()
    {
        if (EditingMember is null) return;
        if (await RunAsync(() => meetings.SaveMemberAsync(EditingMember), "Записано."))
        {
            EditingMember = null;
            await LoadCompositionAsync();
        }
    }

    [RelayCommand]
    private async Task DeleteMemberAsync()
    {
        if (EditingMember is not { Id: > 0 } b) return;
        if (!Dialogs.Confirm($"Да бъде ли премахнат(а) {b.Name} от състава на {b.Body.Genitive()}?", "Премахване", true, "Премахни")) return;
        if (await RunAsync(() => meetings.DeleteMemberAsync(b.Id), "Премахнато."))
        {
            EditingMember = null;
            await LoadCompositionAsync();
        }
    }

    [RelayCommand]
    private void CancelMember()
    {
        EditingMember = null;
        SelectedMember = null;
    }
}

// ---------------------------------------------------------------- Дейности и прояви

public partial class ActivitiesViewModel(IShell shell, ILogger<ActivitiesViewModel> log, ActivityService activities, ChitalishteDocuments documents,
    ReportService reports, IClock clock) : ListEditorViewModel<CulturalEvent>(shell, log)
{
    public override string Title => "Дейности и прояви";
    public IReadOnlyList<Option<EventKind>> EventKindOptions => Options.EventKinds;
    public IReadOnlyList<Option<GroupKind>> GroupKindOptions => Options.GroupKinds;
    public List<int> YearOptions { get; } = Years.Around(clock.Today.Year);

    public ObservableCollection<ActivityGroup> Groups { get; } = [];
    /// <summary>Съставите за падащия списък в проявата (с празен избор).</summary>
    public ObservableCollection<Option<int?>> GroupChoices { get; } = [];

    [ObservableProperty] private int _year = clock.Today.Year;
    [ObservableProperty] private string _summaryText = "";
    [ObservableProperty] private int _reportYear = clock.Today.Year;

    [ObservableProperty] private bool _isGroupsOpen;
    [ObservableProperty] private ActivityGroup? _selectedGroup;
    [ObservableProperty] private ActivityGroup? _editingGroup;

    public bool CanRemoveGroup => CanEdit && EditingGroup is { Id: > 0 };

    partial void OnYearChanged(int value) => _ = ReloadAsync();
    partial void OnEditingGroupChanged(ActivityGroup? value)
    {
        TrackSide(value);
        OnPropertyChanged(nameof(CanRemoveGroup));
    }

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        if (parameter is ActivitiesNavigation { ReportYear: { } y }) ReportYear = y;
        await LoadGroupsAsync();
        await ReloadAsync();
    }

    protected override async Task<IEnumerable<CulturalEvent>> LoadAsync()
    {
        var list = await activities.EventsAsync(Year, SearchText);
        var all = SearchText.Length == 0 ? list : await activities.EventsAsync(Year);
        SummaryText = $"{Year} г.: {all.Count} прояви, {all.Sum(e => e.Audience ?? 0)} посетители · {Groups.Count(g => g.IsActive)} действащи състава, школи и клуба";
        return list;
    }

    protected override CulturalEvent CreateNew() => new()
    {
        Date = Year == clock.Today.Year ? clock.Today : new DateTime(Year, 1, 1),
        Kind = EventKind.Concert
    };

    protected override CulturalEvent Clone(CulturalEvent e) => new()
    {
        Id = e.Id, Date = e.Date, Title = e.Title, Kind = e.Kind, Place = e.Place, GroupId = e.GroupId, Participants = e.Participants,
        Audience = e.Audience, Awards = e.Awards, Partners = e.Partners, Notes = e.Notes
    };

    protected override Task<CulturalEvent> SaveItemAsync(CulturalEvent item) => activities.SaveEventAsync(item);
    protected override Task DeleteItemAsync(CulturalEvent item) => activities.DeleteEventAsync(item.Id);
    protected override string Describe(CulturalEvent item) => $"{item.Date:dd.MM.yyyy} {item.Title}";

    private async Task LoadGroupsAsync()
    {
        var list = await activities.GroupsAsync();
        Groups.Clear();
        foreach (var g in list) Groups.Add(g);
        var keep = Editing?.GroupId;
        GroupChoices.Sync([new(null, "— без състав —"), .. list.Select(g => new Option<int?>(g.Id, g.IsActive ? g.Name : g.Name + " (неактивен)"))]);
        if (Editing is { } e && e.GroupId != keep && list.Any(g => g.Id == keep))
        {
            e.GroupId = keep; // преименуван състав: редът е нов, но връзката на отворената проява остава
            OnPropertyChanged(nameof(Editing));
        }
    }

    [RelayCommand]
    private async Task AnnualReportAsync()
    {
        await RunAsync(async () => Dialogs.OpenPath(await documents.AnnualReportAsync(ReportYear)),
            $"Докладът за {ReportYear} г. е създаден. Прегледайте го и попълнете финансовата част.");
    }

    [RelayCommand]
    private async Task ExportAsync()
    {
        var file = Dialogs.SaveFile($"Културни прояви {Year}.xlsx", "Excel|*.xlsx");
        if (file is null) return;
        await RunAsync(async () =>
        {
            var table = await reports.BuildAsync(ReportKind.Events, new DateTime(Year, 1, 1), new DateTime(Year, 12, 31));
            await Task.Run(() => ReportService.ExportXlsx(table, file));
            Dialogs.OpenPath(file);
        }, "Проявите са експортирани.");
    }

    // ---------- Състави, школи, клубове

    [RelayCommand]
    private void ToggleGroups() => IsGroupsOpen = !IsGroupsOpen;

    partial void OnSelectedGroupChanged(ActivityGroup? value)
    {
        if (value is null || value.Id == EditingGroup?.Id || !ConfirmReplaceSide()) return;
        EditingGroup = new ActivityGroup
        {
            Id = value.Id, Name = value.Name, Kind = value.Kind, Leader = value.Leader, Participants = value.Participants, AgeGroup = value.AgeGroup,
            Schedule = value.Schedule, FoundedOn = value.FoundedOn, IsActive = value.IsActive, Notes = value.Notes
        };
    }

    [RelayCommand]
    private void NewGroup()
    {
        if (!CanEdit || !ConfirmReplaceSide()) return;
        SelectedGroup = null;
        EditingGroup = new ActivityGroup { Kind = GroupKind.Amateur, IsActive = true };
    }

    [RelayCommand]
    private async Task SaveGroupAsync()
    {
        if (EditingGroup is null) return;
        if (await RunAsync(() => activities.SaveGroupAsync(EditingGroup), "Записано."))
        {
            EditingGroup = null;
            await LoadGroupsAsync();
            await ReloadAsync();
        }
    }

    [RelayCommand]
    private async Task DeleteGroupAsync()
    {
        if (EditingGroup is not { Id: > 0 } g) return;
        if (!Dialogs.Confirm($"Да бъде ли изтрит(а) „{g.Name}“?", "Изтриване", true, "Изтрий")) return;
        if (await RunAsync(() => activities.DeleteGroupAsync(g.Id), "Изтрито."))
        {
            EditingGroup = null;
            await LoadGroupsAsync();
        }
    }

    [RelayCommand]
    private void CancelGroup()
    {
        EditingGroup = null;
        SelectedGroup = null;
    }
}
