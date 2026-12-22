using Avalonia.Controls;
using Malx_AI;

namespace Axiom.Desktop.Views;

/// <summary>The Persona Memory tab. The view model is the Windows app's own.</summary>
public sealed partial class PersonaPage : UserControl
{
    public PersonaPage() => InitializeComponent();

    /// <summary>Read at the start, so that the reply preferences apply before the tab was ever opened.</summary>
    internal void Attach()
    {
        var notes = new PersonaMemoryViewModel(PersonaMemoryService.Shared);
        DataContext = notes;
        _ = notes.InitializeAsync();
    }
}
