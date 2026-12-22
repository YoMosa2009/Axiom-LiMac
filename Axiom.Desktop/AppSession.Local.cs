using Axiom.Core.Local;
using Malx_AI;

namespace Axiom.Desktop;

public sealed partial class AppSession
{
    /// <summary>The model on this computer, when one is loaded.</summary>
    public LocalChatEngine Local { get; } = new();

    /// <summary>True while messages go to the local model rather than the selected cloud model.</summary>
    public bool UsingLocal => _localSelected && Local.IsLoaded;
    private bool _localSelected;

    public void SelectLocalModel()
    {
        _localSelected = true;
        ModelChanged?.Invoke();
    }
}
