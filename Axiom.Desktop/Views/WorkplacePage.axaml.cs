using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Axiom.Core;
using Axiom.Core.Speech;
using Axiom.Core.Workplace;
using Malx_AI;
using Malx_AI.Agent;
using Malx_AI.ComputerUse;

namespace Axiom.Desktop.Views;

/// <summary>The Workplace: a coding agent that works in a folder, its steps, what it asks, and undo.</summary>
public sealed partial class WorkplacePage : UserControl
{
    private AppSession _session = null!;
    private AgentWorkspace _workspace = null!;
    private WorkplaceTranscriptView? _transcript;
    private int _shownSession = -1;
    private WorkplaceQuestion? _shownQuestion;
    private DictationSession? _dictation;
    private MentionBox? _mentions;

    public WorkplacePage() => InitializeComponent();

    /// <summary>A short message for the window's status line.</summary>
    public event Action<string>? StatusShown;
    public event Action? SettingsRequested;
    public event Action? SidebarRequested;
    public event Action? CreateSkillRequested;
    /// <summary>The run needs the user; shown as a notification while the window is not in front.</summary>
    public event Action<string>? AttentionNeeded;
    /// <summary>One of the app's shortcuts was pressed while the page had the keyboard.</summary>
    public event Action<string>? ShortcutPressed;

    internal AgentWorkspace Workspace => _workspace;
    internal WorkplaceTranscriptView? Transcript => _transcript;
    private Window Owner => (Window)TopLevel.GetTopLevel(this)!;

    /// <summary>The title was clicked: the session that is open gets a new name.</summary>
    public event Action? RenameRequested;

    /// <summary>Called when the Workplace is opened for the first time.</summary>
    internal void Attach(AppSession session, string? missingWebView)
    {
        _session = session;
        _workspace = session.Workplace;
        if (missingWebView != null)
            TranscriptHost.Content = new TextBlock { Text = missingWebView, Margin = new Thickness(32), MaxWidth = 560, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        else
        {
            TranscriptHost.Content = _transcript = new WorkplaceTranscriptView();
            _transcript.LinkClicked += url =>
            {
                // A link to a file opens in the canvas and never by its own program: the agent wrote both.
                if (!session.Platform.Links.Open(url) && (!Uri.TryCreate(url, UriKind.Absolute, out Uri? address) || address.IsFile))
                    _ = OpenInCanvasAsync(Uri.UnescapeDataString(url));
            };
            _transcript.FileRequested += change => _ = OpenChangeAsync(change);
            _transcript.CopyRequested += text => _ = TopLevel.GetTopLevel(this)?.Clipboard?.SetTextAsync(text);
            _transcript.AttachRequested += AttachQuote;
            _transcript.ShortcutPressed += key => ShortcutPressed?.Invoke(key);
            _transcript.UndoRequested += message => _ = _workspace.UndoAsync(message);
            _transcript.RewindRequested += (message, scope) => _ = RewindAsync(message, scope);
            _transcript.ReviewRequested += Review;
            _transcript.PictureRequested += OpenPicture;
        }

        ShowSidebarButton.Click += (_, _) => SidebarRequested?.Invoke();
        SendButton.Click += (_, _) => _ = SendAsync();
        GoalPauseResume.Click += (_, _) =>
        {
            if (_workspace.Goal?.Status == WorkplaceGoalStatus.Active)
                _workspace.PauseGoal();
            else
                _workspace.ResumeGoal();
        };
        GoalRemove.Click += (_, _) => _workspace.ClearGoal();
        ComputerUseContext.Click += (_, _) => _workspace.LeaveComputerUse();
        _mentions = new MentionBox(Input, MentionOverlay, query => ComputerUseMention.MatchesQuery(query) ? [ComputerUseMention.CreatePickerOption()] : [], () => ComputerUseMention.Handles);
        StopButton.Click += (_, _) => _workspace.Stop();
        ModelButton.Click += (_, _) => OpenModelMenu();
        EffortButton.Click += (_, _) => EffortMenu.Open(EffortButton);
        TitleButton.Click += (_, _) => RenameRequested?.Invoke();
        PlusButton.Click += (_, _) => OpenPlusMenu();
        ProjectButton.Click += (_, _) => OpenProjectFlyout(ProjectButton);
        Input.TextChanged += (_, _) => UpdateComposer();
        Side.Attach(_workspace, this, () => Input.Text ?? string.Empty);
        Side.TabChanged += ShowPanelButtons;
        Side.FileRequested += file => _ = OpenInCanvasAsync(file);
        SetUpCanvas();
        SetUpCompose();
        _workspace.SaveCloudModel = id => session.Settings.Set(SettingsStore.SelectedModelSetting, id);
        _workspace.Connectors = () => session.Connectors;
        _dictation = DictationButton.Attach(MicButton, Input, _workspace.ShowNotice);
        // Files that came with a message, and those of a session opened again; nothing happens when they did not change.
        _workspace.Changed += () => _ = _workspace.Knowledge.RefreshAsync();
        DiffButton.Click += (_, _) => Side.Toggle(WorkplacePanelTab.Diff);
        ContextButton.Click += (_, _) => Side.Toggle(WorkplacePanelTab.Context);
        // Beside an open panel there may be no room for everything: the model moves to the message box only, and that box gets a second row.
        Header.SizeChanged += (_, e) => HeaderModel.IsVisible = e.NewSize.Width >= 460;
        Composer.SizeChanged += (_, e) =>
        {
            DockPanel.SetDock(ComposerRight, e.NewSize.Width >= 600 ? Dock.Right : Dock.Bottom);
            ModelLabel.MaxWidth = e.NewSize.Width >= 440 ? 180 : 100;
        };
        ContextText.PointerReleased += (_, _) => Side.Toggle(WorkplacePanelTab.Context);
        LogButton.Click += (_, _) => OpenLog();
        Input.AddHandler(KeyDownEvent, OnInputKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnPageKeyDown, RoutingStrategies.Tunnel);
        DragDrop.SetAllowDrop(Composer, true);
        DragDrop.AddDragOverHandler(Composer, (_, e) => e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None);
        // Folders too: every readable file in them is added.
        DragDrop.AddDropHandler(Composer, (_, e) => _ = AttachAsync((e.DataTransfer.TryGetFiles() ?? []).Select(item => item.TryGetLocalPath()).OfType<string>().ToList()));

        ApproveButton.Click += (_, _) => _workspace.Approval?.Resolve(AgentApprovalOutcome.Approve);
        AlwaysButton.Click += (_, _) => _workspace.Approval?.Resolve(AgentApprovalOutcome.ApproveAlways);
        DenyButton.Click += (_, _) => _workspace.Approval?.Resolve(AgentApprovalOutcome.Deny);
        QuestionSkip.Click += (_, _) => _workspace.Question?.SkipAll();
        QuestionBack.Click += (_, _) => TurnQuestionPage(-1);
        QuestionNext.Click += (_, _) => NextQuestion();
        QuestionWritten.TextChanged += (_, _) => { if (_workspace.Question is { } question) question.Written = QuestionWritten.Text ?? string.Empty; };

        _workspace.Changed += Refresh;
        _workspace.Cards.CollectionChanged += (_, _) => ShowGreeting();
        _workspace.ActivityChanged += ShowActivity;
        _workspace.Attention += text => AttentionNeeded?.Invoke(text);
        EffortPreferenceStore.Changed += _ => Dispatcher.UIThread.Post(UpdateComposer);
        session.ModelChanged += UpdateComposer;
        Refresh();
    }

    internal void ShowSidebarToggle(bool visible) => ShowSidebarButton.IsVisible = visible;
    internal void FocusInput() => Input.Focus();
    /// <summary>On Linux the web view can be a native window that would cover the settings.</summary>
    internal void SetCovered(bool covered)
    {
        TranscriptHost.IsVisible = !covered;
        Canvas.SetCovered(covered);
    }

    // ── What the page shows ────────────────────────────────────────────────

    private void Refresh()
    {
        if (_shownSession != _workspace.Sessions.Current.Id)
        {
            _shownSession = _workspace.Sessions.Current.Id;
            CloseCanvasFile();
            _transcript?.Show(_workspace.Cards);
        }
        HeaderTitle.Text = _workspace.Title;
        HeaderTitle.Classes.Set("muted", _workspace.Title == WorkplaceSessions.NewSessionName);
        HeaderStatus.Text = _workspace.Status == "Ready" ? string.Empty : _workspace.Status;
        ProjectText.Text = ProjectName;
        ToolTip.SetTip(ProjectButton, _workspace.WholeComputer ? "Strict project folder scope (click to choose)" : FolderInUse);
        FillTray();
        ShowGreeting();
        ShowActivity();
        ShowGoal();
        ShowFailure();
        ShowApproval();
        ShowQuestion();
        UpdateComposer();
    }

    private string FolderInUse => _workspace.ProjectFolder.Length > 0 ? _workspace.ProjectFolder : AgentWorkspace.DefaultFolder;
    private string ProjectName => _workspace.WholeComputer ? "This computer" : _workspace.ProjectFolder.Length == 0 ? "Axiom folder" : WorkplaceSessionTitleGenerator.ShortProjectLabel(_workspace.ProjectFolder);

    private void ShowGreeting()
    {
        bool empty = _workspace.Cards.Count == 0;
        Greeting.IsVisible = empty && _transcript != null;
        if (_transcript != null)
            _transcript.IsVisible = !empty;
        GreetingTitle.Text = _workspace.WholeComputer || _workspace.ProjectFolder.Length == 0 ? "What should we work on?" : $"What should we work on in {ProjectName}?";
        GreetingHint.Text = _workspace.WholeComputer ? "Axiom can work anywhere on this computer. Choose a project folder with +." : _workspace.ProjectFolder.Length == 0 ? $"No folder chosen, so Axiom works in {FolderInUse}. Choose a project folder with +." : $"Axiom works only inside {FolderInUse}.";
    }

    private void ShowActivity()
    {
        ActivityLine.Text = _workspace.ActivityText;
        ActivityLine.IsVisible = _workspace.ActivityText.Length > 0;
    }

    private void UpdateComposer()
    {
        ModelLabel.Text = HeaderModel.Text = _workspace.ModelLabel;
        EffortMenu.Show(EffortButton, EffortSignal, EffortLabel);
        StopButton.IsVisible = _workspace.IsRunning;
        SendButton.IsEnabled = !string.IsNullOrWhiteSpace(Input.Text) || _workspace.Files.Any(file => file.IsPending);
        // While a run works, Send appears as soon as there is a message for it.
        SendButton.IsVisible = !_workspace.IsRunning || SendButton.IsEnabled;
        ModelButton.IsEnabled = ProjectButton.IsEnabled = !_workspace.IsRunning;
        WorkplaceContextUsageResult usage = _workspace.ContextUsage(Input.Text ?? string.Empty);
        ContextText.Text = $"{usage.Percent:0}% context";
        ToolTip.SetTip(ContextText, $"{AgentWorkspace.FormatTokens(usage.Used)} of {AgentWorkspace.FormatTokens(usage.ContextWindow)} tokens "
            + (usage.IsMeasured ? "(reported by the model provider)" : "(estimated)") + ". Click for the breakdown.");
        LogBadge.IsVisible = _workspace.UnreadLogEntries > 0;
        LogCount.Text = _workspace.UnreadLogEntries > 99 ? "99+" : _workspace.UnreadLogEntries.ToString();
    }

    private void ShowPanelButtons()
    {
        foreach ((Button button, WorkplacePanelTab tab) in new[] { (DiffButton, WorkplacePanelTab.Diff), (ContextButton, WorkplacePanelTab.Context) })
        {
            if (Side.Tab == tab)
                button[!BackgroundProperty] = Brush("AccentSoftBrush");
            else
                button.ClearValue(BackgroundProperty);
        }
    }

    /// <summary>What happened besides the conversation: warnings, removed files, compactions.</summary>
    private void OpenLog()
    {
        _workspace.ReadLog();
        var entries = new StackPanel { Spacing = 4 };
        foreach (WorkplaceChatMessage entry in _workspace.SystemLog)
        {
            string color = entry.Role switch { "error" => "DangerBrush", "warning" => "WarningBrush", _ => "NotebookBorderBrush" };
            var words = new TextBlock { Text = entry.Content, FontSize = 11, TextWrapping = TextWrapping.Wrap };
            var row = new Border { Padding = new Thickness(8, 5), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(2, 0, 0, 0), Child = new StackPanel { Spacing = 2, Children = { new TextBlock { Text = $"{entry.TimestampLabel}  {entry.RoleLabel}", Classes = { "muted" }, FontSize = 10 }, words } } };
            row[!Border.BorderBrushProperty] = Brush(color);
            row[!Border.BackgroundProperty] = Brush("SurfaceRaisedBrush");
            entries.Children.Add(row);
        }
        if (entries.Children.Count == 0)
            entries.Children.Add(new TextBlock { Text = "Nothing logged in this session.", Classes = { "muted" }, FontSize = 11 });
        var flyout = new Flyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        var clear = new Button { Content = "Clear", Height = 24, Padding = new Thickness(8, 0), FontSize = 10.5, Theme = Look("SubtleButton") };
        clear.Click += (_, _) => { _workspace.ClearLog(); flyout.Hide(); };
        DockPanel.SetDock(clear, Dock.Right);
        var scroll = new ScrollViewer { MaxHeight = 230, Content = entries };
        flyout.Content = new StackPanel { Width = 340, Spacing = 8, Children = { new DockPanel { Children = { clear, new TextBlock { Text = "System Log", FontSize = 12, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center } } }, scroll } };
        flyout.Opened += (_, _) => scroll.ScrollToEnd();
        flyout.ShowAt(LogButton);
    }

    private void ShowGoal()
    {
        WorkplaceGoalState? goal = _workspace.Goal;
        ComputerUseContext.IsVisible = _workspace.StaysOnDesktop && !_workspace.IsRunning;
        GoalBar.IsVisible = goal != null;
        if (goal == null)
            return;
        GoalText.Text = "Goal: " + WorkplaceGoals.Preview(goal.Objective, 140);
        ToolTip.SetTip(GoalText, goal.Objective + (string.IsNullOrWhiteSpace(goal.DoneWhen) ? string.Empty : "\nDone when: " + goal.DoneWhen));
        bool active = goal.Status == WorkplaceGoalStatus.Active;
        GoalStatus.Text = WorkplaceGoals.StatusLabel(goal) + (active || string.IsNullOrWhiteSpace(goal.StatusReason) ? string.Empty : " · " + goal.StatusReason);
        ToolTip.SetTip(GoalStatus, goal.Progress.Count == 0 ? null : string.Join("\n", goal.Progress));
        GoalDot[!Avalonia.Controls.Shapes.Shape.FillProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(
            goal.Status switch { WorkplaceGoalStatus.Active => "PrimaryAccentBrush", WorkplaceGoalStatus.Complete => "SuccessBrush", _ => "WarningBrush" });
        GoalPauseResume.IsVisible = goal.Status != WorkplaceGoalStatus.Complete;
        GoalPauseResume.Content = active ? "Pause" : "Resume";
        Avalonia.Automation.AutomationProperties.SetName(GoalPauseResume, active ? "Pause goal" : "Resume goal");
    }

    /// <summary>"Set a goal…" of the + menu: starts "/goal " in the box for the user to finish.</summary>
    internal void StartGoalText()
    {
        string current = (Input.Text ?? string.Empty).Trim();
        if (!current.StartsWith("/goal", StringComparison.OrdinalIgnoreCase))
            Input.Text = "/goal " + current;
        Input.CaretIndex = Input.Text!.Length;
        Input.Focus();
    }

    // ── Failure, approval, question ────────────────────────────────────────

    private void ShowFailure()
    {
        RunFailureAdvice? advice = _workspace.IsRunning ? null : _workspace.Failure;
        FailureCard.IsVisible = advice is { Kind: not (RunFailureKind.Unknown or RunFailureKind.Cancelled) };
        if (!FailureCard.IsVisible)
            return;
        FailureTitle.Text = advice!.Title;
        FailureHint.Text = advice.Hint;
        FailureActions.Children.Clear();
        foreach (RunFailureAction action in advice.Actions)
        {
            var button = new Button { Content = RunFailureAdvisor.ActionLabel(action), Height = 28, Padding = new Thickness(12, 0), Margin = new Thickness(0, 0, 7, 0), Theme = Look("SubtleButton") };
            button.Click += (_, _) => RunFailureActionAsync(action);
            FailureActions.Children.Add(button);
        }
    }

    private void RunFailureActionAsync(RunFailureAction action)
    {
        FailureCard.IsVisible = false;
        if (action is RunFailureAction.Retry or RunFailureAction.CompactAndRetry)
            _ = _workspace.SendAsync("continue"); // Completed steps are kept by the run, so it picks up where it stopped.
        else if (action == RunFailureAction.OpenSettings)
            SettingsRequested?.Invoke();
        else
            OpenModelMenu();
    }

    private void ShowApproval()
    {
        WorkplaceApproval? approval = _workspace.Approval;
        bool appears = approval != null && !ApprovalCard.IsVisible;
        ApprovalCard.IsVisible = approval != null;
        if (approval == null)
            return;
        ApprovalTitle.Text = approval.Title;
        ApprovalDetail.Text = approval.Detail;
        ApprovalReason.Text = approval.Reason;
        ApprovalReason.IsVisible = !string.IsNullOrWhiteSpace(approval.Reason);
        AlwaysButton.IsVisible = approval.CanAlwaysAllow;
        if (appears)
            AttentionNeeded?.Invoke("Axiom is waiting for your approval.");
    }

    private void ShowQuestion()
    {
        WorkplaceQuestion? question = _workspace.Question;
        QuestionCard.IsVisible = question != null;
        if (question == _shownQuestion)
            return;
        _shownQuestion = question;
        if (question != null)
            DrawQuestion(question);
    }

    private void DrawQuestion(WorkplaceQuestion question)
    {
        AskQuestion current = question.Current;
        QuestionChip.IsVisible = !string.IsNullOrWhiteSpace(current.Header);
        QuestionHeader.Text = current.Header;
        QuestionPages.Text = question.Request.Questions.Count > 1 ? $"{question.Page + 1} of {question.Request.Questions.Count}" : string.Empty;
        QuestionText.Text = current.Text;
        QuestionMany.IsVisible = current.MultiSelect;
        QuestionWritten.Text = question.Written;
        QuestionWritten.PlaceholderText = current.Options.Count > 0 ? "Or type your own answer…" : "Type your answer…";
        QuestionBack.IsVisible = question.Page > 0;
        QuestionNext.Content = question.IsLast ? "Send answer" : "Next";
        QuestionOptions.Children.Clear();
        for (int i = 0; i < current.Options.Count; i++)
        {
            AskOption option = current.Options[i];
            bool picked = question.IsPicked(option.Label);
            string name = AgentRunText.StripRecommended(option.Label);
            TextBlock Words(string text, double size, string brush) => new() { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, [!TextBlock.ForegroundProperty] = Brush(brush) };
            var number = Words((i + 1).ToString(), 10.5, picked ? "OnAccentBrush" : "DarkSecondaryBrush");
            number.HorizontalAlignment = HorizontalAlignment.Center;
            var badge = new Border { Width = 20, Height = 20, CornerRadius = new CornerRadius(current.MultiSelect ? 5 : 10), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Top, Child = number };
            badge[!Border.BorderBrushProperty] = Brush(picked ? "PrimaryAccentBrush" : "NotebookBorderBrush");
            if (picked)
                badge[!Border.BackgroundProperty] = Brush("PrimaryAccentBrush");
            var label = Words(name, 12, "NotebookTextBrush");
            label.FontWeight = FontWeight.SemiBold;
            var title = new WrapPanel { Children = { label } };
            if (AgentRunText.IsRecommended(option.Label))
            {
                var recommended = Words("Recommended", 9.5, "PrimaryAccentBrush");
                recommended.Margin = new Thickness(8, 1, 0, 0);
                title.Children.Add(recommended);
            }
            var words = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { title } };
            if (!string.IsNullOrWhiteSpace(option.Description))
                words.Children.Add(Words(option.Description, 11, "DarkSecondaryBrush"));
            var check = Words("✓", 12, "PrimaryAccentBrush");
            check.Margin = new Thickness(8, 0, 0, 0);
            check.Opacity = picked ? 1 : 0;
            DockPanel.SetDock(check, Dock.Right);
            var button = new Button
            {
                Content = new DockPanel { Children = { badge, check, words } }, Theme = Look("SubtleButton"), HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(10, 8), BorderThickness = new Thickness(picked ? 1.5 : 1),
            };
            if (picked)
            {
                button[!BackgroundProperty] = Brush("AccentSoftBrush");
                button[!BorderBrushProperty] = Brush("PrimaryAccentBrush");
            }
            AutomationProperties.SetName(button, name + (picked ? ", chosen" : string.Empty));
            AutomationProperties.SetHelpText(button, option.Description ?? string.Empty);
            button.Click += (_, _) => Pick(question, option.Label);
            QuestionOptions.Children.Add(button);
        }
    }

    private void Pick(WorkplaceQuestion question, string label)
    {
        int page = question.Page;
        question.Choose(label);
        DrawQuestion(question);
        // So the number keys reach the new page too.
        if (question.Page != page)
            (QuestionOptions.Children.FirstOrDefault() ?? (Control)QuestionWritten).Focus();
    }

    private void TurnQuestionPage(int step)
    {
        if (_workspace.Question is not { } question)
            return;
        question.GoTo(question.Page + step);
        DrawQuestion(question);
    }

    internal void NextQuestion()
    {
        if (_workspace.Question is { IsLast: true } question)
            question.Submit();
        else
            TurnQuestionPage(1);
    }

    private void OnPageKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || _workspace.Question is not { } question)
            return;
        bool writing = QuestionWritten.IsFocused || !string.IsNullOrEmpty(Input.Text);
        int digit = e.Key is >= Key.D1 and <= Key.D4 ? e.Key - Key.D1 : e.Key is >= Key.NumPad1 and <= Key.NumPad4 ? e.Key - Key.NumPad1 : -1;
        if (e.Key == Key.Escape)
            question.SkipAll();
        else if (e.Key is Key.Enter && QuestionWritten.IsFocused)
            NextQuestion();
        else if (!writing && digit >= 0 && digit < question.Current.Options.Count)
            Pick(question, question.Current.Options[digit].Label);
        else
            return;
        e.Handled = true;
    }

    // ── Messages and files ─────────────────────────────────────────────────

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (_mentions?.HandleKey(e) == true || e.Key is not (Key.Enter or Key.Return) || e.KeyModifiers != KeyModifiers.None)
            return;
        e.Handled = true;
        _ = SendAsync();
    }

    internal async Task SendAsync(string? text = null)
    {
        if (_dictation != null)
            await _dictation.StopQuietlyAsync(); // The words still being spoken are in the box after this.
        if (text == null)
        {
            text = Input.Text ?? string.Empty;
            // The quote goes with a message, not with a goal command or the answer to a question.
            if (_quote != null && _workspace.Question == null && !string.IsNullOrWhiteSpace(text) && !WorkplaceGoals.TryParseCommand(text.Trim(), out _))
            {
                text = ReplyContextAttachment.Compose(_quote, text);
                AttachQuote(null);
            }
        }
        // Cleared first: a run takes minutes, and the next message is typed meanwhile.
        Input.Text = string.Empty;
        if (!await _workspace.SendAsync(text) && string.IsNullOrEmpty(Input.Text))
            Input.Text = text;
    }

    private void FillTray()
    {
        HashSet<string> shown = AttachmentChip.NamesIn(Tray);
        Tray.Children.Clear();
        IReadOnlyList<AttachmentReferenceEntry> index = _workspace.FileIndex();
        foreach ((WorkplaceFile file, AttachmentReferenceEntry entry) in _workspace.Files.Zip(index).Where(pair => pair.First.IsPending))
        {
            WorkplaceDocumentDto document = file.Document;
            var item = new AttachmentPreviewItem
            {
                Number = entry.Number, Name = entry.Name, KindLabel = entry.KindLabel, IsImage = document.IsImage, PositionLabel = entry.PositionLabel,
                SizeLabel = ChatDocumentContext.FormatAttachmentSize(document.FileSizeBytes), TotalCount = index.Count,
            };
            var chip = new AttachmentChip(item, new ChatDocumentAttachment { Name = document.Name, Kind = document.Type, Base64Data = document.Base64Data }, Look("QuietButton"), () => _workspace.RemoveFile(file));
            Tray.Children.Add(chip);
            if (!shown.Contains(chip.FileName))
                Motion.Appear(chip, fromY: 8, milliseconds: 200);
        }
        Tray.IsVisible = Tray.Children.Count > 0;
    }

    private async Task PickFilesAsync()
    {
        var picked = await Owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Attach files", AllowMultiple = true });
        await AttachAsync(picked.Select(file => file.TryGetLocalPath()).OfType<string>().ToList());
    }

    internal async Task AttachAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
            return;
        foreach (string problem in await _workspace.AttachAsync(paths))
            StatusShown?.Invoke("Could not attach " + problem);
        Input.Focus();
    }

    // ── Rewind and review ──────────────────────────────────────────────────

    internal async Task RewindAsync(WorkplaceChatMessage message, RewindScope scope)
    {
        if (_workspace.IsRunning)
        {
            StatusShown?.Invoke("Stop the running task before you rewind.");
            return;
        }
        if (_workspace.PlanRewind(message, scope) is not { } plan)
        {
            StatusShown?.Invoke("There are no agent file changes after this message to restore.");
            return;
        }
        string files = plan.Files.Count == 0 ? string.Empty : "\n\n" + string.Join("\n", plan.Files.Take(12).Select(file => "• " + file)) + (plan.Files.Count > 12 ? $"\n• and {plan.Files.Count - 12} more" : string.Empty);
        if (!await PromptWindow.ConfirmAsync(Owner, "Rewind to before this message?", plan.Description + files, plan.ConfirmLabel))
            return;
        if (await _workspace.RewindAsync(plan) is { } text)
        {
            // What was typed meanwhile is not replaced.
            if (string.IsNullOrWhiteSpace(Input.Text))
            {
                Input.Text = text;
                Input.CaretIndex = text.Length;
            }
            Input.Focus();
        }
    }

    private void Review(WorkplaceChatMessage message) => OpenReview(message);

    internal DiffReviewWindow OpenReview(WorkplaceChatMessage message) => OpenReview(message.FileChanges);

    private DiffReviewWindow OpenReview(IReadOnlyList<WorkplaceFileChange> changes)
    {
        var window = new DiffReviewWindow(changes, comments => _ = SendReviewAsync(comments));
        window.Show(Owner);
        return window;
    }

    private async Task SendReviewAsync(IReadOnlyList<DiffLineComment> comments)
    {
        string prompt = DiffReview.BuildPrompt(comments);
        if (!await _workspace.SendAsync(DiffReview.BuildDisplay(comments), prompt, "Review comments") && string.IsNullOrWhiteSpace(Input.Text))
            Input.Text = prompt;
    }

    // ── Menus ──────────────────────────────────────────────────────────────

    private void OpenModelMenu()
    {
        if (_workspace.IsRunning)
            return;
        var entries = _session.Models.Select(model =>
        {
            bool hybrid = _session.Cloud.IsCustomEndpointModel(model.Id);
            bool selected = hybrid ? _workspace.Backend == WorkplaceBackend.Hybrid : _workspace.Backend == WorkplaceBackend.Cloud && _workspace.CloudModelId == model.Id;
            return (model.Label, selected, (Action)(() =>
            {
                if (hybrid)
                    _workspace.UseModel(WorkplaceBackend.Hybrid);
                else if (_workspace.ChooseCloudModel(model.Id) is { } problem)
                    StatusShown?.Invoke(problem);
            }));
        }).ToList();
        if (_session.Local.IsLoaded)
            entries.Add(("Local · " + _session.Local.ModelName, _workspace.Backend == WorkplaceBackend.Local, () => _workspace.UseModel(WorkplaceBackend.Local)));
        entries.Add((_session.Local.IsLoaded ? "Choose another local model…" : "Choose a local model…", false, () => _ = PickLocalModelAsync()));
        List<MenuItem> items = MainWindow.OpenMenu(ModelButton, PlacementMode.TopEdgeAlignedRight, entries.ToArray());
        ToolTip.SetTip(items[^1], "Pick a .gguf file to run on this computer");
    }

    private async Task PickLocalModelAsync()
    {
        var picked = await Owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose a local model",
            FileTypeFilter = [new FilePickerFileType("GGUF models") { Patterns = ["*.gguf", "*.GGUF"] }],
        });
        if (picked.FirstOrDefault()?.TryGetLocalPath() is { } path && await _workspace.ChooseLocalModelAsync(path) is { } problem)
            StatusShown?.Invoke(problem);
    }

    private void OpenPlusMenu()
    {
        MenuItem Item(string text, Action run, string? tip = null, bool enabled = true)
        {
            var item = new MenuItem { Header = text, IsEnabled = enabled };
            ToolTip.SetTip(item, tip);
            ToolTip.SetShowOnDisabled(item, true);
            item.Click += (_, _) => run();
            return item;
        }

        var review = new MenuItem { Header = "Command review · " + ReviewName(_workspace.ReviewMode) };
        ToolTip.SetTip(review, "Command safety review and interception");
        foreach ((CommandReviewMode mode, string name, string about) in ReviewModes)
        {
            var words = new StackPanel { MaxWidth = 300, Children = { new TextBlock { Text = name, FontWeight = FontWeight.SemiBold }, new TextBlock { Text = about, Classes = { "muted" }, FontSize = 11, TextWrapping = TextWrapping.Wrap } } };
            var item = new MenuItem { Header = words, ToggleType = MenuItemToggleType.Radio, IsChecked = mode == _workspace.ReviewMode };
            item.Click += (_, _) => _workspace.SetReviewMode(mode);
            review.Items.Add(item);
        }
        var menu = new MenuFlyout { Placement = PlacementMode.TopEdgeAlignedLeft };
        menu.Items.Add(Item("Select Project", () => OpenProjectFlyout(PlusButton), enabled: !_workspace.IsRunning));
        menu.Items.Add(Item("Attach Files…", () => _ = PickFilesAsync()));
        menu.Items.Add(Item(_workspace.Files.Count == 0 ? "Knowledge base…" : $"Knowledge base · {_workspace.Files.Count}", () => _ = KnowledgePanel.ShowAsync(Owner, _workspace.Knowledge), "Files that stay with this Workplace project"));
        menu.Items.Add(Item("Set a goal…", StartGoalText, "Work toward one goal over several runs until it is done and checked"));
        menu.Items.Add(new Separator());
        menu.Items.Add(review);
        AxiomCapabilityRegistry registry = AxiomCapabilityRegistry.Shared;
        menu.Items.Add(Item($"Skills · {registry.Skills.Count(skill => skill.IsAttached)}", () => OpenCapabilities(plugins: false)));
        menu.Items.Add(Item($"Plugins · {registry.Plugins.Count(plugin => plugin.IsAttached)}", () => OpenCapabilities(plugins: true)));
        menu.Items.Add(Item(_workspace.WebSearchEnabled ? "Web search · On" : "Web search · Off", () => _workspace.WebSearchEnabled = !_workspace.WebSearchEnabled));
        menu.ShowAt(PlusButton);
    }

    private void OpenCapabilities(bool plugins) => new CapabilityFlyout(PlusButton, plugins, AxiomCapabilityRegistry.Shared, text => StatusShown?.Invoke(text),
        plugins ? null : () => CreateSkillRequested?.Invoke(), ownButton: false).Open();

    private static readonly (CommandReviewMode Mode, string Name, string About)[] ReviewModes =
    [
        (CommandReviewMode.AutoReview, "Auto-Review (Recommended)", "Automatically approves safe project work and declines risky deletes, system edits & external downloads on your behalf"),
        (CommandReviewMode.ManualReview, "Review Every Command", "Pauses so you inspect and approve every command & write before execution"),
        (CommandReviewMode.AutoApprove, "Auto-Run Scoped", "Runs project commands automatically while blocking drive wipes & out-of-scope paths"),
    ];

    private static string ReviewName(CommandReviewMode mode) => ReviewModes.First(entry => entry.Mode == mode).Name.Replace(" (Recommended)", string.Empty);

    private void OpenProjectFlyout(Control target)
    {
        if (_workspace.IsRunning)
            return;
        var flyout = new Flyout { Placement = PlacementMode.TopEdgeAlignedLeft };
        void Choose(string? folder)
        {
            flyout.Hide();
            SetProject(folder);
        }
        var browse = new Button { Content = "Browse Folder / Drive…", Height = 28, Padding = new Thickness(10, 0), Theme = Look("PremiumButton") };
        browse.Click += async (_, _) => { flyout.Hide(); if (await PickFolderAsync(Owner, "Select Project Directory") is { } folder) SetProject(folder); };
        var clear = new Button { Content = "Clear Restriction", Height = 28, Theme = Look("SubtleButton") };
        clear.Click += (_, _) => Choose(null);
        var body = new StackPanel
        {
            Width = 310, Spacing = 8,
            Children =
            {
                new TextBlock { Text = "Select Project Directory", FontSize = 12, FontWeight = FontWeight.SemiBold },
                new TextBlock { Text = "The model will work strictly inside the chosen folder or drive and cannot touch paths outside it.", Classes = { "muted" }, FontSize = 11, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = _workspace.WholeComputer ? "Not restricted yet (This computer)" : FolderInUse, FontSize = 11.5, TextWrapping = TextWrapping.Wrap },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { browse, clear } },
            },
        };
        List<string> recent = _workspace.Sessions.List().Select(entry => entry.ProjectFolderPath).Where(folder => folder.Length > 0 && Directory.Exists(folder)).Distinct(WorkplaceSessions.PathNames).Take(5).ToList();
        if (recent.Count > 0)
            body.Children.Add(new TextBlock { Text = "Recent folders", Classes = { "muted" }, FontSize = 10.5 });
        foreach (string folder in recent)
        {
            var row = new Button { Content = new TextBlock { Text = WorkplaceSessionTitleGenerator.ShortProjectLabel(folder) + "  ·  " + folder, TextTrimming = TextTrimming.CharacterEllipsis }, Height = 28, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Theme = Look("QuietButton") };
            ToolTip.SetTip(row, folder);
            row.Click += (_, _) => Choose(folder);
            body.Children.Add(row);
        }
        body.Children.Add(new KnowledgeSection(_workspace.Knowledge));
        flyout.Content = body;
        flyout.ShowAt(target);
    }

    internal void SetProject(string? folder)
    {
        _workspace.SetProjectFolder(folder);
        if (!string.IsNullOrEmpty(folder))
            _workspace.Sessions.AddFolder(folder);
    }

    internal static async Task<string?> PickFolderAsync(Window owner, string title) =>
        (await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title })).FirstOrDefault()?.TryGetLocalPath();

    private ControlTheme Look(string key) => (ControlTheme)this.FindResource(key)!;
    private Avalonia.Data.BindingBase Brush(string key) => this.GetResourceObservable(key).ToBinding();
}
