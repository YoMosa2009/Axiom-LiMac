using Axiom.Core.Platform;
using Malx_AI;
using Malx_AI.ComputerUse;

namespace Axiom.Core.ComputerUse;

/// <summary>Reads replies aloud with the system's voice (spd-say, espeak-ng or say). A newer reply cuts the older one off.</summary>
public sealed class SpokenReplies(ISpeechOutput output)
{
    private CancellationTokenSource? _current;

    public bool IsAvailable => output.IsAvailable;

    public void Speak(string text)
    {
        string speakable = ComputerUseVoiceText.Speakable(text);
        if (speakable.Length == 0 || !output.IsAvailable)
            return;
        Cancel();
        _current = new CancellationTokenSource();
        _ = SayAsync(speakable, _current.Token);
    }

    public void Cancel()
    {
        _current?.Cancel();
        _current = null;
    }

    private async Task SayAsync(string text, CancellationToken token)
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
    }
}
