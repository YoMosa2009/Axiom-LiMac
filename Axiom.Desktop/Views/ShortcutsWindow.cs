using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Malx_AI;

namespace Axiom.Desktop.Views;

/// <summary>The list of keyboard shortcuts, built from the same catalog as the key handler.</summary>
internal sealed class ShortcutsWindow : Window
{
    public ShortcutsWindow()
    {
        Title = "Keyboard shortcuts";
        Width = 420;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = Brush("NotebookSurfaceBrush");
        this[!ForegroundProperty] = Brush("NotebookTextBrush");
        this[!FontFamilyProperty] = Brush("AppUiFont");

        var rows = new StackPanel { Margin = new Thickness(20, 8, 20, 20) };
        foreach (IGrouping<string, AppShortcutInfo> group in KeyboardShortcutCatalog.All.GroupBy(shortcut => shortcut.Group))
        {
            rows.Children.Add(new TextBlock { Text = group.Key.ToUpperInvariant(), FontSize = 10, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 12, 0, 6), [!TextBlock.ForegroundProperty] = Brush("MutedTextBrush") });
            foreach (AppShortcutInfo shortcut in group)
            {
                var keys = new Border
                {
                    CornerRadius = new CornerRadius(5),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(8, 2),
                    [!Border.BackgroundProperty] = Brush("SurfaceRaisedBrush"),
                    [!Border.BorderBrushProperty] = Brush("NotebookBorderBrush"),
                    Child = new TextBlock { Text = KeysHere(shortcut.Keys), FontSize = 11.5, FontWeight = FontWeight.Medium },
                };
                DockPanel.SetDock(keys, Dock.Right);
                rows.Children.Add(new DockPanel { Margin = new Thickness(0, 3), Children = { keys, new TextBlock { Text = DescriptionHere(shortcut), FontSize = 12.5, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center } } });
            }
        }
        Content = rows;
        KeyDown += (_, e) =>
        {
            KeyModifiers command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
            if (e.Key == Key.Escape || (e.KeyModifiers == command && KeyboardShortcutCatalog.Resolve(e.Key.ToString(), ctrl: true, shift: false, alt: false) == AppShortcutAction.ShowShortcuts))
                Close();
        };
        // macOS also reports a window that is being closed as deactivated; closing it a second time there ends the app.
        bool closing = false;
        Closing += (_, _) => closing = true;
        Deactivated += (_, _) =>
        {
            if (!closing)
                Close();
        };
    }

    private Avalonia.Data.BindingBase Brush(string key) => this.GetResourceObservable(key).ToBinding();

    internal static string KeysHere(string keys) => OperatingSystem.IsMacOS() ? keys.Replace("Ctrl+", "⌘") : keys;

    // The catalog says "(Workplace)", but here the shortcut hides the Chat sidebar as well.
    private static string DescriptionHere(AppShortcutInfo shortcut) =>
        shortcut.Action == AppShortcutAction.ToggleSidebar ? "Show or hide the sidebar" : shortcut.Description;
}
