using Axiom.Core.Platform;
using Malx_AI;
using Malx_AI.ComputerUse;

namespace Axiom.Core.ComputerUse;

/// <summary>Reads replies aloud with the system's voice (spd-say, espeak-ng or say). A newer reply cuts the older one off.</summary>
public sealed class SpokenReplies(ISpeechOutput output)
{
    private CancellationTokenSource? _current;
    private int _latest;

    public bool IsAvailable => output.IsAvailable;

    /// <summary>The room echoes for a moment after the voice stops.</summary>
    internal TimeSpan Echo { get; set; } = TimeSpan.FromMilliseconds(350);

    /// <param name="mute">Turns the microphone off and on again around the voice, so Axiom never hears itself.</param>
    public void Speak(string text, Action<bool>? mute = null)
    {
        string speakable = ComputerUseVoiceText.Speakable(text);
        if (speakable.Length == 0 || !output.IsAvailable)
            return;
        Cancel();
        _current = new CancellationTokenSource();
        mute?.Invoke(true);
        _ = SayAsync(speakable, mute, ++_latest, _current.Token);
    }

    public void Cancel()
    {
        _current?.Cancel();
        _current = null;
    }

    private async Task SayAsync(string text, Action<bool>? mute, int turn, CancellationToken token)
    {
        try
        {
            await output.SpeakAsync(text, token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _ = BackendLogService.LogErrorAsync("ComputerUse.Speak", ex);
        }
        await Task.Delay(Echo);
        // A reply cut off by a newer one must not unmute the microphone in the middle of that one.
        if (turn == _latest)
            mute?.Invoke(false);
    }
}
