using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Malx_AI;

namespace Axiom.Desktop.Views;

/// <summary>The five rising bars on the effort button.</summary>
public sealed class EffortBars : StackPanel
{
    public EffortBars()
    {
        Orientation = Orientation.Horizontal;
        VerticalAlignment = VerticalAlignment.Center;
        IsHitTestVisible = false;
        Spacing = 1.5;
        for (int bar = 0; bar < 5; bar++)
            Children.Add(new Border { Width = 2.5, Height = 4 + 2 * bar, CornerRadius = new CornerRadius(1), VerticalAlignment = VerticalAlignment.Bottom });
    }

    public void Show(EffortLevel level)
    {
        for (int bar = 0; bar < Children.Count; bar++)
            Children[bar][!Border.BackgroundProperty] = new DynamicResourceExtension(bar <= (int)level ? "PrimaryAccentBrush" : "BorderStrongBrush");
    }
}

/// <summary>The list of effort levels with what each one does: EffortSelector.xaml of the Windows app.</summary>
internal static class EffortMenu
{
    private static readonly (EffortLevel Level, string About, string Badge)[] Levels =
    [
        (EffortLevel.Light, "Quick answers, fewer tool rounds", "Builder"),
        (EffortLevel.Medium, "Balanced default", "Builder"),
        (EffortLevel.High, "Thinks first, more tool rounds", "Builder"),
        (EffortLevel.ExtraHigh, "Longer thinking + checks the result", "Checked"),
        (EffortLevel.Ultra, "Most thorough: checks + fresh review", "Reviewed"),
    ];

    /// <summary>Shows the level on a button: the bars, the name, and what a click does.</summary>
    public static void Show(Button button, EffortBars bars, TextBlock label)
    {
        string name = EffortPolicy.DisplayName(EffortPreferenceStore.Current);
        bars.Show(EffortPreferenceStore.Current);
        label.Text = name;
        ToolTip.SetTip(button, $"Effort: {name}. Click to switch level.");
        AutomationProperties.SetName(button, "Effort: " + name);
    }

    public static MenuFlyout Open(Control button)
    {
        var menu = new MenuFlyout { Placement = PlacementMode.TopEdgeAlignedRight };
        foreach ((EffortLevel level, string about, string badge) in Levels)
        {
            string name = EffortPolicy.DisplayName(level);
            var words = new StackPanel
            {
                Children = { new TextBlock { Text = name, FontWeight = FontWeight.SemiBold }, new TextBlock { Text = about, Classes = { "muted" }, FontSize = 11 } },
            };
            var mark = new Border
            {
                CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 2), Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = badge, FontSize = 9.5, Classes = { "muted" } }, [Grid.ColumnProperty] = 1,
                [!Border.BackgroundProperty] = new DynamicResourceExtension("SurfaceSunkenBrush"),
            };
            var item = new MenuItem
            {
                Header = new Grid { MinWidth = 250, ColumnDefinitions = new("*,Auto"), Children = { words, mark } },
                ToggleType = MenuItemToggleType.Radio, IsChecked = level == EffortPreferenceStore.Current,
            };
            AutomationProperties.SetName(item, $"{name}: {about}");
            item.Click += (_, _) => EffortPreferenceStore.Set(level);
            menu.Items.Add(item);
        }
        menu.ShowAt(button);
        return menu;
    }
}
