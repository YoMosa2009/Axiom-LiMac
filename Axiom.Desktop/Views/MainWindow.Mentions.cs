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

/// <summary>
/// "@" in the message box, as MainWindow.Mcp.cs does it on Windows: a list to complete from and complete mentions in
/// the accent colour. Connectors are not in this build, so the list offers the Project Canvas.
/// </summary>
public sealed partial class MainWindow
{
    private readonly ListBox _mentionList = new() { Background = Brushes.Transparent, FontSize = 13 };
    private Popup? _mentionPopup;
    private int _mentionAt = -1;

    private void SetUpMentions()
    {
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

    private void UpdateMentions()
    {
        HighlightMentions();
        UpdateMentionList();
    }

    /// <summary>Returns true when the key belonged to the open list.</summary>
    private bool HandleMentionKey(KeyEventArgs e)
    {
        if (_mentionPopup is not { IsOpen: true })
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
        string text = Input.Text ?? string.Empty;
        if (_mentionPopup == null || !McpMentionHelper.TryGetActiveMentionQuery(text, Input.CaretIndex, out int at, out string query)
            || !ProjectCanvasRules.MentionMatches(query)
            || string.Equals(query, ProjectCanvasRules.MentionHandle, StringComparison.OrdinalIgnoreCase))
        {
            CloseMentions();
            return;
        }
        _mentionAt = at;
        if (_mentionPopup.IsOpen)
            return;
        _mentionList.ItemsSource = new[] { MentionRow(ProjectCanvasRules.MentionOption()) };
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

    private void CloseMentions()
    {
        if (_mentionPopup != null)
            _mentionPopup.IsOpen = false;
    }

    /// <summary>A text box cannot colour part of its text, so a copy drawn over it does, as on Windows.</summary>
    private void HighlightMentions()
    {
        string text = Input.Text ?? string.Empty;
        List<McpMentionSpan> mentions = McpMentionHelper.FindMentions(text, [ProjectCanvasRules.MentionHandle]).Where(mention => mention.IsComplete).ToList();
        MentionOverlay.Inlines!.Clear();
        MentionOverlay.IsVisible = mentions.Count > 0;
        if (mentions.Count == 0)
        {
            Input.ClearValue(ForegroundProperty);
            return;
        }
        Input.Foreground = Brushes.Transparent;
        int cursor = 0;
        foreach (McpMentionSpan span in mentions)
        {
            MentionOverlay.Inlines.Add(new Run(text[cursor..span.Start]));
            var mention = new Run(text.Substring(span.Start, span.Length)) { FontWeight = FontWeight.SemiBold };
            mention[!TextElement.ForegroundProperty] = this.GetResourceObservable("PrimaryAccentBrush").ToBinding();
            MentionOverlay.Inlines.Add(mention);
            cursor = span.Start + span.Length;
        }
        MentionOverlay.Inlines.Add(new Run(text[cursor..]));
    }
}
