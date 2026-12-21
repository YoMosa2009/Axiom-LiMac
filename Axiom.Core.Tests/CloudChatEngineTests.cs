using System.Collections.ObjectModel;
using Axiom.Core.Chat;
using Malx_AI;
using Xunit;
using static Axiom.Core.Tests.FakeChatServer;

namespace Axiom.Core.Tests;

public sealed class CloudChatEngineTests
{
    private static CloudChatEngine EngineFor(FakeChatServer server)
    {
        var service = new OpenRouterChatService();
        service.SetCustomEndpoint(server.Url, "test-key-not-real-123", "test-model", contextWindowTokens: 8192);
        return new CloudChatEngine(service) { ModelId = OpenRouterChatService.CustomEndpointModelId };
    }

    private static string RoleAt(FakeChatServer server, int request, int message) =>
        server.Requests[request].GetProperty("messages")[message].GetProperty("role").GetString()!;

    [Fact]
    public async Task StreamsAReplyAndSettlesIt()
    {
        using var server = new FakeChatServer(new Reply(["Hello ", "**world**"]));
        var messages = new ObservableCollection<ChatMessage> { new("user", "Hi") };

        await EngineFor(server).SendAsync(messages, default);

        ChatMessage reply = Assert.Single(messages, message => message.Role == "assistant");
        Assert.Equal("Hello **world**", reply.Content);
        Assert.False(reply.IsStreaming);
        Assert.False(reply.IsThinkingInProgress);
        Assert.Equal("system", RoleAt(server, 0, 0));
        Assert.Equal("user", RoleAt(server, 0, 1));
    }

    [Fact]
    public async Task ContinuesAReplyThatHitTheLengthLimit()
    {
        using var server = new FakeChatServer(new Reply(["One, two,"], Finish: "length"), new Reply([" three."]));
        var messages = new ObservableCollection<ChatMessage> { new("user", "Count") };

        await EngineFor(server).SendAsync(messages, default);

        Assert.Equal("One, two, three.", messages[^1].Content);
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task StopKeepsThePartialReplyAndSaysSo()
    {
        using var server = new FakeChatServer(new Reply(["Partial answer"], HangAfterChunks: true));
        using var stop = new CancellationTokenSource();
        var messages = new ObservableCollection<ChatMessage> { new("user", "Go") };

        Task sending = EngineFor(server).SendAsync(messages, stop.Token);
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

        await Assert.ThrowsAnyAsync<Exception>(() => EngineFor(server).SendAsync(messages, default));

        Assert.Equal("user", Assert.Single(messages).Role);
    }

    [Fact]
    public async Task WithoutAKeyNothingIsSent()
    {
        var messages = new ObservableCollection<ChatMessage> { new("user", "Go") };
        await Assert.ThrowsAsync<InvalidOperationException>(() => new CloudChatEngine(new OpenRouterChatService()).SendAsync(messages, default));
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
}
