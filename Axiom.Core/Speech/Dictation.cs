using System.Diagnostics;
using System.Globalization;
using System.Text;
using Malx_AI;

namespace Axiom.Core.Speech;

// Voice typing without the window: the Linux and macOS half of Malx_AI/DictationController.cs. The text rules,
// the phrase splitting and the two sounds are the shared DictationText.cs.

/// <summary>A problem worth showing as-is.</summary>
public sealed class DictationException(string message) : Exception(message);

/// <summary>A microphone delivering 16 kHz mono samples.</summary>
public interface IMicrophone
{
    /// <summary>Starts listening, or throws <see cref="DictationException"/>. The calls come from a thread of the microphone's own.</summary>
    void Start(Action<float[]> onSamples, Action<string> onStopped);
    void Stop();
    /// <summary>True while the system is still asking the user whether Axiom may listen.</summary>
    bool AwaitingPermission => false;
    /// <summary>What to say when nothing but silence arrives.</summary>
    string SilenceMessage { get; }
}

/// <summary>Turns audio into words; one for each time the microphone is switched on.</summary>
public interface ISpeechRecogniser : IAsyncDisposable
{
    /// <summary>A finished sentence (<paramref name="final"/>) may take the slower, more accurate model.</summary>
    Task<string> RecogniseAsync(float[] samples, bool final);
}

public interface ISpeechBackend
{
    /// <summary>Why voice typing cannot work here, or null.</summary>
    string? Problem { get; }
    Task<ISpeechRecogniser> CreateAsync(string language);
}

/// <summary>Microphone audio through <see cref="SpeechSegmenter"/> into the recogniser: each phrase at the pause after it, and the
/// phrase in progress about once a second for the live preview.</summary>
internal sealed class SpeechEngine
{
    private readonly object _gate = new();
    private readonly SpeechSegmenter _segmenter;
    private readonly CancellationTokenSource _stop = new();
    private readonly IMicrophone _microphone;
    private readonly ISpeechRecogniser _recogniser;
    private readonly Action<string> _onPreview, _onPhrase, _onProblem;
    private readonly TimeSpan _silenceAfter;
    private Task? _worker;
    private bool _silenceChecked;

    /// <summary>Drops microphone audio while true (Axiom is speaking).</summary>
    public volatile bool Muted;

    public SpeechEngine(int endSilenceMs, IMicrophone microphone, ISpeechRecogniser recogniser, Action<string> onPreview, Action<string> onPhrase, Action<string> onProblem, TimeSpan? silenceAfter = null)
    {
        _segmenter = new SpeechSegmenter(endSilenceMs);
        _microphone = microphone;
        _recogniser = recogniser;
        _onPreview = onPreview;
        _onPhrase = onPhrase;
        _onProblem = onProblem;
        _silenceAfter = silenceAfter ?? TimeSpan.FromSeconds(3);
    }

    public void Begin()
    {
        _microphone.Start(samples =>
        {
            if (Muted)
                return;
            lock (_gate)
                _segmenter.Feed(samples);
        }, reason =>
        {
            if (!_stop.IsCancellationRequested)
                _onProblem("The microphone stopped: " + reason);
        });
        _worker = Task.Run(WorkAsync);
    }

    private async Task WorkAsync()
    {
        var clock = Stopwatch.StartNew();
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                float[]? finished;
                float[]? preview = null;
                lock (_gate)
                {
                    finished = _segmenter.TakeFinished();
                    if (finished == null)
                        preview = _segmenter.TakePreview();
                }

                if (finished != null)
                {
                    string text = await TranscribeAsync(finished, final: true);
                    if (text.Length > 0)
                        _onPhrase(text);
                    else
                        _onPreview(string.Empty);
                    continue;
                }

                if (preview != null)
                {
                    _onPreview(await TranscribeAsync(preview));
                    continue;
                }

                if (!_silenceChecked)
                {
                    if (_microphone.AwaitingPermission)
                        clock.Restart();
                    else if (clock.Elapsed > _silenceAfter)
                    {
                        _silenceChecked = true;
                        float peak;
                        lock (_gate)
                            peak = _segmenter.Peak;
                        if (peak == 0 && !Muted)
                        {
                            _onProblem(_microphone.SilenceMessage);
                            return;
                        }
                    }
                }

                await Task.Delay(60, _stop.Token);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _ = BackendLogService.LogErrorAsync("Dictation.Transcribe", ex);
                _onProblem("Voice typing stopped: " + ex.Message);
                return;
            }
        }
    }

    private async Task<string> TranscribeAsync(float[] samples, bool final = false)
    {
        var timer = Stopwatch.StartNew();
        string text = await _recogniser.RecogniseAsync(SpeechTranscript.ForModel(samples), final);
        double seconds = samples.Length / (double)SpeechSegmenter.SampleRate;
        if (timer.ElapsedMilliseconds > 2500)
            _ = BackendLogService.LogEventAsync("Dictation", $"slow transcription: {seconds:F1}s of audio took {timer.ElapsedMilliseconds} ms");
        return SpeechTranscript.Clean(text, seconds);
    }

    /// <summary>Stops the microphone and returns the words of the phrase that was still being spoken.</summary>
    public async Task<string> StopAsync()
    {
        _stop.Cancel();
        try { _microphone.Stop(); }
        catch (Exception ex) { _ = BackendLogService.LogErrorAsync("Dictation.Microphone", ex); }
        if (_worker != null)
        {
            try { await _worker; } catch { }
        }

        var rest = new StringBuilder();
        try
        {
            while (true)
            {
                float[]? phrase;
                lock (_gate)
                {
                    _segmenter.Flush();
                    phrase = _segmenter.TakeFinished();
                }
                if (phrase == null)
                    break;
                string text = await TranscribeAsync(phrase, final: true);
                if (text.Length > 0)
                    rest.Append(rest.Length > 0 ? " " : string.Empty).Append(text);
            }
        }
        finally
        {
            await _recogniser.DisposeAsync();
        }
        return rest.ToString();
    }
}

/// <summary>
/// One composer's voice typing, behind its microphone button. The text that was in the box stays; spoken phrases are added after it.
/// Every member is used from the window's thread; <paramref name="post"/> brings the engine's results there.
/// </summary>
public sealed class DictationSession(ISpeechBackend backend, Func<IMicrophone> microphone, Func<string?> getText, Action<string> setText,
    Action<string> showProblem, Action<Action> post, Action<byte[]> play, int endSilenceMs = 750)
{
    private static readonly Lazy<byte[]> StartSound = new(DictationSounds.Start);
    private static readonly Lazy<byte[]> StopSound = new(DictationSounds.Stop);
    private SpeechEngine? _engine;
    private CancellationTokenSource? _starting;
    private string _before = string.Empty, _committed = string.Empty, _lastWritten = string.Empty;
    private bool _muted;

    /// <summary>Whether the button is on, and a few words to show in it (null shows the listening dots).</summary>
    public event Action<bool, string?>? Changed;

    public bool IsListening => _engine != null || _starting != null;

    /// <summary>When set, each finished phrase is handed over here (and the box cleared) instead of being added to the box.</summary>
    public Action<string>? PhraseSubmitted { get; set; }

    public bool Muted
    {
        get => _muted;
        set
        {
            _muted = value;
            if (_engine is { } engine)
                engine.Muted = value;
        }
    }

    internal TimeSpan? SilenceAfter { get; set; }

    /// <summary>Stops listening without a sound and writes the last phrase into the box (used when the prompt is sent).</summary>
    public Task StopQuietlyAsync() => IsListening ? StopAsync(playSound: false) : Task.CompletedTask;

    public async Task StartAsync()
    {
        if (IsListening)
            return;
        Play(StartSound.Value);
        _before = getText() ?? string.Empty;
        _committed = string.Empty;
        _lastWritten = _before;
        var starting = new CancellationTokenSource();
        _starting = starting;
        try
        {
            if (backend.Problem is { } missing)
                throw new DictationException(missing);

            Changed?.Invoke(true, "Starting");
            IMicrophone device = microphone();
            string language = SpeechTranscript.LanguageFor(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName);
            ISpeechRecogniser recogniser = await backend.CreateAsync(language);
            var engine = new SpeechEngine(endSilenceMs, device, recogniser,
                preview => post(() => Show(preview)),
                phrase => post(() => Commit(phrase)),
                problem => post(async () =>
                {
                    if (!IsListening)
                        return;
                    await StopAsync(playSound: true);
                    showProblem(problem);
                }), SilenceAfter)
            { Muted = _muted };
            if (starting.IsCancellationRequested)
            {
                await recogniser.DisposeAsync();
                return;
            }
            try
            {
                engine.Begin();
            }
            catch
            {
                await recogniser.DisposeAsync();
                throw;
            }
            _engine = engine;
            Changed?.Invoke(true, null);
        }
        catch (Exception ex) when (!starting.IsCancellationRequested)
        {
            _ = BackendLogService.LogErrorAsync("Dictation.Start", ex);
            _engine = null;
            Changed?.Invoke(false, null);
            Play(StopSound.Value);
            showProblem(Describe(ex));
        }
        catch (Exception ex)
        {
            _ = BackendLogService.LogErrorAsync("Dictation.Start", ex);
        }
        finally
        {
            if (_starting == starting)
                _starting = null;
            starting.Dispose();
        }
    }

    public Task StopAsync() => StopAsync(playSound: true);

    private async Task StopAsync(bool playSound)
    {
        _starting?.Cancel();
        _starting = null;
        SpeechEngine? engine = _engine;
        _engine = null;
        if (playSound)
            Play(StopSound.Value);
        if (engine == null)
        {
            Changed?.Invoke(false, null);
            return;
        }

        Changed?.Invoke(false, "…");
        try
        {
            string rest = await engine.StopAsync();
            if (rest.Length > 0)
                Commit(rest);
        }
        catch (Exception ex)
        {
            _ = BackendLogService.LogErrorAsync("Dictation.Stop", ex);
        }
        finally
        {
            Show(string.Empty);
            Changed?.Invoke(IsListening, null);
        }
    }

    private void Commit(string phrase)
    {
        if (PhraseSubmitted != null)
        {
            _before = _committed = _lastWritten = string.Empty;
            setText(string.Empty);
            PhraseSubmitted(phrase);
            return;
        }
        AdoptUserEdits();
        _committed = DictationText.Append(_committed, phrase);
        Show(string.Empty);
    }

    /// <summary>The user typed while dictating: their text becomes the new starting point.</summary>
    private void AdoptUserEdits()
    {
        string current = getText() ?? string.Empty;
        if (!string.Equals(current, _lastWritten, StringComparison.Ordinal))
        {
            _before = current;
            _committed = string.Empty;
            // Windows forgets this line, so words that end a phrase right after typing are lost there.
            _lastWritten = current;
        }
    }

    private void Show(string hypothesis)
    {
        AdoptUserEdits();
        string text = DictationText.Compose(_before, _committed, hypothesis);
        if (string.Equals(text, _lastWritten, StringComparison.Ordinal))
            return;
        _lastWritten = text;
        setText(text);
    }

    private void Play(byte[] wav)
    {
        try { play(wav); }
        catch (Exception ex) { _ = BackendLogService.LogErrorAsync("Dictation.Sound", ex); }
    }

    internal static string Describe(Exception ex) => ex switch
    {
        DictationException d => d.Message,
        DllNotFoundException or BadImageFormatException or EntryPointNotFoundException =>
            "The built-in speech engine could not load on this computer: " + ex.Message,
        _ => "Voice typing could not start: " + ex.Message
    };
}
