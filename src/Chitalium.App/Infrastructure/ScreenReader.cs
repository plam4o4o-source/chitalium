using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using Chitalium.App.ViewModels;

namespace Chitalium.App.Infrastructure;

/// <summary>
/// Имената и съобщенията, които чуват потребителите на екранен четец. Задават се общо от стиловете: всяко поле получава
/// видимия си етикет, затова нов екран не изисква нищо допълнително (пази се от теста на интерфейса).
/// </summary>
public static class ScreenReader
{
    /// <summary>Контролата взема името си от етикета до нея, подсказката или примерния текст, ако няма зададено.</summary>
    public static readonly DependencyProperty AutoNameProperty =
        DependencyProperty.RegisterAttached("AutoName", typeof(bool), typeof(ScreenReader), new PropertyMetadata(false, (d, e) =>
        {
            if (d is FrameworkElement el && e.NewValue is true) el.Loaded += (_, _) => SetName(el);
        }));

    public static bool GetAutoName(DependencyObject o) => (bool)o.GetValue(AutoNameProperty);
    public static void SetAutoName(DependencyObject o, bool v) => o.SetValue(AutoNameProperty, v);

    private static void SetName(FrameworkElement el)
    {
        if (el is ButtonBase { Content: string { Length: > 0 } content } && !IsIcon(content)) return; // надписът вече е името
        if (string.IsNullOrWhiteSpace(AutomationProperties.GetName(el)) && AutomationProperties.GetLabeledBy(el) is null)
        {
            if (el is ButtonBase { Content: TextBlock caption } && !IsIcon(caption.Text)) AutomationProperties.SetLabeledBy(el, caption); // следи и променящ се надпис
            else if (el is ButtonBase { ToolTip: null, CommandParameter: { } item } && ReferenceEquals(item, el.DataContext))
                BindingOperations.SetBinding(el, AutomationProperties.NameProperty, new Binding { Converter = new RowNameConverter() }); // бутонът е целият ред
            else if (el is not ButtonBase && FindLabel(el) is { } label) AutomationProperties.SetLabeledBy(el, label);
            else if (Fallback(el) is { Length: > 0 } text) AutomationProperties.SetName(el, text);
        }
        // При дата и списък с писане фокусът е във вътрешното поле – и то трябва да се чете със същото име.
        (el as Control)?.ApplyTemplate();
        var inner = el switch
        {
            DatePicker d => d.Template?.FindName("PART_TextBox", d),
            ComboBox { IsEditable: true } c => c.Template?.FindName("PART_EditableTextBox", c),
            _ => null
        } as FrameworkElement;
        if (inner is null) return;
        AutomationProperties.SetName(inner, AutomationProperties.GetName(el));
        AutomationProperties.SetLabeledBy(inner, AutomationProperties.GetLabeledBy(el));
    }

    /// <summary>Знак от шрифта с икони (частната област на Unicode) – не се чете и не е име.</summary>
    private static bool IsIcon(string text) => text.Length > 0 && text.All(c => c is >= '\uE000' and <= '\uF8FF');

    private static string? Fallback(FrameworkElement el) =>
        Ui.GetPlaceholder(el) is { Length: > 0 } placeholder ? placeholder.TrimEnd('…')
        : el.ToolTip as string
          ?? (el is DataGrid or ListBox or TreeView ? (el.DataContext as ViewModelBase)?.Title ?? "Списък" : null);

    /// <summary>Етикетът е пред полето в същия панел; ако полето е в собствен панел (дата „от – до“) – пред панела.</summary>
    private static UIElement? FindLabel(FrameworkElement el)
    {
        var style = el.TryFindResource("Label");
        DependencyObject child = el;
        for (var level = 0; level < 3; level++)
        {
            if (VisualTreeHelper.GetParent(child) is not { } parent) return null;
            if (parent is Panel panel)
                for (var i = panel.Children.IndexOf((UIElement)child) - 1; i >= 0; i--)
                {
                    if (panel.Children[i] is TextBlock t && t.Style == style) return t;
                    if (panel.Children[i] is Label l && l.Target == el) return l;
                    if (IsField(panel.Children[i])) return null; // етикетът по-назад е на друго поле
                }
            else if (parent is Control) return null;
            child = parent;
        }
        return null;
    }

    private static bool IsField(UIElement e) => e is TextBox or PasswordBox or ComboBox or DatePicker or DataGrid or ListBox;

    /// <summary>Текст, чиято поява или промяна се прочита веднага (грешка във форма, напредък).</summary>
    public static readonly DependencyProperty LiveProperty =
        DependencyProperty.RegisterAttached("Live", typeof(AutomationLiveSetting), typeof(ScreenReader),
            new PropertyMetadata(AutomationLiveSetting.Off, OnLiveChanged));

    public static AutomationLiveSetting GetLive(DependencyObject o) => (AutomationLiveSetting)o.GetValue(LiveProperty);
    public static void SetLive(DependencyObject o, AutomationLiveSetting v) => o.SetValue(LiveProperty, v);

    private static void OnLiveChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock t) return;
        AutomationProperties.SetLiveSetting(t, (AutomationLiveSetting)e.NewValue);
        // Самата настройка не обявява нищо – WPF изисква и събитие при всяка промяна.
        var text = DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock));
        EventHandler changed = (_, _) => RaiseLive(t);
        t.Loaded += (_, _) => { text.RemoveValueChanged(t, changed); text.AddValueChanged(t, changed); };
        t.Unloaded += (_, _) => text.RemoveValueChanged(t, changed);
        t.IsVisibleChanged += (_, _) => RaiseLive(t);
    }

    private static void RaiseLive(TextBlock t)
    {
        if (t.IsVisible && !string.IsNullOrWhiteSpace(t.Text))
            UIElementAutomationPeer.CreatePeerForElement(t)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    /// <summary>Прочита текст, който не получава фокус – съобщение в прозорец или известие.</summary>
    public static void Announce(FrameworkElement source, string text) =>
        UIElementAutomationPeer.CreatePeerForElement(source)?.RaiseNotificationEvent(
            AutomationNotificationKind.Other, AutomationNotificationProcessing.ImportantAll, text, "chitalium");
}

/// <summary>Елемент, чието съдържание не личи от едно поле (карта с число, стълб от графика, ден от календара).</summary>
public interface IReadAloud
{
    string ReadAs { get; }
}

/// <summary>Името на ред от таблица или списък: без него четецът казва името на класа („Chitalium.Core.Document“).</summary>
public sealed class RowNameConverter : IValueConverter
{
    private static readonly string[] Names =
    [
        "RegIndex", "ProtocolNumber", "InventoryNumber", "DocumentNumber", "Number", "Title", "Subject", "Name", "FullName", "FileName", "Text", "Label", "Description",
        "HallName", "TimeText", "Organizer", "FromVersion", "ToVersion", "Action", "Correspondent", "Recipient", "Donor", "Date", "DueDate", "Timestamp", "CreatedAt", "Year", "PaidOn", "Amount", "Version", "UserName"
    ];

    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> Properties = new();

    public static string NameOf(object? item)
    {
        if (item is null or DependencyObject) return "";
        if (item is string s) return s;
        if (item is Enum) return (string)new EnumTextConverter().Convert(item, typeof(string), null, CultureInfo.CurrentCulture);
        if (item is IReadAloud r) return r.ReadAs;
        var bg = CultureInfo.GetCultureInfo("bg-BG");
        var parts = Properties.GetOrAdd(item.GetType(), t => Names.Select(n => t.GetProperty(n)).OfType<PropertyInfo>().ToArray())
            .Select(p => p.GetValue(item) switch
            {
                DateTime d => d.ToString("d MMMM yyyy", bg),
                IFormattable f => f.ToString(null, bg),
                string text => text,
                _ => null
            })
            .Where(x => !string.IsNullOrWhiteSpace(x)).Take(4).ToList();
        return parts.Count > 0 ? string.Join(", ", parts) : "Ред";
    }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => NameOf(value);
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
