using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Axiom.Core.Workplace;
using Malx_AI;

namespace Axiom.Desktop.Views;

/// <summary>The Workplace page and its list of sessions, grouped by project folder.</summary>
public sealed partial class MainWindow
{
    private WorkplacePage? _workplace;
    private bool _hideEmptyProjects;

    internal WorkplacePage? Workplace => _workplace;
    private bool InWorkplace => _workplace is { IsVisible: true };

    /// <summary>Made on the first visit: its web view and saved sessions cost memory that Chat alone does not need.</summary>
    private void OpenWorkplace()
    {
        if (_workplace != null)
            return;
        _workplace = new WorkplacePage();
        WorkplaceHost.Content = _workplace;
        _workplace.Attach(_session, MissingWebView());
        _workplace.StatusShown += ShowStatus;
        _workplace.SettingsRequested += () => ShowSettings(true);
        _workplace.SidebarRequested += ToggleSidebar;
        _workplace.CreateSkillRequested += () => _ = CreateSkillAsync();
        _workplace.RenameRequested += () => _ = RenameSessionAsync(_workplace.Workspace.Sessions.Current);
        _workplace.ShortcutPressed += key => RunShortcut(KeyboardShortcutCatalog.Resolve(key, ctrl: true, shift: false, alt: false));
        _workplace.AttentionNeeded += text =>
        {
            if (_session.Settings.Get(NotificationSetting) != "false")
                Notify("Axiom Workplace", text);
        };
        _workplace.ShowSidebarToggle(!Sidebar.IsVisible);
        _workplace.Workspace.Sessions.Changed += FillWorkplaceList;
        _workplace.Workspace.Changed += ShowTitle;
    }

    /// <summary>The sidebar belongs to the page that is open.</summary>
    private void ShowSidebarFor(bool workplace)
    {
        ChatScroll.IsVisible = !workplace;
        WorkplaceScroll.IsVisible = workplace;
        NewChatText.Text = workplace ? "New workplace" : "New chat";
        ToolTip.SetTip(NewChatButton, workplace ? "Start a new workplace" : "Start a new chat");
        SearchBox.PlaceholderText = workplace ? "Search workplaces" : "Search chats";
        AutomationProperties.SetName(SearchBox, SearchBox.PlaceholderText);
        SearchBox.Text = string.Empty;
        if (workplace)
            FillWorkplaceList();
    }

    private void NewWorkplace(string folder = "")
    {
        if (!_workplace!.Workspace.StartNew(folder))
        {
            ShowStatus("Stop the running task before starting a new session.");
            return;
        }
        _workplace.Workspace.Sessions.AddFolder(folder);
        _workplace.FocusInput();
    }

    private void FillWorkplaceList()
    {
        if (_workplace == null)
            return;
        WorkplaceSessions sessions = _workplace.Workspace.Sessions;
        string query = SearchBox.Text?.Trim() ?? string.Empty;
        ClearSearchButton.IsVisible = query.Length > 0;
        List<WorkplaceChatStateEntry> shown = sessions.List().Where(entry => entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        WorkplaceList.Children.Clear();

        Button filter = SmallButton("M1,2 H13 M3,6 H11 M5,10 H9", "Toggle filter: hide projects with no conversations", () =>
        {
            _hideEmptyProjects = !_hideEmptyProjects;
            FillWorkplaceList();
            ShowStatus(_hideEmptyProjects ? "Hiding empty project folders." : "Showing all project folders.");
        });
        filter.Opacity = _hideEmptyProjects ? 1 : 0.65;
        WorkplaceList.Children.Add(ListHeader(query.Length == 0 ? "Projects" : shown.Count == 0 ? "No matching" : $"Projects ({shown.Count})", filter,
            SmallButton("M1,2 V11 H14 V3.5 H7 L5.5,2 Z M7.5,5.2 V9.2 M5.5,7.2 H9.5", "Add project folder", () => _ = AddProjectFolderAsync())));
        foreach (string folder in sessions.Folders())
        {
            List<WorkplaceChatStateEntry> inFolder = shown.Where(entry => WorkplaceSessions.PathNames.Equals(entry.ProjectFolderPath, folder)).ToList();
            if (inFolder.Count == 0 && (_hideEmptyProjects || query.Length > 0))
                continue;
            WorkplaceList.Children.Add(FolderRow(folder));
            if (inFolder.Count == 0)
                WorkplaceList.Children.Add(new TextBlock { Text = "No conversations yet", Classes = { "muted" }, FontSize = 11, Margin = new Thickness(32, 4, 8, 4) });
            foreach (WorkplaceChatStateEntry entry in inFolder)
                WorkplaceList.Children.Add(SessionRow(entry, indent: 32));
        }

        WorkplaceList.Children.Add(ListHeader("Conversations", SmallButton("M7,1 V13 M1,7 H13", "New conversation", () => NewWorkplace())));
        foreach (WorkplaceChatStateEntry entry in shown.Where(entry => string.IsNullOrWhiteSpace(entry.ProjectFolderPath)))
            WorkplaceList.Children.Add(SessionRow(entry, indent: 12));
    }

    private static DockPanel ListHeader(string text, params Button[] buttons)
    {
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        tools.Children.AddRange(buttons);
        DockPanel.SetDock(tools, Dock.Right);
        return new DockPanel
        {
            Margin = new Thickness(12, 8, 0, 3),
            Children = { tools, new TextBlock { Text = text, Classes = { "muted" }, FontSize = 11, FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center } },
        };
    }

    private Button SmallButton(string icon, string tip, Action run)
    {
        var button = new Button { Theme = Quiet, Width = 24, Height = 24, Padding = new Thickness(0), CornerRadius = new CornerRadius(6), Content = new Avalonia.Controls.Shapes.Path { Classes = { "icon" }, Width = 11, Height = 11, Data = Geometry.Parse(icon) } };
        ToolTip.SetTip(button, tip);
        AutomationProperties.SetName(button, tip);
        button.Click += (_, e) => { e.Handled = true; run(); };
        return button;
    }

    private DockPanel FolderRow(string folder)
    {
        string name = WorkplaceSessionTitleGenerator.ShortProjectLabel(folder);
        Button more = null!;
        more = SmallButton("M1,1.5 H1.2 M6,1.5 H6.2 M11,1.5 H11.2", "Project options", () => OpenMenu(more, PlacementMode.BottomEdgeAlignedLeft,
            ("New session in project", false, () => NewWorkplace(folder)),
            ("Remove project folder", false, () => _workplace!.Workspace.Sessions.RemoveFolder(folder))));
        if (more.Content is Avalonia.Controls.Shapes.Path dots)
            (dots.Width, dots.Height, dots.StrokeThickness, dots.Stretch) = (13, 3, 2, Stretch.None);
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Children = { more, SmallButton("M7,1 V13 M1,7 H13", $"New session in {name}", () => NewWorkplace(folder)) } };
        DockPanel.SetDock(tools, Dock.Right);
        var icon = new Avalonia.Controls.Shapes.Path { Classes = { "icon" }, Width = 13, Height = 10, Margin = new Thickness(0, 0, 8, 0), Data = Geometry.Parse("M1,2 L1,11 L14,11 L14,3.5 L7,3.5 L5.5,2 Z") };
        icon[!Avalonia.Controls.Shapes.Shape.StrokeProperty] = this.GetResourceObservable("PrimaryAccentBrush").ToBinding();
        var row = new DockPanel
        {
            Height = 28, Margin = new Thickness(12, 2, 0, 0), Background = Brushes.Transparent,
            Children =
            {
                tools,
                icon,
                new TextBlock { Text = name, FontSize = 12, FontWeight = FontWeight.Medium, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center },
            },
        };
        ToolTip.SetTip(row, folder);
        return row;
    }

    private Button SessionRow(WorkplaceChatStateEntry entry, double indent)
    {
        AgentWorkspace workspace = _workplace!.Workspace;
        var more = new Button { Classes = { "more" }, Theme = Quiet, Content = new Avalonia.Controls.Shapes.Path { Classes = { "icon" }, Height = 3, StrokeThickness = 2, Stretch = Stretch.None, Data = (Geometry)this.FindResource("MoreIcon")! } };
        ToolTip.SetTip(more, "More: rename or delete");
        AutomationProperties.SetName(more, "More options for " + entry.Name);
        var age = new TextBlock { Text = SidebarHistoryGroups.FormatRelativeAge(entry.UpdatedAt, DateTime.Now), Classes = { "muted" }, FontSize = 10, Margin = new Thickness(8, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(more, Dock.Right);
        DockPanel.SetDock(age, Dock.Right);
        var content = new DockPanel { Children = { more, age, new TextBlock { Text = entry.Name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center } } };
        bool active = entry.Id == workspace.Sessions.Current.Id;
        var row = new Button
        {
            Classes = { "row", "chat" }, Theme = Quiet, Height = 30, FontSize = 12, Padding = new Thickness(indent, 0, 4, 0),
            Content = active ? WithRail(content, indent) : content,
        };
        ToolTip.SetTip(row, entry.Name);
        AutomationProperties.SetName(row, entry.Name);
        row.Classes.Set("active", active);
        row.Click += (_, _) =>
        {
            if (entry.Id != workspace.Sessions.Current.Id && !workspace.Open(entry.Id))
                ShowStatus("Stop the running task before opening another session.");
        };
        void OpenRowMenu(Control target, PlacementMode placement) => OpenSidebarMenu(target, placement,
            ("Rename", RenameIcon, () => _ = RenameSessionAsync(entry)),
            ("Assign project folder…", FolderIcon, () => _ = AssignFolderAsync(entry)),
            ("Delete", DeleteIcon, () => _ = DeleteSessionAsync(entry)));
        more.Click += (_, e) => { e.Handled = true; OpenRowMenu(more, PlacementMode.BottomEdgeAlignedLeft); };
        row.ContextRequested += (_, e) => { e.Handled = true; OpenRowMenu(row, PlacementMode.Pointer); };
        return row;
    }

    private async Task AddProjectFolderAsync()
    {
        if (await WorkplacePage.PickFolderAsync(this, "Select a project folder to add") is not { } folder)
            return;
        _workplace!.Workspace.Sessions.AddFolder(folder);
        ShowStatus($"Added project {WorkplaceSessionTitleGenerator.ShortProjectLabel(folder)}");
    }

    private async Task RenameSessionAsync(WorkplaceChatStateEntry entry)
    {
        if (await AskChatNameAsync(entry.Name) is { } name)
            _workplace!.Workspace.Rename(entry.Id, name);
    }

    private async Task AssignFolderAsync(WorkplaceChatStateEntry entry)
    {
        AgentWorkspace workspace = _workplace!.Workspace;
        bool open = entry.Id == workspace.Sessions.Current.Id;
        if (open && workspace.IsRunning)
            ShowStatus("Stop the running task before changing its project folder.");
        else if (await WorkplacePage.PickFolderAsync(this, "Assign a strict project folder to this session") is { } folder)
        {
            if (open)
                _workplace.SetProject(folder);
            else
                workspace.Sessions.AssignFolder(entry.Id, folder);
        }
    }

    private async Task DeleteSessionAsync(WorkplaceChatStateEntry entry)
    {
        if (!await PromptWindow.ConfirmAsync(this, "Delete session", $"Delete \"{entry.Name}\"? This cannot be undone.", "Delete"))
            return;
        ShowStatus(_workplace!.Workspace.Delete(entry.Id) ? $"Deleted {entry.Name}" : "Stop the running task before deleting this session.");
    }
}
