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

    public static string Text(this InventorySource v) => v switch
    {
        InventorySource.Purchase => "Покупка",
        InventorySource.Donation => "Дарение",
        InventorySource.Project => "По проект",
        _ => "Друго",
    };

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
        _ => "Читател (само преглед)"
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
