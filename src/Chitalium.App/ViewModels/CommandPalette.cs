using System.Collections.ObjectModel;
using Chitalium.App.Infrastructure;
using Chitalium.Core;
using Chitalium.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Chitalium.App.ViewModels;

/// <summary>Ред в прозореца „Бързи команди“ (Ctrl+K).</summary>
public record PaletteItem(string Title, string Hint, string Icon, Func<Task> Run, string Keywords = "")
{
    public bool Matches(string q) =>
        Title.Contains(q, StringComparison.CurrentCultureIgnoreCase) ||
        Keywords.Contains(q, StringComparison.CurrentCultureIgnoreCase) ||
        Hint.Contains(q, StringComparison.CurrentCultureIgnoreCase);
}

/// <summary>
/// Бързи команди: отиване до всеки раздел, чести действия и търсене на документи,
/// контакти и задачи – всичко от клавиатурата.
/// </summary>
public partial class CommandPaletteViewModel(IReadOnlyList<PaletteItem> commands, Func<string, Task<IReadOnlyList<SearchHit>>> search,
    Func<SearchHit, Task> openHit) : ObservableObject
{
    private int _version;

    public ObservableCollection<PaletteItem> Items { get; } = new(commands);

    [ObservableProperty] private string _query = "";
    [ObservableProperty] private PaletteItem? _selected;

    public void SelectFirst() => Selected = Items.FirstOrDefault();

    partial void OnQueryChanged(string value) => _ = FilterAsync(value);

    /// <summary>Филтрира командите веднага, а записите от базата добавя след кратко изчакване.</summary>
    public async Task FilterAsync(string value, int delayMs = 250)
    {
        var v = ++_version;
        var q = value.Trim();
        Items.Clear();
        foreach (var c in commands.Where(c => q.Length == 0 || c.Matches(q))) Items.Add(c);
        SelectFirst();
        if (q.Length < 2) return;

        if (delayMs > 0) await Task.Delay(delayMs);
        if (v != _version) return;
        var hits = await search(q);
        if (v != _version) return;
        foreach (var h in hits.Take(12))
            Items.Add(new PaletteItem(h.Title, h.Kind + (h.Subtitle is null ? "" : " · " + h.Subtitle), IconFor(h), () => openHit(h)));
        Selected ??= Items.FirstOrDefault();
    }

    public void Move(int delta)
    {
        if (Items.Count == 0) return;
        var i = Selected is null ? -1 : Items.IndexOf(Selected);
        Selected = Items[Math.Clamp(i + delta, 0, Items.Count - 1)];
    }

    private static string IconFor(SearchHit h) => h.Kind switch
    {
        "Контакт" => Icons.People,
        "Задача" => Icons.CheckList,
        "Архив" => Icons.Library,
        _ => h.Direction == DocumentDirection.Outgoing ? Icons.Send : Icons.Mail,
    };
}
