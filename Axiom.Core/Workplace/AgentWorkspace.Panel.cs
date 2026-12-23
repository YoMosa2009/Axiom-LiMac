using System.Collections.ObjectModel;
using System.Text;
using Axiom.Core.Platform;
using Malx_AI;
using Malx_AI.Agent;
using Malx_AI.Mcp;

namespace Axiom.Core.Workplace;

/// <summary>What the side panel and the system log show: changed files, context use, outputs, background tasks.</summary>
internal sealed partial class AgentWorkspace
{
    private const int MaxLogEntries = 200;
    private const string CompactorPrompt = "You are a context compactor for a multi-role AI council. Keep durable facts, requirements, constraints, tool results, source-backed evidence, and unresolved tasks. Remove repetition and chatter. Be concise but not lossy.";

    private AgentRunJournal? _runningJournal;
    private int _trackerTokens = -1;
    private int? _measuredPrompt;
    private int _measuredReply, _measuredHistory;
    private DateTime? _measuredAt;
    private string? _measuredModel;

    // ── The system log ──────────────────────────────────────────────────

    /// <summary>What happened besides the conversation. Not saved: an old warning would look current later.</summary>
    public ObservableCollection<WorkplaceChatMessage> SystemLog { get; } = [];
    public int UnreadLogEntries { get; private set; }

    /// <summary>Only a "warning" or an "error" asks for attention; "system" entries are just kept.</summary>
    internal void AddLog(string role, string text) => UiThread.Invoke(() =>
    {
        SystemLog.Add(new WorkplaceChatMessage { Role = role, Content = text.Trim() });
        while (SystemLog.Count > MaxLogEntries)
            SystemLog.RemoveAt(0);
        if (role is "warning" or "error")
            UnreadLogEntries++;
        Changed?.Invoke();
    });

    public void ReadLog()
    {
        UnreadLogEntries = 0;
        Changed?.Invoke();
    }

    public void ClearLog()
    {
        SystemLog.Clear();
        ReadLog();
    }

    // ── Changed files, outputs, background tasks ────────────────────────

    /// <summary>All file changes of this session, each file once, with those of a run still working. Undone runs are left out.</summary>
    public Task<IReadOnlyList<WorkplaceFileChange>> SessionChangesAsync()
    {
        var runs = new List<(string? Root, AgentRunJournal? Journal, IReadOnlyList<WorkplaceFileChange> Changes)>();
        string? root = null;
        foreach (WorkplaceChatMessage card in Cards)
        {
            if (card.Role == "user")
                root = card.CheckpointRoot;
            if (card.FileChanges.Count > 0)
                runs.Add((root, root == null ? null : _journals.GetValueOrDefault(root), card.FileChanges));
        }
        AgentRunJournal? running = _runningJournal;
        string? folder = WholeComputer ? null : BuildScope().RootPath;
        return Task.Run(() =>
        {
            IEnumerable<WorkplaceFileChange> kept = runs
                .Where(run => run.Root == null || (run.Journal ?? AgentRunJournal.Load(run.Root)) is not { IsUndone: true }).SelectMany(run => run.Changes);
            return WorkplaceFileChange.Merge(running == null ? kept : kept.Concat(running.CaptureFileChanges(folder)));
        });
    }

    /// <summary>The last files the agent wrote, after its own task tracker.</summary>
    public IReadOnlyList<string> Outputs()
    {
        List<string> files = _touchedFiles.TakeLast(6).ToList();
        string tracker = TrackerPath();
        if (File.Exists(tracker) && !files.Contains(tracker))
            files.Insert(0, tracker);
        return files;
    }

    public IReadOnlyList<AgentBackgroundTaskSnapshot> BackgroundTasks => _backgroundTasks.ListTasks();
    public void StopBackgroundTask(string id) => _backgroundTasks.StopTask(id);

    /// <summary>The branch checked out in the project folder, or the start of the commit; null without git.</summary>
    public string? GitBranch()
    {
        try
        {
            string? folder = Directory.Exists(ProjectFolder) ? ProjectFolder : null;
            for (int i = 0; i < 6 && folder != null; i++, folder = Path.GetDirectoryName(folder))
            {
                string head = Path.Combine(folder, ".git", "HEAD");
                if (!File.Exists(head))
                    continue;
                string text = File.ReadAllText(head).Trim();
                const string branch = "ref: refs/heads/";
                return text.StartsWith(branch, StringComparison.Ordinal) ? text[branch.Length..].Trim() : text.Length >= 8 ? text[..8] : text;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return null;
    }

    /// <summary>Writes the session's state into its tracker file now. Returns the file.</summary>
    public string SaveTracker(string summary = "Session snapshot saved.")
    {
        UpdateTracker(Title, summary);
        Save();
        return TrackerPath();
    }

    // ── How full the context is ─────────────────────────────────────────

    private static int Tokens(string? text) => (int)Math.Ceiling((text?.Length ?? 0) / 4.0);

    private int HistoryTokens() => _history.Count > 0
        ? _history.Where(turn => turn.Role is "user" or "agent" or "assistant").Sum(turn => Tokens(turn.Content))
        : Cards.Where(card => card.Role is "user" or "agent" or "assistant").Sum(card => Tokens(card.Content));

    internal void NoteMeasuredContext(int sent, int received)
    {
        if (sent <= 0)
            return;
        (_measuredPrompt, _measuredReply, _measuredAt, _measuredModel, _measuredHistory) = (sent, Math.Max(0, received), DateTime.Now, MeasuredModel, HistoryTokens());
        Changed?.Invoke();
    }

    private string MeasuredModel => UsesCloudService ? RequestModelId : "local";

    private void ForgetMeasuredContext() => (_measuredPrompt, _measuredReply, _measuredAt, _measuredModel, _measuredHistory) = (null, 0, null, null, 0);

    private void SaveMeasuredContext(WorkplaceSessionSnapshot saved) =>
        (saved.LastMeasuredPromptTokens, saved.LastMeasuredCompletionTokens, saved.LastMeasuredAt, saved.LastMeasuredModelId, saved.LastMeasuredHistoryTokens)
            = (_measuredPrompt, _measuredReply, _measuredAt, _measuredModel, _measuredHistory);

    private void RestoreMeasuredContext(WorkplaceSessionSnapshot saved)
    {
        ForgetMeasuredContext();
        if (saved.LastMeasuredPromptTokens is > 0 && saved.LastMeasuredModelId is { Length: > 0 } model)
            (_measuredPrompt, _measuredReply, _measuredAt, _measuredModel, _measuredHistory)
                = (saved.LastMeasuredPromptTokens, Math.Max(0, saved.LastMeasuredCompletionTokens), saved.LastMeasuredAt, model, Math.Max(0, saved.LastMeasuredHistoryTokens));
    }

    /// <summary>When the provider last reported the size, if that is what <see cref="ContextUsage"/> shows.</summary>
    public DateTime? MeasuredAt => _measuredAt;

    /// <summary>The connected services. Set by the app; null until they are loaded.</summary>
    public Func<McpConnectorService?> Connectors { get; set; } = () => null;

    /// <summary>Tools of the connected services, for the context figures.</summary>
    public int ConnectorTools => Connectors() is { } connectors && connectors.IsAnyConnected() ? connectors.GetActiveTools(null).Count : 0;

    /// <summary>How many tracker files this session keeps as its memory: 0 or 1.</summary>
    public int MemoryFileCount => File.Exists(TrackerPath()) ? 1 : 0;

    /// <summary>How the model's context is used. The provider's own number where there is one, else an estimate.</summary>
    /// <param name="pending">The text in the message box.</param>
    public WorkplaceContextUsageResult ContextUsage(string pending)
    {
        int history = HistoryTokens();
        // Another model has another window, and a much smaller history was compacted: the old number says nothing then.
        if (_measuredPrompt != null && (_measuredModel != MeasuredModel || history < _measuredHistory - Math.Max(256, _measuredHistory / 10)))
            ForgetMeasuredContext();

        int messages = history + (_task?.AccumulatedExchanges.Sum(exchange => Tokens(exchange.Call.Tool) + Tokens(exchange.Observation)
            + exchange.Call.Arguments.Sum(argument => Tokens(argument.Key) + Tokens(argument.Value))) ?? 0);
        // Asked at every key press, so the file is read only after it was written.
        if (_trackerPath.Length == 0 || _trackerTokens < 0)
            _trackerTokens = Tokens(WorkplaceTaskTrackerFileService.ReadTrackerForCompactionContext(TrackerPath(), 3500));
        int connectorTools = ConnectorTools;
        var estimate = new WorkplaceContextEstimate(messages, AgentToolSchemas.All().Count * 165, connectorTools * 220,
            _skills.Skills.Count(skill => skill.IsAttached) * 280, 1100, connectorTools > 0 ? 420 : 0,
            _trackerTokens == 0 ? 0 : Math.Max(80, _trackerTokens), Tokens(pending));
        return WorkplaceContextUsage.Calculate(Math.Max(4096, ContextWindow), _measuredPrompt, _measuredReply, estimate,
            Math.Max(0, history - (_measuredHistory + _measuredReply)));
    }

    public static string FormatTokens(int tokens) =>
        tokens < 1024 ? tokens.ToString("N0") : tokens / 1024d >= 100 ? $"{tokens / 1024d:F0}K" : $"{tokens / 1024d:F1}K";

    /// <summary>Replaces the older part of the conversation by a summary that the same model writes.</summary>
    public async Task CompactNowAsync()
    {
        if (IsRunning)
        {
            ShowNotice("Wait for the current task to finish before compacting context.");
            return;
        }
        int before = HistoryTokens(), older = WorkplaceCompactionEngine.ComputeMessagesToCompress(_history.Count, Backend == WorkplaceBackend.Cloud ? 16 : 6);
        if (older == 0)
        {
            AddLog("system", "Nothing to compact yet: the recent messages are always kept.");
            return;
        }
        UpdateTracker(Title, "Manual context compaction requested.");
        List<(string Role, string Content)> old = _history.Take(older).ToList();
        IsRunning = true;
        Status = "Compacting context…";
        _stop = new CancellationTokenSource();
        Changed?.Invoke();
        try
        {
            string? summary = await SummarizeAsync(old, _stop.Token);
            if (_stop.IsCancellationRequested)
                return;
            _history.RemoveRange(0, older);
            _history.Insert(0, ("system", "[Context Summary] " + (summary ?? WorkplaceCompactionEngine.BuildFallbackSummary(old))));
            string tracker = WorkplaceTaskTrackerFileService.ReadTrackerForCompactionContext(TrackerPath(), 3500);
            if (!string.IsNullOrWhiteSpace(tracker))
                _history.Insert(1, ("system", "[Task Tracker (.md)]\n" + tracker));
            AddLog("system", $"Context compressed: {before} → {_history.Sum(turn => Tokens(turn.Content))} tokens");
        }
        finally
        {
            _stop.Dispose();
            _stop = null;
            IsRunning = false;
            Status = "Ready";
            Save();
            Changed?.Invoke();
        }
    }

    /// <summary>Null when no model could do it.</summary>
    private async Task<string?> SummarizeAsync(List<(string Role, string Content)> messages, CancellationToken token)
    {
        if (MissingModel() != null)
            return null;
        var text = new StringBuilder("""
            Summarize this conversation for future council context.
            Preserve: user requirements, decisions, constraints, source-backed facts with dates/sources, tool results, code/API details, unresolved issues, and any explicit user preferences.
            Discard: greetings, duplicated role chatter, failed drafts, repeated boilerplate, and low-value status messages.

            """);
        foreach ((string role, string content) in messages)
            text.AppendLine($"[{role}] {content}");
        string input = text.ToString();
        int room = (UsesCloudService ? _cloud.GetPromptTokenBudgetForModel(RequestModelId, 512) : Math.Max(512, _local.ContextTokens - 1200)) * 3;
        if (input.Length > room)
            input = input[^room..];
        try
        {
            string? reply = UsesCloudService
                ? (await _cloud.SendConversationAsync([new OpenRouterMessage("user", input)], CompactorPrompt, false, RequestModelId, null, token, allowModelFallback: false)).Text
                : await _local.CompleteAsync(CompactorPrompt, input, 1024, 0.2f, null, token);
            return string.IsNullOrWhiteSpace(reply) ? null : reply.Trim();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _ = BackendLogService.LogEventAsync("Workplace", "Compaction without a model: " + ex.Message);
            return null;
        }
    }
}
