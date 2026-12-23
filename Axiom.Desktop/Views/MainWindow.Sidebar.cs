using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace Axiom.Desktop.Views;

/// <summary>What the rows of the two sidebar lists share: the marks on a row, its menu and the rename dialog.</summary>
public sealed partial class MainWindow
{
    // Drawn here, because the Windows glyphs come from a font that only Windows has.
    private const string RenameIcon = "M1,13 L2,9.5 L10,1.5 L12.5,4 L4.5,12 Z";
    private const string PinIcon = "M4,1 H10 M5,1 V6 L3,8.5 H11 L9,6 V1 M7,8.5 V13";
    private const string UnpinIcon = PinIcon + " M2,2 L12,12";
    private const string DeleteIcon = "M1,3 H13 M5,3 V1 H9 V3 M3,3 L4,13 H10 L11,3";
    private const string FolderIcon = "M1,2 L1,11 L14,11 L14,3.5 L7,3.5 L5.5,2 Z";

    private Avalonia.Data.BindingBase ThemeBrush(string key) => this.GetResourceObservable(key).ToBinding();

    private Avalonia.Controls.Shapes.Path RowIcon(string data, string brush, double size) => new()
    {
        Classes = { "icon" }, Width = size, Height = size, Data = Geometry.Parse(data),
        [!Shape.StrokeProperty] = ThemeBrush(brush),
    };

    private Control PinGlyph()
    {
        var glyph = new Border { Background = Brushes.Transparent, Margin = new Thickness(6, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center, Child = RowIcon(PinIcon, "MutedTextBrush", 11) };
        ToolTip.SetTip(glyph, "Pinned");
        DockPanel.SetDock(glyph, Dock.Right);
        return glyph;
    }

    /// <summary>The accent bar at the left edge of the open row; <paramref name="padding"/> is the row's left padding.</summary>
    private Panel WithRail(Control content, double padding) => new()
    {
        Children =
        {
            content,
            new Border
            {
                Width = 3, Height = 16, CornerRadius = new CornerRadius(2), Margin = new Thickness(1 - padding, 0, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left, [!Border.BackgroundProperty] = ThemeBrush("PrimaryAccentBrush"),
            },
        },
    };

    private void OpenSidebarMenu(Control target, PlacementMode placement, params (string Text, string Icon, Action Run)[] actions)
    {
        List<MenuItem> items = OpenMenu(target, placement, actions.Select(action => (action.Text, false, action.Run)).ToArray());
        foreach (((_, string icon, _), MenuItem item) in actions.Zip(items))
        {
            bool destructive = icon == DeleteIcon;
            item.Icon = RowIcon(icon, destructive ? "DangerBrush" : "DarkSecondaryBrush", 12);
            if (destructive)
                item[!TemplatedControl.ForegroundProperty] = ThemeBrush("DangerBrush");
        }
    }

    /// <summary>The line above the old list while a search runs.</summary>
    private void ShowSearching()
    {
        if (ChatList.Children.FirstOrDefault() is not TextBlock { Text: "Searching..." })
            ChatList.Children.Insert(0, GroupHeader("Searching..."));
    }

    private ShortcutsWindow? _shortcuts;

    private void ToggleShortcutsWindow()
    {
        if (_shortcuts != null)
        {
            _shortcuts.Close();
            return;
        }
        _shortcuts = new ShortcutsWindow();
        _shortcuts.Closed += (_, _) => _shortcuts = null;
        _shortcuts.Show(this);
    }

    /// <summary>The Windows rename dialog. Null when cancelled.</summary>
    private async Task<string?> AskChatNameAsync(string current)
    {
        var window = new Window
        {
            Title = "Rename chat", Width = 460, SizeToContent = SizeToContent.Height, CanResize = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            [!BackgroundProperty] = ThemeBrush("NotebookSurfaceBrush"),
            [!ForegroundProperty] = ThemeBrush("NotebookTextBrush"),
            [!FontFamilyProperty] = ThemeBrush("AppUiFont"),
        };
        var box = new TextBox { Text = current, MaxLength = 80, Classes = { "field" } };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Height = 32, MinWidth = 82, Theme = Quiet };
        var rename = new Button { Content = "Rename", IsDefault = true, Height = 32, MinWidth = 88, Theme = (ControlTheme)this.FindResource("AccentButton")! };
        cancel.Click += (_, _) => window.Close(null);
        rename.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(box.Text))
                window.Close(box.Text.Trim());
        };
        window.Content = new StackPanel
        {
            Margin = new Thickness(20),
            Children =
            {
                new TextBlock { Text = "Rename chat", FontSize = 18, FontWeight = FontWeight.SemiBold },
                new TextBlock { Text = "Use a short name that will be easy to search later.", FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 12), [!TextBlock.ForegroundProperty] = ThemeBrush("DarkSecondaryBrush") },
                box,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Margin = new Thickness(0, 14, 0, 0), Children = { cancel, rename } },
            },
        };
        window.Opened += (_, _) => { box.Focus(); box.SelectAll(); };
        return await window.ShowDialog<string?>(this);
    }

    /// <summary>Copy in the transcript. Only the copy of a whole reply is announced, as on Windows.</summary>
    private async Task CopyAsync(string text)
    {
        if (Clipboard is not { } clipboard)
            return;
        bool reply = _session.Chats.Current.Messages.Any(message => message.Role == "assistant" && message.Content == text);
        try
        {
            await clipboard.SetTextAsync(text);
            if (reply)
                ShowStatus("Copied assistant response.");
        }
        catch (Exception ex)
        {
            ShowStatus($"Copy failed: {ex.Message}");
        }
    }
}
