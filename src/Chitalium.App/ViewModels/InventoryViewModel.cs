using System.Collections.ObjectModel;
using Chitalium.App.Infrastructure;
using Chitalium.Core;
using Chitalium.Reports;
using Chitalium.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace Chitalium.App.ViewModels;

/// <summary>Инвентарна книга на имуществото: техника, обзавеждане, инструменти, носии…</summary>
public partial class InventoryViewModel(IShell shell, ILogger<InventoryViewModel> log, InventoryService inventory, ReportService reports, SettingsService settings, IClock clock)
    : ListEditorViewModel<InventoryItem>(shell, log)
{
    public override string Title => "Инвентарна книга";
    public IReadOnlyList<Option<InventoryStatus>> StatusOptions => Options.InventoryStatuses;
    public IReadOnlyList<Option<InventoryStatus?>> StatusFilterOptions => Options.InventoryStatusFilter;
    public IReadOnlyList<Option<InventorySource>> SourceOptions => Options.InventorySources;

    public ObservableCollection<string> Categories { get; } = [];
    public ObservableCollection<string> CategoryFilterOptions { get; } = [];
    public ObservableCollection<string> Locations { get; } = [];

    private const string AllCategories = "Всички групи";

    [ObservableProperty] private string _categoryFilter = AllCategories;
    [ObservableProperty] private InventoryStatus? _statusFilter;
    [ObservableProperty] private string _summaryText = "";

    // Бракуване
    [ObservableProperty] private bool _isWritingOff;
    [ObservableProperty] private DateTime? _writeOffDate;
    [ObservableProperty] private string _writeOffReason = "";

    public bool EditingIsWrittenOff => Editing is { IsWrittenOff: true };
    public bool CanWriteOff => CanEdit && Editing is { Id: > 0, IsWrittenOff: false };
    public bool CanRestore => CanEdit && IsAdmin && EditingIsWrittenOff;
    /// <summary>Изтриването е само за грешно въведени записи – администратор. Иначе се бракува.</summary>
    public bool CanRemove => CanDelete && IsAdmin;

    partial void OnCategoryFilterChanged(string value) => _ = ReloadAsync();
    partial void OnStatusFilterChanged(InventoryStatus? value) => _ = ReloadAsync();

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        await LoadListsAsync();
        if (parameter is int id) await SelectByIdAsync(id);
        else await ReloadAsync();
    }

    private async Task LoadListsAsync()
    {
        var categories = await inventory.CategoriesAsync();
        Categories.Clear();
        foreach (var c in categories) Categories.Add(c);
        var selected = CategoryFilter;
        CategoryFilterOptions.Clear();
        CategoryFilterOptions.Add(AllCategories);
        foreach (var c in categories) CategoryFilterOptions.Add(c);
        if (!CategoryFilterOptions.Contains(selected)) CategoryFilter = AllCategories;
        Locations.Clear();
        foreach (var l in await inventory.LocationsAsync()) Locations.Add(l);
    }

    protected override async Task<IEnumerable<InventoryItem>> LoadAsync()
    {
        var items = await inventory.SearchAsync(new InventoryFilter
        {
            Text = SearchText,
            Category = CategoryFilter == AllCategories ? null : CategoryFilter,
            Status = StatusFilter
        });
        var s = await inventory.SummaryAsync();
        SummaryText = $"На отчет: {s.Items} записа, {s.Quantity} бр., обща стойност {ReportService.Money(s.Value)} €" +
                      (s.WrittenOff > 0 ? $" · бракувани: {s.WrittenOff}" : "");
        return items;
    }

    protected override InventoryItem CreateNew() => new()
    {
        AcquiredOn = clock.Today,
        Category = CategoryFilter == AllCategories ? InventoryService.DefaultCategories[0] : CategoryFilter,
        Status = InventoryStatus.InUse,
        Source = InventorySource.Purchase
    };

    protected override InventoryItem Clone(InventoryItem i) => new()
    {
        Id = i.Id, InventoryNumber = i.InventoryNumber, Name = i.Name, Category = i.Category, Description = i.Description,
        Quantity = i.Quantity, Unit = i.Unit, UnitPrice = i.UnitPrice, AcquiredOn = i.AcquiredOn, Source = i.Source,
        AcquisitionDocument = i.AcquisitionDocument, Location = i.Location, ResponsiblePerson = i.ResponsiblePerson, Status = i.Status,
        WrittenOffOn = i.WrittenOffOn, WriteOffReason = i.WriteOffReason, Notes = i.Notes, CreatedAt = i.CreatedAt, UpdatedAt = i.UpdatedAt
    };

    protected override async Task<InventoryItem> SaveItemAsync(InventoryItem item)
    {
        var saved = await inventory.SaveAsync(item);
        await LoadListsAsync();
        return saved;
    }

    protected override Task DeleteItemAsync(InventoryItem item) => inventory.DeleteAsync(item.Id);

    protected override string Describe(InventoryItem item) => $"{item.InventoryNumber} – {item.Name}";

    protected override void AttachEditor(InventoryItem item)
    {
        IsWritingOff = false;
        WriteOffDate = clock.Today;
        WriteOffReason = "";
        OnPropertyChanged(nameof(EditingIsWrittenOff));
        OnPropertyChanged(nameof(CanWriteOff));
        OnPropertyChanged(nameof(CanRestore));
        OnPropertyChanged(nameof(CanRemove));
    }

    [RelayCommand]
    private void BeginWriteOff()
    {
        if (!CanWriteOff) return;
        if (HasUnsavedChanges)
        {
            Dialogs.Error("Първо запазете или отхвърлете промените по актива.");
            return;
        }
        WriteOffDate = clock.Today;
        WriteOffReason = "";
        IsWritingOff = true;
    }

    [RelayCommand]
    private void CancelWriteOff() => IsWritingOff = false;

    [RelayCommand]
    private async Task ConfirmWriteOffAsync()
    {
        if (Editing is not { Id: > 0 } item) return;
        if (WriteOffDate is null)
        {
            Dialogs.Error("Изберете дата на бракуване.");
            return;
        }
        if (!Dialogs.Confirm($"Да бъде ли бракуван „{Describe(item)}“? Активът остава в книгата, но вече не е на отчет.", "Бракуване", true, "Бракувай")) return;
        if (await RunAsync(() => inventory.WriteOffAsync(item.Id, WriteOffDate.Value, WriteOffReason), "Активът е бракуван."))
            await ReselectAsync(item.Id);
    }

    [RelayCommand]
    private async Task RestoreAsync()
    {
        if (Editing is not { Id: > 0 } item || !CanRestore) return;
        if (!Dialogs.Confirm($"Да бъде ли отменено бракуването на „{Describe(item)}“?", "Отмяна на бракуване")) return;
        if (await RunAsync(() => inventory.RestoreAsync(item.Id), "Бракуването е отменено."))
            await ReselectAsync(item.Id);
    }

    /// <summary>След бракуване записът може да изчезне от филтрирания списък – показва се директно.</summary>
    private async Task ReselectAsync(int id)
    {
        await ReloadAsync();
        var fresh = Items.FirstOrDefault(i => i.Id == id) ?? await inventory.GetAsync(id);
        if (fresh is not null) BeginEdit(Clone(fresh));
    }

    // Етикети с инвентарни номера
    public IReadOnlyList<LabelLayout> LabelLayouts => InventoryLabels.Layouts;
    [ObservableProperty] private bool _isLabelsOpen;
    [ObservableProperty] private LabelLayout _labelLayout = InventoryLabels.Layouts[0];
    [ObservableProperty] private string _labelStart = "1";
    [ObservableProperty] private bool _labelsForAll;
    [ObservableProperty] private bool _labelPerUnit;

    [RelayCommand]
    private void ToggleLabels()
    {
        IsLabelsOpen = !IsLabelsOpen;
        if (IsLabelsOpen) LabelsForAll = Selected is null;
    }

    [RelayCommand]
    private async Task PrintLabelsAsync()
    {
        var items = LabelsForAll ? Items.ToList() : Selected is { } s ? [s] : [];
        if (items.Count == 0)
        {
            Dialogs.Error(LabelsForAll ? "Списъкът е празен – променете филтъра." : "Изберете актив от списъка или отбележете „Всички в списъка“.");
            return;
        }
        if (!int.TryParse(LabelStart, out var start) || start < 1 || start > LabelLayout.PerPage)
        {
            Dialogs.Error($"Началната позиция трябва да е число от 1 до {LabelLayout.PerPage} (броят се отляво надясно, отгоре надолу).");
            return;
        }
        var count = InventoryLabels.Expand(items, LabelPerUnit).Count;
        if (count > 500 && !Dialogs.Confirm($"Ще бъдат подготвени {count} етикета. Продължавате ли?", "Етикети")) return;
        await RunAsync(async () =>
        {
            var org = await OrganizationInfo.LoadAsync(settings);
            var html = InventoryLabels.BuildHtml(items, org.Name, LabelLayout, start, LabelPerUnit);
            var file = Path.Combine(Path.GetTempPath(), $"chitalium-labels-{Guid.NewGuid():N}.html");
            await File.WriteAllTextAsync(file, html);
            Dialogs.OpenPath(file);
        });
    }

    [RelayCommand]
    private async Task ExportAsync()
    {
        var file = Dialogs.SaveFile($"Инвентарна книга {clock.Today:yyyy-MM-dd}.xlsx", "Excel|*.xlsx");
        if (file is null) return;
        await RunAsync(async () =>
        {
            var table = await reports.BuildAsync(ReportKind.Inventory, new DateTime(2000, 1, 1), clock.Today);
            await Task.Run(() => ReportService.ExportXlsx(table, file));
            Dialogs.OpenPath(file);
        }, "Инвентарната книга е експортирана.");
    }

    [RelayCommand]
    private async Task PrintAsync()
    {
        await RunAsync(async () =>
        {
            var table = await reports.BuildAsync(ReportKind.Inventory, new DateTime(2000, 1, 1), clock.Today);
            var file = Path.Combine(Path.GetTempPath(), $"chitalium-inventory-{Guid.NewGuid():N}.html");
            ReportService.ExportHtml(table, file);
            Dialogs.OpenPath(file);
        });
    }
}
