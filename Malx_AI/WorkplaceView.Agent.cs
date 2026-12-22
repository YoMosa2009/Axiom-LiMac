using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Malx_AI.Agent;
using Malx_AI.ComputerUse;
using Microsoft.Win32;

namespace Malx_AI
{
    public partial class WorkplaceView
    {
        private bool _agentEnabled;
        private bool _agentScopeEntireComputer;
        private string _agentScopeFolder = string.Empty;
        private AgentApprovalMode _agentApprovalMode = AgentApprovalMode.Auto;
        private TaskCompletionSource<AgentApprovalOutcome>? _agentPendingApproval;
        private AgentActiveTaskState? _activeAgentTaskState;

        /// <summary>Non-null while an agent run is going and can take a message from the user.</summary>
        private AgentUserMessageInbox? _agentInbox;

        /// <summary>True while the agent loop itself (not the Architect/Critic passes) is running.</summary>
        private bool _agentSessionRunning;

        /// <summary>
        /// Ticks (UTC) of a Stop that interrupted a Hybrid Local model turn, or 0. The server keeps
        /// generating the abandoned reply, so the next request waits behind it; knowing that lets
        /// the run card say so instead of sitting on "Starting...".
        /// </summary>
        private long _agentStoppedMidTurnTicks;

        private const string AgentEnabledKey = "workplace_agent_enabled";
        private const string AgentScopeAllKey = "workplace_agent_scope_all";
        private const string AgentScopeFolderKey = "workplace_agent_scope_folder";
        private const string AgentApprovalModeKey = "workplace_agent_approval_mode";

        // ───────────────────────────────── UI state

        private void InitializeAgentUi()
        {
            try
            {
                // Workplace is the agent: there is no off switch. Scope and approval live in the + menu.
                _agentEnabled = true;
                _agentScopeEntireComputer = ReadAgentFlag(AgentScopeAllKey);
                _agentScopeFolder = AgentSettings.Read(AgentScopeFolderKey) ?? string.Empty;
                string? storedApproval = AgentSettings.Read(AgentApprovalModeKey);
                _agentApprovalMode = string.Equals(storedApproval, "manual", StringComparison.OrdinalIgnoreCase)
                    ? AgentApprovalMode.Manual
                    : AgentApprovalMode.Auto;
                if (_commandReviewMode != CommandReviewMode.ManualReview && _agentApprovalMode == AgentApprovalMode.Manual)
                    _agentApprovalMode = AgentApprovalMode.Auto;
            }
            catch (Exception ex)
            {
                LogActivity($"Agent settings could not be read: {ex.Message}");
            }

            RefreshAgentUi();
        }

        private static bool ReadAgentFlag(string key) =>
            string.Equals(AgentSettings.Read(key), "1", StringComparison.Ordinal);

        private void RefreshAgentUi()
        {
            if (AgentEnableButton == null)
                return;

            AgentEnableButton.Content = _agentEnabled ? "Disable Computer Agent" : "Enable Computer Agent";
            AgentEnableButton.Tag = _agentEnabled ? "on" : "off";
            AgentStateText.Text = _agentEnabled
                ? (_agentApprovalMode == AgentApprovalMode.Auto ? "On · Auto" : "On · Manual")
                : "Off";
            AgentStateBadge.Background = _agentEnabled
                ? AppTheme.Brush(p => p.AccentSoft)
                : AppTheme.Brush(p => p.Surface);
            AgentStateBadge.BorderBrush = _agentEnabled
                ? AppTheme.Brush(p => p.Accent)
                : AppTheme.Brush(p => p.Border);
            AgentStateText.Foreground = _agentEnabled
                ? AppTheme.Brush(p => p.AccentMuted)
                : AppTheme.Brush(p => p.TextSecondary);

            AgentScopeCombo.IsEnabled = _agentEnabled;
            AgentChooseFolderButton.IsEnabled = _agentEnabled && !_agentScopeEntireComputer;
            AgentManualModeButton.IsEnabled = _agentEnabled;
            AgentAutoModeButton.IsEnabled = _agentEnabled;
            AgentScopeCombo.SelectedIndex = _agentScopeEntireComputer ? 1 : 0;

            AgentScopeDetailText.Text = _agentScopeEntireComputer
                ? (_agentEnabled ? "Every folder on this computer is reachable." : "When on, every folder on this computer will be reachable.")
                : string.IsNullOrWhiteSpace(_agentScopeFolder)
                    ? $"No folder chosen: works in {DefaultAgentDrive}"
                    : _agentScopeFolder;

            bool auto = _agentApprovalMode == AgentApprovalMode.Auto;
            // A segmented control: the chosen side is a raised chip, the other side is plain text.
            AgentAutoModeButton.Background = auto ? AppTheme.Brush(p => p.SurfaceRaised) : System.Windows.Media.Brushes.Transparent;
            AgentAutoModeButton.Foreground = auto ? AppTheme.Brush(p => p.Text) : AppTheme.Brush(p => p.TextSecondary);
            AgentManualModeButton.Background = auto ? System.Windows.Media.Brushes.Transparent : AppTheme.Brush(p => p.SurfaceRaised);
            AgentManualModeButton.Foreground = auto ? AppTheme.Brush(p => p.TextSecondary) : AppTheme.Brush(p => p.Text);
            AgentApprovalHintText.Text = auto
                ? "Auto: the agent runs commands and edits files without stopping."
                : "Manual: you approve each command before it runs.";
        }

        private void AgentEnableButton_Click(object sender, RoutedEventArgs e)
        {
            ClearComputerUseContext();
            if (!_agentEnabled)
            {
                var confirm = AxiomDialog.Show(
                    Window.GetWindow(this),
                    "The Computer Agent lets the model run commands and change files on this computer.\n\n"
                    + "Manual mode asks you before every command. Auto mode does not.\n\n"
                    + "Enable it?",
                    "Enable Computer Agent",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (confirm != MessageBoxResult.Yes)
                    return;
            }

            _agentEnabled = !_agentEnabled;
            AgentSettings.Write(AgentEnabledKey, _agentEnabled ? "1" : "0");
            RefreshAgentUi();
            AppendChat("system", _agentEnabled
                ? $"Computer Agent enabled ({_agentApprovalMode}). Scope: {BuildAgentScope().Describe()}."
                : "Computer Agent disabled.");
        }

        private void AgentScopeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (AgentScopeCombo?.SelectedItem is not ComboBoxItem item)
                return;

            bool entire = string.Equals(item.Tag as string, "all", StringComparison.Ordinal);
            if (entire == _agentScopeEntireComputer)
                return;

            if (entire)
            {
                var confirm = AxiomDialog.Show(
                    Window.GetWindow(this),
                    "Whole-computer scope removes the folder boundary: the agent can read and change files anywhere your Windows account can.\n\nContinue?",
                    "Entire computer",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (confirm != MessageBoxResult.Yes)
                {
                    AgentScopeCombo.SelectedIndex = 0;
                    return;
                }
            }

            _agentScopeEntireComputer = entire;
            AgentSettings.Write(AgentScopeAllKey, entire ? "1" : "0");
            RefreshAgentUi();
        }

        private void AgentChooseFolderButton_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFolderDialog { Title = "Choose the folder the agent may work in" };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true)
                return;

            _agentScopeFolder = dialog.FolderName;
            AgentSettings.Write(AgentScopeFolderKey, _agentScopeFolder);
            RefreshAgentUi();
            UpdateProjectScopeBadgesUi();
            SessionMetadataChanged?.Invoke(_sessionTitle, SelectedProjectFolder);
            AppendChat("system", $"Agent scope set to {_agentScopeFolder}.");
        }

        private void AgentApprovalMode_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button)
                return;

            bool auto = string.Equals(button.Tag as string, "auto", StringComparison.Ordinal);
            if (auto && _agentApprovalMode != AgentApprovalMode.Auto)
            {
                var confirm = AxiomDialog.Show(
                    Window.GetWindow(this),
                    "Auto mode runs every command and file change the model asks for, without asking you first.\n\n"
                    + "Axiom still refuses a short list of whole-machine operations (formatting a drive, deleting a drive root, rewriting the boot configuration).\n\n"
                    + "Turn Auto on?",
                    "Auto approval",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (confirm != MessageBoxResult.Yes)
                    return;
            }

            _agentApprovalMode = auto ? AgentApprovalMode.Auto : AgentApprovalMode.Manual;
            _commandReviewMode = auto
                ? (_commandReviewMode == CommandReviewMode.AutoApprove ? CommandReviewMode.AutoApprove : CommandReviewMode.AutoReview)
                : CommandReviewMode.ManualReview;
            AgentSettings.Write(AgentApprovalModeKey, auto ? "auto" : "manual");
            UpdateCommandReviewSelectorUi();
            RefreshAgentUi();
        }

        // ───────────────────────────────── activity line

        private string _agentActivityLabel = string.Empty;
        private string _agentActivityDetail = string.Empty;
        private DateTime _agentActivityStartedUtc;
        private System.Windows.Threading.DispatcherTimer? _agentActivityTimer;

        /// <summary>
        /// The quiet one-line "what is happening right now" indicator. Null clears it, which is
        /// what every finished step and every completed run does. While a label is showing it
        /// carries a live elapsed time (and, while a file is being written, its size so far), so
        /// a long model turn reads as work in progress rather than a frozen "Thinking".
        /// </summary>
        private void ReportAgentActivity(string? label)
        {
            if (AgentActivityLine == null)
                return;

            void Apply()
            {
                if (string.IsNullOrWhiteSpace(label))
                {
                    _agentActivityTimer?.Stop();
                    _agentActivityLabel = string.Empty;
                    _agentActivityDetail = string.Empty;
                    AgentActivityLine.Visibility = Visibility.Collapsed;
                    AgentActivityText.Text = string.Empty;
                    return;
                }

                if (!string.Equals(_agentActivityLabel, label, StringComparison.Ordinal))
                {
                    _agentActivityLabel = label;
                    _agentActivityDetail = string.Empty;
                    _agentActivityStartedUtc = DateTime.UtcNow;
                }

                if (_agentActivityTimer == null)
                {
                    _agentActivityTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                    _agentActivityTimer.Tick += (_, _) => RenderAgentActivity();
                }

                _agentActivityTimer.Start();
                AgentActivityLine.Visibility = Visibility.Visible;
                RenderAgentActivity();
            }

            if (Dispatcher.CheckAccess())
                Apply();
            else
                Dispatcher.Invoke(Apply);
        }

        /// <summary>Extra detail for the current activity (e.g. "Writing index.html · 3.2 KB").</summary>
        private void ReportAgentActivityDetail(string detail)
        {
            NoteAgentModelResponding();
            Dispatcher.BeginInvoke(() =>
            {
                if (string.IsNullOrEmpty(_agentActivityLabel))
                    return;
                _agentActivityDetail = detail ?? string.Empty;
                RenderAgentActivity();
            });
        }

        private void RenderAgentActivity()
        {
            if (AgentActivityText == null || string.IsNullOrEmpty(_agentActivityLabel))
                return;
            // Nothing is running: a path that ended without clearing the line (an @ComputerUse run
            // did) must not leave "Working 524s" counting up forever.
            if (!_isProcessing && _pendingAsk == null)
            {
                ReportAgentActivity(null);
                return;
            }

            int seconds = (int)(DateTime.UtcNow - _agentActivityStartedUtc).TotalSeconds;
            string main = string.IsNullOrWhiteSpace(_agentActivityDetail) ? _agentActivityLabel : _agentActivityDetail;
            if (string.IsNullOrWhiteSpace(_agentActivityDetail)
                && string.Equals(_agentActivityLabel, AgentThinkingLabel, StringComparison.Ordinal))
            {
                // Waiting is measured from the model's last output, not from the start of the step:
                // a model that is visibly thinking is not "waiting for the server".
                main = DescribeModelWait(AgentQuietSeconds()) ?? main;
            }

            string text = $"{main}  {seconds}s ›";
            AgentActivityText.Text = text;
            SetActiveRunCardStatus(text);

            // The model's latest complete thought while its reply streams (checked on this tick).
            if (_liveNarration.TryTake(DateTime.UtcNow) is { } live && _activeAgentRunCard is { } run)
                ShowAgentNarration(run, live);
        }

        // The reply streaming now, for the live "doing now" line, and when output last arrived.
        private readonly LiveNarration _liveNarration = new();
        private long _agentLastOutputTicks;

        /// <summary>Reasoning or text arrived from the model: the line follows it, and no "waiting" message shows.</summary>
        private void NoteAgentOutput(string? delta)
        {
            Interlocked.Exchange(ref _agentLastOutputTicks, DateTime.UtcNow.Ticks);
            _liveNarration.Append(delta);
        }

        /// <summary>Seconds since the model last sent anything in the current activity.</summary>
        private int AgentQuietSeconds()
        {
            long ticks = Interlocked.Read(ref _agentLastOutputTicks);
            DateTime since = ticks > _agentActivityStartedUtc.Ticks ? new DateTime(ticks, DateTimeKind.Utc) : _agentActivityStartedUtc;
            return (int)Math.Max(0, (DateTime.UtcNow - since).TotalSeconds);
        }

        private const string AgentThinkingLabel = "Thinking";

        /// <summary>
        /// What a long wait for the model's first output means, so a quiet turn never reads as a
        /// frozen app. Null keeps the plain "Thinking".
        /// </summary>
        private string? DescribeModelWait(int seconds)
        {
            bool hybridLocal = _isCloudModeEnabled && _isHybridLocalCouncilSelected;
            if (!hybridLocal)
                return seconds >= 45 ? "Waiting for the model to respond" : null;

            long stoppedTicks = Interlocked.Read(ref _agentStoppedMidTurnTicks);
            if (stoppedTicks != 0
                && DateTime.UtcNow - new DateTime(stoppedTicks, DateTimeKind.Utc) < TimeSpan.FromMinutes(15)
                && seconds >= 4)
            {
                return "Waiting for your Hybrid Local server: it is still finishing the reply that was stopped";
            }

            // Self-hosted servers usually send a tool call only once it is complete, so a model
            // writing a whole file shows no progress until it finishes.
            if (seconds >= 180)
                return "Still waiting on your Hybrid Local server (it may also be busy with another request)";
            return seconds >= 20 ? "Your Hybrid Local model is working on this step" : null;
        }

        /// <summary>The model is producing output again, so any earlier stopped turn is done.</summary>
        private void NoteAgentModelResponding() => Interlocked.Exchange(ref _agentStoppedMidTurnTicks, 0);

        /// <summary>Called by Stop: remembers that a Hybrid Local turn was abandoned mid-generation.</summary>
        private void NoteAgentStopRequested()
        {
            if (_agentInbox != null
                && _isCloudModeEnabled
                && _isHybridLocalCouncilSelected
                && string.Equals(_agentActivityLabel, AgentThinkingLabel, StringComparison.Ordinal))
            {
                Interlocked.Exchange(ref _agentStoppedMidTurnTicks, DateTime.UtcNow.Ticks);
            }
        }

        // ───────────────────────────────── live run card

        /// <summary>Shows the model's own "doing now" sentence on the live run card.</summary>
        private void ShowAgentNarration(AgentRunCard run, string narration)
        {
            if (string.IsNullOrWhiteSpace(narration))
                return;
            Dispatcher.BeginInvoke(() =>
            {
                // A message the user sent mid-run moves the run to a new card; follow it.
                AgentRunCard live = _activeAgentRunCard ?? run;
                if (string.Equals(live.Narration, narration, StringComparison.Ordinal))
                    return;
                live.Narration = narration;
                live.Card.Content = live.Render();
            });
        }

        private WorkplaceChatMessage? _activeCompactionCard;

        /// <summary>
        /// The run is about to shorten its context. A divider row says so where it happens, so a
        /// pause of a few seconds (a model-written checkpoint can take a minute) is not mistaken
        /// for the run stopping; the run continues on a new card below it.
        /// </summary>
        private void ShowCompactionStarted(AgentRunCard run, int tokens)
        {
            Dispatcher.Invoke(() =>
            {
                AgentRunCard live = _activeAgentRunCard ?? run;
                WorkplaceChatMessage next = live.SplitAfter(null, "Continuing the task");
                var divider = new WorkplaceChatMessage
                {
                    Role = "compaction",
                    Content = $"Compacting context (~{AgentCompactionNotice.Short(tokens)} tokens) so Axiom can keep going…",
                    IsCompacting = true
                };
                _activeCompactionCard = divider;
                _chatCards.Add(divider);
                _chatCards.Add(next);
                FollowChatToEnd();
            });
            ReportAgentActivity("Compacting context");
        }

        private void ShowCompactionFinished(AgentCompactionNotice notice)
        {
            Dispatcher.Invoke(() =>
            {
                WorkplaceChatMessage? divider = _activeCompactionCard;
                _activeCompactionCard = null;
                if (divider == null)
                    return;
                divider.IsCompacting = false;
                divider.Content = notice.AfterOverflow && notice.Changed
                    ? $"The model's context was full. Compacted ~{AgentCompactionNotice.Short(notice.TokensBefore)} \u2192 ~{AgentCompactionNotice.Short(notice.TokensAfter)} tokens. Continuing your task."
                    : notice.Summary;
            });
            RequestWorkspaceStateSave();
        }

        /// <summary>
        /// The model wrote the user a real message mid-run (an answer to their question, or a
        /// status update too long for the one-line narration). It goes into the chat in full,
        /// where it was said, and the run continues on a new card below it.
        /// </summary>
        private void ShowAgentSaid(AgentRunCard run, string said)
        {
            if (string.IsNullOrWhiteSpace(said))
                return;
            Dispatcher.Invoke(() =>
            {
                AgentRunCard live = _activeAgentRunCard ?? run;
                WorkplaceChatMessage next = live.SplitAfter(said, null);
                _chatCards.Add(next);
                FollowChatToEnd();
            });
            RequestWorkspaceStateSave();
        }

        /// <summary>Shows a plan update on the live run card and in the task tracker.</summary>
        private void ShowAgentPlan(AgentRunCard run, AgentPlan plan, string userQuery)
        {
            if (_activeAgentTaskState != null)
                _activeAgentTaskState.Plan = plan;
            Dispatcher.Invoke(() =>
            {
                run.Plan = plan;
                run.Card.Content = run.Render();
            });
            EnsureSessionTrackerUpdated(userQuery, "Plan updated");
        }

        private AgentRunCard? _activeAgentRunCard;
        private const string StartingStatus = "Starting...";

        /// <summary>
        /// One chat card per run that grows as the agent works: each step appears the moment it
        /// finishes (✓ / ✗), the way a terminal agent prints its actions, with a live line saying
        /// what is happening now; then the card becomes the run's final answer.
        /// </summary>
        private AgentRunCard StartAgentRunCard(string goal, string title)
        {
            _isProcessing = true;
            var run = new AgentRunCard
            {
                Card = new WorkplaceChatMessage { Role = "agent", ModelLabel = AgentCardLabels.AgentCardHeader(GetAgentCardModelName(), title) },
                Goal = goal,
                Title = title,
                Status = StartingStatus
            };
            run.Card.Content = run.Render();
            Dispatcher.Invoke(() =>
            {
                _chatCards.Add(run.Card);
                _activeAgentRunCard = run;
                FollowChatToEnd();
            });
            return run;
        }

        private void AppendAgentRunCardLine(AgentRunCard run, string line)
        {
            // Commit the step before its callback returns. Queuing this behind finalization
            // could lose activity or overwrite the completed answer with an old live card.
            Dispatcher.Invoke(() =>
            {
                run.StepLines.Add(line);
                if (string.Equals(run.Status, StartingStatus, StringComparison.Ordinal))
                    run.Status = null;
                run.Card.Content = run.Render();
                FollowChatToEnd();
            });
        }

        private void SetActiveRunCardStatus(string? status)
        {
            AgentRunCard? run = _activeAgentRunCard;
            if (run == null || string.Equals(run.Status, status, StringComparison.Ordinal))
                return;
            run.Status = status;
            run.Card.Content = run.Render();
        }

        /// <summary>
        /// The user wrote while the agent was working. Their message goes into the chat where they
        /// wrote it, and the run carries on in a fresh card underneath it, so the conversation
        /// reads in order: steps before the message, the message, steps after it.
        /// </summary>
        private bool TryPostMessageToRunningAgent()
        {
            // An open question card takes the message as its answer.
            if (TryAnswerPendingQuestionFromComposer())
                return true;

            if (_agentInbox == null)
                return false;

            List<string> pendingImagePaths = _documents
                .Where(d => d.IsPending && d.IsImage && !string.IsNullOrWhiteSpace(d.FilePath))
                .Select(d => d.FilePath)
                .ToList();
            bool hasPendingAttachments = _documents.Any(d => d.IsPending);

            string text = (QueryInput.Text ?? string.Empty).Trim();
            if (text.Length > 0 && _replyContextText != null)
            {
                text = ReplyContextAttachment.Compose(_replyContextText, text);
                ClearReplyContext();
            }
            if (text.Length == 0)
            {
                if (!hasPendingAttachments)
                    return true;
                text = pendingImagePaths.Count > 0 ? "Analyze the attached image(s)." : "Analyze the attached file(s).";
            }

            if (ComputerUseMention.IsInvoked(text))
            {
                AppendVisibleNotice("The agent is still working. @ComputerUse can run once it finishes, or after you press Stop.");
                return true;
            }

            QueryInput.Text = string.Empty;
            if (hasPendingAttachments)
            {
                foreach (DocumentInfo doc in _documents)
                    doc.IsPending = false;
                RefreshWorkplaceAttachmentTray();
            }
            PostToRunningAgent(text, text, pendingImagePaths);
            return true;
        }

        /// <summary>Shows <paramref name="display"/> in the chat and gives <paramref name="prompt"/> to the running agent at its next step.</summary>
        private void PostToRunningAgent(string display, string prompt, List<string>? imagePaths = null)
        {
            if (_agentInbox == null)
                return;
            AppendChat("user", display, imagePaths ?? new List<string>());
            _chatHistory.Add(("user", display));
            _agentInbox.Post(prompt);
            LogActivity("Agent Access: message queued for the running agent.");

            AgentRunCard? run = _activeAgentRunCard;
            if (run != null && _agentSessionRunning)
            {
                WorkplaceChatMessage previous = run.Card;
                WorkplaceChatMessage next = run.SplitAfter(null, "Got it. Pausing at the next safe point to read your message");
                // A card that had nothing but the live plan/status left would be an empty box.
                if (string.IsNullOrWhiteSpace(previous.Content))
                    _chatCards.Remove(previous);
                _chatCards.Add(next);
            }

            FollowChatToEnd();
        }

        private void CompleteAgentRunCard(AgentRunCard run, string finalMessage)
        {
            Dispatcher.Invoke(() =>
            {
                string text = run.FinalText(finalMessage, _activeAgentTaskState?.TouchedFiles);
                run.Status = null;
                run.Card.ViewedImagePaths = Array.Empty<string>();
                run.Card.Content = text;
                if (ReferenceEquals(_activeAgentRunCard, run))
                    _activeAgentRunCard = null;
                FollowChatToEnd();
            });
            RequestWorkspaceStateSave();
        }

        /// <summary>A problem the user must see: shown in the chat, not only in the bell.</summary>
        private void AppendVisibleNotice(string message)
        {
            AppendChat("notice", message);
        }

        // ───────────────────────────────── approval gate

        private Task<AgentApprovalOutcome> RequestAgentApprovalAsync(AgentToolCall call, string reason, CancellationToken token)
        {
            var completion = new TaskCompletionSource<AgentApprovalOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            _agentPendingApproval = completion;

            Dispatcher.Invoke(() =>
            {
                AgentApprovalTitleText.Text = AgentRunText.ApprovalTitle(call);
                AgentApprovalDetailText.Text = AgentRunText.DescribeCallForApproval(call);
                AgentApproveAlwaysButton.Visibility =
                    string.Equals(call.Tool, AgentToolNames.RunCommand, StringComparison.OrdinalIgnoreCase)
                        ? Visibility.Visible
                        : Visibility.Collapsed;
                AgentApprovalBar.Visibility = Visibility.Visible;
            });

            // A cancelled run must not leave the loop parked on a prompt nobody will answer.
            CancellationTokenRegistration registration = token.Register(() =>
            {
                completion.TrySetResult(AgentApprovalOutcome.Deny);
                Dispatcher.Invoke(HideAgentApprovalBar);
            });

            return completion.Task.ContinueWith(task =>
            {
                registration.Dispose();
                return task.Result;
            }, TaskScheduler.Default);
        }

        private void AgentApprove_Click(object sender, RoutedEventArgs e) => ResolveAgentApproval(AgentApprovalOutcome.Approve);
        private void AgentApproveAlways_Click(object sender, RoutedEventArgs e) => ResolveAgentApproval(AgentApprovalOutcome.ApproveAlways);
        private void AgentDeny_Click(object sender, RoutedEventArgs e) => ResolveAgentApproval(AgentApprovalOutcome.Deny);

        private void ResolveAgentApproval(AgentApprovalOutcome outcome)
        {
            HideAgentApprovalBar();
            _agentPendingApproval?.TrySetResult(outcome);
            _agentPendingApproval = null;
        }

        private void HideAgentApprovalBar()
        {
            if (AgentApprovalBar != null)
                AgentApprovalBar.Visibility = Visibility.Collapsed;
        }

        // ───────────────────────────────── the run

        private static async Task<string?> ReadAgentDocumentTextAsync(string path, CancellationToken token)
        {
            ChatAttachmentImportResult imported = await Task.Run(() => ChatAttachmentImportService.ImportAsync(path), token).ConfigureAwait(false);
            return imported.Attachment.Content;
        }

        private AgentScope BuildAgentScope() =>
            _agentScopeEntireComputer
                ? AgentScope.WholeComputer()
                : AgentScope.Folder(UsingDefaultAgentDrive ? DefaultAgentDrive : _agentScopeFolder);

        /// <summary>
        /// The drive Windows is on (normally C:\), where Agent Access works when no folder has
        /// been chosen. Owner, 2026-12-20: a new conversation refused to run ("needs a place to
        /// work") although the badge said "This computer".
        /// </summary>
        internal static string DefaultAgentDrive
        {
            get
            {
                string? root = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
                return string.IsNullOrWhiteSpace(root) ? @"C:\" : root;
            }
        }

        /// <summary>No folder chosen and not the whole computer: the run works on <see cref="DefaultAgentDrive"/>.</summary>
        private bool UsingDefaultAgentDrive => !_agentScopeEntireComputer && string.IsNullOrWhiteSpace(_agentScopeFolder);

        /// <summary>
        /// Runs an agent turn, then keeps going with anything the user sent that the run did not
        /// get to: a message typed as the run was finishing, or together with a Stop ("stop and
        /// do this instead"). Nothing the user types while the agent works is dropped.
        /// </summary>
        private async Task RunComputerAgentTurnAsync(string userQuery)
        {
            string? next = userQuery;
            while (next != null)
            {
                _agentInbox = new AgentUserMessageInbox();
                IReadOnlyList<string> pending;
                try
                {
                    await RunComputerAgentTurnCoreAsync(next);
                }
                finally
                {
                    pending = _agentInbox?.TakeAll() ?? [];
                    _agentInbox = null;
                    _agentSessionRunning = false;
                    if (_isProcessing) FinishAgentRunUi();
                }

                next = null;
                if (pending.Count > 0)
                {
                    // Those messages are already in the chat; move them after the run's answer in
                    // the history so the follow-up run sees them as the latest turn.
                    foreach (string message in pending)
                    {
                        int index = _chatHistory.FindLastIndex(turn => turn.Role == "user" && turn.Content == message);
                        if (index >= 0)
                            _chatHistory.RemoveAt(index);
                    }

                    next = string.Join("\n\n", pending);
                    _chatHistory.Add(("user", next));
                    _isProcessing = true;
                    StopButton.IsEnabled = true;
                    LogActivity("Agent Access: continuing with the message sent during the last run.");
                }
            }
        }

        /// <summary>
        /// Runs one agent turn. Local, Hybrid Local, and Cloud all arrive here: the model call goes
        /// through the same role executor the rest of the Workplace uses, so whichever backend is
        /// selected is the one that drives the agent.
        /// </summary>
        private async Task RunComputerAgentTurnCoreAsync(string userQuery)
        {
            await WarnIfWorkplaceCloudModelIsDownAsync();

            // Files the user attached (Axiom's copy and the original) and paths they typed in this
            // message may be read wherever they are, even outside the project folder or on another drive.
            AgentScope scope = BuildAgentScope() with
            {
                ReadableAttachments = _documents
                    .SelectMany(d => new[] { d.FilePath, d.OriginalPath })
                    .Where(path => !string.IsNullOrWhiteSpace(path))
                    .Concat(AgentScope.PathsNamedIn(userQuery))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                ReadableInternal = new[] { GetOrResolveTrackerFilePath() }
            };
            LocalModelCapabilityProfile? capability = _isCloudModeEnabled
                ? null
                : LocalModelCapabilityProfile.FromModel(GetEffectiveRoleConfig(CouncilRole.Builder).ModelPath);
            AgentTier tier = AgentPromptBuilder.TierFor(capability, _isCloudModeEnabled);
            bool visionCapable = _isCloudModeEnabled
                ? _openRouterChatService.SupportsImageInput(
                    _isHybridLocalCouncilSelected
                        ? (_openRouterChatService.CustomEndpointConfiguredModelId ?? GetEffectiveCouncilModelId())
                        : GetEffectiveCouncilModelId())
                : !string.IsNullOrWhiteSpace(LocalVisionSupport.FindBestProjectorNextToModel(GetEffectiveRoleConfig(CouncilRole.Builder).ModelPath ?? string.Empty));

            string systemPrompt = AgentPromptBuilder.Build(
                tier,
                scope,
                _agentApprovalMode,
                _isCloudModeEnabled,
                trackerFilePath: GetOrResolveTrackerFilePath(),
                browserSummary: GetDetectedBrowserSummaryForPrompt(),
                visionCapable: visionCapable,
                modelName: GetAgentCardModelName() is { } agentModelName && agentModelName != "Agent" ? agentModelName : null);
            // Question budget for this run: cloud, Hybrid and local 4B+ models (Full tier) may ask.
            systemPrompt += "\n\n" + AskUserPolicy.Instructions(BeginAskUserSession(capableModel: tier == AgentTier.Full));
            // A ranked map of the project's files and what they define (Aider's repo map), so the
            // model knows where to look. Built off the UI thread, capped at a few seconds.
            // A whole drive is not a project: no repo map or project notes for it.
            int repoMapBudget = _agentScopeEntireComputer || UsingDefaultAgentDrive || string.IsNullOrWhiteSpace(scope.WorkingDirectory)
                || string.Equals(AgentSettings.Read("agent_repo_map"), "off", StringComparison.OrdinalIgnoreCase)
                ? 0
                : RepoMap.BudgetFor(tier, BuildAgentCompactionPolicy(capability, string.Empty).ContextTokens);
            // The agent's own notes about this project from earlier sessions: the index every run,
            // a note only when the agent reads it. Not for small models or whole-computer scope.
            AgentMemoryStore? projectMemory = null;
            if (tier == AgentTier.Full && !_agentScopeEntireComputer && !UsingDefaultAgentDrive && !string.IsNullOrWhiteSpace(scope.WorkingDirectory)
                && !string.Equals(AgentSettings.Read("agent_project_memory"), "off", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    projectMemory = AgentMemoryStore.ForProject(AppDataPaths.Root, scope.WorkingDirectory!);
                    systemPrompt += "\n\n" + AgentMemoryStore.PromptSection(projectMemory.IndexForPrompt());
                    LogActivity($"Agent Access: project memory {projectMemory.Entries().Count} note(s).");
                }
                catch (Exception ex)
                {
                    projectMemory = null;
                    _ = BackendLogService.LogErrorAsync("Workplace.ProjectMemory", ex);
                }
            }
            // The map is ranked by this message, so it rides with the message rather than in the
            // system prompt: a system prompt that changes every turn throws away the server's
            // prompt cache. On Hybrid Local each follow-up re-read ~8k tokens (16-20 s) before
            // this (found testing 2026-12-20).
            string repoMapSection = string.Empty;
            if (repoMapBudget > 0)
            {
                string mapRoot = scope.WorkingDirectory!;
                using var mapLimit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                try
                {
                    var mapClock = System.Diagnostics.Stopwatch.StartNew();
                    string map = await Task.Run(() => RepoMap.Build(mapRoot, userQuery, repoMapBudget, mapLimit.Token), mapLimit.Token);
                    if (map.Length > 0)
                    {
                        repoMapSection = RepoMap.PromptSection(map);
                        LogActivity($"Agent Access: repo map ~{map.Length / 3} tokens in {mapClock.ElapsedMilliseconds} ms.");
                    }
                }
                catch (OperationCanceledException)
                {
                    LogActivity("Agent Access: repo map skipped (the folder took too long to read).");
                }
            }
            string capabilities = _capabilityRegistry.BuildSystemInstruction(userQuery, "Workplace Agent", includeMatchedSkills: false,
                capableModel: _isCloudModeEnabled || capability?.SizeClass == LocalModelSizeClass.TenBPlus,
                skillToolAvailable: true);
            if (capabilities.Length > 0)
                systemPrompt += "\n\n" + capabilities;
            if (!_isWebSearchEnabled)
                systemPrompt += "\nWeb research is off. Use browser navigation only for an explicitly requested browser action.";

            _cancellationTokenSource?.Dispose();
            _cancellationTokenSource = new CancellationTokenSource();
            CancellationToken token = _cancellationTokenSource.Token;

            // A follow-up gets the earlier turns' steps as a record (not as calls to repeat),
            // plus the project workspace context.
            bool isContinuation = false;
            string effectiveGoal = userQuery;
            IReadOnlyList<AgentExchange>? initialHistory = null;
            List<string>? initialAllowList = null;
            // The model interprets intent from the message and record, without a phrase router
            // choosing whether tools are allowed or whether previous progress is relevant.
            AgentFollowUpKind followUpKind = _activeAgentTaskState == null
                ? AgentFollowUpKind.NewTask : AgentFollowUpKind.Contextual;

            if (_activeAgentTaskState != null)
            {
                isContinuation = true;
                _activeAgentTaskState.FileBackup ??= CreateAgentFileBackup();
                initialAllowList = _activeAgentTaskState.SessionAllowList;
                string? carryStatus = _activeAgentTaskState.LastStatusMessage;
                // A short summary of how the last turn ended, on top of the carried history.
                string previousRunDigest = AgentFollowUp.BuildRunDigest(
                        AgentContextManager.LastTurn(_activeAgentTaskState.AccumulatedExchanges),
                        _activeAgentTaskState.LastStatusMessage,
                        _activeAgentTaskState.StoppedOnStepLimit,
                        _backgroundTaskManager.ListTasks()
                            .Select(task => $"{task.Id} {task.Title} ({(task.IsRunning ? "running" : "finished")})")
                            .ToList());
                effectiveGoal = AgentContextManager.BuildContinuationGoal(
                    _activeAgentTaskState.OriginalGoal,
                    userQuery,
                    _activeAgentTaskState.TouchedFiles,
                    carryStatus,
                    _activeAgentTaskState.VerifiedDependencies,
                    _activeAgentTaskState.FileBackup.Saved.Count > 0 ? _activeAgentTaskState.FileBackup.Root : null,
                    followUpKind,
                    previousRunDigest);
                if (_activeAgentTaskState.Plan.HasOpenItems)
                {
                    effectiveGoal += "\n\n[YOUR PLAN FROM THE LAST TURN]\n" + _activeAgentTaskState.Plan.Render()
                        + "\nKeep it, change it or clear it with update_plan so it fits the current request.";
                }
                _activeAgentTaskState.LastTurnGoal = userQuery;
            }
            else
            {
                _activeAgentTaskState = new AgentActiveTaskState
                {
                    OriginalGoal = userQuery,
                    LastTurnGoal = userQuery,
                    FileBackup = CreateAgentFileBackup()
                };
            }

            AgentFileBackup fileBackup = _activeAgentTaskState.FileBackup!;
            int backupsBeforeRun = fileBackup.Saved.Count;

            // If documents or images are attached, inform the agent of their paths
            if (_documents.Count > 0)
            {
                string attached = AgentRunText.DescribeAttachments(_documents.Select(doc => (doc.Name, doc.IsImage, doc.FilePath, doc.OriginalPath)));
                string attachmentManifest = BuildWorkplaceAttachmentIndexBlock(userQuery);
                effectiveGoal = $"{effectiveGoal}\n\n{(string.IsNullOrWhiteSpace(attachmentManifest) ? attached : attached + "\n\n" + attachmentManifest.Trim())}";
            }

            // Rules the user set in earlier turns ride with the goal, which compaction never
            // drops; the model only sees the last few turns of the chat itself.
            string standingRules = ConstraintLedger.BuildBlock(AgentRunText.EarlierUserTurns(_chatHistory, userQuery));
            if (standingRules.Length > 0)
                effectiveGoal = $"{effectiveGoal}\n\n{standingRules}";
            if (repoMapSection.Length > 0)
                effectiveGoal = $"{effectiveGoal}\n\n{repoMapSection}";

            const string runTitle = "Agent Access";
            AgentRunCard runCard = StartAgentRunCard(userQuery, runTitle);

            // Typing while the agent works is how you steer it, so Send stays available: the
            // message reaches the agent at its next step (see TryPostMessageToRunningAgent).
            SendButton.IsEnabled = true;
            SendButton.ToolTip = "Send a steering message to the running agent.";

            // Extra High and Ultra no longer add a Critic: the run itself must check its changes,
            // and at Ultra a fresh review of the changed files sends real problems back to be
            // fixed in the same run (AgentQualityGates).

            EnsureAutoSessionTitle(userQuery);
            EnsureSessionTrackerUpdated(userQuery, "Agent execution started");

            UpdateStageIndicator(CouncilRole.Builder, false, false, false);

            int observationChars = AgentObservationBudget(tier, capability);
            int maxSteps = AgentPromptBuilder.MaxStepsFor(tier, EffortPolicy.Current, capability, _isCloudModeEnabled);
            bool onManagedSubscription = _isCloudModeEnabled && !_isHybridLocalCouncilSelected
                && _openRouterChatService.IsManagedEndpointModel(GetEffectiveCouncilModelId());
            maxSteps = EffortPolicy.CapManagedAgentSteps(
                maxSteps,
                AgentPromptBuilder.MaxStepsFor(tier, EffortLevel.High, capability, _isCloudModeEnabled),
                onManagedSubscription);
            AgentTurnPolicy turnPolicy = AgentTurnPolicy.For(followUpKind, tier).WithEffort(EffortPolicy.Current, tier);
            if (EffortPolicy.Current == EffortLevel.Ultra && tier == AgentTier.Full && !turnPolicy.AnswerOnly)
                turnPolicy = turnPolicy with
                {
                    Reviewer = (request, ct) => OnAgentUiThreadAsync(() => ReviewAgentWorkAsync(request, scope.WorkingDirectory, ct))
                };
            // Light effort, or "agent_autonomy" set to "off", keeps stopping for the user.
            if (!turnPolicy.AnswerOnly && EffortPolicy.Current != EffortLevel.Light
                && !string.Equals(AgentSettings.Read("agent_autonomy"), "off", StringComparison.OrdinalIgnoreCase))
            {
                AgentAutonomy autonomy = AgentAutonomy.For(tier, metered: onManagedSubscription, EffortPolicy.Current);
                // Waiting helps a busy server. A model running on this PC fails the same way again.
                if (!_isCloudModeEnabled)
                    autonomy = autonomy with { ModelRetries = 0 };
                turnPolicy = turnPolicy with { Autonomy = autonomy };
                systemPrompt += "\n\n" + AgentAutonomy.Instructions;
            }
            // Built only now: the model used to be built above this, so the work-to-completion
            // instructions just added never reached it (found 2026-12-20).
            IAgentModel model = BuildAgentModel(tier, systemPrompt, _chatHistory, observationChars);
            if (!string.IsNullOrWhiteSpace(model.Unavailable))
            {
                CompleteAgentRunCard(runCard, model.Unavailable!);
                FinishAgentRunUi();
                return;
            }
            if (turnPolicy.AnswerOnly)
                maxSteps = Math.Min(maxSteps, AgentTurnPolicy.QuestionTurnSteps);
            // A fingerprint of the system prompt: the same one turn after turn is what lets a
            // server reuse its prompt cache.
            _ = BackendLogService.LogEventAsync("Workplace.AgentPrompt",
                $"systemChars:{systemPrompt.Length} systemHash:{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(systemPrompt)))[..12]} goalChars:{effectiveGoal.Length}");
            AgentCompactionPolicy compaction = BuildAgentCompactionPolicy(capability, systemPrompt);
            turnPolicy = turnPolicy with { Compaction = compaction, ObservationChars = observationChars };
            // The project's own build or type check before the run may finish (not at Light, which
            // trades checks for speed, and not for sub-1B models, which cannot act on compiler output).
            // A build runs the project's own scripts and targets, so only in Auto mode: in Manual
            // every command waits for the user, and this one would not.
            ProjectCheckCommand? projectCheck = !turnPolicy.AnswerOnly && EffortPolicy.Current != EffortLevel.Light
                && _agentApprovalMode == AgentApprovalMode.Auto
                && tier != AgentTier.Micro && !_agentScopeEntireComputer
                && !string.Equals(AgentSettings.Read("agent_build_check"), "off", StringComparison.OrdinalIgnoreCase)
                    ? ProjectChecks.Detect(scope.WorkingDirectory)
                    : null;
            if (projectCheck != null)
            {
                turnPolicy = turnPolicy with
                {
                    ProjectCheck = (changed, ct) => projectCheck.Covers(changed)
                        ? ProjectChecks.RunAsync(projectCheck, ProjectChecks.DefaultTimeout, ct, scope).ContinueWith(t => (ProjectCheckResult?)t.Result, ct,
                            TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default)
                        : Task.FromResult<ProjectCheckResult?>(null)
                };
                LogActivity($"Agent Access: build check for this project: {projectCheck.Display}.");
            }
            // Built here because its size depends on the model's window. A small local window has
            // no room for it beside the summary already in the request: a live 8K run failed on
            // its follow-up (2026-11-27).
            AgentExchange? carried = null;
            if (isContinuation && tier != AgentTier.Micro && compaction.ContextTokens >= (_isCloudModeEnabled ? 8000 : 16000))
            {
                int freeTokens = compaction.ContextTokens - compaction.FixedPromptTokens - compaction.ReserveTokens;
                carried = AgentContextManager.BuildCarryOver(
                    _activeAgentTaskState!.AccumulatedExchanges, Math.Min(freeTokens * 7 / 8, 80_000));
                if (carried != null)
                    initialHistory = [carried];
            }
            LogActivity($"Computer Agent: {tier} tier, {EffortPolicy.Current} effort ({maxSteps} steps), {_agentApprovalMode} approval, {followUpKind} turn, scope {scope.Describe()}.");
            RelayStatusBlock.Text = "Agent working…";

            AgentRunJournal runJournal = BeginAgentRunJournal(fileBackup);
            var session = new AgentSession(
                scope,
                maxSteps,
                new AgentToolExecutor(
                    scope,
                    fileBackup,
                    _backgroundTaskManager,
                    _browserControl,
                    screenCaptureAsync: (maxWidth, ct) => Task.Run(
                        () => ComputerUseScreenCapture.CapturePrimaryScreenPng(maxWidth),
                        ct),
                    windowCaptureAsync: ComputerUseScreenCapture.CaptureForAgentAsync,
                    readBudgetChars: observationChars - 256,
                    screenshotDirectory: Path.Combine(AppDataPaths.Root, "WorkplaceCaptures"),
                    workplaceToolAsync: (call, ct) => OnAgentUiThreadAsync(() => ExecuteAgentWorkplaceToolAsync(call, ct)))
                {
                    DocumentTextReader = ReadAgentDocumentTextAsync,
                    ModelImageEncoder = EncodeScreenshotForModel,
                    Memory = projectMemory
                });
            session.ModelFailed = reason => _ = BackendLogService.LogEventAsync("ComputerAgent.ModelError", reason);
            // A follow-up continues the plan the last run left; a new task starts without one.
            session.Plan = isContinuation ? _activeAgentTaskState!.Plan : AgentPlan.Empty;
            if (session.Plan.HasOpenItems)
                ShowAgentPlan(runCard, session.Plan, userQuery);
            session.PlanChanged = plan => ShowAgentPlan(runCard, plan, userQuery);
            session.Narrated = narration =>
            {
                _liveNarration.Reset();
                ShowAgentNarration(runCard, narration);
            };
            session.Said = said => ShowAgentSaid(runCard, said);
            // A thinking model's reasoning goes into a collapsed "Thought for …" block on the card.
            // When it streamed live (OnReasoning), the card already has it and the turn is closed.
            // A step's thinking becomes a "Thinking process" row in the step list, between the
            // steps it led to (the owner's reference). The thinking block above the card shows
            // only the thinking streaming now, so nothing is shown twice.
            session.Reasoned = reasoning =>
            {
                _liveNarration.Reset();
                Dispatcher.BeginInvoke(() =>
                {
                    FlushLiveReasoning();
                    _liveReasoningThisTurn = false;
                    AgentRunCard live = _activeAgentRunCard ?? runCard;
                    live.Card.ClearLiveThinking();
                    string row = AgentActivityRows.ThoughtLine(reasoning);
                    if (row.Length == 0)
                        return;
                    live.StepLines.Add(row);
                    if (string.Equals(live.Status, StartingStatus, StringComparison.Ordinal))
                        live.Status = null;
                    live.Card.Content = live.Render();
                });
            };
            session.MessagesDelivered = count => ShowAgentNarration(runCard, count == 1
                ? "Read your message; adjusting the work to it while keeping the original task."
                : $"Read your {count} messages; adjusting the work to them while keeping the original task.");
            session.CompactionStarting = tokens => ShowCompactionStarted(runCard, tokens);
            session.ProjectChecked = check =>
            {
                string mark = check.Outcome switch
                {
                    ProjectCheckOutcome.Passed => "✓",
                    ProjectCheckOutcome.Failed => "✗",
                    _ => "⊘"
                };
                AppendAgentRunCardLine(_activeAgentRunCard ?? runCard, $"{mark} {ProjectChecks.Describe(check)}");
                _ = BackendLogService.LogEventAsync("ComputerAgent.BuildCheck",
                    $"{check.Command.Display} outcome:{check.Outcome} errors:{check.Errors.Count} took:{check.Took.TotalSeconds:0.0}s {check.Note}");
            };
            session.CompactionFinished = ShowCompactionFinished;
            session.Compacted = description =>
            {
                LogActivity("Agent Access: context compacted (" + description + ").");
                _ = BackendLogService.LogEventAsync("ComputerAgent.Compaction",
                    $"mode:{compaction.Mode} window:{compaction.ContextTokens} {description}");
            };
            var trackedSteps = new List<string>();
            AgentRunResult result;
            _agentSessionRunning = true;
            try
            {
                result = await session.RunAsync(
                    effectiveGoal,
                    _agentApprovalMode,
                    model,
                    RequestAgentApprovalAsync,
                    ReportAgentActivity,
                    token,
                    initialHistory,
                    initialAllowList,
                    onStep: step =>
                    {
                        NoteAgentModelResponding();
                        _ = BackendLogService.LogEventAsync("ComputerAgent.Tool",
                            $"tool:{step.Call.Tool} elapsedMs:{step.ElapsedMilliseconds} succeeded:{step.Result?.Succeeded}");
                        AppendAgentRunCardLine(runCard, AgentRunText.DescribeAgentStepLine(step));
                        if (step.Call.Tool == AgentToolNames.TakeScreenshot && step.Result is { Succeeded: true, ImagePath: { } imagePath })
                        {
                            Dispatcher.BeginInvoke(() =>
                            {
                                // A late UI callback must not reintroduce a thumbnail after the
                                // final response has cleared the transient thinking activity.
                                if (!ReferenceEquals(_activeAgentRunCard, runCard)) return;
                                runCard.Card.ViewedImagePaths = runCard.Card.ViewedImagePaths
                                    .Append(imagePath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                            });
                        }
                        RecordTrackedAgentFileStep(step, scope.WorkingDirectory);
                        trackedSteps.Add(WorkplaceTaskTrackerFileService.StepLine(step));
                        EnsureSessionTrackerUpdated(userQuery, step.Call.DescribeShort(), trackedSteps);
                    },
                    inbox: _agentInbox,
                    commandReviewMode: _commandReviewMode,
                    policy: turnPolicy);
            }
            catch (Exception ex)
            {
                await BackendLogService.LogErrorAsync("ComputerAgent", ex);
                // A provider failure gets a plain title and what to do (RunFailureAdvisor),
                // instead of a raw exception message.
                string stopText = $"The agent stopped: {ex.Message}";
                if (ex is not AgentFatalException && !token.IsCancellationRequested)
                {
                    RunFailureAdvice advice = RunFailureAdvisor.Classify(
                        ex is System.Net.Http.HttpRequestException http && http.StatusCode is { } status ? (int)status : null,
                        ex.Message);
                    if (ShowRunFailureCard(advice))
                    {
                        stopText = $"**{advice.Title}.** {advice.Hint}"
                            + (advice.RetryAfterSeconds is int wait ? $" You can try again in about {wait} s." : string.Empty)
                            + " Completed steps are kept; send \"continue\" to pick up from here.";
                    }
                }
                CompleteAgentRunCard(runCard, stopText);
                await OfferAgentUndoAsync(runJournal, runCard.Card);
                FinishAgentRunUi();
                if (!token.IsCancellationRequested)
                    CouncilRunFinished?.Invoke("Agent Access stopped with an error.");
                return;
            }
            finally
            {
                _agentSessionRunning = false;
                EndAgentRunJournal(fileBackup, runJournal);
            }

            if (_activeAgentTaskState != null)
            {
                _activeAgentTaskState.Plan = session.Plan;
                _activeAgentTaskState.StoppedOnStepLimit = result.StoppedOnStepLimit;
                _activeAgentTaskState.LastStatusMessage = result.FinalMessage;
                if (result.Exchanges != null && result.Exchanges.Count > 0)
                {
                    List<AgentExchange> taskHistory = AgentContextManager.AppendTurn(
                        _activeAgentTaskState.AccumulatedExchanges, result.Exchanges, carried, userQuery, result.FinalMessage);
                    _activeAgentTaskState.AccumulatedExchanges.Clear();
                    _activeAgentTaskState.AccumulatedExchanges.AddRange(taskHistory);
                    foreach (string file in AgentContextManager.ExtractTouchedFiles(result.Exchanges))
                        _activeAgentTaskState.TouchedFiles.Add(file);
                    foreach (string dep in AgentContextManager.ExtractVerifiedDependencies(result.Exchanges))
                        _activeAgentTaskState.VerifiedDependencies.Add(dep);
                }
                foreach (string allowed in session.SessionAllowList)
                {
                    if (!_activeAgentTaskState.SessionAllowList.Contains(allowed))
                        _activeAgentTaskState.SessionAllowList.Add(allowed);
                }
                if (!result.StoppedOnStepLimit && !result.Cancelled)
                {
                    _activeAgentTaskState.StoppedOnStepLimit = false;
                }
            }

            foreach (AgentStep step in result.Steps)
            {
                string outcome = step.Result == null
                    ? step.Note
                    : step.Result.Succeeded ? "ok" : "failed";
                LogActivity($"Agent · {step.Call.DescribeShort()} · {outcome}");
            }

            _ = BackendLogService.LogEventAsync(
                "ComputerAgent",
                $"tier:{tier} effort:{EffortPolicy.Current} mode:{_agentApprovalMode} turn:{followUpKind} steps:{result.Steps.Count}/{maxSteps} "
                + $"limit:{result.StoppedOnStepLimit} cancelled:{result.Cancelled}");

            string finalChatMessage = result.FinalMessage;

            EnsureSessionTrackerUpdated(userQuery, result.FinalMessage, result.Steps.Select(WorkplaceTaskTrackerFileService.StepLine));
            // Recorded after the tracker is written, so this turn shows as the latest summary now
            // and moves under "Earlier Turns" once the next one starts.
            _activeAgentTaskState?.Turns.Add(new AgentTurnRecord(
                userQuery, result.FinalMessage, result.Steps.Count, result.StoppedOnStepLimit));

            UpdateStageIndicator(null, false, true, false);

            string backupNote = AgentRunText.DescribeBackups(fileBackup, backupsBeforeRun);
            if (backupNote.Length > 0)
                finalChatMessage = $"{finalChatMessage}\n\n{backupNote}";

            _lastAgentRunResult = result;
            CompleteAgentRunCard(runCard, finalChatMessage);
            _chatHistory.Add(("assistant", finalChatMessage));
            UpdateWorkplaceTokenUsageIndicator();
            await OfferAgentUndoAsync(runJournal, runCard.Card);
            FinishAgentRunUi();
            if (!result.Cancelled && !token.IsCancellationRequested)
                CouncilRunFinished?.Invoke(result.StoppedOnStepLimit
                    ? "Agent Access reached its step limit. Open Axiom to review."
                    : "Agent Access run ended. Open Axiom to review the result.");
        }

        /// <summary>
        /// Picks how the agent talks to the model.
        /// </summary>
        /// <remarks>
        /// Cloud and Hybrid Local use the provider's own function calling with the agent's tools
        /// and nothing else. Routing them through the council executor was the original bug: that
        /// path rewrites the system prompt with council role identity and advertises web_search /
        /// run_python instead, so the model concluded it had no machine access and refused.
        /// </remarks>
        private IAgentModel BuildAgentModel(AgentTier tier, string systemPrompt, IReadOnlyList<(string Role, string Content)>? chatHistory, int observationChars)
        {
            if (_isCloudModeEnabled)
            {
                List<string>? imageDataUrls = null;
                var images = _documents
                    .Where(doc => doc.IsImage && !string.IsNullOrWhiteSpace(doc.MimeType) && !string.IsNullOrWhiteSpace(doc.Base64Data))
                    .Take(MaxCouncilVisionImagesPerTurn)
                    .ToList();
                if (images.Count > 0 && _openRouterChatService.SupportsImageInput(GetEffectiveCouncilModelId()))
                {
                    imageDataUrls = images
                        .Select(image => LocalVisionSupport.BuildImageDataUrl(image.MimeType, image.Base64Data))
                        .ToList();
                    LogActivity($"Agent Access: supplied {imageDataUrls.Count} image(s) to cloud model for vision.");
                }

                var cloudModel = new CloudAgentModel(
                    _openRouterChatService,
                    _isHybridLocalCouncilSelected
                        ? (_openRouterChatService.CustomEndpointConfiguredModelId ?? GetEffectiveCouncilModelId())
                        : GetEffectiveCouncilModelId(),
                    systemPrompt,
                    chatHistory,
                    imageDataUrls,
                    // Same threshold as Normal chat (High and up). The model's own thinking is
                    // then fitted to what it supports (NativeReasoning): an always-thinking model
                    // keeps a short think below High instead of being told to stop.
                    thinkingEnabled: EffortPolicy.RequestsReasoning(userEnabled: false))
                {
                    Limits = AgentTurnLimits.For(EffortPolicy.Current, selfHosted: _isHybridLocalCouncilSelected),
                    // A cut-off write_file is only kept when it creates a new file (see CloudAgentModel).
                    TargetExists = path =>
                    {
                        try
                        {
                            string root = BuildAgentScope().RootPath;
                            return File.Exists(Path.IsPathRooted(path) ? path : Path.Combine(root, path));
                        }
                        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
                        {
                            return true;
                        }
                    },
                };
                cloudModel.OnToolCallProgress = (toolName, chars) =>
                    ReportAgentActivityDetail(AgentRunText.DescribeToolCallProgress(toolName, chars));
                cloudModel.OnWaiting = message => ReportAgentActivityDetail(message);
                cloudModel.OnReasoning = QueueLiveReasoning;
                cloudModel.OnText = chunk =>
                {
                    NoteAgentModelResponding();
                    NoteAgentOutput(chunk);
                };
                cloudModel.OnTokenUsageRecorded = (promptTokens, completionTokens) =>
                {
                    _lastRolePromptTokenEstimates[CouncilRole.Builder] = promptTokens;
                    _lastRoleGeneratedTokenCounts[CouncilRole.Builder] = completionTokens;
                    RecordMeasuredContextUsage(promptTokens, completionTokens);
                    UpdateWorkplaceTokenUsageIndicator();
                };
                return cloudModel;
            }

            // A local GGUF has no tool-calling channel, so it is asked for the flat text protocol
            // and parsed back. internalInferenceStep keeps the council's own prompt scaffolding
            // out of the way.
            string builderModelPath = GetEffectiveRoleConfig(CouncilRole.Builder).ModelPath ?? string.Empty;
            // The family's own recommended sampling (its "precise coding" profile where the card
            // has one). Unknown models get null and keep the temperature below, as before.
            ModelSampling? agentSampling = ModelSettingsRegistry
                .Resolve(builderModelPath, ModelSettingsRegistry.UserEntries(OpenRouterChatService.ModelSettingsUserFilePath))
                .SamplingFor(LocalModelCapabilityProfile.IsLikelyReasoningModel(builderModelPath), ModelUse.Coding);
            if (agentSampling != null)
                LogActivity($"Agent Access: model settings for {Path.GetFileName(builderModelPath)}: temperature {agentSampling.Temperature}, top_p {agentSampling.TopP?.ToString() ?? "default"}, top_k {agentSampling.TopK?.ToString() ?? "default"}.");
            return new TextProtocolAgentModel(
                (prompt, transcript, cancellation) => OnAgentUiThreadAsync(async () =>
                {
                    ReasoningParser.ParsedResponse response = await ExecuteCouncilRoleAsync(
                        CouncilRole.Builder,
                        prompt,
                        transcript,
                        cancellation,
                        // Qwen3's model card: near-greedy decoding causes endless repetition; it
                        // recommends 0.6 (thinking) / 0.7. Other families keep a low setting.
                        temperatureOverride: IsQwen3Model(GetEffectiveRoleConfig(CouncilRole.Builder).ModelPath ?? string.Empty) ? 0.6f : 0.2f,
                        baseStateVault: null,
                        loadBaseState: false,
                        allowBatchRecovery: true,
                        showLiveCard: false,
                        maxGenerationTokensOverride: 2048,
                        contextSizeOverride: null,
                        useBuilderToolDecision: false,
                        outputGrammar: null,
                        allowAgenticPauses: false,
                        internalInferenceStep: true,
                        samplingOverride: agentSampling);
                    return response.Answer ?? string.Empty;
                }),
                systemPrompt,
                observationChars,
                chatHistory);
        }

        /// <summary>
        /// When the running agent compacts its history: the model's window, the output reserve,
        /// and the fixed prompt. It goes by size only: the cloud request trimmer keeps agent
        /// steps whatever their number. Cloud, Hybrid Local and 10B+ local models get a
        /// model-written checkpoint.
        /// </summary>
        private AgentCompactionPolicy BuildAgentCompactionPolicy(LocalModelCapabilityProfile? capability, string systemPrompt)
        {
            // System prompt plus the tool definitions (about 3K tokens for the agent's tools).
            int fixedTokens = AgentRunCompactor.EstimateTokens(systemPrompt) + 3000;
            if (_isCloudModeEnabled)
            {
                string modelId = _isHybridLocalCouncilSelected
                    ? (_openRouterChatService.CustomEndpointConfiguredModelId ?? GetEffectiveCouncilModelId())
                    : GetEffectiveCouncilModelId();
                return AgentCompactionPolicy.For(
                    _openRouterChatService.GetApproximateContextWindowTokens(modelId),
                    cloudOrHybrid: true,
                    LocalModelSizeClass.Unknown,
                    reserveTokens: _isHybridLocalCouncilSelected ? CloudAgentModel.HybridLocalTurnMaxTokens : CloudAgentModel.AgentTurnMaxTokens,
                    fixedPromptTokens: fixedTokens);
            }

            return AgentCompactionPolicy.For(
                (int)GetRoleContextSize(CouncilRole.Builder),
                cloudOrHybrid: false,
                capability?.SizeClass ?? LocalModelSizeClass.Unknown,
                reserveTokens: 2048,
                fixedPromptTokens: AgentRunCompactor.EstimateTokens(systemPrompt));
        }

        /// <summary>
        /// Ultra's fresh review: the same model, with a clean context, reads the request and the
        /// changed files as they are on disk now and lists concrete defects. Returns none on any
        /// failure, so a review problem never blocks a finished run.
        /// </summary>
        private async Task<IReadOnlyList<string>> ReviewAgentWorkAsync(AgentReviewRequest request, string? workingDirectory, CancellationToken token)
        {
            var files = await AgentRunText.ReadChangedFilesAsync(request.ChangedFiles, workingDirectory, token).ConfigureAwait(true);
            if (files.Count == 0)
                return [];

            string payload = AgentQualityGates.BuildReviewPayload(request.Goal, files);
            try
            {
                string reply;
                if (_isCloudModeEnabled)
                {
                    string modelId = _isHybridLocalCouncilSelected
                        ? (_openRouterChatService.CustomEndpointConfiguredModelId ?? GetEffectiveCouncilModelId())
                        : GetEffectiveCouncilModelId();
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                    limit.CancelAfter(TimeSpan.FromMinutes(_isHybridLocalCouncilSelected ? 8 : 4));
                    OpenRouterChatResponse response = await _openRouterChatService.SendConversationStreamAsync(
                        [new OpenRouterMessage("user", payload, PreserveFullText: true)],
                        AgentQualityGates.ReviewSystemPrompt,
                        thinkingEnabled: false,
                        modelId: modelId,
                        cancellationToken: limit.Token,
                        maxTokensOverride: 1500,
                        allowModelFallback: false).ConfigureAwait(true);
                    reply = response.Text ?? string.Empty;
                }
                else
                {
                    ReasoningParser.ParsedResponse response = await ExecuteCouncilRoleAsync(
                        CouncilRole.Builder,
                        AgentQualityGates.ReviewSystemPrompt,
                        payload,
                        token,
                        temperatureOverride: 0.2f,
                        baseStateVault: null,
                        loadBaseState: false,
                        allowBatchRecovery: true,
                        showLiveCard: false,
                        maxGenerationTokensOverride: 1024,
                        contextSizeOverride: null,
                        useBuilderToolDecision: false,
                        outputGrammar: null,
                        allowAgenticPauses: false,
                        internalInferenceStep: true).ConfigureAwait(true);
                    reply = response.Answer ?? string.Empty;
                }
                IReadOnlyList<string> issues = AgentQualityGates.ParseReviewIssues(reply);
                _ = BackendLogService.LogEventAsync("ComputerAgent.Review", $"files:{files.Count} issues:{issues.Count}");
                return issues;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _ = BackendLogService.LogEventAsync("ComputerAgent.Review", $"skipped: {ex.Message}");
                return [];
            }
        }

        /// <summary>
        /// Runs agent work that reads the view's controls on the UI thread. The session continues
        /// on a pool thread after its first tool, so a local model's second turn failed with
        /// "a different thread owns it" and the run ended after one action (live run, 2026-11-27).
        /// </summary>
        private Task<T> OnAgentUiThreadAsync<T>(Func<Task<T>> work) =>
            Dispatcher.CheckAccess() ? work() : Dispatcher.InvokeAsync(work).Task.Unwrap();

        /// <summary>How much of one tool result this run's model sees.</summary>
        private int AgentObservationBudget(AgentTier tier, LocalModelCapabilityProfile? capability)
        {
            int baseChars = AgentRunText.ObservationBudgetFor(tier);
            return tier == AgentTier.Full
                ? AgentOutputClip.ObservationBudget(baseChars, BuildAgentCompactionPolicy(capability, string.Empty).ContextTokens)
                : baseChars;
        }

        /// <summary>True while a Workplace run is working (the sidebar will not delete its session then).</summary>
        internal bool IsAgentRunActive => _isProcessing;

        // Streamed reasoning waits here briefly and reaches the card in batches (about 3 a second).
        private readonly System.Text.StringBuilder _liveReasoning = new();
        private int _liveReasoningFlushQueued;
        private volatile bool _liveReasoningThisTurn;

        private void QueueLiveReasoning(string delta)
        {
            NoteAgentOutput(delta);
            lock (_liveReasoning)
                _liveReasoning.Append(delta);
            _liveReasoningThisTurn = true;
            if (Interlocked.Exchange(ref _liveReasoningFlushQueued, 1) == 0)
                _ = Task.Delay(300).ContinueWith(_ => Dispatcher.BeginInvoke(FlushLiveReasoning), TaskScheduler.Default);
        }

        private void FlushLiveReasoning()
        {
            Interlocked.Exchange(ref _liveReasoningFlushQueued, 0);
            string text;
            lock (_liveReasoning)
            {
                text = _liveReasoning.ToString();
                _liveReasoning.Clear();
            }
            if (text.Length > 0)
                _activeAgentRunCard?.Card.AppendThinkingLive(text);
        }

        private void FinishAgentRunUi()
        {
            ReportAgentActivity(null);
            FlushLiveReasoning();
            _liveReasoningThisTurn = false;
            foreach (WorkplaceChatMessage card in _chatCards.Where(c => c.IsThinkingWorking).ToList())
                card.IsThinkingWorking = false;
            HideAgentApprovalBar();
            // A run that ends while its question is open leaves no card behind.
            _pendingAsk?.TrySetResult(null);
            _pendingAsk = null;
            HideAskPanel();
            _isProcessing = false;
            SendButton.IsEnabled = true;
            SendButton.ToolTip = _isSingleModelMode ? "Run Single Model Agent" : "Run Builder";
            SendButton.ToolTip = null;
            StopButton.IsEnabled = false;
            RelayStatusBlock.Text = "Ready";
            NotifyManagedUsageChangedIfActive();
        }

        /// <summary>A fresh copy folder for one task, after clearing out ones older than two weeks.</summary>
        private static AgentFileBackup CreateAgentFileBackup()
        {
            string folder = Path.Combine(AppDataPaths.Root, "AgentBackups");
            AgentFileBackup.PruneOld(folder, TimeSpan.FromDays(14));
            return new AgentFileBackup(Path.Combine(folder, DateTime.Now.ToString("yyyy-MM-dd_HHmmss")));
        }
    }
}
