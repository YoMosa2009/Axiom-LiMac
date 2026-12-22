using Axiom.Core.Chat;
using Axiom.Core.Workplace;
using Malx_AI;
using Malx_AI.Agent;
using Xunit;

namespace Axiom.Core.Tests;

/// <summary>What the page gets for a Workplace card.</summary>
public sealed class WorkplaceTranscriptTests
{
    private static WorkplaceCard Card(WorkplaceChatMessage message) => WorkplaceTranscript.Describe(7, message, [], []).Card!;

    [Fact]
    public void Running_card_becomes_plan_steps_and_text_in_order()
    {
        var card = new WorkplaceChatMessage { Role = "agent" };
        var run = new AgentRunCard { Card = card, Goal = "g", Title = "t", Status = "Working  3s ›", Narration = "Reading **the** file" };
        run.Plan = new AgentPlan([new AgentPlanItem("First", AgentPlanStatus.Completed), new AgentPlanItem("Second", AgentPlanStatus.InProgress), new AgentPlanItem("Third", AgentPlanStatus.Pending)]);
        run.StepLines.AddRange([AgentActivityRows.ThoughtLine("I should look.\nThen write."), "✓ Edited src/a.cs +16 -6", "✗ Ran dotnet build — exit code 1"]);
        card.Content = run.Render();

        IReadOnlyList<CardPart> parts = Card(card).Parts;

        Assert.Equal("Plan · 1 of 3 done", parts[0].Plan!.Title);
        Assert.Equal([("✓", "First"), ("▸", "Second"), ("○", "Third")], parts[0].Plan!.Items.Select(item => (item.Mark, item.Text)));
        CardSteps steps = parts[1].Steps!;
        Assert.True(steps.Open);
        Assert.StartsWith("run-", steps.Key);
        Assert.Equal("Thought 1 time, Edited 1 file, Ran 1 command, 1 failed", steps.Summary);
        Assert.Equal("I should look.\nThen write.", steps.Rows[0].Detail);
        Assert.Equal(("Edited src/a.cs", "+16", "−6"), (steps.Rows[1].Text, steps.Rows[1].Added, steps.Rows[1].Removed));
        Assert.Equal(("Ran dotnet build", "exit code 1", true), (steps.Rows[2].Text, steps.Rows[2].Reason, steps.Rows[2].Failed));
        Assert.Contains("<strong>the</strong>", parts[2].Html);
        Assert.Contains("<em>Working  3s ›</em>", parts[2].Html);
    }

    [Fact]
    public void Finished_card_keeps_its_steps_closed_under_the_answer()
    {
        var card = new WorkplaceChatMessage { Role = "agent" };
        var run = new AgentRunCard { Card = card, Goal = "g", Title = "t" };
        run.StepLines.AddRange(["✓ Read a.txt", AgentActivityRows.WithDetail("✓ Took a screenshot", "/tmp/shot.png")]);
        card.Content = run.FinalText("All **done**.", null);

        IReadOnlyList<CardPart> parts = Card(card).Parts;

        Assert.Equal(2, parts.Count);
        Assert.Contains("<strong>done</strong>", parts[0].Html);
        Assert.False(parts[1].Steps!.Open);
        Assert.Equal("/tmp/shot.png", parts[1].Steps!.Rows[1].Picture);
        Assert.Null(parts[1].Steps!.Rows[1].Detail);
        Assert.Equal(["/tmp/shot.png"], WorkplaceTranscript.OpenablePictures(card));
    }

    [Fact]
    public void Text_from_the_model_stays_text()
    {
        const string attack = "<img src=x onerror=alert(1)><script>alert(2)</script>";
        var card = new WorkplaceChatMessage { Role = "agent", Content = AgentCardMarkup.Activity([$"✓ Ran {attack}"], $"run-1 {attack}") + "\n\nHello " + attack };

        TranscriptPage.View view = WorkplaceTranscript.Describe(1, card, [], []);
        string script = TranscriptPage.UpdateScript([view]);

        Assert.DoesNotContain("<script", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onerror", view.Card!.Parts[1].Html);
        Assert.Contains(attack, view.Card.Parts[0].Steps!.Rows[0].Text); // The page sets it as text.
    }

    [Theory]
    [InlineData("````\n```axiom-plan\nPlan\n```\n````")] // Quoted inside a code block.
    [InlineData("```axiom-activity run-1\n✓ never closed")]
    public void Other_fences_stay_markdown(string content) =>
        Assert.All(Card(new WorkplaceChatMessage { Role = "agent", Content = content }).Parts, part => Assert.NotNull(part.Html));

    [Fact]
    public void Waiting_card_notice_divider_and_changes()
    {
        TranscriptPage.View waiting = WorkplaceTranscript.Describe(1, new WorkplaceChatMessage { Role = "agent" }, [], []);
        Assert.Equal("Agent working…", waiting.Status);
        Assert.Equal("Notice", Card(new WorkplaceChatMessage { Role = "notice", Content = "Hi" }).Header);
        TranscriptPage.View divider = WorkplaceTranscript.Describe(1, new WorkplaceChatMessage { Role = "compaction", Content = "Compacting", IsCompacting = true }, [], []);
        Assert.Equal(("Compacting", true, null), (divider.Text, divider.Card!.Compacting, divider.Card.Header));

        CardChanges changes = Card(new WorkplaceChatMessage { Role = "agent", Content = "Done", CanUndoFileChanges = true, FileChanges = [WorkplaceFileChange.FromText("/p/a.txt", "one\n", "one\ntwo\n", displayPath: "a.txt")!] }).Changes!;
        Assert.Equal(("Edited 1 file", "+1", true, "a.txt"), (changes.Title, changes.Added, changes.CanUndo, changes.Files[0].Path));
    }
}
