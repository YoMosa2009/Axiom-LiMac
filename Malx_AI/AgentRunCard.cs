using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Malx_AI.Agent;

namespace Malx_AI;

/// <summary>A running agent's card: its steps, plan and status, and how they are written.</summary>
internal sealed class AgentRunCard
{
    public required WorkplaceChatMessage Card { get; set; }
    public required string Goal { get; init; }
    public required string Title { get; init; }
    public List<string> StepLines { get; } = new();

    /// <summary>Names this card's step list, so whether it is open survives every redraw.</summary>
    public string ActivityId { get; private set; } = NewActivityId();

    private static string NewActivityId() => "run-" + Guid.NewGuid().ToString("N")[..12];

    /// <summary>Steps that were actions (not thinking rows).</summary>
    public int ActionCount => StepLines.Count(l => !l.StartsWith(AgentActivityRows.ThoughtMark, StringComparison.Ordinal));

    /// <summary>What is happening right now, shown in italics under the steps.</summary>
    public string? Status { get; set; }

    /// <summary>
    /// What the model says it is doing now (a sentence and a half), shown under the title
    /// so the card reads as the model's own account, not just a list of commands.
    /// </summary>
    public string? Narration { get; set; }

    /// <summary>The agent's live checklist (update_plan), shown above the steps.</summary>
    public AgentPlan? Plan { get; set; }

    public string Render()
    {
        var builder = new StringBuilder();
        // The run kind and model are in the card header (AgentCardLabels.AgentCardHeader).
        // The plan is its own compact checklist and the steps are muted one-liners
        // (AgentCardMarkup), so the two no longer run together as one bold list.
        if (Plan is { IsEmpty: false })
            builder.Append(RenderPlan(Plan)).Append("\n\n");
        if (StepLines.Count > 0)
            builder.Append(ActivityBlock());
        // The model's own "doing now" sentence sits under the compacted steps, where the
        // eye lands while the run is working.
        if (!string.IsNullOrWhiteSpace(Narration))
        {
            if (StepLines.Count > 0 || Plan is { IsEmpty: false })
                builder.Append("\n\n");
            builder.Append("› ").Append(Narration);
        }
        if (!string.IsNullOrWhiteSpace(Status))
        {
            if (builder.Length > 0)
                builder.Append("\n\n");
            builder.Append('_').Append(Status).Append('_');
        }
        return builder.ToString().TrimEnd();
    }

    /// <summary>
    /// What a card keeps once the run moves on to a new card below it: the steps it
    /// showed, without the live plan, "doing now" line or status (those move to the new
    /// card, so they are not repeated on every earlier card).
    /// </summary>
    public string RenderFrozen()
        => StepLines.Count == 0
            ? string.Empty
            // Every step, closed: the list opens, so nothing needs folding away (folded
            // steps on a finished card could never be seen again).
            : AgentCardMarkup.Activity(StepLines, AgentCardMarkup.DonePrefix + ActivityId + " " + AgentActivityRows.Summary(StepLines));

    /// <summary>
    /// The latest steps (thinking rows count as steps, so twice the usual number), with
    /// the summary of the whole run so far, not only of the rows shown.
    /// </summary>
    private string ActivityBlock()
        => AgentCardMarkup.Activity(
            AgentCardLabels.CompactLiveSteps(StepLines, AgentCardLabels.LiveVisibleSteps * 2),
            ActivityId + " " + AgentActivityRows.Summary(StepLines));

    /// <summary>
    /// Ends the current card with <paramref name="tail"/> under its steps and starts a
    /// fresh card for the rest of the run. Returns the new card for the caller to add.
    /// </summary>
    public WorkplaceChatMessage SplitAfter(string? tail, string? newStatus)
    {
        string frozen = RenderFrozen();
        if (!string.IsNullOrWhiteSpace(tail))
            frozen = frozen.Length == 0 ? tail.Trim() : frozen + "\n\n" + tail.Trim();
        Card.Content = frozen;
        Card.ViewedImagePaths = Array.Empty<string>();
        Card = new WorkplaceChatMessage { Role = "agent", ModelLabel = Card.ModelLabel };
        ActivityId = NewActivityId();
        StepLines.Clear();
        Narration = null;
        Status = newStatus;
        Card.Content = Render();
        return Card;
    }

    /// <summary>What the finished card says: the answer, then the plan and every step.</summary>
    public string FinalText(string? finalMessage, IReadOnlyCollection<string>? touchedFiles)
    {
        string trimmed = (finalMessage ?? string.Empty).Trim();
        if ((trimmed.Length == 0 || string.Equals(trimmed, "Done.", StringComparison.OrdinalIgnoreCase))
            && ActionCount > 0)
        {
            trimmed = $"The run ended after **{ActionCount}** action(s). Open activity to review the tool results.";
        }
        else if (trimmed.StartsWith("I reached the ", StringComparison.Ordinal)
            && !trimmed.Contains("### What was done this turn", StringComparison.Ordinal)
            && touchedFiles?.Count > 0)
        {
            var touchedNames = touchedFiles
                .Where(f => !string.IsNullOrWhiteSpace(f))
                .Select(f => "- `" + f + "`");
            trimmed += "\n\n### Work Completed in Workspace\n" + string.Join("\n", touchedNames);
        }
        string steps = StepLines.Count == 0
            ? string.Empty
            : $"\n\n### Steps Executed ({StepLines.Count})\n" + string.Join("\n", StepLines.Select(l => "- " + l));
        if (Plan is { IsEmpty: false })
            steps = "\n\n" + RenderPlan(Plan) + steps;
        return trimmed + steps;
    }

    /// <summary>Done steps struck through, the current one in bold (the Codex plan view).</summary>
    public static string RenderPlan(AgentPlan plan) => AgentCardMarkup.Plan(plan);
}

/// <summary>How an agent run's steps, approvals and results are worded.</summary>
internal static class AgentRunText
{
    public static string DescribeToolCallProgress(string toolName, int argumentChars)
    {
        string size = argumentChars >= 1024 ? $"{argumentChars / 1024.0:0.0} KB" : $"{argumentChars} chars";
        return toolName switch
        {
            AgentToolNames.WriteFile or AgentToolNames.AppendFile => $"Writing a file · {size}",
            AgentToolNames.EditFile => $"Preparing an edit · {size}",
            AgentToolNames.RunCommand => "Preparing a command",
            _ => string.IsNullOrWhiteSpace(toolName) ? "Preparing the next step" : $"Preparing {toolName}"
        };
    }

    public static string DescribeAgentStepLine(AgentStep step)
    {
        string action = step.Call.DescribeShort();
        if (step.ElapsedMilliseconds >= 1000)
            action += $" ({step.ElapsedMilliseconds / 1000d:0.0}s)";
        if (step.Result == null)
            return $"⊘ {action} — {step.Note}";
        if (step.Result.Succeeded)
        {
            string counts = AgentCardMarkup.LineCounts(step.Call);
            string line = counts.Length == 0 ? $"✓ {action}" : $"✓ {action} {counts}";
            // A screenshot row keeps the picture's file so it can be opened up close later.
            return step.Call.Tool == AgentToolNames.TakeScreenshot
                ? AgentActivityRows.WithDetail(line, step.Result.ImagePath)
                : line;
        }

        string reason = (step.Result.Error ?? "failed").Split('\n')[0].Trim();
        if (reason.Length > 90)
            reason = reason[..89].TrimEnd() + "…";
        return $"✗ {action} — {reason}";
    }

    public static string DescribeCallForApproval(AgentToolCall call)
    {
        if (string.Equals(call.Tool, AgentToolNames.RunCommand, StringComparison.OrdinalIgnoreCase))
        {
            string cwd = call.Arg("cwd");
            return string.IsNullOrWhiteSpace(cwd) ? call.Arg("command") : $"{call.Arg("command")}\n(in {cwd})";
        }
        if (string.Equals(call.Tool, AgentToolNames.BrowserControl, StringComparison.OrdinalIgnoreCase))
            return call.Arg("preview", call.DescribeShort());

        var builder = new StringBuilder();
        builder.AppendLine(call.Arg("path"));
        if (string.Equals(call.Tool, AgentToolNames.EditFile, StringComparison.OrdinalIgnoreCase))
        {
            builder.AppendLine();
            builder.AppendLine("- " + Clip(call.Arg("old_string"), 200));
            builder.Append("+ " + Clip(call.Arg("new_string"), 200));
        }
        else
        {
            builder.Append(Clip(call.Arg("content"), 400));
        }

        return builder.ToString();
    }

    /// <summary>Tells the agent where the attached files are and how it may use them.</summary>
    public static string DescribeAttachments(IEnumerable<(string Name, bool IsImage, string Path, string OriginalPath)> files)
    {
        var text = new StringBuilder();
        text.AppendLine("[ATTACHED FILES ON DISK]");
        text.AppendLine("The user attached these for you to use. Read them with read_file at the path shown (they may be outside the project folder; that is allowed for these files); PDF, Word, PowerPoint and Excel files come back as text. Do not upload them to any website, and do not change them: write results inside the project folder.");
        foreach (var file in files)
        {
            string origin = !string.IsNullOrWhiteSpace(file.OriginalPath) && !string.Equals(file.OriginalPath, file.Path, StringComparison.OrdinalIgnoreCase)
                ? $" (copy of \"{file.OriginalPath}\")"
                : string.Empty;
            text.AppendLine($"- {file.Name} ({(file.IsImage ? "Image" : "File")}): Path = \"{file.Path}\"{origin}");
        }
        return text.ToString().TrimEnd();
    }

    /// <summary>The changed text files a review reads: at most eight, none over 400 KB, no binaries.</summary>
    public static async Task<List<(string Path, string Content)>> ReadChangedFilesAsync(IEnumerable<string> changedFiles, string? workingDirectory, CancellationToken token)
    {
        var files = new List<(string Path, string Content)>();
        foreach (string changed in changedFiles.Take(8))
        {
            try
            {
                string full = Path.IsPathRooted(changed) || string.IsNullOrWhiteSpace(workingDirectory) ? changed : Path.Combine(workingDirectory, changed);
                var info = new FileInfo(full);
                if (!info.Exists || info.Length > 400_000)
                    continue;
                string content = await File.ReadAllTextAsync(full, token).ConfigureAwait(false);
                if (!content.Contains('\0'))
                    files.Add((changed, content));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
            }
        }
        return files;
    }

    /// <summary>The question above the approval buttons.</summary>
    public static string ApprovalTitle(AgentToolCall call) =>
        string.Equals(call.Tool, AgentToolNames.RunCommand, StringComparison.OrdinalIgnoreCase) ? "Run this command?" : $"Allow this change? ({call.Tool})";

    public static string Clip(string value, int max)
    {
        string text = value ?? string.Empty;
        return text.Length <= max ? text : text[..max] + "…";
    }

    /// <summary>Tells the user which of their existing files were changed and where the originals are.</summary>
    public static string DescribeBackups(AgentFileBackup backup, int savedBefore)
    {
        List<AgentBackedUpFile> saved = backup.Saved.Skip(savedBefore).ToList();
        if (saved.Count == 0)
            return string.Empty;

        string names = string.Join(", ", saved.Take(6).Select(file => Path.GetFileName(file.OriginalPath)));
        if (saved.Count > 6)
            names += $" and {saved.Count - 6} more";
        string noun = saved.Count == 1 ? "file that already existed" : "files that already existed";
        return $"Before changing {saved.Count} {noun} ({names}), Axiom saved the originals in `{backup.Root}`. Use **Undo these changes** below the chat to put them back.";
    }

    public static string DescribeAgentUndo(AgentUndoResult result, bool latestRun = true)
    {
        var done = new List<string>();
        if (result.Restored.Count > 0)
            done.Add($"put back {result.Restored.Count} file{(result.Restored.Count == 1 ? string.Empty : "s")}");
        if (result.Removed.Count > 0)
            done.Add($"removed {result.Removed.Count} file{(result.Removed.Count == 1 ? string.Empty : "s")} it created");

        var text = new StringBuilder();
        text.Append(done.Count == 0
            ? "Nothing was undone."
            : (latestRun ? "Undid the agent's last run: " : "Undid that earlier run: ") + string.Join(" and ", done) + ".");

        if (result.Skipped.Count > 0)
        {
            text.Append("\n\nLeft as they are:");
            foreach (string skipped in result.Skipped.Take(8))
                text.Append("\n- ").Append(skipped);
            if (result.Skipped.Count > 8)
                text.Append($"\n- and {result.Skipped.Count - 8} more");
        }

        if (result.Restored.Count + result.Removed.Count > 0)
            text.Append($"\n\nThe versions the run wrote are kept in `{result.UndoneFolder}` if you want them back.");
        return text.ToString();
    }

    /// <summary>The user's turns before the current one, oldest first.</summary>
    public static IEnumerable<string> EarlierUserTurns(IReadOnlyList<(string Role, string Content)> history, string currentMessage)
    {
        var turns = history.Where(turn => turn.Role == "user").Select(turn => turn.Content).ToList();
        if (turns.Count > 0 && string.Equals(turns[^1], currentMessage, StringComparison.Ordinal))
            turns.RemoveAt(turns.Count - 1);
        return turns;
    }

    public static int ObservationBudgetFor(AgentTier tier) => tier switch
    {
        AgentTier.Micro => 1200,
        AgentTier.Compact => 3000,
        _ => 6000
    };

    public static string DescribeAnswersForChat(AskUserRequest request, IReadOnlyList<AskAnswer> answers)
    {
        var lines = new List<string>();
        for (int i = 0; i < request.Questions.Count; i++)
        {
            AskAnswer answer = i < answers.Count ? answers[i] : AskAnswer.Skip;
            string text = answer.Skipped
                ? "Left it to Axiom"
                : string.Join(", ", answer.Selected.Select(StripRecommended)
                    .Concat(string.IsNullOrWhiteSpace(answer.FreeText) ? [] : [answer.FreeText.Trim()]));
            if (text.Length == 0)
                text = "Left it to Axiom";
            lines.Add(request.Questions.Count == 1 ? text : $"{request.Questions[i].Text} {text}");
        }
        return string.Join("\n", lines);
    }

    public static string StripRecommended(string label) =>
        Regex.Replace(label ?? string.Empty, @"\s*\(recommended\)\s*$", string.Empty, RegexOptions.IgnoreCase);

    public static bool IsRecommended(string label) =>
        Regex.IsMatch(label ?? string.Empty, @"\(recommended\)\s*$", RegexOptions.IgnoreCase);
}
