using Axiom.Core.Chat;
using Axiom.Core.Local;
using Malx_AI;
using Xunit;

namespace Axiom.Core.Tests;

/// <summary>What a local model is given for a turn, and what happens with what it answers.</summary>
public sealed class LocalChatTests
{
    private const string Deck = "@ProjectCanvas make a slide deck about sleep";
    private const string Outline = "TITLE: Sleep\nSUBTITLE: Rest well\nSLIDE: Why\n- Restores the body\n- Helps memory\nSLIDE: How\n- Same bedtime\n- No screens\n";

    static LocalChatTests() => NativeBackendInit.Configure();

    private sealed class Pane : ICanvasPane
    {
        public ArtifactRenderInfo Artifact { get; private set; } = ArtifactRenderInfo.None(string.Empty);
        public (double Width, double Height, double ExpandedWidth) PageSize => (420, 700, 1000);
        public string Status { get; private set; } = string.Empty;
        public void Show(ArtifactRenderInfo artifact) => Artifact = artifact;
        public void SetStatus(string text) => Status = text;
    }

    private static AxiomCapabilityRegistry Skills(params string[] attached)
    {
        var registry = new AxiomCapabilityRegistry(Path.Combine(TestSetup.NewFolder(), "skills.json"));
        foreach (string id in attached)
            registry.SetSkillAttached(id, true);
        return registry;
    }

    private static readonly LocalCanvas EmptyCanvas = new(ArtifactRenderInfo.None(string.Empty), (420, 700, 1000));

    /// <summary>The size class comes from the name, as for a file without the figure in its header.</summary>
    private static LocalRequestInput Input(string size, params string[] turns) => new($"model-{size}", $"model-{size}.gguf", 8192,
        new LocalChatSettings("Be helpful.", 0.7f, 0.05f),
        turns.Select((text, index) => new ChatMessage(index % 2 == 0 ? "user" : "assistant", text)).ToList())
    { Skills = Skills(), Canvas = EmptyCanvas, Persona = "[PERSONA] likes owls" };

    [Fact]
    public void ASubOneBModelGetsAShortSystemPromptAndTheFormatNextToTheTask()
    {
        LocalRequest request = LocalRequest.Build(Input("600M", "Never use the colour red.", "Fine.", Deck));

        Assert.Equal(SmallModelCanvasPlanner.MicroSystemPrompt, request.SystemPrompt);
        Assert.Equal(SmallModelCanvasPlanner.BuildUserTurn(request.CanvasPlan!), request.ModelUserText);
        Assert.Contains("Begin your answer with \"TITLE:\".", request.ModelUserText);
        Assert.Empty(request.History);
        Assert.Equal(LocalChatPrompting.SubOneBStructuredCanvasMaxTokens, request.Params.MaxTokens);
        Assert.True(request.RoutesToCanvas);
        Assert.False(request.Thinking);
    }

    [Fact]
    public void ACompactModelNeverWritesThePageItself()
    {
        LocalRequest request = LocalRequest.Build(Input("2B", Deck));

        Assert.Contains("Axiom builds the visual design", request.SystemPrompt);
        Assert.DoesNotContain("[PROJECT CANVAS MODE]", request.SystemPrompt);
        Assert.DoesNotContain("self-contained HTML document", request.SystemPrompt);
        Assert.DoesNotContain("owls", request.SystemPrompt);
        Assert.StartsWith("TASK: ", request.ModelUserText);
    }

    [Fact]
    public void AFollowUpCarriesTheTaskItRefersTo()
    {
        LocalRequest request = LocalRequest.Build(Input("2B", "Make a chart of rainfall", "Spring had the most.", "it must be an actual visual"));

        Assert.True(request.CanvasPlan!.IsFollowUp);
        Assert.Contains("TASK: Make a chart of rainfall", request.ModelUserText);
    }

    [Fact]
    public void ABiggerModelIsToldToWriteThePageAndSeesTheOpenOne()
    {
        var open = ArtifactRenderService.DetectForNormalChat("```html\n<!DOCTYPE html><html><head><title>Old</title></head><body><p>OLD-PAGE</p></body></html>\n```");
        LocalRequest request = LocalRequest.Build(Input("7B", "fix the button on that page") with { Canvas = new LocalCanvas(open, (420, 700, 1000)) });

        Assert.Null(request.CanvasPlan);
        Assert.Contains("[PROJECT CANVAS MODE]", request.SystemPrompt);
        Assert.Contains("OLD-PAGE", request.SystemPrompt);
        Assert.Contains("fix the button", request.ModelUserText);
        Assert.DoesNotContain("owls", request.SystemPrompt);
        Assert.True(request.RoutesToCanvas);
    }

    [Fact]
    public void AnOrdinaryTurnHasThePersonaAndStandingRules()
    {
        LocalRequest request = LocalRequest.Build(Input("7B", "Never use the colour red.", "Fine.", "Describe a garden for me"));

        Assert.Contains("owls", request.SystemPrompt);
        Assert.Contains("Never use the colour red.", request.SystemPrompt);
        Assert.False(request.RoutesToCanvas);
        Assert.Equal(2, request.History.Count);
    }

    [Theory]
    [InlineData("2B", false)]
    [InlineData("13B", true)]
    public void AttachedSkillsAreOfferedBySizeClass(string size, bool bySubject)
    {
        AxiomCapabilityRegistry skills = Skills("slide-deck-studio");
        LocalRequest request = LocalRequest.Build(Input(size, "What makes a talk good?") with { Skills = skills });

        Assert.Contains(skills.BuildSystemInstruction("What makes a talk good?", "Normal Chat / Local", capableModel: bySubject), request.SystemPrompt);
        Assert.NotEqual(skills.BuildSystemInstruction("What makes a talk good?", "Normal Chat / Local", capableModel: true),
            skills.BuildSystemInstruction("What makes a talk good?", "Normal Chat / Local", capableModel: false));
    }

    [Fact]
    public void SumsComeWithACheckedResultAndTheSandbox()
    {
        LocalRequest routed = LocalRequest.Build(Input("7B", "Calculate 1280 / 4"));
        Assert.False(routed.Sandbox.IsEligible); // only the router sees this one
        Assert.Contains("CALCULATOR TOOL RESULTS", routed.CalculatorContext);
        Assert.EndsWith(routed.CalculatorContext, routed.ModelUserText);

        LocalRequest sandbox = LocalRequest.Build(Input("7B", "What is the total for 12 * 4 dollars at 5 percent interest?"));
        Assert.True(sandbox.Sandbox.IsEligible);
        Assert.Contains("[PYTHON SANDBOX]", sandbox.SystemPrompt);
        Assert.Contains("= 5 / 100.0", sandbox.Sandbox.PythonPreamble);
    }

    [Theory]
    [InlineData("600M", "FACT lines")]
    [InlineData("7B", "[WEB TURN RULE]")]
    public void WebSourcesMakeATurnOnItsOwn(string size, string rule)
    {
        LocalRequest request = LocalRequest.Build(Input(size, "Who leads Fredville?", "Nobody knows.", "Look it up: who leads Fredville now?") with
        {
            WebContext = "[[WEB SEARCH DATA]]\nAda Bloom is the mayor of Fredville. https://example.com/a\n[[END WEB SEARCH DATA]]",
        });

        Assert.True(request.HasWebContext);
        Assert.Contains(rule, request.ModelUserText);
        Assert.All(request.History, message => Assert.Equal("user", message.Role));
        Assert.Contains("Ada Bloom", request.SystemPrompt);
    }

    [Fact]
    public void AnAttachedDocumentGoesInFrontOfTheQuestion()
    {
        var file = new ChatDocumentAttachment { Name = "notes.txt", Content = "The door code word is heron.", Kind = "text" };
        LocalRequest request = LocalRequest.Build(Input("7B", "What is the code word in notes.txt?") with { Files = [file] });

        Assert.True(request.DocumentAttached);
        int text = request.ModelUserText.IndexOf("heron", StringComparison.Ordinal);
        int question = request.ModelUserText.IndexOf("Question: ", StringComparison.Ordinal);
        Assert.True(text >= 0 && question > text);
    }

    // ── Through a generated model ──────────────────────────────────────────

    private static async Task<LocalChatEngine> EngineAsync(string name = "tiny.gguf", string[]? reply = null)
    {
        string path = Path.Combine(TestSetup.NewFolder(), name);
        TinyGguf.Write(path, reply);
        var engine = new LocalChatEngine { Skills = Skills() };
        await engine.LoadAsync(path);
        return engine;
    }

    private static async Task<ChatMessage> AskAsync(LocalChatEngine engine, IList<ChatMessage> chat, string text)
    {
        chat.Add(new ChatMessage("user", text));
        await engine.SendAsync(chat, [], CancellationToken.None);
        return chat.Last(message => message.Role == "assistant");
    }

    [Theory]
    [InlineData(Outline)]
    [InlineData("# Sleep\n## Why\n- Restores the body\n- Helps memory\n## How\n- Same bedtime\n- No screens\n")] // the wrong shape
    public async Task ASmallModelsTextBecomesADeckWithAShortReply(string text)
    {
        LocalChatEngine engine = await EngineAsync(reply: [text]);
        var pane = new Pane();
        engine.Canvas = pane;

        ChatMessage reply = await AskAsync(engine, [], Deck);

        Assert.Equal(ArtifactKind.Html, pane.Artifact.Kind);
        Assert.Contains("Restores the body", pane.Artifact.RawSource);
        Assert.True(reply.IsCanvasDeliveryTurn);
        Assert.StartsWith("Here's ", reply.CanvasReplyText);
        Assert.DoesNotContain("Restores the body", reply.CanvasReplyText);
        Assert.Contains("Restores the body", reply.Content);
        await engine.UnloadAsync();
    }

    [Theory]
    [InlineData("tiny.gguf")]
    [InlineData("tiny-qwen3-4b.gguf")]
    public async Task TheNextTurnContinuesFromWhatTheModelRead(string name)
    {
        LocalChatEngine engine = await EngineAsync(name);
        var chat = new List<ChatMessage>();

        await AskAsync(engine, chat, "Say hello");
        Assert.Equal(0, engine.ContinuedTurns);
        ChatMessage second = await AskAsync(engine, chat, "And again, say that once more");

        Assert.Equal(1, engine.ContinuedTurns);
        Assert.Equal("Hello from the tiny local model.", second.Content.Trim());

        // A chat that differs from what was read is read again.
        await AskAsync(engine, [], "Say hello");
        Assert.Equal(1, engine.ContinuedTurns);
        await engine.UnloadAsync();
    }

    [Fact]
    public async Task OldTurnsOfALongChatBecomeSummariesByTheLocalModel()
    {
        LocalChatEngine engine = await EngineAsync();
        var status = new List<bool>();
        engine.Compacting += status.Add;
        var chat = new List<ChatMessage> { new("user", "Help me plan a garden. No tables, please.") };
        for (int week = 0; week < 8; week++)
        {
            chat.Add(new ChatMessage("user", $"Tell me how the garden tomatoes are watered in week {week}, please, briefly."));
            chat.Add(new ChatMessage("assistant", $"Garden tomatoes are watered every second morning in week {week}, at the roots."));
        }
        // Long turns count as important and stay, as on Windows; here they fill the context.
        string soil = string.Join(' ', Enumerable.Repeat("compost loam drainage", engine.ContextTokens / 50));
        for (int turn = 0; turn < 6; turn++)
        {
            chat.Add(new ChatMessage("user", "Explain the soil. " + soil));
            chat.Add(new ChatMessage("assistant", "About soil. " + soil));
        }

        ChatMessage reply = await AskAsync(engine, chat, "Say hello");

        Assert.Equal([true, false], status);
        Assert.Equal("Help me plan a garden. No tables, please.", chat[0].Content);
        // The tiny model answers everything with the same words, so these come from it and not from the stand-in summary.
        Assert.Contains(chat, message => message.Role == "context-summary" && message.Content.EndsWith("] Hello from the tiny local model."));
        Assert.Contains(chat, message => message.IsCompactionMarker && message.Content.StartsWith("── Context optimized at this point"));
        Assert.DoesNotContain(chat, message => message.Content.Contains("in week 0"));
        Assert.Equal("Hello from the tiny local model.", reply.Content.Trim());
        await engine.UnloadAsync();
    }

    [Fact]
    public async Task AWebTurnSearchesFirstAndIsNotContinuedFrom()
    {
        LocalChatEngine engine = await EngineAsync();
        var searched = new List<string>();
        engine.SearchWeb = (query, _) => { searched.Add(query); return Task.FromResult("[[WEB SEARCH DATA]]\nFredville is the capital. https://example.com/a\n[[END WEB SEARCH DATA]]"); };
        engine.WebSearchEnabled = () => true;
        var chat = new List<ChatMessage>();

        await AskAsync(engine, chat, "What is the capital?");
        await AskAsync(engine, chat, "And again, say that once more");

        Assert.Equal(2, searched.Count);
        Assert.Equal(0, engine.ContinuedTurns);
        await engine.UnloadAsync();
    }

    [Fact]
    public async Task PythonInAReplyRunsAndItsResultFollowsTheCode()
    {
        Assert.SkipWhen(PythonInterpreter.Find() == null, "No Python on this computer.");
        LocalChatEngine engine = await EngineAsync(reply: ["```python\nprint(20 + 3)\n```"]);

        ChatMessage reply = await AskAsync(engine, [], "How much energy is that in total?");

        Assert.Contains("Computed Result\n- 23", reply.Content);
        await engine.UnloadAsync();
    }

    [Fact]
    public async Task WithoutPythonTheReplyStaysAndTheUserIsTold()
    {
        LocalChatEngine engine = await EngineAsync(reply: ["```python\nprint(20 + 3)\n```"]);
        engine.FindPython = () => null;
        var warnings = new List<string>();
        engine.Warning += warnings.Add;

        ChatMessage reply = await AskAsync(engine, [], "Show me some code");

        Assert.DoesNotContain("Computed Result", reply.Content);
        Assert.Contains(PythonInterpreter.MissingMessage, warnings);
        await engine.UnloadAsync();
    }

    [Fact]
    public async Task OnlyPythonBlocksOfAReplyAreRun()
    {
        var ran = new List<string>();
        string answer = "```python\nprint(1)\n```\n```html\n<p>3 km</p>\n```\n```\nprint(2)\n```\n```json\n{}\n```\n```py\nprint(3)\n```";
        Task<PythonCodeExecutionOutcome> Run(string code)
        {
            ran.Add(code);
            return Task.FromResult(new PythonCodeExecutionOutcome { Code = "print(9)", WasCorrected = true, ExecutionResult = "[[PYTHON RESULT]]\n9\n[[END PYTHON RESULT]]" });
        }
        string shown = await LocalSandbox.AppendResultsAsync(answer, showResults: true, Run);
        Assert.Equal(3, ran.Count);
        Assert.Contains("print(2)", ran);
        Assert.Contains("```html\n<p>3 km</p>\n```", shown);
        Assert.Contains("```json\n{}\n```", shown);
        Assert.Contains("Computed Result", shown);

        // Someone who asked for a program gets the repaired one, without a result under it.
        string program = await LocalSandbox.AppendResultsAsync(answer, showResults: false, Run);
        Assert.Contains("print(9)", program);
        Assert.DoesNotContain("Computed Result", program);
    }
}
