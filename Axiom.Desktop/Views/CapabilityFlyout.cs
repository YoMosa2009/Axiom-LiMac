using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Styling;
using Malx_AI;

namespace Axiom.Desktop.Views;

/// <summary>
/// The Skills or Plugins flyout above the message box, as CapabilityPanelBuilder draws it on Windows, with the count of
/// attached ones on its button. A flyout is a window of its own, so it lies above the chat's web view.
/// </summary>
internal sealed class CapabilityFlyout
{
    private readonly bool _plugins;
    private readonly Button _button;
    private readonly AxiomCapabilityRegistry _registry;
    private readonly Action<string> _status;
    private readonly TextBlock _summary = new() { FontSize = 11, Classes = { "muted" }, Margin = new Thickness(0, 2, 0, 0) };
    private readonly StackPanel _list = new();
    private readonly Border _badge;
    private readonly TextBlock _count = new() { FontSize = 9, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly Flyout _flyout = new() { Placement = PlacementMode.TopEdgeAlignedLeft, VerticalOffset = -10, FlyoutPresenterClasses = { "capability" } };
    private readonly Border _card;

    public CapabilityFlyout(Button button, bool plugins, AxiomCapabilityRegistry registry, Action<string> status, Action? createSkill)
    {
        (_button, _plugins, _registry, _status) = (button, plugins, registry, status);

        _badge = new Border { CornerRadius = new CornerRadius(7), MinWidth = 14, Height = 14, Padding = new Thickness(3, 0), Child = _count };
        Paint(_badge, Border.BackgroundProperty, "AccentSoftBrush");
        Paint(_count, TextBlock.ForegroundProperty, "AccentMutedBrush");
        ((Panel)button.Content!).Children.Add(_badge);

        var close = new Button { Content = "×", Width = 23, Height = 23, Padding = new Thickness(0), Theme = Look("QuietButton"), VerticalAlignment = VerticalAlignment.Top };
        close.Click += (_, _) => _flyout.Hide();
        Avalonia.Automation.AutomationProperties.SetName(close, "Close");
        DockPanel.SetDock(close, Dock.Right);
        var head = new DockPanel
        {
            Margin = new Thickness(2, 0, 0, 8),
            Children =
            {
                close,
                new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = plugins ? "Plugins" : "Skills", FontSize = 14, FontWeight = FontWeight.SemiBold },
                        new TextBlock { Text = plugins ? "Capability packages built from Axiom's native tools" : "Reusable procedures for specialized work", FontSize = 11, Classes = { "muted" } },
                        _summary,
                    },
                },
            },
        };
        DockPanel.SetDock(head, Dock.Top);
        var body = new DockPanel { Children = { head } };
        if (createSkill != null)
        {
            var create = new Button { Content = "＋  Create custom Skill", Height = 26, Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch, Theme = Look("QuietButton"), BorderThickness = new Thickness(1), FontSize = 11 };
            Paint(create, TemplatedControl.BorderBrushProperty, "BorderStrongBrush");
            create.Click += (_, _) => { _flyout.Hide(); createSkill(); };
            DockPanel.SetDock(create, Dock.Bottom);
            body.Children.Add(create);
        }
        if (plugins)
        {
            var note = new TextBlock { Text = "Connectors cannot be connected in this Linux and macOS build yet, so Connected Apps has none to use.", FontSize = 10.5, TextWrapping = TextWrapping.Wrap, Classes = { "muted" }, Margin = new Thickness(2, 8, 2, 0) };
            DockPanel.SetDock(note, Dock.Bottom);
            body.Children.Add(note);
        }
        body.Children.Add(new ScrollViewer { MaxHeight = 232, Content = _list });

        _card = new Border { Width = 316, MaxHeight = 360, Padding = new Thickness(10), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Child = body };
        Paint(_card, Border.BackgroundProperty, "NotebookSurfaceBrush");
        Paint(_card, Border.BorderBrushProperty, "BorderStrongBrush");
        _flyout.Content = _card;
        button.Click += (_, _) =>
        {
            Fill();
            _flyout.ShowAt(button);
            _ = Appear().RunAsync(_card);
        };
        Refresh();
    }

    private static Animation Appear() => new()
    {
        Duration = TimeSpan.FromMilliseconds(220),
        Easing = new CubicEaseOut(),
        Children =
        {
            new KeyFrame { Cue = new Cue(0), Setters = { new Setter(Visual.OpacityProperty, 0d), new Setter(Visual.RenderTransformProperty, TransformOperations.Parse("translateY(14px)")) } },
            new KeyFrame { Cue = new Cue(1), Setters = { new Setter(Visual.OpacityProperty, 1d), new Setter(Visual.RenderTransformProperty, TransformOperations.Parse("translateY(0px)")) } },
        },
    };

    /// <summary>The badge, the summary and, when open, the cards.</summary>
    public void Refresh()
    {
        _registry.EnsureLoaded();
        int attached = _plugins ? _registry.Plugins.Count(plugin => plugin.IsAttached) : _registry.Skills.Count(skill => skill.IsAttached);
        _count.Text = attached.ToString();
        _badge.IsVisible = attached > 0;
        _summary.Text = CapabilityPanelText.Summary(attached, _plugins ? "No Plugins attached" : "No Skills attached");
    }

    private void Fill()
    {
        Refresh();
        _list.Children.Clear();
        if (_plugins)
        {
            foreach (AxiomPluginDefinition plugin in CapabilityPanelText.Order(_registry.Plugins))
                _list.Children.Add(Card(plugin.Name, plugin.Description, CapabilityPanelText.PluginMetadata(plugin), string.Empty, plugin.IsAttached, () =>
                {
                    _registry.SetPluginAttached(plugin.Id, !plugin.IsAttached);
                    Fill();
                    _status($"{plugin.Name} {(plugin.IsAttached ? "attached" : "detached")} for every compatible mode.");
                }, remove: null));
            return;
        }
        foreach (AxiomSkillDefinition skill in CapabilityPanelText.Order(_registry.Skills))
            _list.Children.Add(Card(skill.Name, skill.Description, CapabilityPanelText.SkillKind(skill), CapabilityPanelText.DescribeDelivery(skill), skill.IsAttached, () =>
            {
                _registry.SetSkillAttached(skill.Id, !skill.IsAttached);
                Fill();
                _status($"{skill.Name} {(skill.IsAttached ? "attached" : "detached")} for every model and mode.");
            }, skill.IsBuiltIn ? null : () =>
            {
                if (!_registry.RemoveCustomSkill(skill.Id))
                    return;
                Fill();
                _status($"Removed custom Skill: {skill.Name}.");
            }));
    }

    private Border Card(string title, string description, string metadata, string delivery, bool attached, Action toggle, Action? remove)
    {
        var toggleButton = new Button { Content = attached ? "Attached" : "Attach", MinWidth = 53, Height = 23, Padding = new Thickness(6, 0), FontSize = 10, BorderThickness = new Thickness(1), Theme = Look("QuietButton") };
        Paint(toggleButton, TemplatedControl.BorderBrushProperty, "BorderStrongBrush");
        if (attached)
            Paint(toggleButton, TemplatedControl.ForegroundProperty, "PrimaryAccentBrush");
        Avalonia.Automation.AutomationProperties.SetName(toggleButton, $"{(attached ? "Detach" : "Attach")} {title}");
        toggleButton.Click += (_, _) =>
        {
            try
            {
                toggle();
            }
            catch (Exception ex)
            {
                _status($"Could not update {title}: {ex.Message}");
            }
        };

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { toggleButton } };
        if (remove != null)
        {
            var removeButton = new Button { Content = "×", Width = 20, Height = 23, Margin = new Thickness(4, 0, 0, 0), Padding = new Thickness(0), FontSize = 10, BorderThickness = new Thickness(1), Theme = Look("QuietButton") };
            Paint(removeButton, TemplatedControl.BorderBrushProperty, "BorderStrongBrush");
            ToolTip.SetTip(removeButton, "Remove custom skill");
            Avalonia.Automation.AutomationProperties.SetName(removeButton, $"Remove {title}");
            removeButton.Click += (_, _) => remove();
            actions.Children.Add(removeButton);
        }

        var about = new TextBlock { Text = description, FontSize = 10.5, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        Paint(about, TextBlock.ForegroundProperty, "DarkSecondaryBrush");
        var copy = new StackPanel
        {
            Margin = new Thickness(0, 0, 6, 0),
            Children = { new TextBlock { Text = title, FontSize = 12, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis }, about },
        };
        var grid = new Grid { ColumnDefinitions = new("*,Auto"), Children = { copy, actions } };
        Grid.SetColumn(actions, 1);
        var card = new Border { Margin = new Thickness(0, 0, 0, 2), Padding = new Thickness(7, 5, 5, 5), CornerRadius = new CornerRadius(6), Background = Brushes.Transparent, Child = grid };
        if (attached)
            Paint(card, Border.BackgroundProperty, "SurfaceRaisedBrush");
        ToolTip.SetTip(card, CapabilityPanelText.Tooltip(title, description, metadata, delivery));
        return card;
    }

    private static void Paint(Control control, AvaloniaProperty property, string resource) => control[!property] = control.GetResourceObservable(resource).ToBinding();
    private static ControlTheme Look(string key) => (ControlTheme)Application.Current!.FindResource(key)!;
}
