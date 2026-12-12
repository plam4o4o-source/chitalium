using Chitalium.Core;

namespace Chitalium.App.ViewModels;

/// <summary>Елемент за падащ списък със стойност и текст.</summary>
public record Option<T>(T Value, string Text)
{
    public override string ToString() => Text;
}

public static class Options
{
    public static IReadOnlyList<Option<DocumentStatus?>> DocumentStatusFilter { get; } =
        [new(null, "Всички"), .. Enum.GetValues<DocumentStatus>().Select(s => new Option<DocumentStatus?>(s, s.Text()))];

    public static IReadOnlyList<Option<DocumentStatus>> DocumentStatuses { get; } =
        Enum.GetValues<DocumentStatus>().Select(s => new Option<DocumentStatus>(s, s.Text())).ToList();

    public static IReadOnlyList<Option<DeliveryMethod>> DeliveryMethods { get; } =
        Enum.GetValues<DeliveryMethod>().Select(s => new Option<DeliveryMethod>(s, s.Text())).ToList();

    public static IReadOnlyList<Option<ContactType>> ContactTypes { get; } =
        Enum.GetValues<ContactType>().Select(s => new Option<ContactType>(s, s.Text())).ToList();

    public static IReadOnlyList<Option<ContactType?>> ContactTypeFilter { get; } =
        [new(null, "Всички"), .. Enum.GetValues<ContactType>().Select(s => new Option<ContactType?>(s, s.Text()))];

    public static IReadOnlyList<Option<InventoryStatus>> InventoryStatuses { get; } =
        Enum.GetValues<InventoryStatus>().Where(s => s != InventoryStatus.WrittenOff).Select(s => new Option<InventoryStatus>(s, s.Text())).ToList();

    public static IReadOnlyList<Option<InventoryStatus?>> InventoryStatusFilter { get; } =
        [new(null, "Всички на отчет"), .. Enum.GetValues<InventoryStatus>().Select(s => new Option<InventoryStatus?>(s, s.Text()))];

    public static IReadOnlyList<Option<InventorySource>> InventorySources { get; } =
        Enum.GetValues<InventorySource>().Select(s => new Option<InventorySource>(s, s.Text())).ToList();

    public static IReadOnlyList<Option<ReceiptStatus>> ReceiptStatuses { get; } =
        Enum.GetValues<ReceiptStatus>().Select(s => new Option<ReceiptStatus>(s, s.Text())).ToList();

    public static IReadOnlyList<Option<ReceiptStatus?>> ReceiptStatusFilter { get; } =
        [new(null, "Всички"), .. Enum.GetValues<ReceiptStatus>().Select(s => new Option<ReceiptStatus?>(s, s.Text()))];

    public static IReadOnlyList<Option<TaskState>> TaskStates { get; } =
        Enum.GetValues<TaskState>().Select(s => new Option<TaskState>(s, s.Text())).ToList();

    public static IReadOnlyList<Option<UserRole>> UserRoles { get; } =
        Enum.GetValues<UserRole>().Reverse().Select(s => new Option<UserRole>(s, s.Text())).ToList();

    public static IReadOnlyList<Option<UpdateChannel>> UpdateChannels { get; } =
        Enum.GetValues<UpdateChannel>().Select(s => new Option<UpdateChannel>(s, s.Text())).ToList();

    public static IReadOnlyList<Option<int?>> WithNone(IEnumerable<CaseFile> files, string none = "— без дело —") =>
        [new(null, none), .. files.Select(f => new Option<int?>(f.Id, f.Display))];

    public static IReadOnlyList<Option<int?>> WithNone(IEnumerable<User> users, string none = "— не е определен —") =>
        [new(null, none), .. users.Where(u => u.IsActive).Select(u => new Option<int?>(u.Id, u.FullName))];
}
