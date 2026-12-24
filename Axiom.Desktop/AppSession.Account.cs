using Axiom.Core;
using Axiom.Core.Workplace;
using Malx_AI;

namespace Axiom.Desktop;

public sealed partial class AppSession
{
    /// <summary>The Axiom Cloud subscription's account.</summary>
    internal AxiomCloudAccount Account => _account ??= new(Cloud, Settings, Platform.Secrets, AxiomAccountClient.ConfiguredEndpoint())
    {
        SelectedModel = () => Engine.ModelId,
        SelectModel = id =>
        {
            SelectModel(id);
            // Without the subscription, a key or a server, the model on this computer is what is left, as on Windows.
            if (!Cloud.HasCredentialForModel(id) && Local.IsLoaded)
                SelectLocalModel();
        },
        OpenLink = Platform.Links.Open
    };
    private AxiomCloudAccount? _account;

    /// <summary>The Workplace, only when something is running there. Asking does not create it.</summary>
    internal bool WorkplaceIsRunning => _workplace?.IsRunning == true;

    /// <summary>What the Cloud source uses: the subscription when it is switched on, else the default model of the user's own key.</summary>
    private string DefaultCloudModel => Cloud.HasValidManagedEndpoint ? OpenRouterChatService.AxiomManagedModelId : OpenRouterChatService.DefaultModelId;

    /// <summary>After a Workplace run on the subscription its usage has changed.</summary>
    private void WatchUsage(AgentWorkspace workspace)
    {
        bool running = false;
        workspace.Changed += () =>
        {
            bool ended = running && !workspace.IsRunning;
            running = workspace.IsRunning;
            if (ended && workspace.Backend == WorkplaceBackend.Cloud && Cloud.IsManagedEndpointModel(workspace.CloudModelId))
                _ = Account.RefreshAsync();
        };
    }
}
