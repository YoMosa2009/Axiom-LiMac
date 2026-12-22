using System.Collections.ObjectModel;
using Axiom.Core.Chat;
using Malx_AI;
using Xunit;
using static Axiom.Core.Tests.FakeChatServer;

namespace Axiom.Core.Tests;

public sealed class ContextMeterTests
{
    private static CloudChatEngine EngineFor(FakeChatServer server)
    {
        var service = new OpenRouterChatService();
        service.SetCustomEndpoint(server.Url, "test-key-not-real-123", "test-model", contextWindowTokens: 32768);
        return new CloudChatEngine(service) { ModelId = OpenRouterChatService.CustomEndpointModelId };
    }

    [Fact]
    public void CountsFromTheProvidersLastExactNumber()
    {
        using var server = new FakeChatServer();
        CloudChatEngine engine = EngineFor(server);
        ChatMessage[] earlier = [new("user", new string('a', 4000)), new("assistant", "ok") { CloudTotalTokens = 5000 }];

        (int estimate, bool baseline) = engine.CountContextTokens(earlier[..1]);
        Assert.False(baseline);
        Assert.InRange(estimate, 1, 4999);

        (int tokens, baseline) = engine.CountContextTokens([.. earlier, new("user", "and?")]);
        Assert.True(baseline);
        Assert.InRange(tokens, 5001, 5100);
    }

    [Fact]
    public async Task MeasuresTheSpeedOfAReply()
    {
        using var server = new FakeChatServer(new Reply(["Hello ", "there, ", "friend."]));
        CloudChatEngine engine = EngineFor(server);

        await engine.SendAsync(new ObservableCollection<ChatMessage> { new("user", "Hi") }, [], default);

        var (stats, _, live) = engine.Speed.Read();
        Assert.False(live);
        Assert.NotNull(stats);
        Assert.True(stats.OutputTokens > 0);
    }
}
