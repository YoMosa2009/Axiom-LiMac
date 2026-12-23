using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Axiom.Core.Workplace;
using Malx_AI;
using Malx_AI.Agent;

namespace Axiom.Desktop.Views;

public enum WorkplacePanelTab { None, Diff, Context }

/// <summary>The Workplace's right side panel: changed files; or environment, context use, outputs and background tasks.</summary>
public sealed class WorkplacePanel : UserControl
{
    private const int MaxDiffLines = 120;
    private static readonly FontFamily Mono = new("Cascadia Mono,ui-monospace,SF Mono,Menlo,DejaVu Sans Mono,Liberation Mono,monospace");

    private readonly StackPanel _body = new() { Margin = new Thickness(16, 12, 18, 18) };
    private readonly StackPanel _tasks = new() { Spacing = 2 };
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _soon = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private AgentWorkspace _workspace = null!;
    private Func<string> _pendingText = () => string.Empty;
    private bool _finishedOpen;
    private int _drawing;

    public WorkplacePanel()
    {
        IsVisible = false;
        var edge = new Border { BorderThickness = new Thickness(1, 0, 0, 0), Child = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = _body } };
        Bind(edge, Border.BorderBrushProperty, "NotebookBorderBrush");
        Bind(edge, Border.BackgroundProperty, "NotebookBackgroundBrush");
        Content = edge;
        _soon.Tick += (_, _) => { _soon.Stop(); Draw(); };
        _clock.Tick += (_, _) => DrawTasks();
    }

    public WorkplacePanelTab Tab { get; private set; }
    public event Action? TabChanged;
    /// <summary>A file of the outputs was clicked.</summary>
    public event Action<string>? FileRequested;

    internal void Attach(AgentWorkspace workspace, Control area, Func<string> pendingText)
    {
        _workspace = workspace;
        _pendingText = pendingText;
        workspace.Changed += DrawSoon;
        area.SizeChanged += (_, e) => Width = Math.Max(280, Math.Min(Math.Clamp(e.NewSize.Width * 0.30, 300, 460), e.NewSize.Width - 420));
    }

    /// <summary>A click on the open tab's button closes the panel.</summary>
    public void Toggle(WorkplacePanelTab tab)
    {
        Tab = Tab == tab ? WorkplacePanelTab.None : tab;
        IsVisible = Tab != WorkplacePanelTab.None;
        _body.Children.Clear();
        Draw();
        _clock.IsEnabled = Tab == WorkplacePanelTab.Context;
        TabChanged?.Invoke();
    }

    private void DrawSoon()
    {
        if (IsVisible && !_soon.IsEnabled)
            _soon.Start();
    }

    private void Draw()
    {
        if (Tab == WorkplacePanelTab.Diff)
            _ = DrawDiffAsync();
        else if (Tab == WorkplacePanelTab.Context)
            DrawContext();
    }

    // ── Changed files ───────────────────────────────────────────────────

    private async Task DrawDiffAsync()
    {
        int drawing = ++_drawing;
        IReadOnlyList<WorkplaceFileChange> changes = await _workspace.SessionChangesAsync();
        var lines = await Task.Run(() => changes.Select(change => change is { BeforeText: { } before, AfterText: { } after }
            ? LineDiff.Build(before, after).Where(line => line.Kind != LineDiffKind.Unchanged).ToList() : null).ToList());
        if (drawing != _drawing || Tab != WorkplacePanelTab.Diff)
            return;
        _body.Children.Clear();
        _body.Children.Add(Heading("Changes"));
        _body.Children.Add(changes.Count == 0 ? Muted("File edits will appear here.")
            : Muted($"+{changes.Sum(change => change.Additions ?? 0)} additions / −{changes.Sum(change => change.Removals ?? 0)} removals"));
        for (int i = 0; i < changes.Count; i++)
            _body.Children.Add(DiffCard(changes[i], lines[i]));
    }

    private Border DiffCard(WorkplaceFileChange change, List<LineDiffEntry>? lines)
    {
        var counts = Words(change.Additions == null ? "Not counted" : $"+{change.Additions} / -{change.Removals}", 10.5, "SuccessBrush");
        counts.FontWeight = FontWeight.SemiBold;
        DockPanel.SetDock(counts, Dock.Right);
        var name = Words(System.IO.Path.GetFileName(change.Path), 12, "NotebookTextBrush");
        name.FontWeight = FontWeight.SemiBold;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTip.SetTip(name, change.Path);
        var stack = new StackPanel { Spacing = 1, Children = { new DockPanel { Margin = new Thickness(0, 0, 0, 5), Children = { counts, name } } } };
        if (lines == null)
            stack.Children.Add(Muted(change.UnavailableReason ?? "No captured text diff is available."));
        foreach (LineDiffEntry line in (lines ?? []).Take(MaxDiffLines))
        {
            bool added = line.Kind == LineDiffKind.Added;
            var text = Words((added ? "+ " : "- ") + line.Text, 10.5, added ? "SuccessBrush" : "DangerBrush");
            text.FontFamily = Mono;
            ToolTip.SetTip(text, line.Text.Length > 40 ? line.Text : null);
            stack.Children.Add(new Border { Background = new SolidColorBrush(added ? Color.FromArgb(0x22, 0x3F, 0xB9, 0x50) : Color.FromArgb(0x22, 0xF8, 0x51, 0x49)), Padding = new Thickness(4, 1), CornerRadius = new CornerRadius(2), Child = text });
        }
        if (lines?.Count > MaxDiffLines)
            stack.Children.Add(Muted($"… {lines.Count - MaxDiffLines} more diff lines truncated"));
        var card = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8), Margin = new Thickness(0, 10, 0, 0), Child = stack };
        Bind(card, Border.BackgroundProperty, "SurfaceRaisedBrush");
        Bind(card, Border.BorderBrushProperty, "NotebookBorderBrush");
        return card;
    }

    // ── Environment, context, outputs, background tasks ─────────────────

    private void DrawContext()
    {
        WorkplaceContextUsageResult usage = _workspace.ContextUsage(_pendingText());
        _body.Children.Clear();

        var save = Link("Save", () => _workspace.ShowNotice("Saved session tracker to " + _workspace.SaveTracker()));
        ToolTip.SetTip(save, "Save the session's state to its tracker file");
        _body.Children.Add(Heading("Environment"));
        _body.Children.Add(Row("This computer", save));
        string folder = _workspace.ProjectFolder;
        TextBlock project = Words(folder.Length == 0 ? "No project selected" : WorkplaceSessionTitleGenerator.ShortProjectLabel(folder) + " · " + (folder.Length > 26 ? folder[..11] + "…" + folder[^11..] : folder), 13, "NotebookTextBrush");
        project.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTip.SetTip(project, folder.Length == 0 ? "Use + → Select Project to scope this session" : folder);
        _body.Children.Add(project);
        _body.Children.Add(Muted(_workspace.GitBranch() is { } branch ? "Branch " + branch : "No git branch"));

        _body.Children.Add(Divider());
        _body.Children.Add(Heading("Context"));
        TextBlock size = Muted($"{AgentWorkspace.FormatTokens(usage.Used)} / {AgentWorkspace.FormatTokens(usage.ContextWindow)} · {(usage.IsMeasured ? "measured" : "estimated")}");
        ToolTip.SetTip(size, usage.IsMeasured
            ? $"Prompt size reported by the model provider{(_workspace.MeasuredAt is { } at ? $" at {at:t}" : string.Empty)}, plus what was added since."
            : "Estimated from message length until the model reports its real prompt size.");
        TextBlock percent = Words($"{usage.Percent:0}% used", 14, "NotebookTextBrush");
        percent.FontWeight = FontWeight.SemiBold;
        _body.Children.Add(Row(percent, size));

        (string Color, string Name, int Tokens)[] rows =
        [
            ("#3B82F6", "Messages", usage.Messages), ("#F97316", "System tools", usage.SystemTools), ("#10B981", "MCP tools", usage.McpTools),
            ("#9CA3AF", "Skills", usage.Skills), ("#9CA3AF", "System prompt", usage.SystemPrompt), ("#9CA3AF", "MCP server instructions", usage.McpInstructions),
            ("#9CA3AF", "Memory files (.md tracker)", usage.MemoryFiles), ("#9CA3AF", "Since last update", usage.PendingInput),
            ("#6B7280", "Autocompact buffer", usage.AutocompactBuffer), ("#374151", "Free space", usage.Free),
        ];
        var bar = new Grid { Height = 8 };
        (string? Color, int Tokens)[] parts = [("#3B82F6", usage.Messages), ("#F97316", usage.SystemTools), ("#10B981", usage.McpTools),
            ("#6B7280", usage.Skills + usage.SystemPrompt + usage.McpInstructions + usage.MemoryFiles + usage.PendingInput), (null, usage.Free + usage.AutocompactBuffer)];
        for (int i = 0; i < parts.Length; i++)
        {
            bar.ColumnDefinitions.Add(new ColumnDefinition(Math.Max(0.1, parts[i].Tokens), GridUnitType.Star));
            var part = new Border();
            if (parts[i].Color is { } color)
                part.Background = Brush.Parse(color);
            else
                Bind(part, Border.BackgroundProperty, "SurfaceSunkenBrush");
            Grid.SetColumn(part, i);
            bar.Children.Add(part);
        }
        _body.Children.Add(new Border { CornerRadius = new CornerRadius(4), ClipToBounds = true, Margin = new Thickness(0, 5, 0, 8), Child = bar });
        foreach ((string color, string name, int tokens) in rows)
        {
            var share = Muted($"{tokens * 100d / usage.ContextWindow:0.0}%");
            (share.Width, share.TextAlignment) = (52, TextAlignment.Right);
            var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(2), Background = Brush.Parse(color), VerticalAlignment = VerticalAlignment.Center }, Words(name, 13, "NotebookTextBrush") } };
            _body.Children.Add(Row(label, new StackPanel { Orientation = Orientation.Horizontal, Children = { Muted(AgentWorkspace.FormatTokens(tokens)), share } }));
        }
        foreach (string line in new[] { $"> MCP tools   {_workspace.ConnectorTools}", $"> Memory files   {_workspace.MemoryFileCount} (.md)" })
            _body.Children.Add(Words(line, 13, "DarkSecondaryBrush"));
        var compact = new Button { Content = "Compact session", Height = 32, Padding = new Thickness(12, 0), Theme = Look("SubtleButton"), IsEnabled = !_workspace.IsRunning };
        compact.Click += (_, _) => _ = _workspace.CompactNowAsync();
        _body.Children.Add(Row(Muted($"{AgentWorkspace.FormatTokens(usage.UntilCompact)} until auto-compact"), compact));

        _body.Children.Add(Divider());
        _body.Children.Add(Heading("Outputs"));
        IReadOnlyList<string> outputs = _workspace.Outputs();
        if (outputs.Count == 0)
            _body.Children.Add(Muted("No files written yet."));
        foreach (string file in outputs)
        {
            Button open = Link(System.IO.Path.GetFileName(file), () => FileRequested?.Invoke(file));
            open.HorizontalAlignment = HorizontalAlignment.Left;
            ToolTip.SetTip(open, file + "\nOpen in Project Canvas");
            _body.Children.Add(open);
        }

        _body.Children.Add(Divider());
        _body.Children.Add(Heading("Background tasks"));
        _body.Children.Add(_tasks);
        DrawTasks();
    }

    private void DrawTasks()
    {
        IReadOnlyList<AgentBackgroundTaskSnapshot> all = _workspace.BackgroundTasks;
        List<AgentBackgroundTaskSnapshot> finished = all.Where(task => !task.IsRunning).ToList();
        _tasks.Children.Clear();
        if (all.Count == 0)
            _tasks.Children.Add(Muted("No background tasks running."));
        foreach (AgentBackgroundTaskSnapshot task in all.Where(task => task.IsRunning))
        {
            var stop = new Button { Width = 28, Height = 28, Padding = new Thickness(0), Theme = Look("QuietButton"), Content = new Rectangle { Width = 8, Height = 8, RadiusX = 1.5, RadiusY = 1.5 } };
            Bind((Rectangle)stop.Content, Shape.FillProperty, "NotebookTextBrush");
            ToolTip.SetTip(stop, "Stop background task");
            AutomationProperties.SetName(stop, "Stop " + task.Title);
            stop.Click += (_, _) => { _workspace.StopBackgroundTask(task.Id); DrawTasks(); };
            TextBlock title = Words(">_  " + task.Title, 13, "NotebookTextBrush");
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            ToolTip.SetTip(title, task.Command);
            _tasks.Children.Add(Row(title, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { Muted($"{Math.Max(0, (int)task.Elapsed.TotalSeconds)}s"), stop } }));
        }
        if (finished.Count == 0)
            return;
        Button toggle = Link($"{finished.Count} finished", () => { _finishedOpen = !_finishedOpen; DrawTasks(); });
        toggle.HorizontalAlignment = HorizontalAlignment.Left;
        _tasks.Children.Add(toggle);
        foreach (AgentBackgroundTaskSnapshot task in _finishedOpen ? finished.Take(12) : [])
        {
            TextBlock line = Muted($"• {task.Title} ({(task.WasStoppedByUser ? "stopped" : $"exit {task.ExitCode ?? 0}")}, {Math.Max(0, (int)Math.Round(task.Elapsed.TotalSeconds))}s)");
            line.Margin = new Thickness(14, 1, 0, 1);
            ToolTip.SetTip(line, string.IsNullOrWhiteSpace(task.OutputTail) ? task.Command : task.OutputTail);
            _tasks.Children.Add(line);
        }
    }

    // ── Pieces ──────────────────────────────────────────────────────────

    private TextBlock Heading(string text)
    {
        TextBlock heading = Words(text, 14, "NotebookTextBrush");
        heading.FontWeight = FontWeight.SemiBold;
        heading.Margin = new Thickness(0, 0, 0, 8);
        return heading;
    }

    private TextBlock Muted(string text)
    {
        TextBlock line = Words(text, 12.5, "MutedTextBrush");
        line.TextTrimming = TextTrimming.CharacterEllipsis;
        return line;
    }

    private static TextBlock Words(string text, double size, string brush)
    {
        var words = new TextBlock { Text = text, FontSize = size, VerticalAlignment = VerticalAlignment.Center };
        Bind(words, TextBlock.ForegroundProperty, brush);
        return words;
    }

    private DockPanel Row(string text, Control right) => Row(Words(text, 13, "NotebookTextBrush"), right);

    private static DockPanel Row(Control left, Control right)
    {
        DockPanel.SetDock(right, Dock.Right);
        right.VerticalAlignment = VerticalAlignment.Center;
        return new DockPanel { MinHeight = 25, Children = { right, left } };
    }

    private Button Link(string text, Action run)
    {
        var link = new Button { Content = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis }, FontSize = 12.5, Height = 26, Padding = new Thickness(6, 0), Margin = new Thickness(-6, 0, 0, 0), Theme = Look("QuietButton") };
        link.Click += (_, _) => run();
        return link;
    }

    private static Border Divider()
    {
        var line = new Border { Height = 1, Margin = new Thickness(0, 14, 0, 14) };
        Bind(line, Border.BackgroundProperty, "NotebookBorderBrush");
        return line;
    }

    private static void Bind(Control control, AvaloniaProperty property, string brush) => control[!property] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(brush);
    private static ControlTheme Look(string key) => (ControlTheme)Application.Current!.FindResource(key)!;
}
