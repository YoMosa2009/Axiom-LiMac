using Axiom.Core.ComputerUse;
using Axiom.Core.Platform;
using Malx_AI;
using Malx_AI.Agent;
using Malx_AI.ComputerUse;

namespace Axiom.Core.Workplace;

/// <summary>@ComputerUse in the conversation, as RunComputerUseSessionFromChatAsync shows it in the Windows app.</summary>
internal sealed partial class AgentWorkspace
{
    private ComputerUseAgent? _computerUse;

    /// <summary>Set by the app, which has the windows of a session.</summary>
    public ComputerUseAgent? ComputerUse
    {
        get => _computerUse;
        set
        {
            _computerUse = value;
            RestoreComputerUse(Sessions.Current.Snapshot);
        }
    }

    /// <summary>Follow-up messages go to the desktop until <see cref="LeaveComputerUse"/>.</summary>
    public bool StaysOnDesktop => ComputerUse?.HasContext == true;

    public void LeaveComputerUse()
    {
        if (!StaysOnDesktop || IsRunning)
            return;
        ComputerUse!.ClearContext();
        ShowNotice(ComputerUseAgent.ClearedNotice);
        Save();
        Changed?.Invoke();
    }

    private void SaveComputerUse(WorkplaceSessionSnapshot saved)
    {
        if (ComputerUse == null)
            return;
        (saved.ComputerUseGoal, saved.ComputerUseSummary, saved.ComputerUseApplication) = (ComputerUse.Goal, ComputerUse.Summary, ComputerUse.Application);
        saved.ComputerUseActive = ComputerUse.HasContext;
    }

    private void RestoreComputerUse(WorkplaceSessionSnapshot saved)
    {
        string goal = saved.ComputerUseGoal ?? string.Empty, summary = saved.ComputerUseSummary ?? string.Empty;
        // A session that ended before its task was saved.
        if (saved.ComputerUseActive != false && string.IsNullOrWhiteSpace(goal)
            && saved.ChatCards.LastOrDefault(card => card.Role == "user") is { } user && ComputerUseMention.IsInvoked(user.Content))
        {
            goal = ComputerUseMention.StripMentions(user.Content);
            summary = saved.ChatCards.LastOrDefault(card => card.Role == "agent")?.Content ?? string.Empty;
        }
        ComputerUse?.Restore(goal, summary, saved.ComputerUseApplication);
    }

    private async Task<bool> RunComputerUseAsync(string text)
    {
        if (MissingModel() is { } missing)
        {
            ShowNotice(missing);
            return false;
        }
        // The chat so far goes to the model; the message itself is the goal.
        var chat = Cards.Select(card => (card.Role, card.Content)).ToList();
        Failure = null;
        IsRunning = true;
        ClearForNewRun();
        _stop = new CancellationTokenSource();
        SetTitleFrom(ComputerUseMention.StripMentions(text) is { Length: > 0 } goal ? goal : text);
        ReportActivity("Working");
        AddCard("user", text);
        _history.Add(("user", text));
        Save();
        Changed?.Invoke();
        AgentRunCard? run = null;
        try
        {
            await ComputerUse!.RunAsync(new ComputerUseRequestContext
            {
                Cloud = _cloud, Local = _local, Backend = Backend, ModelId = SelectedModelId, ModelLabel = ModelLabel,
                Autopilot = ApprovalMode == AgentApprovalMode.Auto, Chat = chat, EvidenceKey = "workplace-" + _knowledgeBaseId, Connectors = Connectors(),
                Notice = ShowNotice,
                Started = started =>
                {
                    AgentRunCard card = run = StartCard(started);
                    return line => UiThread.Invoke(() => AddLine(card, line));
                },
                Finished = answer =>
                {
                    CompleteCard(run!, answer);
                    _history.Add(("assistant", answer));
                },
                Attention = message => Attention?.Invoke(message),
            }, text, Stop, _stop.Token);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            ShowNotice("Computer Use stopped by the user.");
        }
        catch (Exception ex)
        {
            _ = BackendLogService.LogErrorAsync("Workplace.ComputerUse", ex);
            ShowNotice("Computer Use could not start: " + ex.Message);
        }
        finally
        {
            FinishRun();
        }
        return true;
    }
}
