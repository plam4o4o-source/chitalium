using Chitalium.Core;

namespace Chitalium.App.ViewModels;

/// <summary>Елемент за падащ списък със стойност и текст.</summary>
public record Option<T>(T Value, string Text)
{
    public override string ToString() => Text;
}

/// <summary>Списък, който се подменя наведнъж: таблицата се преначертава един път, а не при всеки от хилядите редове.</summary>
public sealed class ListCollection<T> : System.Collections.ObjectModel.ObservableCollection<T>
{
    public void Reset(IEnumerable<T> items)
    {
        Items.Clear();
        foreach (var i in items) Items.Add(i);
        OnPropertyChanged(new(nameof(Count)));
        OnPropertyChanged(new("Item[]"));
        OnCollectionChanged(new(System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
    }
}

public static class CollectionExtensions
{
    /// <summary>
    /// Изравнява списъка с новия, без да го изчиства. Clear() нулира избора в падащите списъци, а той се записва
    /// обратно в отворения запис – така се губеше съставът на проява или филтърът по категория.
    /// </summary>
    public static void Sync<T>(this System.Collections.ObjectModel.ObservableCollection<T> target, IEnumerable<T> source)
    {
        var items = source.ToList();
        for (var i = target.Count - 1; i >= 0; i--)
            if (!items.Contains(target[i])) target.RemoveAt(i);
        for (var i = 0; i < items.Count; i++)
        {
            var at = target.IndexOf(items[i]);
            if (at == i) continue;
            if (at > i) target.Move(at, i);
            else target.Insert(i, items[i]);
        }
        while (target.Count > items.Count) target.RemoveAt(target.Count - 1);
    }
}

public static class Options
{
    /// <summary>Добавя стойността на отворения запис, ако вече не се предлага (неактивно дело, деактивиран потребител, стар документ).</summary>
    public static IReadOnlyList<Option<int?>> Keeping(this IReadOnlyList<Option<int?>> options, int? value, string? text) =>
        value is null || options.Any(o => o.Value == value) ? options : [.. options, new Option<int?>(value, text ?? $"№ {value}")];

    private static List<Option<T>> All<T>(Func<T, string> text) where T : struct, Enum =>
        Enum.GetValues<T>().Select(v => new Option<T>(v, text(v))).ToList();

    public static IReadOnlyList<Option<MemberKind>> MemberKinds { get; } = All<MemberKind>(v => v.Text());
    public static IReadOnlyList<Option<GoverningBody>> Bodies { get; } = All<GoverningBody>(v => v.Text());
    public static IReadOnlyList<Option<GoverningBody>> ElectedBodies { get; } =
        All<GoverningBody>(v => v.Text()).Where(o => o.Value != GoverningBody.GeneralAssembly).ToList();
    public static IReadOnlyList<Option<GoverningBody?>> BodyFilter { get; } =
        [new(null, "Всички органи"), .. Enum.GetValues<GoverningBody>().Select(v => new Option<GoverningBody?>(v, v.Text()))];
    public static IReadOnlyList<Option<MeetingStatus>> MeetingStatuses { get; } = All<MeetingStatus>(v => v.Text());
    public static IReadOnlyList<Option<GroupKind>> GroupKinds { get; } = All<GroupKind>(v => v.Text());
    public static IReadOnlyList<Option<EventKind>> EventKinds { get; } = All<EventKind>(v => v.Text());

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
