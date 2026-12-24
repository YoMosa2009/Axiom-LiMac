using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Malx_AI;
using Malx_AI.Mcp;

namespace Axiom.Desktop.Views;

/// <summary>Connecting Google, GitHub and Todoist. Follows MainWindow.Mcp.cs of the Windows app.</summary>
public sealed partial class ConnectorsPage : UserControl
{
    private AppSession? _session;
    private CancellationTokenSource? _connectCancel;
    private bool _connecting;

    public ConnectorsPage() => InitializeComponent();

    internal void Attach(AppSession session)
    {
        _session = session;
        session.ConnectorsChanged += () => Dispatcher.UIThread.Post(Load);
        OpenOAuthFolderButton.Click += (_, _) => _ = OpenFolderAsync();
        ConnectGoogleButton.Click += (_, _) => _ = !McpOAuthConfig.IsGoogleAppConfigured() ? ExplainAsync("Set up Google", ConnectorSetup.Google)
            : ConnectAsync("Connect Google", "Opening your browser to sign in with Google…", "Connected as ",
            (service, token, progress) => service.ConnectGoogleAccountAsync(token, progress));
        ConnectGitHubButton.Click += (_, _) => _ = ConnectAsync("Connect GitHub", "Starting GitHub device login…", "GitHub connected as ",
            (service, token, progress) => service.ConnectGitHubAsync(token, progress));
        ConnectTodoistButton.Click += (_, _) => _ = !McpOAuthConfig.IsTodoistAppConfigured() ? ExplainAsync("Set up Todoist", ConnectorSetup.Todoist)
            : ConnectAsync("Connect Todoist", "Opening Todoist sign-in…", "Todoist connected as ",
            (service, token, progress) => service.ConnectTodoistAsync(token, progress));
        DisconnectGoogleButton.Click += (_, _) => _ = DisconnectAsync(service => service.DisconnectAllGoogle(), "Google account disconnected.");
        DisconnectGitHubButton.Click += (_, _) => _ = DisconnectAsync(service => service.DisconnectGitHub(), "GitHub disconnected.");
        DisconnectTodoistButton.Click += (_, _) => _ = DisconnectAsync(service => service.DisconnectTodoist(), "Todoist disconnected.");
        DropboxCard.IsVisible = McpFeatureFlags.DropboxConnectorEnabled;
    }

    private Window Owner => (Window)TopLevel.GetTopLevel(this)!;

    public void Load()
    {
        if (_session?.Connectors is not { } service)
            return;
        CloudHint.Text = _session.Cloud.HasValidKey && McpOAuthConfig.IsGoogleAppConfigured()
            ? "Click Connect — sign in with Google in your browser. Full Gmail + Drive tools (read/write/share). After app updates that add permissions, Disconnect and Connect again. Type @ in chat to mention a connector."
            : "Connect anytime. Tools activate when Cloud Mode is on with Axiom Cloud or an OpenRouter key. Type @ in chat to mention a connector.";

        bool google, github, todoist;
        try
        {
            McpOAuthConfig.EnsureSharedCredentialsHydrated();
            google = McpOAuthConfig.IsGoogleAppConfigured();
            github = McpOAuthConfig.IsGitHubAppConfigured();
            todoist = McpOAuthConfig.IsTodoistAppConfigured();
            OAuthStatus.Text = ConnectorSetup.Status(google, github, todoist);
        }
        catch (Exception ex)
        {
            OAuthStatus.Text = "Could not read OAuth app status: " + ex.Message;
            google = github = todoist = false;
        }

        IReadOnlyList<McpConnectorInfo> connectors = service.GetConnectors();
        Show(connectors, GoogleStatus, ConnectGoogleButton, DisconnectGoogleButton, google, ConnectorSetup.GoogleNeeded,
            "Not connected — opens your browser to sign in", McpConnectorService.GmailId, McpConnectorService.GoogleDriveId);
        Show(connectors, GitHubStatus, ConnectGitHubButton, DisconnectGitHubButton, github, ConnectorSetup.GitHubMissing,
            "Not connected — opens browser device login", McpConnectorService.GitHubId);
        Show(connectors, TodoistStatus, ConnectTodoistButton, DisconnectTodoistButton, todoist, ConnectorSetup.TodoistNeeded,
            "Not connected — opens browser to sign in", McpConnectorService.TodoistId);

        // Only connected services are "active".
        Active.Children.Clear();
        Active.Children.AddRange(connectors.Where(connector => connector.IsConnected).Select(StatusCard));
        if (Active.Children.Count == 0)
            Active.Children.Add(new TextBlock { Text = "No services connected yet. Connect one above to use it in Chat.", Classes = { "note" } });
    }

    private void Show(IReadOnlyList<McpConnectorInfo> connectors, TextBlock status, Button connect, Button disconnect, bool configured, string missing, string signedOut, params string[] ids)
    {
        McpConnectorInfo[] mine = connectors.Where(connector => ids.Contains(connector.Id) && connector.IsConnected).ToArray();
        bool connected = mine.Length > 0;
        string? account = mine.FirstOrDefault(connector => !string.IsNullOrWhiteSpace(connector.AccountLabel))?.AccountLabel;
        status.Text = !connected ? configured ? signedOut : missing
            : account == null ? "Connected" : "Connected as " + account;
        status.Classes.Set("on", connected);
        connect.IsVisible = !connected;
        disconnect.IsVisible = connected;
        connect.IsEnabled = disconnect.IsEnabled = !_connecting;
        connect.Content = _connecting ? "Connecting…" : configured || missing == ConnectorSetup.GitHubMissing ? "Connect" : "Set up…";
        ToolTip.SetTip(connect, configured ? "Sign in with your browser" : "What to do before you can sign in");
    }

    private static Control StatusCard(McpConnectorInfo connector)
    {
        var glyph = new Border
        {
            Width = 36, Height = 36, CornerRadius = new(8), BorderThickness = new(1), Margin = new(0, 0, 10, 0),
            Child = new TextBlock { Text = connector.LogoGlyph, FontSize = 16, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        Bind(glyph, Border.BackgroundProperty, "NotebookSurfaceBrush");
        Bind(glyph, Border.BorderBrushProperty, "PrimaryAccentBrush");

        var ready = new TextBlock { Text = "Ready · @" + connector.Handle, FontSize = 10, Margin = new(0, 2, 0, 0) };
        Bind(ready, TextBlock.ForegroundProperty, "PrimaryAccentBrush");
        var text = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children = { new TextBlock { Text = connector.DisplayName, FontSize = 12, FontWeight = FontWeight.SemiBold }, ready },
        };
        var state = new TextBlock { Text = "Connected", FontSize = 11, FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center, Margin = new(10, 0, 0, 0) };
        Bind(state, TextBlock.ForegroundProperty, "PrimaryAccentBrush");

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        Grid.SetColumn(text, 1);
        Grid.SetColumn(state, 2);
        grid.Children.AddRange([glyph, text, state]);
        return new Border { Classes = { "card" }, Padding = new(12, 10), Margin = new(0, 0, 0, 8), Child = grid };
    }

    private static void Bind(Control control, Avalonia.AvaloniaProperty property, string resource) =>
        control[!property] = control.GetResourceObservable(resource).ToBinding();

    private async Task ConnectAsync(string title, string opening, string done,
        Func<McpConnectorService, CancellationToken, IProgress<string>, Task<string>> connect)
    {
        if (_session?.Connectors is not { } service || _connecting)
            return;
        // A sign-in is never written anywhere else, so without a key store there is none.
        if (!_session.ConnectorStore.CanSave)
        {
            await PromptWindow.TellAsync(Owner, title,
                "Axiom keeps a connector's sign-in only in the system's key store, so it did not sign in.\n\n" + _session.ConnectorStore.Status);
            return;
        }

        _connecting = true;
        _connectCancel?.Cancel();
        _connectCancel = new CancellationTokenSource();
        SetProgress(opening);
        Load();
        bool connected = false;
        try
        {
            var progress = new Progress<string>(OnProgress);
            CancellationToken token = _connectCancel.Token;
            string account = await Task.Run(() => connect(service, token, progress));
            Owner.Activate();
            SetProgress(done + account);
            connected = true;
        }
        catch (OperationCanceledException)
        {
            SetProgress(null);
        }
        catch (Exception ex)
        {
            Owner.Activate();
            SetProgress(null);
            await PromptWindow.TellAsync(Owner, title, ex.Message);
        }
        finally
        {
            _connecting = false;
            Load();
        }
        // Saving goes on in the background, and a slow key store keeps no button waiting.
        if (connected && !await _session.ConnectorStore.Pending)
            await PromptWindow.TellAsync(Owner, title, "Connected until Axiom closes. The sign-in could not be saved.\n\n" + _session.ConnectorStore.Status);
    }

    private async Task DisconnectAsync(Action<McpConnectorService> disconnect, string done)
    {
        if (_session?.Connectors is not { } service)
            return;
        await Task.Run(() => disconnect(service));
        SetProgress(done);
        Load();
        if (!await _session.ConnectorStore.Pending)
            await PromptWindow.TellAsync(Owner, "Connectors", "The saved sign-in could not be removed.\n\n" + _session.ConnectorStore.Status);
    }

    private void SetProgress(string? text)
    {
        ProgressText.Text = text;
        ProgressText.IsVisible = !string.IsNullOrWhiteSpace(text);
    }

    /// <summary>GitHub's device code has to be shown, because its page asks for a code from the app.</summary>
    private void OnProgress(string message)
    {
        // A report can arrive after the sign-in has ended.
        if (!_connecting || string.IsNullOrWhiteSpace(message))
            return;
        if (!message.StartsWith("DEVICE_CODE|", StringComparison.Ordinal))
        {
            SetProgress(message);
            return;
        }
        string[] parts = message.Split('|');
        string code = parts.Length > 1 ? parts[1] : string.Empty;
        if (code.Length == 0)
            return;
        _ = Owner.Clipboard?.SetTextAsync(code);
        SetProgress($"GitHub code: {code}  (copied — paste it in the browser)");
        _ = PromptWindow.TellAsync(Owner, "GitHub device code",
            McpConnectorTexts.GitHubDeviceCode(code, parts.Length > 2 ? parts[2] : "https://github.com/login/device"));
    }

    /// <summary>Instead of a sign-in that cannot work: what the user needs first, and the folder to put it in.</summary>
    private async Task ExplainAsync(string title, string steps)
    {
        if (await PromptWindow.ConfirmAsync(Owner, title, steps, "Open folder", "Close"))
            await OpenFolderAsync();
        Load();
    }

    private async Task OpenFolderAsync()
    {
        try
        {
            McpOAuthConfig.EnsureSharedCredentialsHydrated();
            Directory.CreateDirectory(McpOAuthConfig.SharedOAuthRoot);
            if (_session!.Platform.Links.OpenFolder(McpOAuthConfig.SharedOAuthRoot))
                return;
            await PromptWindow.TellAsync(Owner, "Connectors", "Could not open the OAuth app folder:\n" + McpOAuthConfig.SharedOAuthRoot);
        }
        catch (Exception ex)
        {
            await PromptWindow.TellAsync(Owner, "Connectors", "Could not open the OAuth app folder:\n" + ex.Message);
        }
    }
}
