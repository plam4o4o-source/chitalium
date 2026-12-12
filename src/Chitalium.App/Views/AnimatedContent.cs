using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Chitalium.App.Views;

/// <summary>Показва страниците с плавен преход (поява и леко изместване).</summary>
public class AnimatedContent : ContentControl
{
    protected override void OnContentChanged(object oldContent, object newContent)
    {
        base.OnContentChanged(oldContent, newContent);
        if (Infrastructure.ThemeManager.ReducedMotion) return;
        var translate = new TranslateTransform(0, 18);
        RenderTransform = translate;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(280)));
        translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(18, 0, TimeSpan.FromMilliseconds(360)) { EasingFunction = ease });
    }
}
