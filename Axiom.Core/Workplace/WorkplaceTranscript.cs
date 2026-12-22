using System.Text;
using System.Text.RegularExpressions;
using Axiom.Core.Chat;
using Malx_AI;

namespace Axiom.Core.Workplace;

/// <summary>One Workplace card as the page draws it: the answer's text, the steps taken and the plan, in order.</summary>
public sealed record WorkplaceCard(string? Header, IReadOnlyList<CardPart> Parts, string Time, bool Compacting, CardChanges? Changes, IReadOnlyList<string> Viewed);

/// <summary>Exactly one of these is set.</summary>
public sealed record CardPart(string? Html = null, CardSteps? Steps = null, CardPlan? Plan = null);
/// <param name="Key">Names the list, so whether it is open survives every redraw.</param>
public sealed record CardSteps(string Key, string Summary, bool Open, IReadOnlyList<CardStep> Rows);
/// <param name="Detail">What a thinking row opens to.</param>
/// <param name="Picture">The file of a screenshot row.</param>
public sealed record CardStep(string Icon, string Text, string? Added, string? Removed, string? Reason, bool Failed, string? Detail, string? Picture);
public sealed record CardPlan(string Title, IReadOnlyList<CardPlanItem> Items);
public sealed record CardPlanItem(string Mark, string Text);
public sealed record CardChanges(string Title, string Added, string Removed, string Scope, bool CanUndo, IReadOnlyList<CardFile> Files);
public sealed record CardFile(string Path, string Kind, string Added, string Removed, string Description);

/// <summary>
/// Turns a Workplace card into what the transcript page shows. Text from the model reaches the page either sanitized by
/// MessageHtmlRenderer or as plain strings that the page only ever sets as text.
/// </summary>
internal static partial class WorkplaceTranscript
{
    [GeneratedRegex(@"^(?<text>.*?) (?<added>\+\d+) -(?<removed>\d+)$", RegexOptions.Singleline)]
    private static partial Regex LineCounts();

    /// <param name="attached">The user's pictures and <paramref name="viewed"/> the agent's, as data: addresses.</param>
    public static TranscriptPage.View Describe(int id, WorkplaceChatMessage message, IReadOnlyList<string> attached, IReadOnlyList<string> viewed)
    {
        bool user = message.Role == "user", agent = message.Role == "agent", divider = message.Role == "compaction";
        string body = message.HasExecutionSteps ? message.ExecutionSummary.Body : message.Content;
        List<CardPart> parts = user || divider || message.ShowGeneratingStatusInCard ? [] : Split(body);
        if (message.HasExecutionSteps)
            parts.Add(new CardPart(Steps: Steps(message.ExecutionStepLines, $"{AgentCardMarkup.DonePrefix}card-{id}", message.ExecutionStepsLabel)));
        CardChanges? changes = !message.HasFileChanges ? null : new CardChanges(message.FileChangesTitle, message.AddedLinesLabel, message.RemovedLinesLabel,
            message.FileChangesScope, message.CanUndoFileChanges,
            message.FileChanges.Select(change => new CardFile(change.DisplayPath, change.Kind, change.AddedLabel, change.RemovedLabel, change.CountsDescription)).ToList());
        return new TranscriptPage.View(id, message.Role, null, user || divider ? message.Content : null, agent ? message.ModelLabel ?? string.Empty : string.Empty,
            message.ShowGeneratingStatusInCard ? message.GenerationStatusText : null,
            message.HasThinking ? message.ThinkingContent : null, message.IsThinkingWorking ? "Thinking" : message.ThinkingSettledLabel, message.IsThinkingWorking,
            Pictures: attached, Card: new WorkplaceCard(user || agent || divider ? null : message.RoleLabel, parts, message.TimestampLabel, message.IsCompacting, changes, viewed));
    }

    /// <summary>The pictures a click on this card may open; the page may name no other file.</summary>
    public static IEnumerable<string> OpenablePictures(WorkplaceChatMessage message) =>
        Split(message.Content).SelectMany(part => part.Steps?.Rows ?? []).Concat(message.ExecutionStepLines.Select(Row)).Select(row => row.Picture).OfType<string>()
            .Concat(message.ViewedImagePaths).Concat(message.AttachedImagePaths);

    /// <summary>The blocks that AgentCardMarkup writes, and the Markdown between them.</summary>
    private static List<CardPart> Split(string content)
    {
        var parts = new List<CardPart>();
        var markdown = new StringBuilder();
        void Flush()
        {
            if (markdown.ToString().Trim() is { Length: > 0 } text)
                parts.Add(new CardPart(Html: MessageHtmlRenderer.BuildBody(text)));
            markdown.Clear();
        }

        string[] lines = content.ReplaceLineEndings("\n").Split('\n');
        string? codeFence = null;
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            string[] opening = line.StartsWith("```", StringComparison.Ordinal) ? line[3..].Split(' ', 3) : [];
            int end = codeFence == null && opening is [AgentCardMarkup.ActivityFence or AgentCardMarkup.PlanFence, ..] ? Array.IndexOf(lines, "```", i + 1) : -1;
            if (end < 0)
            {
                string trimmed = line.TrimStart();
                if (codeFence == null && (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal)))
                    codeFence = new string(trimmed[0], trimmed.TakeWhile(c => c == trimmed[0]).Count());
                else if (codeFence != null && trimmed.StartsWith(codeFence, StringComparison.Ordinal) && trimmed.Trim(codeFence[0]).Trim().Length == 0)
                    codeFence = null;
                markdown.Append(line).Append('\n');
                continue;
            }
            Flush();
            List<string> rows = lines[(i + 1)..end].Where(row => !string.IsNullOrWhiteSpace(row)).ToList();
            if (opening[0] == AgentCardMarkup.PlanFence)
                parts.Add(new CardPart(Plan: Plan(rows)));
            else if (rows.Count > 0)
                parts.Add(new CardPart(Steps: Steps(rows, opening.Length > 1 ? opening[1] : "steps-" + rows[0], opening.Length > 2 ? opening[2] : AgentActivityRows.Summary(rows))));
            i = end;
        }
        Flush();
        return parts;
    }

    private static CardSteps Steps(IReadOnlyList<string> lines, string key, string summary) =>
        new(key, summary, !key.StartsWith(AgentCardMarkup.DonePrefix, StringComparison.Ordinal), lines.Select(Row).ToList());

    private static CardStep Row(string line)
    {
        ActivityRow row = AgentActivityRows.Parse(line);
        string text = row.Text;
        string? reason = null, added = null, removed = null;
        if (row.Failed && text.LastIndexOf(" — ", StringComparison.Ordinal) is > 0 and int dash)
            (text, reason) = (text[..dash], text[(dash + 3)..]);
        else if (LineCounts().Match(text) is { Success: true } counts)
            (text, added, removed) = (counts.Groups["text"].Value, counts.Groups["added"].Value, "−" + counts.Groups["removed"].Value);
        bool picture = row.Kind == ActivityKind.Screenshot;
        return new CardStep(AgentActivityRows.IconPath(row.Kind), text, added, removed, reason, row.Failed, picture ? null : row.Detail, picture ? row.Detail : null);
    }

    private static CardPlan Plan(List<string> rows) => new(rows.FirstOrDefault() ?? "Plan",
        rows.Skip(1).Select(row => row.Length > 2 && row[1] == ' ' ? new CardPlanItem(row[..1], row[2..]) : new CardPlanItem("○", row)).ToList());
}
