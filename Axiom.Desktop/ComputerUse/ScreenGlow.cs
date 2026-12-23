using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Axiom.Core.ComputerUse;

namespace Axiom.Desktop.ComputerUse;

/// <summary>
/// The glow around the screen being worked on: four thin windows, so that nothing covers the middle of the screen.
/// macOS keeps them out of screenshots; X11 cannot, so they are hidden while pictures are taken.
/// </summary>
internal sealed class ScreenGlow : IComputerUseGlow
{
    private enum Side { Top, Bottom, Left, Right }

    private readonly IDesktop _desktop;
    private readonly Window[] _edges;
    private readonly DispatcherTimer _back = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private Area _area;

    public ScreenGlow(IDesktop desktop)
    {
        _desktop = desktop;
        _edges = Enum.GetValues<Side>().Select(Edge).ToArray();
        _back.Tick += (_, _) =>
        {
            _back.Stop();
            Show();
        };
    }

    private double Thickness => _desktop.Composited ? 22 : 3;

    private Window Edge(Side side)
    {
        Color accent = Application.Current?.TryGetResource("PrimaryAccentBrush", Application.Current.ActualThemeVariant, out object? found) == true
            && found is ISolidColorBrush brush ? brush.Color : Color.FromRgb(0xB8, 0x92, 0x4A);
        var window = new Window { SizeToContent = SizeToContent.Manual, MinWidth = 1, MinHeight = 1 };
        OwnWindow.Overlay(window);
        var glow = new Border { BorderBrush = new SolidColorBrush(Color.FromArgb(170, accent.R, accent.G, accent.B)) };
        if (_desktop.Composited)
        {
            (RelativePoint from, RelativePoint to) = side switch
            {
                Side.Top => (At(0, 0), At(0, 1)),
                Side.Bottom => (At(0, 1), At(0, 0)),
                Side.Left => (At(0, 0), At(1, 0)),
                _ => (At(1, 0), At(0, 0)),
            };
            glow.Background = new LinearGradientBrush
            {
                StartPoint = from,
                EndPoint = to,
                GradientStops = { new GradientStop(Color.FromArgb(150, accent.R, accent.G, accent.B), 0), new GradientStop(Color.FromArgb(0, accent.R, accent.G, accent.B), 1) },
            };
            glow.BorderThickness = new Thickness(side == Side.Left ? 1.5 : 0, side == Side.Top ? 1.5 : 0, side == Side.Right ? 1.5 : 0, side == Side.Bottom ? 1.5 : 0);
            _ = Breathe().RunAsync(glow);
        }
        else
            glow.Background = new SolidColorBrush(accent);
        window.Content = glow;
        _desktop.Overlay(OwnWindow.Handle(window));
        window.Opened += (_, _) =>
        {
            nint handle = OwnWindow.Handle(window);
            _desktop.ClickThrough(handle);
            OwnWindow.HideFromCapture(_desktop, handle);
        };
        return window;
    }

    private static RelativePoint At(double x, double y) => new(x, y, RelativeUnit.Relative);

    private static Animation Breathe() => new()
    {
        Duration = TimeSpan.FromSeconds(2.2),
        // Avalonia refuses to run an endless one with RunAsync.
        IterationCount = new IterationCount(1_000_000),
        PlaybackDirection = PlaybackDirection.Alternate,
        Easing = new SineEaseInOut(),
        Children =
        {
            new KeyFrame { Cue = new Cue(0), Setters = { new Setter(Visual.OpacityProperty, 0.55) } },
            new KeyFrame { Cue = new Cue(1), Setters = { new Setter(Visual.OpacityProperty, 0.95) } },
        },
    };

    public void Cover(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0 || _area == new Area(x, y, width, height))
            return;
        _area = new Area(x, y, width, height);
        if (!_back.IsEnabled)
            Show();
    }

    private void Show()
    {
        if (_area.Width <= 0)
            return;
        double units = _desktop.IsMac ? 1 : _edges[0].RenderScaling;
        int thick = (int)(Thickness * units);
        foreach (Side side in Enum.GetValues<Side>())
        {
            Window window = _edges[(int)side];
            Area at = side switch
            {
                Side.Top => _area with { Height = thick },
                Side.Bottom => _area with { Y = _area.Y + _area.Height - thick, Height = thick },
                Side.Left => _area with { Width = thick },
                _ => _area with { X = _area.X + _area.Width - thick, Width = thick },
            };
            window.Width = at.Width / units;
            window.Height = at.Height / units;
            window.Position = new PixelPoint(at.X, at.Y);
            if (!window.IsVisible)
                window.Show();
            _desktop.Place(OwnWindow.Handle(window), at.X, at.Y);
        }
    }

    public void HideForCapture()
    {
        // On macOS the windows are not in pictures at all.
        if (_desktop.IsMac)
            return;
        _back.Stop();
        bool visible = _edges.Any(window => window.IsVisible);
        foreach (Window window in _edges.Where(window => window.IsVisible))
        {
            window.Hide();
            _desktop.Hide(OwnWindow.Handle(window));
        }
        if (visible)
            Thread.Sleep(60); // A compositor needs a frame to take them off the screen.
    }

    public void ShowAfterCapture()
    {
        if (!_desktop.IsMac)
            _back.Start();
    }

    public void Close()
    {
        _back.Stop();
        foreach (Window window in _edges)
            window.Close();
    }
}
