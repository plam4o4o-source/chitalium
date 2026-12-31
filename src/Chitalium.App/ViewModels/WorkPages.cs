using System.Collections.ObjectModel;
using System.Data;
using System.Globalization;
using Chitalium.App.Infrastructure;
using Chitalium.Core;
using Chitalium.Reports;
using Chitalium.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace Chitalium.App.ViewModels;

// ---------------------------------------------------------------- Генериране на документи

public partial class TemplateFieldValue(TemplateField field) : ObservableObject, IReadAloud
{
    public string ReadAs => Field.Label;
    public TemplateField Field { get; } = field;
    [ObservableProperty] private string _value = field.Default;
}

public partial class GeneratorViewModel(IShell shell, ILogger<GeneratorViewModel> log, DocumentGenerator generator, DocumentService docs,
    AttachmentService files, ContactService contacts, IAppPaths paths, ExternalDocumentService external, LetterheadService letterhead,
    CustomTemplateService customTemplates)
    : ViewModelBase(shell, log)
{
    // ---------------------------------------------------------------- Готов документ (Word/PDF)

    [ObservableProperty] private string? _externalFile;
    [ObservableProperty] private bool _externalIncoming;
    [ObservableProperty] private string _externalSubject = "";
    [ObservableProperty] private string _externalCorrespondent = "";
    [ObservableProperty] private Contact? _externalContact;

    public string ExternalFileName => ExternalFile is null ? "Не е избран файл" : Path.GetFileName(ExternalFile);
    public bool HasExternalFile => ExternalFile is not null;
    public string LetterheadText => letterhead.Exists ? "Документите се създават върху вашата бланка." : "Използва се вградената бланка (може да заредите своя в Настройки).";

    partial void OnExternalFileChanged(string? value)
    {
        OnPropertyChanged(nameof(ExternalFileName));
        OnPropertyChanged(nameof(HasExternalFile));
        if (value is not null && ExternalSubject.Length == 0) ExternalSubject = Path.GetFileNameWithoutExtension(value);
    }

    partial void OnExternalContactChanged(Contact? value)
    {
        if (value is not null) ExternalCorrespondent = value.Name;
    }

    partial void OnExternalCorrespondentChanged(string value)
    {
        // Друг кореспондент – връзката с избрания преди това контакт отпада.
        if (ExternalContact is { } c && !value.Contains(c.Name, StringComparison.CurrentCultureIgnoreCase)) ExternalContact = null;
    }

    [RelayCommand]
    private void PickExternal()
    {
        var f = Dialogs.OpenFile("Word и PDF (*.docx;*.pdf)|*.docx;*.pdf", "Изберете готовия документ");
        if (f is not null) ExternalFile = f;
    }

    /// <summary>Плъзгане на файл върху картата.</summary>
    public void DropExternal(string file)
    {
        if (DocumentStamper.IsSupported(file)) ExternalFile = file;
        else Dialogs.Warn("Номер може да се впише в документи Word (.docx) и PDF.");
    }

    [RelayCommand]
    private async Task RegisterExternalAsync()
    {
        if (ExternalFile is null)
        {
            Dialogs.Warn("Изберете документа (Word или PDF).");
            return;
        }
        if (string.IsNullOrWhiteSpace(ExternalCorrespondent))
        {
            Dialogs.Warn(ExternalIncoming ? "Въведете подателя." : "Въведете получателя.");
            return;
        }
        ExternalRegistration? result = null;
        await RunAsync(async () => result = await external.RegisterAsync(ExternalFile, new Document
        {
            Direction = ExternalIncoming ? DocumentDirection.Incoming : DocumentDirection.Outgoing,
            Subject = ExternalSubject.Trim(),
            Correspondent = ExternalCorrespondent.Trim(),
            ContactId = ExternalContact?.Id
        }));
        if (result is null) return;

        // Документът вече има номер, дори вписването да не е успяло – попълнената форма би подканила за втори номер.
        ExternalFile = null;
        ExternalSubject = "";
        ExternalCorrespondent = "";
        ExternalContact = null;
        LoadRecent();
        if (result.StampedFile is null)
        {
            Dialogs.Warn(result.Message!, "Номерът не е вписан");
            return;
        }
        if (result.Message is not null) Dialogs.Warn(result.Message, "Електронен подпис");
        Shell.Toast($"Документът е регистриран с № {result.Document.RegIndex} и номерът е вписан.");
        Dialogs.OpenPath(result.StampedFile);
    }

    public override string Title => "Генериране на официални документи";
    public ObservableCollection<DocumentTemplate> Templates { get; } = [];
    public bool CanManageTemplates => Shell.User.IsAdmin;
    public bool CanRemoveTemplate => SelectedTemplate?.IsCustom == true && CanManageTemplates;

    private void LoadTemplates(string? select = null)
    {
        var current = select ?? SelectedTemplate?.Id;
        Templates.Clear();
        foreach (var t in DocumentGenerator.Templates.Concat(customTemplates.List())) Templates.Add(t);
        SelectedTemplate = Templates.FirstOrDefault(t => t.Id == current) ?? Templates[0];
    }

    [RelayCommand]
    private async Task AddTemplateAsync()
    {
        var f = Dialogs.OpenFile("Word (*.docx;*.dotx)|*.docx;*.dotx", "Изберете Word файл с полета, напр. {ИМЕ_НА_УЧАСТНИКА}");
        if (f is null) return;
        await RunAsync(async () =>
        {
            var t = await customTemplates.ImportAsync(f);
            LoadTemplates(t.Id);
            Shell.Toast(t.Fields.Count == 0
                ? "Шаблонът е добавен, но в него няма полета във фигурни скоби – ще се създава копие без промени."
                : $"Шаблонът „{t.Name}“ е добавен с {t.Fields.Count} {(t.Fields.Count == 1 ? "поле" : "полета")}.");
        });
    }

    [RelayCommand]
    private async Task RemoveTemplateAsync()
    {
        if (SelectedTemplate is not { IsCustom: true } t) return;
        if (!Dialogs.Confirm($"Да се премахне ли шаблонът „{t.Name}“? Създадените от него документи остават.", "Премахване на шаблон", true, "Премахни")) return;
        await RunAsync(async () =>
        {
            await customTemplates.DeleteAsync(t);
            LoadTemplates(DocumentGenerator.Templates[0].Id);
            foreach (var k in _typed.Keys.Where(k => k.Template == t.Id).ToList()) _typed.Remove(k);
            Shell.Toast("Шаблонът е премахнат.");
        });
    }

    [RelayCommand]
    private void EditTemplate()
    {
        if (SelectedTemplate?.SourceFile is { } f) Dialogs.OpenPath(f);
    }

    [RelayCommand]
    private void ReloadTemplates() => LoadTemplates();
    public ObservableCollection<TemplateFieldValue> Fields { get; } = [];
    public ObservableCollection<string> RecentFiles { get; } = [];

    [ObservableProperty] private DocumentTemplate? _selectedTemplate;
    [ObservableProperty] private bool _registerAsOutgoing = true;
    [ObservableProperty] private string _recipientForRegister = "";
    [ObservableProperty] private IReadOnlyList<Contact> _contactOptions = [];
    [ObservableProperty] private Contact? _selectedContact;
    [ObservableProperty] private Document? _linkedDocument;

    public bool HasLinkedDocument => LinkedDocument is not null;

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        ContactOptions = await contacts.SearchAsync();
        if (parameter is int docId)
        {
            LinkedDocument = await docs.GetAsync(docId);
            RegisterAsOutgoing = false;
            OnPropertyChanged(nameof(HasLinkedDocument));
        }
        LoadTemplates(DocumentGenerator.Templates[0].Id);
        LoadRecent();
    }

    // Попълненото се пази по шаблон: смяна на шаблона или „Обнови“ не го губят.
    private readonly Dictionary<(string Template, string Field), string> _typed = [];
    private readonly Dictionary<string, string> _baseline = [];

    public override bool HasUnsavedChanges => Fields.Any(f => f.Value != _baseline.GetValueOrDefault(f.Field.Key, "")) || _typed.Count > 0;

    private void KeepTyped(string template)
    {
        foreach (var f in Fields)
        {
            if (f.Value != _baseline.GetValueOrDefault(f.Field.Key, "")) _typed[(template, f.Field.Key)] = f.Value;
            else _typed.Remove((template, f.Field.Key));
        }
    }

    partial void OnSelectedTemplateChanging(DocumentTemplate? oldValue, DocumentTemplate? newValue)
    {
        if (oldValue is not null) KeepTyped(oldValue.Id);
    }

    partial void OnSelectedTemplateChanged(DocumentTemplate? value)
    {
        Fields.Clear();
        _baseline.Clear();
        OnPropertyChanged(nameof(CanRemoveTemplate));
        if (value is null) return;
        foreach (var f in value.Fields) Fields.Add(new TemplateFieldValue(f));
        RegisterAsOutgoing = value.HasRecipient && LinkedDocument is null;
        if (LinkedDocument is not null) Prefill(LinkedDocument.Correspondent, LinkedDocument.Contact?.FullAddress, LinkedDocument.Subject);
        foreach (var f in Fields)
        {
            _baseline[f.Field.Key] = f.Value;
            if (_typed.Remove((value.Id, f.Field.Key), out var typed)) f.Value = typed;
        }
    }

    partial void OnSelectedContactChanged(Contact? value)
    {
        if (value is not null) Prefill(value.Name, value.FullAddress, null);
    }

    private void Prefill(string name, string? address, string? subject)
    {
        if (Fields.FirstOrDefault(f => f.Field.Key == "recipient") is { } r)
            r.Value = string.IsNullOrWhiteSpace(address) ? name : name + "\n" + address;
        if (subject is not null && Fields.FirstOrDefault(f => f.Field.Key == "subject") is { } s && s.Value.Length == 0) s.Value = subject;
        RecipientForRegister = name;
    }

    [RelayCommand]
    private async Task GenerateAsync()
    {
        if (SelectedTemplate is null) return;
        var template = SelectedTemplate;
        await RunAsync(async () =>
        {
            var values = Fields.ToDictionary(f => f.Field.Key, f => f.Value);
            DocumentGenerator.Validate(template, values);
            string? index = null;
            Document? registered = null;
            if (RegisterAsOutgoing && CanEdit)
            {
                var recipient = RecipientForRegister.Trim();
                if (recipient.Length == 0) recipient = values.GetValueOrDefault("recipient")?.Split('\n')[0].Trim() ?? "";
                registered = await docs.RegisterAsync(new Document
                {
                    Direction = DocumentDirection.Outgoing,
                    Subject = values.GetValueOrDefault("subject") is { Length: > 0 } subj ? subj : template.Name,
                    DocumentType = template.Name,
                    Correspondent = recipient,
                    ContactId = SelectedContact?.Id,
                    DeliveryMethod = DeliveryMethod.Post
                });
                index = registered.RegIndex;
            }

            string file;
            try
            {
                file = await generator.GenerateAsync(template, values, index);
            }
            catch (Exception ex) when (registered is not null)
            {
                LoadRecent();
                throw new ValidationException($"Документът е регистриран с № {registered.RegIndex}, но файлът не беше създаден: {ErrorMessage.Describe(ex)}\n\n" +
                                              "Не генерирайте отново (ще се вземе нов номер) – поправете причината и прикачете файла към № " +
                                              $"{registered.RegIndex} от регистъра.");
            }
            var target = registered ?? LinkedDocument;
            // Документът вече е създаден: попълненото не се води незаписано.
            foreach (var f in Fields) _baseline[f.Field.Key] = f.Value;
            LoadRecent();
            try
            {
                if (target is not null && CanEdit) await files.AddAsync(target.Id, file);
            }
            catch (Exception ex)
            {
                throw new ValidationException((registered is null ? "Документът е създаден" : $"Документът е създаден и регистриран с № {registered.RegIndex}") +
                                              $", но файлът не беше прикачен: {ErrorMessage.Describe(ex)}\n\nНе генерирайте отново – прикачете файла от папка „Generated“ към № {target!.RegIndex}:\n{file}");
            }
            Shell.Toast(registered is not null
                ? $"Документът е създаден и регистриран с № {registered.RegIndex}."
                : target is not null ? $"Документът е създаден и прикачен към {target.RegIndex}." : "Документът е създаден.");
            Dialogs.OpenPath(file);
        });
    }

    [RelayCommand]
    private void OpenFolder() => Dialogs.OpenPath(paths.GeneratedDir);

    [RelayCommand]
    private void OpenRecent(string? file)
    {
        if (file is not null) Dialogs.OpenPath(file);
    }

    private void LoadRecent()
    {
        RecentFiles.Clear();
        if (!Directory.Exists(paths.GeneratedDir)) return;
        foreach (var f in new DirectoryInfo(paths.GeneratedDir).EnumerateFiles().Where(f => f.Extension is ".docx" or ".pdf")
                     .OrderByDescending(f => f.LastWriteTime).Take(12))
            RecentFiles.Add(f.FullName);
    }
}

// ---------------------------------------------------------------- Електронен архив

public partial class ArchiveNode(string title, int? year, DocumentDirection? direction, int? caseFileId = null) : ObservableObject
{
    public string Title { get; } = title;
    public int? Year { get; } = year;
    public DocumentDirection? Direction { get; } = direction;
    public int? CaseFileId { get; } = caseFileId;
    public ObservableCollection<ArchiveNode> Children { get; } = [];
    [ObservableProperty] private int _count;
    [ObservableProperty] private bool _isExpanded;
    public string Icon => Children.Count > 0 || Year is null ? Icons.Library : Icons.Folder;
}

public partial class ArchiveViewModel(IShell shell, ILogger<ArchiveViewModel> log, DocumentService docs, AttachmentService files, IClock clock)
    : ViewModelBase(shell, log)
{
    public override string Title => "Електронен архив";
    public ObservableCollection<ArchiveNode> Tree { get; } = [];
    public ListCollection<Document> Documents { get; } = [];
    public ObservableCollection<Attachment> Attachments { get; } = [];

    [ObservableProperty] private ArchiveNode? _selectedNode;
    [ObservableProperty] private Document? _selectedDocument;
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private int _archiveUpToYear;
    [ObservableProperty] private string? _integrityResult;

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        ArchiveUpToYear = clock.Today.Year - 1;
        await BuildTreeAsync();
        if (parameter is int id)
        {
            SelectedNode = Tree.FirstOrDefault();
            await LoadDocumentsAsync();
            SelectedDocument = Documents.FirstOrDefault(d => d.Id == id);
        }
    }

    private async Task BuildTreeAsync()
    {
        var all = await docs.ArchiveGroupsAsync();
        Tree.Clear();
        var root = new ArchiveNode("Архив", null, null) { Count = all.Sum(g => g.Count), IsExpanded = true };
        foreach (var y in all.GroupBy(g => g.Year).OrderByDescending(g => g.Key))
        {
            var yn = new ArchiveNode($"{y.Key} г.", y.Key, null) { Count = y.Sum(g => g.Count), IsExpanded = y.Key >= clock.Today.Year - 1 };
            foreach (var dir in new[] { DocumentDirection.Incoming, DocumentDirection.Outgoing })
            {
                var n = y.Where(g => g.Direction == dir).Sum(g => g.Count);
                if (n > 0) yn.Children.Add(new ArchiveNode(dir == DocumentDirection.Incoming ? "Входяща кореспонденция" : "Изходяща кореспонденция", y.Key, dir) { Count = n });
            }
            foreach (var cf in y.Where(g => g.CaseFileIndex is not null).GroupBy(g => g.CaseFileId).OrderBy(g => g.First().CaseFileIndex))
                yn.Children.Add(new ArchiveNode($"Дело {cf.First().CaseFileIndex} {cf.First().CaseFileTitle}", y.Key, null, cf.Key) { Count = cf.Sum(g => g.Count) });
            root.Children.Add(yn);
        }
        Tree.Add(root);
        SelectedNode ??= root;
        await LoadDocumentsAsync();
    }

    partial void OnSelectedNodeChanged(ArchiveNode? value) => _ = LoadDocumentsAsync();
    partial void OnSearchTextChanged(string value) => _ = AfterTypingAsync(() => value == SearchText, LoadDocumentsAsync);
    private int _documentsVersion;

    private async Task LoadDocumentsAsync()
    {
        try
        {
            var n = SelectedNode;
            var version = ++_documentsVersion;
            var list = await docs.SearchAsync(new DocumentFilter
            {
                Archived = true, Year = n?.Year, Direction = n?.Direction, CaseFileId = n?.CaseFileId, Text = SearchText, Take = 5000
            });
            if (version == _documentsVersion) Documents.Reset(list);
        }
        catch (Exception ex)
        {
            Log.LogError(ex, "Грешка при зареждане на архива");
        }
    }

    partial void OnSelectedDocumentChanged(Document? value)
    {
        Attachments.Clear();
        if (value is null) return;
        foreach (var a in value.Attachments) Attachments.Add(a);
    }

    [RelayCommand]
    private async Task OpenAttachmentAsync(Attachment? a)
    {
        if (a is null) return;
        await RunAsync(async () =>
        {
            if (!await files.VerifyAsync(a)) Dialogs.Warn("Файлът липсва или е променен след архивирането. Проверете резервните копия.");
            Dialogs.OpenPath(files.GetFullPath(a));
        });
    }

    [RelayCommand]
    private async Task RestoreAsync()
    {
        if (SelectedDocument is not { } d) return;
        if (!Dialogs.Confirm($"Документ {d.RegIndex} ще бъде върнат в активния регистър. Продължавате ли?", "Връщане от архива", yes: "Върни")) return;
        if (await RunAsync(() => docs.SetArchivedAsync(d.Id, false), "Документът е върнат в регистъра.")) await BuildTreeAsync();
    }

    [RelayCommand]
    private Task OpenInRegisterAsync() => SelectedDocument is { } d
        ? Shell.NavigateAsync(typeof(RegisterViewModel), new DocumentNavigation(d.Direction, d.Id))
        : Task.CompletedTask;

    [RelayCommand]
    private async Task ArchiveCompletedAsync()
    {
        if (!Dialogs.Confirm($"Всички приключени документи до {ArchiveUpToYear} г. включително ще бъдат преместени в архива. Продължавате ли?",
                "Архивиране", yes: "Архивирай")) return;
        var n = 0;
        if (await RunAsync(async () => n = await docs.ArchiveCompletedAsync(ArchiveUpToYear)))
        {
            Shell.Toast(n == 0 ? "Няма приключени документи за архивиране." : $"Архивирани са {n} документа.", n == 0 ? ToastKind.Info : ToastKind.Success);
            await BuildTreeAsync();
        }
    }

    [RelayCommand]
    private async Task VerifyFilesAsync()
    {
        (int Total, List<Attachment> Damaged) result = (0, []);
        if (await RunLongAsync("Проверка на прикачените файлове", async (progress, ct) => result = await files.VerifyAllAsync(progress, ct)))
        {
            var (total, damaged) = result;
            IntegrityResult = damaged.Count == 0
                ? $"Проверени са {total} файла – всички са налични и непроменени."
                : $"Проверени са {total} файла. Проблем с {damaged.Count}: " +
                  string.Join("; ", damaged.Take(10).Select(a => $"{a.Document?.RegIndex} – {a.FileName}")) +
                  (damaged.Count > 10 ? " …" : "") + ". Възстановете ги от резервно копие.";
            if (damaged.Count > 0) Dialogs.Warn(IntegrityResult, "Проверка на целостта на файловете");
        }
    }
}

// ---------------------------------------------------------------- Срокове и напомняния

public partial class CalendarDay(DateTime date, bool inMonth, bool isToday, int count, bool hasOverdue) : ObservableObject, IReadAloud
{
    public string ReadAs => Date.ToString("d MMMM yyyy", CultureInfo.GetCultureInfo("bg-BG")) + (IsToday ? ", днес" : "")
        + (Count == 0 ? "" : Count == 1 ? ", 1 срок" : $", {Count} срока") + (HasOverdue ? ", има просрочени" : "");
    public DateTime Date { get; } = date;
    public int Day => Date.Day;
    public bool InMonth { get; } = inMonth;
    public bool IsToday { get; } = isToday;
    public int Count { get; } = count;
    public bool HasItems => Count > 0;
    public bool HasOverdue { get; } = hasOverdue;
    public bool IsWeekend => Date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
    [ObservableProperty] private bool _isSelected;
}

public partial class DeadlinesViewModel(IShell shell, ILogger<DeadlinesViewModel> log, ReminderService reminders, MeetingService meetings, IClock clock)
    : ViewModelBase(shell, log)
{
    private List<DeadlineItem> _all = [];

    public override string Title => "Срокове и напомняния";
    public ObservableCollection<DeadlineItem> Items { get; } = [];
    public ObservableCollection<CalendarDay> Days { get; } = [];
    public IReadOnlyList<string> WeekDays { get; } = ["Пн", "Вт", "Ср", "Чт", "Пт", "Сб", "Нд"];

    [ObservableProperty] private string _filter = "all";
    [ObservableProperty] private DateTime _month;
    [ObservableProperty] private DateTime? _selectedDay;
    [ObservableProperty] private int _countAll;
    [ObservableProperty] private int _countUpcoming;
    [ObservableProperty] private int _countOverdue;
    [ObservableProperty] private string _newTitle = "";
    [ObservableProperty] private DateTime? _newDate;

    public string MonthTitle => Month.ToString("MMMM yyyy", CultureInfo.GetCultureInfo("bg-BG"));
    public bool FilterAll { get => Filter == "all"; set { if (value) Filter = "all"; } }
    public bool FilterUpcoming { get => Filter == "upcoming"; set { if (value) Filter = "upcoming"; } }
    public bool FilterOverdue { get => Filter == "overdue"; set { if (value) Filter = "overdue"; } }

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        Month = new DateTime(clock.Today.Year, clock.Today.Month, 1);
        NewDate = clock.Today.AddDays(1);
        if (parameter is "overdue") Filter = "overdue";
        await RefreshAsync();
    }

    partial void OnFilterChanged(string value)
    {
        OnPropertyChanged(nameof(FilterAll));
        OnPropertyChanged(nameof(FilterUpcoming));
        OnPropertyChanged(nameof(FilterOverdue));
        Apply();
    }

    partial void OnMonthChanged(DateTime value)
    {
        OnPropertyChanged(nameof(MonthTitle));
        BuildCalendar();
    }

    partial void OnSelectedDayChanged(DateTime? value)
    {
        foreach (var d in Days) d.IsSelected = d.Date == value;
        Apply();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        await RunAsync(async () =>
        {
            _all = await reminders.GetDeadlinesAsync(365);
            CountAll = _all.Count;
            CountOverdue = _all.Count(d => d.IsOverdue);
            CountUpcoming = CountAll - CountOverdue;
            BuildCalendar();
            Apply();
        });
    }

    private void Apply()
    {
        IEnumerable<DeadlineItem> q = _all;
        if (Filter == "overdue") q = q.Where(d => d.IsOverdue);
        else if (Filter == "upcoming") q = q.Where(d => !d.IsOverdue);
        if (SelectedDay is { } day) q = q.Where(d => d.DueDate.Date == day.Date);
        Items.Clear();
        foreach (var i in q) Items.Add(i);
    }

    private void BuildCalendar()
    {
        Days.Clear();
        var first = Month;
        var offset = ((int)first.DayOfWeek + 6) % 7;
        var start = first.AddDays(-offset);
        for (var i = 0; i < 42; i++)
        {
            var d = start.AddDays(i);
            var items = _all.Where(x => x.DueDate.Date == d).ToList();
            Days.Add(new CalendarDay(d, d.Month == Month.Month, d == clock.Today, items.Count, items.Any(x => x.IsOverdue))
            {
                IsSelected = d == SelectedDay
            });
        }
    }

    [RelayCommand]
    private void PrevMonth() => Month = Month.AddMonths(-1);

    [RelayCommand]
    private void NextMonth() => Month = Month.AddMonths(1);

    [RelayCommand]
    private void SelectDay(CalendarDay? day) => SelectedDay = day is null || day.Date == SelectedDay ? null : day.Date;

    [RelayCommand]
    private async Task AddReminderAsync()
    {
        if (string.IsNullOrWhiteSpace(NewTitle) || NewDate is null)
        {
            Dialogs.Info("Въведете текст и дата на напомнянето.");
            return;
        }
        if (await RunAsync(() => reminders.SaveAsync(new Reminder { Title = NewTitle.Trim(), DueAt = NewDate.Value.Date }), "Напомнянето е добавено."))
        {
            NewTitle = "";
            await RefreshAsync();
        }
    }

    [RelayCommand]
    private async Task CompleteAsync(DeadlineItem? item)
    {
        if (item is not { CanComplete: true }) return;
        var ok = item.Kind switch
        {
            DeadlineKind.Reminder => await RunAsync(() => reminders.CompleteAsync(item.RefId), "Напомнянето е приключено."),
            DeadlineKind.Statutory => Dialogs.Confirm($"„{item.Title}“ за {item.DueDate.Year} г. е изпълнено?", "Законов срок", yes: "Изпълнено") &&
                                      await RunAsync(() => reminders.CompleteStatutoryAsync(item.Code!, item.RefId), "Срокът е отбелязан като изпълнен."),
            DeadlineKind.Decision => await RunAsync(() => meetings.CompleteDecisionAsync(item.RefId), "Решението е отбелязано като изпълнено."),
            _ => false
        };
        if (ok) await RefreshAsync();
    }

    [RelayCommand]
    private Task OpenAsync(DeadlineItem? item) => item is null ? Task.CompletedTask : OpenSourceAsync(Shell, item, Dialogs);

    public static async Task OpenSourceAsync(IShell shell, DeadlineItem item, IDialogService? dialogs)
    {
        switch (item.Kind)
        {
            case DeadlineKind.Document:
                var dir = item.Title.StartsWith(RegistryIndex.OutgoingPrefix) ? DocumentDirection.Outgoing : DocumentDirection.Incoming;
                await shell.NavigateAsync(typeof(RegisterViewModel), new DocumentNavigation(dir, item.RefId));
                break;
            case DeadlineKind.Task:
                await shell.NavigateAsync(typeof(TasksViewModel), item.RefId);
                break;
            case DeadlineKind.Decision:
                await shell.NavigateAsync(typeof(MeetingsViewModel), new MeetingNavigation(DecisionId: item.RefId));
                break;
            case DeadlineKind.Mandate:
                await shell.NavigateAsync(typeof(MeetingsViewModel), new MeetingNavigation(ShowComposition: true));
                break;
            case DeadlineKind.ProjectReport:
                await shell.NavigateAsync(typeof(ProjectsViewModel), item.RefId);
                break;
            case DeadlineKind.MemberCard:
                await shell.NavigateAsync(typeof(SettingsViewModel));
                break;
            case DeadlineKind.Statutory when item.Code is "znch-report" or "znch-plan":
                await shell.NavigateAsync(typeof(ActivitiesViewModel), new ActivitiesNavigation(ReportYear: item.Code == "znch-report" ? item.DueDate.Year - 1 : null));
                break;
            default:
                await shell.NavigateAsync(typeof(DeadlinesViewModel));
                break;
        }
    }
}

// ---------------------------------------------------------------- Справки

public partial class ReportsViewModel(IShell shell, ILogger<ReportsViewModel> log, ReportService reports, IClock clock)
    : ViewModelBase(shell, log)
{
    private ReportTable? _table;

    public override string Title => "Справки и отчети";
    public IReadOnlyList<ReportDefinition> Definitions => ReportService.Definitions;

    [ObservableProperty] private ReportDefinition? _selected;
    [ObservableProperty] private DateTime? _from;
    [ObservableProperty] private DateTime? _to;
    [ObservableProperty] private DataView? _preview;
    [ObservableProperty] private int _rowCount;

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        From = new DateTime(clock.Today.Year, 1, 1);
        To = clock.Today;
        Selected = parameter is ReportKind k ? Definitions.First(d => d.Kind == k) : Definitions[0];
        await BuildAsync();
    }

    partial void OnSelectedChanged(ReportDefinition? value) => _ = BuildAsync();

    [RelayCommand]
    private async Task BuildAsync()
    {
        if (Selected is null || From is null || To is null) return;
        if (From > To)
        {
            Dialogs.Warn("Началната дата е след крайната.");
            return;
        }
        var key = (Selected.Kind, From.Value, To.Value);
        var version = ++_buildVersion;
        await RunAsync(async () =>
        {
            var built = await reports.BuildAsync(key.Kind, key.Item2, key.Item3);
            if (version != _buildVersion) return; // избрана е друга справка
            _table = built;
            _builtFor = key;
            var dt = new DataTable();
            foreach (var c in _table.Columns)
            {
                var name = c;
                for (var i = 2; dt.Columns.Contains(name); i++) name = c + " " + i;
                dt.Columns.Add(name);
            }
            foreach (var r in _table.Rows) dt.Rows.Add(r.Cast<object>().ToArray());
            Preview = dt.DefaultView;
            RowCount = _table.Rows.Count;
        });
    }

    private int _buildVersion;
    private (ReportKind, DateTime, DateTime)? _builtFor;

    /// <summary>Файлът винаги е за избраните в момента справка и период, дори „Генерирай“ да не е натиснат.</summary>
    private async Task<bool> EnsureCurrentAsync()
    {
        if (Selected is null || From is null || To is null)
        {
            Dialogs.Info("Изберете справка и период.");
            return false;
        }
        if (_builtFor != (Selected.Kind, From.Value, To.Value)) await BuildAsync();
        return _table is not null && _builtFor == (Selected.Kind, From.Value, To.Value);
    }

    private string FileName(string ext) => $"{Selected?.Title} {clock.Today:yyyy-MM-dd}.{ext}";

    [RelayCommand]
    private async Task ExportExcelAsync()
    {
        if (!await EnsureCurrentAsync() || _table is null) return;
        var file = Dialogs.SaveFile(FileName("xlsx"), "Excel|*.xlsx");
        if (file is null) return;
        var table = _table;
        if (await RunAsync(() => Task.Run(() => ReportService.ExportXlsx(table, file)), "Справката е записана.")) Dialogs.OpenPath(file);
    }

    [RelayCommand]
    private async Task ExportCsvAsync()
    {
        if (!await EnsureCurrentAsync() || _table is null) return;
        var file = Dialogs.SaveFile(FileName("csv"), "CSV (разделител ;)|*.csv");
        if (file is null) return;
        var table = _table;
        await RunAsync(() => Task.Run(() => ReportService.ExportCsv(table, file)), "Справката е записана.");
    }

    [RelayCommand]
    private async Task PrintAsync()
    {
        if (!await EnsureCurrentAsync() || _table is null) return;
        var table = _table;
        await RunAsync(async () =>
        {
            var file = Path.Combine(Path.GetTempPath(), $"chitalium-report-{Guid.NewGuid():N}.html");
            await Task.Run(() => ReportService.ExportHtml(table, file));
            Dialogs.OpenPath(file);
        });
    }
}
