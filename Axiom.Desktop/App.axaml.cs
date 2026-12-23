using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Axiom.Core;
using Axiom.Core.Platform;
using Axiom.Desktop.Views;
using Malx_AI;

namespace Axiom.Desktop;

public sealed class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        UiThread.Register(new AvaloniaUiThread());
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Before any other LLamaSharp type: the choice of native library cannot change later.
            Axiom.Core.Local.LocalModelHost.Initialize();
            PlatformServices platform = PlatformServices.CreateForThisSystem();
            // The agent may run commands, as in the Windows app: inside the project folder's sandbox, with the user's
            // approval settings. Where the sandbox cannot start, each command is refused with the reason.
            Malx_AI.Agent.AgentShellHost.PosixCommandsEnabled = !OperatingSystem.IsWindows();
            var settings = new SettingsStore(AppDataPaths.DatabaseFile, platform.Secrets);
            ThemeResources.Attach(this);
            AppTheme.Apply(settings.Get(AppTheme.ThemeSettingKey));
            GenerationTelemetry.OnTokensCommitted = tokens => UserProfileStatsService.Shared.RecordTokens(tokens);
            StartDiagnostics(settings, desktop);
            var session = new AppSession(platform, settings);
            // A connector sign-in may still be on its way into the key store.
            desktop.Exit += (_, _) => session.ConnectorStore.Pending.Wait(TimeSpan.FromSeconds(15));
            desktop.Exit += (_, _) => session.CloseBrowser();
            _ = Axiom.Core.ComputerUse.X11.AccessibilitySwitch.AtStart(AppDataPaths.Root);
            desktop.Exit += (_, _) => Axiom.Core.ComputerUse.X11.AccessibilitySwitch.AtExit();
            desktop.MainWindow = new MainWindow(session);
#if DEV_SCRIPT
            DevScript.Start((MainWindow)desktop.MainWindow, desktop);
#endif
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Anonymous error reports and usage counts. A build without a gateway address sends nothing.</summary>
    private static void StartDiagnostics(SettingsStore settings, IClassicDesktopStyleApplicationLifetime desktop)
    {
        DiagnosticsService.Settings = settings;
        DiagnosticsService.Start("start");
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is not Exception ex)
                return;
            DiagnosticsService.RecordCrash("App.CurrentDomainUnhandledException", ex);
            _ = BackendLogService.LogErrorAsync("App.CurrentDomainUnhandledException", ex);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            _ = BackendLogService.LogErrorAsync("App.UnobservedTaskException", e.Exception);
            e.SetObserved();
        };
        bool telling = false;
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            // A mistake in one click must not take the chats down with it.
            e.Handled = true;
            DiagnosticsService.RecordCrash("App.DispatcherUnhandledException", e.Exception);
            _ = BackendLogService.LogErrorAsync("App.DispatcherUnhandledException", e.Exception);
            if (telling || desktop.MainWindow is not MainWindow { IsVisible: true } window)
                return;
            telling = true;
            _ = TellAsync(window, e.Exception);
        };
        desktop.Exit += (_, _) => DiagnosticsService.SaveOnExit();

        async Task TellAsync(MainWindow window, Exception ex)
        {
            try
            {
                await PromptWindow.TellAsync(window, "Axiom — Error", "Axiom hit an unexpected error. The app will keep running."
                    + $"\n\nDetails: {ex.Message}\n\nA full technical report was saved to:\n{Path.Combine(AppDataPaths.Logs, "backend-errors.log")}"
                    + "\n\nIf this keeps happening, please attach that file to a GitHub issue.");
            }
            catch (Exception second)
            {
                _ = BackendLogService.LogErrorAsync("App.ErrorDialog", second);
            }
            finally
            {
                telling = false;
            }
        }
    }

    private sealed class AvaloniaUiThread : IUiThread
    {
        public bool CheckAccess() => Dispatcher.UIThread.CheckAccess();
        public void Invoke(Action action) => Dispatcher.UIThread.Invoke(action);
        public IDisposable StartTimer(TimeSpan interval, Action tick) => DispatcherTimer.Run(() => { tick(); return true; }, interval);
    }
}
