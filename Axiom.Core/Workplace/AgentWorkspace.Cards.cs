using System.Text;
using Axiom.Core.Platform;
using Malx_AI;
using Malx_AI.Agent;

namespace Axiom.Core.Workplace;

/// <summary>What a run shows while it works: its card, the activity line, and what it asks the user.</summary>
internal sealed partial class AgentWorkspace
{
    private const string ThinkingLabel = "Thinking";

    private readonly LiveNarration _narration = new();
    private readonly StringBuilder _reasoning = new();
    private WorkplaceChatMessage? _compactionCard;
    private IDisposable? _activityTimer;
    private string _activity = string.Empty;
    private string _activityDetail = string.Empty;
    private DateTime _activitySince;
    private long _lastOutputTicks;
    private long _stoppedMidTurnTicks;
    private int _reasoningFlushQueued;
    private volatile bool _reasoningThisTurn;

    /// <summary>The one line about what is happening right now; empty when nothing runs.</summary>
    public string ActivityText { get; private set; } = string.Empty;

    /// <summary>The live activity line changed (twice a second during a run).</summary>
    public event Action? ActivityChanged;

    // ── The card ────────────────────────────────────────────────────────

    private AgentRunCard StartCard(string request)
    {
        string title = AgentCardLabels.AgentCardHeader(ModelLabel, null);
        var run = new AgentRunCard { Card = new WorkplaceChatMessage { Role = "agent", ModelLabel = title }, Goal = request, Title = title, Status = StartingStatus };
        run.Card.Content = run.Render();
        UiThread.Invoke(() =>
        {
            Cards.Add(run.Card);
            _card = run;
        });
        return run;
    }

    private void CompleteCard(AgentRunCard run, string message) => UiThread.Invoke(() =>
    {
        string text = run.FinalText(message, _task?.TouchedFiles);
        run.Status = null;
        run.Card.ViewedImagePaths = [];
        run.Card.Content = text;
        if (ReferenceEquals(_card, run))
            _card = null;
        Save();
    });

    private void ConnectCard(AgentSession session, AgentRunCard run, string request, AgentCompactionPolicy compaction)
    {
        session.ModelFailed = reason => _ = BackendLogService.LogEventAsync("ComputerAgent.ModelError", reason);
        session.PlanChanged = plan => ShowPlan(run, plan, request);
        session.Narrated = narration =>
        {
            _narration.Reset();
            ShowNarration(run, narration);
        };
        session.Said = said =>
        {
            // A real message to the user stays in the chat where it was said; the run goes on below it.
            if (!string.IsNullOrWhiteSpace(said))
                UiThread.Invoke(() => Cards.Add(run.SplitAfter(said, null)));
        };
        session.Reasoned = reasoning =>
        {
            _narration.Reset();
            UiThread.Invoke(() =>
            {
                FlushReasoning();
                _reasoningThisTurn = false;
                run.Card.ClearLiveThinking();
                if (AgentActivityRows.ThoughtLine(reasoning) is { Length: > 0 } row)
                    AddLine(run, row);
            });
        };
        session.MessagesDelivered = count => ShowNarration(run, count == 1
            ? "Read your message; adjusting the work to it while keeping the original task."
            : $"Read your {count} messages; adjusting the work to them while keeping the original task.");
        session.CompactionStarting = tokens =>
        {
            UiThread.Invoke(() =>
            {
                WorkplaceChatMessage next = run.SplitAfter(null, "Continuing the task");
                _compactionCard = new WorkplaceChatMessage
                {
                    Role = "compaction", IsCompacting = true,
                    Content = $"Compacting context (~{AgentCompactionNotice.Short(tokens)} tokens) so Axiom can keep going…"
                };
                Cards.Add(_compactionCard);
                Cards.Add(next);
            });
            ReportActivity("Compacting context");
        };
        session.CompactionFinished = notice => UiThread.Invoke(() =>
        {
            if (_compactionCard is not { } divider)
                return;
            _compactionCard = null;
            divider.IsCompacting = false;
            divider.Content = notice.AfterOverflow && notice.Changed
                ? $"The model's context was full. Compacted ~{AgentCompactionNotice.Short(notice.TokensBefore)} → ~{AgentCompactionNotice.Short(notice.TokensAfter)} tokens. Continuing your task."
                : notice.Summary;
        });
        session.Compacted = description => _ = BackendLogService.LogEventAsync("ComputerAgent.Compaction",
            $"mode:{compaction.Mode} window:{compaction.ContextTokens} {description}");
        session.ProjectChecked = check =>
        {
            string mark = check.Outcome switch { ProjectCheckOutcome.Passed => "✓", ProjectCheckOutcome.Failed => "✗", _ => "⊘" };
            UiThread.Invoke(() => AddLine(run, $"{mark} {ProjectChecks.Describe(check)}"));
        };
    }

    private void AddStep(AgentRunCard run, AgentStep step) => UiThread.Invoke(() =>
    {
        AddLine(run, AgentRunText.DescribeAgentStepLine(step));
        if (step.Call.Tool == AgentToolNames.TakeScreenshot && step.Result is { Succeeded: true, ImagePath: { } picture })
            run.Card.ViewedImagePaths = [.. run.Card.ViewedImagePaths.Append(picture).Distinct()];
    });

    private static void AddLine(AgentRunCard run, string line)
    {
        run.StepLines.Add(line);
        if (run.Status == StartingStatus)
            run.Status = null;
        run.Card.Content = run.Render();
    }

    private void ShowNarration(AgentRunCard run, string narration) => UiThread.Invoke(() =>
    {
        // Nothing may be drawn over a finished answer.
        if (string.IsNullOrWhiteSpace(narration) || run.Narration == narration || !ReferenceEquals(_card, run))
            return;
        run.Narration = narration;
        run.Card.Content = run.Render();
    });

    private void ShowPlan(AgentRunCard run, AgentPlan plan, string request)
    {
        if (_task != null)
            _task.Plan = plan;
        UiThread.Invoke(() =>
        {
            run.Plan = plan;
            run.Card.Content = run.Render();
        });
        UpdateTracker(request, "Plan updated");
    }

    // ── The activity line ───────────────────────────────────────────────

    private void ReportActivity(string? label) => UiThread.Invoke(() =>
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            _activityTimer?.Dispose();
            _activityTimer = null;
            _activity = _activityDetail = ActivityText = string.Empty;
            ActivityChanged?.Invoke();
            return;
        }
        if (_activity != label)
        {
            _activity = label;
            _activityDetail = string.Empty;
            _activitySince = DateTime.UtcNow;
        }
        _activityTimer ??= UiThread.StartTimer(TimeSpan.FromMilliseconds(500), RenderActivity);
        RenderActivity();
    });

    /// <summary>More about the current activity ("Writing a file · 3.2 KB").</summary>
    private void ReportActivityDetail(string detail)
    {
        NoteModelResponding();
        UiThread.Invoke(() =>
        {
            if (_activity.Length == 0)
                return;
            _activityDetail = detail ?? string.Empty;
            RenderActivity();
        });
    }

    private void RenderActivity()
    {
        if (_activity.Length == 0)
            return;
        string main = _activityDetail.Length > 0 ? _activityDetail : _activity;
        if (_activityDetail.Length == 0 && _activity == ThinkingLabel)
            main = DescribeModelWait(QuietSeconds()) ?? main;
        ActivityText = $"{main}  {(int)(DateTime.UtcNow - _activitySince).TotalSeconds}s ›";
        if (_card is { } run)
        {
            if (run.Status != ActivityText)
            {
                run.Status = ActivityText;
                run.Card.Content = run.Render();
            }
            if (_narration.TryTake(DateTime.UtcNow) is { } live)
                ShowNarration(run, live);
        }
        ActivityChanged?.Invoke();
    }

    private void NoteOutput(string? piece)
    {
        Interlocked.Exchange(ref _lastOutputTicks, DateTime.UtcNow.Ticks);
        _narration.Append(piece);
    }

    private void NoteModelResponding() => Interlocked.Exchange(ref _stoppedMidTurnTicks, 0);

    private int QuietSeconds()
    {
        long since = Math.Max(Interlocked.Read(ref _lastOutputTicks), _activitySince.Ticks);
        return (int)Math.Max(0, (DateTime.UtcNow - new DateTime(since, DateTimeKind.Utc)).TotalSeconds);
    }

    /// <summary>What a long wait for the model means, so that a quiet turn does not read as a frozen app.</summary>
    private string? DescribeModelWait(int seconds)
    {
        if (Backend != WorkplaceBackend.Hybrid)
            return seconds >= 45 ? "Waiting for the model to respond" : null;
        long stopped = Interlocked.Read(ref _stoppedMidTurnTicks);
        if (stopped != 0 && seconds >= 4 && DateTime.UtcNow - new DateTime(stopped, DateTimeKind.Utc) < TimeSpan.FromMinutes(15))
            return "Waiting for your Hybrid Local server: it is still finishing the reply that was stopped";
        if (seconds >= 180)
            return "Still waiting on your Hybrid Local server (it may also be busy with another request)";
        return seconds >= 20 ? "Your Hybrid Local model is working on this step" : null;
    }

    // Streamed reasoning reaches the card about three times a second.
    private void QueueReasoning(string piece)
    {
        NoteModelResponding();
        NoteOutput(piece);
        lock (_reasoning)
            _reasoning.Append(piece);
        _reasoningThisTurn = true;
        if (Interlocked.Exchange(ref _reasoningFlushQueued, 1) == 0)
            _ = Task.Delay(300).ContinueWith(_ => UiThread.Invoke(() =>
            {
                Interlocked.Exchange(ref _reasoningFlushQueued, 0);
                if (_reasoningThisTurn)
                    FlushReasoning();
            }), TaskScheduler.Default);
    }

    private void FlushReasoning()
    {
        string text;
        lock (_reasoning)
        {
            text = _reasoning.ToString();
            _reasoning.Clear();
        }
        if (text.Length > 0)
            _card?.Card.AppendThinkingLive(text);
    }

    // ── What the run asks ───────────────────────────────────────────────

    private AskUserSession _askSession = new(0);

    /// <summary>A step waiting for the user's yes or no, or null.</summary>
    public WorkplaceApproval? Approval { get; private set; }

    /// <summary>A question from the agent waiting for an answer, or null.</summary>
    public WorkplaceQuestion? Question { get; private set; }

    private async Task<AgentApprovalOutcome> RequestApprovalAsync(AgentToolCall call, string reason, CancellationToken token)
    {
        var approval = new WorkplaceApproval(call, reason);
        UiThread.Invoke(() =>
        {
            Approval?.Resolve(AgentApprovalOutcome.Deny);
            Approval = approval;
            Changed?.Invoke();
        });
        // A stopped run must not wait for an answer nobody will give: that is a no.
        using CancellationTokenRegistration stopped = token.Register(() => approval.Resolve(AgentApprovalOutcome.Deny));
        AgentApprovalOutcome outcome = await approval.Answer.ConfigureAwait(false);
        UiThread.Invoke(() =>
        {
            if (ReferenceEquals(Approval, approval))
                Approval = null;
            Changed?.Invoke();
        });
        return token.IsCancellationRequested ? AgentApprovalOutcome.Deny : outcome;
    }

    private async Task<bool> ApproveBrowserActionAsync(string preview, CancellationToken token) =>
        await RequestApprovalAsync(new AgentToolCall(AgentToolNames.BrowserControl, new Dictionary<string, string> { ["preview"] = preview }), "Browser interaction", token)
            .ConfigureAwait(false) == AgentApprovalOutcome.Approve;

    private async Task<string> AskUserAsync(IReadOnlyDictionary<string, string> arguments, CancellationToken token)
    {
        if (!AskUserRequest.TryParse(arguments, out AskUserRequest? request, out string error) || request == null)
            return "ERROR: " + error;
        AskUserSession session = _askSession;
        if (session.Refuse(request) is { } refusal)
            return refusal;

        var question = new WorkplaceQuestion(request);
        UiThread.Invoke(() =>
        {
            Question?.Close();
            Question = question;
            ReportActivity("Waiting for your answer");
            Changed?.Invoke();
        });
        Attention?.Invoke("Axiom has a question for you. Open Axiom to answer it.");
        using CancellationTokenRegistration stopped = token.Register(question.Close);
        IReadOnlyList<AskAnswer>? answers = await question.Answer.ConfigureAwait(false);
        UiThread.Invoke(() =>
        {
            if (ReferenceEquals(Question, question))
                Question = null;
            if (!token.IsCancellationRequested)
                ReportActivity("Working");
            Changed?.Invoke();
        });
        token.ThrowIfCancellationRequested();
        answers ??= request.Questions.Select(_ => AskAnswer.Skip).ToList();
        string result = session.RecordAnswers(request, answers);
        AddCard("user", AgentRunText.DescribeAnswersForChat(request, answers));
        return result;
    }

    // ── Tools that need the Workplace ───────────────────────────────────

    private readonly AxiomCapabilityRegistry _skills;
    private readonly AgentBackgroundBrowser _browser;
    private readonly WebSearchService _webSearch = new();

    /// <summary>The web search of the agent. A test answers it itself.</summary>
    internal Func<string, CancellationToken, Task<string>>? SearchWeb { get; set; }

    /// <summary>Opens a page in the user's own browser. A test answers it itself.</summary>
    internal Func<string, AgentToolResult> OpenPage { get; set; } = url => BrowserControlService.OpenInBrowser(BrowserControlService.DetectSingleBrowser(), url);

    private AgentToolResult OpenForUser(string url)
    {
        _liveBrowser?.Reset();
        _browser.ShownToUser = true;
        return OpenPage(url);
    }

    /// <summary>Null hands the call back to the shared tool code.</summary>
    private async Task<AgentToolResult?> RunWorkplaceToolAsync(AgentToolCall call, CancellationToken token)
    {
        if (call.Tool.Equals(AgentToolNames.UseSkill, StringComparison.OrdinalIgnoreCase))
        {
            string procedure = _skills.ReadAttachedSkill(call.Arg("name"));
            return procedure.Length == 0 ? AgentToolResult.Fail("Choose an exact name or ID from the attached Skill catalog.") : AgentToolResult.Ok(procedure);
        }
        if (call.Tool.Equals(AgentToolNames.TakeScreenshot, StringComparison.OrdinalIgnoreCase))
            return await _browser.TryScreenshotAsync(call, token).ConfigureAwait(false);
        if (call.Tool.Equals(AgentToolNames.AskUser, StringComparison.OrdinalIgnoreCase))
            return AgentToolResult.Ok(await AskUserAsync(call.Arguments, token).ConfigureAwait(false));

        string url = call.Arg("url");
        switch (call.Arg("action").Trim().ToLowerInvariant())
        {
            case "search":
                if (!WebSearchEnabled)
                    return AgentToolResult.Fail("Web search is disabled.");
                if (string.IsNullOrWhiteSpace(url))
                    return AgentToolResult.Fail("Provide a web search query.");
                string found = await (SearchWeb ?? _webSearch.SearchTopSnippetsForNormalChatAsync)(url, token).ConfigureAwait(false);
                return found.Contains("[[WEB SEARCH DATA]]", StringComparison.OrdinalIgnoreCase) && found.Contains("[[END WEB SEARCH DATA]]", StringComparison.OrdinalIgnoreCase)
                    ? AgentToolResult.Ok(found)
                    : AgentToolResult.Fail(string.IsNullOrWhiteSpace(found) ? "No web results were found." : found);

            case "open" or "navigate":
                // Shown to the user only when they asked to see it.
                return call.Arg("visible").Trim().ToLowerInvariant() is "true" or "1" or "yes"
                    ? RefuseOutsidePage(url) ?? OpenForUser(url)
                    : await _browser.OpenAsync(url, token, BuildScope()).ConfigureAwait(false);

            case "read" or "read_page" or "fetch" when string.IsNullOrWhiteSpace(url):
                return !_browser.ShownToUser && _browser.HasPage
                    ? await _browser.DescribePageAsync(includeText: true, token).ConfigureAwait(false)
                    : AgentToolResult.Fail("No page is open. Use browser_control read_page with a URL, or open one first.");

            case "inspect" or "click" or "fill":
                string action = call.Arg("action").Trim().ToLowerInvariant();
                return _browser.ShownToUser
                    ? await UseLiveBrowserAsync(action, call.Arg("target_id"), call.Arg("text"), token).ConfigureAwait(false)
                    : await _browser.ActAsync(action, call.Arg("target_id"), call.Arg("text"), token).ConfigureAwait(false);
        }
        return null;
    }
}

/// <summary>One step that waits for the user. The first answer counts.</summary>
internal sealed class WorkplaceApproval(AgentToolCall call, string reason)
{
    private readonly TaskCompletionSource<AgentApprovalOutcome> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string Title => AgentRunText.ApprovalTitle(call);
    public string Detail => AgentRunText.DescribeCallForApproval(call);
    public string Reason => reason;
    public bool CanAlwaysAllow => call.Tool.Equals(AgentToolNames.RunCommand, StringComparison.OrdinalIgnoreCase);
    public Task<AgentApprovalOutcome> Answer => _answer.Task;

    public void Resolve(AgentApprovalOutcome outcome) => _answer.TrySetResult(outcome);
}

/// <summary>A question card: what was picked so far on each page, and the wait for the answer.</summary>
internal sealed class WorkplaceQuestion
{
    private readonly TaskCompletionSource<IReadOnlyList<AskAnswer>?> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HashSet<string>[] _picked;
    private readonly string[] _written;

    public WorkplaceQuestion(AskUserRequest request)
    {
        Request = request;
        _picked = request.Questions.Select(_ => new HashSet<string>(StringComparer.Ordinal)).ToArray();
        _written = request.Questions.Select(_ => string.Empty).ToArray();
    }

    public AskUserRequest Request { get; }
    public int Page { get; private set; }
    public AskQuestion Current => Request.Questions[Page];
    public bool IsLast => Page == Request.Questions.Count - 1;
    public string Written { get => _written[Page]; set => _written[Page] = value ?? string.Empty; }
    public Task<IReadOnlyList<AskAnswer>?> Answer => _answer.Task;

    public bool IsPicked(string label) => _picked[Page].Contains(label);

    public void Toggle(string label)
    {
        if (!Current.MultiSelect)
        {
            _picked[Page].Clear();
            _picked[Page].Add(label);
        }
        else if (!_picked[Page].Remove(label))
            _picked[Page].Add(label);
    }

    /// <summary>One choice answers a single-choice question: go straight on, except on the last page.</summary>
    public void Choose(string label)
    {
        bool answered = !Current.MultiSelect;
        Toggle(label);
        if (answered && !IsLast)
            GoTo(Page + 1);
    }

    public void GoTo(int page) => Page = Math.Clamp(page, 0, Request.Questions.Count - 1);

    /// <summary>Text from the message box answers the page that is open; the other pages keep what was chosen.</summary>
    public void AnswerWith(string text)
    {
        Written = text;
        Submit();
    }

    public void Submit() => _answer.TrySetResult(Request.Questions.Select((question, i) =>
    {
        List<string> picked = question.Options.Select(option => option.Label).Where(_picked[i].Contains).ToList();
        string written = _written[i].Trim();
        return picked.Count == 0 && written.Length == 0 ? AskAnswer.Skip : new AskAnswer(picked, written, false);
    }).ToList());

    public void SkipAll() => _answer.TrySetResult(Request.Questions.Select(_ => AskAnswer.Skip).ToList());

    /// <summary>Ends the wait without an answer.</summary>
    public void Close() => _answer.TrySetResult(null);
}
