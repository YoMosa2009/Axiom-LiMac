using System.Collections.ObjectModel;
using Axiom.Core.Chat;
using Malx_AI;
using Xunit;
using static Axiom.Core.Tests.FakeChatServer;

namespace Axiom.Core.Tests;

public sealed class CloudChatEngineTests
{
    private static CloudChatEngine EngineFor(FakeChatServer server, string model = "test-model", int window = 8192)
    {
        var service = new OpenRouterChatService();
        service.SetCustomEndpoint(server.Url, "test-key-not-real-123", model, contextWindowTokens: window);
        return new CloudChatEngine(service) { ModelId = OpenRouterChatService.CustomEndpointModelId };
    }

    private static string RoleAt(FakeChatServer server, int request, int message) =>
        server.Requests[request].GetProperty("messages")[message].GetProperty("role").GetString()!;

    [Fact]
    public async Task StreamsAReplyAndSettlesIt()
    {
        using var server = new FakeChatServer(new Reply(["Hello ", "**world**"]));
        var messages = new ObservableCollection<ChatMessage> { new("user", "Hi") };

        await EngineFor(server).SendAsync(messages, [], default);

        ChatMessage reply = Assert.Single(messages, message => message.Role == "assistant");
        Assert.Equal("Hello **world**", reply.Content);
        Assert.False(reply.IsStreaming);
        Assert.False(reply.IsThinkingInProgress);
        Assert.Equal("system", RoleAt(server, 0, 0));
        Assert.Equal("user", RoleAt(server, 0, 1));
    }

    [Theory]
    [InlineData("Answer like a pirate.", "Answer like a pirate.")]
    [InlineData(" ", "You are Axiom's on-device-first AI assistant")]
    public async Task TheSystemPromptFromSettingsIsSent(string own, string expected)
    {
        using var server = new FakeChatServer(new Reply(["Arr"]));
        CloudChatEngine engine = EngineFor(server, window: 131072);
        engine.SystemPrompt = () => own;

        await engine.SendAsync(new ObservableCollection<ChatMessage> { new("user", "Hi") }, [], default);

        Assert.Contains(expected, server.Requests[0].GetProperty("messages")[0].GetProperty("content").ToString());
    }

    [Fact]
    public async Task ContinuesAReplyThatHitTheLengthLimit()
    {
        using var server = new FakeChatServer(new Reply(["One, two,"], Finish: "length"), new Reply([" three."]));
        var messages = new ObservableCollection<ChatMessage> { new("user", "Count") };

        await EngineFor(server).SendAsync(messages, [], default);

        Assert.Equal("One, two, three.", messages[^1].Content);
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task StopKeepsThePartialReplyAndSaysSo()
    {
        using var server = new FakeChatServer(new Reply(["Partial answer"], HangAfterChunks: true));
        using var stop = new CancellationTokenSource();
        var messages = new ObservableCollection<ChatMessage> { new("user", "Go") };

        Task sending = EngineFor(server).SendAsync(messages, [], stop.Token);
        for (int i = 0; i < 200 && (messages.Count < 2 || messages[1].Content.Length == 0); i++)
            await Task.Delay(25);
        stop.Cancel();
        await sending;

        Assert.StartsWith("Partial answer", messages[1].Content);
        Assert.Contains("Generation stopped.", messages[1].Content);
        Assert.False(messages[1].IsStreaming);
    }

    [Fact]
    public async Task AFailedRequestLeavesNoEmptyReply()
    {
        using var server = new FakeChatServer(Enumerable.Repeat(new Reply([], Status: 400), 5).ToArray());
        var messages = new ObservableCollection<ChatMessage> { new("user", "Go") };

        await Assert.ThrowsAnyAsync<Exception>(() => EngineFor(server).SendAsync(messages, [], default));

        Assert.Equal("user", Assert.Single(messages).Role);
    }

    [Fact]
    public async Task WithoutAKeyNothingIsSent()
    {
        var messages = new ObservableCollection<ChatMessage> { new("user", "Go") };
        await Assert.ThrowsAsync<InvalidOperationException>(() => new CloudChatEngine(new OpenRouterChatService()).SendAsync(messages, [], default));
        Assert.Single(messages);
    }

    [Fact]
    public void HistoryKeepsTheNewestTurnsInOrder()
    {
        using var server = new FakeChatServer();
        CloudChatEngine engine = EngineFor(server); // An 8K model, so 400 long turns cannot all fit.
        ChatMessage[] earlier = Enumerable.Range(0, 400).Select(i => new ChatMessage(i % 2 == 0 ? "user" : "assistant", $"turn {i} " + string.Concat(Enumerable.Repeat("word ", 800)))).ToArray();

        List<OpenRouterMessage> kept = engine.BuildHistory(earlier);

        Assert.InRange(kept.Count, 1, 399);
        Assert.StartsWith("turn 399 ", kept[^1].Text);
        Assert.StartsWith($"turn {400 - kept.Count} ", kept[0].Text);
    }

    [Fact]
    public async Task AttachedFilesReachTheModel()
    {
        using var server = new FakeChatServer(new Reply(["Yes."]), new Reply(["No."]));
        CloudChatEngine engine = EngineFor(server, "llava-test", window: 32768);
        ChatDocumentAttachment[] files =
        [
            new() { Name = "notes.txt", Content = "The code word is walrus.", FileSizeBytes = 24 },
            new() { Name = "cat.png", Kind = "image", MimeType = "image/png", Base64Data = "AAAA", Content = "Image", FileSizeBytes = 3 },
        ];
        var messages = new ObservableCollection<ChatMessage> { new("user", "What is in the first attached image?") };
        await engine.SendAsync(messages, files, default);

        string system = server.Requests[0].GetProperty("messages")[0].GetProperty("content").ToString();
        Assert.Contains("The code word is walrus.", system);
        Assert.Contains("cat.png", system);
        string user = server.Requests[0].GetProperty("messages")[1].GetProperty("content").GetRawText();
        Assert.Contains("data:image/png;base64,AAAA", user);

        // A model that cannot see gets the names only, and is told so.
        engine = EngineFor(server, window: 32768);
        await engine.SendAsync(new ObservableCollection<ChatMessage> { new("user", "And now?") }, files, default);
        Assert.DoesNotContain("AAAA", server.Requests[1].GetRawText());
        Assert.Contains("no vision support", server.Requests[1].GetRawText());
    }
}
