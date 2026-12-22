using Axiom.Core.Platform;
using Malx_AI;
using Xunit;

namespace Axiom.Core.Tests;

public sealed class SettingsPageTests
{
    [Fact]
    public void UsageHintSaysWhatIsUsedAndWhenTheQuotaIsGone()
    {
        var some = new OpenRouterKeyInfo(12, 50, true, 38, HasDailyRequestUsage: true);
        var none = new OpenRouterKeyInfo(50, 50, true, 0, HasDailyRequestUsage: true);

        Assert.StartsWith("12 / 50 used today · resets at 00:00 UTC.", OpenRouterKeyUsage.Hint(some, DateTimeOffset.UtcNow));
        Assert.StartsWith("Daily free-model quota exhausted.", OpenRouterKeyUsage.Hint(none, DateTimeOffset.UtcNow));
        Assert.False(OpenRouterKeyUsage.IsExhausted(some));
        Assert.Equal("Connection failed, check your network", OpenRouterKeyUsage.FailureText(OpenRouterConnectionTestFailureReason.NetworkError));
    }

    [Theory]
    [InlineData("cannot open /home/someone/project/notes.txt")]
    [InlineData("cannot open /Users/someone/project/notes.txt")]
    public void DiagnosticsNeverCarryAUnixUserName(string message)
    {
        string scrubbed = DiagnosticsReport.Scrub(message);
        Assert.DoesNotContain("someone", scrubbed);
        Assert.DoesNotContain("project", scrubbed);
    }

    [Fact]
    public void TheLogTailStartsAtAWholeLine()
    {
        string file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "first line\nsecond line\nthird line\n");
            Assert.Equal("third line\n", FeedbackFacts.ReadLogTail(file, 15));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void OnlyAFolderThatExistsIsOpened() =>
        Assert.False(new CommandLinkOpener("cmd").OpenFolder(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
}
