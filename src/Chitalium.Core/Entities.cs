namespace Chitalium.Core;

public abstract class Entity
{
    public int Id { get; set; }
}

/// <summary>Документ от входящия или изходящия регистър.</summary>
public class Document : Entity
{
    public DocumentDirection Direction { get; set; }
    /// <summary>Пореден номер в регистъра за съответната година.</summary>
    public int Number { get; set; }
    public int Year { get; set; }
    public DateTime RegDate { get; set; }
    /// <summary>Пълен регистрационен индекс, напр. „ВХ-0001/12.12.2026 г.“.</summary>
    public string RegIndex { get; set; } = "";
    public string Subject { get; set; } = "";
    public string DocumentType { get; set; } = "Писмо";
    public int? ContactId { get; set; }
    public Contact? Contact { get; set; }
    /// <summary>Подател (входящи) или получател (изходящи) – свободен текст.</summary>
    public string Correspondent { get; set; } = "";
    /// <summary>Номер на документа при подателя (за входящи).</summary>
    public string? ExternalNumber { get; set; }
    public DateTime? ExternalDate { get; set; }
    public DeliveryMethod DeliveryMethod { get; set; }
    public DocumentStatus Status { get; set; }
    public DateTime? DueDate { get; set; }
    public int? CaseFileId { get; set; }
    public CaseFile? CaseFile { get; set; }
    /// <summary>Връзка с документ, на който този е отговор.</summary>
    public int? RelatedDocumentId { get; set; }
    public Document? RelatedDocument { get; set; }
    public int PageCount { get; set; } = 1;
    public string? Notes { get; set; }
    public bool IsArchived { get; set; }
    public DateTime? ArchivedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    /// <summary>Нормализиран текст с малки букви за търсене (SQLite не сравнява кирилица без оглед на регистъра).</summary>
    public string SearchText { get; set; } = "";
    public List<Attachment> Attachments { get; set; } = [];
    public List<ReturnReceipt> Receipts { get; set; } = [];
    public List<WorkTask> Tasks { get; set; } = [];

    public bool IsOverdue(DateTime today) =>
        DueDate is { } d && Status != DocumentStatus.Completed && !IsArchived && d.Date < today.Date;

    /// <summary>За показване в таблиците.</summary>
    public bool IsOverdueNow => IsOverdue(DateTime.Today);
}

/// <summary>Прикачен файл, съхранен в хранилището на приложението.</summary>
public class Attachment : Entity
{
    public int DocumentId { get; set; }
    public Document? Document { get; set; }
    public string FileName { get; set; } = "";
    /// <summary>Път спрямо папката на хранилището.</summary>
    public string StoredPath { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long Size { get; set; }
    public DateTime AddedAt { get; set; }
    /// <summary>Текстът на файла (с малки букви) за търсене по съдържание. null – още не е обработен.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ContentText { get; set; }
}

/// <summary>Обратна разписка (известие за доставяне) към изходящ документ.</summary>
public class ReturnReceipt : Entity
{
    public int DocumentId { get; set; }
    public Document? Document { get; set; }
    /// <summary>Баркод / номер на пратката.</summary>
    public string TrackingNumber { get; set; } = "";
    public string Recipient { get; set; } = "";
    public DateTime SentDate { get; set; }
    public ReceiptStatus Status { get; set; }
    public DateTime? ReceivedDate { get; set; }
    public string? ReceivedBy { get; set; }
    public string? Notes { get; set; }
}

public class Contact : Entity
{
    public string Name { get; set; } = "";
    public ContactType Type { get; set; }
    public string? Eik { get; set; }
    public string? ContactPerson { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? PostalCode { get; set; }
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public string? Notes { get; set; }
    public DateTime CreatedAt { get; set; }
    public string SearchText { get; set; } = "";

    public string FullAddress => string.Join(", ", new[] { PostalCode, City, Address }.Where(s => !string.IsNullOrWhiteSpace(s)));
}

/// <summary>Позиция от номенклатурата на делата.</summary>
public class CaseFile : Entity
{
    /// <summary>Индекс на делото, напр. „01-05“.</summary>
    public string Index { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Section { get; set; }
    /// <summary>Срок на съхранение в години; 0 означава „постоянен“.</summary>
    public int RetentionYears { get; set; }
    public bool IsActive { get; set; } = true;
    public string? Notes { get; set; }

    public string RetentionText => RetentionYears <= 0 ? "Постоянен" : $"{RetentionYears} г.";
    public string Display => $"{Index} {Title}";
}

/// <summary>Резолюция / задача, евентуално свързана с документ.</summary>
public class WorkTask : Entity
{
    public int? DocumentId { get; set; }
    public Document? Document { get; set; }
    public string Title { get; set; } = "";
    /// <summary>Текст на резолюцията.</summary>
    public string? Resolution { get; set; }
    public string? Author { get; set; }
    public int? AssigneeId { get; set; }
    public User? Assignee { get; set; }
    public DateTime? DueDate { get; set; }
    public TaskState State { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? CompletedAt { get; set; }

    public bool IsOpen => State is TaskState.New or TaskState.InProgress;
    public bool IsOverdue(DateTime today) => IsOpen && DueDate is { } d && d.Date < today.Date;
    public bool IsOverdueNow => IsOverdue(DateTime.Today);
}

/// <summary>Свободно напомняне, създадено от потребител.</summary>
public class Reminder : Entity
{
    public string Title { get; set; } = "";
    public DateTime DueAt { get; set; }
    public int? DocumentId { get; set; }
    public Document? Document { get; set; }
    public bool IsDone { get; set; }
    public DateTime CreatedAt { get; set; }
}

public class User : Entity
{
    public string UserName { get; set; } = "";
    public string FullName { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public UserRole Role { get; set; }
    public bool IsActive { get; set; } = true;
    public bool MustChangePassword { get; set; }
    public int FailedLogins { get; set; }
    public DateTime? LockedUntil { get; set; }
    public DateTime? LastLoginAt { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>Запис от историята на действията. Записите са свързани с верига от хешове.</summary>
public class AuditEntry : Entity
{
    public DateTime Timestamp { get; set; }
    public string UserName { get; set; } = "";
    public string Action { get; set; } = "";
    public string? EntityType { get; set; }
    public int? EntityId { get; set; }
    public string? Details { get; set; }
    public string PrevHash { get; set; } = "";
    public string Hash { get; set; } = "";
}

public class Setting
{
    public string Key { get; set; } = "";
    public string? Value { get; set; }
}

/// <summary>Брояч за автоматичната номерация – по един за регистър и година.</summary>
public class NumberCounter : Entity
{
    public DocumentDirection Direction { get; set; }
    public int Year { get; set; }
    public int LastNumber { get; set; }
}

public class UpdateHistoryEntry : Entity
{
    public DateTime Timestamp { get; set; }
    public string FromVersion { get; set; } = "";
    public string? ToVersion { get; set; }
    public UpdateChannel Channel { get; set; }
    public UpdateHistoryStatus Status { get; set; }
    public string? Message { get; set; }
}

/// <summary>Позиция от инвентарната книга на имуществото (техника, обзавеждане, инструменти и др.).</summary>
public class InventoryItem : Entity
{
    /// <summary>Инвентарен номер, напр. „ИНВ-0001“. Уникален.</summary>
    public string InventoryNumber { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Група: Техника, Обзавеждане, Музикални инструменти, Носии и костюми…</summary>
    public string Category { get; set; } = "";
    /// <summary>Марка, модел, сериен номер, описание.</summary>
    public string? Description { get; set; }
    public int Quantity { get; set; } = 1;
    public string Unit { get; set; } = "бр.";
    /// <summary>Единична стойност в евро.</summary>
    public decimal UnitPrice { get; set; }
    public DateTime AcquiredOn { get; set; }
    public InventorySource Source { get; set; }
    /// <summary>Документ за придобиване: фактура, договор за дарение, протокол.</summary>
    public string? AcquisitionDocument { get; set; }
    /// <summary>Местонахождение: зала, кабинет, склад.</summary>
    public string? Location { get; set; }
    /// <summary>Материално отговорно лице.</summary>
    public string? ResponsiblePerson { get; set; }
    public InventoryStatus Status { get; set; }
    public DateTime? WrittenOffOn { get; set; }
    /// <summary>Основание за бракуване: № и дата на протокола, причина.</summary>
    public string? WriteOffReason { get; set; }
    public string? Notes { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public string SearchText { get; set; } = "";

    public decimal TotalValue => UnitPrice * Quantity;
    public bool IsWrittenOff => Status == InventoryStatus.WrittenOff;
}

/// <summary>Член на читалището (чл. 15 от ЗНЧ: индивидуални – действителни и спомагателни, и колективни).</summary>
public class Member : Entity
{
    /// <summary>Членски номер (в книгата на членовете). Уникален.</summary>
    public int Number { get; set; }
    public string FullName { get; set; } = "";
    public MemberKind Kind { get; set; }
    public string? Address { get; set; }
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public DateTime JoinedOn { get; set; }
    /// <summary>Дата на отписване (напускане, изключване, смърт). Празно – член е.</summary>
    public DateTime? LeftOn { get; set; }
    public string? LeftReason { get; set; }
    public string? Notes { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public string SearchText { get; set; } = "";
    public List<DuesPayment> Payments { get; set; } = [];

    public bool IsActive => LeftOn is null;
    /// <summary>Платил ли е членския внос за текущо показваната година (попълва се от услугата).</summary>
    public bool PaidForYear { get; set; }
}

/// <summary>Платен членски внос за година.</summary>
public class DuesPayment : Entity
{
    public int MemberId { get; set; }
    public Member? Member { get; set; }
    public int Year { get; set; }
    /// <summary>Сума в евро.</summary>
    public decimal Amount { get; set; }
    public DateTime PaidOn { get; set; }
    /// <summary>№ на квитанцията / касовия ордер.</summary>
    public string? Receipt { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>Член на настоятелството или проверителната комисия с мандат.</summary>
public class BodyMember : Entity
{
    public GoverningBody Body { get; set; }
    public string Name { get; set; } = "";
    /// <summary>Председател, заместник-председател, член…</summary>
    public string Position { get; set; } = "Член";
    public DateTime MandateFrom { get; set; }
    public DateTime? MandateTo { get; set; }
    public string? Phone { get; set; }
    public string? Notes { get; set; }
}

/// <summary>Заседание на общото събрание, настоятелството или проверителната комисия.</summary>
public class Meeting : Entity
{
    public GoverningBody Body { get; set; }
    public bool IsExtraordinary { get; set; }
    public DateTime Date { get; set; }
    public string Place { get; set; } = "";
    /// <summary>Дневен ред – по една точка на ред.</summary>
    public string Agenda { get; set; } = "";
    public MeetingStatus Status { get; set; }
    /// <summary>Номер на протокола – последователен за органа в рамките на годината.</summary>
    public int? ProtocolNumber { get; set; }
    public int? Present { get; set; }
    public int? Members { get; set; }
    public string? Chair { get; set; }
    public string? Secretary { get; set; }
    public string? Notes { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public List<MeetingDecision> Decisions { get; set; } = [];

    public string ProtocolText => ProtocolNumber is { } n ? $"Протокол № {n}/{Date:dd.MM.yyyy} г." : "";
}

/// <summary>Решение, взето на заседание.</summary>
public class MeetingDecision : Entity
{
    public int MeetingId { get; set; }
    public Meeting? Meeting { get; set; }
    public int Number { get; set; }
    public string Text { get; set; } = "";
    /// <summary>Гласуване, напр. „За – 7, против – 0, въздържали се – 1“.</summary>
    public string? Vote { get; set; }
    public string? Responsible { get; set; }
    public DateTime? DueDate { get; set; }
    public bool IsDone { get; set; }
}

/// <summary>Любителски състав, школа, клуб или друга постоянна дейност.</summary>
public class ActivityGroup : Entity
{
    public string Name { get; set; } = "";
    public GroupKind Kind { get; set; }
    public string? Leader { get; set; }
    public int Participants { get; set; }
    /// <summary>Възрастова група: деца, младежи, възрастни, смесена.</summary>
    public string? AgeGroup { get; set; }
    public string? Schedule { get; set; }
    public DateTime? FoundedOn { get; set; }
    public bool IsActive { get; set; } = true;
    public string? Notes { get; set; }
}

/// <summary>Културна проява: концерт, изложба, празник, участие във фестивал…</summary>
public class CulturalEvent : Entity
{
    public DateTime Date { get; set; }
    public string Title { get; set; } = "";
    public EventKind Kind { get; set; }
    public string? Place { get; set; }
    public int? GroupId { get; set; }
    public ActivityGroup? Group { get; set; }
    public int? Participants { get; set; }
    public int? Audience { get; set; }
    /// <summary>Награди, отличия, класиране.</summary>
    public string? Awards { get; set; }
    public string? Partners { get; set; }
    public string? Notes { get; set; }
}

/// <summary>
/// Запис в касовата книга (приход или разход по каса или банка). Наличността се изчислява –
/// не се пази, за да не може да се разминава със записите.
/// </summary>
public class CashEntry : Entity
{
    public CashAccount Account { get; set; }
    public DateTime Date { get; set; }
    public CashDirection Direction { get; set; }
    /// <summary>Сума в евро, винаги положителна.</summary>
    public decimal Amount { get; set; }
    /// <summary>№ на първичния документ: приходен/разходен касов ордер, фактура, банково извлечение.</summary>
    public string? DocumentNumber { get; set; }
    /// <summary>Основание (съдържание на операцията).</summary>
    public string Description { get; set; } = "";
    /// <summary>От/на кого.</summary>
    public string? Counterparty { get; set; }
    /// <summary>Вид приход или разход (членски внос, субсидия, наем, комунални…).</summary>
    public string Category { get; set; } = "";
    public int? ProjectId { get; set; }
    public Project? Project { get; set; }
    /// <summary>Записът е създаден от плащане на членски внос (поддържа се оттам).</summary>
    public int? DuesPaymentId { get; set; }
    /// <summary>Записът е създаден от парично дарение (поддържа се оттам).</summary>
    public int? DonationId { get; set; }
    /// <summary>Записът е създаден от платен наем на зала (поддържа се оттам).</summary>
    public int? BookingId { get; set; }
    /// <summary>Двата записа на един вътрешен трансфер (каса → банка или обратно) имат общ идентификатор.</summary>
    public Guid? TransferId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public string SearchText { get; set; } = "";

    public decimal Income => Direction == CashDirection.Income ? Amount : 0;
    public decimal Expense => Direction == CashDirection.Expense ? Amount : 0;
    public bool IsTransfer => TransferId is not null;
    public bool IsLinked => DuesPaymentId is not null || DonationId is not null || BookingId is not null;
    /// <summary>Пореден № в месеца (попълва се от услугата).</summary>
    public int RowNumber { get; set; }
    /// <summary>Наличност след операцията (попълва се от услугата).</summary>
    public decimal Balance { get; set; }
}

/// <summary>Проект: кандидатстване, изпълнение и отчитане пред финансиращата организация.</summary>
public class Project : Entity
{
    public string Name { get; set; } = "";
    /// <summary>Финансираща организация / програма (Министерство на културата, община, фондация…).</summary>
    public string Funder { get; set; } = "";
    public string? ContractNumber { get; set; }
    public ProjectStatus Status { get; set; }
    public DateTime? SubmittedOn { get; set; }
    public DateTime? StartDate { get; set; }
    public DateTime? EndDate { get; set; }
    /// <summary>Краен срок за отчета пред финансиращата организация.</summary>
    public DateTime? ReportDeadline { get; set; }
    public DateTime? ReportSubmittedOn { get; set; }
    /// <summary>Общ бюджет, €.</summary>
    public decimal Budget { get; set; }
    /// <summary>Одобрено (договорено) финансиране, €.</summary>
    public decimal Grant { get; set; }
    public string? Responsible { get; set; }
    public string? Notes { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public string SearchText { get; set; } = "";

    /// <summary>Получени средства по проекта от касовата книга (попълва се от услугата).</summary>
    public decimal Received { get; set; }
    /// <summary>Изразходвани средства по проекта от касовата книга (попълва се от услугата).</summary>
    public decimal Spent { get; set; }
    public bool IsOpen => Status is not (ProjectStatus.Rejected or ProjectStatus.Completed);
}

/// <summary>Дарение, получено от читалището, с удостоверение № по години.</summary>
public class Donation : Entity
{
    public int Year { get; set; }
    /// <summary>№ на удостоверението – последователен в рамките на годината.</summary>
    public int Number { get; set; }
    public DateTime Date { get; set; }
    public string DonorName { get; set; } = "";
    public DonorType DonorType { get; set; }
    /// <summary>ЕИК на фирмата или ЕГН на лицето – нужни са само за удостоверението за данъчни облекчения.</summary>
    public string? DonorId { get; set; }
    public string? DonorAddress { get; set; }
    public DonationKind Kind { get; set; }
    /// <summary>Сума или оценка на вещите, €.</summary>
    public decimal Amount { get; set; }
    /// <summary>Описание на дарените вещи (за дарение в натура).</summary>
    public string? Items { get; set; }
    /// <summary>За какво е дарението (за дейността на читалището, за конкретна цел…).</summary>
    public string Purpose { get; set; } = "";
    /// <summary>Къде са постъпили паричните средства.</summary>
    public CashAccount Account { get; set; }
    public string? Notes { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public string SearchText { get; set; } = "";

    public string CertificateNumber => Number > 0 ? $"{Number}/{Year}" : "";
}

/// <summary>Зала или помещение на читалището, което се ползва за дейности и се отдава под наем.</summary>
public class Hall : Entity
{
    public string Name { get; set; } = "";
    public int? Capacity { get; set; }
    /// <summary>Цена на час за наем, € (ориентировъчна – може да се промени при всяка резервация).</summary>
    public decimal HourlyRate { get; set; }
    public bool IsActive { get; set; } = true;
    public string? Notes { get; set; }
}

/// <summary>Резервация на зала за определено време.</summary>
public class HallBooking : Entity
{
    public int HallId { get; set; }
    public Hall? Hall { get; set; }
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public BookingKind Kind { get; set; }
    /// <summary>Повод: репетиция, тържество, обучение…</summary>
    public string Title { get; set; } = "";
    /// <summary>Наемател или отговорник.</summary>
    public string? Organizer { get; set; }
    public string? Phone { get; set; }
    /// <summary>Цена на наема, €.</summary>
    public decimal Price { get; set; }
    /// <summary>Дата на плащане; плащането се записва в касовата книга.</summary>
    public DateTime? PaidOn { get; set; }
    public string? Notes { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public bool IsPaid => PaidOn is not null;
    public bool IsRental => Kind == BookingKind.Rental;
    public double Hours => (End - Start).TotalHours;
    public string HallName => Hall?.Name ?? "";
    public string TimeText => End.Date == Start.Date || End == Start.Date.AddDays(1)
        ? $"{Start:dd.MM.yyyy HH:mm}–{(End.Date == Start.Date ? End.ToString("HH:mm") : "24:00")}"
        : $"{Start:dd.MM.yyyy HH:mm}–{End:dd.MM HH:mm}";
}

/// <summary>Положен доброволен труд: кой, кога, колко часа и за какво.</summary>
public class VolunteerWork : Entity
{
    public DateTime Date { get; set; }
    public string VolunteerName { get; set; } = "";
    public decimal Hours { get; set; }
    /// <summary>Каква работа е свършена.</summary>
    public string Activity { get; set; } = "";
    /// <summary>Свързана културна проява (по желание).</summary>
    public int? EventId { get; set; }
    public CulturalEvent? Event { get; set; }
    public string? Notes { get; set; }
    public DateTime CreatedAt { get; set; }
    public string SearchText { get; set; } = "";
}

/// <summary>
/// Онлайн достъп на член до електронната членска карта. Записът съществува само докато има записано съгласие:
/// оттегляне = изтриване на записа (и на ПИН хеша). Пази се отделно от <see cref="Member"/>, за да не може
/// редакцията на данните на члена да изтрие ПИН-а или съгласието.
/// </summary>
public class MemberOnlineAccess : Entity
{
    public int MemberId { get; set; }
    public Member? Member { get; set; }
    /// <summary>Дата на писменото съгласие за обработване на данните в мобилното приложение.</summary>
    public DateTime ConsentOn { get; set; }
    /// <summary>Кой е записал съгласието в програмата.</summary>
    public string ConsentRecordedBy { get; set; } = "";
    /// <summary>Родител/настойник, дал съгласието за непълнолетен член (празно – съгласието е лично).</summary>
    public string? GuardianName { get; set; }
    /// <summary>PBKDF2-SHA256 хеш на ПИН-а (самият ПИН не се пази никъде).</summary>
    public string? PinHash { get; set; }
    public DateTime? PinIssuedOn { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
