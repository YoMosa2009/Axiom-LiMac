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
        // ProcessTree has a version of its own here: Axiom.Core/Platform/ProcessTree.cs says why.
        Assert.Equal(["../Malx_AI/ProcessTree.cs"], tested.Except(shared, StringComparer.OrdinalIgnoreCase));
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
        var chats = new ChatLibrary(folder);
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

        var reopened = new ChatLibrary(folder);
        Assert.True(reopened.Open(id));
        Assert.Equal("Bread", reopened.Current.Name);
        Assert.Equal("user", Assert.Single(reopened.Current.Messages).Role);
        Assert.Equal(id, reopened.List(DateTime.Now)[0].Entry.Id);

        reopened.Delete(id);
        Assert.False(reopened.Open(id));
    }

    private static ChatLibrary NewConversation(string folder)
    {
        var chats = new ChatLibrary(folder);
        chats.OpenLatest();
        foreach (string turn in new[] { "one", "two" })
        {
            chats.AddUserMessage("Question " + turn);
            chats.Current.Messages.Add(new ChatMessage("assistant", "Answer " + turn));
            chats.Save(chats.Current);
        }
        return chats;
    }

    private static string Texts(ChatLibrary chats) => string.Join("|", chats.Current.Messages.Select(message => message.Content));

    [Fact]
    public void AskingAgainKeepsTheOldBranchAndSurvivesARestart()
    {
        string folder = TestSetup.NewFolder();
        ChatLibrary chats = NewConversation(folder);
        Assert.Empty(chats.Branches);

        Assert.Equal("Question two", chats.ForkBeforeQuestion(chats.Current.Messages[3], "Regenerate"));
        Assert.Equal("Question one|Answer one", Texts(chats));
        Assert.Equal(["Main", "Regenerate: Question two"], chats.Branches.Select(branch => branch.Name));
        chats.AddUserMessage("Question two");
        chats.Current.Messages.Add(new ChatMessage("assistant", "Better answer"));
        chats.Save(chats.Current);

        // The chat was closed and opened between: the first branch must still be complete.
        var reopened = new ChatLibrary(folder);
        reopened.OpenLatest();
        Assert.Equal("Question one|Answer one|Question two|Better answer", Texts(reopened));
        reopened.OpenBranch(reopened.Branches[0].Id);
        Assert.Equal("Question one|Answer one|Question two|Answer two", Texts(reopened));
        reopened.OpenBranch(reopened.Branches[1].Id);
        Assert.Equal("Question one|Answer one|Question two|Better answer", Texts(reopened));
    }

    [Fact]
    public void EditingTheFirstMessageAndBranchingFromAReply()
    {
        ChatLibrary chats = NewConversation(TestSetup.NewFolder());
        ChatMessage reply = chats.Current.Messages[1];
        chats.PinMessage(reply);
        Assert.Equal("Question two", chats.BranchFrom(reply)!.Name);
        Assert.Equal("Question one|Answer one", Texts(chats));
        Assert.True(chats.Current.Messages[1].IsPinned);

        Assert.Equal("Edited", chats.ForkBeforeQuestion(chats.Current.Messages[0], "Edit", " Edited "));
        Assert.Empty(chats.Current.Messages);
        Assert.Null(chats.ForkBeforeQuestion(reply, "Regenerate")); // No longer in the open branch.
        Assert.Equal(3, chats.Branches.Count);
    }

    [Fact]
    public void BranchesStayWithTheirChat()
    {
        string folder = TestSetup.NewFolder();
        ChatLibrary chats = NewConversation(folder);
        int first = chats.Current.Id;
        chats.BranchFrom(chats.Current.Messages[1]);
        chats.StartNew();
        Assert.Empty(chats.Branches);
        chats.Open(first);
        Assert.Equal(2, chats.Branches.Count);

        chats.Delete(first);
        Assert.Empty(Directory.GetFiles(folder, "branches_*"));
    }

    [Fact]
    public async Task FilesGoWithTheNextMessageAndStayInTheChat()
    {
        string folder = TestSetup.NewFolder(), source = TestSetup.NewFolder();
        string text = Path.Combine(source, "notes.md"), picture = Path.Combine(source, "dot.png"), pdf = Path.Combine(source, "paper.PDF");
        File.WriteAllText(text, "# Notes\nBuy milk.");
        File.WriteAllBytes(picture, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="));
        var builder = new UglyToad.PdfPig.Writer.PdfDocumentBuilder();
        builder.AddPage(UglyToad.PdfPig.Content.PageSize.A4).AddText("Hello from a PDF", 12, new UglyToad.PdfPig.Core.PdfPoint(40, 700), builder.AddStandard14Font(UglyToad.PdfPig.Fonts.Standard14Fonts.Standard14Font.Helvetica));
        File.WriteAllBytes(pdf, builder.Build());
        var chats = new ChatLibrary(folder);
        chats.StartNew();
        foreach (string file in new[] { text, picture, pdf, text })
            chats.Attach([(await ChatAttachmentImportService.ImportAsync(file)).Attachment]);

        Assert.Equal(["dot.png", "paper.PDF", "notes.md"], chats.Current.AttachedDocuments.Select(file => file.Name));
        Assert.Contains("Hello from a PDF", chats.Current.AttachedDocuments[1].Content);
        Assert.True(chats.HasPendingFiles);
        chats.RemoveFile(chats.Current.AttachedDocuments[1]);
        chats.AddUserMessage(string.Empty);
        Assert.False(chats.HasPendingFiles);

        var reopened = new ChatLibrary(folder);
        reopened.OpenLatest();
        Assert.Equal(["dot.png", "notes.md"], reopened.Current.AttachedDocuments.Select(file => file.Name));
        ChatMessage message = Assert.Single(reopened.Current.Messages);
        Assert.Equal("Analyze the attached image(s).", message.Content);
        Assert.StartsWith("data:image/png;base64,", Assert.Single(message.AttachedImageSources));
        Assert.False(reopened.HasPendingFiles);
    }
}
