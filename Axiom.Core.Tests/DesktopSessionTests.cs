using Axiom.Core.ComputerUse;
using Axiom.Core.Workplace;
using Malx_AI;
using Malx_AI.ComputerUse;
using Xunit;

/// <summary>The session controller of the Windows app, running against a fake desktop and a scripted model.</summary>
[Collection("computer use")]
public class DesktopSessionTests
{
    internal sealed class Run
    {
        public FakeDesktop Desktop { get; init; } = new();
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

        public Run(FakeDesktop? desktop = null)
        {
            Desktop = desktop ?? Desktop;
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

    // GNOME on Wayland: no window has a known place.
    private static Run ByName(params ScreenControl[] controls)
    {
        var run = new Run(new FakeDesktop { PressesByName = true });
        run.Desktop.Open.Add(FakeDesktop.Editor);
        run.Desktop.ControlsNow.AddRange(controls);
        return run;
    }

    private static ScreenControl Named(string role, string name) => new(role, name, default);

    [Fact]
    public async Task WithoutWindowPositionsAListedControlIsPressedByName()
    {
        Run run = ByName(Named("Button", "Open"), Named("Button", "Save"), Named("Button", "Delete"), Named("Button", "Delete"));
        run.Actions.Enqueue(Run.Act("\"type\":\"click\",\"target_id\":\"ui2\""));
        await run.Go("@ComputerUse press Save in the text editor");

        Assert.Contains("ui2: Button \"Save\"", run.Payloads[0]);
        Assert.DoesNotContain("center=", run.Payloads[0]);
        Assert.DoesNotContain("\"Delete\"", run.Payloads[0]); // Two of them: which one is meant could not be told.
        Assert.Contains("the ONLY way to click", run.Prompts[0]);
        Assert.Equal(["press Save"], run.Desktop.Sent);
        Assert.Contains("[TARGET CLICKED]", run.Payloads[1]);
    }

    [Theory]
    [InlineData("\"type\":\"click\",\"x\":3,\"y\":3", "No positions here")]
    [InlineData("\"type\":\"click\",\"x\":300,\"y\":200,\"target_id\":\"ui1\"", "No positions here")]
    [InlineData("\"type\":\"double_click\",\"target_id\":\"ui1\"", "No positions here")]
    [InlineData("\"type\":\"right_click\",\"target_id\":\"ui1\"", "No positions here")]
    [InlineData("\"type\":\"click\",\"target_id\":\"ui9\"", "stale or unavailable")]
    public async Task WithoutWindowPositionsNothingElseIsClicked(string action, string why)
    {
        Run run = ByName(Named("Button", "Open"));
        run.Actions.Enqueue(Run.Act(action));
        await run.Go("@ComputerUse press Open in the text editor");

        Assert.Empty(run.Desktop.Sent);
        Assert.Contains(why, run.Payloads[1]);
    }

    [Fact]
    public async Task AControlThatGotATwinSinceThePictureIsNotPressed()
    {
        Run run = ByName(Named("Button", "Open"));
        run.Turn = _ => { if (run.Desktop.ControlsNow.Count == 1) run.Desktop.ControlsNow.Add(Named("Button", "Open")); };
        run.Actions.Enqueue(Run.Act("\"type\":\"click\",\"target_id\":\"ui1\""));
        await run.Go("@ComputerUse press Open in the text editor");

        Assert.Empty(run.Desktop.Sent);
        Assert.Contains("changed or is ambiguous", run.Payloads[1]);
    }

    [Fact]
    public void ANamedControlIsPressedOnlyInTheFrontWindowAndNeverInAPasswordPrompt()
    {
        var desktop = new FakeDesktop { PressesByName = true };
        desktop.Open.Add(FakeDesktop.Editor);
        var input = new DesktopInput(desktop);
        DesktopWindow prompt = FakeDesktop.Window(40, "gcr-prompter", "Unlock", 900);
        Assert.Throws<ComputerUseRefusedException>(() => input.Press(FakeDesktop.Window(11, "gedit", "Other", 500), Named("Button", "Open")));
        desktop.Open.Insert(0, prompt);
        Assert.Throws<ComputerUseRefusedException>(() => input.Press(FakeDesktop.Editor, Named("Button", "Open")));
        Assert.Throws<ComputerUseRefusedException>(() => input.Press(prompt, Named("Button", "Unlock")));
        desktop.Front = () => null;
        Assert.Throws<ComputerUseRefusedException>(() => input.Press(FakeDesktop.Editor, Named("Button", "Open")));
        Assert.Empty(desktop.Sent);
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
