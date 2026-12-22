using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Malx_AI;
using Malx_AI.Mcp;

namespace Axiom.Desktop.Views;

public sealed partial class MainWindow
{
    private MentionBox _mentions = null!;

    private void SetUpMentions()
    {
        _mentions = new MentionBox(Input, MentionOverlay,
            query => (ProjectCanvasRules.MentionMatches(query) ? [ProjectCanvasRules.MentionOption()] : Array.Empty<McpConnectorInfo>()).Concat(ConnectorMentions(query)),
            () => [ProjectCanvasRules.MentionHandle, .. _session.Connectors?.GetKnownHandles() ?? []]);
        _session.ConnectorsChanged += () => Avalonia.Threading.Dispatcher.UIThread.Post(_mentions.Refresh);
    }

    // Connectors need a cloud model with a key, as on Windows. One that is not connected yet is offered too.
    private IEnumerable<McpConnectorInfo> ConnectorMentions(string query) =>
        !_session.UsingLocal && _session.Connectors is { } connectors && _session.Cloud.HasCredentialForModel(_session.Engine.ModelId)
            ? McpMentionHelper.FilterConnectors(connectors.GetConnectors(), query, connectedOnly: false) : [];
}

/// <summary>
/// "@" in a message box, as MainWindow.Mcp.cs does it on Windows: a list to complete from, and complete mentions in the
/// accent colour.
/// </summary>
internal sealed class MentionBox
{
    private readonly ListBox _mentionList = new() { Background = Brushes.Transparent, FontSize = 13 };
    private readonly Popup _mentionPopup;
    private readonly TextBox Input;
    private readonly TextBlock MentionOverlay;
    private readonly Func<string, IEnumerable<McpConnectorInfo>> _options;
    private readonly Func<IReadOnlyList<string>> _handles;
    private int _mentionAt = -1;
    private string _shown = string.Empty;

    /// <param name="overlay">Drawn over the box, in the same panel.</param>
    /// <param name="options">What the list offers for the letters after "@".</param>
    /// <param name="handles">The names that are coloured.</param>
    public MentionBox(TextBox input, TextBlock overlay, Func<string, IEnumerable<McpConnectorInfo>> options, Func<IReadOnlyList<string>> handles)
    {
        (Input, MentionOverlay, _options, _handles) = (input, overlay, options, handles);
        var card = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(6), MinWidth = 260, MaxWidth = 360, MaxHeight = 220, Child = _mentionList };
        card[!Border.BackgroundProperty] = card.GetResourceObservable("NotebookSurfaceBrush").ToBinding();
        card[!Border.BorderBrushProperty] = card.GetResourceObservable("PrimaryAccentBrush").ToBinding();
        _mentionPopup = new Popup { PlacementTarget = Input, Placement = PlacementMode.TopEdgeAlignedLeft, HorizontalOffset = 18, VerticalOffset = -6, Child = card };
        ((Panel)Input.Parent!).Children.Add(_mentionPopup);
        _mentionList.PointerReleased += (_, _) => CompleteMention();
        Input.TextChanged += (_, _) => UpdateMentions();
        Input.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.CaretIndexProperty)
                UpdateMentionList();
        };
        Input.TemplateApplied += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(HighlightMentions);
        Input.AddHandler(ScrollViewer.ScrollChangedEvent, (_, e) =>
        {
            if (e.Source is ScrollViewer scroll)
                MentionOverlay.RenderTransform = new TranslateTransform(-scroll.Offset.X, -scroll.Offset.Y);
        });
    }

    public void Refresh() => UpdateMentions();

    private void UpdateMentions()
    {
        HighlightMentions();
        UpdateMentionList();
    }

    /// <summary>Returns true when the key belonged to the open list.</summary>
    public bool HandleKey(KeyEventArgs e)
    {
        if (!_mentionPopup.IsOpen)
            return false;
        if (e.Key == Key.Escape)
            CloseMentions();
        else if (e.Key is Key.Down or Key.Up)
            _mentionList.SelectedIndex = Math.Clamp(_mentionList.SelectedIndex + (e.Key == Key.Down ? 1 : -1), 0, _mentionList.ItemCount - 1);
        else if (e.Key is Key.Enter or Key.Return or Key.Tab)
            CompleteMention();
        else
            return false;
        e.Handled = true;
        return true;
    }

    private void UpdateMentionList()
    {
        List<McpConnectorInfo> found = McpMentionHelper.TryGetActiveMentionQuery(Input.Text ?? string.Empty, Input.CaretIndex, out int at, out string query) ? _options(query).ToList() : [];
        if (found.Count == 0 || found.Count == 1 && string.Equals(query, found[0].Handle, StringComparison.OrdinalIgnoreCase))
        {
            CloseMentions();
            return;
        }
        _mentionAt = at;
        string names = string.Join(' ', found.Select(option => option.Handle));
        if (_mentionPopup.IsOpen && names == _shown)
            return;
        _shown = names;
        _mentionList.ItemsSource = found.Select(MentionRow).ToList();
        _mentionList.SelectedIndex = 0;
        _mentionPopup.IsOpen = true;
    }

    private static ListBoxItem MentionRow(McpConnectorInfo option)
    {
        var glyph = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 10, 0), Child = new TextBlock { Text = option.LogoGlyph, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
        glyph[!Border.BackgroundProperty] = glyph.GetResourceObservable("NotebookBackgroundBrush").ToBinding();
        glyph[!Border.BorderBrushProperty] = glyph.GetResourceObservable("NotebookBorderBrush").ToBinding();
        var handle = new TextBlock { Text = "@" + option.Handle, FontSize = 11 };
        handle[!TextBlock.ForegroundProperty] = handle.GetResourceObservable("PrimaryAccentBrush").ToBinding();
        return new ListBoxItem
        {
            Padding = new Thickness(10, 8),
            Margin = new Thickness(0, 1),
            CornerRadius = new CornerRadius(8),
            Tag = option.Handle,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children =
                {
                    glyph,
                    new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { new TextBlock { Text = option.DisplayName, FontWeight = FontWeight.SemiBold }, handle } },
                    new TextBlock { Text = option.AccountLabel, FontSize = 10, Classes = { "muted" }, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) },
                },
            },
        };
    }

    private void CompleteMention()
    {
        if (_mentionAt < 0 || _mentionList.SelectedItem is not ListBoxItem { Tag: string handle })
            return;
        int at = _mentionAt;
        string next = McpMentionHelper.ApplyMentionCompletion(Input.Text ?? string.Empty, at, Input.CaretIndex, handle);
        CloseMentions();
        Input.Text = next;
        Input.CaretIndex = Math.Min(at + handle.Length + 2, next.Length);
        Input.Focus();
    }

    private void CloseMentions() => _mentionPopup.IsOpen = false;

    /// <summary>A text box cannot colour part of its text, so a copy drawn over it does, as on Windows.</summary>
    private void HighlightMentions()
    {
        string text = Input.Text ?? string.Empty;
        List<McpMentionSpan> mentions = McpMentionHelper.FindMentions(text, _handles()).Where(mention => mention.IsComplete).ToList();
        MentionOverlay.Inlines!.Clear();
        MentionOverlay.IsVisible = mentions.Count > 0;
        if (mentions.Count == 0)
        {
            Input.ClearValue(TemplatedControl.ForegroundProperty);
            return;
        }
        Input.Foreground = Brushes.Transparent;
        int cursor = 0;
        foreach (McpMentionSpan span in mentions)
        {
            MentionOverlay.Inlines.Add(new Run(text[cursor..span.Start]));
            var mention = new Run(text.Substring(span.Start, span.Length)) { FontWeight = FontWeight.SemiBold };
            mention[!TextElement.ForegroundProperty] = Input.GetResourceObservable("PrimaryAccentBrush").ToBinding();
            MentionOverlay.Inlines.Add(mention);
            cursor = span.Start + span.Length;
        }
        MentionOverlay.Inlines.Add(new Run(text[cursor..]));
    }
}
