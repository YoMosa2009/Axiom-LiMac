using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Malx_AI;
using Shape = Avalonia.Controls.Shapes.Path;

namespace Axiom.Desktop.Views;

/// <summary>
/// ScreenshotViewerWindow of the Windows app: a model's screenshot, up close, over the app. Draw opens three pens to
/// mark it up; once something is drawn, Done saves the marked-up picture and hands it to <see cref="Attach"/>.
/// </summary>
internal sealed class ScreenshotViewerWindow : Window
{
    private static readonly (string Name, Color Color)[] Pens =
    [
        ("Red", Color.FromRgb(0xE5, 0x48, 0x4D)),
        ("Yellow", Color.FromRgb(0xF5, 0xC2, 0x3B)),
        ("Blue", Color.FromRgb(0x3B, 0x82, 0xF6)),
    ];

    // Windows uses its icon font; these are drawn, so that no font has to be there.
    private const string PencilPath = "M2,14 L2.8,10.8 L10.8,2.8 A1.4,1.4 0 0 1 12.8,2.8 L13.2,3.2 A1.4,1.4 0 0 1 13.2,5.2 L5.2,13.2 Z M9.6,4 L12,6.4";
    private const string UndoPath = "M5.5,3 L2.5,6 L5.5,9 M2.5,6 L10,6 A3.5,3.5 0 0 1 10,13 L7,13";
    private const string RedoPath = "M10.5,3 L13.5,6 L10.5,9 M13.5,6 L6,6 A3.5,3.5 0 0 0 6,13 L9,13";

    private readonly Bitmap _image;
    private readonly InkSurface _ink;
    private readonly StackPanel _penRow;
    private readonly Button _doneButton;
    private readonly Button _undoButton;
    private readonly Button _redoButton;
    private readonly TextBlock _drawLabel;
    private readonly List<InkStroke> _redo = [];
    private bool _drawing;
    private Color _lastColor = Pens[0].Color;

    /// <summary>Called with the saved PNG of the marked-up screenshot when the user presses Done.</summary>
    public Action<string>? Attach { get; set; }

    /// <summary>Where Done saves the marked-up picture.</summary>
    public string SaveFolder { get; set; } = System.IO.Path.GetTempPath();

    private ScreenshotViewerWindow(Bitmap image)
    {
        _image = image;
        WindowDecorations = WindowDecorations.None;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        CanResize = false;
        ShowInTaskbar = false;
        Background = new SolidColorBrush(Color.FromArgb(0xD9, 0, 0, 0));
        Title = "Screenshot";

        int width = image.PixelSize.Width, height = image.PixelSize.Height;
        // The picture and the ink share one surface the size of the picture's pixels, scaled to fit together, so what is
        // drawn lands on the same pixels when it is saved. Pens scale with it: a mark looks the same on any capture.
        _ink = new InkSurface(Math.Max(3, Math.Max(width, height) / 260.0)) { Width = width, Height = height };
        _ink.Drawn += () =>
        {
            _redo.Clear(); // A new mark ends what Redo could bring back.
            RefreshDrawingButtons();
        };
        var surface = new Grid { Width = width, Height = height, Children = { new Image { Source = image, Stretch = Stretch.Fill }, _ink } };
        var frame = new Border
        {
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Viewbox { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.Both, Child = surface },
        };

        _penRow = new StackPanel { Orientation = Orientation.Horizontal, IsVisible = false, Margin = new Thickness(6, 0, 0, 0) };
        foreach ((string name, Color color) in Pens)
        {
            Button pen = ToolButton(Glyph(PencilPath, new SolidColorBrush(color)), name + " pen", name + " pen", () => UsePen(color));
            pen.Tag = color;
            pen.BorderThickness = new Thickness(1.5);
            _penRow.Children.Add(pen);
        }
        _undoButton = ToolButton(Glyph(UndoPath), "Undo (Ctrl+Z)", "Undo (Ctrl+Z)", Undo);
        _redoButton = ToolButton(Glyph(RedoPath), "Redo (Ctrl+Y)", "Redo (Ctrl+Y)", Redo);
        _undoButton.Margin = new Thickness(8, 0, 4, 0);
        _penRow.Children.Add(_undoButton);
        _penRow.Children.Add(_redoButton);

        _doneButton = new Button { Content = "Done", IsVisible = false, Height = 32, Padding = new Thickness(16, 0), Margin = new Thickness(10, 0, 0, 0), Theme = Look("PremiumButton") };
        ToolTip.SetTip(_doneButton, "Attach the marked-up screenshot to your message");
        _doneButton.Click += (_, _) => Finish();

        // Labelled, not a bare icon: the owner had to hunt for an icon-only button.
        _drawLabel = new TextBlock { Text = "Draw", FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        Button pencil = ToolButton(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, Children = { Glyph(PencilPath), _drawLabel } },
            "Draw on the screenshot", "Draw on the screenshot", ToggleDrawing);
        pencil.Width = double.NaN;
        pencil.Padding = new Thickness(10, 0, 12, 0);

        // One toolbar, centred under the picture: Draw, then the pens, Undo and Redo once drawing, then Done once there
        // is something to attach.
        var tools = new Border
        {
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { pencil, _penRow, _doneButton } },
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 12, 0, 0),
            Padding = new Thickness(6),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
        };
        tools[!Border.BackgroundProperty] = this.GetResourceObservable("NotebookSurfaceBrush").ToBinding();
        tools[!Border.BorderBrushProperty] = this.GetResourceObservable("NotebookBorderBrush").ToBinding();

        var column = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Thickness(48, 40, 48, 32), Children = { frame, tools } };
        Grid.SetRow(tools, 1);
        // Clicking the dark backdrop closes; clicks on the picture or the buttons do not.
        frame.PointerPressed += (_, e) => e.Handled = true;
        tools.PointerPressed += (_, e) => e.Handled = true;

        var close = new Button
        {
            Content = "\u2715", Width = 32, Height = 32, FontSize = 14, Padding = default, Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 6, 8, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, Theme = Look("QuietButton"),
        };
        ToolTip.SetTip(close, "Close (Esc)");
        close.Click += (_, _) => Close();

        Content = new Grid { Children = { column, close } };
        PointerPressed += (_, e) =>
        {
            if (!e.Handled && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                Close();
        };
        KeyDown += (_, e) =>
        {
            // Command on a Mac.
            bool ctrl = (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0;
            bool shift = (e.KeyModifiers & KeyModifiers.Shift) != 0;
            if (e.Key == Key.Escape)
                Close();
            else if (ctrl && e.Key == Key.Z && !shift)
                Undo();
            else if (ctrl && (e.Key == Key.Y || (e.Key == Key.Z && shift)))
                Redo();
        };
        Closed += (_, _) => _image.Dispose();
        RefreshDrawingButtons();
    }

    /// <summary>Opens the screenshot at <paramref name="source"/> (a file path or data: URL); null when it cannot be read.</summary>
    public static ScreenshotViewerWindow? TryCreate(string source, Window owner)
    {
        if (Pictures.Full(source) is not { } image)
            return null;
        var window = new ScreenshotViewerWindow(image);
        // Cover the app window, maximised or not.
        if (owner.WindowState == WindowState.Maximized)
            window.WindowState = WindowState.Maximized;
        else
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Position = owner.PointToScreen(default); // Below the title bar, which is not part of the client size.
            window.Width = owner.ClientSize.Width;
            window.Height = owner.ClientSize.Height;
        }
        return window;
    }

    internal void ToggleDrawing()
    {
        _drawing = !_drawing;
        _drawLabel.Text = _drawing ? "Stop drawing" : "Draw";
        _penRow.IsVisible = _drawing;
        if (_drawing)
            UsePen(_lastColor);
        else
        {
            _ink.Pen = null;
            _ink.Cursor = null;
        }
    }

    private void UsePen(Color color)
    {
        _lastColor = color;
        _ink.Pen = color;
        _ink.Cursor = new Cursor(StandardCursorType.Cross);
        foreach (Button pen in _penRow.Children.OfType<Button>().Where(button => button.Tag is Color))
        {
            bool chosen = (Color)pen.Tag! == color;
            pen.Opacity = chosen ? 1 : 0.6;
            pen.BorderBrush = chosen ? new SolidColorBrush(color) : Brushes.Transparent;
        }
    }

    internal void Undo()
    {
        if (_ink.Strokes.Count == 0)
            return;
        _redo.Add(_ink.Strokes[^1]);
        _ink.Strokes.RemoveAt(_ink.Strokes.Count - 1);
        RefreshDrawingButtons();
    }

    internal void Redo()
    {
        if (_redo.Count == 0)
            return;
        _ink.Strokes.Add(_redo[^1]);
        _redo.RemoveAt(_redo.Count - 1);
        RefreshDrawingButtons();
    }

    /// <summary>A stroke as the pen draws it, in the picture's pixels (test runs draw this way).</summary>
    internal void Draw(IReadOnlyList<Point> points)
    {
        if (_ink.Pen is { } color)
            _ink.Add(new InkStroke(color, [.. points]));
    }

    private void RefreshDrawingButtons()
    {
        _ink.InvalidateVisual();
        _undoButton.IsEnabled = _ink.Strokes.Count > 0;
        _redoButton.IsEnabled = _redo.Count > 0;
        // Unavailable (nothing to undo or redo yet) reads as dimmed, not as a blank grey tile.
        _undoButton.Opacity = _undoButton.IsEnabled ? 1 : 0.55;
        _redoButton.Opacity = _redoButton.IsEnabled ? 1 : 0.55;
        ToolTip.SetTip(_undoButton, _undoButton.IsEnabled ? "Undo (Ctrl+Z)" : "Undo (nothing to undo yet)");
        ToolTip.SetTip(_redoButton, _redoButton.IsEnabled ? "Redo (Ctrl+Y)" : "Redo (available after you undo)");
        _doneButton.IsVisible = _ink.Strokes.Count > 0;
    }

    internal void Finish()
    {
        if (_ink.Strokes.Count == 0)
            return;
        try
        {
            // Full size: the picture's own pixels with the ink drawn on them.
            using var target = new RenderTargetBitmap(_image.PixelSize);
            using (DrawingContext context = target.CreateDrawingContext())
            {
                context.DrawImage(_image, new Rect(0, 0, _image.PixelSize.Width, _image.PixelSize.Height));
                _ink.DrawStrokes(context);
            }
            Directory.CreateDirectory(SaveFolder);
            string path = System.IO.Path.Combine(SaveFolder, $"marked_screenshot_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..4]}.png");
            using (var file = new FileStream(path, FileMode.Create))
                target.Save(file, PngBitmapEncoderOptions.Default);
            Attach?.Invoke(path);
        }
        catch (Exception ex)
        {
            _ = BackendLogService.LogErrorAsync("ScreenshotViewer.Save", ex);
        }
        Close();
    }

    private static Button ToolButton(Control content, string tip, string name, Action action)
    {
        var button = new Button
        {
            Content = content, Width = 32, Height = 32, Padding = default, Margin = new Thickness(0, 0, 4, 0), Theme = Look("QuietButton"),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, Cursor = new Cursor(StandardCursorType.Hand),
        };
        ToolTip.SetTip(button, tip);
        AutomationProperties.SetName(button, name);
        button.Click += (_, _) => action();
        return button;
    }

    /// <summary>A line icon; in the theme's text colour when <paramref name="brush"/> is null.</summary>
    private Shape Glyph(string data, IBrush? brush = null)
    {
        var icon = new Shape { Data = Geometry.Parse(data), Width = 16, Height = 16, StrokeThickness = 1.4, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round };
        if (brush != null)
            icon.Stroke = brush;
        else
            icon[!Avalonia.Controls.Shapes.Shape.StrokeProperty] = this.GetResourceObservable("NotebookTextBrush").ToBinding();
        return icon;
    }

    private static ControlTheme Look(string key) => (ControlTheme)Application.Current!.FindResource(key)!;

    private sealed record InkStroke(Color Color, List<Point> Points);

    private sealed class InkSurface : Control
    {
        private readonly double _width;
        private InkStroke? _current;

        public InkSurface(double width) => _width = width;

        public List<InkStroke> Strokes { get; } = [];
        /// <summary>The colour being drawn with; null when not drawing.</summary>
        public Color? Pen { get; set; }
        public event Action? Drawn;

        public void Add(InkStroke stroke)
        {
            Strokes.Add(stroke);
            Drawn?.Invoke();
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (Pen is not { } color || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                return;
            _current = new InkStroke(color, [e.GetPosition(this)]);
            e.Pointer.Capture(this);
            e.Handled = true;
            InvalidateVisual();
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (_current == null)
                return;
            _current.Points.Add(e.GetPosition(this));
            InvalidateVisual();
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            e.Pointer.Capture(null);
        }

        // Also when the system takes the pointer away: what was drawn stays.
        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
            base.OnPointerCaptureLost(e);
            if (_current is not { } stroke)
                return;
            _current = null;
            Add(stroke);
        }

        public override void Render(DrawingContext context)
        {
            context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size)); // So the whole surface takes the pointer.
            DrawStrokes(context);
            if (_current != null)
                Stroke(context, _current);
        }

        public void DrawStrokes(DrawingContext context)
        {
            foreach (InkStroke stroke in Strokes)
                Stroke(context, stroke);
        }

        private void Stroke(DrawingContext context, InkStroke stroke)
        {
            List<Point> points = stroke.Points;
            var brush = new SolidColorBrush(stroke.Color);
            if (points.Count == 1)
            {
                context.DrawEllipse(brush, null, points[0], _width / 2, _width / 2);
                return;
            }
            var line = new StreamGeometry();
            using (StreamGeometryContext path = line.Open())
            {
                path.BeginFigure(points[0], false);
                // Curves through the middles of the segments, so a mouse line is not jagged.
                for (int i = 1; i < points.Count - 1; i++)
                    path.QuadraticBezierTo(points[i], new Point((points[i].X + points[i + 1].X) / 2, (points[i].Y + points[i + 1].Y) / 2));
                path.LineTo(points[^1]);
                path.EndFigure(false);
            }
            context.DrawGeometry(null, new Pen(brush, _width, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), line);
        }
    }
}
