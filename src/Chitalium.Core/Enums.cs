namespace Chitalium.Core;

/// <summary>Регистър, в който е заведен документът.</summary>
public enum DocumentDirection { Incoming = 0, Outgoing = 1 }

public enum DocumentStatus { Registered = 0, InProgress = 1, Completed = 2 }

public enum DeliveryMethod { Post = 0, RegisteredPost = 1, Courier = 2, Email = 3, InPerson = 4, SecureEDelivery = 5, Other = 6 }

public enum ContactType { Organization = 0, Institution = 1, Person = 2 }

public enum ReceiptStatus { Sent = 0, Delivered = 1, Returned = 2, Lost = 3 }

public enum TaskState { New = 0, InProgress = 1, Done = 2, Cancelled = 3 }

public enum UserRole { Reader = 0, Clerk = 1, Administrator = 2 }

public enum UpdateChannel { Stable = 0, Beta = 1 }

public enum InventoryStatus { InUse = 0, InStorage = 1, InRepair = 2, WrittenOff = 3 }

public enum InventorySource { Purchase = 0, Donation = 1, Project = 2, Other = 3 }

/// <summary>Сметка в касовата книга: наличност в брой или по банковата сметка.</summary>
public enum CashAccount { Cash = 0, Bank = 1 }

public enum CashDirection { Income = 0, Expense = 1 }

public enum ProjectStatus { Preparing = 0, Submitted = 1, Approved = 2, Rejected = 3, InProgress = 4, Reporting = 5, Completed = 6 }

public enum DonationKind { Money = 0, InKind = 1 }

public enum DonorType { Person = 0, Company = 1 }

/// <summary>Резервация на зала: собствена дейност (репетиция, проява) или отдаване под наем.</summary>
public enum BookingKind { Internal = 0, Rental = 1 }

public enum MemberKind { Regular = 0, Supporting = 1, Collective = 2 }

public enum GoverningBody { GeneralAssembly = 0, Board = 1, AuditCommittee = 2 }

public enum MeetingStatus { Planned = 0, Held = 1, Cancelled = 2 }

public enum GroupKind { Amateur = 0, School = 1, Club = 2, Library = 3, Other = 4 }

public enum EventKind { Concert = 0, Exhibition = 1, Holiday = 2, Festival = 3, Library = 4, Educational = 5, Other = 6 }

public enum UpdateHistoryStatus { Checked = 0, Downloaded = 1, Installed = 2, Failed = 3, RolledBack = 4 }

/// <summary>Български наименования на изброимите типове за показване в интерфейса и справките.</summary>
public static class EnumText
{
    public static string Text(this DocumentDirection v) => v == DocumentDirection.Incoming ? "Входящ" : "Изходящ";

    public static string Text(this DocumentStatus v) => v switch
    {
        DocumentStatus.Registered => "Регистриран",
        DocumentStatus.InProgress => "В работа",
        DocumentStatus.Completed => "Приключен",
        _ => v.ToString()
    };

    public static string Text(this DeliveryMethod v) => v switch
    {
        DeliveryMethod.Post => "Поща",
        DeliveryMethod.RegisteredPost => "Препоръчана поща с обратна разписка",
        DeliveryMethod.Courier => "Куриер",
        DeliveryMethod.Email => "Имейл",
        DeliveryMethod.InPerson => "На ръка",
        DeliveryMethod.SecureEDelivery => "ССЕВ (е-връчване)",
        _ => "Друго"
    };

    public static string Text(this InventoryStatus v) => v switch
    {
        InventoryStatus.InUse => "В употреба",
        InventoryStatus.InStorage => "На склад",
        InventoryStatus.InRepair => "В ремонт",
        _ => "Бракуван",
    };

    public static string Text(this MemberKind v) => v switch
    {
        MemberKind.Regular => "Действителен",
        MemberKind.Supporting => "Спомагателен",
        _ => "Колективен",
    };

    public static string Text(this GoverningBody v) => v switch
    {
        GoverningBody.GeneralAssembly => "Общо събрание",
        GoverningBody.Board => "Настоятелство",
        _ => "Проверителна комисия",
    };

    /// <summary>„на общото събрание“, „на настоятелството“…</summary>
    public static string Genitive(this GoverningBody v) => v switch
    {
        GoverningBody.GeneralAssembly => "общото събрание",
        GoverningBody.Board => "читалищното настоятелство",
        _ => "проверителната комисия",
    };

    public static string Text(this MeetingStatus v) => v switch
    {
        MeetingStatus.Planned => "Предстои",
        MeetingStatus.Held => "Проведено",
        _ => "Отменено",
    };

    public static string Text(this GroupKind v) => v switch
    {
        GroupKind.Amateur => "Любителски състав",
        GroupKind.School => "Школа / курс",
        GroupKind.Club => "Клуб / кръжок",
        GroupKind.Library => "Библиотечна дейност",
        _ => "Друго",
    };

    public static string Text(this EventKind v) => v switch
    {
        EventKind.Concert => "Концерт / спектакъл",
        EventKind.Exhibition => "Изложба",
        EventKind.Holiday => "Празник / обичай",
        EventKind.Festival => "Фестивал / конкурс",
        EventKind.Library => "Библиотечна проява",
        EventKind.Educational => "Беседа / обучение",
        _ => "Друга проява",
    };

    public static string Text(this InventorySource v) => v switch
    {
        InventorySource.Purchase => "Покупка",
        InventorySource.Donation => "Дарение",
        InventorySource.Project => "По проект",
        _ => "Друго",
    };

    public static string Text(this CashAccount v) => v == CashAccount.Cash ? "Каса" : "Банка";

    public static string Text(this CashDirection v) => v == CashDirection.Income ? "Приход" : "Разход";

    public static string Text(this ProjectStatus v) => v switch
    {
        ProjectStatus.Preparing => "Подготовка",
        ProjectStatus.Submitted => "Подаден",
        ProjectStatus.Approved => "Одобрен",
        ProjectStatus.Rejected => "Неодобрен",
        ProjectStatus.InProgress => "В изпълнение",
        ProjectStatus.Reporting => "Отчитане",
        _ => "Приключен",
    };

    public static string Text(this DonationKind v) => v == DonationKind.Money ? "Парично" : "Вещи / в натура";

    public static string Text(this BookingKind v) => v == BookingKind.Internal ? "Дейност на читалището" : "Наем";

    public static string Text(this DonorType v) => v == DonorType.Person ? "Физическо лице" : "Фирма / организация";

    public static string Text(this ContactType v) => v switch
    {
        ContactType.Organization => "Организация",
        ContactType.Institution => "Институция",
        _ => "Физическо лице"
    };

    public static string Text(this ReceiptStatus v) => v switch
    {
        ReceiptStatus.Sent => "Изпратена",
        ReceiptStatus.Delivered => "Връчена",
        ReceiptStatus.Returned => "Върната",
        _ => "Изгубена"
    };

    public static string Text(this TaskState v) => v switch
    {
        TaskState.New => "Нова",
        TaskState.InProgress => "В изпълнение",
        TaskState.Done => "Изпълнена",
        _ => "Отказана"
    };

    public static string Text(this UserRole v) => v switch
    {
        UserRole.Administrator => "Администратор",
        UserRole.Clerk => "Деловодител",
        _ => "Наблюдател (само преглед)"
    };

    public static string Text(this UpdateChannel v) => v == UpdateChannel.Stable ? "Стабилен (stable)" : "Тестов (beta)";

    public static string Text(this UpdateHistoryStatus v) => v switch
    {
        UpdateHistoryStatus.Checked => "Проверка",
        UpdateHistoryStatus.Downloaded => "Изтеглено",
        UpdateHistoryStatus.Installed => "Инсталирано",
        UpdateHistoryStatus.Failed => "Неуспешно",
        _ => "Възстановено от копие"
    };

    /// <summary>Типове документи, предлагани по подразбиране в падащите списъци.</summary>
    public static readonly IReadOnlyList<string> DocumentTypes =
    [
        "Писмо", "Заявление", "Молба", "Жалба", "Покана", "Договор", "Заповед", "Протокол",
        "Удостоверение", "Служебна бележка", "Отчет", "Фактура", "Друго"
    ];
}
