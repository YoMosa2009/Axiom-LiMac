using System.Collections.ObjectModel;
using System.Text.Json;
using Axiom.Core.Chat;
using Malx_AI;
using Xunit;
using static Axiom.Core.Tests.FakeChatServer;

namespace Axiom.Core.Tests;

public sealed class ChatToolLoopTests
{
    // A self-hosted model, so the per-message rules for run_python and calculate apply.
    private static CloudChatEngine EngineFor(FakeChatServer server)
    {
        var service = new OpenRouterChatService();
        service.SetCustomEndpoint(server.Url, "test-key-not-real-123", "test-model", contextWindowTokens: 32768);
        return new CloudChatEngine(service)
        {
            ModelId = OpenRouterChatService.CustomEndpointModelId,
            SearchWeb = (_, _) => throw new InvalidOperationException("A test must not search the real web."),
        };
    }

    private static List<string> ToolResults(FakeChatServer server) => server.Requests[^1].GetProperty("messages").EnumerateArray()
        .Where(message => message.GetProperty("role").GetString() == "tool")
        .Select(message => message.GetProperty("content").GetString()!).ToList();

    private static List<string> OfferedTools(JsonElement request) => request.GetProperty("tools").EnumerateArray()
        .Select(tool => tool.GetProperty("function").GetProperty("name").GetString()!).ToList();

    private static string Text(JsonElement message) => message.GetProperty("content").ToString();

    private static async Task<ChatMessage> Ask(CloudChatEngine engine, string question)
    {
        var messages = new ObservableCollection<ChatMessage> { new("user", question) };
        await engine.SendAsync(messages, [], default);
        return messages[^1];
    }

    [Fact]
    public async Task RunsAToolAndAnswersFromItsResult()
    {
        using var server = new FakeChatServer(Call("calculate", """{"expression":"6*7"}"""), new Reply(["It is 42."]));

        ChatMessage reply = await Ask(EngineFor(server), "What is 6 * 7?");

        Assert.Equal("It is 42.", reply.Content);
        Assert.Contains("42", Assert.Single(ToolResults(server)));
        Assert.Equal(["recall_context", "web_search", "run_python", "calculate", "run_java", "run_tool_steps"], OfferedTools(server.Requests[0]));
        Assert.Contains("Finish the whole request in this reply.", Text(server.Requests[0].GetProperty("messages")[0]));
    }

    [Fact]
    public async Task AToolThatIsOffThisTurnDoesNotRun()
    {
        using var server = new FakeChatServer(Call("run_java", """{"code":"class A{}"}"""), Call("web_search", """{"query":"x"}"""), new Reply(["Done."]));

        await Ask(EngineFor(server), "hello");

        Assert.Equal(2, ToolResults(server).Count);
        Assert.Contains("only for checking a Project Canvas artifact", ToolResults(server)[0]);
        Assert.Contains("Web Search is off", ToolResults(server)[1]);
    }

    [Fact]
    public async Task TheSameCallIsNotRunTwiceAndARepeatingModelMustAnswer()
    {
        Reply again = Call("calculate", """{"expression":"1+1"}""");
        using var server = new FakeChatServer(again, again, again, new Reply(["Two."]));

        ChatMessage reply = await Ask(EngineFor(server), "What is 1 + 1?");

        Assert.Equal("Two.", reply.Content);
        Assert.StartsWith("Duplicate tool call suppressed.", ToolResults(server)[^1]);
        Assert.Equal("none", server.Requests[^1].GetProperty("tool_choice").GetString());
    }

    [Fact]
    public async Task SearchesBeforeAnsweringWhenWebSearchIsOn()
    {
        using var server = new FakeChatServer(Call("web_search", """{"query":"capital of Freedonia"}"""), new Reply(["Fredville."]));
        CloudChatEngine engine = EngineFor(server);
        var searched = new List<string>();
        var activity = new List<string?>();
        engine.WebSearchEnabled = true;
        engine.SearchWeb = (query, _) => { searched.Add(query); return Task.FromResult("[[WEB SEARCH DATA]]\nFredville is the capital. https://example.com/a\n[[END WEB SEARCH DATA]]"); };
        engine.Activity += activity.Add;

        await Ask(engine, "What is the capital of Freedonia?");

        Assert.Equal(2, searched.Count);
        Assert.Contains("[CLOUD WEB EVIDENCE FOR THIS TURN]", Text(server.Requests[0].GetProperty("messages")[1]));
        Assert.Contains("Fredville is the capital.", Text(server.Requests[0].GetProperty("messages")[1]));
        Assert.Contains("[WEB TOOL RESULT RULE]", Assert.Single(ToolResults(server)));
        Assert.Equal(["Searching the web", null, "Searching the web", null], activity);
    }

    [Fact]
    public async Task AnExplicitRequestSearchesWithTheToggleOff()
    {
        using var server = new FakeChatServer(new Reply(["Found."]));
        CloudChatEngine engine = EngineFor(server);
        int searches = 0;
        engine.SearchWeb = (_, _) => { searches++; return Task.FromResult("No web results were found."); };

        await Ask(engine, "look up the capital of Freedonia");

        Assert.Equal(1, searches);
        Assert.DoesNotContain("[CLOUD WEB EVIDENCE", Text(server.Requests[0].GetProperty("messages")[1]));
    }

    [Fact]
    public async Task RunsAProgramOfSteps()
    {
        using var server = new FakeChatServer(
            Call("run_tool_steps", """{"steps":[{"tool":"calculate","arguments":{"expression":"2+3"}},{"tool":"calculate","arguments":{"expression":"10*10"}}]}"""),
            new Reply(["Done."]));

        await Ask(EngineFor(server), "Add 2 + 3 and multiply 10 * 10");

        string result = Assert.Single(ToolResults(server));
        Assert.Contains("5", result);
        Assert.Contains("100", result);
    }

    [Fact]
    public async Task TellsTheUserAndTheModelWhenPythonIsMissing()
    {
        using var server = new FakeChatServer(Call("run_python", """{"code":"print(1)"}"""), new Reply(["I could not run it."]));
        CloudChatEngine engine = EngineFor(server);
        var notices = new List<string>();
        engine.FindPython = () => null;
        engine.Notice += notices.Add;

        await Ask(engine, "Run this python code");

        Assert.Equal(PythonInterpreter.MissingMessage, Assert.Single(notices));
        Assert.Contains("The code did not run.", Assert.Single(ToolResults(server)));
    }

    [Fact]
    public async Task RunsPythonAndAsksForACorrectionWhenItFails()
    {
        Assert.SkipWhen(PythonInterpreter.Find() == null, "No Python on this computer.");
        using var server = new FakeChatServer(
            Call("run_python", """{"code":"print(1/0)"}"""),
            new Reply(["```python\nprint('total = 5')\n```"]),
            new Reply(["Five."]));

        await Ask(EngineFor(server), "Run python code to get the total");

        Assert.Contains("total: 5", Assert.Single(ToolResults(server)));
        Assert.Contains("Return only a corrected Python code block.", Text(server.Requests[1].GetProperty("messages")[0]));
    }
}
