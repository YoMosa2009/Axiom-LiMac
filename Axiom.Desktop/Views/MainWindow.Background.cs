using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Axiom.Core.Platform;
using Malx_AI;

namespace Axiom.Desktop.Views;

/// <summary>
/// Running on without a window, as MainWindow.Background.cs does on Windows: closing hides Axiom in the system tray (the
/// menu bar on a Mac), active work goes on, and a local model is let go once nothing needs it.
/// </summary>
public sealed partial class MainWindow
{
    private const string BackgroundSetting = "allow_background_execution", TraySetting = "keep_in_system_tray";
    internal const string NotificationSetting = "workplace_completion_notifications";

    private TrayIcon? _tray;
    private bool _exitRequested, _hidden, _trayHintShown, _lettingGo;
    private string? _releasedModel;

    internal bool RunsInBackground { get; private set; }
    internal bool KeepsInTray { get; private set; }

    /// <summary>Whether this desktop shows tray icons. Without one, a hidden window could not be brought back.</summary>
    internal bool HasTray { get; private set; }

    /// <summary>One of the three values above changed.</summary>
    internal event Action? BackgroundChanged;

    private async Task LoadBackgroundAsync()
    {
        RunsInBackground = _session.Settings.Get(BackgroundSetting) == "true";
        KeepsInTray = RunsInBackground && _session.Settings.Get(TraySetting) == "true";
        // The Dock icon of a hidden Axiom, and "open Axiom" while it runs.
        if (Application.Current?.TryGetFeature<IActivatableLifetime>() is { } lifetime)
            lifetime.Activated += (_, e) => { if (e.Kind == ActivationKind.Reopen) BringBack(); };
        SecondCopy.Watch(AppDataPaths.Root, () => Dispatcher.UIThread.Post(BringBack));
        HasTray = await Task.Run(TrayHost.IsThere);
        ShowTray();
        BackgroundChanged?.Invoke();
    }

    internal void SetBackground(bool runs, bool tray)
    {
        RunsInBackground = runs;
        KeepsInTray = runs && tray;
        _session.Settings.Set(BackgroundSetting, runs ? "true" : "false");
        _session.Settings.Set(TraySetting, KeepsInTray ? "true" : "false");
        ShowTray();
        BackgroundChanged?.Invoke();
    }

    private void ShowTray()
    {
        bool wanted = KeepsInTray && HasTray;
        if (wanted == (_tray != null))
            return;
        // Avalonia only puts an icon on screen once it is in the application's list.
        TrayIcons? icons = TrayIcon.GetIcons(Application.Current!);
        if (icons == null)
            TrayIcon.SetIcons(Application.Current!, icons = []);
        if (!wanted)
        {
            icons.Remove(_tray!);
            _tray!.Dispose();
            _tray = null;
            return;
        }
        var open = new NativeMenuItem("Open Axiom");
        open.Click += (_, _) => BringBack();
        var exit = new NativeMenuItem("Exit Axiom");
        exit.Click += (_, _) => ExitCompletely();
        _tray = new TrayIcon
        {
            Icon = TrayPicture(),
            ToolTipText = "Axiom", Menu = new NativeMenu { open, new NativeMenuItemSeparator(), exit }
        };
        MacOSProperties.SetIsTemplateIcon(_tray, true); // The menu bar draws the black star in its own colour.
        _tray.Clicked += (_, _) => BringBack();
        icons.Add(_tray);
    }

    /// <summary>The plain star is black and could not be seen on Linux's dark panels; the app's icon has its own background.</summary>
    private static WindowIcon TrayPicture()
    {
        using Stream file = AssetLoader.Open(new Uri($"avares://Axiom/Assets/{(OperatingSystem.IsMacOS() ? "AxiomLogo" : "AxiomAppIcon")}.png"));
        using Bitmap small = Bitmap.DecodeToWidth(file, 64); // Linux sends every pixel over the message bus.
        return new WindowIcon(small);
    }

    /// <summary>At the start only: a window that comes back from the tray opens again.</summary>
    internal void OnceOpened(Action start)
    {
        Opened += First;
        void First(object? sender, EventArgs e)
        {
            Opened -= First;
            start();
        }
    }

    private void ExitCompletely()
    {
        _exitRequested = true;
        Close();
    }

    /// <summary>Closing the window: true when Axiom stays, hidden.</summary>
    private bool HidesInstead(WindowCloseReason reason)
    {
        if (_exitRequested || _tray == null || reason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown)
            return false;
        _ = HideInTrayAsync();
        return true;
    }

    /// <summary>Hides the window only while its icon really is in the tray: the icon is the way back.</summary>
    internal async Task<bool> HideIfInTrayAsync()
    {
        if (_tray == null || !await Task.Run(() => TrayHost.HasIconOf(Environment.ProcessId)))
            return false;
        HideWindow();
        return true;
    }

    private async Task HideInTrayAsync()
    {
        // The desktop may never have taken the icon, or its tray may have gone since. Then this is a desktop without one.
        if (!await HideIfInTrayAsync())
        {
            ExitCompletely();
            return;
        }
        if (!_trayHintShown)
        {
            _trayHintShown = true;
            Notify("Axiom is still running", "Click the tray icon to reopen Axiom, or choose Exit Axiom to stop it completely.");
        }
    }

    private void HideWindow()
    {
        _hidden = true;
        Hide();
        _ = LetModelGoAsync();
    }

    /// <summary>Active work is never interrupted. Once it is done, a local model gives its memory back until the window returns.</summary>
    private async Task LetModelGoAsync()
    {
        if (_lettingGo)
            return;
        _lettingGo = true;
        try
        {
            while (_hidden && (_reply != null || _workplace?.Workspace.IsRunning == true || _workplace?.Workspace.Goal?.Status == WorkplaceGoalStatus.Active || _session.Local.IsLoading))
                await Task.Delay(1000);
            if (!_hidden || !_session.Local.IsLoaded)
                return;
            _releasedModel = _session.Local.ModelPath;
            await _session.Local.UnloadAsync();
        }
        catch (Exception ex)
        {
            _ = BackendLogService.LogErrorAsync("Background.LetModelGo", ex);
        }
        finally
        {
            _lettingGo = false;
        }
        if (!_hidden)
            await LoadReleasedModelAsync();
    }

    private async Task LoadReleasedModelAsync()
    {
        if (_releasedModel is not { } path || _lettingGo)
            return;
        _releasedModel = null;
        try
        {
            if (!_session.Local.IsLoaded && File.Exists(path))
                await _session.Local.LoadAsync(path);
        }
        catch (Exception ex)
        {
            ShowStatus("The local model could not be loaded again: " + ex.Message);
            _ = BackendLogService.LogErrorAsync("Background.LoadModel", ex);
        }
    }

    /// <summary>From the tray, the Dock, a notification, or a second start of Axiom.</summary>
    internal void BringBack()
    {
        if (_exitRequested || _closed)
            return;
        _hidden = false;
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        _ = LoadReleasedModelAsync();
    }

    /// <summary>Only while the user looks elsewhere. A click on it, where the desktop reports one, brings Axiom back.</summary>
    private void Notify(string title, string text)
    {
        if (IsActive && !_hidden)
            return;
        _ = Task.Run(() => _session.Platform.Notifier.Notify(title, text, () => Dispatcher.UIThread.Post(BringBack)));
    }
}
