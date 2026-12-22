using Malx_AI;
using Malx_AI.Mcp;

namespace Axiom.Desktop;

/// <summary>The connected services: Google, GitHub and Todoist.</summary>
public sealed partial class AppSession
{
    private McpSecureStore? _connectorStore;

    internal McpSecureStore ConnectorStore => _connectorStore ??= new McpSecureStore(Platform.Secrets);

    /// <summary>Null until the saved sign-ins have been read.</summary>
    internal McpConnectorService? Connectors { get; private set; }

    /// <summary>Raised when a service was connected or disconnected. Not always on the UI thread.</summary>
    public event Action? ConnectorsChanged;

    /// <summary>Off the UI thread, because a locked key store first asks the user to unlock it.</summary>
    public async Task LoadConnectorsAsync()
    {
        McpHttp.OpenBrowser = url =>
        {
            if (!Platform.Links.Open(url))
                throw new InvalidOperationException("No browser could be opened.");
        };
        McpConnectorService service;
        try
        {
            service = await Task.Run(() => new McpConnectorService(ConnectorStore));
        }
        catch (Exception ex)
        {
            _ = BackendLogService.LogErrorAsync("MainWindow.InitializeMcpConnectors", ex);
            return;
        }
        service.Changed += () => ConnectorsChanged?.Invoke();
        Engine.Connectors = Connectors = service;
        ConnectorsChanged?.Invoke();
    }
}
