using System.Globalization;
using Avalonia.Controls;
using Axiom.Core.Local;
using Malx_AI;

namespace Axiom.Desktop.Views;

/// <summary>The inference page of the Windows settings: sampling, context, system prompt, CPU or GPU.</summary>
public sealed partial class InferenceCard : UserControl
{
    private AppSession? _session;
    private bool _filling;

    public InferenceCard() => InitializeComponent();

    internal void Attach(AppSession session)
    {
        _session = session;
        TemperatureSlider.ValueChanged += (_, e) => Keep(() => session.LocalTemperature = e.NewValue);
        MinPSlider.ValueChanged += (_, e) => Keep(() => session.LocalMinP = e.NewValue);
        ContextSlider.ValueChanged += (_, e) => Keep(() => session.LocalContextLength = e.NewValue);
        PromptBox.TextChanged += (_, _) => Keep(() => session.SystemPrompt = PromptBox.Text ?? string.Empty);
        ModeBox.SelectionChanged += (_, _) =>
        {
            if (!_filling && ModeBox.SelectedIndex >= 0)
                _ = session.SetProcessingModeAsync(ModeBox.SelectedIndex == 1 ? InferenceComputeMode.GpuAccelerated : InferenceComputeMode.CpuOnly);
        };
        session.ModelChanged += () =>
        {
            if (IsEffectivelyVisible)
                Load();
        };
    }

    private void Keep(Action change)
    {
        if (_filling)
            return;
        change();
        ShowValues();
    }

    public void Load()
    {
        if (_session == null)
            return;
        _filling = true;
        // With a local model in use the controls are live; otherwise they show what the cloud model uses.
        bool local = _session.UsingLocal || !_session.Cloud.HasCredentialForModel(_session.Engine.ModelId);
        OpenRouterInferenceSettingsSnapshot? cloud = local ? null : _session.Cloud.GetInferenceSettingsSnapshot(_session.Engine.ModelId);
        TopPLabel.Text = local ? "Min-P" : "Top-P";
        TemperatureSlider.Value = cloud?.Temperature ?? _session.LocalTemperature;
        MinPSlider.Value = cloud?.TopP ?? _session.LocalMinP;
        ContextSlider.Value = cloud?.ContextWindowTokens ?? _session.LocalContextLength;
        TemperatureSlider.IsEnabled = MinPSlider.IsEnabled = ContextSlider.IsEnabled = local;
        ShowValues(cloud);
        SourceText.Text = cloud == null
            ? "Local mode active. These controls affect the loaded on-device model."
            : $"Cloud mode active. Showing {cloud.ModelLabel} inference profile values for Temperature, Top-P, and Context Length.";
        PromptBox.Text = _session.SystemPrompt;
        ModeBox.SelectedIndex = InferenceBackendService.CurrentMode == InferenceComputeMode.GpuAccelerated ? 1 : 0;
        _filling = false;
        _ = ShowRecommendationAsync();
    }

    private void ShowValues(OpenRouterInferenceSettingsSnapshot? cloud = null)
    {
        TemperatureText.Text = TemperatureSlider.Value.ToString(cloud == null ? "F1" : "F2", CultureInfo.InvariantCulture);
        MinPText.Text = MinPSlider.Value.ToString("F2", CultureInfo.InvariantCulture);
        // A cloud window is often far larger than the slider goes.
        ContextText.Text = (cloud?.ContextWindowTokens ?? ContextSlider.Value).ToString("F0", CultureInfo.InvariantCulture) + " tokens";
    }

    private async Task ShowRecommendationAsync()
    {
        try
        {
            HardwareProfile hardware = await Task.Run(HardwareProfiler.Capture);
            RecommendationText.Text = $"Recommended: {InferenceBackendService.GetRecommendedModeLabel(hardware)} | GPU: {hardware.PrimaryGpuName}";
        }
        catch (Exception ex)
        {
            RecommendationText.Text = "Recommended: CPU Only (hardware probe failed)";
            _ = BackendLogService.LogErrorAsync("InferenceCard.HardwareProbe", ex);
        }
    }
}
