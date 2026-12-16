using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace BiliIndexTranslate.App.Popup;

internal static class CardEntrance
{
    public static bool Enabled => SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast && RenderCapability.Tier > 0;

    public static void Play(Window window, FrameworkElement paper)
    {
        var slide = new TranslateTransform();
        paper.RenderTransform = slide;
        window.BeginAnimation(UIElement.OpacityProperty, null);
        window.Opacity = 1;
        if (!Enabled) return;

        var duration = TimeSpan.FromMilliseconds(150);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        window.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, duration)
            { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(6, 0, duration)
            { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
    }
}
