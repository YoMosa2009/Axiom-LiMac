using Axiom.Core.Chat;
using Malx_AI;
using Xunit;

namespace Axiom.Core.Tests;

public sealed class ChatTests
{
    [Fact]
    public void EveryFileTheWindowsTestsLinkIsInTheSharedLibrary()
    {
        string? root = TestSetup.RepositoryRoot();
        Assert.SkipWhen(root == null, "Not running inside the repository.");
        HashSet<string> tested = TestSetup.LinkedSources(Path.Combine(root!, "Malx_AI.Tests", "Malx_AI.Tests.csproj"));
        HashSet<string> shared = TestSetup.LinkedSources(Path.Combine(root!, "Axiom.Core", "Axiom.Core.csproj"));
        Assert.NotEmpty(tested);
        Assert.Empty(tested.Except(shared, StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void ThePageRunsOnlyItsOwnScriptAndLoadsNothing()
    {
        string page = TranscriptPage.Build(AppContext.BaseDirectory);
        Assert.Contains("default-src 'none'", page);
        Assert.DoesNotContain("unsafe-eval", page);
        Assert.DoesNotMatch(@"<script(?! nonce="")", page);
        Assert.DoesNotMatch(@"script-src[^;]*'unsafe-inline'", page);
        Assert.NotEqual(page, TranscriptPage.Build(AppContext.BaseDirectory)); // A new nonce every time.
    }

    [Fact]
    public void MessageTextCannotLeaveItsPlace()
    {
        const string hostile = "</script><script>alert(1)</script><img src=x onerror=alert(1)> [x](javascript:alert(1)) **ok**";
        TranscriptPage.View reply = TranscriptPage.Describe(1, new ChatMessage("assistant", hostile));
        Assert.Contains("<strong>ok</strong>", reply.Html);
        Assert.DoesNotContain("<script", reply.Html);
        Assert.DoesNotContain("onerror", reply.Html);
        Assert.DoesNotContain("javascript:", reply.Html);

        TranscriptPage.View user = TranscriptPage.Describe(2, new ChatMessage("user", hostile));
        Assert.Null(user.Html);
        Assert.Equal(hostile, user.Text);
        Assert.DoesNotContain("<", TranscriptPage.UpdateScript([user]));
    }

    [Fact]
    public void ChatsAreNamedReusedAndReopened()
    {
        string folder = TestSetup.NewFolder();
        var chats = new ChatLibrary(new JsonChatPersistence(folder));
        chats.OpenLatest();
        ChatSession first = chats.Current;
        chats.StartNew();
        Assert.Same(first, chats.Current); // An empty chat is reused.

        chats.AddUserMessage("  How do I   bake sourdough bread in a small oven?  ");
        Assert.Equal("How do I bake sourdough bread in a...", chats.Current.Name);
        int id = chats.Current.Id;
        chats.StartNew();
        Assert.NotEqual(id, chats.Current.Id);
        chats.Rename(id, "Bread");
        chats.SetPinned(id, true);

        var reopened = new ChatLibrary(new JsonChatPersistence(folder));
        Assert.True(reopened.Open(id));
        Assert.Equal("Bread", reopened.Current.Name);
        Assert.Equal("user", Assert.Single(reopened.Current.Messages).Role);
        Assert.Equal(id, reopened.List(DateTime.Now)[0].Entry.Id);

        reopened.Delete(id);
        Assert.False(reopened.Open(id));
    }
}
