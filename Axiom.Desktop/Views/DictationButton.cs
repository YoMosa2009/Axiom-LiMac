using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Axiom.Core.Platform;
using Axiom.Core.Speech;

namespace Axiom.Desktop.Views;

/// <summary>Makes a toggle button the microphone of a text box: the look of the Windows app's MicToggleButtonStyle, and voice typing
/// while it is on. Every composer attaches its own.</summary>
internal static class DictationButton
{
    public static DictationSession Attach(ToggleButton button, TextBox box, Action<string> showProblem) =>
        Attach(button, () => box.Text, text => { box.Text = text; box.CaretIndex = text.Length; }, showProblem);

    public static DictationSession Attach(ToggleButton button, Func<string?> getText, Action<string> setText, Action<string> showProblem, int endSilenceMs = 750,
        (string Name, string Tip)? named = null)
    {
        var session = new DictationSession(WhisperSpeech.Shared, Audio.Microphone, getText, setText, showProblem,
            action => Dispatcher.UIThread.Post(action), Audio.Play, endSilenceMs);

        var status = new TextBlock { FontSize = 11, Margin = new Thickness(1, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center, IsVisible = false };
        var dots = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, Margin = new Thickness(1, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center, IsVisible = false };
        for (int i = 0; i < 3; i++)
            dots.Children.Add(Tinted(new Ellipse { Width = 3.5, Height = 3.5, Opacity = 0.35 }, Shape.FillProperty, button));
        var icon = Tinted(new Avalonia.Controls.Shapes.Path
        {
            Width = 16, Height = 16, StrokeThickness = 1.6, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round,
            Data = Geometry.Parse("M8,1.6 C9.4,1.6 10.4,2.6 10.4,4 V7.6 C10.4,9 9.4,10 8,10 C6.6,10 5.6,9 5.6,7.6 V4 C5.6,2.6 6.6,1.6 8,1.6 Z M3.4,7.4 C3.4,10.1 5.5,12.2 8,12.2 C10.5,12.2 12.6,10.1 12.6,7.4 M8,12.2 V14.6")
        }, Shape.StrokeProperty, button);
        button.Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { status, dots, icon } };
        button.Height = 30;
        button.MinWidth = 30;
        button.Padding = new Thickness(7, 0);
        button.Focusable = false;
        Name(button, false, named);

        CancellationTokenSource? pulse = null;
        bool syncing = false;
        session.Changed += (on, text) =>
        {
            syncing = true;
            button.IsChecked = on;
            syncing = false;
            Name(button, on, named);
            status.Text = text;
            status.IsVisible = text != null;
            dots.IsVisible = on && text == null;
            if (dots.IsVisible && pulse == null)
                Pulse(dots, (pulse = new CancellationTokenSource()).Token);
            else if (!dots.IsVisible && pulse != null)
            {
                pulse.Cancel();
                pulse = null;
            }
        };
        button.IsCheckedChanged += (_, _) =>
        {
            if (syncing)
                return;
            _ = button.IsChecked == true ? session.StartAsync() : session.StopAsync();
        };
        return session;
    }

    private static void Name(ToggleButton button, bool on, (string Name, string Tip)? named)
    {
        ToolTip.SetTip(button, named?.Tip ?? (on ? "Stop voice typing" : "Voice typing"));
        Avalonia.Automation.AutomationProperties.SetName(button, named?.Name ?? "Voice typing");
    }

    private static T Tinted<T>(T shape, AvaloniaProperty<IBrush?> property, ToggleButton button) where T : Shape
    {
        shape.Bind(property, button.GetObservable(TemplatedControl.ForegroundProperty).ToBinding());
        return shape;
    }

    private static void Pulse(StackPanel dots, CancellationToken stop)
    {
        for (int i = 0; i < dots.Children.Count; i++)
        {
            var animation = new Animation
            {
                Duration = TimeSpan.FromSeconds(0.42), Delay = TimeSpan.FromSeconds(0.18 * i), // Not Infinite: Avalonia 12 reports that as an error from RunAsync. The token ends it long before this does.
                IterationCount = new IterationCount(1_000_000),
                PlaybackDirection = PlaybackDirection.Alternate,
                Children =
                {
                    new KeyFrame { Cue = new Cue(0), Setters = { new Setter(Visual.OpacityProperty, 0.35) } },
                    new KeyFrame { Cue = new Cue(1), Setters = { new Setter(Visual.OpacityProperty, 1.0) } }
                }
            };
            _ = animation.RunAsync((Ellipse)dots.Children[i], stop);
        }
    }
}
