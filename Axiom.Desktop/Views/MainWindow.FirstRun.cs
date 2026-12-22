using Axiom.Core;
using Axiom.Desktop;
using Malx_AI;

namespace Axiom.Desktop.Views;

public sealed partial class MainWindow
{
    private const string GuideShownSetting = "first_run_guide_shown";

    /// <summary>The saved keys; the guide must know about them before it decides whether anything is set up.</summary>
    private Task _keysLoaded = Task.CompletedTask;

    private void InitializeFirstRunGuide()
    {
        DownloadModelButton.Click += (_, _) => _ = OpenGuideAsync(startOnModelPage: true);
#if DEV_SCRIPT
        if (Environment.GetEnvironmentVariable("AXIOM_DEV_SCRIPT") is { Length: > 0 })
            return; // a test run asks for the guide with "firstrun"
#endif
        OnceOpened(() => _ = ShowFirstRunGuideIfNeededAsync());
    }

    /// <summary>For someone who has nothing set up yet: no model ever loaded, no cloud key, no own server. Shown once.</summary>
    internal async Task<bool> ShowFirstRunGuideIfNeededAsync()
    {
        await _keysLoaded;
        SettingsStore settings = _session.Settings;
        bool seen = settings.Get(GuideShownSetting) == "true" || settings.Get("recommended_model_first_run_prompt_shown") == "true";
        bool hasSetup = settings.Get("last_model").Length > 0 || _session.OpenRouterKey.Length > 0 || settings.Get(SettingsStore.CustomEndpointUrlSetting).Length > 0;
        if (seen || hasSetup)
            return false;
        settings.Set(GuideShownSetting, "true");
        _ = OpenGuideAsync(startOnModelPage: false);
        return true;
    }

    internal async Task OpenGuideAsync(bool startOnModelPage)
    {
        if (_reply != null && startOnModelPage)
        {
            ShowStatus("Wait for the current chat turn to finish before loading a model.");
            return;
        }
        var guide = new FirstRunGuideWindow(startOnModelPage);
        await guide.ShowDialog(this);
        switch (guide.Outcome)
        {
            case FirstRunGuideOutcome.ModelDownloaded:
                await LoadLocalModelAsync(guide.DownloadedModelPath);
                break;
            case FirstRunGuideOutcome.ImportExistingModel:
                await PickModelAsync();
                break;
            case FirstRunGuideOutcome.SetUpAxiomCloud:
                ShowSettings(true);
                Settings.FocusAccountEmail();
                break;
            case FirstRunGuideOutcome.SetUpCloud:
                ShowSettings(true);
                Settings.FocusOpenRouterKey();
                break;
            case FirstRunGuideOutcome.SetUpServer:
                ShowSettings(true);
                Settings.FocusServerAddress();
                break;
        }
    }
}
