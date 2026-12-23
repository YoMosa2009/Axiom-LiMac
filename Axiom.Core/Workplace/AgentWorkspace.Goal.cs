using System.Text.Json;
using Malx_AI;
using Malx_AI.Agent;

namespace Axiom.Core.Workplace;

/// <summary>
/// Long goals (/goal), as in WorkplaceView.Goal.cs of the Windows app: the agent works toward one goal over several
/// runs, one after another, while Axiom is open and idle. The goal is saved with the session; one that was working when
/// Axiom closed comes back paused, because files may have changed.
/// </summary>
internal sealed partial class AgentWorkspace
{
    private bool _goalRunInFlight, _goalLoopRuns, _closing;
    private AgentRunResult? _lastResult;

    /// <summary>The goal of this session, or null.</summary>
    public WorkplaceGoalState? Goal { get; private set; }

    /// <summary>The pause between two goal runs; short in tests.</summary>
    internal bool GoalLoopRuns => _goalLoopRuns;
    internal TimeSpan GoalPause { get; set; } = TimeSpan.FromMilliseconds(1200);

    private void RestoreGoal(WorkplaceGoalState? saved)
    {
        Goal = null;
        if (saved == null || string.IsNullOrWhiteSpace(saved.Objective))
            return;
        // A copy: the saved session is shared with the session list.
        Goal = JsonSerializer.Deserialize<WorkplaceGoalState>(JsonSerializer.Serialize(saved));
        if (Goal != null)
            WorkplaceGoals.RestoreAfterRestart(Goal);
    }

    /// <summary>Does what "/goal ..." asks. False when it has to wait for the run, so that the text stays in the box.</summary>
    private bool RunGoalCommand(GoalCommand command)
    {
        // Pause, remove and status work during a run; a new goal or a resume waits for its end.
        if (IsRunning && command.Kind is GoalCommandKind.Set or GoalCommandKind.Resume)
        {
            ShowNotice("Axiom is still working. Set or resume a goal once this run finishes, or press Stop first.");
            return false;
        }
        switch (command.Kind)
        {
            case GoalCommandKind.Set:
                Goal = WorkplaceGoals.Create(command.Argument, EffortPolicy.Current);
                ShowNotice($"Goal set: {Goal.Objective}" + (string.IsNullOrWhiteSpace(Goal.DoneWhen) ? string.Empty : $"\nDone when: {Goal.DoneWhen}")
                    + $"\nAxiom works on it in up to {Goal.MaxRuns} runs, one after another, and stops when it is done, needs you, or stops making progress. Pause it any time from the bar above the message box.");
                GoalChanged();
                _ = RunGoalLoopAsync(resumed: false);
                break;
            case GoalCommandKind.Pause:
                PauseGoal();
                break;
            case GoalCommandKind.Resume:
                ResumeGoal();
                break;
            case GoalCommandKind.Clear:
                ClearGoal();
                break;
            default:
                ShowNotice(Goal == null
                    ? "No goal yet. Type /goal followed by what you want done, for example: /goal add dark mode to the settings page, done when it builds and the toggle works."
                    : $"Goal: {Goal.Objective}\n{WorkplaceGoals.StatusLabel(Goal)}{(string.IsNullOrWhiteSpace(Goal.StatusReason) ? string.Empty : ". " + Goal.StatusReason)}");
                Changed?.Invoke();
                break;
        }
        return true;
    }

    /// <summary>Runs goal turns one after another while the goal stays active and nothing else runs.</summary>
    private async Task RunGoalLoopAsync(bool resumed)
    {
        if (_goalLoopRuns)
            return;
        _goalLoopRuns = true;
        try
        {
            bool first = true;
            while (!_closing && Goal is { Status: WorkplaceGoalStatus.Active } goal)
            {
                // The user's own message wins.
                while (IsRunning)
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(500, GoalPause.TotalMilliseconds)));
                if (!first)
                    await Task.Delay(GoalPause);
                if (Goal != goal || goal.Status != WorkplaceGoalStatus.Active || IsRunning || _closing)
                    continue;

                _lastResult = null;
                _goalRunInFlight = true;
                try
                {
                    await SendAsync(WorkplaceGoals.RunLabel(goal), WorkplaceGoals.BuildRunPrompt(goal, resumed && first), goal.Objective);
                }
                finally
                {
                    _goalRunInFlight = false;
                }
                first = false;
                if (Goal != goal || _closing)
                    continue;

                GoalRunOutcome outcome;
                if (_lastResult is { } result)
                {
                    bool madeProgress = result.Steps.Any(step => step.Result is { Succeeded: true }
                        && (AgentSession.IsProgressTool(step.Call.Tool) || string.Equals(step.Call.Tool, AgentToolNames.RunCommand, StringComparison.OrdinalIgnoreCase)));
                    outcome = WorkplaceGoals.RecordRun(goal, result.FinalMessage, madeProgress, result.Cancelled);
                }
                else
                {
                    goal.RunsUsed++;
                    goal.Status = WorkplaceGoalStatus.Paused;
                    goal.StatusReason = "Paused: the last run stopped before it finished (see the message above).";
                    outcome = GoalRunOutcome.PausedStopped;
                }
                AnnounceGoalOutcome(goal, outcome);
                if (outcome != GoalRunOutcome.ContinueNext)
                    break;
            }
        }
        catch (Exception ex)
        {
            _ = BackendLogService.LogErrorAsync("Workplace.Goal", ex);
            PauseGoal("Paused: " + ex.Message);
        }
        finally
        {
            _goalLoopRuns = false;
        }
    }

    private void AnnounceGoalOutcome(WorkplaceGoalState goal, GoalRunOutcome outcome)
    {
        string? text = outcome switch
        {
            GoalRunOutcome.Completed => $"Goal done in {goal.RunsUsed} run{(goal.RunsUsed == 1 ? "" : "s")}."
                + (string.IsNullOrWhiteSpace(goal.Evidence) ? string.Empty : $" Checked: {goal.Evidence}"),
            GoalRunOutcome.ContinueNext => null,
            GoalRunOutcome.BudgetReached => $"Goal stopped. {goal.StatusReason}",
            _ => $"Goal paused. {goal.StatusReason} Press Resume on the goal bar to carry on."
        };
        if (text != null)
            ShowNotice(text);
        _ = BackendLogService.LogEventAsync("Workplace.Goal", $"outcome:{outcome} runs:{goal.RunsUsed}/{goal.MaxRuns} noProgress:{goal.NoProgressRuns}");
        GoalChanged();
    }

    public void PauseGoal(string reason = "Paused by you.")
    {
        if (Goal == null)
            return;
        if (Goal.Status == WorkplaceGoalStatus.Active)
        {
            Goal.Status = WorkplaceGoalStatus.Paused;
            Goal.StatusReason = reason;
            Goal.UpdatedAt = DateTime.Now;
        }
        // The run in progress finishes its current step and stops; the goal stays paused.
        if (_goalRunInFlight)
            Stop();
        GoalChanged();
    }

    public void ResumeGoal()
    {
        if (Goal == null || Goal.Status == WorkplaceGoalStatus.Complete)
        {
            ShowNotice(Goal == null ? "There is no goal to resume. Type /goal followed by what you want done."
                : "That goal is done. Type /goal with a new goal to start another.");
            return;
        }
        WorkplaceGoals.Resume(Goal, EffortPolicy.Current);
        GoalChanged();
        _ = RunGoalLoopAsync(resumed: true);
    }

    public void ClearGoal()
    {
        if (Goal == null)
            return;
        bool running = _goalRunInFlight && IsRunning;
        Goal = null;
        if (running)
            Stop();
        ShowNotice("Goal removed." + (running ? " The run in progress was stopped." : string.Empty));
        GoalChanged();
    }

    private void GoalChanged()
    {
        Save();
        Changed?.Invoke();
    }
}
