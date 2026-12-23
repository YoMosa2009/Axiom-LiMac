using System.Text.Json;
using Axiom.Core.Platform.Sandbox;
using Axiom.Core.Chat;
using Axiom.Core.ComputerUse;
using Axiom.Core.Local;
using Axiom.Core.Workplace;
using Malx_AI;
using Malx_AI.Agent;
using Xunit;
using static Axiom.Core.Tests.FakeChatServer;

namespace Axiom.Core.Tests;

/// <summary>The Workplace agent against a fake server: real files, real tools, saved sessions.</summary>
[Collection("computer use")]
public sealed class WorkplaceTests
{
    private readonly string _folder = TestSetup.NewFolder();

    [Fact]
    public void ANewWorkplaceKeepsAskingBeforeEveryCommand()
    {
        using var server = new FakeChatServer();
        AgentWorkspace workplace = WorkplaceFor(server, CommandReviewMode.ManualReview);
        int first = workplace.Sessions.Current.Id;

        Assert.True(workplace.StartNew(_folder));
        Assert.Equal((CommandReviewMode.ManualReview, AgentApprovalMode.Manual), (workplace.ReviewMode, workplace.ApprovalMode));

        // Each session keeps its own choice, and the one that takes the place of the last deleted session keeps that of the deleted one.
        workplace.SetReviewMode(CommandReviewMode.AutoReview);
        Assert.True(workplace.Open(first));
        Assert.Equal(AgentApprovalMode.Manual, workplace.ApprovalMode);
        foreach (int id in workplace.Sessions.List().Select(entry => entry.Id).Where(id => id != first).Append(first).ToList())
            Assert.True(workplace.Delete(id));
        Assert.Equal((CommandReviewMode.ManualReview, AgentApprovalMode.Manual), (workplace.ReviewMode, workplace.ApprovalMode));
    }

    private AgentWorkspace WorkplaceFor(FakeChatServer server, CommandReviewMode mode = CommandReviewMode.AutoReview)
    {
        var service = new OpenRouterChatService();
        service.SetCustomEndpoint(server.Url, "test-key-not-real-123", "test-model", contextWindowTokens: 32768);
        var workplace = new AgentWorkspace(service, new LocalChatEngine(), new AxiomCapabilityRegistry(Path.Combine(TestSetup.NewFolder(), "skills.json")))
        {
            SearchWeb = (_, _) => throw new InvalidOperationException("A test must not search the real web."),
            OpenPage = _ => throw new InvalidOperationException("A test must not open a browser."),
        };
        workplace.StartNew(_folder);
        workplace.UseModel(WorkplaceBackend.Hybrid);
        workplace.SetReviewMode(mode);
        return workplace;
    }

    private static Reply Write(string path, string content) => Call("write_file", JsonSerializer.Serialize(new { path, content }));

    private static string Sent(FakeChatServer server, int request) => server.Requests[request].GetProperty("messages").ToString();

    private static async Task Until(Func<bool> condition)
    {
        for (int i = 0; i < 400 && !condition(); i++)
            await Task.Delay(25);
        Assert.True(condition(), "Waited 10 seconds.");
    }

    [Fact]
    public async Task ARunWritesAFileAnswersAndCanBeUndone()
    {
        using var server = new FakeChatServer(Write("notes.txt", "hello"), new Reply(["I wrote notes.txt."]), new Reply(["I wrote notes.txt."]));
        AgentWorkspace workplace = WorkplaceFor(server);
        string file = Path.Combine(_folder, "notes.txt");

        Assert.True(await workplace.SendAsync("Write hello to notes.txt"));

        Assert.False(workplace.IsRunning);
        Assert.Equal("hello", File.ReadAllText(file).Trim());
        Assert.Equal(["user", "agent"], workplace.Cards.Select(card => card.Role));
        WorkplaceChatMessage answer = workplace.Cards[1];
        Assert.StartsWith("I wrote notes.txt.", answer.Content);
        Assert.Contains("✓", answer.Content);
        Assert.Equal("Created", Assert.Single(answer.FileChanges).Kind);
        Assert.True(answer.CanUndoFileChanges);
        Assert.Equal(string.Empty, workplace.ActivityText);

        await workplace.UndoAsync(answer);

        Assert.False(File.Exists(file));
        Assert.False(answer.CanUndoFileChanges);
        Assert.Contains("removed 1 file it created", workplace.Cards[^1].Content);
    }

    [Fact]
    public async Task ComputerUseKeepsFollowUpsOnTheDesktopAndComesBackAfterARestart()
    {
        const string done = "{\"safety\":{\"ok\":true,\"dangerous\":false,\"risk\":\"low\",\"causes\":\"c\",\"effects\":\"e\",\"reason\":\"r\"},\"action\":{\"type\":\"done\",\"outcome\":\"blocked\",\"summary\":\"Stopping here.\"}}";
        List<string> asked = [];
        ComputerUseAgent Agent() => new(new FakeDesktop(), new FakeViews(), new FakeEncoder())
        {
            ModelHealth = _ => Task.FromResult(new OpenRouterModelHealth(true, 99, 99, 99, false, "TestProvider")),
            Complete = (_, payload, _, _) => { asked.Add(payload); return Task.FromResult((payload.StartsWith("[COMPUTER USE GOAL]", StringComparison.Ordinal) ? done : "no plan", "")); },
        };
        using var server = new FakeChatServer();
        var service = new OpenRouterChatService();
        service.SetCustomEndpoint(server.Url, "test-key-not-real-123", "test-vision", contextWindowTokens: 32768);
        AgentWorkspace Workplace() => new(service, new LocalChatEngine(), new AxiomCapabilityRegistry(Path.Combine(TestSetup.NewFolder(), "skills.json"))) { ComputerUse = Agent() };
        AgentWorkspace first = Workplace();
        first.StartNew(_folder);
        first.UseModel(WorkplaceBackend.Hybrid);

        Assert.True(await first.SendAsync("@ComputerUse look at the clock"));

        Assert.False(first.IsRunning);
        Assert.Equal(["user", "agent"], first.Cards.Select(card => card.Role).Take(2));
        Assert.Contains("Stopping here.", first.Cards[1].Content);
        Assert.DoesNotContain("@", first.Title);
        Assert.True(first.StaysOnDesktop);
        Assert.Contains(asked, payload => payload.Contains("look at the clock"));

        AgentWorkspace second = Workplace();
        Assert.True(second.Open(first.Sessions.Current.Id));
        Assert.True(second.StaysOnDesktop);
        asked.Clear();
        Assert.True(await second.SendAsync("and the date")); // no mention: a follow-up
        Assert.Contains(asked, payload => payload.Contains("and the date"));
        Assert.Empty(server.Requests);

        second.LeaveComputerUse();
        Assert.False(second.StaysOnDesktop);
        AgentWorkspace third = Workplace();
        Assert.True(third.Open(first.Sessions.Current.Id));
        Assert.False(third.StaysOnDesktop); // left on purpose, although the first message names it
        second.StartNew(_folder);
        Assert.False(second.StaysOnDesktop);
    }

    [Fact]
    public async Task TheSessionComesBackAfterARestartAndTheModelStillKnowsIt()
    {
        using var server = new FakeChatServer(new Reply(["The code word is PLUM."]), new Reply(["It was PLUM."]));
        AgentWorkspace first = WorkplaceFor(server);
        await first.SendAsync("Pick a code word");
        int id = first.Sessions.Current.Id;

        var service = new OpenRouterChatService();
        service.SetCustomEndpoint(server.Url, "test-key-not-real-123", "test-model", contextWindowTokens: 32768);
        var second = new AgentWorkspace(service, new LocalChatEngine(), new AxiomCapabilityRegistry(Path.Combine(TestSetup.NewFolder(), "skills.json")));
        Assert.True(second.Open(id));

        Assert.Equal(first.Title, second.Title);
        Assert.NotEqual(WorkplaceSessions.NewSessionName, second.Title);
        Assert.Equal(_folder, second.ProjectFolder);
        Assert.False(second.WholeComputer);
        Assert.Equal(WorkplaceBackend.Hybrid, second.Backend);
        Assert.Equal(first.Cards.Select(card => card.Content), second.Cards.Select(card => card.Content));

        int before = server.Requests.Count;
        await second.SendAsync("What was the code word?");
        Assert.Contains("PLUM", Sent(server, before));
    }

    [Theory]
    [InlineData(AgentApprovalOutcome.Approve, true)]
    [InlineData(AgentApprovalOutcome.Deny, false)]
    public async Task ManualReviewAsksBeforeAFileIsWritten(AgentApprovalOutcome outcome, bool written)
    {
        using var server = new FakeChatServer(Write("a.txt", "x"), new Reply(["Finished."]), new Reply(["Finished."]));
        AgentWorkspace workplace = WorkplaceFor(server, CommandReviewMode.ManualReview);

        Task<bool> run = workplace.SendAsync("Write x to a.txt");
        await Until(() => workplace.Approval != null);

        Assert.False(File.Exists(Path.Combine(_folder, "a.txt")));
        Assert.Contains("a.txt", workplace.Approval!.Detail);
        Assert.False(workplace.Approval.CanAlwaysAllow);
        workplace.Approval.Resolve(outcome);
        await run;

        Assert.Equal(written, File.Exists(Path.Combine(_folder, "a.txt")));
        Assert.Null(workplace.Approval);
    }

    [Fact]
    public async Task StopWhileItWaitsForApprovalMeansNo()
    {
        using var server = new FakeChatServer(Write("a.txt", "x"), new Reply(["Finished."]));
        AgentWorkspace workplace = WorkplaceFor(server, CommandReviewMode.ManualReview);
        Task<bool> run = workplace.SendAsync("Write x to a.txt");
        await Until(() => workplace.Approval != null);

        workplace.Stop();
        await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(File.Exists(Path.Combine(_folder, "a.txt")));
        Assert.False(workplace.IsRunning);
        Assert.Null(workplace.Approval);
    }

    [Fact]
    public async Task NothingIsWrittenOutsideTheProjectFolder()
    {
        string outside = Path.Combine(TestSetup.NewFolder(), "outside.txt");
        using var server = new FakeChatServer(Write(outside, "x"), Write("../outside.txt", "x"), new Reply(["Could not."]), new Reply(["Could not."]));
        AgentWorkspace workplace = WorkplaceFor(server);

        await workplace.SendAsync("Write the file");

        Assert.False(File.Exists(outside));
        Assert.False(File.Exists(Path.Combine(_folder, "..", "outside.txt")));
        Assert.Contains("✗", string.Concat(workplace.Cards.Select(card => card.Content)));
    }

    [Fact]
    public async Task TheAnswerToAQuestionReachesTheModel()
    {
        using var server = new FakeChatServer(
            Call("ask_user", """{"question":"Which colour should the page use?","options":"[{\"label\":\"Red\",\"description\":\"warm\"},{\"label\":\"Blue\",\"description\":\"cool\"}]"}"""),
            new Reply(["Blue it is."]), new Reply(["Blue it is."]));
        AgentWorkspace workplace = WorkplaceFor(server);
        string? notice = null;
        workplace.Attention += text => notice ??= text;

        Task<bool> run = workplace.SendAsync("Make a page and ask me for the colour first");
        await Until(() => workplace.Question != null);
        Assert.Equal(["Red", "Blue"], workplace.Question!.Current.Options.Select(option => option.Label));
        Assert.Contains("question", notice);
        workplace.Question.Toggle("Red");
        workplace.Question.Toggle("Blue");
        workplace.Question.Submit();
        await run;

        Assert.Null(workplace.Question);
        Assert.Contains(workplace.Cards, card => card is { Role: "user", Content: "Blue" });
        Assert.Contains("Blue", Sent(server, 1));
        Assert.DoesNotContain("Red, Blue", Sent(server, 1));
    }

    [Fact]
    public async Task AMessageSentDuringARunReachesIt()
    {
        using var server = new FakeChatServer(Write("a.txt", "x"), new Reply(["Finished."]), new Reply(["Finished."]), new Reply(["Finished."]));
        AgentWorkspace workplace = WorkplaceFor(server, CommandReviewMode.ManualReview);
        Task<bool> run = workplace.SendAsync("Write x to a.txt");
        await Until(() => workplace.Approval != null);

        Assert.True(await workplace.SendAsync("Also use a PURPLE title"));
        workplace.Approval!.Resolve(AgentApprovalOutcome.Approve);
        await run;

        Assert.Contains("PURPLE", Sent(server, 1));
        Assert.Contains(workplace.Cards, card => card is { Role: "user", Content: "Also use a PURPLE title" });
        Assert.Equal("agent", workplace.Cards[^1].Role);
    }

    [Fact]
    public async Task RewindPutsFilesAndConversationBack()
    {
        string file = Path.Combine(_folder, "page.txt");
        File.WriteAllText(file, "old");
        using var server = new FakeChatServer(new Reply(["Hello."]), Call("read_file", """{"path":"page.txt"}"""), Write("page.txt", "new"),
            new Reply(["Changed."]), new Reply(["Changed."]));
        AgentWorkspace workplace = WorkplaceFor(server);
        await workplace.SendAsync("Hello there");
        int before = workplace.Cards.Count;
        await workplace.SendAsync("Change page.txt to new");
        Assert.Equal("new", File.ReadAllText(file).Trim());

        WorkplaceRewindPlan plan = workplace.PlanRewind(workplace.Cards[before], RewindScope.FilesAndConversation)!;
        Assert.Equal([file], plan.Files);
        string? text = await workplace.RewindAsync(plan);

        Assert.Equal("Change page.txt to new", text);
        Assert.Equal("old", File.ReadAllText(file));
        Assert.Equal(before + 1, workplace.Cards.Count);
        Assert.Equal("notice", workplace.Cards[^1].Role);
    }

    [Fact]
    public async Task AttachedFilesAreCopiedAndNamedToTheModel()
    {
        string original = Path.Combine(TestSetup.NewFolder(), "facts.txt");
        File.WriteAllText(original, "The answer is 7.");
        using var server = new FakeChatServer(new Reply(["Read it."]));
        AgentWorkspace workplace = WorkplaceFor(server);

        Assert.Empty(await workplace.AttachAsync([original]));
        WorkplaceFile attached = Assert.Single(workplace.Files);
        Assert.NotEqual(original, attached.Document.FilePath);
        Assert.Equal("The answer is 7.", File.ReadAllText(attached.Document.FilePath));
        await workplace.SendAsync("What does the file say?");

        Assert.False(attached.IsPending);
        Assert.Contains("[ATTACHED FILES ON DISK]", Sent(server, 0));
        Assert.Contains("facts.txt", Sent(server, 0));
    }

    [Fact]
    public async Task AttachedFilesKeepTheirNumberAndKind()
    {
        string folder = TestSetup.NewFolder(), notes = Path.Combine(folder, "notes.md"), sums = Path.Combine(folder, "sums.csv"), code = Path.Combine(folder, "main.py");
        File.WriteAllText(notes, "# Notes");
        File.WriteAllText(sums, "a,b\n1,2");
        File.WriteAllText(code, "print(1)");
        using var server = new FakeChatServer(new Reply(["Read it."]), new Reply(["Read them."]));
        AgentWorkspace workplace = WorkplaceFor(server);
        await workplace.AttachAsync([notes]);
        await workplace.SendAsync("What does the file say?");

        Assert.Empty(await workplace.AttachAsync([sums, code]));

        // The sent file keeps number 1, so a new one is the 2nd, for the user and for the model.
        Assert.Equal([(1, "notes.md", "text document"), (2, "sums.csv", "spreadsheet"), (3, "main.py", "text/code file")],
            workplace.FileIndex().Select(entry => (entry.Number, entry.Name, entry.KindLabel)));
        await workplace.SendAsync("Add up the 2nd attached file");
        Assert.Contains("attachment 2: sums.csv (spreadsheet", Sent(server, server.Requests.Count - 1));
    }

    [Fact]
    public async Task AnEarlierRunCanBeUndoneAgainOnceTheLaterOneIsTakenBack()
    {
        string file = Path.Combine(_folder, "page.txt");
        File.WriteAllText(file, "one");
        using var server = new FakeChatServer(Call("read_file", """{"path":"page.txt"}"""), Write("page.txt", "two"), new Reply(["First."]),
            Call("read_file", """{"path":"page.txt"}"""), Write("page.txt", "three"), new Reply(["Second."]), new Reply(["Second."]));
        AgentWorkspace workplace = WorkplaceFor(server);

        await workplace.SendAsync("Change page.txt to two");
        WorkplaceChatMessage first = workplace.Cards.Last(card => card.Role == "agent");
        Assert.True(first.CanUndoFileChanges);
        await workplace.SendAsync("Now change page.txt to three");
        WorkplaceChatMessage second = workplace.Cards.Last(card => card.Role == "agent");
        Assert.Equal("three", File.ReadAllText(file).Trim());
        // Taking the first run back now would throw the second one's work away.
        Assert.False(first.CanUndoFileChanges);
        Assert.True(second.CanUndoFileChanges);

        await workplace.UndoAsync(second);
        Assert.Equal("two", File.ReadAllText(file).Trim());
        Assert.True(first.CanUndoFileChanges);

        await workplace.UndoAsync(first);
        Assert.Equal("one", File.ReadAllText(file));
    }

    [Fact]
    public async Task WithoutAFolderARunWorksInAxiomsOwnFolderWhereCommandsMayRun()
    {
        string before = AgentWorkspace.DefaultFolder, realHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), home = TestSetup.NewFolder();
        Assert.Equal(realHome, Path.GetDirectoryName(before)); // not the home folder itself: the sandbox refuses that
        AgentWorkspace.DefaultFolder = Path.Combine(home, "Axiom");
        try
        {
            using var server = new FakeChatServer(Write("hello.txt", "hi"), new Reply(["Done."]), new Reply(["Done."]));
            AgentWorkspace workplace = WorkplaceFor(server);
            // As at the very first start: no folder, and the whole computer was never chosen.
            workplace.StartNew();
            AgentSettings.Write("workplace_agent_scope_all", "0");
            Assert.True(workplace.Open(workplace.Sessions.Current.Id));
            Assert.False(workplace.WholeComputer, "It would write into the real home folder.");
            Assert.Equal(string.Empty, workplace.ProjectFolder);
            workplace.UseModel(WorkplaceBackend.Hybrid);
            Assert.False(Directory.Exists(AgentWorkspace.DefaultFolder)); // made only when it is needed

            await workplace.SendAsync("Write hi to hello.txt");

            Assert.Equal("hi", File.ReadAllText(Path.Combine(home, "Axiom", "hello.txt")).Trim());
            if (OperatingSystem.IsWindows())
                return;
            string data = TestSetup.NewFolder(), temp = TestSetup.NewFolder();
            Assert.NotNull(SandboxPolicy.Create(AgentScope.Folder(AgentWorkspace.DefaultFolder), home, data, temp));
            Assert.Throws<InvalidOperationException>(() => SandboxPolicy.Create(AgentScope.Folder(home), home, data, temp));
        }
        finally
        {
            AgentWorkspace.DefaultFolder = before;
        }
    }

    [Fact]
    public async Task AFileNamedInTheMessageCanBeReadButNotChanged()
    {
        string folder = TestSetup.NewFolder(), named = Path.Combine(folder, "facts.txt"), other = Path.Combine(folder, "other.txt");
        File.WriteAllText(named, "The answer is SEVENTEEN.");
        File.WriteAllText(other, "NOT-NAMED");
        string Read(string path) => JsonSerializer.Serialize(new { path });
        using var server = new FakeChatServer(Call("read_file", Read(named)), Call("read_file", Read(other)), Write(named, "changed"), new Reply(["Done."]), new Reply(["Done."]));
        AgentWorkspace workplace = WorkplaceFor(server);

        await workplace.SendAsync($"What does \"{named}\" say?");

        Assert.Contains("SEVENTEEN", Sent(server, 1));
        Assert.DoesNotContain("NOT-NAMED", Sent(server, 2));
        Assert.Equal("The answer is SEVENTEEN.", File.ReadAllText(named));
    }

    [Fact]
    public async Task ALongRunIsCompactedWithAVisibleLineAndCanReadOldResultsAgain()
    {
        const int files = 24;
        var random = new Random(1);
        for (int i = 0; i < files; i++)
            File.WriteAllText(Path.Combine(_folder, $"part{i}.txt"), $"MARK-{i}-START\n" + string.Join('\n', Enumerable.Range(0, 160).Select(line => $"{line}: " + string.Concat(Enumerable.Range(0, 8).Select(_ => random.Next(100000, 999999) + " ")))));
        FakeChatServer.Reply[] replies = [.. Enumerable.Range(0, files).Select(i => Call("read_file", JsonSerializer.Serialize(new { path = $"part{i}.txt" }))),
            Call("recall_context", """{"query":"MARK-0-START"}"""), new Reply(["All read."]), new Reply(["All read."]), new Reply(["All read."])];
        using var server = new FakeChatServer(replies);
        AgentWorkspace workplace = WorkplaceFor(server);

        await workplace.SendAsync("Read every part file and tell me when you are done");

        List<WorkplaceChatMessage> lines = [.. workplace.Cards.Where(card => card.Role == "compaction")];
        Assert.NotEmpty(lines);
        Assert.All(lines, line => Assert.False(line.IsCompacting));
        Assert.All(lines, line => Assert.StartsWith("Context compacted: ~", line.Content));
        Assert.Contains("MARK-0-START", Sent(server, 1));
        Assert.DoesNotContain("MARK-0-START", Sent(server, files)); // summarised away by now
        Assert.Contains("MARK-0-START", Sent(server, files + 1)); // and read again
        Assert.StartsWith("All read.", workplace.Cards[^1].Content);
    }

    [Fact]
    public async Task WithoutAModelNothingIsSentAndTheUserIsTold()
    {
        using var server = new FakeChatServer();
        AgentWorkspace workplace = WorkplaceFor(server);
        workplace.UseModel(WorkplaceBackend.Local);

        Assert.False(await workplace.SendAsync("Hello"));

        Assert.Equal("notice", Assert.Single(workplace.Cards).Role);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task CommandsStayOffWhereTheSandboxIsNotSwitchedOn()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The Windows shell is the Windows app's own.");
        using var server = new FakeChatServer(Call("run_command", """{"command":"echo hi > made.txt"}"""), new Reply(["No shell."]), new Reply(["No shell."]));
        AgentWorkspace workplace = WorkplaceFor(server);

        await workplace.SendAsync("Run a command");

        Assert.False(File.Exists(Path.Combine(_folder, "made.txt")));
    }

    [Fact]
    public async Task ReviewCommentsReachTheModelInFullAndTheChatInShort()
    {
        using var server = new FakeChatServer(new Reply(["Fixed."]), new Reply(["Fixed."]));
        AgentWorkspace workplace = WorkplaceFor(server);

        await workplace.SendAsync("2 review comments", "FULL PROMPT with the lines");

        Assert.Equal("2 review comments", workplace.Cards[0].Content);
        Assert.Contains("FULL PROMPT with the lines", Sent(server, 0));
    }

    [Fact]
    public async Task TheMessageIsSavedBeforeTheRunEnds()
    {
        using var server = new FakeChatServer(Write("a.txt", "x"), new Reply(["Done."]), new Reply(["Done."]));
        AgentWorkspace workplace = WorkplaceFor(server, CommandReviewMode.ManualReview);
        Task<bool> run = workplace.SendAsync("Write x to a.txt");
        await Until(() => workplace.Approval != null);

        WorkplaceChatStateEntry saved = new WorkplaceSessions().List().First(entry => entry.Id == workplace.Sessions.Current.Id);
        workplace.Approval!.Resolve(AgentApprovalOutcome.Deny);
        await run;

        Assert.Equal(workplace.Title, saved.Name);
        Assert.Contains(saved.Snapshot.ChatCards, message => message.Content == "Write x to a.txt");
    }

    [Fact]
    public void ProjectFoldersAreKeptApartFromTheirSessions()
    {
        var sessions = new WorkplaceSessions();
        string empty = Path.Combine(_folder, "empty"), used = Path.Combine(_folder, "used");
        sessions.AddFolder(empty);
        sessions.AddFolder(empty);
        WorkplaceChatStateEntry session = sessions.StartNew(string.Empty);
        sessions.AssignFolder(session.Id, used);
        Assert.Equal([empty, used], new WorkplaceSessions().Folders().Where(folder => folder.StartsWith(_folder)));

        sessions.RemoveFolder(empty);
        sessions.RemoveFolder(used); // Its session still names it.

        Assert.Equal([used], new WorkplaceSessions().Folders().Where(folder => folder.StartsWith(_folder)));
        sessions.Delete(session.Id);
        Assert.DoesNotContain(used, sessions.Folders());
    }

    [Fact]
    public async Task AGoalRunsUntilItIsDoneAndChecked()
    {
        using var server = new FakeChatServer(Write("a.txt", "x"), new Reply(["Wrote the first file."]), Call("read_file", """{"path":"a.txt"}"""), new Reply(["All there.\nGOAL COMPLETE: read a.txt back"]));
        AgentWorkspace workplace = WorkplaceFor(server);
        workplace.GoalPause = TimeSpan.FromMilliseconds(10);

        Assert.True(await workplace.SendAsync("/goal write a file, done when a.txt exists"));
        // The last card comes after the status, and here on another thread.
        await Until(() => workplace.Goal!.Status != WorkplaceGoalStatus.Active && workplace.Cards[^1].Content.StartsWith("Goal done"));

        Assert.Equal(WorkplaceGoalStatus.Complete, workplace.Goal!.Status);
        Assert.Equal(2, workplace.Goal.RunsUsed);
        Assert.Equal("a.txt exists", workplace.Goal.DoneWhen);
        Assert.Contains("run 1 of", Sent(server, 0));
        Assert.Contains("Run 1: Wrote the first file.", Sent(server, 2));
        Assert.StartsWith("Continue goal", workplace.Cards.First(card => card.Role == "user").Content);
        Assert.StartsWith("Goal done in 2 runs. Checked: read a.txt back", workplace.Cards[^1].Content);
        Assert.DoesNotContain("goal", workplace.Title, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ThePanelShowsChangesOutputsAndTheMeasuredContext()
    {
        using var server = new FakeChatServer(Write("a.txt", "one\ntwo"), new Reply(["I wrote a.txt."]), Write("a.txt", "one\n2"), new Reply(["I changed a.txt."]));
        AgentWorkspace workplace = WorkplaceFor(server);
        Assert.Empty(await workplace.SessionChangesAsync());
        Assert.False(workplace.ContextUsage("").IsMeasured);
        Directory.CreateDirectory(Path.Combine(_folder, ".git"));
        File.WriteAllText(Path.Combine(_folder, ".git", "HEAD"), "ref: refs/heads/feature/x\n");
        Assert.Equal("feature/x", workplace.GitBranch());

        await workplace.SendAsync("Write a.txt");
        await workplace.SendAsync("Change it");

        WorkplaceFileChange change = Assert.Single(await workplace.SessionChangesAsync());
        Assert.Equal(("Created", 2, 0), (change.Kind, change.Additions, change.Removals)); // both runs as one change
        Assert.Contains(Path.Combine(_folder, "a.txt"), workplace.Outputs());

        await workplace.UndoAsync(workplace.Cards.Last(card => card.HasFileChanges));
        Assert.Contains("two", Assert.Single(await workplace.SessionChangesAsync()).AfterText);

        // The provider's number replaces the estimate, survives a restart and is dropped for another model.
        workplace.NoteMeasuredContext(5000, 100);
        WorkplaceContextUsageResult usage = workplace.ContextUsage("");
        Assert.True(usage.IsMeasured);
        Assert.InRange(usage.Used, 5100, 5200);
        int id = workplace.Sessions.Current.Id;
        await workplace.CloseAsync();
        workplace.StartNew();
        Assert.False(workplace.ContextUsage("").IsMeasured);
        workplace.Open(id);
        Assert.True(workplace.ContextUsage("").IsMeasured);
        workplace.UseModel(WorkplaceBackend.Local);
        Assert.False(workplace.ContextUsage("").IsMeasured);
    }

    [Fact]
    public async Task TheCanvasListsFindsAndShowsTheFilesOfASession()
    {
        using var server = new FakeChatServer(Write("site/index.html", "<!DOCTYPE html><html><body><img src='a.png'></body></html>"), Write("notes.md", "# Notes"), new Reply(["Done."]));
        AgentWorkspace workplace = WorkplaceFor(server);
        Directory.CreateDirectory(Path.Combine(_folder, "site"));
        File.WriteAllBytes(Path.Combine(_folder, "site", "a.png"), [1, 2, 3]);
        await workplace.SendAsync("Make a page");
        File.WriteAllText(Path.Combine(_folder, "other.py"), "print(1)");

        IReadOnlyList<WorkplaceCanvasFile> files = await workplace.CanvasFilesAsync();
        Assert.Equal(["site/index.html  ·  HTML", "notes.md  ·  Markdown"], files.Select(file => file.Label));
        Assert.Equal(files[0], await workplace.FindCanvasFileAsync("index.html"));
        Assert.Null(await workplace.FindCanvasFileAsync("missing.txt"));
        Assert.Equal("other.py", (await workplace.FindCanvasFileAsync("other.py"))!.Name);
        Assert.Equal(3, (await workplace.CanvasFilesAsync()).Count);

        ArtifactRenderInfo page = AgentWorkspace.ReadCanvasFile(files[0]).Artifact!;
        Assert.Equal((ArtifactKind.Html, true), (page.Kind, page.RenderSource.Contains("data:image/png;base64,AQID")));
        Assert.Contains("src='a.png'", page.RawSource);
        // Deleted since: what the run wrote. A picture or a file that never was: why it cannot be shown.
        File.Delete(files[1].Path);
        Assert.Equal("# Notes", AgentWorkspace.ReadCanvasFile(files[1]).Artifact!.RawSource);
        Assert.Contains("cannot be previewed", AgentWorkspace.ReadCanvasFile(new WorkplaceCanvasFile("a.png", Path.Combine(_folder, "site", "a.png"), null)).Problem);

        workplace.StartNew();
        Assert.Empty(await workplace.CanvasFilesAsync());
    }

    [Fact]
    public async Task RunInTheCanvasPutsTheOutputIntoTheConversation()
    {
        using var server = new FakeChatServer();
        AgentWorkspace workplace = WorkplaceFor(server);
        await workplace.RunCanvasCodeAsync("a.py", "print('```' + str(6 * 7))");
        string content = workplace.Cards.Last(card => card.Role == "sandbox").Content;
        Assert.True(content.Contains("```42\n````") || content.Contains(PythonInterpreter.MissingMessage), content);
        workplace.ReportCanvasPage("index.html", "{\"errors\":[\"ReferenceError: x\"],\"overflow\":0,\"text\":30,\"media\":0}");
        Assert.Contains("ReferenceError: x", workplace.Cards[^1].Content);
        Assert.False(AgentWorkspace.CanRun("a.sh"));
    }

    [Fact]
    public async Task CompactingPutsASummaryInPlaceOfTheOldMessages()
    {
        using var server = new FakeChatServer([.. Enumerable.Range(0, 6).Select(i => new Reply([i < 5 ? "Answer number " + i : "THE-SUMMARY"]))]);
        AgentWorkspace workplace = WorkplaceFor(server);
        await workplace.CompactNowAsync();
        Assert.Contains("Nothing to compact yet", Assert.Single(workplace.SystemLog).Content);
        Assert.Equal(0, workplace.UnreadLogEntries);
        for (int i = 0; i < 5; i++)
            await workplace.SendAsync("Question number " + i);

        int before = server.Requests.Count;
        await workplace.CompactNowAsync();

        Assert.Equal(before + 1, server.Requests.Count);
        Assert.Contains("Question number 0", Sent(server, before));
        Assert.DoesNotContain("Question number 4", Sent(server, before)); // the recent ones stay as they are
        Assert.Contains("Context compressed", workplace.SystemLog[^1].Content);
        Assert.Equal(10, workplace.Cards.Count); // the user still sees everything
        Assert.False(workplace.IsRunning);
        Assert.Equal(6, server.Requests.Count);

        workplace.AddLog("warning", "Careful");
        Assert.Equal(1, workplace.UnreadLogEntries);
        workplace.ReadLog();
        Assert.Equal(0, workplace.UnreadLogEntries);
    }

    [Fact]
    public async Task PausingAGoalStopsItsRunAndItWaitsForResume()
    {
        using var server = new FakeChatServer(Write("a.txt", "x"), new Reply(["Finished."]), new Reply(["GOAL COMPLETE: looked"]), new Reply(["GOAL COMPLETE: looked"]));
        AgentWorkspace workplace = WorkplaceFor(server, CommandReviewMode.ManualReview);
        workplace.GoalPause = TimeSpan.FromMilliseconds(10);
        await workplace.SendAsync("/goal write a file");
        await Until(() => workplace.Approval != null);
        Assert.False(await workplace.SendAsync("/goal something else"));

        await workplace.SendAsync("/goal pause");
        await Until(() => !workplace.IsRunning && !workplace.GoalLoopRuns && workplace.Goal!.RunsUsed == 1);
        Assert.Equal(WorkplaceGoalStatus.Paused, workplace.Goal!.Status);
        Assert.False(File.Exists(Path.Combine(_folder, "a.txt")));

        int before = server.Requests.Count;
        await workplace.SendAsync("/goal resume");
        await Until(() => server.Requests.Count > before);
        Assert.Contains("is now resumed", Sent(server, before));
    }

    [Fact]
    public async Task AGoalThatWasWorkingWhenAxiomClosedComesBackPaused()
    {
        using var server = new FakeChatServer(Write("a.txt", "x"), new Reply(["Finished."]));
        AgentWorkspace workplace = WorkplaceFor(server, CommandReviewMode.ManualReview);
        await workplace.SendAsync("/goal write a file");
        await Until(() => workplace.Approval != null);
        int id = workplace.Sessions.Current.Id;

        await workplace.CloseAsync();

        var again = new AgentWorkspace(new OpenRouterChatService(), new LocalChatEngine(), new AxiomCapabilityRegistry(Path.Combine(TestSetup.NewFolder(), "skills.json")));
        Assert.True(again.Open(id));
        Assert.Equal(WorkplaceGoalStatus.Paused, again.Goal!.Status);
        Assert.Contains("Axiom was closed", again.Goal.StatusReason);
        Assert.False(again.IsRunning);
    }

    [Fact]
    public async Task ASendClearsTheTargetsReadInTheUsersBrowser()
    {
        var desktop = new FakeDesktop();
        desktop.Open.Add(FakeDesktop.Window(1, "firefox", "Shop - Mozilla Firefox", 100));
        desktop.ControlsNow.AddRange(
        [
            new ScreenControl("Document", "Shop", new Area(0, 0, 800, 600)) { Id = "doc", Showing = true, Address = "https://example.com/" },
            new ScreenControl("Button", "Next page", new Area(10, 10, 100, 20)) { Id = "next", InDocument = true, Enabled = true, Showing = true },
        ]);
        static Reply Browse(object arguments) => Call("browser_control", JsonSerializer.Serialize(arguments));
        using var server = new FakeChatServer(
            Browse(new { action = "open", url = "https://example.com", visible = "true" }),
            Browse(new { action = "inspect" }),
            new Reply(["Seen."]),
            Browse(new { action = "click", target_id = "b1" }),
            new Reply(["Done."]), new Reply(["Done."]));
        AgentWorkspace workplace = WorkplaceFor(server);
        workplace.UseDesktop(desktop, new FakeEncoder());
        workplace.OpenPage = url => AgentToolResult.Ok("Opened.");
        await workplace.SendAsync("Open the shop where I can see it");
        Assert.Contains("b1 [click] Next page", Sent(server, 2));

        Task<bool> run = workplace.SendAsync("Now go to the next page");
        await Until(() => run.IsCompleted || workplace.Approval != null);

        Assert.Null(workplace.Approval); // the old target id is not offered for approval, let alone clicked
        await run;
        Assert.Contains("Inspect the browser first", Sent(server, server.Requests.Count - 1));
        Assert.Empty(desktop.Sent);
    }

    [Fact]
    public async Task TheCanvasTakesTheLastFileARunWrote()
    {
        using var server = new FakeChatServer(Write("one.md", "1"), Write("two.md", "2"), new Reply(["Done."]),
            Write("one.md", "again"), new Reply(["Done."]), new Reply(["Done."]));
        AgentWorkspace workplace = WorkplaceFor(server);

        await workplace.SendAsync("Write two notes");
        Assert.Equal("two.md", (await workplace.LatestWrittenFileAsync(workplace.Cards[^1]))!.Name);

        // Written first in the session, last in this run.
        await workplace.SendAsync("Change the first note");
        Assert.Equal("one.md", (await workplace.LatestWrittenFileAsync(workplace.Cards[^1]))!.Name);
    }

    [Fact]
    public async Task ALocalModelWithAProjectorNextToItCanSeeInAgentRuns()
    {
        NativeBackendInit.Configure();
        string models = TestSetup.NewFolder(), model = Path.Combine(models, "tiny.gguf");
        TinyGguf.Write(model);
        var local = new LocalChatEngine();
        var workplace = new AgentWorkspace(new OpenRouterChatService(), local, new AxiomCapabilityRegistry(Path.Combine(TestSetup.NewFolder(), "skills.json")));
        workplace.StartNew(_folder);

        Assert.Null(await workplace.ChooseLocalModelAsync(model));
        Assert.Equal(WorkplaceBackend.Local, workplace.Backend);
        Assert.False(workplace.SeesPictures);

        string projector = Path.Combine(models, "mmproj-tiny.gguf");
        TinyGguf.WriteProjector(projector);
        Assert.True(workplace.SeesPictures);
        Assert.Contains("vision projector (mmproj)", await workplace.ChooseLocalModelAsync(projector));
        await local.UnloadAsync();
    }

    [Fact]
    public async Task TheLogOfTheLastMessageIsClearedAtASend()
    {
        using var server = new FakeChatServer(new Reply(["Hello."]), new Reply(["Hello."]));
        AgentWorkspace workplace = WorkplaceFor(server);
        workplace.AddLog("warning", "an old warning");
        Assert.Equal(1, workplace.UnreadLogEntries);

        await workplace.SendAsync("Hello");

        Assert.DoesNotContain(workplace.SystemLog, entry => entry.Content == "an old warning");
        Assert.Equal(0, workplace.UnreadLogEntries);
    }

    [Fact]
    public void ASingleChoiceGoesOnToTheNextQuestion()
    {
        Assert.True(AskUserRequest.TryParse(new Dictionary<string, string>
        {
            ["questions"] = """[{"question":"Colour?","options":["Red","Blue"]},{"question":"Sizes?","multiSelect":true,"options":["S","L"]},{"question":"Shape?","options":["Round","Square"]}]""",
        }, out AskUserRequest? request, out string error), error);
        var question = new WorkplaceQuestion(request!);

        question.Choose("Red");
        Assert.Equal(1, question.Page);
        question.Choose("S"); // several may apply: the page stays
        question.Choose("L");
        Assert.Equal(1, question.Page);
        question.GoTo(2);
        question.Choose("Round");
        question.Choose("Round"); // the last page stays, and a second pick keeps the choice
        Assert.Equal(2, question.Page);
        Assert.True(question.IsPicked("Round"));
    }

    [Fact]
    public async Task ThePickedCloudModelIsSavedAndGivesWayWhenItsKeyIsGone()
    {
        using var server = new FakeChatServer(new Reply(["Hello."]), new Reply(["Hello."]));
        var service = new OpenRouterChatService();
        var workplace = new AgentWorkspace(service, new LocalChatEngine(), new AxiomCapabilityRegistry(Path.Combine(TestSetup.NewFolder(), "skills.json")))
        {
            ModelHealth = _ => Task.FromResult(new OpenRouterModelHealth(true, 99, 99, 99, false, "TestProvider")),
        };
        var saved = new List<string>();
        workplace.SaveCloudModel = saved.Add;
        workplace.StartNew(_folder);

        Assert.Contains("needs an OpenRouter API key", workplace.ChooseCloudModel(OpenRouterChatService.DefaultModelId));
        Assert.Empty(saved);

        service.SetApiKey("sk-or-v1-" + new string('0', 64));
        Assert.Null(workplace.ChooseCloudModel(OpenRouterChatService.DefaultModelId));
        Assert.Equal([OpenRouterChatService.DefaultModelId], saved);

        // The key is removed and a subscription is there instead.
        service.SetApiKey(string.Empty);
        service.SetManagedEndpoint(server.Url, "test-token-not-real-123");
        Assert.True(await workplace.SendAsync("Hello"));

        Assert.Equal(OpenRouterChatService.AxiomManagedModelId, workplace.CloudModelId);
        Assert.NotEmpty(server.Requests);
        Assert.Single(saved); // a fallback is not the user's choice
    }
}
