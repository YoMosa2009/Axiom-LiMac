using Axiom.Core.Speech;

namespace Axiom.Desktop.Views;

public sealed partial class MainWindow
{
    /// <summary>The Chat composer's microphone: voice typing into the prompt box.</summary>
    private DictationSession? _chatDictation;

    private void SetUpVoice() => _chatDictation = DictationButton.Attach(MicButton, Input,
        problem => _ = PromptWindow.TellAsync(this, "Voice typing", problem));

    /// <summary>Sending ends voice typing; the words still being spoken are in the box when this returns.</summary>
    private Task StopVoiceAsync() => _chatDictation?.StopQuietlyAsync() ?? Task.CompletedTask;
}
