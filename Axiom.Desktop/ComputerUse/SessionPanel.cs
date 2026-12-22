using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Axiom.Core.ComputerUse;
using Malx_AI.ComputerUse;

namespace Axiom.Desktop.ComputerUse;

/// <summary>
/// The session panel of the Windows app: status, Ask first or Autopilot, the transcript, permission questions, an
/// instruction box and Stop. Stop, Escape and closing it all end the session.
/// </summary>
internal sealed class SessionPanel : Window, IComputerUsePanel
{
    private const int MaxEntries = 120;
    // Turned on once, the next session speaks too.
    private static bool s_voiceOn;

    private readonly IDesktop _desktop;
    private readonly SpokenReplies _speech;
    private readonly TextBlock _status = Text("Starting…", 10.5, "MutedTextBrush");
    private readonly TextBlock _hint = Text("Taking the first screenshot…", 11.5, "MutedTextBrush");
    private readonly StackPanel _log = new() { Spacing = 7 };
    private readonly ScrollViewer _scroll;
    private readonly RadioButton _ask = new() { Content = "Ask first", GroupName = "ComputerUseMode", FontSize = 11.5, MinHeight = 24 };
    private readonly RadioButton _autopilot = new() { Content = "Autopilot", GroupName = "ComputerUseMode", FontSize = 11.5, MinHeight = 24 };
    private readonly Border _permission;
    private readonly TextBlock _permissionHeading = Text("Permission needed", 10.5, "AccentBrightBrush");
    private readonly TextBlock _pending = Text("", 11.5, "NotebookTextBrush");
    private readonly Button _allow, _deny;
    private readonly TextBox _input = new() { PlaceholderText = "Add an instruction…", FontSize = 12, MaxHeight = 72, TextWrapping = TextWrapping.Wrap };
    private readonly ToggleButton _voice = new() { Content = "Voice", FontSize = 11, Height = 30 };
    private readonly DispatcherTimer _wait = new() { Interval = TimeSpan.FromSeconds(1) };
    private TaskCompletionSource<bool>? _answer;
    private DateTime _waitStarted;
    private string _waitLabel = "";
    private bool _waitHintShown;

    // The status lines since the last other entry, shown as one row that opens.
    private StackPanel? _group;
    private TextBlock? _groupSummary;

    public SessionPanel(IDesktop desktop, SpokenReplies speech)
    {
        _desktop = desktop;
        _speech = speech;
        Title = "Computer Use";
        Width = 372;
        Height = 520;
        MinWidth = 300;
        MinHeight = 360;
        // No frame, as on Windows. A drawn one would be a black margin without a compositor.
        WindowDecorations = WindowDecorations.None;
        ShowActivated = false;
        ShowInTaskbar = false;
        Topmost = true;
        Paint(this, BackgroundProperty, "NotebookBackgroundBrush");
        Paint(this, ForegroundProperty, "NotebookTextBrush");
        Paint(this, FontFamilyProperty, "AppUiFont");

        var header = new StackPanel { Margin = new Thickness(14, 11, 12, 10), Spacing = 2 };
        var dot = new Ellipse { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center };
        Paint(dot, Shape.FillProperty, "PrimaryAccentBrush");
        header.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, Children = { dot, new TextBlock { Text = "Computer Use", FontSize = 13, FontWeight = FontWeight.SemiBold } } });
        _status.TextWrapping = TextWrapping.NoWrap;
        _status.TextTrimming = TextTrimming.CharacterEllipsis;
        _status.Margin = new Thickness(14, 0, 0, 0);
        header.Children.Add(_status);
        var drag = new Border { Background = Brushes.Transparent, Child = header };
        drag.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                BeginMoveDrag(e);
        };

        ToolTip.SetTip(_ask, "Ask before risky actions");
        ToolTip.SetTip(_autopilot, "Act without asking");
        _ask.IsCheckedChanged += (_, _) => { if (_ask.IsChecked == true) ModeChanged?.Invoke(ComputerUseMode.Ask); };
        _autopilot.IsCheckedChanged += (_, _) => { if (_autopilot.IsChecked == true) ModeChanged?.Invoke(ComputerUseMode.Autopilot); };
        var modes = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(14, 0, 14, 8), Children = { _ask, _autopilot } };

        var send = Button("Send", "QuietButton", "Send to the model");
        send.Click += (_, _) => Submit();
        var stop = Button("Stop", "QuietButton", "Stop Computer Use (Esc)");
        Paint(stop, BackgroundProperty, "DangerBrush");
        stop.Foreground = Brushes.White;
        stop.Click += (_, _) => Stop();
        _voice.IsChecked = s_voiceOn && speech.IsAvailable;
        _voice.IsEnabled = speech.IsAvailable;
        ToolTip.SetTip(_voice, speech.IsAvailable ? "Voice replies: read the model's replies aloud" : "No speech program was found (spd-say, espeak-ng or say)");
        ToolTip.SetShowOnDisabled(_voice, true);
        _voice.IsCheckedChanged += (_, _) =>
        {
            s_voiceOn = _voice.IsChecked == true;
            if (!s_voiceOn)
                _speech.Cancel();
        };
        // Enter sends; the handler runs before the box would take the key.
        _input.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
            {
                e.Handled = true;
                Submit();
            }
        }, RoutingStrategies.Tunnel);
        var composer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto"), ColumnSpacing = 6, Margin = new Thickness(10, 0, 10, 10) };
        foreach ((Control control, int column) in new (Control, int)[] { (_input, 0), (_voice, 1), (stop, 2), (send, 3) })
        {
            Grid.SetColumn(control, column);
            control.VerticalAlignment = VerticalAlignment.Bottom;
            composer.Children.Add(control);
        }

        _deny = Button("Deny", "QuietButton");
        _allow = Button("Allow", "AccentButton");
        _deny.Click += (_, _) => Answer(false);
        _allow.Click += (_, _) => Answer(true);
        _permission = Box("AccentSoftBrush", new Thickness(10, 0, 10, 8), new Thickness(11, 9), new StackPanel
        {
            Spacing = 6,
            Children = { _permissionHeading, _pending, new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { _deny, _allow } } },
        });
        _permission.IsVisible = false;

        _scroll = new ScrollViewer { Content = new StackPanel { Children = { _hint, _log } }, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var transcript = Box("NotebookSurfaceBrush", new Thickness(10, 0, 10, 8), new Thickness(10, 10, 6, 4), _scroll);

        var layout = new DockPanel();
        foreach ((Control control, Dock dock) in new (Control, Dock)[] { (drag, Dock.Top), (modes, Dock.Top), (composer, Dock.Bottom), (_permission, Dock.Bottom) })
        {
            DockPanel.SetDock(control, dock);
            layout.Children.Add(control);
        }
        layout.Children.Add(transcript);
        var grip = new Border
        {
            Width = 14, Height = 14, Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.BottomRightCorner),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
        };
        grip.PointerPressed += (_, e) => BeginResizeDrag(WindowEdge.SouthEast, e);
        var frame = new Border { BorderThickness = new Thickness(1), Child = new Panel { Children = { layout, grip } } };
        Paint(frame, Border.BorderBrushProperty, "NotebookBorderBrush");
        Content = frame;

        _wait.Tick += (_, _) => Tick();
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Stop();
            }
        }, RoutingStrategies.Tunnel);
        Closing += (_, e) =>
        {
            // The user closing the panel stops the session; the session closes it when it ends.
            if (!_ending && !e.IsProgrammatic)
            {
                e.Cancel = true;
                Stop();
            }
        };
        Opened += (_, _) =>
        {
            _desktop.ExcludeFromCapture(OwnWindow.Handle(this));
            MoveToCorner();
        };
    }

    private bool _ending, _placed;

    private void MoveToCorner()
    {
        if (_placed || (Screens.ScreenFromWindow(this) ?? Screens.Primary) is not { } screen)
            return;
        _placed = true;
        PixelRect area = screen.WorkingArea;
        double scale = _desktop.IsMac ? 1 : screen.Scaling;
        Position = new PixelPoint(Math.Max(area.X + 16, area.Right - (int)((Width + 20) * scale)), area.Y + (int)(28 * scale));
    }

    // ── What the session calls ─────────────────────────────────────────

    ComputerUseMode IComputerUsePanel.Mode
    {
        set => (value == ComputerUseMode.Autopilot ? _autopilot : _ask).IsChecked = true;
    }

    public event Action<ComputerUseMode>? ModeChanged;
    public event Action<string>? UserMessageSubmitted;
    public event Action? StopRequested;

    nint IComputerUsePanel.Handle => OwnWindow.Handle(this);
    public bool VoiceMode => _voice.IsChecked == true;

    void IComputerUsePanel.Close()
    {
        _ending = true;
        _wait.Stop();
        _speech.Cancel();
        Close();
    }

    public void Say(string text)
    {
        if (VoiceMode)
            _speech.Speak(text);
    }

    public void SetStatus(string status) => _status.Text = string.IsNullOrWhiteSpace(status) ? "Idle" : status.Trim();

    public void AppendUserMessage(string text) => Add(Bubble(text, "AccentSoftBrush", HorizontalAlignment.Right));

    public void AppendReply(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;
        Add(Bubble(text, "SurfaceRaisedBrush", HorizontalAlignment.Left));
        Say(text);
    }

    public void AppendThought(string text)
    {
        if (!string.IsNullOrWhiteSpace(text))
            Add(Text(text.Trim(), 12, "NotebookTextBrush"));
    }

    public void AppendAction(string label, string detail)
    {
        if (string.IsNullOrWhiteSpace(label))
            return;
        var lines = new StackPanel { Spacing = 2, Children = { Text(label.Trim(), 11.5, "NotebookTextBrush", FontWeight.SemiBold) } };
        if (!string.IsNullOrWhiteSpace(detail))
            lines.Children.Add(Text(detail.Trim(), 10.5, "MutedTextBrush"));
        Add(Box("SurfaceSunkenBrush", default, new Thickness(8, 5), lines));
    }

    public void AppendLog(string line)
    {
        foreach (string part in (line ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (_group == null)
            {
                _group = new StackPanel { Spacing = 5, Margin = new Thickness(14, 4, 0, 0), IsVisible = false };
                _groupSummary = Text("", 10.5, "MutedTextBrush");
                _groupSummary.TextWrapping = TextWrapping.NoWrap;
                _groupSummary.TextTrimming = TextTrimming.CharacterEllipsis;
                StackPanel items = _group;
                var head = new Button { Content = _groupSummary, Theme = Look("QuietButton"), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(4, 3) };
                head.Click += (_, _) => items.IsVisible = !items.IsVisible;
                Append(new StackPanel { Children = { head, _group } });
            }
            ComputerUseLogEntry entry = ComputerUseLogEntry.Create(part);
            var row = new StackPanel { Spacing = 2 };
            if (entry.HasBadge)
                row.Children.Add(Text(entry.Badge, 9, ToneBrush(entry.Tone), FontWeight.SemiBold));
            row.Children.Add(Text(entry.Body, 10.5, "MutedTextBrush"));
            _group.Children.Add(row);
            int count = _group.Children.Count;
            _groupSummary!.Text = $"▸ {(count == 1 ? "1 check" : $"{count} checks")} · {(entry.HasBadge ? $"{entry.Badge}: {entry.Body}" : entry.Body)}";
            Paint(_groupSummary, TextBlock.ForegroundProperty, ToneBrush(entry.Tone));
        }
        _scroll.ScrollToEnd();
    }

    private static string ToneBrush(string tone) => tone switch
    {
        "Good" => "SuccessBrush",
        "Bad" => "DangerBrush",
        "Warn" => "WarningBrush",
        _ => "MutedTextBrush",
    };

    public void BeginWait(string label)
    {
        _waitLabel = string.IsNullOrWhiteSpace(label) ? "Working" : label.Trim();
        _waitStarted = DateTime.UtcNow;
        _waitHintShown = false;
        SetStatus(_waitLabel);
        _wait.Start();
    }

    public void EndWait() => _wait.Stop();

    private void Tick()
    {
        int seconds = (int)(DateTime.UtcNow - _waitStarted).TotalSeconds;
        _status.Text = $"{_waitLabel} · {seconds}s";
        if (!_waitHintShown && seconds >= 45)
        {
            _waitHintShown = true;
            AppendLog($"Still waiting for the model to respond ({seconds}s). A local server can take a while on its first request; press Stop to cancel.");
        }
    }

    public Task<bool> RequestPermissionAsync(string explanation)
    {
        _answer?.TrySetResult(false);
        _answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending.Text = explanation;
        _permission.IsVisible = true;
        Activate();
        return _answer.Task;
    }

    public async Task<bool> RequestRecoveryAsync(string reason, CancellationToken token)
    {
        SetStatus("Paused — model unavailable; progress retained");
        Task<bool> choice = RequestPermissionAsync(reason + "\nNo action will be repeated. Retry resumes from a fresh screenshot.");
        (_permissionHeading.Text, _allow.Content, _deny.Content) = ("Model response interrupted", "Retry", "Stop");
        try { return await choice.WaitAsync(token); }
        finally
        {
            ClearPermission();
            (_permissionHeading.Text, _allow.Content, _deny.Content) = ("Permission needed", "Allow", "Deny");
        }
    }

    public void ClearPermission()
    {
        _permission.IsVisible = false;
        _pending.Text = "";
        _answer?.TrySetResult(false);
        _answer = null;
    }

    private void Answer(bool allow)
    {
        _permission.IsVisible = false;
        _answer?.TrySetResult(allow);
        _answer = null;
    }

    private void Stop()
    {
        _answer?.TrySetResult(false);
        _speech.Cancel();
        SetStatus("Stopping…");
        StopRequested?.Invoke();
    }

    private void Submit()
    {
        string text = (_input.Text ?? "").Trim();
        if (text.Length == 0)
            return;
        _input.Text = "";
        AppendUserMessage(text);
        UserMessageSubmitted?.Invoke(text);
    }

    // ── Looks ──────────────────────────────────────────────────────────

    private void Add(Control entry)
    {
        _group = null;
        Append(entry);
    }

    private void Append(Control entry)
    {
        _log.Children.Add(entry);
        while (_log.Children.Count > MaxEntries)
            _log.Children.RemoveAt(0);
        _hint.IsVisible = false;
        _scroll.ScrollToEnd();
    }

    private static Border Bubble(string text, string brush, HorizontalAlignment side)
    {
        Border bubble = Box(brush, default, new Thickness(10, 6), Text(text.Trim(), 12, "NotebookTextBrush"));
        bubble.HorizontalAlignment = side;
        bubble.MaxWidth = 290;
        return bubble;
    }

    private static Border Box(string brush, Thickness margin, Thickness padding, Control child)
    {
        var box = new Border { Margin = margin, Padding = padding, CornerRadius = new CornerRadius(10), Child = child };
        Paint(box, Border.BackgroundProperty, brush);
        return box;
    }

    private static TextBlock Text(string text, double size, string brush, FontWeight weight = FontWeight.Normal)
    {
        var block = new TextBlock { Text = text, FontSize = size, FontWeight = weight, TextWrapping = TextWrapping.Wrap };
        Paint(block, TextBlock.ForegroundProperty, brush);
        return block;
    }

    private static Button Button(string text, string theme, string? tip = null)
    {
        var button = new Button { Content = text, Theme = Look(theme), Height = 30, MinWidth = 56, FontSize = 12 };
        if (tip != null)
            ToolTip.SetTip(button, tip);
        return button;
    }

    private static void Paint(Control control, AvaloniaProperty property, string resource) => control[!property] = control.GetResourceObservable(resource).ToBinding();

    private static ControlTheme? Look(string key) => Application.Current?.FindResource(key) as ControlTheme;
}
