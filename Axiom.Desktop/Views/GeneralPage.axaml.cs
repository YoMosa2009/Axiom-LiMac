using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Media;
using Axiom.Core.ComputerUse.Wayland;
using Axiom.Core.Updates;
using Malx_AI;

namespace Axiom.Desktop.Views;

/// <summary>Settings › General: profile, feedback, theme, compaction, diagnostics, updates and local data.</summary>
public sealed partial class GeneralPage : UserControl
{
    private AppSession? _session;
    private bool _filling;

    public GeneralPage() => InitializeComponent();

    public event Action? ProfileRequested;

    private MainWindow? _window;

    /// <summary>The switches for running on without a window belong to the window.</summary>
    internal void Attach(MainWindow window)
    {
        _window = window;
        BackgroundBox.IsCheckedChanged += (_, _) => Save();
        TrayBox.IsCheckedChanged += (_, _) => Save();
        window.BackgroundChanged += ShowBackground;
        ShowBackground();

        void Save()
        {
            if (!_filling)
                window.SetBackground(BackgroundBox.IsChecked == true, TrayBox.IsChecked == true);
        }
    }

    private void ShowBackground()
    {
        bool before = _filling;
        _filling = true;
        bool runs = _window!.RunsInBackground, tray = _window.KeepsInTray;
        BackgroundBox.IsChecked = runs;
        TrayBox.IsChecked = tray;
        TrayBox.IsEnabled = runs && _window.HasTray;
        BackgroundNote.Text = runs ? "Allowed. Axiom can continue active work after the window closes when tray mode is enabled."
            : "Disabled. Closing Axiom fully stops the process and all background work.";
        TrayNote.Text = !_window.HasTray ? "This desktop shows no tray icons, so closing the window exits Axiom completely."
            : !runs ? "Enable background operation first."
            : tray ? "Enabled. Closing the window hides Axiom here; use the tray icon to reopen or exit it."
            : "Disabled. Closing the window exits Axiom completely.";
        _filling = before;
    }

    internal void Attach(AppSession session, UpdateController updates)
    {
        _session = session;
        // Only Wayland asks through a dialog whose answer Axiom can keep; elsewhere the system's own settings hold it.
        if (session.Platform.ScreenAndInput is WaylandDesktop wayland)
        {
            ScreenSharingSection.IsVisible = true;
            _sharing = wayland.Permission;
            RememberSharingBox.IsCheckedChanged += (_, _) =>
            {
                if (_filling)
                    return;
                _sharing.Remember = RememberSharingBox.IsChecked == true;
                ShowSharing();
            };
            ForgetSharingButton.Click += (_, _) =>
            {
                _sharing.Forget();
                ShowSharing();
            };
        }
        NotifyBox.IsEnabled = session.Platform.Notifier.IsAvailable;
        NotifyNote.IsVisible = !NotifyBox.IsEnabled;
        NotifyBox.IsCheckedChanged += (_, _) =>
        {
            if (!_filling)
                session.Settings.Set(MainWindow.NotificationSetting, NotifyBox.IsChecked == true ? "true" : "false");
        };
        ProfileButton.Click += (_, _) => ProfileRequested?.Invoke();
        FeedbackButton.Click += (_, _) => _ = LogFailuresAsync(SendFeedbackAsync());

        ThemeBox.ItemsSource = AppTheme.Palettes.Select(palette => palette.DisplayName).ToList();
        ThemeBox.SelectionChanged += (_, _) =>
        {
            if (_filling || ThemeBox.SelectedIndex < 0)
                return;
            AppThemePalette palette = AppTheme.Palettes[ThemeBox.SelectedIndex];
            AppTheme.Apply(palette.Id);
            session.Settings.Set(AppTheme.ThemeSettingKey, palette.Id);
            ShowTheme(palette, saved: true);
        };
        CompactionBox.IsCheckedChanged += (_, _) =>
        {
            if (!_filling)
                session.Engine.CompactionEnabled = CompactionBox.IsChecked == true;
        };
        DiagnosticsBox.IsCheckedChanged += (_, _) =>
        {
            bool enabled = DiagnosticsBox.IsChecked == true;
            if (!_filling && enabled != DiagnosticsService.Enabled)
                DiagnosticsService.SetEnabled(enabled);
        };

        UpdateStatus.Text = updates.Status;
        updates.Changed += () =>
        {
            UpdateStatus.Text = updates.Status;
            CheckUpdatesButton.IsEnabled = !updates.IsChecking && !updates.IsBusy;
        };
        CheckUpdatesButton.Click += (_, _) => _ = updates.CheckAsync();
        OpenFolderButton.Click += (_, _) => _ = LogFailuresAsync(OpenFolderAsync());
        ResetButton.Click += (_, _) => _ = LogFailuresAsync(ResetAsync());
    }

    private static async Task LogFailuresAsync(Task action)
    {
        try
        {
            await action;
        }
        catch (Exception ex)
        {
            _ = BackendLogService.LogErrorAsync("GeneralPage", ex);
        }
    }

    private WaylandPermission? _sharing;

    private void ShowSharing()
    {
        if (_sharing == null)
            return;
        bool kept = _sharing.IsRemembered;
        ForgetSharingButton.IsEnabled = kept;
        SharingNote.Text = kept ? "Remembered: the next Computer Use session starts without your desktop's dialog."
            : _sharing.Remember ? "Nothing is remembered yet. The dialog comes next time; after that the desktop may skip it."
            : "Your desktop asks every time Computer Use starts.";
    }

    public void Load()
    {
        if (_session == null)
            return;
        ShowSharing();
        _filling = true;
        RememberSharingBox.IsChecked = _sharing?.Remember == true;
        UserProfileSummary profile = UserProfileStatsService.Shared.GetSummary(DateTime.Now);
        ProfileName.Text = profile.DisplayName;
        ProfileLine.Text = $"{profile.FormattedLifetimeTokens} lifetime tokens · {profile.CurrentStreakDays} day streak";
        ThemeBox.SelectedIndex = AppTheme.Palettes.ToList().FindIndex(palette => palette.Id == AppTheme.Current.Id);
        ShowTheme(AppTheme.Current, saved: false);
        CompactionBox.IsChecked = _session.Engine.CompactionEnabled;
        NotifyBox.IsChecked = NotifyBox.IsEnabled && _session.Settings.Get(MainWindow.NotificationSetting) != "false";
        DiagnosticsBox.IsChecked = DiagnosticsService.Enabled;
        ProfilePath.Text = $"Profile: {AppDataPaths.ProfileLabel}\nFolder: {AppDataPaths.Root}\nPublished packages never include this folder.";
        _filling = false;
    }

    private void ShowTheme(AppThemePalette palette, bool saved)
    {
        AccentSwatch.Background = new SolidColorBrush(Color.Parse(palette.Accent));
        BackgroundSwatch.Background = new SolidColorBrush(Color.Parse(palette.Background));
        ForegroundSwatch.Background = new SolidColorBrush(Color.Parse(palette.Text));
        ThemeStatus.Text = saved ? $"{palette.DisplayName} applied." : $"Using {palette.DisplayName}.";
    }

    private Window Owner => (Window)TopLevel.GetTopLevel(this)!;

    private async Task SendFeedbackAsync()
    {
        FeedbackButton.IsEnabled = false;
        try
        {
            await new FeedbackWindow(await BuildFeedbackContextAsync(), _session!.Platform.Links).ShowDialog(Owner);
        }
        finally
        {
            FeedbackButton.IsEnabled = true;
        }
    }

    private async Task<FeedbackContext> BuildFeedbackContextAsync()
    {
        AppSession session = _session!;
        HardwareProfile? hardware = null;
        try
        {
            hardware = await Task.Run(HardwareProfiler.Capture);
        }
        catch (Exception ex)
        {
            _ = BackendLogService.LogErrorAsync("Feedback", ex);
        }
        string mode = session.ShowsLocalSource ? "Local" : session.Cloud.IsCustomEndpointModel(session.Engine.ModelId) ? "Hybrid Local" : "Cloud";
        string errorLog = await Task.Run(() => FeedbackFacts.ReadLogTail(Path.Combine(AppDataPaths.Logs, "backend-errors.log"), FeedbackFacts.ErrorLogTailBytes));
        return new FeedbackContext(
            UpdateCheckService.GetCurrentVersionText(),
            RuntimeInformation.OSDescription + (Environment.Is64BitOperatingSystem ? " (64-bit)" : string.Empty),
            FeedbackFacts.DescribeHardware(hardware),
            $"{mode}, model: {session.ModelLabel}",
            errorLog);
    }

    private async Task OpenFolderAsync()
    {
        try
        {
            Directory.CreateDirectory(AppDataPaths.Root);
            if (_session!.Platform.Links.OpenFolder(AppDataPaths.Root))
                return;
        }
        catch (Exception ex)
        {
            _ = BackendLogService.LogErrorAsync("GeneralPage.OpenFolder", ex);
        }
        await PromptWindow.TellAsync(Owner, "Open data folder", "Could not open the data folder:\n" + AppDataPaths.Root);
    }

    private async Task ResetAsync()
    {
        AppSession session = _session!;
        if (!await PromptWindow.ConfirmAsync(Owner, "Reset all local app data",
                "This permanently deletes chats, Workplace sessions, menu/settings values, connectors, API keys, and caches " +
                "for this app profile only:\n\n" + AppDataPaths.Root +
                "\n\nIt does not modify the installed/published app files. " +
                "Other profiles (for example Axiom-Dev vs Axiom) are left alone.\n\n" +
                "Axiom will close after reset so the next launch is clean. Continue?", "Yes", "No"))
            return;

        bool keysRemoved = await session.DeleteSecretsAsync();
        if (!AppDataPaths.TryResetAllLocalData(out string? error))
        {
            await PromptWindow.TellAsync(Owner, "Reset failed",
                "Could not fully reset local data:\n" + error + "\n\nClose Axiom and delete the folder manually if needed.");
            return;
        }
        await PromptWindow.TellAsync(Owner, "Reset complete",
            "Local app data was cleared (chats, Workplace, settings/menu state, connectors, keys, caches). " +
            (keysRemoved ? string.Empty : "The keys in your system's key store could not be removed. ") +
            "Axiom will now exit — open it again for a fresh start.");
        // Not a normal shutdown: closing the window would save the chat that was just deleted.
        Environment.Exit(0);
    }
}
