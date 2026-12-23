using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Axiom.Core.Chat;
using Malx_AI;

namespace Axiom.Desktop.Views;

/// <summary>
/// The Project Canvas beside the chat, as in the Windows app: a preview of the artifact or its source, with copy, save,
/// PDF export and expand. The page runs in <see cref="CanvasView"/>. Nothing may lie over that web view.
/// </summary>
public sealed class ProjectCanvasPanel : UserControl, ICanvasPane
{
    private const double SideMaxWidth = 460;
    private const string IdleStatus = "Use @ProjectCanvas to render an artifact.";
    private const string ExpandPath = "M4,9 L4,4 L9,4 M15,4 L20,4 L20,9 M20,15 L20,20 L15,20 M9,20 L4,20 L4,15";
    private const string RestorePath = "M4,9 L9,9 L9,4 M15,4 L15,9 L20,9 M20,15 L15,15 L15,20 M9,20 L9,15 L4,15";

    private readonly CanvasView _view = new();
    private readonly TextBox _source = new();
    private readonly Border _refusalBar;
    private readonly TextBlock _refusalText = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _empty;
    private readonly TextBlock _status = new() { FontSize = 10, Margin = new Thickness(0, 3, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Button _sourceButton = new() { Content = "Source", FontSize = 10, Height = 28, MinWidth = 58, Padding = new Thickness(10, 0), Margin = new Thickness(0, 0, 4, 0) };
    private readonly Button _expandButton = new() { Width = 30, Height = 30, Padding = new Thickness(0), Margin = new Thickness(0, 0, 4, 0) };
    private readonly Avalonia.Controls.Shapes.Path _expandIcon = new() { Width = 13, Height = 13, Stretch = Stretch.Uniform, StrokeThickness = 1.8, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round };
    private readonly Button _runButton = new() { Content = "Run", FontSize = 10, Height = 28, MinWidth = 46, Padding = new Thickness(10, 0), Margin = new Thickness(0, 0, 4, 0), IsVisible = false };
    private readonly Button _diffButton = new() { Content = "Diff", FontSize = 10, Height = 28, MinWidth = 46, Padding = new Thickness(10, 0), Margin = new Thickness(0, 0, 4, 0), IsVisible = false };
    private readonly ComboBox _files = new() { FontSize = 12, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 8, 6, 0), IsVisible = false };
    private bool _filling;
    private readonly MenuItem _copy = new() { Header = "Copy source", IsEnabled = false };
    private readonly MenuItem _save = new() { Header = "Save...", IsEnabled = false };
    private readonly Grid _header = new() { ColumnDefinitions = new("*,Auto"), RowDefinitions = new("Auto,Auto,Auto") };
    private readonly StackPanel _actions = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
    private readonly Transitions _sliding = [new DoubleTransition { Property = WidthProperty, Duration = TimeSpan.FromMilliseconds(240), Easing = new CubicEaseOut() }];

    private bool _previewMode = true, _wide, _covered;
    private string _rendered = string.Empty;
    private Control? _chatArea;

    public ProjectCanvasPanel()
    {
        Width = 0;
        IsVisible = false;
        ClipToBounds = true;

        var title = new TextBlock { Text = "Project Canvas", FontSize = 14, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        Bind(_status, TextBlock.ForegroundProperty, "MutedTextBrush");
        SetStatus(IdleStatus);

        var close = new Button { Width = 30, Height = 30, Padding = new Thickness(0), FontSize = 18, Content = "›" };
        foreach (Button button in new[] { _sourceButton, _runButton, _diffButton, _expandButton, close })
            button.Theme = Look("QuietButton");
        ToolTip.SetTip(_sourceButton, "Show the source; click again for the preview. Right-click the header to copy or save.");
        ToolTip.SetTip(close, "Hide Project Canvas");
        Label(close, "Hide Project Canvas");
        _expandIcon.Data = Geometry.Parse(ExpandPath);
        Bind(_expandIcon, Avalonia.Controls.Shapes.Shape.StrokeProperty, "DarkSecondaryBrush");
        _expandButton.Content = _expandIcon;
        ShowExpandState();
        _actions.Children.AddRange([_sourceButton, _runButton, _diffButton, _expandButton, close]);
        _header.Children.AddRange([new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { title, _status } }, _actions]);
        Grid.SetColumn(_actions, 1);
        _header.Children.Add(_files);
        Grid.SetRow(_files, 2);
        Grid.SetColumnSpan(_files, 2);
        Label(_files, "Canvas file");
        ToolTip.SetTip(_runButton, "Run this code");
        ToolTip.SetTip(_diffButton, "Show what changed in this file");
        _runButton.Click += (_, _) => RunRequested?.Invoke();
        _diffButton.Click += (_, _) => DiffRequested?.Invoke();
        _files.SelectionChanged += (_, _) =>
        {
            if (!_filling && _files.SelectedIndex >= 0)
                FileChosen?.Invoke(_files.SelectedIndex);
        };
        _header.SizeChanged += (_, _) => StackHeader();

        var headerArea = new Border { Padding = new Thickness(12, 10, 6, 8), Child = _header, Background = Brushes.Transparent, ContextMenu = new ContextMenu { Items = { _copy, _save } } };

        _source.IsReadOnly = true;
        _source.AcceptsReturn = true;
        _source.TextWrapping = TextWrapping.NoWrap;
        _source.FontFamily = new FontFamily("Consolas, Menlo, DejaVu Sans Mono, Liberation Mono, monospace");
        _source.FontSize = 12;
        _source.Padding = new Thickness(12);
        _source.BorderThickness = new Thickness(0);
        _source.VerticalContentAlignment = VerticalAlignment.Top;
        ScrollViewer.SetHorizontalScrollBarVisibility(_source, ScrollBarVisibility.Auto);
        Label(_source, "Artifact source");

        _refusalBar = new Border { Padding = new Thickness(12, 8), BorderThickness = new Thickness(0, 1), IsVisible = false, Child = _refusalText };
        Bind(_refusalBar, Border.BorderBrushProperty, "WarningBrush");
        var body = new DockPanel();
        DockPanel.SetDock(_refusalBar, Dock.Top);
        body.Children.Add(_refusalBar);
        _empty = EmptyState();
        body.Children.Add(new Panel { Children = { _view, _source, _empty } });

        DockPanel.SetDock(headerArea, Dock.Top);
        var edge = new Border { BorderThickness = new Thickness(1, 0, 0, 0), Child = new DockPanel { Children = { headerArea, body } } };
        Bind(edge, Border.BorderBrushProperty, "NotebookBorderBrush");
        Bind(edge, Border.BackgroundProperty, "NotebookBackgroundBrush");
        Content = edge;

        _sourceButton.Click += (_, _) => ToggleSource();
        _expandButton.Click += (_, _) => ToggleWide();
        close.Click += (_, _) => SetOpen(false);
        _copy.Click += (_, _) => _ = CopyAsync();
        _save.Click += (_, _) => _ = SaveAsync();
        AppTheme.Changed += (_, _) => { _rendered = string.Empty; _ = RenderAsync(); };
        RefreshMode();
    }

    /// <summary>A short message that goes away by itself.</summary>
    public event Action<string>? Status;
    public event Action<bool>? OpenChanged;
    /// <summary>The page has run: the artifact and what it reported.</summary>
    public event Action<ArtifactRenderInfo, string>? Probed;

    /// <summary>The Workplace's extras: another file was picked, run the code, show the change.</summary>
    public event Action<int>? FileChosen;
    public event Action? RunRequested, DiffRequested;
    internal string FilesLine => string.Join(", ", _files.Items);

    /// <summary>The files to pick from, and what can be done with the chosen one.</summary>
    public void SetFiles(IReadOnlyList<string> names, int chosen, bool canRun, bool hasChange)
    {
        _filling = true;
        _files.ItemsSource = names;
        _files.SelectedIndex = chosen;
        _filling = false;
        _files.IsVisible = names.Count > 0;
        _runButton.IsVisible = canRun;
        _diffButton.IsVisible = hasChange;
        StackHeader();
    }

    public ArtifactRenderInfo Artifact { get; private set; } = ArtifactRenderInfo.None(string.Empty);
    public bool IsOpen { get; private set; }
    internal CanvasView View => _view;
    internal string StatusLine => _status.Text ?? string.Empty;
    internal string? Refusal => _view.Refusal;

    /// <summary>The area the panel shares with the chat; its width decides the panel's.</summary>
    public void Attach(Control chatArea)
    {
        _chatArea = chatArea;
        chatArea.SizeChanged += (_, _) =>
        {
            if (IsOpen)
                SetWidth(TargetWidth(), slide: false);
        };
    }

    private double Available => _chatArea?.Bounds.Width is > 0 and var width ? width : 1100;
    private double ExpandedWidth => Math.Max(320, Available - 340);
    private double TargetWidth() => _wide ? ExpandedWidth
        : Math.Max(280, Math.Min(Math.Clamp(Available * 0.30, 300, SideMaxWidth), Math.Max(280, Available - 520)));

    public (double Width, double Height, double ExpandedWidth) PageSize
    {
        get
        {
            double width = _wide && Bounds.Width > 1 ? Bounds.Width : TargetWidth();
            double height = Bounds.Height > 1 ? Bounds.Height : Math.Max(400, (_chatArea?.Bounds.Height ?? 900) - 120);
            return (width - 24, height - 64, ExpandedWidth - 24);
        }
    }

    public void Show(ArtifactRenderInfo artifact)
    {
        Load(artifact);
        SetOpen(true);
    }

    /// <summary>Takes an artifact in without opening: a closed panel draws it when it is opened.</summary>
    public void Load(ArtifactRenderInfo artifact)
    {
        Artifact = artifact;
        _previewMode = true;
        _rendered = string.Empty;
        _source.Text = artifact.RawSource ?? string.Empty;
        string title = ArtifactRenderService.ExtractArtifactTitle(artifact);
        SetStatus(string.IsNullOrWhiteSpace(title) ? artifact.DisplayTitle : title);
        _sourceButton.IsEnabled = _copy.IsEnabled = _save.IsEnabled = true;
    }

    /// <summary>What the empty panel says; the Workplace is told what to do in other words.</summary>
    public void SetEmptyText(string title, string hint) => (((TextBlock)_empty.Children[1]).Text, ((TextBlock)_empty.Children[2]).Text) = (title, hint);

    public void SetStatus(string text)
    {
        _status.Text = text;
        ToolTip.SetTip(_status, text);
    }

    public void SetOpen(bool open)
    {
        IsOpen = open;
        if (open)
        {
            IsVisible = true;
            RefreshMode();
            SetWidth(TargetWidth(), slide: true);
            _ = RenderAsync();
        }
        else
        {
            SetWidth(0, slide: true);
            DispatcherTimer.RunOnce(() => IsVisible = IsOpen, TimeSpan.FromMilliseconds(240));
        }
        OpenChanged?.Invoke(open);
    }

    /// <summary>Another chat was opened: nothing of this one stays, and its page stops running.</summary>
    public void Reset()
    {
        Artifact = ArtifactRenderInfo.None(string.Empty);
        _previewMode = true;
        _rendered = string.Empty;
        _source.Text = string.Empty;
        _refusalBar.IsVisible = false;
        SetStatus(IdleStatus);
        _sourceButton.IsEnabled = _copy.IsEnabled = _save.IsEnabled = false;
        _view.Clear();
        SetFiles([], -1, false, false);
        IsOpen = false;
        SetWidth(0, slide: false);
        IsVisible = false;
        RefreshMode();
        OpenChanged?.Invoke(false);
    }

    /// <summary>Hides the page while something else must be drawn where the web view is.</summary>
    public void SetCovered(bool covered)
    {
        _covered = covered;
        RefreshMode();
    }

    private void SetWidth(double width, bool slide)
    {
        Transitions = slide ? _sliding : null;
        Width = width;
    }

    private void StackHeader()
    {
        _actions.Measure(Size.Infinity);
        bool stacked = _header.Bounds.Width > 0 && _header.Bounds.Width < _actions.DesiredSize.Width + 150;
        Grid.SetRow(_actions, stacked ? 1 : 0);
        Grid.SetColumn(_actions, stacked ? 0 : 1);
        _actions.Margin = stacked ? new Thickness(0, 8, 0, 0) : new Thickness(10, 0, 0, 0);
    }

    private void RefreshMode()
    {
        bool has = Artifact.SupportsPreview;
        _empty.IsVisible = !has;
        _view.IsVisible = has && _previewMode && !_covered;
        _source.IsVisible = has && !_previewMode;
        _sourceButton.Opacity = _previewMode ? 0.62 : 1;
    }

    /// <summary>Loads the page anew in the preview.</summary>
    public void RunAgain()
    {
        _previewMode = true;
        _rendered = string.Empty;
        RefreshMode();
        _ = RenderAsync();
    }

    private void ToggleSource()
    {
        if (!Artifact.SupportsPreview)
            return;
        _previewMode = !_previewMode;
        RefreshMode();
        if (_previewMode)
            _ = RenderAsync();
    }

    private void ToggleWide()
    {
        _wide = !_wide;
        ShowExpandState();
        SetOpen(true);
    }

    private void ShowExpandState()
    {
        string tip = _wide ? "Restore canvas size" : "Expand canvas";
        ToolTip.SetTip(_expandButton, tip);
        Label(_expandButton, tip);
        _expandIcon.Data = Geometry.Parse(_wide ? RestorePath : ExpandPath);
    }

    private async Task RenderAsync()
    {
        if (!Artifact.SupportsPreview || !_previewMode || !IsOpen)
            return;
        string source = Artifact.RenderSource ?? string.Empty;
        if (_rendered == source)
            return;
        _rendered = source;
        ArtifactRenderInfo artifact = Artifact;
        try
        {
            bool probe = ProjectCanvasRules.IsCheckableArtifact(artifact);
            string background = AppTheme.Current.Background;
            string page = await Task.Run(() => CanvasPage.Build(source, AppContext.BaseDirectory, probe, background));
            if (!ReferenceEquals(artifact, Artifact))
                return;
            if (await _view.ShowAsync(page) is { } refusal)
            {
                // Fail closed: without every layer of blocking the page is not run at all.
                _rendered = string.Empty;
                _previewMode = false;
                _refusalText.Text = "The preview is off and only the source is shown, because this page could not be kept away from the network: " + refusal + ".";
                _refusalBar.IsVisible = true;
                SetStatus("Preview unavailable · " + refusal);
                RefreshMode();
                return;
            }
            _refusalBar.IsVisible = false;
            if (probe && await _view.ReadProbeAsync() is { } report && ReferenceEquals(artifact, Artifact))
                Probed?.Invoke(artifact, report);
        }
        catch (Exception ex)
        {
            _rendered = string.Empty;
            SetStatus("Could not render artifact · " + ex.Message);
            await BackendLogService.LogErrorAsync("NormalProjectCanvas.Render", ex);
        }
    }

    private async Task CopyAsync()
    {
        if (!Artifact.SupportsPreview || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            return;
        try
        {
            await clipboard.SetTextAsync(Artifact.RawSource ?? string.Empty);
            Status?.Invoke("Project Canvas source copied");
        }
        catch (Exception ex)
        {
            await BackendLogService.LogErrorAsync("NormalProjectCanvas.Copy", ex);
        }
    }

    private async Task SaveAsync()
    {
        if (!Artifact.SupportsPreview || TopLevel.GetTopLevel(this) is not { } top)
            return;
        ArtifactRenderInfo artifact = Artifact;
        static FilePickerFileType Type(string name, params string[] patterns) => new(name) { Patterns = patterns };
        FilePickerFileType pdf = Type("PDF document", "*.pdf"), all = Type("All files", "*");
        FilePickerFileType[] types = artifact.Kind switch
        {
            ArtifactKind.Html => [Type("HTML files", "*.html"), pdf, all],
            ArtifactKind.Svg => [Type("SVG files", "*.svg"), pdf, all],
            ArtifactKind.Chart => [Type("PNG files", "*.png"), all],
            ArtifactKind.Document when artifact.SuggestedFileExtension is not (".md" or "") => [Type(CanvasFileArtifact.GetFileTypeBadge(artifact.SuggestedFileExtension) + " files", "*" + artifact.SuggestedFileExtension), pdf, all],
            ArtifactKind.Document => [Type("Markdown files", "*.md"), pdf, all],
            ArtifactKind.InteractiveJavaScript => [Type("JavaScript files", "*.js"), all],
            _ => [all],
        };
        IStorageFile? file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            SuggestedFileName = Path.HasExtension(artifact.DisplayTitle) ? artifact.DisplayTitle : "axiom-project-canvas" + artifact.SuggestedFileExtension,
            DefaultExtension = artifact.SuggestedFileExtension.TrimStart('.'),
            FileTypeChoices = types,
        });
        if (file?.TryGetLocalPath() is { } path)
            await SaveToAsync(path, artifact);
    }

    internal async Task SaveToAsync(string path, ArtifactRenderInfo? artifact = null)
    {
        artifact ??= Artifact;
        if (string.Equals(Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase))
        {
            await ExportPdfAsync(path);
            return;
        }
        try
        {
            if (!string.IsNullOrWhiteSpace(artifact.BinaryBase64))
                await File.WriteAllBytesAsync(path, Convert.FromBase64String(artifact.BinaryBase64));
            else
                await File.WriteAllTextAsync(path, artifact.SaveContent);
            Status?.Invoke("Project Canvas artifact saved");
        }
        catch (Exception ex)
        {
            await BackendLogService.LogErrorAsync("NormalProjectCanvas.Save", ex);
            Status?.Invoke("Could not save Project Canvas artifact");
        }
    }

    /// <summary>
    /// The engines print only the outer page, and the artifact is in a frame inside it. So what it drew is taken out,
    /// without its scripts, shown on its own in the same locked-down view, printed, and the live page put back.
    /// </summary>
    private async Task ExportPdfAsync(string path)
    {
        try
        {
            _previewMode = true;
            RefreshMode();
            await RenderAsync();
            // WPE has no printing at all. Said plainly, instead of failing after the page was taken apart.
            if (_view.Web?.TryGetPlatformHandle() is ILinuxWpePlatformHandle)
            {
                Status?.Invoke("PDF export is not available with the WPE web engine");
                return;
            }
            if (await _view.SnapshotAsync() is not { } snapshot || _view.Web is not { } web
                || await _view.ShowAsync(CanvasPage.BuildPrintPage(snapshot)) != null)
            {
                Status?.Invoke("Open the preview before exporting a PDF");
                return;
            }
            await _view.LoadedAsync();
            await using (Stream pdf = await web.PrintToPdfStreamAsync())
            await using (FileStream file = File.Create(path))
                await pdf.CopyToAsync(file);
            Status?.Invoke(new FileInfo(path).Length > 0 ? "PDF saved" : "Could not save the PDF");
        }
        catch (Exception ex)
        {
            await BackendLogService.LogErrorAsync("NormalProjectCanvas.ExportPdf", ex);
            Status?.Invoke("Could not save the PDF");
        }
        finally
        {
            _rendered = string.Empty;
            await RenderAsync();
        }
    }

    private StackPanel EmptyState()
    {
        var glyph = new TextBlock { Text = "◇", FontSize = 23, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        Bind(glyph, TextBlock.ForegroundProperty, "PrimaryAccentBrush");
        var box = new Border { Width = 46, Height = 46, CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 14), HorizontalAlignment = HorizontalAlignment.Center, Child = glyph };
        Bind(box, Border.BackgroundProperty, "SurfaceRaisedBrush");
        Bind(box, Border.BorderBrushProperty, "NotebookBorderBrush");
        var hint = new TextBlock
        {
            Text = "Add @ProjectCanvas to a prompt. Axiom will render the completed HTML, SVG, interactive JavaScript, chart, or document here.",
            FontSize = 11, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 7, 0, 0), LineHeight = 16,
        };
        Bind(hint, TextBlock.ForegroundProperty, "MutedTextBrush");
        return new StackPanel
        {
            MaxWidth = 280, Margin = new Thickness(24), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Children = { box, new TextBlock { Text = "Project Canvas is ready", FontSize = 14, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center }, hint },
        };
    }

    private static void Bind(Control control, AvaloniaProperty property, string resource) => control[!property] = control.GetResourceObservable(resource).ToBinding();
    private static void Label(Control control, string name) => Avalonia.Automation.AutomationProperties.SetName(control, name);
    private static ControlTheme Look(string key) => (ControlTheme)Application.Current!.FindResource(key)!;
}
