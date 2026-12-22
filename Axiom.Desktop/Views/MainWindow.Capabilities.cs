using Avalonia.Controls;
using Malx_AI;

namespace Axiom.Desktop.Views;

/// <summary>The Skills and Plugins buttons under the message box.</summary>
public sealed partial class MainWindow
{
    private CapabilityFlyout? _skills, _plugins;

    private void SetUpCapabilities()
    {
        try
        {
            AxiomCapabilityRegistry registry = _session.Engine.Skills!;
            registry.EnsureLoaded();
            _skills = new CapabilityFlyout(SkillsButton, plugins: false, registry, ShowStatus, () => _ = CreateSkillAsync());
            _plugins = new CapabilityFlyout(PluginsButton, plugins: true, registry, ShowStatus, createSkill: null);
            if (!string.IsNullOrWhiteSpace(registry.LastLoadStatusMessage))
                ShowStatus(registry.LastLoadStatusMessage);
        }
        catch (Exception ex)
        {
            _ = BackendLogService.LogErrorAsync("Capabilities", ex);
            ShowStatus("Skills and Plugins could not be loaded.");
        }
    }

    internal async Task CreateSkillAsync(CustomSkillWindow? dialog = null)
    {
        if (await (dialog ?? new CustomSkillWindow()).ShowDialog<CustomSkillDraft?>(this) is not { } draft)
            return;
        try
        {
            AxiomSkillDefinition created = _session.Engine.Skills!.AddCustomSkill(draft.Name, draft.Description, draft.Instructions, draft.ActivationTerms, draft.DeliverableFormat);
            _skills?.Refresh();
            ShowStatus(CapabilityPanelText.Created(created));
        }
        catch (Exception ex)
        {
            await PromptWindow.ConfirmAsync(this, "Create Skill", ex.Message, "OK");
        }
    }
}
