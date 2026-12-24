using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Axiom.Core;
using Axiom.Core.Chat;
using Axiom.Core.Updates;
using Malx_AI;

namespace Axiom.Desktop.Views;

public sealed partial class MainWindow : Window
{
    private readonly AppSession _session;
    private readonly TranscriptView? _transcript;
    private CancellationTokenSource? _reply, _search;
    private readonly UpdateController _updates = null!;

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
            _transcript.CopyRequested += text => _ = CopyAsync(text);
            _transcript.AttachRequested += AttachQuote;
            _transcript.ActionRequested += (action, message) => _ = RunMessageActionAsync(action, message);
            _transcript.ShortcutPressed += key => RunShortcut(KeyboardShortcutCatalog.Resolve(key, ctrl: true, shift: false, alt: false));
        }

        _updates = Updates.Create(CloseForUpdateAsync);
        _updates.Changed += ShowUpdate;
        UpdateAction.Click += (_, _) => RunUpdateAction();
        UpdateClose.Click += (_, _) => _updates.Dismiss();
        Settings.Attach(session, _updates);
        Settings.Closed += () => ShowSettings(false);
        SettingsButton.Click += (_, _) => ShowSettings(true);
        InitializeLocalModels();
        Persona.Attach();
        InitializeFirstRunGuide();
        NewChatButton.Click += (_, _) => { if (InWorkplace) NewWorkplace(); else NewChat(); };
        ChatTab.Click += (_, _) => ShowPage(ChatTab);
        WorkplaceTab.Click += (_, _) => ShowPage(WorkplaceTab);
        PersonaTab.Click += (_, _) => ShowPage(PersonaTab);
        HideSidebarButton.Click += (_, _) => ToggleSidebar();
        ShowSidebarButton.Click += (_, _) => ToggleSidebar();
        ModelButton.Click += (_, _) => OpenModelMenu();
        EffortButton.Click += (_, _) => EffortMenu.Open(EffortButton);
        SendButton.Click += (_, _) => _ = SendAsync();
        StopButton.Click += (_, _) => StopReply();
        WebButton.IsCheckedChanged += (_, _) => SetWebSearch(WebButton.IsChecked == true);
        session.Engine.Activity += label => Dispatcher.UIThread.Post(() => ShowActivity(label));
        session.Engine.Notice += text => Dispatcher.UIThread.Post(() => ShowNotice(text));
        session.Engine.ConfirmWrite = question => Dispatcher.UIThread.InvokeAsync(() => PromptWindow.AllowAsync(this, "Allow this action?", question));
        _activityTimer.Tick += (_, _) => UpdateActivity();
        void ShowCompacting(bool active) => Dispatcher.UIThread.Post(() => CompactionStatus.IsVisible = active);
        session.Engine.Compacting += ShowCompacting;
        session.Local.Compacting += ShowCompacting;
        _speedTimer.Tick += (_, _) => UpdateSpeed();
        session.Engine.Speed.LiveChanged += () => Dispatcher.UIThread.Post(UpdateSpeed);
        RemoveQuoteButton.Click += (_, _) => AttachQuote(null);
        BranchBox.SelectionChanged += (_, _) => OpenSelectedBranch();
        AttachButton.Click += (_, _) => _ = PickFilesAsync();
        Input.PastingFromClipboard += OnPaste;
        DragDrop.SetAllowDrop(Composer, true);
        DragDrop.AddDragOverHandler(Composer, (_, e) => e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None);
        DragDrop.AddDropHandler(Composer, (_, e) => _ = AttachFilesAsync(LocalPaths(e.DataTransfer.TryGetFiles())));
        Input.TextChanged += (_, _) => UpdateComposer();
        // Tunnelling, so that Enter sends before the text box turns it into a new line.
        Input.AddHandler(KeyDownEvent, OnInputKeyDown, RoutingStrategies.Tunnel);
        SearchBox.TextChanged += (_, _) => { if (InWorkplace) FillWorkplaceList(); else _ = FillChatListAsync(); };
        ClearSearchButton.Click += (_, _) => SearchBox.Text = string.Empty;
        // Tunnelling, so that the text boxes do not take the shortcuts first.
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);

        SetUpCanvas();
        SetUpVoice();
        SetUpCapabilities();
        SetUpMentions();
        session.Chats.Changed += OnChatsChanged;
        session.ModelChanged += UpdateComposer;
        session.ModelChanged += UpdateContextMeter;
        // Beside an open Canvas the chat can get narrow: the title gives way first, and the buttons keep only their icons.
        ChatHeader.SizeChanged += (_, e) => HeaderTitle.MaxWidth = Math.Clamp(e.NewSize.Width - 340, 60, 420);
        Composer.SizeChanged += (_, e) => SkillsWord.IsVisible = PluginsWord.IsVisible = WebWord.IsVisible = e.NewSize.Width >= 540;
        SizeChanged += (_, e) =>
        {
            Sidebar.Width = e.NewSize.Width < CompactWidth ? 256 : e.NewSize.Width >= WideWidth ? 276 : 268;
            ChatHeader.Margin = e.NewSize.Width < CompactWidth ? new Thickness(20, 10, 12, 2) : new Thickness(28, 14, 12, 4);
            Settings.SetCompact(e.NewSize.Width < CompactWidth);
        };
        EffortPreferenceStore.Changed += _ => Dispatcher.UIThread.Post(UpdateComposer);
        Closing += OnClosing;

        SetSidebar(visible: session.Settings.Get(SettingsStore.SidebarHiddenSetting) != "true");
        session.Chats.OpenLatest();
        OnChatsChanged();
        UpdateComposer();
        OnceOpened(() =>
        {
            Input.Focus();
            // After the first picture is drawn: only then has this version shown that it works.
            Dispatcher.UIThread.Post(StartUpdates, DispatcherPriority.Background);
        });
        FitToScreen();
        AttachAccount();
        _keysLoaded = session.LoadKeysAsync();
        _ = session.LoadConnectorsAsync();
        Settings.General.Attach(this);
        _ = LoadBackgroundAsync();
    }

    private const double CompactWidth = 1280, WideWidth = 1700;

    internal AppSession Session => _session;
    internal bool IsReplying => _reply != null;
    internal void StopReply() => _reply?.Cancel();
    internal TranscriptView? Transcript => _transcript;

    private bool _closed;

    /// <summary>A running task ends, with its commands, before the window goes.</summary>
    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (!_closed && HidesInstead(e.CloseReason))
        {
            e.Cancel = true;
            return;
        }
        _reply?.Cancel();
        if (_workplace == null || _closed)
            return;
        e.Cancel = true;
        await _workplace.Workspace.CloseAsync();
        _closed = true;
        Close();
    }

    /// <summary>The Windows size, or less when the screen is smaller.</summary>
    private void FitToScreen()
    {
        // Some X servers name no primary screen.
        if ((Screens.Primary ?? Screens.All.FirstOrDefault()) is not { } screen)
            return;
        // As the Windows app: 94 % of the screen at most. The title bar comes on top of the height here, hence the 56.
        double width = Math.Min(Width, screen.WorkingArea.Width / screen.Scaling * 0.94);
        double free = screen.WorkingArea.Height / screen.Scaling;
        double height = Math.Min(Height, Math.Min(free * 0.94, free - 56));
        // The smallest size first: it would push a smaller size back up.
        MinWidth = Math.Min(MinWidth, width);
        MinHeight = Math.Min(MinHeight, height);
        Width = width;
        Height = height;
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

    // ── Updates ────────────────────────────────────────────────────────────

    internal UpdateController AppUpdates => _updates;

    private void StartUpdates()
    {
        if (_updates.FinishLastUpdate() is { } outcome)
            ShowStatus(outcome.Installed ? $"Axiom {outcome.Version} was installed successfully." : $"Axiom {outcome.Version} could not be installed. You still have version {_updates.VersionText}, and nothing was lost.");
        _ = CheckForUpdateAsync();
    }

    private async Task CheckForUpdateAsync()
    {
        await _updates.CheckAsync();
        if (_updates.IsBannerOpen)
            Notify(_updates.Title, "Open Axiom to download and install the update.");
    }

    private void ShowUpdate()
    {
        bool opens = _updates.IsBannerOpen && !UpdateBanner.IsVisible;
        UpdateBanner.IsVisible = _updates.IsBannerOpen;
        if (opens)
            Motion.Appear(UpdateBanner, fromY: -24, milliseconds: 340);
        UpdateTitle.Text = _updates.Title;
        UpdateDetail.Text = _updates.Detail;
        UpdateAction.Content = _updates.Action;
        UpdateAction.IsEnabled = UpdateClose.IsEnabled = !_updates.IsBusy;
    }

    internal void RunUpdateAction()
    {
        if (_updates.OpenPage is { } page)
            _session.Platform.Links.Open(page);
        else
            _ = _updates.InstallAsync();
    }

    /// <summary>Ends a running reply, saves the chat and closes the app, so that the new version can take its place.</summary>
    private async Task CloseForUpdateAsync()
    {
        // Whatever hangs, the updater must not wait for ever, as on Windows.
        new Thread(() =>
        {
            Thread.Sleep(TimeSpan.FromSeconds(30));
            NativeDecodeForensics.MarkCleanShutdown();
            Environment.Exit(0);
        }) { IsBackground = true, Name = "Axiom update shutdown watchdog" }.Start();
        _reply?.Cancel();
        for (int i = 0; i < 100 && _reply != null; i++)
            await Task.Delay(50);
        _session.Chats.Save(_session.Chats.Current);
        if (_workplace != null)
            await _workplace.Workspace.CloseAsync();
        _closed = true;
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }

    // ── Pages ──────────────────────────────────────────────────────────────

    private void ShowPage(Button tab)
    {
        bool changed = !tab.Classes.Contains("active");
        foreach (Button other in new[] { ChatTab, WorkplaceTab, PersonaTab })
            other.Classes.Set("active", other == tab);
        ChatPage.IsVisible = tab == ChatTab;
        Persona.IsVisible = tab == PersonaTab;
        bool wasInWorkplace = InWorkplace;
        if (tab == WorkplaceTab)
            OpenWorkplace();
        WorkplaceHost.IsVisible = tab == WorkplaceTab;
        if (_workplace != null)
            _workplace.IsVisible = tab == WorkplaceTab;
        if (changed)
            Motion.Appear(tab == ChatTab ? ChatPage : tab == PersonaTab ? Persona : WorkplaceHost, milliseconds: 160);
        // Persona keeps the chat list beside it, as on Windows.
        if (wasInWorkplace != InWorkplace)
            ShowSidebarFor(InWorkplace);
        NewChatButton.IsVisible = SearchPanel.IsVisible = tab != PersonaTab;
        ImportModelButton.IsVisible = tab == ChatTab;
        ShowTitle();
        ShowSettings(false);
        if (InWorkplace)
            _workplace!.FocusInput();
    }

    internal void ShowSettings(bool show)
    {
        Settings.IsVisible = show;
        // On Linux the web view can be a native window that would cover the settings.
        TranscriptHost.IsVisible = !show;
        _workplace?.SetCovered(show);
        Canvas.SetCovered(show);
        if (show)
            Settings.Load();
        else // The local context slider may have moved.
            UpdateContextMeter();
    }

    private void ToggleSidebar()
    {
        bool show = !Sidebar.IsVisible;
        SetSidebar(show);
        if (show)
            Motion.Appear(Sidebar, fromX: -24);
        _session.Settings.Set(SettingsStore.SidebarHiddenSetting, show ? "false" : "true");
    }

    private void SetSidebar(bool visible)
    {
        Sidebar.IsVisible = visible;
        ShowSidebarButton.IsVisible = !visible;
        _workplace?.ShowSidebarToggle(!visible);
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        KeyModifiers command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.Key == Key.Escape && Settings.IsVisible)
        {
            ShowSettings(false);
            e.Handled = true;
        }
        else if (!InWorkplace && e.Key == Key.L && e.KeyModifiers == (command | KeyModifiers.Shift))
        {
            _ = AttachSelectionAsync();
            e.Handled = true;
        }
        else if (e.KeyModifiers == command)
            e.Handled = RunShortcut(KeyboardShortcutCatalog.Resolve(e.Key.ToString(), ctrl: true, shift: false, alt: false));
    }

    /// <summary>Returns false when the shortcut does nothing on this page.</summary>
    internal bool RunShortcut(AppShortcutAction action)
    {
        switch (action)
        {
            case AppShortcutAction.NewChat when ChatPage.IsVisible:
                NewChat();
                return true;
            case AppShortcutAction.NewChat when InWorkplace:
                NewWorkplace();
                return true;
            case AppShortcutAction.FocusComposer when InWorkplace:
                _workplace!.FocusInput();
                return true;
            case AppShortcutAction.FocusSearch when Sidebar.IsVisible && SearchPanel.IsVisible:
                SearchBox.Focus();
                SearchBox.SelectAll();
                return true;
            case AppShortcutAction.FocusComposer when ChatPage.IsVisible:
                Input.Focus();
                return true;
            case AppShortcutAction.ToggleSidebar:
                ToggleSidebar();
                return true;
            case AppShortcutAction.ShowShortcuts:
                ToggleShortcutsWindow();
                return true;
            default:
                return false;
        }
    }

    private void NewChat()
    {
        ShowPage(ChatTab);
        SearchBox.Text = string.Empty;
        _session.Chats.StartNew();
        Input.Focus();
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
            AttachQuote(null);
            Canvas.Reset();
        }
        bool named = chat.Name.Length > 0 && chat.Name != ChatLibrary.NewChatName;
        HeaderTitle.Text = named ? chat.Name : ChatLibrary.NewChatName;
        HeaderTitle.Classes.Set("muted", !named);
        ToolTip.SetTip(HeaderTitle, named ? chat.Name : null);
        ShowTitle();
        FillBranches();
        FillTray();
        UpdateContextMeter();
        Greeting.IsVisible = chat.Messages.Count == 0 && _transcript != null;
        // Hidden rather than covered: a native web view would be drawn over the greeting.
        if (_transcript != null)
            _transcript.IsVisible = chat.Messages.Count > 0;
        _ = FillChatListAsync();
    }

    /// <summary>The window title names what is open: the chat, or Persona memory while that page shows.</summary>
    private void ShowTitle()
    {
        string name = Persona.IsVisible ? "Persona memory" : InWorkplace ? _workplace!.Workspace.Title : _shownChat?.Name ?? string.Empty;
        Title = name.Length > 0 && name != ChatLibrary.NewChatName && name != Axiom.Core.Workplace.WorkplaceSessions.NewSessionName ? name + " - Axiom" : "Axiom";
    }

    private async Task FillChatListAsync()
    {
        _search?.Cancel();
        CancellationToken token = (_search = new CancellationTokenSource()).Token;
        string query = SearchBox.Text?.Trim() ?? string.Empty;
        ClearSearchButton.IsVisible = query.Length > 0;
        if (query.Length > 0)
        {
            ShowSearching();
            try
            {
                await Task.Delay(180, token);
                List<ChatSearchResult> found = await _session.Chats.SearchAsync(query, token);
                if (token.IsCancellationRequested)
                    return;
                ChatList.Children.Clear();
                ChatList.Children.Add(GroupHeader(found.Count switch { 0 => "No matching chats.", 1 => "1 result", _ => $"{found.Count} results" }));
                foreach (ChatSearchResult result in found)
                    ChatList.Children.Add(SearchRow(result));
            }
            catch (OperationCanceledException)
            {
                // A newer search replaced this one.
            }
            return;
        }

        ChatList.Children.Clear();
        string group = string.Empty;
        foreach ((string label, ChatIndexEntry entry) in _session.Chats.List(DateTime.Now))
        {
            if (label != group)
                ChatList.Children.Add(GroupHeader(group = label));
            ChatList.Children.Add(ChatRow(entry));
        }
    }

    private static TextBlock GroupHeader(string text) =>
        new() { Text = text, Classes = { "muted" }, FontSize = 11, FontWeight = FontWeight.SemiBold, Margin = new Thickness(12, 12, 0, 4) };

    private Button SearchRow(ChatSearchResult result)
    {
        var row = new Button
        {
            Classes = { "row", "found" },
            Theme = Quiet,
            Content = new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    new TextBlock { Text = (result.IsPinned ? "★ " : string.Empty) + result.ChatName, FontSize = 12, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock { Text = result.Snippet, Classes = { "muted" }, FontSize = 11, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis },
                },
            },
        };
        row.Click += (_, _) => OpenFound(result);
        return row;
    }

    internal void OpenFound(ChatSearchResult result)
    {
        ShowPage(ChatTab);
        SearchBox.Text = string.Empty;
        if (result.ChatId != _session.Chats.Current.Id)
            _session.Chats.Open(result.ChatId);
        if (_session.Chats.Current.Messages.FirstOrDefault(message => message.Id == result.MessageId) is { } message)
            _transcript?.Reveal(message);
    }

    private Button ChatRow(ChatIndexEntry entry)
    {
        var more = new Button { Classes = { "more" }, Theme = Quiet, Content = new Avalonia.Controls.Shapes.Path { Classes = { "icon" }, Height = 3, StrokeThickness = 2, Stretch = Stretch.None, Data = (Geometry)this.FindResource("MoreIcon")! } };
        ToolTip.SetTip(more, "More actions");
        Avalonia.Automation.AutomationProperties.SetName(more, "More actions");
        DockPanel.SetDock(more, Dock.Right);
        var content = new DockPanel { Children = { more } };
        if (entry.IsPinned)
            content.Children.Add(PinGlyph());
        content.Children.Add(new TextBlock { Text = entry.Name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        bool active = entry.Id == _session.Chats.Current.Id;
        var row = new Button
        {
            Classes = { "row", "chat" },
            Theme = Quiet,
            Content = active ? WithRail(content, 12) : content,
        };
        row.Classes.Set("active", active);
        row.Click += (_, _) => { ShowPage(ChatTab); if (entry.Id != _session.Chats.Current.Id) _session.Chats.Open(entry.Id); };
        void OpenRowMenu(Control target, PlacementMode placement) => OpenSidebarMenu(target, placement,
            ("Rename", RenameIcon, () => _ = RenameAsync(entry)),
            (entry.IsPinned ? "Unpin" : "Pin to top", entry.IsPinned ? UnpinIcon : PinIcon, () => _session.Chats.SetPinned(entry.Id, !entry.IsPinned)),
            ("Delete", DeleteIcon, () => _ = DeleteAsync(entry)));
        more.Click += (_, e) => { e.Handled = true; OpenRowMenu(more, PlacementMode.BottomEdgeAlignedLeft); };
        row.ContextRequested += (_, e) => { e.Handled = true; OpenRowMenu(row, PlacementMode.Pointer); };
        return row;
    }

    private ControlTheme Quiet => (ControlTheme)this.FindResource("QuietButton")!;

    internal async Task RenameAsync(ChatIndexEntry entry)
    {
        if (await AskChatNameAsync(entry.Name) is { } name)
            _session.Chats.Rename(entry.Id, name);
    }

    private async Task DeleteAsync(ChatIndexEntry entry)
    {
        if (await PromptWindow.ConfirmAsync(this, "Delete chat", $"Delete \"{entry.Name}\"? This cannot be undone.", "Delete"))
            _session.Chats.Delete(entry.Id);
    }

    // ── Message actions and branches ───────────────────────────────────────

    internal async Task RunMessageActionAsync(string action, ChatMessage message)
    {
        if (action == "pin")
        {
            _session.Chats.PinMessage(message);
            _transcript?.Refresh(message);
            return;
        }
        if (_reply != null)
        {
            ShowStatus("Wait for the current response to finish first.");
            return;
        }
        if (action == "branch")
        {
            if (_session.Chats.BranchFrom(message) is { } branch)
                ShowStatus($"Created branch '{branch.Name}'.");
            return;
        }
        // Checked first: a branch made for a message that cannot be sent would only hide the old reply.
        if (!CheckCanSend())
            return;
        string? edited = null;
        if (action == "edit")
        {
            edited = await PromptWindow.AskTextAsync(this, "Edit & Resend", message.Content, "Resend", "Edit the message, then resend it on a new branch.");
            if (edited == null || _reply != null)
                return;
        }
        if (_session.Chats.ForkBeforeQuestion(message, action == "edit" ? "Edit" : "Regenerate", edited) is { } question)
        {
            if (_session.Chats.Branches.FirstOrDefault(branch => branch.Id == _session.Chats.ActiveBranchId) is { } forked)
                ShowStatus($"Created branch '{forked.Name}'.");
            await SendTextAsync(question);
        }
        else
            ShowStatus("No user message found to regenerate from.");
    }

    private bool _fillingBranches;

    private void FillBranches()
    {
        IReadOnlyList<ChatBranch> branches = _session.Chats.Branches;
        BranchBar.IsVisible = branches.Count > 1;
        _fillingBranches = true;
        BranchBox.ItemsSource = branches.ToList();
        BranchBox.SelectedItem = branches.FirstOrDefault(branch => branch.Id == _session.Chats.ActiveBranchId);
        _fillingBranches = false;
    }

    private void OpenSelectedBranch()
    {
        if (_fillingBranches || BranchBox.SelectedItem is not ChatBranch branch)
            return;
        if (_reply != null)
        {
            ShowStatus("Wait for the current response to finish first.");
            FillBranches();
            return;
        }
        ShowNotice(null);
        _session.Chats.OpenBranch(branch.Id);
    }

    // ── A quote from a message, sent with the next one ─────────────────────

    private string? _quote;

    internal void AttachQuote(string? text)
    {
        _quote = ReplyContextAttachment.IsUsable(text) ? text!.Trim() : null;
        Quote.IsVisible = _quote != null;
        ToolTip.SetIsOpen(Quote, false);
        if (_quote == null)
            return;
        QuoteText.Text = ReplyContextAttachment.Preview(_quote);
        ToolTip.SetTip(Quote, _quote.Length > 600 ? _quote[..600] + "…" : _quote);
        Input.Focus();
        Input.CaretIndex = Input.Text?.Length ?? 0;
    }

    private async Task AttachSelectionAsync()
    {
        if (_transcript != null && await _transcript.GetSelectionAsync() is { } selection && !string.IsNullOrWhiteSpace(selection))
            AttachQuote(selection);
    }

    private readonly Queue<string> _status = new();

    /// <summary>Shows short messages one after another; each goes away by itself.</summary>
    internal async void ShowStatus(string text)
    {
        _status.Enqueue(text);
        if (Status.IsVisible)
            return;
        Status.IsVisible = true;
        while (_status.TryDequeue(out string? next))
        {
            StatusText.Text = next;
            await Task.Delay(3200);
        }
        Status.IsVisible = false;
    }

    // ── Web search and tool activity ──────────────────────────────────────

    private readonly DispatcherTimer _activityTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Stopwatch _activityClock = new();
    private string? _activity;

    private void SetWebSearch(bool enabled)
    {
        if (enabled == _session.Engine.WebSearchEnabled)
            return;
        _session.Engine.WebSearchEnabled = enabled;
        ToolTip.SetTip(WebButton, enabled ? "Normal chat web search enabled" : "Normal chat web search disabled");
        ShowStatus(enabled ? "Normal chat web search enabled." : "Normal chat web search disabled.");
    }

    /// <summary>The line above the composer that says which tool is running, and for how long.</summary>
    private void ShowActivity(string? label)
    {
        // Posted from the reply's thread, so it can arrive after the reply has ended.
        if (_reply is not { IsCancellationRequested: false })
            label = null;
        if (_activity == null && label != null)
            _activityClock.Restart();
        _activity = label;
        _activityTimer.IsEnabled = label != null;
        UpdateActivity();
    }

    private void UpdateActivity()
    {
        ActivityLine.IsVisible = _activity != null;
        ActivityLine.Text = _activity == null ? string.Empty : $"{_activity}  {(int)_activityClock.Elapsed.TotalSeconds}s ›";
    }

    // ── Context meter and reply speed ──────────────────────────────────────

    private readonly DispatcherTimer _speedTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };

    /// <summary>Local models only, and only once compaction is getting close, as on Windows.</summary>
    private void ShowCompactionMeter(bool local, int used, int window)
    {
        (_, int limit, double threshold, string health) = _session.Engine.Compaction.ComputeContextHealth(used, window, _session.Local.ModelName);
        double percent = Math.Clamp(used * 100d / limit, 0, 100);
        CompactionMeter.IsVisible = local && _session.Engine.CompactionEnabled && percent >= 50;
        CompactionBar.Value = percent;
        CompactionLabel.Text = $"Compaction: {health} - {percent:F0}%";
        CompactionBar[!ProgressBar.ForegroundProperty] = this.GetResourceObservable(percent >= 60 ? "PrimaryAccentBrush" : "SuccessBrush").ToBinding();
        CompactionLabel[!TextBlock.ForegroundProperty] = this.GetResourceObservable(percent >= 60 ? "PrimaryAccentBrush" : "MutedTextBrush").ToBinding();
        ToolTip.SetTip(CompactionMeter, $"Using {used:N0} of {limit:N0} effective tokens. Compaction triggers at {threshold * 100 / limit:F0}%.");
    }

    private void UpdateContextMeter()
    {
        CloudChatEngine engine = _session.Engine;
        bool local = _session.LocalSelected;
        // A local model is measured against its own context, by the rough count the Windows app uses for it.
        (int used, bool exact) = local
            ? (_session.Chats.Current.Messages.Sum(message => message.Content?.Length ?? 0) / 4, false)
            : engine.CountContextTokens(_session.Chats.Current.Messages);
        int window = local ? (int)Math.Max(512, _session.LocalContextLength) : engine.ContextWindowTokens;
        double percent = Math.Clamp(used * 100d / window, 0, 100);
        ContextBar.Value = percent;
        ContextLabel.Text = $"{percent:F0}% context";
        ToolTip.SetTip(ContextMeter, local
            ? $"Approximately {used:N0} of {window:N0} context tokens used."
            : exact
            ? $"{used:N0} of {window:N0} cloud context tokens used, based on the provider's last exact count plus any newer local estimate."
            : $"Estimated {used:N0} of {window:N0} cloud context tokens used; this will correct after the next response.");

        string level = percent >= 90 ? "DangerBrush" : percent >= 75 ? "PrimaryAccentBrush" : "SuccessBrush";
        ContextBar[!ProgressBar.ForegroundProperty] = this.GetResourceObservable(level).ToBinding();
        ContextLabel[!TextBlock.ForegroundProperty] = this.GetResourceObservable(percent >= 75 ? level : "MutedTextBrush").ToBinding();
        ToolTip.SetTip(ContextBar, percent >= 90 ? "Warning: model may begin losing earlier context." : percent >= 75 ? "High context usage." : null);

        ShowCompactionMeter(local, used, window);

        int rounded = (int)Math.Round(percent);
        ContextNotice.IsVisible = !local && rounded >= 80;
        if (!ContextNotice.IsVisible)
            return;
        bool critical = rounded >= 92;
        ContextNoticeText.Text = $"{(critical ? "Cloud context nearly full" : "Cloud context getting full")} · {_session.ModelLabel} is using an estimated {used:N0} of {window:N0} tokens in this chat ({rounded}%).";
        ContextNoticeText.Foreground = Brush.Parse(critical ? "#FFB4B4" : "#EDE8E3");
        ContextNotice.BorderBrush = Brush.Parse(critical ? "#FF3B3B" : "#B8924A");
    }

    /// <summary>"31 tok/s · 412 tokens", for the reply in progress or the last one.</summary>
    private void UpdateSpeed()
    {
        (GenerationStatsSnapshot? stats, string mode, bool live) = _session.Engine.Speed.Read();
        _speedTimer.IsEnabled = live;
        if (stats == null)
        {
            if (!live)
                return; // The last reply's numbers stay.
            SpeedTitle.Text = "Speed";
            SpeedValue.Text = "waiting…";
            ToolTip.SetTip(SpeedRow, $"Waiting for the first text from {(mode == "Hybrid Local" ? "your Hybrid Local server" : "the cloud model")}.");
        }
        else
        {
            SpeedTitle.Text = live ? "Speed" : "Last reply";
            SpeedValue.Text = GenerationStatsFormatter.FormatSummary(stats);
            ToolTip.SetTip(SpeedRow, live
                ? $"Replying now ({mode}).\n" + GenerationStatsFormatter.FormatTooltip(stats, mode).Replace("Last reply", "So far", StringComparison.Ordinal)
                : GenerationStatsFormatter.FormatTooltip(stats, mode));
        }
        SpeedRow.IsVisible = true;
    }

    // ── Attached files ─────────────────────────────────────────────────────

    /// <summary>The files that go with the next message. Sent ones leave the tray and stay part of the conversation.</summary>
    private void FillTray()
    {
        HashSet<string> shown = AttachmentChip.NamesIn(Tray);
        Tray.Children.Clear();
        List<ChatDocumentAttachment> files = _session.Chats.Current.AttachedDocuments;
        IReadOnlyList<AttachmentReferenceEntry> index = ChatDocumentContext.BuildChatAttachmentIndex(files);
        foreach ((ChatDocumentAttachment file, AttachmentReferenceEntry entry) in files.Zip(index).Where(pair => pair.First.IsPending))
        {
            var item = new AttachmentPreviewItem
            {
                Number = entry.Number,
                Name = entry.Name,
                KindLabel = entry.KindLabel,
                SizeLabel = ChatDocumentContext.FormatAttachmentSize(file.FileSizeBytes),
                IsImage = file.IsImage,
                PositionLabel = entry.PositionLabel,
                TotalCount = index.Count,
            };
            var chip = new AttachmentChip(item, file, Quiet, () => _session.Chats.RemoveFile(file));
            Tray.Children.Add(chip);
            if (!shown.Contains(chip.FileName))
                Motion.Appear(chip, fromY: 8, milliseconds: 200);
        }
        Tray.IsVisible = Tray.Children.Count > 0;
        UpdateComposer();
    }

    private async Task PickFilesAsync()
    {
        // The Windows list: "name|patterns|name|patterns".
        string[] filter = ChatDocumentContext.NormalChatAttachmentDialogFilter.Split('|');
        var types = new List<FilePickerFileType>();
        for (int i = 0; i + 1 < filter.Length; i += 2)
        {
            string[] patterns = filter[i + 1].Split(';');
            types.Add(patterns is ["*.*"] ? FilePickerFileTypes.All : new FilePickerFileType(filter[i].Split(" (")[0])
            {
                // Linux tells "*.pdf" and "*.PDF" apart.
                Patterns = OperatingSystem.IsLinux() ? patterns.Concat(patterns.Select(pattern => pattern.ToUpperInvariant())).ToList() : patterns,
            });
        }
        await AttachFilesAsync(LocalPaths(await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Attach files", AllowMultiple = true, FileTypeFilter = types })));
    }

    private static List<string> LocalPaths(IEnumerable<IStorageItem>? items) =>
        (items ?? []).OfType<IStorageFile>().Select(file => file.TryGetLocalPath()).OfType<string>().ToList();

    internal async Task AttachFilesAsync(IReadOnlyList<string> paths)
    {
        ChatSession chat = _session.Chats.Current;
        var added = new List<ChatDocumentAttachment>();
        foreach (string path in paths)
        {
            try
            {
                ChatDocumentAttachment file = (await ChatAttachmentImportService.ImportAsync(path)).Attachment;
                added.Add(file);
                int readable = file.IsImage ? int.MaxValue : file.Content.Count(char.IsLetterOrDigit);
                if (readable < 40)
                    ShowStatus($"Only {readable} readable characters were found in {file.Name}. It may be a scanned PDF or an unsupported format, so the model may not be able to read it.");
            }
            catch (Exception ex)
            {
                ShowStatus($"Could not attach {Path.GetFileName(path)}: {ex.Message}");
            }
        }
        if (added.Count == 0)
            return;
        if (chat != _session.Chats.Current)
        {
            ShowStatus("The files were not attached, because another chat was opened.");
            return;
        }
        _session.Chats.Attach(added);
        ShowStatus($"Attached: {string.Join(", ", added.Select(file => file.Name))} ({ChatDocumentContext.BuildAttachmentKindSummary(chat.AttachedDocuments)} total)."
            + (!chat.AttachedDocuments.Any(file => file.IsImage) ? string.Empty
                : ImageHint()));
        Input.Focus();
    }

    /// <summary>What happens to an attached picture with the selected model, in the words of the Windows app.</summary>
    private string ImageHint() => _session.UsingLocal
        ? _session.Local.HasVision
            ? " Images can be analyzed by the loaded local vision model."
            : " Images need a vision model: place the matching mmproj .gguf next to the model file and re-import, or switch to cloud mode."
        : _session.Engine.SupportsImages ? " The selected model can look at images."
        : " The selected model cannot look at images, so it only gets their names.";

    private bool _pastingText;

    private void OnPaste(object? sender, RoutedEventArgs e)
    {
        if (_pastingText)
            return;
        e.Handled = true;
        _ = PasteAsync();
    }

    /// <summary>A copied picture or copied files are attached; anything else is pasted as text.</summary>
    private async Task PasteAsync()
    {
        try
        {
            if (Clipboard is { } clipboard)
            {
                List<string> files = LocalPaths(await clipboard.TryGetFilesAsync());
                if (files.Count == 0 && await clipboard.TryGetBitmapAsync() is { } picture)
                    using (picture)
                    {
                        string folder = Path.Combine(AppDataPaths.ChatHistory, "PastedAttachments");
                        Directory.CreateDirectory(folder);
                        string path = Path.Combine(folder, $"pasted_image_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..4]}.png");
                        picture.Save(path, PngBitmapEncoderOptions.Default);
                        files.Add(path);
                        ShowStatus($"Pasted image attached: {Path.GetFileName(path)}");
                    }
                else if (files.Count > 0)
                    ShowStatus($"Pasted {files.Count} file(s) attached.");
                if (files.Count > 0)
                {
                    await AttachFilesAsync(files);
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            ShowStatus($"Clipboard paste failed: {ex.Message}");
            return;
        }
        _pastingText = true;
        try { Input.Paste(); }
        finally { _pastingText = false; }
    }

    // ── Composer ───────────────────────────────────────────────────────────

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (_mentions.HandleKey(e))
            return;
        if (e.Key is not (Key.Enter or Key.Return) || e.KeyModifiers != KeyModifiers.None)
            return;
        e.Handled = true;
        _ = SendAsync();
    }

    private void UpdateComposer()
    {
        ModelLabel.Text = HeaderModel.Text = _session.ModelLabel;
        EffortMenu.Show(EffortButton, EffortSignal, EffortLabel);
        SendButton.IsVisible = _reply == null;
        StopButton.IsVisible = _reply != null;
        SendButton.IsEnabled = !string.IsNullOrWhiteSpace(Input.Text) || _session.Chats.HasPendingFiles;
        GreetingHint.Text = _session.UsingLocal || _session.Cloud.HasCredentialForModel(_session.Engine.ModelId)
            ? "Ask a question, attach files with +, or type @ to bring in a tool."
            : _session.LockedKeysText ?? MissingModelText + "to start.";
    }


    private void OpenModelMenu()
    {
        (string Id, string Label)[] models = _session.Models.ToArray();
        var entries = models.Select(model => (model.Label, !_session.LocalSelected && model.Id == _session.Engine.ModelId, (Action)(() => _session.SelectModel(model.Id)))).ToList();
        if (_session.Local.IsLoaded)
        {
            entries.Add((_session.Local.ModelName + " (on this computer)", _session.UsingLocal, () => _session.SelectLocalModel()));
            entries.Add(("Unload model", false, () => _ = UnloadLocalModelAsync()));
        }
        // The local entries come last, so the first items are the cloud models in order.
        List<MenuItem> items = OpenMenu(ModelButton, PlacementMode.TopEdgeAlignedRight, entries.ToArray());
        foreach (((string id, string label), MenuItem item) in models.Zip(items))
        {
            item.Click += (_, _) => ShowStatus($"Cloud model set to {_session.Cloud.ResolveModelLabel(id)}.");
            if (_session.Cloud.HasCredentialForModel(id) && !_session.Cloud.IsSelectableModelAvailable(id))
            {
                item.Opacity = 0.45;
                ToolTip.SetTip(item, $"{_session.Cloud.ResolveModelLabel(id)} is not available on this OpenRouter key.");
            }
            else if (ModelTooltips.TryGetValue(id, out string? tooltip))
            {
                ToolTip.SetTip(item, tooltip);
                _ = MarkHealthAsync(item, id, label, tooltip);
            }
        }
    }

    private static readonly Dictionary<string, string> ModelTooltips = new()
    {
        [OpenRouterChatService.AxiomManagedModelId] = "Axiom subscription · DeepSeek V4.1 Flash 1017",
        [OpenRouterChatService.Edios15ModelId] = "Use Google Gemma 4 26B A4B (free, reads images)",
        [OpenRouterChatService.Hepha25CoderModelId] = "Use NVIDIA Nemotron 3.5 Super VL (free, reads images)",
        [OpenRouterChatService.DeepSeekV4F1017ModelId] = "Your OpenRouter key · DeepSeek V4.1 Flash 1017",
    };

    /// <summary>Marks a model that is down or failing often, once OpenRouter has said how it is doing.</summary>
    private async Task MarkHealthAsync(MenuItem item, string id, string label, string tooltip)
    {
        OpenRouterModelHealth health = await _session.ModelHealth(id);
        item.Header = health.Mark(label);
        ToolTip.SetTip(item, health.MarkTooltip(tooltip));
    }

    internal static List<MenuItem> OpenMenu(Control target, PlacementMode placement, params (string Text, bool Selected, Action Run)[] items)
    {
        var menu = new MenuFlyout { Placement = placement };
        foreach ((string text, bool selected, Action run) in items)
        {
            var item = new MenuItem { Header = text, ToggleType = selected ? MenuItemToggleType.Radio : MenuItemToggleType.None, IsChecked = selected };
            item.Click += (_, _) => run();
            menu.Items.Add(item);
        }
        menu.ShowAt(target);
        return menu.Items.Cast<MenuItem>().ToList();
    }

    private void ShowNotice(string? text)
    {
        NoticeText.Text = text;
        Notice.IsVisible = !string.IsNullOrWhiteSpace(text);
    }

    internal async Task SendAsync()
    {
        await StopVoiceAsync();
        string text = Input.Text?.Trim() ?? string.Empty;
        if ((text.Length == 0 && !_session.Chats.HasPendingFiles) || _reply != null || !CheckCanSend())
            return;
        Input.Text = string.Empty;
        if (_quote != null)
        {
            text = ReplyContextAttachment.Compose(_quote, text);
            AttachQuote(null);
        }
        await SendTextAsync(text);
    }

    private string MissingModelText => (_session.Account.IsAvailable ? "Sign in to Axiom Cloud, or add" : "Add") + " an OpenRouter key or your own server in Settings ";

    private bool CheckCanSend()
    {
        if (_session.Local.IsLoading)
        {
            ShowStatus("The model is still loading.");
            return false;
        }
        bool ready = _session.UsingLocal || (!_session.LocalSelected && _session.Cloud.HasCredentialForModel(_session.Engine.ModelId));
        ShowNotice(ready ? null
            : _session.LocalSelected ? "ERROR: No model loaded. Import a model first."
            : _session.LockedKeysText ?? MissingModelText + "to start chatting.");
        return ready;
    }

    private async Task SendTextAsync(string text)
    {
        ShowNotice(null);
        ChatSession chat = _session.Chats.Current;
        SuggestVision();
        _session.Chats.AddUserMessage(text);
        var reply = _reply = new CancellationTokenSource();
        UpdateComposer();
        // Anonymous usage counts (mode and effort only, never content); off when diagnostics are off.
        DiagnosticsService.RecordFeature("Chat.Send", _session.UsingLocal ? "local"
            : _session.Cloud.IsManagedEndpointModel(_session.Engine.ModelId) ? "axiom-cloud"
            : _session.Cloud.IsCustomEndpointModel(_session.Engine.ModelId) ? "hybrid" : "openrouter");
        DiagnosticsService.RecordFeature("Effort", EffortPreferenceStore.Current.ToString());
        // Every reply of this turn reports its speed here, a local one too.
        using IDisposable speed = GenerationTelemetry.Use(_session.Engine.Speed);
        Exception? failure = null;
        try
        {
            bool local = _session.UsingLocal;
            await (local
                ? _session.Local.SendAsync(chat.Messages, chat.AttachedDocuments, reply.Token)
                : _session.Engine.SendAsync(chat.Messages, chat.AttachedDocuments, reply.Token, chat.Id.ToString()));
            if (!local && !reply.IsCancellationRequested && chat.Messages.LastOrDefault() is { Role: "assistant" } answer)
            {
                int tokens = answer.CloudCompletionTokens > 0 ? answer.CloudCompletionTokens : Math.Max(1, answer.Content.Length / 4);
                ShowStatus($"Tokens: {tokens}  •  Mode: Cloud ({_session.Cloud.ResolveModelLabel(_session.Engine.ModelId)})");
            }
        }
        catch (Exception ex)
        {
            failure = ex;
            // The message stays in the chat, as on Windows; the notice says why there is no answer.
            if (chat == _session.Chats.Current)
                ShowNotice(ex.Message);
            if (ex.InnerException is not OperationCanceledException) // Stop is not an error.
                _ = BackendLogService.LogErrorAsync("MainWindow.Send", ex);
        }
        finally
        {
            _reply = null;
            reply.Dispose();
            ShowActivity(null);
            _session.Chats.Save(chat);
            UpdateComposer();
            UpdateContextMeter();
            AfterReply(failure);
        }
    }
}
