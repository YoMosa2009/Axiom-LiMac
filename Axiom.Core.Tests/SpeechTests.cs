using Axiom.Core.Platform;
using Axiom.Core.Speech;
using Malx_AI;
using Xunit;

namespace Axiom.Core.Tests;

public sealed class SpeechTests
{
    /// <summary>The window's thread and box, the microphone and the model, all made up.</summary>
    private sealed class Composer
    {
        public readonly FakeMicrophone Microphone = new();
        public readonly FakeBackend Backend = new();
        public readonly List<string> Problems = new();
        public readonly List<(bool On, string? Status)> States = new();
        public readonly List<int> Sounds = new();
        private readonly object _ui = new();
        public string Box = string.Empty;
        public DictationSession Session { get; }

        public Composer(IMicrophone? microphone = null)
        {
            Session = new DictationSession(Backend, () => microphone ?? Microphone, () => Box, text => Box = text, Problems.Add,
                action => { lock (_ui) action(); }, wav => Sounds.Add(wav.Length));
            Session.Changed += (on, status) => States.Add((on, status));
        }
    }

    private sealed class FakeMicrophone : IMicrophone
    {
        public Action<float[]>? Samples;
        public Action<string>? Stopped;
        public bool Stops, Asking;
        public string? Refuse;
        public bool AwaitingPermission => Asking;
        public string SilenceMessage => "only silence";

        public void Start(Action<float[]> onSamples, Action<string> onStopped)
        {
            if (Refuse != null)
                throw new DictationException(Refuse);
            (Samples, Stopped) = (onSamples, onStopped);
        }

        public void Stop() => Stops = true;

        /// <summary>A tone loud enough to be speech, or silence.</summary>
        public void Say(double seconds, float level = 0.3f)
        {
            var samples = new float[(int)(seconds * SpeechSegmenter.SampleRate)];
            for (int i = 0; i < samples.Length; i++)
                samples[i] = level * MathF.Sin(i * 0.2f);
            Samples!(samples);
        }
    }

    private sealed class FakeBackend : ISpeechBackend, ISpeechRecogniser
    {
        public string? Problem { get; set; }
        public Exception? Fails;
        public string Words = "open the file";
        public int Disposed;
        public TaskCompletionSource? Hold;

        public async Task<ISpeechRecogniser> CreateAsync(string language)
        {
            if (Hold != null)
                await Hold.Task;
            return Fails == null ? this : throw Fails;
        }

        public Task<string> RecogniseAsync(float[] samples, bool final) => Task.FromResult(final ? Words : "open");

        public ValueTask DisposeAsync()
        {
            Disposed++;
            return ValueTask.CompletedTask;
        }
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 500 && !condition(); i++)
            await Task.Delay(10);
        Assert.True(condition());
    }

    [Fact]
    public async Task ThePreviewAndThenThePhraseAreAddedAfterWhatWasInTheBox()
    {
        var composer = new Composer { Box = "Please." };
        await composer.Session.StartAsync();
        Assert.Equal([(true, "Starting"), (true, null)], composer.States);

        composer.Microphone.Say(1.5);
        await UntilAsync(() => composer.Box == "Please. Open");
        composer.Microphone.Say(1, 0);
        await UntilAsync(() => composer.Box == "Please. Open the file");

        composer.Box += " now";
        composer.Microphone.Say(1.5);
        composer.Microphone.Say(1, 0);
        await UntilAsync(() => composer.Box == "Please. Open the file now open the file");

        await composer.Session.StopAsync();
        Assert.True(composer.Microphone.Stops);
        Assert.Equal(1, composer.Backend.Disposed);
        Assert.False(composer.Session.IsListening);
        Assert.Equal((false, null), composer.States[^1]);
        Assert.Equal(2, composer.Sounds.Count); // Start and stop.
        Assert.Empty(composer.Problems);
    }

    [Fact]
    public async Task SendingWritesTheUnfinishedPhraseWithoutASound()
    {
        var composer = new Composer();
        await composer.Session.StartAsync();
        composer.Microphone.Say(0.6);
        await composer.Session.StopQuietlyAsync();
        Assert.Equal("Open the file", composer.Box);
        Assert.Single(composer.Sounds);
    }

    [Fact]
    public async Task APhraseCanBeHandedOverInsteadOfTyped()
    {
        var composer = new Composer { Box = "typed" };
        string? sent = null;
        composer.Session.PhraseSubmitted = phrase => sent = phrase;
        await composer.Session.StartAsync();
        composer.Session.Muted = true;
        composer.Microphone.Say(1.5); // Axiom is speaking: not heard.
        composer.Session.Muted = false;
        composer.Microphone.Say(1.5);
        composer.Microphone.Say(1, 0);
        await UntilAsync(() => sent != null);
        Assert.Equal(("open the file", ""), (sent, composer.Box));
        await composer.Session.StopAsync();
    }

    [Fact]
    public async Task ProblemsSwitchTheButtonOffAndAreSaid()
    {
        foreach ((Action<Composer> arrange, string message) in new (Action<Composer>, string)[]
        {
            (c => c.Backend.Problem = "no model here", "no model here"),
            (c => c.Microphone.Refuse = "No microphone found. Plug one in and try again.", "No microphone found. Plug one in and try again."),
            (c => c.Backend.Fails = new DllNotFoundException("whisper"), "The built-in speech engine could not load on this computer: whisper"),
            (c => c.Backend.Fails = new IOException("disk"), "Voice typing could not start: disk"),
        })
        {
            var composer = new Composer { Box = "kept" };
            arrange(composer);
            await composer.Session.StartAsync();
            Assert.Equal([message], composer.Problems);
            Assert.Equal((false, null), composer.States[^1]);
            Assert.False(composer.Session.IsListening);
            Assert.Equal("kept", composer.Box);
        }
    }

    [Fact]
    public async Task SwitchingOffWhileStartingLeavesNothingRunning()
    {
        var composer = new Composer();
        composer.Backend.Hold = new TaskCompletionSource();
        Task starting = composer.Session.StartAsync();
        Assert.True(composer.Session.IsListening);
        await composer.Session.StopAsync();
        composer.Backend.Hold.SetResult();
        await starting;
        Assert.Null(composer.Microphone.Samples);
        Assert.Equal(1, composer.Backend.Disposed);
        Assert.False(composer.Session.IsListening);
        Assert.Empty(composer.Problems);
    }

    [Fact]
    public async Task SilenceIsReportedButNotWhileTheSystemIsStillAsking()
    {
        var composer = new Composer();
        composer.Session.SilenceAfter = TimeSpan.FromMilliseconds(100);
        composer.Microphone.Asking = true;
        await composer.Session.StartAsync();
        composer.Microphone.Say(1, 0);
        await Task.Delay(400);
        Assert.Empty(composer.Problems);
        composer.Microphone.Asking = false;
        await UntilAsync(() => composer.Problems.Count == 1);
        Assert.Equal("only silence", composer.Problems[0]);
        Assert.False(composer.Session.IsListening);
    }

    [Fact]
    public async Task AMicrophoneThatStopsIsReported()
    {
        var composer = new Composer();
        await composer.Session.StartAsync();
        composer.Microphone.Stopped!("unplugged");
        await UntilAsync(() => composer.Problems.Count == 1);
        Assert.Equal("The microphone stopped: unplugged", composer.Problems[0]);
        Assert.False(composer.Session.IsListening);
    }

    /// <summary>ALSA's "null" device records silence without any hardware: the whole read path, and no real microphone.</summary>
    [Fact]
    public async Task AlsaDeliversSamplesFromItsNullDevice()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Needs Linux.");
        Assert.SkipUnless(System.Runtime.InteropServices.NativeLibrary.TryLoad("libasound.so.2", out _), "ALSA is not installed.");
        int received = 0;
        var microphone = new LinuxMicrophone("null");
        microphone.Start(samples => Interlocked.Add(ref received, samples.Length), problem => Assert.Fail(problem));
        await UntilAsync(() => received >= 960);
        microphone.Stop();
    }

    [Fact]
    public void AMacSaysWhetherItMayRecord()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "Needs a Mac.");
        Assert.InRange(MacMicrophone.Permission(), 0, 3);
    }

    /// <summary>The real engine and models, on a recording from AXIOM_SPEECH_WAV (16 kHz mono 16-bit); no microphone.</summary>
    [Fact]
    public async Task TheBuiltInModelsTurnARecordingIntoWords()
    {
        string? wav = Environment.GetEnvironmentVariable("AXIOM_SPEECH_WAV");
        string? models = Environment.GetEnvironmentVariable("AXIOM_SPEECH_MODELS")
            ?? (TestSetup.RepositoryRoot() is { } root ? Path.Combine(root, "Malx_AI", "obj", "speech-model") : null);
        Assert.SkipUnless(wav != null && models != null, "Set AXIOM_SPEECH_WAV to a recording to run this.");
        byte[] file = File.ReadAllBytes(wav!);
        var samples = Audio.ToFloats(file.AsSpan(file.AsSpan().IndexOf("data"u8) + 8));
        var speech = new WhisperSpeech(models);
        Assert.Null(speech.Problem);

        await using ISpeechRecogniser recogniser = await speech.CreateAsync("en");
        float[] audio = SpeechTranscript.ForModel(samples);
        double seconds = samples.Length / (double)SpeechSegmenter.SampleRate;
        string quick = SpeechTranscript.Clean(await recogniser.RecogniseAsync(audio, final: false), seconds);
        await speech.Calibration!;
        string final = SpeechTranscript.Clean(await recogniser.RecogniseAsync(audio, final: true), seconds);

        TestContext.Current.TestOutputHelper?.WriteLine($"runtime {Whisper.net.LibraryLoader.RuntimeOptions.LoadedLibrary}: '{quick}' / '{final}'");
        Assert.Contains("fox", quick, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("fox", final, StringComparison.OrdinalIgnoreCase);
    }
}
