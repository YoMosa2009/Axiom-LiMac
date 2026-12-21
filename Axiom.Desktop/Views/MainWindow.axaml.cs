using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Axiom.Core;
using Axiom.Core.Chat;
using Malx_AI;

namespace Axiom.Desktop.Views;

public sealed partial class MainWindow : Window
{
    private readonly AppSession _session;
    private readonly TranscriptView? _transcript;
    private CancellationTokenSource? _reply, _search;

    public MainWindow() : this(null!) { }

    public MainWindow(AppSession session)
    {
        InitializeComponent();
        _session = session;
        if (session == null) // The XAML previewer.
            return;

        if (MissingWebView() is { } missing)
            TranscriptHost.Content = new TextBlock { Text = missing, Margin = new Thickness(32), MaxWidth = 560, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        else
        {
            TranscriptHost.Content = _transcript = new TranscriptView();
            _transcript.LinkClicked += url => session.Platform.Links.Open(url);
            _transcript.CopyRequested += text => _ = Clipboard?.SetTextAsync(text);
        }

        Settings.Attach(session);
        Settings.Closed += () => ShowSettings(false);
        SettingsButton.Click += (_, _) => ShowSettings(true);
        NewChatButton.Click += (_, _) => { ShowPage(ChatTab); session.Chats.StartNew(); Input.Focus(); };
        ChatTab.Click += (_, _) => ShowPage(ChatTab);
        WorkplaceTab.Click += (_, _) => ShowPage(WorkplaceTab);
        PersonaTab.Click += (_, _) => ShowPage(PersonaTab);
        HideSidebarButton.Click += (_, _) => ToggleSidebar();
        ShowSidebarButton.Click += (_, _) => ToggleSidebar();
        ModelButton.Click += (_, _) => OpenModelMenu();
        EffortButton.Click += (_, _) => OpenEffortMenu();
        SendButton.Click += (_, _) => _ = SendAsync();
        StopButton.Click += (_, _) => _reply?.Cancel();
        Input.TextChanged += (_, _) => UpdateComposer();
        // Tunnelling, so that Enter sends before the text box turns it into a new line.
        Input.AddHandler(KeyDownEvent, OnInputKeyDown, RoutingStrategies.Tunnel);
        SearchBox.TextChanged += (_, _) => _ = FillChatListAsync();
        ClearSearchButton.Click += (_, _) => SearchBox.Text = string.Empty;
        KeyDown += OnWindowKeyDown;

        session.Chats.Changed += OnChatsChanged;
        session.ModelChanged += UpdateComposer;
        EffortPreferenceStore.Changed += _ => Dispatcher.UIThread.Post(UpdateComposer);
        Closing += (_, _) => _reply?.Cancel();

        SetSidebar(visible: session.Settings.Get(SettingsStore.SidebarHiddenSetting) != "true");
        session.Chats.OpenLatest();
        OnChatsChanged();
        UpdateComposer();
        Opened += (_, _) => Input.Focus();
        FitToScreen();
        _ = session.LoadKeysAsync();
    }

    internal AppSession Session => _session;
    internal bool IsReplying => _reply != null;
    internal void StopReply() => _reply?.Cancel();
    internal TranscriptView? Transcript => _transcript;

    /// <summary>The Windows size, or less when the screen is smaller.</summary>
    private void FitToScreen()
    {
        if (Screens.Primary is not { } screen)
            return;
        Width = Math.Min(Width, screen.WorkingArea.Width / screen.Scaling);
        Height = Math.Min(Height, screen.WorkingArea.Height / screen.Scaling);
        MinWidth = Math.Min(MinWidth, Width);
        MinHeight = Math.Min(MinHeight, Height);
    }

    /// <summary>Linux has no web view of its own; without WebKit the app says which package to install.</summary>
    private static string? MissingWebView()
    {
        if (!OperatingSystem.IsLinux())
            return null;
        // Never freed: GTK and WebKit cannot be unloaded safely, and the web view needs them next.
        if (new[] { "libWPEWebKit-2.0.so.1", "libwebkit2gtk-4.1.so.0" }.Any(library => NativeLibrary.TryLoad(library, out _)))
            return null;
        return "Axiom shows chats with WebKit, which is not installed on this computer. Install the package libwebkit2gtk-4.1-0 (Debian, Ubuntu), webkit2gtk4.1 (Fedora) or webkit2gtk-4.1 (Arch), then start Axiom again.";
    }

    // ── Pages ──────────────────────────────────────────────────────────────

    private void ShowPage(Button tab)
    {
        foreach (Button other in new[] { ChatTab, WorkplaceTab, PersonaTab })
            other.Classes.Set("active", other == tab);
        ChatPage.IsVisible = tab == ChatTab;
        NotPortedPage.IsVisible = tab != ChatTab;
        NotPortedTitle.Text = tab == WorkplaceTab ? "Workplace" : "Persona Memory";
        ShowSettings(false);
    }

    internal void ShowSettings(bool show)
    {
        Settings.IsVisible = show;
        // On Linux the web view can be a native window that would cover the settings.
        TranscriptHost.IsVisible = !show;
        if (show)
            Settings.Load();
    }

    private void ToggleSidebar()
    {
        bool show = !Sidebar.IsVisible;
        SetSidebar(show);
        _session.Settings.Set(SettingsStore.SidebarHiddenSetting, show ? "false" : "true");
    }

    private void SetSidebar(bool visible)
    {
        Sidebar.IsVisible = visible;
        ShowSidebarButton.IsVisible = !visible;
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        KeyModifiers command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.Key == Key.B && e.KeyModifiers == command)
        {
            ToggleSidebar();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && Settings.IsVisible)
        {
            ShowSettings(false);
            e.Handled = true;
        }
    }

    // ── Chats ──────────────────────────────────────────────────────────────

    private ChatSession? _shownChat;

    private void OnChatsChanged()
    {
        ChatSession chat = _session.Chats.Current;
        if (_shownChat != chat)
        {
            _reply?.Cancel();
            _shownChat = chat;
            _transcript?.Show(chat);
            ShowNotice(null);
        }
        Greeting.IsVisible = chat.Messages.Count == 0 && _transcript != null;
        // Hidden rather than covered: a native web view would be drawn over the greeting.
        if (_transcript != null)
            _transcript.IsVisible = chat.Messages.Count > 0;
        _ = FillChatListAsync();
    }

    private async Task FillChatListAsync()
    {
        _search?.Cancel();
        CancellationToken token = (_search = new CancellationTokenSource()).Token;
        string query = SearchBox.Text?.Trim() ?? string.Empty;
        ClearSearchButton.IsVisible = query.Length > 0;
        IReadOnlyList<(string Group, ChatIndexEntry Entry)> chats = _session.Chats.List(DateTime.Now);
        if (query.Length > 0)
        {
            try
            {
                await Task.Delay(150, token);
                List<ChatSearchResult> found = await _session.Chats.SearchAsync(query, token);
                chats = found.Select(result => (string.Empty, chats.FirstOrDefault(chat => chat.Entry.Id == result.ChatId).Entry)).Where(chat => chat.Entry != null).ToList();
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (token.IsCancellationRequested)
                return;
        }

        ChatList.Children.Clear();
        if (query.Length > 0)
            ChatList.Children.Add(GroupHeader(chats.Count == 0 ? "No chats found" : chats.Count == 1 ? "1 chat found" : $"{chats.Count} chats found"));
        string group = string.Empty;
        foreach ((string label, ChatIndexEntry entry) in chats)
        {
            if (label != group)
                ChatList.Children.Add(GroupHeader(group = label));
            ChatList.Children.Add(ChatRow(entry));
        }
    }

    private static TextBlock GroupHeader(string text) =>
        new() { Text = text, Classes = { "muted" }, FontSize = 11, FontWeight = FontWeight.SemiBold, Margin = new Thickness(12, 12, 0, 4) };

    private Button ChatRow(ChatIndexEntry entry)
    {
        var more = new Button { Classes = { "more" }, Theme = Quiet, Content = new Avalonia.Controls.Shapes.Path { Classes = { "icon" }, Height = 3, StrokeThickness = 2, Data = (Geometry)this.FindResource("MoreIcon")! } };
        ToolTip.SetTip(more, "More actions");
        Avalonia.Automation.AutomationProperties.SetName(more, "More actions");
        DockPanel.SetDock(more, Dock.Right);
        var row = new Button
        {
            Classes = { "row", "chat" },
            Theme = Quiet,
            Content = new DockPanel { Children = { more, new TextBlock { Text = entry.Name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center } } },
        };
        row.Classes.Set("active", entry.Id == _session.Chats.Current.Id);
        row.Click += (_, _) => { ShowPage(ChatTab); if (entry.Id != _session.Chats.Current.Id) _session.Chats.Open(entry.Id); };
        more.Click += (_, e) =>
        {
            e.Handled = true;
            OpenMenu(more, PlacementMode.BottomEdgeAlignedLeft,
                ("Rename", false, () => _ = RenameAsync(entry)),
                (entry.IsPinned ? "Unpin" : "Pin", false, () => _session.Chats.SetPinned(entry.Id, !entry.IsPinned)),
                ("Delete", false, () => _ = DeleteAsync(entry)));
        };
        return row;
    }

    private ControlTheme Quiet => (ControlTheme)this.FindResource("QuietButton")!;

    private async Task RenameAsync(ChatIndexEntry entry)
    {
        if (await PromptWindow.AskTextAsync(this, "Rename chat", entry.Name, "Rename") is { } name)
            _session.Chats.Rename(entry.Id, name);
    }

    private async Task DeleteAsync(ChatIndexEntry entry)
    {
        if (await PromptWindow.ConfirmAsync(this, "Delete chat", $"Delete \"{entry.Name}\"? This cannot be undone.", "Delete"))
            _session.Chats.Delete(entry.Id);
    }

    // ── Composer ───────────────────────────────────────────────────────────

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Return) || e.KeyModifiers != KeyModifiers.None)
            return;
        e.Handled = true;
        _ = SendAsync();
    }

    private void UpdateComposer()
    {
        ModelLabel.Text = HeaderModel.Text = _session.ModelLabel;
        EffortLabel.Text = EffortName(EffortPreferenceStore.Current);
        SendButton.IsVisible = _reply == null;
        StopButton.IsVisible = _reply != null;
        SendButton.IsEnabled = !string.IsNullOrWhiteSpace(Input.Text);
        GreetingHint.Text = _session.Cloud.HasCredentialForModel(_session.Engine.ModelId)
            ? "Ask a question to start."
            : "Add an OpenRouter key or your own server in Settings to start.";
    }

    private static string EffortName(EffortLevel level) => level == EffortLevel.ExtraHigh ? "Extra high" : level.ToString();

    private void OpenModelMenu() => OpenMenu(ModelButton, PlacementMode.TopEdgeAlignedRight,
        _session.Models.Select(model => (model.Label, model.Id == _session.Engine.ModelId, (Action)(() => _session.SelectModel(model.Id)))).ToArray());

    private void OpenEffortMenu() => OpenMenu(EffortButton, PlacementMode.TopEdgeAlignedRight,
        Enum.GetValues<EffortLevel>().Select(level => (EffortName(level), level == EffortPreferenceStore.Current, (Action)(() => EffortPreferenceStore.Set(level)))).ToArray());

    private static void OpenMenu(Control target, PlacementMode placement, params (string Text, bool Selected, Action Run)[] items)
    {
        var menu = new MenuFlyout { Placement = placement };
        foreach ((string text, bool selected, Action run) in items)
        {
            var item = new MenuItem { Header = text, ToggleType = selected ? MenuItemToggleType.Radio : MenuItemToggleType.None, IsChecked = selected };
            item.Click += (_, _) => run();
            menu.Items.Add(item);
        }
        menu.ShowAt(target);
    }

    private void ShowNotice(string? text)
    {
        NoticeText.Text = text;
        Notice.IsVisible = !string.IsNullOrWhiteSpace(text);
    }

    internal async Task SendAsync()
    {
        string text = Input.Text?.Trim() ?? string.Empty;
        if (text.Length == 0 || _reply != null)
            return;
        if (!_session.Cloud.HasCredentialForModel(_session.Engine.ModelId))
        {
            ShowNotice("Add an OpenRouter key or your own server in Settings to start chatting.");
            return;
        }

        ShowNotice(null);
        Input.Text = string.Empty;
        ChatSession chat = _session.Chats.Current;
        _session.Chats.AddUserMessage(text);
        var reply = _reply = new CancellationTokenSource();
        UpdateComposer();
        try
        {
            await _session.Engine.SendAsync(chat.Messages, reply.Token);
        }
        catch (Exception ex)
        {
            // The message stays in the chat, as on Windows; the notice says why there is no answer.
            if (chat == _session.Chats.Current)
                ShowNotice(ex.Message);
            _ = BackendLogService.LogErrorAsync("MainWindow.Send", ex);
        }
        finally
        {
            _reply = null;
            reply.Dispose();
            _session.Chats.Save(chat);
            UpdateComposer();
        }
    }
}
