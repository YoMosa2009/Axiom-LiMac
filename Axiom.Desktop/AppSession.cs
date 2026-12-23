using Axiom.Core;
using Axiom.Core.Chat;
using Axiom.Core.Platform;
using Malx_AI;

namespace Axiom.Desktop;

/// <summary>What the windows share: the platform, the settings, the chats and the cloud connection.</summary>
public sealed partial class AppSession
{
    public AppSession(PlatformServices platform, SettingsStore settings)
    {
        Platform = platform;
        Settings = settings;
        Chats = new ChatLibrary();
        CloudToolReliability.UseStoragePath(Path.Combine(AppDataPaths.Root, "cloud_tool_reliability.json"));
        ModelHealth = id => Cloud.GetModelHealthAsync(id);
        Engine = new CloudChatEngine(Cloud) { Skills = AxiomCapabilityRegistry.Shared, Persona = PersonaMemoryService.Shared };
        Engine.SystemPrompt = () => SystemPrompt;
        Local.Persona = PersonaMemoryService.Shared;
        Local.Compaction = Engine.Compaction;
        string saved = settings.Get(SettingsStore.SelectedModelSetting);
        if (Models.Any(model => model.Id == saved))
            Engine.ModelId = saved;
    }

    public PlatformServices Platform { get; }
    public SettingsStore Settings { get; }
    public ChatLibrary Chats { get; }
    public OpenRouterChatService Cloud { get; } = new();
    public CloudChatEngine Engine { get; }

    /// <summary>The Workplace's agent and its saved sessions, read when the Workplace is first opened.</summary>
    internal Axiom.Core.Workplace.AgentWorkspace Workplace => _workplace ??= CreateWorkplace();
    private Axiom.Core.Workplace.AgentWorkspace? _workplace;

    /// <summary>On exit: the hidden browser is a program of its own and would stay behind.</summary>
    internal void CloseBrowser()
    {
        if (_workplace is { } workplace)
            Task.Run(workplace.CloseBrowserAsync).Wait(TimeSpan.FromSeconds(5));
    }

    /// <summary>How a cloud model is doing right now. A test build answers this itself.</summary>
    internal Func<string, Task<OpenRouterModelHealth>> ModelHealth { get; set; }

    private Axiom.Core.Workplace.AgentWorkspace CreateWorkplace()
    {
        var workspace = new Axiom.Core.Workplace.AgentWorkspace(Cloud, Local, AxiomCapabilityRegistry.Shared) { EncodePicture = Views.Pictures.ForModel, ComputerUse = ComputerUse.ComputerUseFeature.CreateAgent(Platform) };
        workspace.UseDesktop(ComputerUse.ComputerUseFeature.DesktopOf(Platform), new ComputerUse.SkiaCaptureEncoder());
        // Until a model is picked in the Workplace it uses the one from Chat.
        void Follow() => workspace.FollowModel(LocalSelected ? Axiom.Core.Workplace.WorkplaceBackend.Local
            : Cloud.IsCustomEndpointModel(Engine.ModelId) ? Axiom.Core.Workplace.WorkplaceBackend.Hybrid : Axiom.Core.Workplace.WorkplaceBackend.Cloud, Engine.ModelId);
        ModelChanged += Follow;
        WatchUsage(workspace);
        Follow();
        return workspace;
    }

    /// <summary>Raised when the model or the keys changed.</summary>
    public event Action? ModelChanged;

    /// <summary>The keys in use, held in memory only.</summary>
    public string OpenRouterKey { get; private set; } = string.Empty;
    public string ServerKey { get; private set; } = string.Empty;

    /// <summary>The key store has not answered yet; it may be asking for its password.</summary>
    public bool KeysLoading { get; private set; }

    /// <summary>What to do about it, when it takes longer than a store that is open.</summary>
    public string? LockedKeysText => KeysLoading
        ? $"Your saved key is still locked. {(OperatingSystem.IsMacOS() ? "Your keychain" : "Your desktop's keyring")} may be asking for its password in a window of its own."
        : null;

    /// <summary>Reads the saved keys. Off the UI thread, because a locked key store first asks the user to unlock it.</summary>
    public async Task LoadKeysAsync()
    {
        KeysLoading = true;
        Engine.WhyNoKey = () => LockedKeysText;
        Avalonia.Threading.DispatcherTimer.RunOnce(() =>
        {
            if (KeysLoading)
                ModelChanged?.Invoke();
        }, TimeSpan.FromSeconds(3));
        string? key = await Task.Run(() => Platform.Secrets.Load(SettingsStore.OpenRouterKeyName));
        string? serverKey = await Task.Run(() => Platform.Secrets.Load(SettingsStore.CustomEndpointKeyName));
        KeysLoading = false;
        // A key the user typed while the store was locked wins over the saved one.
        if (OpenRouterKey.Length == 0)
            Cloud.SetApiKey(OpenRouterKey = key ?? string.Empty);
        if (ServerKey.Length == 0)
            ApplyCustomEndpoint(serverKey ?? string.Empty);
        await Account.RestoreAsync();
        ModelChanged?.Invoke();
        _ = Account.RefreshAsync();
    }

    /// <summary>The subscription's model while it is in use, the models of the user's own key, and Hybrid Local.</summary>
    public IEnumerable<(string Id, string Label)> Models =>
        (Cloud.HasValidManagedEndpoint ? [(OpenRouterChatService.AxiomManagedModelId, Cloud.ResolveModelLabel(OpenRouterChatService.AxiomManagedModelId))] : Array.Empty<(string, string)>())
        .Concat(Cloud.SelectableModels.Where(model => !Cloud.IsManagedEndpointModel(model.Id) && !Cloud.IsCustomEndpointModel(model.Id)
            && (Cloud.HasValidKey || !Cloud.HasValidManagedEndpoint)))
        .Append((OpenRouterChatService.CustomEndpointModelId, "Hybrid Local"));

    public string ModelLabel => UsingLocal ? Local.ModelName : LocalSelected ? "Local" : Cloud.ResolveModelLabel(Engine.ModelId);

    public void SelectModel(string id)
    {
        _localSelected = false;
        Engine.ModelId = id;
        Settings.Set(SettingsStore.SelectedModelSetting, id);
        ModelChanged?.Invoke();
    }

    public async Task<bool> SaveOpenRouterKeyAsync(string key)
    {
        Cloud.SetApiKey(OpenRouterKey = key.Trim());
        if (OpenRouterKey.Length == 0 && Cloud.HasValidManagedEndpoint && !Cloud.HasCredentialForModel(Engine.ModelId))
            Engine.ModelId = DefaultCloudModel;
        ModelChanged?.Invoke();
        Task kept = KeepAsync(SettingsStore.OpenRouterKeyName, OpenRouterKey);
        bool works = OpenRouterKey.Length > 0 && await Cloud.TestConnectionAsync();
        // As on Windows: the subscription steps in for a key that does not work, and a model the key cannot use is replaced.
        string model = works ? Cloud.NormalizeSelectableModelId(Engine.ModelId)
            : OpenRouterKey.Length > 0 && Cloud.HasValidManagedEndpoint && !Cloud.IsCustomEndpointModel(Engine.ModelId) ? OpenRouterChatService.AxiomManagedModelId
            : Engine.ModelId;
        if (model != Engine.ModelId)
        {
            Engine.ModelId = model;
            ModelChanged?.Invoke();
        }
        await kept;
        return works;
    }

    public async Task<bool> SaveCustomEndpointAsync(string url, string model, string key)
    {
        Settings.Set(SettingsStore.CustomEndpointUrlSetting, url.Trim());
        Settings.Set(SettingsStore.CustomEndpointModelSetting, model.Trim());
        KeepServerFacts(known: false);
        ApplyCustomEndpoint(key.Trim());
        Task kept = KeepAsync(SettingsStore.CustomEndpointKeyName, ServerKey);
        bool works = Cloud.HasValidCustomEndpoint && await WorksAsync();
        if (works)
            KeepServerFacts(known: true);
        if (works && !Cloud.HasValidCloudCredential)
            SelectModel(OpenRouterChatService.CustomEndpointModelId);
        else if (!Cloud.HasValidCustomEndpoint && Cloud.IsCustomEndpointModel(Engine.ModelId))
            SelectModel(DefaultCloudModel);
        else
            ModelChanged?.Invoke();
        _ = Account.RefreshAsync();
        await kept;
        return works;

        // A server that answers for a subscription needs no test message, which would cost some of it.
        async Task<bool> WorksAsync()
        {
            // Signed in to Axiom Cloud, the answer would be about that account and not about this server.
            if (Cloud.HasValidManagedEndpoint || await Cloud.ReadAxiomSubscriptionAsync() is null)
                return await Cloud.TestCustomEndpointConnectionAsync();
            await Cloud.RefreshCustomEndpointMetadataAsync();
            return true;
        }
    }

    /// <summary>
    /// Puts a key into the system's store. It is usable already, so a store that asks for its password is not waited for:
    /// the store's status says that the key is not kept yet, and ModelChanged comes when that has changed.
    /// </summary>
    private async Task KeepAsync(string name, string value)
    {
        Task saving = Task.Run(() => Platform.Secrets.Save(name, value));
        if (await Task.WhenAny(saving, Task.Delay(3000)) == saving)
        {
            await saving;
            return;
        }
        _ = LaterAsync();

        async Task LaterAsync()
        {
            try { await saving; }
            catch (Exception ex) { _ = BackendLogService.LogErrorAsync("AppSession.KeepKey", ex); }
            ModelChanged?.Invoke();
        }
    }

    /// <summary>Removes every key from the system's key store. False when one may still be there.</summary>
    public Task<bool> DeleteSecretsAsync() => Task.Run(async () =>
    {
        ConnectorStore.Save(new Malx_AI.Mcp.McpConnectorStateFile());
        bool removed = await ConnectorStore.Pending;
        await Account.Saved;
        foreach (string name in new[] { SettingsStore.OpenRouterKeyName, SettingsStore.CustomEndpointKeyName, AxiomCloudAccount.SessionSecretName })
            removed &= Platform.Secrets.Save(name, string.Empty) || Platform.Secrets.Load(name) == null;
        return removed;
    });

    private void ApplyCustomEndpoint(string key) =>
        Cloud.SetCustomEndpoint(Settings.Get(SettingsStore.CustomEndpointUrlSetting), ServerKey = key, Settings.Get(SettingsStore.CustomEndpointModelSetting),
            int.TryParse(Settings.Get(SettingsStore.CustomEndpointWindowSetting), out int window) ? window : null,
            Settings.Get(SettingsStore.CustomEndpointVisionSetting) switch { "1" => true, "0" => false, _ => null });

    /// <summary>What the server said about its model, so that the next start knows it before the first message. A window it did not state is not kept.</summary>
    private void KeepServerFacts(bool known)
    {
        Settings.Set(SettingsStore.CustomEndpointWindowSetting, known && Cloud.CustomEndpointContextWindowIsAdvertised ? Cloud.CustomEndpointResolvedContextWindowTokens.ToString() : string.Empty);
        Settings.Set(SettingsStore.CustomEndpointVisionSetting, !known ? string.Empty : Cloud.CustomEndpointResolvedSupportsImageInput ? "1" : "0");
    }
}
