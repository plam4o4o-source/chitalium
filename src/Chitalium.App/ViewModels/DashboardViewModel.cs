using System.Collections.ObjectModel;
using Chitalium.App.Infrastructure;
using Chitalium.Core;
using Chitalium.Reports;
using Chitalium.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace Chitalium.App.ViewModels;

public record StatCard(string Title, int Value, string Icon, string Tone, string? Hint, Func<Task> Open) : IReadAloud
{
    public string ReadAs => $"{Title}: {Value}" + (string.IsNullOrEmpty(Hint) ? "" : $", {Hint}");
}

public record ChartBar(string Label, int Incoming, int Outgoing, int Max) : IReadAloud
{
    public string ReadAs => $"{Label}: {Incoming} входящи, {Outgoing} изходящи";
    public string IncomingTip => $"{Label}: {Incoming} входящи";
    public string OutgoingTip => $"{Label}: {Outgoing} изходящи";
}

public partial class DashboardViewModel(IShell shell, ILogger<DashboardViewModel> log, DashboardService dashboard,
    ReminderService reminders, SettingsService settings, IClock clock) : ViewModelBase(shell, log)
{
    public override string Title => "Начално табло";

    public ObservableCollection<StatCard> Cards { get; } = [];
    public ObservableCollection<ChartBar> Chart { get; } = [];
    public ObservableCollection<DeadlineItem> Deadlines { get; } = [];
    public ObservableCollection<Document> Recent { get; } = [];

    [ObservableProperty] private string _greeting = "";
    [ObservableProperty] private string _today = "";
    [ObservableProperty] private int _year;
    [ObservableProperty] private bool _isCustomizing;
    [ObservableProperty] private bool _showStats = true;
    [ObservableProperty] private bool _showChart = true;
    [ObservableProperty] private bool _showDeadlines = true;
    [ObservableProperty] private bool _showRecent = true;
    [ObservableProperty] private bool _showQuick = true;

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        var now = clock.Now;
        Greeting = (now.Hour < 11 ? "Добро утро" : now.Hour < 18 ? "Добър ден" : "Добър вечер") + ", " + (Shell.User.User?.FullName ?? "");
        Today = now.ToString("dddd, d MMMM yyyy 'г.'");
        Year = now.Year;

        var widgets = await settings.GetAsync(SettingKeys.DashboardWidgets);
        if (widgets is not null)
        {
            var set = widgets.Split(',').ToHashSet();
            ShowStats = set.Contains("stats");
            ShowChart = set.Contains("chart");
            ShowDeadlines = set.Contains("deadlines");
            ShowRecent = set.Contains("recent");
            ShowQuick = set.Contains("quick");
        }
        await RefreshAsync();
    }

    [RelayCommand]
    private Task RefreshAsync() => RunAsync(async () =>
    {
        var s = await dashboard.GetStatsAsync();
        // Просрочените се броят от същия списък, който се отваря от картата.
        var deadlines = await reminders.GetDeadlinesAsync(14);
        var overdue = deadlines.Count(d => d.IsOverdue);
        Cards.Clear();
        Cards.Add(new("Входящи", s.IncomingYear, Icons.Mail, "blue", $"за {clock.Today.Year} г. · {s.IncomingMonth} този месец",
            () => Shell.NavigateAsync(typeof(RegisterViewModel), new DocumentNavigation(DocumentDirection.Incoming, 0) { ResetFilters = true })));
        Cards.Add(new("Изходящи", s.OutgoingYear, Icons.Send, "green", $"за {clock.Today.Year} г. · {s.OutgoingMonth} този месец",
            () => Shell.NavigateAsync(typeof(RegisterViewModel), new DocumentNavigation(DocumentDirection.Outgoing, 0) { ResetFilters = true })));
        Cards.Add(new("В обработка", s.OpenDocuments, Icons.Sync, "amber", "неприключени входящи документа",
            () => Shell.NavigateAsync(typeof(RegisterViewModel), new DocumentNavigation(DocumentDirection.Incoming, 0) { ResetFilters = true, OpenOnly = true })));
        Cards.Add(new("Просрочени", overdue, Icons.Warning, "red", "просрочени срока",
            () => Shell.NavigateAsync(typeof(DeadlinesViewModel), "overdue")));
        Cards.Add(new("Отворени задачи", s.OpenTasks, Icons.CheckList, "purple", "резолюции за изпълнение",
            () => Shell.NavigateAsync(typeof(TasksViewModel), "open")));
        Cards.Add(new("Чакащи разписки", s.PendingReceipts, Icons.Package, "gray", "невърнати обратни разписки",
            () => Shell.NavigateAsync(typeof(ReceiptsViewModel), ReceiptStatus.Sent)));

        var max = Math.Max(1, s.Monthly.Max(m => Math.Max(m.Incoming, m.Outgoing)));
        Chart.Clear();
        foreach (var m in s.Monthly) Chart.Add(new ChartBar(m.Label, m.Incoming, m.Outgoing, max));

        Deadlines.Clear();
        foreach (var d in deadlines.Take(7)) Deadlines.Add(d);

        Recent.Clear();
        foreach (var d in s.Recent) Recent.Add(d);
    });

    [RelayCommand]
    private Task OpenCardAsync(StatCard card) => card.Open();

    [RelayCommand]
    private Task NewIncomingAsync() => Shell.NavigateAsync(typeof(RegisterViewModel), new DocumentNavigation(DocumentDirection.Incoming, 0, true));

    [RelayCommand]
    private Task NewOutgoingAsync() => Shell.NavigateAsync(typeof(RegisterViewModel), new DocumentNavigation(DocumentDirection.Outgoing, 0, true));

    [RelayCommand]
    private Task OpenDocumentAsync(Document? d) => d is null
        ? Task.CompletedTask
        : d.IsArchived
            ? Shell.NavigateAsync(typeof(ArchiveViewModel), d.Id)
            : Shell.NavigateAsync(typeof(RegisterViewModel), new DocumentNavigation(d.Direction, d.Id));

    [RelayCommand]
    private Task OpenDeadlineAsync(DeadlineItem? d) => d is null ? Task.CompletedTask : DeadlinesViewModel.OpenSourceAsync(Shell, d, null);

    [RelayCommand]
    private Task OpenReportAsync(string kind) => Shell.NavigateAsync(typeof(ReportsViewModel), Enum.Parse<ReportKind>(kind));

    [RelayCommand]
    private async Task SaveLayoutAsync()
    {
        var list = new List<string>();
        if (ShowStats) list.Add("stats");
        if (ShowChart) list.Add("chart");
        if (ShowDeadlines) list.Add("deadlines");
        if (ShowRecent) list.Add("recent");
        if (ShowQuick) list.Add("quick");
        await settings.SetAsync(SettingKeys.DashboardWidgets, string.Join(',', list));
        IsCustomizing = false;
        Shell.Toast("Изгледът на таблото е запазен.");
    }
}
