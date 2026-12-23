using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia.Styling;
using Axiom.Core.ComputerUse;

namespace Axiom.Desktop.ComputerUse;

/// <summary>Axiom's own pointer: an arrow with a soft halo at its tip, which clicks pass through.</summary>
internal sealed class PointerWindow : Window, IComputerUsePointer
{
    private const int Tip = 10;
    private readonly IDesktop _desktop;
    private (int X, int Y) _at;

    public PointerWindow(IDesktop desktop)
    {
        _desktop = desktop;
        OwnWindow.Overlay(this);
        Width = 48;
        Height = 52;
        var accent = Accent("PrimaryAccentBrush", Color.FromRgb(0xB8, 0x92, 0x4A));
        var halo = new Ellipse { Width = 16, Height = 16, Fill = new SolidColorBrush(accent), Opacity = 0.35, RenderTransformOrigin = RelativePoint.Center };
        Canvas.SetLeft(halo, 2);
        Canvas.SetTop(halo, 2);
        var arrow = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse("M 10,10 L 10,36 L 16.5,30 L 21,40 L 25.5,38 L 21,28.5 L 30,28.5 Z"),
            Stroke = Brushes.White,
            StrokeThickness = 1.6,
            StrokeJoin = PenLineJoin.Round,
            Fill = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Accent("AccentBrightBrush", accent), 0), new GradientStop(accent, 1) },
            },
        };
        // Without a compositor the window is cut to the arrow instead, and a halo would be a black box.
        halo.IsVisible = desktop.Composited;
        Content = new Canvas { Children = { halo, arrow } };
        desktop.Overlay(OwnWindow.Handle(this));
        Opened += (_, _) => Prepare();
        if (halo.IsVisible)
            _ = Pulse().RunAsync(halo);
    }

    private static Animation Pulse()
    {
        KeyFrame Scale(double at, double scale) => new()
        {
            Cue = new Cue(at),
            Setters = { new Setter(ScaleTransform.ScaleXProperty, scale), new Setter(ScaleTransform.ScaleYProperty, scale) },
        };
        return new Animation
        {
            Duration = TimeSpan.FromSeconds(1.1),
            // Avalonia refuses to run an endless one with RunAsync.
            IterationCount = new IterationCount(1_000_000),
            PlaybackDirection = PlaybackDirection.Alternate,
            Easing = new SineEaseInOut(),
            Children = { Scale(0, 0.8), Scale(1, 1.35) },
        };
    }

    private static Color Accent(string key, Color fallback)
        => Application.Current?.TryGetResource(key, Application.Current.ActualThemeVariant, out object? found) == true && found is ISolidColorBrush brush ? brush.Color : fallback;

    private double Units => _desktop.IsMac ? 1 : RenderScaling;

    private void Prepare()
    {
        nint handle = OwnWindow.Handle(this);
        _desktop.ClickThrough(handle);
        OwnWindow.HideFromCapture(_desktop, handle);
        if (!_desktop.Composited)
        {
            // The arrow, row by row.
            var rows = new List<Area>();
            for (int y = Tip - 1; y <= 40; y++)
            {
                int right = y <= 28 ? Tip + (y - Tip) + 2 : y <= 32 ? 24 : 27;
                int left = y <= 36 ? Tip - 1 : 18;
                rows.Add(new Area((int)(left * Units), (int)(y * Units), (int)Math.Ceiling((right - left) * Units), (int)Math.Ceiling(Units)));
            }
            _desktop.Shape(handle, rows);
        }
        PlaceAt(_at.X, _at.Y);
    }

    nint IComputerUsePointer.Handle => OwnWindow.Handle(this);

    public void PlaceAt(int x, int y)
    {
        _at = (x, y);
        int left = x - (int)(Tip * Units), top = y - (int)(Tip * Units);
        if (!_desktop.Place(OwnWindow.Handle(this), left, top))
            Position = new PixelPoint(left, top);
    }
}
