using Axiom.Core.Local;
using Malx_AI;

namespace Axiom.Desktop;

public sealed partial class AppSession
{
    private const string SystemPromptSetting = "system_prompt";

    /// <summary>The model on this computer, when one is loaded.</summary>
    public LocalChatEngine Local { get; } = new();

    /// <summary>True while messages go to the local model rather than the selected cloud model.</summary>
    public bool UsingLocal => _localSelected && Local.IsLoaded;
    private bool _localSelected;

    /// <summary>True when the Local source was chosen, whether or not a model is loaded yet.</summary>
    public bool LocalSelected => _localSelected;

    /// <summary>What the Inference Source selector shows: Local also while there is nothing else to use.</summary>
    public bool ShowsLocalSource => _localSelected || !Cloud.HasCredentialForModel(Engine.ModelId);

    /// <summary>The Cloud source. Hybrid Local's model, or one without a key, gives way to the default cloud model.</summary>
    public void SelectCloud() => SelectModel(Cloud.IsCustomEndpointModel(Engine.ModelId) || !Cloud.HasCredentialForModel(Engine.ModelId)
        ? OpenRouterChatService.DefaultModelId : Engine.ModelId);

    internal void RaiseModelChanged() => ModelChanged?.Invoke();

    public void SelectLocalModel()
    {
        _localSelected = true;
        ModelChanged?.Invoke();
    }

    // As on Windows these start at their defaults with every start of the app.
    public double LocalTemperature { get; set; } = 0.7;
    public double LocalMinP { get; set; } = 0.05;
    public double LocalContextLength { get; set; } = 8192;

    public string SystemPrompt
    {
        get => Settings.Get(SystemPromptSetting) is { Length: > 0 } saved ? saved : LocalModelDefaults.SystemPrompt;
        set => Settings.Set(SystemPromptSetting, value == LocalModelDefaults.SystemPrompt ? string.Empty : value);
    }

    /// <summary>Saves the CPU or GPU choice and loads the model again with it.</summary>
    public async Task SetProcessingModeAsync(InferenceComputeMode mode)
    {
        InferenceBackendService.CurrentMode = mode;
        bool gpu = mode == InferenceComputeMode.GpuAccelerated;
        Settings.Set(LocalModelHost.ProcessingModeSetting, gpu ? "gpu" : "cpu");
        await Local.ReloadAsync();
    }
}
