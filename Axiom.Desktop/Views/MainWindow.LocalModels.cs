using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Axiom.Core.Local;
using Malx_AI;

namespace Axiom.Desktop.Views;

/// <summary>Models on this computer: import a GGUF file, load it, unload it.</summary>
public sealed partial class MainWindow
{
    private void InitializeLocalModels()
    {
        ImportModelButton.Click += (_, _) => _ = PickModelAsync();
        _session.Local.Settings = () => new LocalChatSettings(_session.SystemPrompt, (float)_session.LocalTemperature, (float)_session.LocalMinP);
        _session.Local.Skills = _session.Engine.Skills;
        _session.Local.WebSearchEnabled = () => _session.Engine.WebSearchEnabled;
        _session.Local.Activity += label => Dispatcher.UIThread.Post(() => ShowActivity(label));
        // A card that could not be used is not tried again at the next start.
        _session.Local.GpuFailed += () => _session.Settings.Set(LocalModelHost.ProcessingModeSetting, "cpu");
        _session.Local.Changed += () =>
        {
            // The slider shows the context that was really allocated.
            if (_session.Local.Plan is { } plan)
                _session.LocalContextLength = Math.Clamp((double)(plan.Parameters.ContextSize ?? 8192), 512, 32768);
            _session.RaiseModelChanged();
        };
        _session.Local.Status += text => Dispatcher.UIThread.Post(() => ShowStatus(text));
        _session.Local.Warning += text => Dispatcher.UIThread.Post(() => ShowNotice(text));
        Closed += (_, _) => NativeDecodeForensics.MarkCleanShutdown();
        Opened += (_, _) =>
        {
            if (LocalChatEngine.ConsumeCrashReport() is { } warning)
                ShowNotice(warning);
        };
        _ = ResolveProcessingModeAsync();
    }

    private async Task ResolveProcessingModeAsync()
    {
        HardwareProfile hardware = await Task.Run(HardwareProfiler.Capture);
        InferenceBackendService.CurrentMode = LocalModelHost.ResolveProcessingMode(_session.Settings.Get(LocalModelHost.ProcessingModeSetting), hardware);
    }

    private async Task PickModelAsync()
    {
        var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import a model file",
            FileTypeFilter = [new FilePickerFileType("GGUF files") { Patterns = ["*.gguf", "*.GGUF"] }],
        });
        if (LocalPaths(picked) is [var path, ..])
            await LoadLocalModelAsync(path);
    }

    internal async Task LoadLocalModelAsync(string path)
    {
        if (_reply != null)
        {
            ShowStatus("Wait for the current response to finish first.");
            return;
        }
        ShowPage(ChatTab);
        ShowNotice(null);
        ImportModelButton.IsEnabled = false;
        try
        {
            await _session.Local.LoadAsync(path);
            // An imported projector only adds sight to the model that is loaded; the model stays the one to remember.
            if (_session.Local.IsLoaded && !LocalVisionSupport.IsMmprojFile(path))
            {
                _session.SelectLocalModel();
                _session.Settings.Set("last_model", _session.Local.ModelName);
                _session.Settings.Set("last_model_path", path);
            }
        }
        catch (Exception ex)
        {
            ShowNotice($"ERROR: {ex.Message}");
            _ = BackendLogService.LogErrorAsync("MainWindow.ModelImport", ex);
        }
        finally
        {
            ImportModelButton.IsEnabled = true;
        }
    }

    internal async Task UnloadLocalModelAsync()
    {
        string name = _session.Local.ModelName;
        _reply?.Cancel();
        await _session.Local.UnloadAsync();
        ShowStatus($"Unloaded {name}.");
    }
}
