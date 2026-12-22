using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Axiom.Core.Knowledge;

namespace Axiom.Desktop.Views;

/// <summary>The "Knowledge base" block of the Windows Workplace side panel: the summary, Manage, and a place to drop files.</summary>
internal sealed class KnowledgeSection : StackPanel
{
    public KnowledgeSection(ProjectKnowledge knowledge)
    {
        Spacing = 8;

        var manage = Link("Manage", "Manage the knowledge base");
        manage.Click += (_, _) => _ = KnowledgePanel.ShowAsync((Window)TopLevel.GetTopLevel(this)!, knowledge);
        DockPanel.SetDock(manage, Dock.Right);

        var summary = new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap, Classes = { "muted" } };

        var files = Link("files", "Add files");
        files.Click += (_, _) => _ = KnowledgePanel.PickFilesAsync(this, knowledge);
        var folder = Link("a folder", "Add folder");
        folder.Click += (_, _) => _ = KnowledgePanel.PickFolderAsync(this, knowledge);
        var drop = new Border
        {
            CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(12, 14), Background = Brushes.Transparent,
            Child = new StackPanel
            {
                Spacing = 5, HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = "Drop files or a folder here", FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Center },
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center, Children = { Hint("or add"), files, Hint("or"), folder } }
                }
            }
        };
        drop.Bind(Border.BorderBrushProperty, drop.GetResourceObservable("NotebookBorderBrush"));
        KnowledgePanel.AcceptDrops(drop, knowledge);

        Children.Add(new DockPanel { Children = { manage, new TextBlock { Text = "Knowledge base", FontSize = 12, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center } } });
        Children.Add(summary);
        Children.Add(drop);

        void Refresh() => summary.Text = knowledge.Summary;
        void OnChanged() => Dispatcher.UIThread.Post(Refresh);
        AttachedToVisualTree += (_, _) => { knowledge.Changed += OnChanged; Refresh(); };
        DetachedFromVisualTree += (_, _) => knowledge.Changed -= OnChanged;
    }

    private static TextBlock Hint(string text) => new() { Text = text, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Classes = { "muted" } };

    private static Button Link(string text, string name)
    {
        var button = new Button { Content = text, FontSize = 11, Padding = new Thickness(4, 0), Theme = (ControlTheme)Application.Current!.FindResource("QuietButton")! };
        AutomationProperties.SetName(button, name);
        return button;
    }
}
