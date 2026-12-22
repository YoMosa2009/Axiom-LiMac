using System.Collections.ObjectModel;
using Axiom.Core.Chat;
using Malx_AI;
using Xunit;
using static Axiom.Core.Tests.FakeChatServer;

namespace Axiom.Core.Tests;

public sealed class CompactionTests
{
    private static CloudChatEngine EngineFor(FakeChatServer server, int window)
    {
        var service = new OpenRouterChatService();
        service.SetCustomEndpoint(server.Url, "test-key-not-real-123", "test-model", contextWindowTokens: window);
        return new CloudChatEngine(service) { ModelId = OpenRouterChatService.CustomEndpointModelId };
    }

    // A long chat: short turns about one subject, then long ones that fill a small model's context. Turns over 200
    // characters count as important and are kept, as on Windows.
    private static ObservableCollection<ChatMessage> LongChat()
    {
        var messages = new ObservableCollection<ChatMessage> { new("user", "Help me plan a garden. No tables, please.") };
        for (int week = 0; week < 8; week++)
        {
            messages.Add(new ChatMessage("user", $"Tell me how the garden tomatoes are watered in week {week}, please, briefly."));
            messages.Add(new ChatMessage("assistant", $"Garden tomatoes are watered every second morning in week {week}, at the roots."));
        }
        for (int turn = 0; turn < 6; turn++)
        {
            messages.Add(new ChatMessage("user", "Explain the soil. " + string.Join(' ', Enumerable.Repeat("compost loam drainage", 100))));
            messages.Add(new ChatMessage("assistant", "About soil. " + string.Join(' ', Enumerable.Repeat("compost loam drainage", 100))));
        }
        return messages;
    }

    [Fact]
    public async Task OldTurnsBecomeSummariesWhenTheContextGetsFull()
    {
        Reply summary = new(["The user is planning a garden with tomatoes and wants no tables."]);
        using var server = new FakeChatServer(Enumerable.Repeat(summary, 40).ToArray());
        CloudChatEngine engine = EngineFor(server, window: 8192);
        ObservableCollection<ChatMessage> messages = LongChat();
        var status = new List<bool>();
        engine.Compacting += status.Add;
        int before = messages.Count;

        await engine.SendAsync(messages, [], default);

        Assert.Equal([true, false], status);
        Assert.Contains(messages, message => message.Role == "context-summary" && message.Content.StartsWith("[Compressed: ", StringComparison.Ordinal));
        Assert.Contains(messages, message => message.IsCompactionMarker && message.Content.Contains("Cloud context optimized"));
        Assert.True(messages.Count < before);
        Assert.Equal("Help me plan a garden. No tables, please.", messages[0].Content);
        Assert.Equal("assistant", messages[^1].Role);
        string sent = server.Requests[^1].GetProperty("messages").ToString();
        Assert.Contains("Retain this summary of earlier discussion", sent);
    }

    [Fact]
    public async Task NothingIsCompressedWhenSwitchedOffOrShort()
    {
        using var server = new FakeChatServer(new Reply(["Fine."]), new Reply(["Fine."]));
        CloudChatEngine engine = EngineFor(server, window: 8192);
        engine.CompactionEnabled = false;
        try
        {
            ObservableCollection<ChatMessage> messages = LongChat();
            int before = messages.Count;
            await engine.SendAsync(messages, [], default);
            Assert.Equal(before + 1, messages.Count);
        }
        finally
        {
            engine.CompactionEnabled = true;
        }

        var brief = new ObservableCollection<ChatMessage> { new("user", "Hi") };
        await engine.SendAsync(brief, [], default);
        Assert.Equal(2, brief.Count);
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public void ASummarySurvivesABranch()
    {
        string folder = Directory.CreateTempSubdirectory("axiom-test-").FullName;
        try
        {
            var chat = new ChatSession("Garden") { Id = 1 };
            chat.Messages.Add(new ChatMessage("context-summary", "[Compressed: garden] tomatoes"));
            chat.Messages.Add(new ChatMessage("user", "next"));
            chat.Messages.Add(new ChatMessage("system", "── Cloud context optimized ──"));
            var branches = new ChatBranches();

            ChatBranch branch = branches.Fork(chat, chat.Messages.Count, 1, "b");

            Assert.Equal(["context-summary", "user"], branch.Messages.Select(message => message.Role));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
