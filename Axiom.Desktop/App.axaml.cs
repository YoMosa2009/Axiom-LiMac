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
            var settings = new SettingsStore(AppDataPaths.DatabaseFile, platform.Secrets);
            ThemeResources.Attach(this);
            AppTheme.Apply(settings.Get(AppTheme.ThemeSettingKey));
            GenerationTelemetry.OnTokensCommitted = tokens => UserProfileStatsService.Shared.RecordTokens(tokens);
            StartDiagnostics(settings, desktop);
            var session = new AppSession(platform, settings);
            // A connector sign-in may still be on its way into the key store.
            desktop.Exit += (_, _) => session.ConnectorStore.Pending.Wait(TimeSpan.FromSeconds(15));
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
        desktop.Exit += (_, _) => DiagnosticsService.SaveOnExit();
    }

    private sealed class AvaloniaUiThread : IUiThread
    {
        public bool CheckAccess() => Dispatcher.UIThread.CheckAccess();
        public void Invoke(Action action) => Dispatcher.UIThread.Invoke(action);
        public IDisposable StartTimer(TimeSpan interval, Action tick) => DispatcherTimer.Run(() => { tick(); return true; }, interval);
    }
}
