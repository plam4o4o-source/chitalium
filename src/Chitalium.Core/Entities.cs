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
