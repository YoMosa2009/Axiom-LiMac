using Axiom.Core.ComputerUse;
using Axiom.Core.Workplace;
using Malx_AI;
using Malx_AI.ComputerUse;
using Xunit;

/// <summary>The session controller of the Windows app, running against a fake desktop and a scripted model.</summary>
[Collection("computer use")]
public class DesktopSessionTests
{
    private sealed class Run
    {
        public FakeDesktop Desktop { get; } = new();
        public FakeViews Views { get; } = new();
        public List<string> Payloads { get; } = [];
        public List<string> Prompts { get; } = [];
        public List<string> Notices { get; } = [];
        public List<string> Lines { get; } = [];
        public string Final { get; private set; } = "";
        public Queue<string> Actions { get; } = new();
        public Action<int>? Turn { get; set; }
        public CancellationTokenSource Stop { get; } = new();
        public ComputerUseAgent Agent { get; }
        public bool Autopilot { get; set; } = true;
        public string Model { get; set; } = "seen/model";

        public Run()
        {
            Agent = new ComputerUseAgent(Desktop, Views, new FakeEncoder())
            {
                ModelHealth = _ => Task.FromResult(new OpenRouterModelHealth(true, 99, 99, 99, false, "TestProvider")),
                Complete = (prompt, payload, _, _) => Task.FromResult((Answer(prompt, payload), "")),
            };
        }

        private string Answer(string prompt, string payload)
        {
            if (!payload.StartsWith("[COMPUTER USE GOAL]", StringComparison.Ordinal))
                return "no plan";
            Prompts.Add(prompt);
            Payloads.Add(payload);
            Turn?.Invoke(Payloads.Count);
            return Actions.Count > 0 ? Actions.Dequeue() : Done;
        }

        private const string Safe = "\"safety\":{\"ok\":true,\"dangerous\":false,\"risk\":\"low\",\"causes\":\"c\",\"effects\":\"e\",\"reason\":\"r\"}";
        public const string Done = "{" + Safe + ",\"action\":{\"type\":\"done\",\"outcome\":\"blocked\",\"summary\":\"Stopping here.\"}}";
        public static string Act(string action) => "{" + Safe + ",\"action\":{" + action + ",\"expected_state\":\"changed\"}}";
        public static string Type(string text) => Act($"\"type\":\"type\",\"text\":\"{text}\"");

        public Task Go(string message) => Agent.RunAsync(new ComputerUseRequestContext
        {
            Cloud = Cloud(), Backend = WorkplaceBackend.Cloud, ModelId = OpenRouterChatService.DefaultModelId, ModelLabel = Model,
            Autopilot = Autopilot, EvidenceKey = "test-" + Guid.NewGuid().ToString("N"),
            Notice = Notices.Add, Started = _ => Lines.Add, Finished = text => Final = text,
        }, message, Stop.Cancel, Stop.Token);

        private static OpenRouterChatService Cloud() => new();
    }

    private static Run With(params DesktopWindow[] windows)
    {
        var run = new Run();
        run.Desktop.Open.AddRange(windows);
        return run;
    }

    [Fact]
    public async Task TypingIntoATerminalIsRefusedAndReported()
    {
        Run run = With(FakeDesktop.Terminal);
        run.Actions.Enqueue(Run.Type("echo hello"));
        await run.Go("@ComputerUse type echo hello in the window");

        Assert.Empty(run.Desktop.Sent);
        Assert.Contains("never operates a terminal", run.Payloads[1]);
        Assert.Contains("real Linux desktop", run.Prompts[0]);
        Assert.True(run.Views.Closed);
        Assert.Equal(ComputerUseMode.Autopilot, run.Views.Chosen);
        Assert.NotEmpty(run.Final);
    }

    [Fact]
    public async Task TypingIntoAnEditorIsSent()
    {
        Run run = With(FakeDesktop.Editor);
        run.Actions.Enqueue(Run.Type("hi"));
        await run.Go("@ComputerUse type hi in the text editor");

        Assert.Equal(["char h", "char i"], run.Desktop.Sent);
        Assert.Contains("gedit", run.Payloads[0]);
    }

    [Fact]
    public async Task AskModeSendsNothingThatWasDenied()
    {
        Run run = With(FakeDesktop.Editor);
        run.Autopilot = false;
        run.Views.Allow = false;
        run.Actions.Enqueue(Run.Type("hi"));
        await run.Go("@ComputerUse type hi in the text editor");

        Assert.Single(run.Views.Asked);
        Assert.Empty(run.Desktop.Sent);
    }

    [Fact]
    public async Task StopEndsTheRunBeforeAnythingElseIsSent()
    {
        Run run = With(FakeDesktop.Editor);
        run.Actions.Enqueue(Run.Type("hi"));
        run.Turn = _ => run.Views.PressStop();
        await run.Go("@ComputerUse type hi in the text editor");

        Assert.Empty(run.Desktop.Sent);
        Assert.True(run.Stop.IsCancellationRequested);
        Assert.True(run.Views.Closed);
        Assert.Contains("stopped by the user", run.Final);
    }

    [Fact]
    public async Task AFollowUpGoesToComputerUseUntilTheContextIsCleared()
    {
        Run run = With(FakeDesktop.Editor);
        Assert.False(run.Agent.Handles("now save it"));
        await run.Go("@ComputerUse type hi in the text editor");

        Assert.True(run.Agent.Handles("now save it"));
        await run.Go("now save it");
        Assert.Contains("[PREVIOUS COMPUTER USE TASK]", run.Payloads[^1]);
        run.Agent.ClearContext();
        Assert.False(run.Agent.Handles("now save it"));
    }

    [Fact]
    public async Task NothingStartsWithoutAGoalOrThePermissions()
    {
        Run run = With(FakeDesktop.Editor);
        await run.Go("@ComputerUse");
        run.Desktop.Missing = "@ComputerUse needs Accessibility.";
        await run.Go("@ComputerUse type hi");

        Assert.Equal(2, run.Notices.Count);
        Assert.StartsWith("Computer Use is ready.", run.Notices[0]);
        Assert.Equal("@ComputerUse needs Accessibility.", run.Notices[1]);
        Assert.False(run.Views.IsVisible);
        Assert.Empty(run.Payloads);
    }
}
