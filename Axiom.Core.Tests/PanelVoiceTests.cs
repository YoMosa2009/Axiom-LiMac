using Axiom.Core.ComputerUse;
using Axiom.Core.Platform;
using Axiom.Core.Speech;
using Malx_AI;
using Xunit;

/// <summary>Voice mode of the Computer Use panel, with a stand-in microphone, recogniser and voice.</summary>
[Collection("computer use")]
public class PanelVoiceTests
{
    private sealed class Microphone : IMicrophone
    {
        public Action<float[]>? Samples;
        public string? Refuse;
        public bool Stopped;
        public string SilenceMessage => "only silence";

        public void Start(Action<float[]> onSamples, Action<string> onStopped)
        {
            if (Refuse != null)
                throw new DictationException(Refuse);
            Samples = onSamples;
        }

        public void Stop() => Stopped = true;

        public void Say(double seconds, float level = 0.3f)
        {
            var samples = new float[(int)(seconds * SpeechSegmenter.SampleRate)];
            for (int i = 0; i < samples.Length; i++)
                samples[i] = level * MathF.Sin(i * 0.2f);
            Samples!(samples);
        }
    }

    private sealed class Recogniser : ISpeechBackend, ISpeechRecogniser
    {
        public string Words = "open the file";
        public int Heard;
        public string? Problem => null;
        public Task<ISpeechRecogniser> CreateAsync(string language) => Task.FromResult<ISpeechRecogniser>(this);

        public Task<string> RecogniseAsync(float[] samples, bool final)
        {
            if (final)
                Heard++;
            return Task.FromResult(Words);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Voice : ISpeechOutput
    {
        public bool IsAvailable { get; set; } = true;
        public readonly List<(string Text, TaskCompletionSource Done)> Said = [];

        public Task SpeakAsync(string text, CancellationToken token = default)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            token.Register(() => done.TrySetCanceled());
            lock (Said)
                Said.Add((text, done));
            return done.Task;
        }
    }

    private sealed class Panel
    {
        public readonly Microphone Microphone = new();
        public readonly Recogniser Recogniser = new();
        public readonly Voice Speaker = new();
        public readonly List<string> Shown = [], Sent = [], Log = [], Problems = [];
        public int Stops;
        public string Box = "";
        public readonly DictationSession Session;
        public readonly PanelVoice Voice;

        public Panel(bool speech = true)
        {
            Speaker.IsAvailable = speech;
            var gate = new object();
            Session = new DictationSession(Recogniser, () => Microphone, () => Box, text => Box = text, Problems.Add,
                action => { lock (gate) action(); }, _ => { });
            Voice = new PanelVoice(Session, new SpokenReplies(Speaker) { Echo = TimeSpan.FromMilliseconds(20) },
                Shown.Add, () => Stops++, Sent.Add, Log.Add);
        }

        public async Task Speak(string words)
        {
            int before = Shown.Count;
            Recogniser.Words = words;
            Microphone.Say(1.5);
            Microphone.Say(1.2, 0);
            await Until(() => Shown.Count > before);
        }
    }

    private static async Task Until(Func<bool> condition)
    {
        for (int i = 0; i < 500 && !condition(); i++)
            await Task.Delay(10);
        Assert.True(condition());
    }

    private static Panel Listening(Panel? panel = null)
    {
        PanelVoice.Remembered = false;
        panel ??= new Panel();
        _ = panel.Session.StartAsync(); // What the button does.
        return panel;
    }

    [Fact]
    public async Task EachSentenceIsSentAndShownAndStopStopsInstead()
    {
        Panel panel = Listening();
        await Until(() => panel.Voice.IsOn);

        await panel.Speak("Open the file");
        await Until(() => panel.Shown.SequenceEqual(panel.Sent));
        Assert.Equal(0, panel.Stops);
        Assert.Equal("", panel.Box);

        await panel.Speak("Stop.");
        await Until(() => panel.Stops == 1); // Comes right after the text is shown.
        Assert.Single(panel.Sent);
        Assert.Equal(2, panel.Shown.Count);
    }

    [Fact]
    public async Task TheMicrophoneIsMutedWhileAReplyIsReadAloud()
    {
        Panel panel = Listening();
        await Until(() => panel.Voice.IsOn);

        panel.Voice.Say("First reply.");
        Assert.True(panel.Session.Muted);
        int heard = panel.Recogniser.Heard;
        panel.Microphone.Say(1.5); // Axiom's own voice.
        panel.Microphone.Say(1.2, 0);

        panel.Voice.Say("Second reply.");
        await Task.Delay(100);
        Assert.True(panel.Session.Muted); // The one cut off does not unmute.
        panel.Speaker.Said[1].Done.SetResult();
        await Until(() => !panel.Session.Muted);
        Assert.Equal(heard, panel.Recogniser.Heard);
        Assert.Empty(panel.Sent);

        panel.Voice.Say("Cut off by Stop.");
        panel.Voice.Hush();
        await Until(() => !panel.Session.Muted);
    }

    [Fact]
    public async Task NothingIsReadAloudWithTheMicrophoneOff()
    {
        Panel panel = Listening();
        await Until(() => panel.Voice.IsOn);
        panel.Voice.Say("Heard.");
        await panel.Session.StopAsync();
        panel.Voice.Say("Not heard.");

        Assert.False(panel.Voice.IsOn);
        Assert.False(PanelVoice.Remembered);
        Assert.Equal(["Heard."], panel.Speaker.Said.Select(said => said.Text));
        Assert.True(panel.Speaker.Said[0].Done.Task.IsCanceled);
    }

    [Theory]
    [InlineData("No microphone was found.")]
    [InlineData("Axiom may not use the microphone. Allow it in the system's privacy settings.")]
    public async Task NoMicrophoneOrNoPermissionIsSaidAndVoiceModeStaysOff(string why)
    {
        var panel = new Panel();
        panel.Microphone.Refuse = why;
        Listening(panel);
        await Until(() => panel.Problems.Count > 0);

        Assert.Equal([why], panel.Problems);
        Assert.False(panel.Voice.IsOn);
        Assert.False(PanelVoice.Remembered);
    }

    [Fact]
    public async Task TheNextPanelListensTooAndAClosedOneSendsNothing()
    {
        Panel first = Listening();
        await Until(() => first.Voice.IsOn);
        first.Voice.Close();
        await Until(() => !first.Session.IsListening);
        Assert.True(first.Microphone.Stopped);
        Assert.True(PanelVoice.Remembered);
        Assert.Empty(first.Sent);

        var second = new Panel();
        await second.Voice.OpenAsync();
        Assert.True(second.Voice.IsOn);
        second.Voice.Close();
        PanelVoice.Remembered = false;
    }

    [Fact]
    public async Task WithoutASpeechProgramItListensAndSaysRepliesAreSilent()
    {
        Panel panel = Listening(new Panel(speech: false));
        await Until(() => panel.Voice.IsOn);
        panel.Voice.Say("Silent.");

        Assert.Contains("not read aloud", Assert.Single(panel.Log));
        Assert.False(panel.Session.Muted);
        Assert.Empty(panel.Speaker.Said);
        PanelVoice.Remembered = false;
    }
}
