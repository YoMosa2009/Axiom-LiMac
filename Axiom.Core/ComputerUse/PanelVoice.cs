using Axiom.Core.Speech;
using Malx_AI.ComputerUse;

namespace Axiom.Core.ComputerUse;

/// <summary>
/// Voice mode of the session panel, as ComputerUseSessionWindow of the Windows app has it: while the microphone is on each
/// pause sends what was said, a spoken "stop" ends the session, and replies are read aloud with the microphone muted.
/// Every member is used from the window's thread.
/// </summary>
internal sealed class PanelVoice
{
    /// <summary>Voice mode outlives one session: turned on once, the next session's panel listens too.</summary>
    internal static bool Remembered;

    private readonly DictationSession _microphone;
    private readonly SpokenReplies _speech;
    private readonly Action<string> _log;
    private bool _closed, _saidNoSpeech;

    /// <param name="show">Puts what was said into the transcript.</param>
    /// <param name="stop">The Stop button's own action.</param>
    /// <param name="submit">What a typed instruction does too.</param>
    public PanelVoice(DictationSession microphone, SpokenReplies speech, Action<string> show, Action stop, Action<string> submit, Action<string> log)
    {
        (_microphone, _speech, _log) = (microphone, speech, log);
        microphone.PhraseSubmitted = phrase =>
        {
            if (_closed)
                return;
            show(phrase);
            if (ComputerUseVoiceText.IsStopCommand(phrase))
                stop();
            else
                submit(phrase);
        };
        // Off covers the user's click and a microphone that is missing, refused or gone.
        microphone.Changed += (on, _) =>
        {
            if (_closed)
                return;
            if (on && !IsOn && !speech.IsAvailable && !_saidNoSpeech)
            {
                _saidNoSpeech = true;
                log("[VOICE] No speech program was found (spd-say, espeak-ng or say), so replies are not read aloud.");
            }
            IsOn = Remembered = on;
            if (!on)
                speech.Cancel();
        };
    }

    /// <summary>The microphone button is on. The session then waits for a next task after finishing one.</summary>
    public bool IsOn { get; private set; }

    /// <summary>The panel is on the screen.</summary>
    public Task OpenAsync() => Remembered && !_closed ? _microphone.StartAsync() : Task.CompletedTask;

    public void Say(string text)
    {
        if (IsOn && !_closed)
            _speech.Speak(text, muted => _microphone.Muted = muted);
    }

    /// <summary>The Stop button: nothing more is read aloud.</summary>
    public void Hush() => _speech.Cancel();

    public void Close()
    {
        _closed = true;
        _speech.Cancel();
        _ = _microphone.StopQuietlyAsync();
    }
}
