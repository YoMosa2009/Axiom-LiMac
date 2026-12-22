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
            desktop.MainWindow = new MainWindow(new AppSession(platform, settings));
#if DEV_SCRIPT
            DevScript.Start((MainWindow)desktop.MainWindow, desktop);
#endif
        }
        base.OnFrameworkInitializationCompleted();
    }

    private sealed class AvaloniaUiThread : IUiThread
    {
        public bool CheckAccess() => Dispatcher.UIThread.CheckAccess();
        public void Invoke(Action action) => Dispatcher.UIThread.Invoke(action);
        public IDisposable StartTimer(TimeSpan interval, Action tick) => DispatcherTimer.Run(() => { tick(); return true; }, interval);
    }
}
