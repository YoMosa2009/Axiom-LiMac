using Axiom.Core.Platform;
using Malx_AI;
using Malx_AI.Agent;

namespace Axiom.Core.Workplace;

/// <summary>Taking back what a run did to files, and going back to an earlier message.</summary>
internal sealed partial class AgentWorkspace
{
    private readonly List<(AgentRunJournal Journal, WorkplaceChatMessage Message)> _undoable = [];
    // Runs set aside because a later run (the blocker) wrote the same files.
    private readonly List<(AgentRunJournal Journal, WorkplaceChatMessage Message, AgentRunJournal Blocker)> _superseded = [];
    private readonly Dictionary<string, AgentRunJournal> _journals = [];

    private AgentRunJournal BeginJournal(AgentFileBackup backup)
    {
        var journal = new AgentRunJournal(Path.Combine(backup.Root, "runs", DateTime.Now.ToString("HHmmss_fff")));
        backup.Journal = journal;
        UiThread.Invoke(() =>
        {
            // The message that started this run is its checkpoint: rewinding to it undoes the run.
            if (Cards.LastOrDefault(card => card.Role == "user") is { CheckpointRoot: null } starter)
                starter.CheckpointRoot = journal.Root;
            _journals[journal.Root] = journal;
        });
        return journal;
    }

    private static void EndJournal(AgentFileBackup backup, AgentRunJournal journal)
    {
        if (ReferenceEquals(backup.Journal, journal))
            backup.Journal = null;
        if (!journal.IsSealed)
            journal.Seal();
    }

    private AgentRunJournal? LoadJournal(string root) => _journals.TryGetValue(root, out AgentRunJournal? live) ? live : AgentRunJournal.Load(root);

    /// <summary>Puts the list of changed files, and Undo, on the finished answer.</summary>
    private async Task OfferUndoAsync(AgentRunJournal journal, WorkplaceChatMessage message)
    {
        string? root = WholeComputer ? null : BuildScope().RootPath;
        IReadOnlyList<WorkplaceFileChange> changes = await Task.Run(() => journal.CaptureFileChanges(root));
        if (changes.Count == 0)
            return;
        UiThread.Invoke(() =>
        {
            message.FileChanges = WorkplaceFileChange.Merge(message.FileChanges.Concat(changes));
            foreach (var earlier in _undoable.Where(run => run.Journal.IsUndone || AgentRunJournal.TouchedSameFiles(run.Journal, journal)).ToList())
            {
                earlier.Message.CanUndoFileChanges = false;
                _undoable.Remove(earlier);
                if (!earlier.Journal.IsUndone)
                    _superseded.Add((earlier.Journal, earlier.Message, journal));
            }
            _undoable.Add((journal, message));
            message.CanUndoFileChanges = true;
        });
    }

    /// <summary>Puts back the files the run behind <paramref name="message"/> changed, if that is still possible.</summary>
    public async Task UndoAsync(WorkplaceChatMessage message)
    {
        int index = _undoable.FindIndex(run => ReferenceEquals(run.Message, message));
        if (index < 0)
            return;
        if (IsRunning)
        {
            ShowNotice("Wait for the current run to finish, then undo.");
            return;
        }
        AgentRunJournal journal = _undoable[index].Journal;
        bool latest = index == _undoable.Count - 1;
        message.CanUndoFileChanges = false;
        _undoable.RemoveAt(index);
        AgentUndoResult result = await Task.Run(journal.Undo);

        // Runs this one had set aside can be undone again, unless a file was changed since.
        var blocked = _superseded.Where(run => ReferenceEquals(run.Blocker, journal)).ToList();
        _superseded.RemoveAll(blocked.Contains);
        if (result.Skipped.Count == 0)
        {
            foreach (var run in blocked.OrderBy(run => Cards.IndexOf(run.Message)))
            {
                if (run.Journal.IsUndone || _undoable.Any(other => AgentRunJournal.TouchedSameFiles(other.Journal, run.Journal)))
                    continue;
                _undoable.Add((run.Journal, run.Message));
                run.Message.CanUndoFileChanges = true;
            }
        }

        string note = AgentRunText.DescribeAgentUndo(result, latest);
        ShowNotice(note);
        // The next run must know the files went back.
        _history.Add(("assistant", note));
        if (_task != null)
        {
            _task.LastStatusMessage += "\n\n(The user then undid this run: its file changes were reverted, so files it wrote are back to their earlier state or gone.)";
            _task.TouchedFiles.ExceptWith(result.Removed);
        }
        Save();
        Changed?.Invoke();
    }

    /// <summary>What a rewind would do, to show before it happens. Null when there is nothing to do.</summary>
    public WorkplaceRewindPlan? PlanRewind(WorkplaceChatMessage message, RewindScope scope)
    {
        int index = Cards.IndexOf(message);
        if (IsRunning || index < 0)
            return null;
        IReadOnlyList<string> roots = scope == RewindScope.ConversationOnly ? [] : WorkplaceRewind.JournalsToUndo(Cards.Select(card => card.CheckpointRoot).ToList(), index);
        List<AgentRunJournal> journals = roots.Select(LoadJournal).OfType<AgentRunJournal>().Where(journal => journal is { IsSealed: true, IsUndone: false }).ToList();
        if (scope == RewindScope.FilesOnly && journals.Count == 0)
            return null;
        return new WorkplaceRewindPlan(message, scope, roots, journals.Count,
            journals.SelectMany(journal => journal.ChangedFiles).Distinct().ToList(), Cards.Count - index - 1);
    }

    /// <summary>
    /// Goes back to before a message. Returns that message's text for the message box, or null when the conversation
    /// stayed as it is.
    /// </summary>
    public async Task<string?> RewindAsync(WorkplaceRewindPlan plan)
    {
        int index = Cards.IndexOf(plan.Message);
        if (IsRunning || index < 0)
            return null;
        RewindFileResult? result = null;
        if (plan.Scope != RewindScope.ConversationOnly)
        {
            // Nothing else may start while files are put back.
            IsRunning = true;
            Status = "Restoring files…";
            Changed?.Invoke();
            try
            {
                result = await Task.Run(() => WorkplaceRewind.UndoNewestFirst(plan.Roots, LoadJournal));
            }
            catch (Exception ex)
            {
                ShowNotice("Could not restore the files: " + ex.Message + " The conversation was not changed.");
                _ = BackendLogService.LogErrorAsync("Workplace.Rewind", ex);
                return null;
            }
            finally
            {
                IsRunning = false;
                Status = "Ready";
                Changed?.Invoke();
            }
            foreach (var run in _undoable.Where(run => run.Journal.IsUndone).ToList())
            {
                run.Message.CanUndoFileChanges = false;
                _undoable.Remove(run);
            }
            _superseded.RemoveAll(run => run.Journal.IsUndone || run.Blocker.IsUndone);
        }

        string prompt = plan.Message.Content;
        string note = WorkplaceRewind.Describe(plan.Scope, result, prompt);
        if (plan.Scope != RewindScope.FilesOnly)
        {
            while (Cards.Count > index)
                Cards.RemoveAt(Cards.Count - 1);
            _history.Clear();
            _history.AddRange(WorkplaceHistoryRestore.FromCards(Cards.Select(card => (card.Role, card.Content))));
            _task = null;
        }
        else if (_task != null && result != null)
        {
            _task.LastStatusMessage += "\n\n(The user then restored the files to before a later message: the agent's changes since then were reverted.)";
            _task.TouchedFiles.ExceptWith(result.Removed);
        }
        ShowNotice(note);
        if (plan.Scope != RewindScope.ConversationOnly)
            _history.Add(("assistant", note));
        Save();
        Changed?.Invoke();
        return plan.Scope == RewindScope.FilesOnly ? null : prompt;
    }
}

/// <summary>A rewind the user has yet to confirm.</summary>
internal sealed record WorkplaceRewindPlan(WorkplaceChatMessage Message, RewindScope Scope, IReadOnlyList<string> Roots, int Runs, IReadOnlyList<string> Files, int LaterMessages)
{
    public string Description
    {
        get
        {
            var parts = new List<string>();
            if (Scope != RewindScope.ConversationOnly)
                parts.Add(Runs == 0 ? "No agent file changes after this message."
                    : $"Undo {Runs} agent run{(Runs == 1 ? "" : "s")}: {Files.Count} file{(Files.Count == 1 ? "" : "s")} go back to how they were. Files you edited since are left alone.");
            if (Scope != RewindScope.FilesOnly)
                parts.Add($"Remove this message and the {LaterMessages} after it. Your message goes back in the box so you can edit and resend it.");
            if (Scope == RewindScope.ConversationOnly)
                parts.Add("Files stay as they are.");
            return string.Join("\n\n", parts);
        }
    }

    public string ConfirmLabel => Scope switch { RewindScope.FilesOnly => "Restore files", RewindScope.ConversationOnly => "Rewind conversation", _ => "Rewind" };
}
