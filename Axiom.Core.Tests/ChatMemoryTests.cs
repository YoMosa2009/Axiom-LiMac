using System.Collections.ObjectModel;
using Axiom.Core;
using Axiom.Core.Chat;
using Malx_AI;
using Xunit;
using static Axiom.Core.Tests.FakeChatServer;

namespace Axiom.Core.Tests;

public sealed class ChatMemoryTests
{
    [Fact]
    public async Task AStandingRuleFromAnEarlierTurnTravelsWithTheQuestion()
    {
        using var server = new FakeChatServer(new Reply(["Done."]));
        var service = new OpenRouterChatService();
        service.SetCustomEndpoint(server.Url, "test-key-not-real-123", "test-model", contextWindowTokens: 32768);
        var messages = new ObservableCollection<ChatMessage>
        {
            new("user", "Never use tables in your answers."),
            new("assistant", "Understood."),
            new("user", "Compare apples and pears."),
        };

        await new CloudChatEngine(service) { ModelId = OpenRouterChatService.CustomEndpointModelId }.SendAsync(messages, [], default);

        var sent = server.Requests[0].GetProperty("messages");
        Assert.Contains("Never use tables", sent[sent.GetArrayLength() - 1].GetProperty("content").ToString());
    }

    [Fact]
    public void AChatReopensOnTheBranchThatWasOpen()
    {
        string folder = TestSetup.NewFolder();
        var chats = new ChatLibrary(folder);
        chats.OpenLatest();
        chats.AddUserMessage("Question");
        chats.Current.Messages.Add(new ChatMessage("assistant", "Answer"));
        chats.Save(chats.Current);
        chats.ForkBeforeQuestion(chats.Current.Messages[0], "edit", "Another question");
        chats.AddUserMessage("Another question");
        chats.Save(chats.Current);
        Guid open = chats.ActiveBranchId;

        var reopened = new ChatLibrary(folder);
        reopened.OpenLatest();

        Assert.Equal(open, reopened.ActiveBranchId);
        Assert.Equal("Another question", Assert.Single(reopened.Current.Messages).Content);
    }
}
