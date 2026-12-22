using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Text;
using Malx_AI;
using Whisper.net;

namespace Axiom.Core.Speech;

/// <summary>
/// The built-in speech models on Whisper, as in Malx_AI/DictationController.cs: base (about 60 MB) runs the live preview, and small
/// (about 190 MB) finishes each sentence on a computer that measures fast enough. Both ship beside the app; nothing is downloaded.
/// </summary>
public sealed class WhisperSpeech(string? folder = null) : ISpeechBackend
{
    public const string ModelFile = "ggml-base-q5_1.bin", AccurateModelFile = "ggml-small-q5_1.bin";
    private const long ModelBytes = 59707625, AccurateModelBytes = 190085487;

    // A 30-second window through the small model's encoder, the fixed cost of every finished sentence.
    private const int AccurateBudgetMs = 2000;

    private readonly string _folder = folder ?? Path.Combine(AppContext.BaseDirectory, "Assets", "SpeechModels");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private WhisperFactory? _factory, _accurateFactory;
    // Null until this computer has been measured (once per app run).
    private bool? _useAccurate;
    private Task? _calibration;

    /// <summary>One for the app: the loaded models are shared by every microphone button.</summary>
    public static WhisperSpeech Shared { get; } = new();

    internal Task? Calibration => _calibration;

    public string? Problem => EngineProblem() ?? (Ready(ModelFile, ModelBytes) ? null
        : "Axiom's speech model is missing from this installation. Install the latest Axiom update to restore it.");

    /// <summary>Whisper.net ships no build for these; loading anyway would fail with an unreadable error, or end the app.</summary>
    internal static string? EngineProblem()
    {
        if (OperatingSystem.IsLinux() && RuntimeInformation.RuntimeIdentifier.Contains("musl", StringComparison.Ordinal))
            return "Voice typing is not available on this Linux: its speech engine (Whisper) has no build for musl systems such as Alpine.";
        if (OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.X64 && !Avx2.IsSupported)
            return "Voice typing is not available on this Mac: its speech engine needs a processor with AVX2.";
        return null;
    }

    private bool Ready(string file, long bytes)
    {
        try
        {
            var info = new FileInfo(Path.Combine(_folder, file));
            return info.Exists && info.Length == bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public async Task<ISpeechRecogniser> CreateAsync(string language)
    {
        Recogniser recogniser;
        await _gate.WaitAsync();
        try
        {
            _factory ??= await Task.Run(() => WhisperFactory.FromPath(Path.Combine(_folder, ModelFile)));
            recogniser = new Recogniser(this, _factory, language);
            recogniser.ProcessorFor(SpeechTranscript.AudioContextFor(0));
        }
        catch (Exception ex)
        {
            throw new DictationException("The built-in speech engine could not load on this computer: " + ex.Message
                + (OperatingSystem.IsLinux() ? " On Linux it needs glibc 2.34 or newer and the OpenMP library (package libgomp1 or libgomp)." : string.Empty));
        }
        finally
        {
            _gate.Release();
        }
        _ = BackendLogService.LogEventAsync("Dictation", $"listening, language:{language}, runtime:{Whisper.net.LibraryLoader.RuntimeOptions.LoadedLibrary}, accurate:{(_useAccurate is { } use ? use.ToString() : "measuring")}");
        _calibration ??= Task.Run(() => CalibrateAsync(language));
        return recogniser;
    }

    /// <summary>A warm-up, then one timed pass of a short clip through the full window. Until it is done, and on a computer that is
    /// too slow, base does everything. The graphics card is used when Whisper's Vulkan (Linux) or Metal (macOS) code loads.</summary>
    private async Task CalibrateAsync(string language)
    {
        try
        {
            if (!Ready(AccurateModelFile, AccurateModelBytes))
            {
                _useAccurate = false;
                return;
            }
            WhisperFactory factory = WhisperFactory.FromPath(Path.Combine(_folder, AccurateModelFile));
            long elapsed;
            await using (WhisperProcessor probe = Build(factory, language).Build())
            {
                float[] clip = SpeechTranscript.PadForModel(new float[SpeechSegmenter.SampleRate]);
                await foreach (SegmentData _ in probe.ProcessAsync(clip)) { }
                var timer = Stopwatch.StartNew();
                await foreach (SegmentData _ in probe.ProcessAsync(clip)) { }
                elapsed = timer.ElapsedMilliseconds;
            }
            bool fast = elapsed <= AccurateBudgetMs;
            if (fast)
                _accurateFactory = factory;
            else
                factory.Dispose();
            _useAccurate = fast;
            _ = BackendLogService.LogEventAsync("Dictation", $"accurate model {(fast ? "on" : "off")}: {elapsed} ms per sentence window (budget {AccurateBudgetMs} ms), runtime:{Whisper.net.LibraryLoader.RuntimeOptions.LoadedLibrary}");
        }
        catch (Exception ex)
        {
            _useAccurate = false;
            _ = BackendLogService.LogErrorAsync("Dictation.Calibrate", ex);
        }
    }

    private static WhisperProcessorBuilder Build(WhisperFactory factory, string language) => factory.CreateBuilder()
        .WithLanguage(language)
        .WithThreads(Math.Clamp(Environment.ProcessorCount / 2, 2, 8))
        .WithNoSpeechThreshold(0.6f)
        .WithNoContext();

    private sealed class Recogniser(WhisperSpeech owner, WhisperFactory factory, string language) : ISpeechRecogniser
    {
        // One processor per audio-window size (see SpeechTranscript.AudioContextFor); only the engine's worker uses them.
        private readonly Dictionary<int, WhisperProcessor> _processors = new();
        private WhisperProcessor? _accurate;

        public WhisperProcessor ProcessorFor(int audioContext)
        {
            if (!_processors.TryGetValue(audioContext, out WhisperProcessor? processor))
                _processors[audioContext] = processor = Build(factory, language).WithAudioContextSize(audioContext).Build();
            return processor;
        }

        public async Task<string> RecogniseAsync(float[] samples, bool final)
        {
            // The live preview always uses base, so it stays instant.
            WhisperProcessor processor = final && owner._useAccurate == true && owner._accurateFactory is { } accurate
                ? _accurate ??= Build(accurate, language).Build()
                : ProcessorFor(SpeechTranscript.AudioContextFor(samples.Length));
            var text = new StringBuilder();
            await foreach (SegmentData segment in processor.ProcessAsync(samples))
                text.Append(segment.Text);
            return text.ToString();
        }

        public async ValueTask DisposeAsync()
        {
            foreach (WhisperProcessor processor in _processors.Values)
                await processor.DisposeAsync();
            _processors.Clear();
            if (_accurate != null)
                await _accurate.DisposeAsync();
            _accurate = null;
        }
    }
}
