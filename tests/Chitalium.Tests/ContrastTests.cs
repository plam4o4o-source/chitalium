using System.Text.RegularExpressions;
using System.Xml.Linq;
using Chitalium.Core;

namespace Chitalium.Tests;

/// <summary>
/// Четливост по WCAG 2 AA с истинските цветове от темите: текст поне 4,5:1, рамки на полета, фокус и икони поне 3:1 –
/// за светлата и тъмната тема и за всеки избираем акцент.
/// </summary>
public class ContrastTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly string[] Pages = ["WindowBg", "Surface", "SurfaceAlt", "GridAlt", "GridHeader"];

    private static string AppDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Chitalium.slnx"))) dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new DirectoryNotFoundException("Chitalium.slnx"), "src", "Chitalium.App");
    }

    private static int Hex(string s) => Convert.ToInt32(s.TrimStart('#')[^6..], 16);

    /// <summary>Цветовете, които вижда потребителят: темата плюс промените от избрания акцент (както в ThemeManager.ApplyAccent).</summary>
    private static (Dictionary<string, int> Colors, List<int> Sidebar, List<int> Hero) Load(bool dark, AccentPalette accent)
    {
        var root = XDocument.Load(Path.Combine(AppDir(), "Themes", dark ? "Dark.xaml" : "Light.xaml")).Root!;
        List<int> Gradient(string key) => root.Elements().Single(e => (string?)e.Attribute(X + "Key") == key)
            .Elements().Select(e => Hex((string)e.Attribute("Color")!)).ToList();
        var c = root.Elements().Where(e => e.Name.LocalName == "SolidColorBrush")
            .ToDictionary(e => ((string)e.Attribute(X + "Key")!)["Brush.".Length..], e => Hex((string)e.Attribute("Color")!));
        var (soft, hover, text) = accent.Derive(dark, Pages.Select(p => c[p]));
        (c["Accent"], c["AccentFill"], c["AccentSoft"], c["AccentText"]) = (accent.Color(dark), accent.Fill, soft, text);
        var hero = Gradient("Brush.Hero");
        if (accent != AccentPalette.All[0])
        {
            (c["SidebarActive"], c["Hover"]) = (accent.Fill, hover);
            hero = [accent.Fill, ColorContrast.Blend(accent.Fill, 0, dark ? 0.55 : 0.7)];
        }
        return (c, Gradient("Brush.Sidebar"), hero);
    }

    public static TheoryData<bool, string> Themes()
    {
        var data = new TheoryData<bool, string>();
        foreach (var dark in new[] { false, true })
            foreach (var a in AccentPalette.All) data.Add(dark, a.Key);
        return data;
    }

    [Theory]
    [MemberData(nameof(Themes))]
    public void EveryTextAndFieldBorder_IsReadable(bool dark, string accent)
    {
        var (c, sidebar, hero) = Load(dark, AccentPalette.All.Single(a => a.Key == accent));
        var bad = new List<string>();
        void Need(string what, int color, IEnumerable<(string Name, int Color)> backgrounds, double min)
        {
            foreach (var (name, bg) in backgrounds)
                if (ColorContrast.Ratio(color, bg) is var r && r < min) bad.Add($"{what} върху {name}: {r:F2} (нужно {min})");
        }
        IEnumerable<(string, int)> On(params string[] names) => names.Select(n => (n, c[n]));

        string[] all = [.. Pages, "Hover", "AccentSoft", "Input"];
        foreach (var t in new[] { "Text", "TextSecondary", "TextMuted", "AccentText" }) Need(t, c[t], On(all), ColorContrast.Text);
        foreach (var t in new[] { "DangerText", "SuccessText", "WarningText" }) Need(t, c[t], On(all), ColorContrast.Text);
        Need("DangerText", c["DangerText"], On("DangerSoft"), ColorContrast.Text);
        Need("SuccessText", c["SuccessText"], On("SuccessSoft"), ColorContrast.Text);
        Need("WarningText", c["WarningText"], On("WarningSoft"), ColorContrast.Text);
        // Бял надпис върху запълнени бутони, избрания раздел и заглавната лента.
        Need("бяло", 0xFFFFFF, On("AccentFill", "SidebarActive", "Success", "Danger", "Warning"), ColorContrast.Text);
        Need("бяло", 0xFFFFFF, hero.Select((h, i) => ($"Hero[{i}]", h)), ColorContrast.Text);
        Need("SidebarText", c["SidebarText"], sidebar.Select((h, i) => ($"Sidebar[{i}]", h)), ColorContrast.Text);
        Need("SidebarMuted", c["SidebarMuted"], sidebar.Select((h, i) => ($"Sidebar[{i}]", h)), ColorContrast.Text);
        // Рамка на поле, фокус и икони.
        Need("InputBorder", c["InputBorder"], On("Input", "Surface", "WindowBg", "SurfaceAlt"), ColorContrast.Graphics);
        Need("Accent", c["Accent"], On(all), ColorContrast.Graphics);

        Assert.True(bad.Count == 0, $"{(dark ? "Тъмна" : "Светла")} тема, акцент {accent}:\n" + string.Join("\n", bad));
    }

    [Fact]
    public void Text_UsesReadableVariantsOfTheColors()
    {
        // Brush.Accent, Brush.Danger… са за запълване и икони; за надпис има *Text вариант.
        var wrong = Directory.GetFiles(AppDir(), "*.xaml", SearchOption.AllDirectories).Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), "Foreground(=\"|\" Value=\")\\{DynamicResource Brush\\.(Accent|Danger|Success|Warning|Teal|Purple)\\}")
                .Select(m => $"{Path.GetFileName(f)}: {m.Value}"))
            .Where(x => !x.StartsWith("Controls.xaml: Foreground\" Value=\"{DynamicResource Brush.Accent}")) // лентата за напредък
            .ToList();
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    [Theory]
    [InlineData(0x000000, 0xFFFFFF, 21.0)]
    [InlineData(0xFFFFFF, 0xFFFFFF, 1.0)]
    [InlineData(0x767676, 0xFFFFFF, 4.54)] // известната граница за сиво върху бяло
    public void Ratio_MatchesTheStandard(int a, int b, double expected) => Assert.Equal(expected, ColorContrast.Ratio(a, b), 2);
}
