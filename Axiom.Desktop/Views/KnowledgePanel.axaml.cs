using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Axiom.Core.Knowledge;
using Malx_AI;

namespace Axiom.Desktop.Views;

/// <summary>The files of a project's knowledge base: add, drop, remove. <see cref="ShowAsync"/> opens it in its own window.</summary>
internal sealed partial class KnowledgePanel : UserControl
{
    private readonly ProjectKnowledge _knowledge;

    public KnowledgePanel(ProjectKnowledge knowledge)
    {
        _knowledge = knowledge;
        InitializeComponent();
        FilesButton.Click += (_, _) => _ = PickFilesAsync(this, _knowledge);
        FolderButton.Click += (_, _) => _ = PickFolderAsync(this, _knowledge);
        AcceptDrops(DropArea, _knowledge);
        AttachedToVisualTree += (_, _) =>
        {
            _knowledge.Changed += OnChanged;
            _knowledge.Notice += OnNotice;
            Refresh();
            _ = _knowledge.RefreshAsync();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _knowledge.Changed -= OnChanged;
            _knowledge.Notice -= OnNotice;
        };
    }

    public static Task ShowAsync(Window owner, ProjectKnowledge knowledge)
    {
        var window = new Window
        {
            Title = "Project Knowledge Base", Width = 720, Height = 520, MinWidth = 520, MinHeight = 360, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = new KnowledgePanel(knowledge)
        };
        window.KeyDown += (_, e) => { if (e.Key == Key.Escape) window.Close(); };
        return window.ShowDialog(owner);
    }

    internal static void AcceptDrops(Control target, ProjectKnowledge knowledge)
    {
        DragDrop.SetAllowDrop(target, true);
        DragDrop.AddDragOverHandler(target, (_, e) =>
        {
            e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        });
        DragDrop.AddDropHandler(target, (_, e) =>
        {
            e.Handled = true;
            List<string> paths = (e.DataTransfer.TryGetFiles() ?? []).Select(item => item.TryGetLocalPath()).OfType<string>().ToList();
            if (paths.Count > 0)
                _ = knowledge.AddAsync(paths);
        });
    }

    internal static async Task PickFilesAsync(Control from, ProjectKnowledge knowledge)
    {
        var picked = await TopLevel.GetTopLevel(from)!.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Add files to the knowledge base", AllowMultiple = true });
        if (picked.Count > 0)
            await knowledge.AddAsync(picked.Select(file => file.TryGetLocalPath()).OfType<string>());
    }

    internal static async Task PickFolderAsync(Control from, ProjectKnowledge knowledge)
    {
        var picked = await TopLevel.GetTopLevel(from)!.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Add a folder to the knowledge base" });
        if (picked.FirstOrDefault()?.TryGetLocalPath() is { } folder)
            await knowledge.AddAsync([folder]);
    }

    private void OnChanged() => Dispatcher.UIThread.Post(Refresh);

    private void OnNotice(string role, string text) => Dispatcher.UIThread.Post(() =>
    {
        NoticeText.Text = text;
        NoticeText.IsVisible = true;
    });

    private void Refresh()
    {
        SummaryText.Text = _knowledge.Documents.Count == 0
            ? "Files added here stay with this Workplace project until you remove them."
            : _knowledge.Summary + (Axiom.Core.Local.VulkanLibraries.ProcessorCanRunModels
                ? " • retrieval uses hybrid lexical + local semantic ranking."
                : " • retrieval ranks by keywords: semantic ranking needs a processor with AVX.");
        Rows.Children.Clear();
        foreach (WorkplaceDocumentDto document in _knowledge.Documents)
            Rows.Children.Add(Row(document));
        EmptyText.IsVisible = Rows.Children.Count == 0;
    }

    private Control Row(WorkplaceDocumentDto document)
    {
        var remove = new Button { Content = "×", Width = 24, Height = 24, Padding = default, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top, Theme = (ControlTheme)Application.Current!.FindResource("SubtleButton")! };
        ToolTip.SetTip(remove, "Remove this file from the project");
        AutomationProperties.SetName(remove, $"Remove {document.Name} from the project");
        remove.Click += (_, _) => _ = _knowledge.RemoveAsync(document);

        var type = new Border
        {
            Width = 34, Height = 34, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            Child = new TextBlock { Text = document.Type, FontSize = 8, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(3, 0), HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center }
        };
        Themed(type, "NotebookBackgroundBrush");

        var words = new StackPanel { Margin = new Thickness(8, 0), Spacing = 2 };
        words.Children.Add(new TextBlock { Text = document.Name, FontSize = 12, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        words.Children.Add(Small(document.RelativePath));
        words.Children.Add(Small(document.Info));

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("42,*,28"), Children = { type, words, remove } };
        Grid.SetColumn(words, 1);
        Grid.SetColumn(remove, 2);
        var card = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(10), Margin = new Thickness(0, 0, 0, 8), Child = grid };
        Themed(card, "NotebookSurfaceBrush");
        return card;
    }

    private static TextBlock Small(string text) => new() { Text = text, FontSize = 10, TextTrimming = TextTrimming.CharacterEllipsis, Classes = { "muted" } };

    private static void Themed(Border border, string background)
    {
        border.Bind(Border.BackgroundProperty, border.GetResourceObservable(background));
        border.Bind(Border.BorderBrushProperty, border.GetResourceObservable("NotebookBorderBrush"));
    }
}
