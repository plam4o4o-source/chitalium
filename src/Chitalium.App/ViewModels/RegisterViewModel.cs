using System.Collections.ObjectModel;
using System.ComponentModel;
using Chitalium.App.Infrastructure;
using Chitalium.Core;
using Chitalium.Reports;
using Chitalium.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace Chitalium.App.ViewModels;

/// <summary>Редактируемите полета на документ.</summary>
public partial class DocumentEditor : ObservableObject
{
    [ObservableProperty] private DateTime _regDate = DateTime.Today;
    [ObservableProperty] private string _subject = "";
    [ObservableProperty] private string _documentType = "Писмо";
    [ObservableProperty] private string _correspondent = "";
    [ObservableProperty] private int? _contactId;
    [ObservableProperty] private string? _externalNumber;
    [ObservableProperty] private DateTime? _externalDate;
    [ObservableProperty] private DeliveryMethod _deliveryMethod;
    [ObservableProperty] private DocumentStatus _status;
    [ObservableProperty] private DateTime? _dueDate;
    [ObservableProperty] private int? _caseFileId;
    [ObservableProperty] private int? _relatedDocumentId;
    [ObservableProperty] private int _pageCount = 1;
    [ObservableProperty] private string? _notes;

    public void Load(Document d)
    {
        RegDate = d.RegDate;
        Subject = d.Subject;
        DocumentType = d.DocumentType;
        Correspondent = d.Correspondent;
        ContactId = d.ContactId;
        ExternalNumber = d.ExternalNumber;
        ExternalDate = d.ExternalDate;
        DeliveryMethod = d.DeliveryMethod;
        Status = d.Status;
        DueDate = d.DueDate;
        CaseFileId = d.CaseFileId;
        RelatedDocumentId = d.RelatedDocumentId;
        PageCount = d.PageCount;
        Notes = d.Notes;
    }

    public void ApplyTo(Document d)
    {
        d.RegDate = RegDate;
        d.Subject = Subject;
        d.DocumentType = DocumentType;
        d.Correspondent = Correspondent;
        d.ContactId = ContactId;
        d.ExternalNumber = ExternalNumber;
        d.ExternalDate = ExternalDate;
        d.DeliveryMethod = DeliveryMethod;
        d.Status = Status;
        d.DueDate = DueDate;
        d.CaseFileId = CaseFileId;
        d.RelatedDocumentId = RelatedDocumentId;
        d.PageCount = PageCount;
        d.Notes = Notes;
    }
}

public partial class RegisterViewModel : ViewModelBase
{
    private readonly DocumentService _docs;
    private readonly AttachmentService _files;
    private readonly TaskService _tasks;
    private readonly ContactService _contacts;
    private readonly CaseFileService _caseFiles;
    private readonly Chitalium.Reports.ExternalDocumentService _external;
    private readonly Chitalium.Reports.EmailImportService _mailImport;
    private readonly Chitalium.Reports.EmailSender _mailSender;
    private readonly BackgroundIndexer _indexer;
    private readonly UserService _users;
    private readonly AuditService _audit;
    private readonly ReportService _reports;
    private readonly IClock _clock;
    private Document? _current;
    private bool _loading;

    public RegisterViewModel(IShell shell, ILogger<RegisterViewModel> log, DocumentService docs, AttachmentService files, TaskService tasks,
        ContactService contacts, CaseFileService caseFiles, UserService users, AuditService audit, ReportService reports, IClock clock,
        Chitalium.Reports.ExternalDocumentService external, Chitalium.Reports.EmailImportService mailImport, Chitalium.Reports.EmailSender mailSender,
        BackgroundIndexer indexer)
        : base(shell, log)
    {
        _indexer = indexer;
        _mailImport = mailImport;
        _mailSender = mailSender;
        _docs = docs;
        _files = files;
        _tasks = tasks;
        _contacts = contacts;
        _caseFiles = caseFiles;
        _external = external;
        _users = users;
        _audit = audit;
        _reports = reports;
        _clock = clock;
        Editor.PropertyChanged += OnEditorChanged;
        // Началните стойности не бива да пускат търсене – то идва при отварянето на страницата.
        _loading = true;
        From = new DateTime(clock.Today.Year, 1, 1);
        To = clock.Today;
        _loading = false;
    }

    public DocumentDirection Direction { get; private set; }
    public bool IsIncoming => Direction == DocumentDirection.Incoming;
    public bool IsOutgoing => Direction == DocumentDirection.Outgoing;
    public override string Title => IsIncoming ? "Входяща кореспонденция" : "Изходяща кореспонденция";
    public string Icon => IsIncoming ? Icons.Mail : Icons.Send;
    public string CorrespondentLabel => IsIncoming ? "Подател" : "Получател";
    public string NewLabel => IsIncoming ? "Нов входящ" : "Нов изходящ";

    public DocumentEditor Editor { get; } = new();
    public ListCollection<Document> Documents { get; } = [];
    public ObservableCollection<Attachment> Attachments { get; } = [];
    public ObservableCollection<WorkTask> DocTasks { get; } = [];
    public ObservableCollection<ReturnReceipt> Receipts { get; } = [];
    public ObservableCollection<AuditEntry> History { get; } = [];
    public IReadOnlyList<string> DocumentTypes => EnumText.DocumentTypes;
    public IReadOnlyList<Option<DocumentStatus?>> StatusFilterOptions => Options.DocumentStatusFilter;
    public IReadOnlyList<Option<DocumentStatus>> StatusOptions => Options.DocumentStatuses;
    public IReadOnlyList<Option<DeliveryMethod>> DeliveryOptions => Options.DeliveryMethods;

    [ObservableProperty] private IReadOnlyList<Option<int?>> _caseFileOptions = [];
    [ObservableProperty] private IReadOnlyList<Option<int?>> _caseFileFilterOptions = [];
    [ObservableProperty] private IReadOnlyList<Option<int?>> _assigneeOptions = [];
    [ObservableProperty] private IReadOnlyList<Contact> _contactOptions = [];
    [ObservableProperty] private IReadOnlyList<Option<int?>> _relatedOptions = [];

    [ObservableProperty] private DateTime? _from;
    [ObservableProperty] private DateTime? _to;
    [ObservableProperty] private DocumentStatus? _statusFilter;
    [ObservableProperty] private int? _caseFileFilter;
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private bool _overdueOnly;
    [ObservableProperty] private bool _openOnly;

    [ObservableProperty] private Document? _selectedDocument;
    [ObservableProperty] private bool _isEditorOpen;
    [ObservableProperty] private bool _isNew;
    [ObservableProperty] private bool _isDirty;
    [ObservableProperty] private string _regIndexText = "";
    [ObservableProperty] private Contact? _selectedContact;

    [ObservableProperty] private string _newTaskTitle = "";
    [ObservableProperty] private int? _newTaskAssignee;
    [ObservableProperty] private DateTime? _newTaskDue;

    public int ResultCount => Documents.Count;
    public override bool HasUnsavedChanges => IsEditorOpen && IsDirty;
    public bool HasCurrent => _current is not null && !IsNew;

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        var nav = parameter as DocumentNavigation;
        Direction = nav?.Direction ?? (parameter as DocumentDirection? ?? DocumentDirection.Incoming);
        OnPropertyChanged(string.Empty);

        await RunAsync(async () =>
        {
            var files = await _caseFiles.GetAllAsync(activeOnly: true);
            CaseFileOptions = Options.WithNone(files);
            CaseFileFilterOptions = Options.WithNone(files, "Всички дела");
            AssigneeOptions = Options.WithNone(await _users.GetAllAsync());
            ContactOptions = await _contacts.SearchAsync();
            var opposite = await _docs.SearchAsync(new DocumentFilter
            {
                Direction = IsIncoming ? DocumentDirection.Outgoing : DocumentDirection.Incoming, Archived = null, Take = 300, IncludeFiles = false
            });
            RelatedOptions = [new Option<int?>(null, "— няма —"), .. opposite.Select(d => new Option<int?>(d.Id, $"{d.RegIndex} – {d.Subject}"))];
        });

        if (nav is { ResetFilters: true })
        {
            _loading = true;
            SearchText = "";
            StatusFilter = null;
            CaseFileFilter = null;
            OverdueOnly = false;
            OpenOnly = nav.OpenOnly;
            // Неприключените документи се показват от всички години, както ги брои картата.
            From = nav.OpenOnly ? null : new DateTime(_clock.Today.Year, 1, 1);
            To = nav.OpenOnly ? null : _clock.Today;
            _loading = false;
        }
        if (nav is { DocumentId: > 0 })
        {
            // Документ, отворен от търсенето или от началното табло – показваме го независимо от филтрите.
            _loading = true;
            From = null;
            To = null;
            _loading = false;
        }
        await SearchAsync();

        if (nav is { CreateNew: true }) await NewAsync();
        else if (nav is { DocumentId: > 0 })
        {
            SelectedDocument = Documents.FirstOrDefault(d => d.Id == nav.DocumentId);
            if (SelectedDocument is null) await OpenAsync(nav.DocumentId);
        }
        if (nav is { CreateNew: true, ReplyTo: { } src })
        {
            SelectedContact = ContactOptions.FirstOrDefault(c => c.Id == src.ContactId);
            Editor.Correspondent = src.Correspondent;
            Editor.ContactId = src.ContactId;
            Editor.RelatedDocumentId = src.Id;
            Editor.CaseFileId = src.CaseFileId;
            Editor.Subject = $"Отговор на {src.RegIndex} – {src.Subject}";
        }
    }

    partial void OnSearchTextChanged(string value) => _ = AfterTypingAsync(() => value == SearchText, SearchAsync);
    private int _searchVersion;
    partial void OnStatusFilterChanged(DocumentStatus? value) => _ = SearchAsync();
    partial void OnCaseFileFilterChanged(int? value) => _ = SearchAsync();
    partial void OnOverdueOnlyChanged(bool value) => _ = SearchAsync();
    partial void OnOpenOnlyChanged(bool value) => _ = SearchAsync();
    partial void OnFromChanged(DateTime? value) => _ = SearchAsync();
    partial void OnToChanged(DateTime? value) => _ = SearchAsync();

    [RelayCommand]
    private async Task SearchAsync()
    {
        if (_loading) return;
        var version = ++_searchVersion;
        try
        {
            var list = await _docs.SearchAsync(new DocumentFilter
            {
                Direction = Direction,
                Text = SearchText,
                From = From,
                To = To,
                Status = StatusFilter,
                CaseFileId = CaseFileFilter,
                OverdueOnly = OverdueOnly,
                OpenOnly = OpenOnly
            });
            if (version != _searchVersion) return; // междувременно е пуснато по-ново търсене
            var selectedId = SelectedDocument?.Id;
            Documents.Reset(list);
            OnPropertyChanged(nameof(ResultCount));
            if (selectedId is { } id && !IsNew)
            {
                _loading = true;
                SelectedDocument = Documents.FirstOrDefault(d => d.Id == id);
                _loading = false;
            }
        }
        catch (Exception ex)
        {
            Log.LogError(ex, "Грешка при търсене в регистъра");
        }
    }

    [RelayCommand]
    private void ClearFilters()
    {
        _loading = true;
        SearchText = "";
        StatusFilter = null;
        CaseFileFilter = null;
        OverdueOnly = false;
        OpenOnly = false;
        From = new DateTime(_clock.Today.Year, 1, 1);
        To = _clock.Today;
        _loading = false;
        _ = SearchAsync();
    }

    partial void OnSelectedDocumentChanged(Document? value)
    {
        if (_loading || value is null || value.Id == _current?.Id) return;
        if (HasUnsavedChanges && !Dialogs.Confirm("Имате незаписани промени в документа. Да бъдат ли отхвърлени?", "Незаписани промени", true, "Отхвърли"))
        {
            // Таблицата още записва избора си – връщането се прави след това, иначе остава маркиран другият ред.
            System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(() =>
            {
                _loading = true;
                SelectedDocument = null;
                SelectedDocument = Documents.FirstOrDefault(d => d.Id == _current?.Id);
                _loading = false;
            });
            return;
        }
        _ = OpenAsync(value.Id);
    }

    private int _openVersion;

    /// <summary>Действията, които презареждат документа, не бива мълчаливо да отхвърлят написаното във формата.</summary>
    private bool RequireSaved()
    {
        if (!HasUnsavedChanges) return true;
        Dialogs.Info("Първо запишете промените в документа.");
        return false;
    }

    private async Task OpenAsync(int id)
    {
        var version = ++_openVersion;
        await RunAsync(async () =>
        {
            var doc = await _docs.GetAsync(id) ?? throw new ValidationException("Документът не е намерен.");
            if (version != _openVersion) return; // междувременно е избран друг документ
            _current = doc;
            _loading = true;
            CaseFileOptions = CaseFileOptions.Keeping(doc.CaseFileId, doc.CaseFile?.Display);
            RelatedOptions = RelatedOptions.Keeping(doc.RelatedDocumentId, doc.RelatedDocument is { } rel ? $"{rel.RegIndex} – {rel.Subject}" : null);
            Editor.Load(doc);
            SelectedContact = ContactOptions.FirstOrDefault(c => c.Id == doc.ContactId);
            _loading = false;
            IsNew = false;
            IsDirty = false;
            RegIndexText = doc.RegIndex;
            IsEditorOpen = true;
            await LoadDetailsAsync(doc);
            OnPropertyChanged(nameof(HasCurrent));
        });
    }

    private async Task LoadDetailsAsync(Document doc)
    {
        Attachments.Clear();
        foreach (var a in doc.Attachments.OrderBy(a => a.AddedAt)) Attachments.Add(a);
        var tasks = await _tasks.ForDocumentAsync(doc.Id);
        if (_current?.Id != doc.Id) return;
        DocTasks.Clear();
        foreach (var t in tasks) DocTasks.Add(t);
        Receipts.Clear();
        foreach (var r in doc.Receipts.OrderByDescending(r => r.SentDate)) Receipts.Add(r);
        var history = await _audit.ForEntityAsync("Document", doc.Id);
        if (_current?.Id != doc.Id) return;
        History.Clear();
        foreach (var h in history) History.Add(h);
    }

    [RelayCommand]
    private async Task NewAsync()
    {
        if (!CanEdit) return;
        if (HasUnsavedChanges && !Dialogs.Confirm("Имате незаписани промени. Да бъдат ли отхвърлени?", "Незаписани промени", true, "Отхвърли")) return;
        _openVersion++;
        _current = null;
        _loading = true;
        SelectedDocument = null;
        Editor.Load(new Document
        {
            Direction = Direction,
            RegDate = _clock.Today,
            DeliveryMethod = IsIncoming ? DeliveryMethod.Post : DeliveryMethod.RegisteredPost
        });
        SelectedContact = null;
        _loading = false;
        Attachments.Clear();
        DocTasks.Clear();
        Receipts.Clear();
        History.Clear();
        IsNew = true;
        IsDirty = false;
        IsEditorOpen = true;
        await UpdatePreviewAsync();
        OnPropertyChanged(nameof(HasCurrent));
    }

    /// <summary>Създава изходящ документ – отговор на избрания входящ.</summary>
    [RelayCommand]
    private async Task ReplyAsync()
    {
        if (_current is null || !IsIncoming) return;
        var source = _current;
        await Shell.NavigateAsync(typeof(RegisterViewModel), new DocumentNavigation(DocumentDirection.Outgoing, 0, true) { ReplyTo = source });
    }

    private async Task UpdatePreviewAsync()
    {
        if (IsNew) RegIndexText = "Ще получи № " + await _docs.PreviewNextIndexAsync(Direction, Editor.RegDate);
    }

    private void OnEditorChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_loading) return;
        IsDirty = true;
        // Въведен е друг кореспондент: връзката със стария контакт отпада (иначе писмото би тръгнало към неговия адрес).
        if (e.PropertyName == nameof(DocumentEditor.Correspondent) && Editor.ContactId is not null
            && ContactOptions.FirstOrDefault(c => c.Id == Editor.ContactId) is { } contact
            && !Editor.Correspondent.Contains(contact.Name, StringComparison.CurrentCultureIgnoreCase))
        {
            Editor.ContactId = null;
            SelectedContact = null;
        }
        if (e.PropertyName == nameof(DocumentEditor.RegDate)) _ = UpdatePreviewAsync();
    }

    partial void OnSelectedContactChanged(Contact? value)
    {
        if (_loading || value is null) return;
        // Първо връзката, после името: проверката при смяна на кореспондента гледа избрания контакт.
        Editor.ContactId = value.Id;
        Editor.Correspondent = value.Name;
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (!IsEditorOpen) return;
        await RunAsync(async () =>
        {
            Document saved;
            if (IsNew)
            {
                var doc = new Document { Direction = Direction };
                Editor.ApplyTo(doc);
                saved = await _docs.RegisterAsync(doc);
                Shell.Toast($"Документът е регистриран с № {saved.RegIndex}");
            }
            else
            {
                var doc = await _docs.GetAsync(_current!.Id) ?? throw new ValidationException("Документът вече не съществува.");
                Editor.ApplyTo(doc);
                saved = await _docs.UpdateAsync(doc);
                Shell.Toast("Промените са записани.");
            }
            IsNew = false;
            IsDirty = false;
            await SearchAsync();
            _loading = true;
            SelectedDocument = Documents.FirstOrDefault(d => d.Id == saved.Id);
            _loading = false;
            await OpenAsync(saved.Id);
        });
    }

    [RelayCommand]
    private async Task CancelAsync()
    {
        if (IsDirty && !Dialogs.Confirm("Да бъдат ли отхвърлени промените?", "Отказ", true, "Отхвърли")) return;
        IsDirty = false;
        if (_current is not null) await OpenAsync(_current.Id);
        else
        {
            IsEditorOpen = false;
            IsNew = false;
        }
    }

    [RelayCommand]
    private async Task CompleteAsync()
    {
        if (_current is null || !RequireSaved()) return;
        await RunAsync(() => _docs.SetStatusAsync(_current.Id, DocumentStatus.Completed), "Документът е приключен.");
        await SearchAsync();
        await OpenAsync(_current.Id);
    }

    [RelayCommand]
    private async Task ArchiveAsync()
    {
        if (_current is null || !RequireSaved()) return;
        if (!Dialogs.Confirm($"Документ {_current.RegIndex} ще бъде приключен и преместен в електронния архив. Продължавате ли?", "Архивиране", yes: "Архивирай")) return;
        if (await RunAsync(() => _docs.SetArchivedAsync(_current.Id, true), "Документът е преместен в архива."))
        {
            _current = null;
            IsEditorOpen = false;
            IsDirty = false;
            await SearchAsync();
        }
    }

    [RelayCommand]
    private async Task AddAttachmentsAsync()
    {
        var files = Dialogs.OpenFiles("Документи и изображения|*.pdf;*.doc;*.docx;*.xls;*.xlsx;*.odt;*.jpg;*.jpeg;*.png;*.tif;*.tiff|Всички файлове|*.*",
            "Прикачване на файлове");
        await AttachFilesAsync(files);
    }

    /// <summary>Сканира една или повече страници от скенера и ги прикачва като един PDF файл.</summary>
    [RelayCommand]
    private async Task ScanAsync()
    {
        if (_current is null || IsNew)
        {
            Dialogs.Info("Първо запишете (регистрирайте) документа, след това сканирайте.");
            return;
        }
        var folder = Path.Combine(Path.GetTempPath(), "chitalium-scan-" + Guid.NewGuid().ToString("N"));
        var pages = new List<string>();
        try
        {
            while (true)
            {
                string? page;
                try
                {
                    page = Scanner.ScanPage(folder);
                }
                catch (ValidationException ex)
                {
                    Dialogs.Warn(ex.Message, "Сканиране");
                    if (pages.Count == 0) return;
                    break;
                }
                if (page is null) break;
                pages.Add(page);
                if (!Dialogs.Confirm($"Сканирани страници: {pages.Count}. Ще сканирате ли още страница от същия документ?", "Сканиране",
                        yes: "Още страница", no: "Готово")) break;
            }
            if (pages.Count == 0) return;
            var pdf = Path.Combine(folder, $"Сканиран {string.Concat(_current.RegIndex.Split(Path.GetInvalidFileNameChars()))}.pdf");
            await Task.Run(() => Chitalium.Reports.ScanPdf.ImagesToPdf(pages, pdf));
            await AttachFilesAsync([pdf]);
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch { /* временни файлове */ }
        }
    }

    // ---------------------------------------------------------------- Имейл

    [RelayCommand]
    private async Task ImportEmailAsync()
    {
        var files = Dialogs.OpenFiles("Имейл писма (*.eml)|*.eml", "Изберете полученото писмо (.eml)");
        await ImportEmailsAsync(files);
    }

    /// <summary>Регистрира получени писма (.eml) като входящи документи – с избор и при плъзгане.</summary>
    public async Task ImportEmailsAsync(IEnumerable<string> files)
    {
        if (!CanEdit) return;
        var list = files.Where(Chitalium.Reports.EmailImportService.IsEmail).ToList();
        if (list.Count == 0) return;
        if (HasUnsavedChanges && !Dialogs.Confirm("Имате незаписани промени. Да бъдат ли отхвърлени?", "Незаписани промени", true, "Отхвърли")) return;
        Document? last = null;
        foreach (var file in list)
        {
            Chitalium.Reports.ReceivedEmail? mail = null;
            if (!await RunAsync(() => Task.Run(() => mail = Chitalium.Reports.EmailImportService.Read(file))) || mail is null) continue;
            var info = $"От: {mail.Correspondent}" + (mail.FromName.Length > 0 && mail.FromAddress.Length > 0 ? $" <{mail.FromAddress}>" : "") +
                       $"\nОтносно: {mail.Subject}" +
                       (mail.Date is { } d ? $"\nДата: {d:dd.MM.yyyy HH:mm}" : "") +
                       $"\nФайлове: писмото" + (mail.AttachmentNames.Count > 0 ? " + " + string.Join(", ", mail.AttachmentNames) : "");
            if (!Dialogs.Confirm(info + "\n\nДа бъде ли регистрирано като входящ документ?", "Регистриране на имейл", yes: "Регистрирай")) continue;
            await RunAsync(async () =>
            {
                last = await _mailImport.ImportAsync(file);
                Shell.Toast($"Писмото е регистрирано с № {last.RegIndex}.");
            });
        }
        if (last is null) return;
        _indexer.Kick();
        IsEditorOpen = false;
        IsDirty = false;
        await SearchAsync();
        _loading = true;
        SelectedDocument = Documents.FirstOrDefault(d => d.Id == last.Id);
        _loading = false;
        await OpenAsync(last.Id);
    }

    public void ShowDropHint() => Dialogs.Info("Изберете документ, за да прикачите файловете към него. Тук може да плъзнете само получено писмо (.eml).");

    [RelayCommand]
    private async Task SendEmailAsync()
    {
        if (_current is null || IsNew || !RequireSaved()) return;
        Chitalium.Reports.MailSettings? cfg = null;
        Document? doc = null;
        if (!await RunAsync(async () =>
            {
                cfg = await _mailSender.LoadSettingsAsync();
                doc = await _docs.GetAsync(_current.Id);
            }) || cfg is null || doc is null) return;
        if (!cfg.IsConfigured)
        {
            Dialogs.Info("Пощата още не е настроена. Попълнете картата „Имейл“ в Настройки (SMTP сървър, потребител и парола).", "Изпращане по имейл");
            return;
        }
        var w = new Views.SendEmailWindow(_mailSender, doc, doc.Contact?.Email?.Trim() ?? "", cfg.FromName.Length > 0 ? cfg.FromName : cfg.FromAddress)
        {
            Owner = System.Windows.Application.Current.MainWindow
        };
        if (w.ShowDialog() != true) return;
        Shell.Toast("Писмото е изпратено.");
        await OpenAsync(doc.Id);
    }

    /// <summary>Прикачва файлове (и при плъзгане с мишката).</summary>
    public async Task AttachFilesAsync(IEnumerable<string> files)
    {
        var list = files.Where(File.Exists).ToList();
        if (_current is null || IsNew)
        {
            if (list.Count > 0) Dialogs.Info("Първо запишете (регистрирайте) документа, след това прикачете файловете.");
            return;
        }
        if (list.Count == 0) return;
        if (await RunAsync(async () =>
            {
                foreach (var f in list) Attachments.Add(await _files.AddAsync(_current.Id, f));
            }, list.Count == 1 ? "Файлът е прикачен." : $"Прикачени са {list.Count} файла."))
        {
            _indexer.Kick(); // сканирани страници и снимки – разпознаване на текста във фонов режим
            await SearchAsync();
        }
    }

    [RelayCommand]
    private async Task OpenAttachmentAsync(Attachment? a)
    {
        if (a is null) return;
        await RunAsync(async () =>
        {
            if (!await _files.VerifyAsync(a))
                Dialogs.Warn("Файлът липсва или е променен след прикачването (контролната сума не съвпада). Проверете го или го възстановете от резервно копие.",
                    "Проверка на целостта");
            Dialogs.OpenPath(_files.GetFullPath(a));
        });
    }

    [RelayCommand]
    private async Task SaveAttachmentAsAsync(Attachment? a)
    {
        if (a is null) return;
        var target = Dialogs.SaveFile(a.FileName, "Всички файлове|*.*");
        if (target is null) return;
        await RunAsync(async () => await Task.Run(() => File.Copy(_files.GetFullPath(a), target, true)), "Файлът е записан.");
    }

    /// <summary>Създава копие на прикачения Word/PDF файл с вписан регистрационен номер.</summary>
    [RelayCommand]
    private async Task StampAttachmentAsync(Attachment? a)
    {
        if (a is null || _current is null || IsNew) return;
        if (!Chitalium.Reports.DocumentStamper.IsSupported(a.FileName))
        {
            Dialogs.Warn("Номер може да се впише само в документи Word (.docx) и PDF.");
            return;
        }
        await RunAsync(async () =>
        {
            var (stamped, warning) = await _external.StampAttachmentAsync(_current, a);
            Attachments.Add(stamped);
            if (warning is not null) Dialogs.Warn(warning, "Електронен подпис");
            Shell.Toast($"Номерът {_current.RegIndex} е вписан в „{stamped.FileName}“.");
            Dialogs.OpenPath(_files.GetFullPath(stamped));
        });
    }

    [RelayCommand]
    private async Task RemoveAttachmentAsync(Attachment? a)
    {
        if (a is null || !Dialogs.Confirm($"Да бъде ли премахнат файлът „{a.FileName}“?", "Премахване на файл", true, "Премахни")) return;
        if (await RunAsync(() => _files.RemoveAsync(a.Id), "Файлът е премахнат.")) Attachments.Remove(a);
    }

    [RelayCommand]
    private async Task AddTaskAsync()
    {
        if (_current is null || !RequireSaved()) return;
        if (string.IsNullOrWhiteSpace(NewTaskTitle))
        {
            Dialogs.Info("Въведете текста на резолюцията.");
            return;
        }
        await RunAsync(async () =>
        {
            var t = await _tasks.SaveAsync(new WorkTask
            {
                DocumentId = _current.Id,
                Title = NewTaskTitle.Trim(),
                Resolution = NewTaskTitle.Trim(),
                AssigneeId = NewTaskAssignee,
                DueDate = NewTaskDue,
                Author = Shell.User.User?.FullName
            });
            NewTaskTitle = "";
            NewTaskDue = null;
            if (_current.Status == DocumentStatus.Registered) await _docs.SetStatusAsync(_current.Id, DocumentStatus.InProgress);
            await OpenAsync(_current.Id);
            await SearchAsync();
        }, "Резолюцията е добавена.");
    }

    [RelayCommand]
    private async Task CompleteTaskAsync(WorkTask? t)
    {
        if (t is null || _current is null || !RequireSaved()) return;
        if (await RunAsync(() => _tasks.SetStateAsync(t.Id, TaskState.Done), "Задачата е отбелязана като изпълнена."))
            await OpenAsync(_current.Id);
    }

    [RelayCommand]
    private Task AddReceiptAsync() =>
        _current is null ? Task.CompletedTask : Shell.NavigateAsync(typeof(ReceiptsViewModel), new ReceiptNavigation(_current.Id));

    [RelayCommand]
    private Task GenerateAsync() =>
        _current is null ? Task.CompletedTask : Shell.NavigateAsync(typeof(GeneratorViewModel), _current.Id);

    [RelayCommand]
    private async Task ExportAsync()
    {
        var file = Dialogs.SaveFile($"{(IsIncoming ? "Входящ" : "Изходящ")} регистър {_clock.Today:yyyy-MM-dd}.xlsx", "Excel|*.xlsx");
        if (file is null) return;
        await RunAsync(async () =>
        {
            var table = await _reports.BuildAsync(IsIncoming ? ReportKind.IncomingRegister : ReportKind.OutgoingRegister,
                From ?? new DateTime(2000, 1, 1), To ?? _clock.Today);
            await Task.Run(() => ReportService.ExportXlsx(table, file));
            Dialogs.OpenPath(file);
        }, "Регистърът е експортиран.");
    }

    [RelayCommand]
    private async Task PrintAsync()
    {
        await RunAsync(async () =>
        {
            var table = await _reports.BuildAsync(IsIncoming ? ReportKind.IncomingRegister : ReportKind.OutgoingRegister,
                From ?? new DateTime(2000, 1, 1), To ?? _clock.Today);
            var file = Path.Combine(Path.GetTempPath(), $"chitalium-register-{Guid.NewGuid():N}.html");
            ReportService.ExportHtml(table, file);
            Dialogs.OpenPath(file);
        });
    }
}
