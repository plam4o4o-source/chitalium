using System.Collections.ObjectModel;
using System.ComponentModel;
using Chitalium.App.Infrastructure;
using Chitalium.Core;
using Chitalium.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace Chitalium.App.ViewModels;

/// <summary>
/// Общ модел за страници със списък и форма за редакция. Редактира се копие на записа,
/// за да може промените да се отхвърлят.
/// </summary>
public abstract partial class ListEditorViewModel<T>(IShell shell, ILogger logger) : ViewModelBase(shell, logger)
    where T : Entity, new()
{
    private bool _suppress;
    private string? _snapshot;
    private int _loadVersion;

    /// <summary>
    /// Снимка само на простите полета на записа (текст, числа, дати, изброявания). Свързаните обекти
    /// (напр. документът на задача) не влизат – те не се редактират във формата, а EF ги свързва в кръг.
    /// </summary>
    private static readonly System.Reflection.PropertyInfo[] SnapshotProperties = typeof(T).GetProperties()
        .Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0 && IsSimple(p.PropertyType)).ToArray();

    private static bool IsSimple(Type t)
    {
        t = Nullable.GetUnderlyingType(t) ?? t;
        return t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal) || t == typeof(DateTime) || t == typeof(Guid) || t == typeof(TimeSpan);
    }

    private string Snap(T item) =>
        string.Join("\u001f", SnapshotProperties.Select(p => Convert.ToString(p.GetValue(item), System.Globalization.CultureInfo.InvariantCulture))
            .Append(SnapshotExtra(item)));

    /// <summary>Друго съдържание на формата, чиято промяна също трябва да се пази (напр. решенията на заседание).</summary>
    protected virtual string SnapshotExtra(T item) => "";

    // Втора форма на същата страница (състав на орган, група, зала).
    private object? _side;
    private string? _sideSnapshot;

    private static string SideSnap(object? o) => o is null ? "" : string.Join("\u001f", o.GetType().GetProperties()
        .Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0 && IsSimple(p.PropertyType))
        .Select(p => Convert.ToString(p.GetValue(o), System.Globalization.CultureInfo.InvariantCulture)));

    /// <summary>Запомня с какво е отворена втората форма; null – формата е затворена.</summary>
    protected void TrackSide(object? item)
    {
        _side = item;
        _sideSnapshot = SideSnap(item);
    }

    private bool SideChanged => CanEdit && _side is not null && SideSnap(_side) != _sideSnapshot;

    /// <summary>Пита, преди друг ред да замени незаписаното във втората форма.</summary>
    protected bool ConfirmReplaceSide() =>
        !SideChanged || Dialogs.Confirm("Имате незаписани промени. Да бъдат ли отхвърлени?", "Незаписани промени", true, "Отхвърли");

    public ListCollection<T> Items { get; } = [];

    [ObservableProperty] private T? _selected;
    [ObservableProperty] private T? _editing;
    [ObservableProperty] private string _searchText = "";

    public bool IsEditing => Editing is not null;
    public bool IsNew => Editing is { Id: 0 };
    public bool CanDelete => Editing is { Id: > 0 } && CanEdit;
    public int Count => Items.Count;
    /// <summary>Сравнява текущото състояние на формата със снимката при отварянето ѝ.</summary>
    protected bool EditorChanged => Editing is not null && CanEdit && Snap(Editing) != _snapshot;
    public override bool HasUnsavedChanges => EditorChanged || SideChanged;

    protected abstract Task<IEnumerable<T>> LoadAsync();
    protected abstract T Clone(T source);
    protected abstract Task<T> SaveItemAsync(T item);
    protected abstract Task DeleteItemAsync(T item);
    protected abstract string Describe(T item);
    protected virtual T CreateNew() => new();
    protected virtual void AttachEditor(T item) { }
    /// <summary>Преди записът да се покаже: тук се допълват падащите списъци (по-късна смяна би нулирала избора му).</summary>
    protected virtual void PrepareEditor(T item) { }
    protected virtual void DetachEditor(T item) { }

    /// <summary>Обновява снимката след програмна промяна на формата, която не е потребителска редакция.</summary>
    protected void AcceptSnapshot()
    {
        if (Editing is not null) _snapshot = Snap(Editing);
    }

    partial void OnSearchTextChanged(string value) => _ = AfterTypingAsync(() => value == SearchText, ReloadAsync);

    [RelayCommand]
    public async Task ReloadAsync()
    {
        BeginBusy();
        var version = ++_loadVersion;
        try
        {
            var items = await LoadAsync();
            // Междувременно е пуснато по-ново зареждане (бързо писане в търсенето) – старият резултат не го презаписва.
            if (version != _loadVersion) return;
            var id = Selected?.Id;
            Items.Reset(items);
            OnPropertyChanged(nameof(Count));
            _suppress = true;
            Selected = id is null ? null : Items.FirstOrDefault(i => i.Id == id);
            _suppress = false;
        }
        catch (Exception ex)
        {
            Log.LogError(ex, "Грешка при зареждане");
            Dialogs.Error(ErrorMessage.Describe(ex));
        }
        finally
        {
            EndBusy();
        }
    }

    public async Task SelectByIdAsync(int id)
    {
        await ReloadAsync();
        Selected = Items.FirstOrDefault(i => i.Id == id);
    }

    partial void OnSelectedChanged(T? value)
    {
        if (_suppress || value is null || value.Id == Editing?.Id) return;
        if (EditorChanged && !Dialogs.Confirm("Имате незаписани промени. Да бъдат ли отхвърлени?", "Незаписани промени", true, "Отхвърли"))
        {
            // Таблицата още записва избора си – връщането се прави след това, иначе остава маркиран другият ред.
            System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(() =>
            {
                _suppress = true;
                Selected = null;
                Selected = Items.FirstOrDefault(i => i.Id == Editing?.Id);
                _suppress = false;
            });
            return;
        }
        BeginEdit(Clone(value));
    }

    protected void BeginEdit(T item)
    {
        if (Editing is not null) DetachEditor(Editing);
        PrepareEditor(item);
        Editing = item;
        _snapshot = Snap(item);
        AttachEditor(item);
        OnPropertyChanged(nameof(IsEditing));
        OnPropertyChanged(nameof(IsNew));
        OnPropertyChanged(nameof(CanDelete));
    }

    [RelayCommand]
    public void New()
    {
        if (!CanEdit) return;
        if (EditorChanged && !Dialogs.Confirm("Имате незаписани промени. Да бъдат ли отхвърлени?", "Незаписани промени", true, "Отхвърли")) return;
        _suppress = true;
        Selected = null;
        _suppress = false;
        BeginEdit(CreateNew());
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (Editing is null) return;
        T? saved = null;
        if (await RunAsync(async () => saved = await SaveItemAsync(Editing), "Записано."))
        {
            await ReloadAsync();
            _suppress = true;
            Selected = Items.FirstOrDefault(i => i.Id == saved!.Id);
            _suppress = false;
            // Записът може да не отговаря на текущия филтър – формата пак показва записаното, а не „нов“ и „незаписан“.
            BeginEdit(Clone(Selected ?? saved!));
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        if (EditorChanged && !Dialogs.Confirm("Да бъдат ли отхвърлени промените?", "Отказ", true, "Отхвърли")) return;
        if (Selected is not null) BeginEdit(Clone(Selected));
        else
        {
            Editing = null;
            OnPropertyChanged(nameof(IsEditing));
        }
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (Editing is not { Id: > 0 } item) return;
        if (!Dialogs.Confirm($"Да бъде ли изтрит записът „{Describe(item)}“? Действието е необратимо.", "Изтриване", true, "Изтрий")) return;
        if (await RunAsync(() => DeleteItemAsync(item), "Записът е изтрит."))
        {
            Editing = null;
            OnPropertyChanged(nameof(IsEditing));
            await ReloadAsync();
        }
    }
}

// ---------------------------------------------------------------- Контакти

public partial class ContactsViewModel(IShell shell, ILogger<ContactsViewModel> log, ContactService contacts, DocumentService docs)
    : ListEditorViewModel<Contact>(shell, log)
{
    public override string Title => "Контактен регистър";
    public IReadOnlyList<Option<ContactType>> TypeOptions => Options.ContactTypes;
    public IReadOnlyList<Option<ContactType?>> TypeFilterOptions => Options.ContactTypeFilter;
    public ObservableCollection<Document> ContactDocuments { get; } = [];

    [ObservableProperty] private ContactType? _typeFilter;

    partial void OnTypeFilterChanged(ContactType? value) => _ = ReloadAsync();

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        if (parameter is int id) await SelectByIdAsync(id);
        else await ReloadAsync();
    }

    protected override async Task<IEnumerable<Contact>> LoadAsync() => await contacts.SearchAsync(SearchText, TypeFilter);

    protected override Contact Clone(Contact c) => new()
    {
        Id = c.Id, Name = c.Name, Type = c.Type, Eik = c.Eik, ContactPerson = c.ContactPerson, Address = c.Address, City = c.City,
        PostalCode = c.PostalCode, Phone = c.Phone, Email = c.Email, Notes = c.Notes, CreatedAt = c.CreatedAt
    };

    protected override Task<Contact> SaveItemAsync(Contact item) => contacts.SaveAsync(item);

    protected override async Task DeleteItemAsync(Contact item)
    {
        var n = await contacts.CountDocumentsAsync(item.Id);
        if (n > 0 && !Dialogs.Confirm($"Контактът е свързан с {(n == 1 ? "1 документ" : $"{n} документа")}. Документите ще бъдат запазени, но връзката с контакта ще бъде премахната. Продължавате ли?",
                "Изтриване на контакт", true, "Изтрий")) throw new OperationCanceledException();
        await contacts.DeleteAsync(item.Id);
    }

    protected override string Describe(Contact item) => item.Name;

    protected override void AttachEditor(Contact item) => _ = LoadDocumentsAsync(item.Id);

    private async Task LoadDocumentsAsync(int contactId)
    {
        ContactDocuments.Clear();
        if (contactId == 0) return;
        foreach (var d in await docs.SearchAsync(new DocumentFilter { ContactId = contactId, Archived = null, Take = 100, IncludeFiles = false })) ContactDocuments.Add(d);
    }

    [RelayCommand]
    private Task OpenDocumentAsync(Document? d) => d is null
        ? Task.CompletedTask
        : d.IsArchived ? Shell.NavigateAsync(typeof(ArchiveViewModel), d.Id) : Shell.NavigateAsync(typeof(RegisterViewModel), new DocumentNavigation(d.Direction, d.Id));

    [RelayCommand]
    private void SendEmail()
    {
        if (Editing?.Email is not { Length: > 0 } email) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("mailto:" + email) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Dialogs.Warn($"На този компютър няма настроена програма за поща. Адресът е {email}.", "Имейл");
        }
    }
}

// ---------------------------------------------------------------- Обратни разписки

public record ReceiptNavigation(int DocumentId);

public partial class ReceiptsViewModel(IShell shell, ILogger<ReceiptsViewModel> log, ReceiptService receipts, DocumentService docs,
    SettingsService settings, IClock clock) : ListEditorViewModel<ReturnReceipt>(shell, log)
{
    public override string Title => "Обратни разписки и пощенски услуги";
    public IReadOnlyList<Option<ReceiptStatus>> StatusOptions => Options.ReceiptStatuses;
    public IReadOnlyList<Option<ReceiptStatus?>> StatusFilterOptions => Options.ReceiptStatusFilter;

    [ObservableProperty] private ReceiptStatus? _statusFilter;
    [ObservableProperty] private IReadOnlyList<Option<int>> _documentOptions = [];

    partial void OnStatusFilterChanged(ReceiptStatus? value) => _ = ReloadAsync();

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        var outgoing = await docs.SearchAsync(new DocumentFilter { Direction = DocumentDirection.Outgoing, Archived = null, Take = 500 });
        DocumentOptions = outgoing.Select(d => new Option<int>(d.Id, $"{d.RegIndex} – {d.Correspondent}")).ToList();
        if (parameter is ReceiptStatus status)
        {
            SearchText = "";
            StatusFilter = status;
        }
        await ReloadAsync();
        if (parameter is ReceiptNavigation nav && CanEdit)
        {
            New();
            var doc = outgoing.FirstOrDefault(d => d.Id == nav.DocumentId);
            if (Editing is not null && doc is not null)
            {
                Editing.DocumentId = doc.Id;
                Editing.Recipient = doc.Correspondent;
                OnPropertyChanged(nameof(Editing));
            }
        }
    }

    protected override async Task<IEnumerable<ReturnReceipt>> LoadAsync() => await receipts.SearchAsync(SearchText, StatusFilter);

    protected override ReturnReceipt CreateNew() => new() { SentDate = clock.Today, Status = ReceiptStatus.Sent };

    protected override ReturnReceipt Clone(ReturnReceipt r) => new()
    {
        Id = r.Id, DocumentId = r.DocumentId, Document = r.Document, TrackingNumber = r.TrackingNumber, Recipient = r.Recipient,
        SentDate = r.SentDate, Status = r.Status, ReceivedDate = r.ReceivedDate, ReceivedBy = r.ReceivedBy, Notes = r.Notes
    };

    protected override Task<ReturnReceipt> SaveItemAsync(ReturnReceipt item) => receipts.SaveAsync(item);
    protected override Task DeleteItemAsync(ReturnReceipt item) => receipts.DeleteAsync(item.Id);
    protected override string Describe(ReturnReceipt item) => item.TrackingNumber.Length > 0 ? item.TrackingNumber : item.Recipient;

    /// <summary>Отпечатва адресен етикет (плик) за избраната пратка.</summary>
    [RelayCommand]
    private async Task PrintLabelAsync()
    {
        if (Editing is not { DocumentId: > 0 } r) return;
        await RunAsync(async () =>
        {
            var org = await OrganizationInfo.LoadAsync(settings);
            var doc = await docs.GetAsync(r.DocumentId);
            var address = doc?.Contact?.FullAddress ?? "";
            static string E(string? s) => System.Net.WebUtility.HtmlEncode(s ?? "");
            var html = $$$"""
                <!doctype html><html lang="bg"><head><meta charset="utf-8"><title>Адресен етикет</title>
                <style>body{font-family:'Segoe UI',Arial;margin:0}.env{width:220mm;height:110mm;border:1px dashed #999;position:relative;margin:10mm;padding:10mm;box-sizing:border-box}
                .from{font-size:11pt;line-height:1.5}.to{position:absolute;left:105mm;top:50mm;font-size:14pt;line-height:1.6}
                .lbl{font-size:9pt;color:#666;text-transform:uppercase}.code{position:absolute;right:10mm;top:10mm;font-family:Consolas,monospace;font-size:12pt}
                @media print{.env{border:none;margin:0}@page{size:220mm 110mm;margin:0}}</style></head><body onload="window.print()">
                <div class="env"><div class="from"><div class="lbl">Подател</div><b>{{{E(org.Name)}}}</b><br>{{{E(org.Address)}}}<br>{{{E(org.City)}}}</div>
                <div class="code">{{{E(r.TrackingNumber)}}}</div>
                <div class="to"><div class="lbl">Получател</div><b>{{{E(r.Recipient)}}}</b><br>{{{E(address)}}}</div></div></body></html>
                """;
            var file = Path.Combine(Path.GetTempPath(), $"chitalium-label-{Guid.NewGuid():N}.html");
            await File.WriteAllTextAsync(file, html);
            Dialogs.OpenPath(file);
        });
    }

    [RelayCommand]
    private Task OpenDocumentAsync() => Editing is { DocumentId: > 0 } r
        ? Shell.NavigateAsync(typeof(RegisterViewModel), new DocumentNavigation(DocumentDirection.Outgoing, r.DocumentId))
        : Task.CompletedTask;
}

// ---------------------------------------------------------------- Задачи

public partial class TasksViewModel(IShell shell, ILogger<TasksViewModel> log, TaskService tasks, UserService users, DocumentService docs)
    : ListEditorViewModel<WorkTask>(shell, log)
{
    public override string Title => "Резолюции и задачи";
    public IReadOnlyList<Option<TaskState>> StateOptions => Options.TaskStates;

    [ObservableProperty] private bool _openOnly = true;
    [ObservableProperty] private bool _mineOnly;
    [ObservableProperty] private IReadOnlyList<Option<int?>> _assigneeOptions = [];
    [ObservableProperty] private IReadOnlyList<Option<int?>> _documentOptions = [];

    partial void OnOpenOnlyChanged(bool value) => _ = ReloadAsync();
    partial void OnMineOnlyChanged(bool value) => _ = ReloadAsync();

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        AssigneeOptions = Options.WithNone(await users.GetAllAsync());
        var list = await docs.SearchAsync(new DocumentFilter { Archived = false, Take = 500 });
        DocumentOptions = [new Option<int?>(null, "— без документ —"), .. list.Select(d => new Option<int?>(d.Id, $"{d.RegIndex} – {d.Subject}"))];
        if (parameter is int id)
        {
            OpenOnly = false;
            await SelectByIdAsync(id);
        }
        else
        {
            if (parameter is "open")
            {
                // От началната страница: същите задачи, които брои картата.
                SearchText = "";
                MineOnly = false;
                OpenOnly = true;
            }
            await ReloadAsync();
        }
    }

    protected override async Task<IEnumerable<WorkTask>> LoadAsync() =>
        await tasks.SearchAsync(SearchText, OpenOnly, MineOnly ? Shell.User.User?.Id : null);

    protected override void PrepareEditor(WorkTask item)
    {
        AssigneeOptions = AssigneeOptions.Keeping(item.AssigneeId, Items.FirstOrDefault(t => t.Id == item.Id)?.Assignee?.FullName);
        DocumentOptions = DocumentOptions.Keeping(item.DocumentId, item.Document is { } d ? $"{d.RegIndex} – {d.Subject}" : null);
    }

    protected override WorkTask CreateNew() => new() { Author = Shell.User.User?.FullName, DueDate = DateTime.Today.AddDays(7) };

    protected override WorkTask Clone(WorkTask t) => new()
    {
        Id = t.Id, DocumentId = t.DocumentId, Document = t.Document, Title = t.Title, Resolution = t.Resolution, Author = t.Author,
        AssigneeId = t.AssigneeId, DueDate = t.DueDate, State = t.State, CreatedAt = t.CreatedAt, CompletedAt = t.CompletedAt
    };

    protected override Task<WorkTask> SaveItemAsync(WorkTask item) => tasks.SaveAsync(item);
    protected override Task DeleteItemAsync(WorkTask item) => tasks.DeleteAsync(item.Id);
    protected override string Describe(WorkTask item) => item.Title;

    [RelayCommand]
    private async Task CompleteAsync(WorkTask? t)
    {
        t ??= Editing;
        if (t is not { Id: > 0 }) return;
        if (Editing?.Id == t.Id && EditorChanged)
        {
            Dialogs.Info("Първо запишете промените по задачата.");
            return;
        }
        if (await RunAsync(() => tasks.SetStateAsync(t.Id, TaskState.Done), "Задачата е изпълнена."))
        {
            await ReloadAsync();
            if (Editing?.Id == t.Id)
            {
                Editing.State = TaskState.Done;
                AcceptSnapshot();
                OnPropertyChanged(nameof(Editing));
            }
        }
    }

    [RelayCommand]
    private Task OpenDocumentAsync() => Editing?.Document is { } d
        ? Shell.NavigateAsync(typeof(RegisterViewModel), new DocumentNavigation(d.Direction, d.Id))
        : Task.CompletedTask;
}

// ---------------------------------------------------------------- Номенклатура

public partial class NomenclatureViewModel(IShell shell, ILogger<NomenclatureViewModel> log, CaseFileService caseFiles)
    : ListEditorViewModel<CaseFile>(shell, log)
{
    private Dictionary<int, int> _counts = [];

    public override string Title => "Номенклатура на делата";
    public int DocumentCount => Editing is { Id: > 0 } c ? _counts.GetValueOrDefault(c.Id) : 0;

    public override Task OnNavigatedToAsync(object? parameter) => ReloadAsync();

    protected override async Task<IEnumerable<CaseFile>> LoadAsync()
    {
        _counts = await caseFiles.CountDocumentsAsync();
        var all = await caseFiles.GetAllAsync();
        var terms = SearchNormalizer.Terms(SearchText);
        return all.Where(c => terms.All(SearchNormalizer.Normalize(c.Index, c.Title, c.Section).Contains));
    }

    protected override CaseFile Clone(CaseFile c) => new()
    {
        Id = c.Id, Index = c.Index, Title = c.Title, Section = c.Section, RetentionYears = c.RetentionYears, IsActive = c.IsActive, Notes = c.Notes
    };

    protected override void AttachEditor(CaseFile item) => OnPropertyChanged(nameof(DocumentCount));
    protected override Task<CaseFile> SaveItemAsync(CaseFile item) => caseFiles.SaveAsync(item);
    protected override Task DeleteItemAsync(CaseFile item) => caseFiles.DeleteAsync(item.Id);
    protected override string Describe(CaseFile item) => item.Display;
}

// ---------------------------------------------------------------- Потребители

public partial class UsersViewModel(IShell shell, ILogger<UsersViewModel> log, UserService users, AuditService audit)
    : ListEditorViewModel<User>(shell, log)
{
    public override string Title => "Потребители и права";
    public IReadOnlyList<Option<UserRole>> RoleOptions => Options.UserRoles;
    public ListCollection<AuditEntry> AuditLog { get; } = [];

    [ObservableProperty] private string _newPassword = "";
    [ObservableProperty] private string _auditFilter = "";
    [ObservableProperty] private DateTime? _auditFrom = DateTime.Today.AddDays(-30);
    [ObservableProperty] private DateTime? _auditTo = DateTime.Today;
    [ObservableProperty] private string? _chainStatus;
    [ObservableProperty] private bool _chainOk = true;

    partial void OnAuditFilterChanged(string value) => _ = AfterTypingAsync(() => value == AuditFilter, LoadAuditAsync);
    private int _auditVersion;
    partial void OnAuditFromChanged(DateTime? value) => _ = LoadAuditAsync();
    partial void OnAuditToChanged(DateTime? value) => _ = LoadAuditAsync();

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        if (!IsAdmin)
        {
            Dialogs.Warn("Този раздел е достъпен само за администратори.");
            return;
        }
        await ReloadAsync();
        await LoadAuditAsync();
    }

    protected override async Task<IEnumerable<User>> LoadAsync()
    {
        var terms = SearchNormalizer.Terms(SearchText);
        return (await users.GetAllAsync()).Where(u => terms.All(SearchNormalizer.Normalize(u.UserName, u.FullName).Contains));
    }

    protected override User CreateNew() => new() { Role = UserRole.Clerk, IsActive = true };

    protected override User Clone(User u) => new()
    {
        Id = u.Id, UserName = u.UserName, FullName = u.FullName, Role = u.Role, IsActive = u.IsActive, LastLoginAt = u.LastLoginAt,
        MustChangePassword = u.MustChangePassword, CreatedAt = u.CreatedAt, LockedUntil = u.LockedUntil
    };

    protected override void AttachEditor(User item) => NewPassword = "";
    protected override string SnapshotExtra(User item) => NewPassword;

    protected override async Task<User> SaveItemAsync(User item)
    {
        var saved = await users.SaveAsync(item, string.IsNullOrEmpty(NewPassword) ? null : NewPassword);
        NewPassword = "";
        await LoadAuditAsync();
        return saved;
    }

    protected override Task DeleteItemAsync(User item) =>
        throw new ValidationException("Потребителите не се изтриват, за да се запази историята на действията им. Деактивирайте профила.");

    protected override string Describe(User item) => item.UserName;

    private async Task LoadAuditAsync()
    {
        try
        {
            var version = ++_auditVersion;
            var list = await audit.GetAsync(AuditFrom, AuditTo, AuditFilter, 2000);
            if (version == _auditVersion) AuditLog.Reset(list);
        }
        catch (Exception ex)
        {
            Log.LogError(ex, "Грешка при зареждане на историята");
        }
    }

    [RelayCommand]
    private async Task VerifyChainAsync()
    {
        int? broken = null;
        if (!await RunAsync(async () => broken = await audit.VerifyChainAsync())) return;
        ChainOk = broken is null;
        ChainStatus = broken is null
            ? "Историята на действията е непокътната – няма изтрити или променени записи."
            : $"ВНИМАНИЕ: открита е намеса в историята (запис № {broken}). Записи са променени или изтрити извън програмата.";
    }
}
