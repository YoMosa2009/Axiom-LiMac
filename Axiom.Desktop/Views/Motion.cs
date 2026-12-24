using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace Axiom.Desktop.Views;

/// <summary>The short fades and slides with which the Windows app shows a part of the window. Closing is immediate here.</summary>
internal static class Motion
{
    public static void Appear(Control control, double fromX = 0, double fromY = 0, int milliseconds = 180) => _ = new Animation
    {
        Duration = TimeSpan.FromMilliseconds(milliseconds),
        Easing = new CubicEaseOut(),
        Children =
        {
            new KeyFrame { Cue = new Cue(0), Setters = { new Setter(Visual.OpacityProperty, 0d), new Setter(TranslateTransform.XProperty, fromX), new Setter(TranslateTransform.YProperty, fromY) } },
            new KeyFrame { Cue = new Cue(1), Setters = { new Setter(Visual.OpacityProperty, 1d), new Setter(TranslateTransform.XProperty, 0d), new Setter(TranslateTransform.YProperty, 0d) } },
        },
    }.RunAsync(control);
}
