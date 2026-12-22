using Axiom.Core.ComputerUse;
using Axiom.Core.Platform;
using Xunit;

public class SpokenRepliesTests
{
    private sealed class Voice : ISpeechOutput
    {
        public List<(string Text, CancellationToken Token)> Said { get; } = [];
        public bool IsAvailable { get; init; } = true;

        public Task SpeakAsync(string text, CancellationToken token = default)
        {
            Said.Add((text, token));
            return Task.Delay(Timeout.Infinite, token);
        }
    }

    [Fact]
    public void ANewerReplyCutsTheOlderOneOff()
    {
        var voice = new Voice();
        var replies = new SpokenReplies(voice);
        replies.Speak("**Done.** See https://example.com/page");
        replies.Speak("Second");

        Assert.Equal("Done. See a link", voice.Said[0].Text);
        Assert.True(voice.Said[0].Token.IsCancellationRequested);
        Assert.False(voice.Said[1].Token.IsCancellationRequested);
        replies.Cancel();
        Assert.True(voice.Said[1].Token.IsCancellationRequested);
    }

    [Fact]
    public void NothingIsSaidWithoutAVoiceOrWords()
    {
        var silent = new Voice { IsAvailable = false };
        new SpokenReplies(silent).Speak("Hello");
        var voice = new Voice();
        new SpokenReplies(voice).Speak("  **  ");

        Assert.Empty(silent.Said);
        Assert.Empty(voice.Said);
    }
}
