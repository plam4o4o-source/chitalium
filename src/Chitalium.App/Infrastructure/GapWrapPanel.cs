using System.Windows;
using System.Windows.Controls;

namespace Chitalium.App.Infrastructure;

/// <summary>Като WrapPanel, но с разстояние между редовете – иначе бутоните от втория ред опират в първия.</summary>
public sealed class GapWrapPanel : Panel
{
    public double LineGap { get; set; } = 6;

    protected override Size MeasureOverride(Size availableSize)
    {
        double x = 0, y = 0, line = 0, width = 0;
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(availableSize);
            var s = child.DesiredSize;
            if (s.Width == 0 && s.Height == 0) continue;
            if (x > 0 && x + s.Width > availableSize.Width + 0.01)
            {
                y += line + LineGap;
                x = line = 0;
            }
            x += s.Width;
            line = Math.Max(line, s.Height);
            width = Math.Max(width, x);
        }
        return new Size(Math.Min(width, availableSize.Width), y + line);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var row = new List<UIElement>();
        double x = 0, y = 0, line = 0;
        void Flush()
        {
            double left = 0;
            foreach (var c in row)
            {
                c.Arrange(new Rect(left, y, c.DesiredSize.Width, line));
                left += c.DesiredSize.Width;
            }
            row.Clear();
        }
        foreach (UIElement child in InternalChildren)
        {
            var s = child.DesiredSize;
            if (s.Width == 0 && s.Height == 0)
            {
                child.Arrange(new Rect(0, 0, 0, 0));
                continue;
            }
            if (x > 0 && x + s.Width > finalSize.Width + 0.01)
            {
                Flush();
                y += line + LineGap;
                x = line = 0;
            }
            row.Add(child);
            x += s.Width;
            line = Math.Max(line, s.Height);
        }
        Flush();
        return finalSize;
    }
}
