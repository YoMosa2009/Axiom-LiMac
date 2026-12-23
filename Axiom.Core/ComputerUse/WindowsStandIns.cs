using Axiom.Core.ComputerUse;

// The session controller of the Windows app is compiled here unchanged. These types have the names and members it
// uses and forward to the desktop and the views of the session that is running.

namespace System.Windows
{
    internal class Window
    {
        public virtual bool IsVisible => false;
        public virtual void Show() { }
        public virtual void Hide() { }
        public virtual nint Handle => 0;
    }
}

namespace Axiom.Core.ComputerUse
{
    /// <summary>What the one running session works with. There is only one mouse, so there is only one session.</summary>
    internal sealed class ComputerUseHost(IDesktop desktop, IComputerUseViews views, ICaptureEncoder encoder)
    {
        private static ComputerUseHost? _current;

        public static ComputerUseHost Current => _current ?? throw new InvalidOperationException("No Computer Use session is running.");

        public IDesktop Desktop { get; } = desktop;
        public IComputerUseViews Views { get; } = views;
        public DesktopInput Input { get; } = new(desktop);
        public DesktopCamera Camera { get; } = new(desktop, encoder);
        public IComputerUseGlow? Glow { get; set; }
        /// <summary>The controls that were read last, for a click by name. <see cref="ControlCatalog.NamedAt"/> - i is control i.</summary>
        public (DesktopWindow Window, List<ScreenControl> Controls)? Named { get; set; }

        /// <summary>Null when another session is running.</summary>
        public IDisposable? Begin()
            => Interlocked.CompareExchange(ref _current, this, null) == null ? new End() : null;

        private sealed class End : IDisposable
        {
            public void Dispose() => _current = null;
        }

        /// <summary>Takes Axiom's windows off the screen for a picture and puts back what was visible.</summary>
        public T WithoutOwnWindows<T>(System.Windows.Window[] windows, Func<T> take)
        {
            System.Windows.Window[] visible = windows.Where(window => window is { IsVisible: true }).ToArray();
            try
            {
                foreach (System.Windows.Window window in visible)
                {
                    window.Hide();
                    Desktop.Hide(window.Handle);
                }
                Glow?.HideForCapture();
                if (visible.Length > 0)
                    Thread.Sleep(140); // The keyboard returns to the window below.
                return take();
            }
            finally
            {
                Glow?.ShowAfterCapture();
                foreach (System.Windows.Window window in visible)
                    window.Show();
            }
        }
    }
}

namespace Malx_AI.ComputerUse
{
    using Host = Axiom.Core.ComputerUse.ComputerUseHost;

    internal static class ComputerUseNativeInput
    {
        public static (int X, int Y) GetCursor() => Host.Current.Desktop.Cursor();
        public static bool ActivateWindow(IntPtr window) => Host.Current.Input.Activate(window);
        public static void LeftClickAt(int x, int y)
        {
            int index = ControlCatalog.NamedAt - y;
            if (index >= 0 && Host.Current.Named is { } named && index < named.Controls.Count)
                Host.Current.Input.Press(named.Window, named.Controls[index]);
            else
                Host.Current.Input.Click(x, y);
        }
        public static void DoubleClickAt(int x, int y) => Host.Current.Input.Click(x, y, MouseButton.Left, 2);
        public static void RightClickAt(int x, int y) => Host.Current.Input.Click(x, y, MouseButton.Right);
        public static Task<bool> DragPathAsync(IReadOnlyList<(int X, int Y)> points, Action<int, int>? onStep, CancellationToken token)
            => Host.Current.Input.DragAsync(points, onStep, token);
        public static Task SmoothMoveAsync(int fromX, int fromY, int toX, int toY, Action<int, int>? onStep, CancellationToken token)
            => toY <= ControlCatalog.NamedAt ? Task.CompletedTask // A control pressed by name is nowhere on the screen.
                : Host.Current.Input.SmoothMoveAsync(fromX, fromY, toX, toY, onStep, token);
        public static void Scroll(int dx, int dy) => Host.Current.Input.Scroll(dx, dy);
        public static void Zoom(int steps) => Host.Current.Input.Zoom(steps);
        public static void PressCombo(string keys) => Host.Current.Input.Press(keys);
        public static Task TypeTextAsync(string text, CancellationToken token) => Host.Current.Input.TypeAsync(text, token);
        public static Task OpenAppAsync(string name, CancellationToken token) => Host.Current.Input.OpenAsync(name, token);
    }

    internal static class ComputerUseScreenCapture
    {
        public static ComputerUseCapture CaptureDesktopForApplication(int detailLevel, string application, params System.Windows.Window[] hide)
            => Host.Current.WithoutOwnWindows(hide, () => Host.Current.Camera.Capture(detailLevel, application));

        /// <summary>Used to see whether the screen still changes, so only the picture is taken.</summary>
        public static ComputerUseCapture CaptureDesktop(int detailLevel, params System.Windows.Window[] hide)
            => Host.Current.WithoutOwnWindows(hide, () => Host.Current.Camera.Capture(detailLevel, "", details: false));

        public static int[]? CaptureRegionArgb(int x, int y, int width, int height)
            => Host.Current.WithoutOwnWindows([], () => Host.Current.Camera.Region(x, y, width, height));
    }

    internal static class ComputerUseUiCatalog
    {
        public static IReadOnlyList<ComputerUseUiTarget> Capture(IntPtr window, int x, int y, int width, int height)
        {
            var desktop = Host.Current.Desktop;
            Host.Current.Named = null;
            if (desktop.Windows().FirstOrDefault(w => w.Id == window) is not { } target)
                return [];
            if (desktop.PressesByName)
            {
                var controls = new List<ScreenControl>();
                Host.Current.Named = (target, controls);
                return ControlCatalog.NamedTargets(desktop.Controls(target), controls);
            }
            return ControlCatalog.Targets(desktop.Controls(target), new Area(x, y, width, height));
        }
    }

    internal sealed class ComputerUseSessionWindow : System.Windows.Window
    {
        private readonly IComputerUsePanel _panel = Host.Current.Views.CreatePanel();

        public ComputerUseSessionWindow()
        {
            AskModeRadio = new Choice(() => _panel.Mode = ComputerUseMode.Ask);
            AutopilotModeRadio = new Choice(() => _panel.Mode = ComputerUseMode.Autopilot);
        }

        internal sealed class Choice(Action choose)
        {
            public bool IsChecked { set { if (value) choose(); } }
        }

        public Choice AskModeRadio { get; }
        public Choice AutopilotModeRadio { get; }
        public event Action<ComputerUseMode>? ModeChanged { add => _panel.ModeChanged += value; remove => _panel.ModeChanged -= value; }
        public event Action<string>? UserMessageSubmitted { add => _panel.UserMessageSubmitted += value; remove => _panel.UserMessageSubmitted -= value; }
        public event Action? StopRequested { add => _panel.StopRequested += value; remove => _panel.StopRequested -= value; }
        public override bool IsVisible => _panel.IsVisible;
        public override nint Handle => _panel.Handle;
        public override void Show() => _panel.Show();
        public override void Hide() => _panel.Hide();
        public void Close() => _panel.Close();
        public bool VoiceMode => _panel.VoiceMode;
        public void Say(string text) => _panel.Say(text);
        public void SetStatus(string status) => _panel.SetStatus(status);
        public void AppendUserMessage(string text) => _panel.AppendUserMessage(text);
        public void AppendLog(string line) => _panel.AppendLog(line);
        public void BeginWait(string label) => _panel.BeginWait(label);
        public void EndWait() => _panel.EndWait();
        public void AppendThought(string text) => _panel.AppendThought(text);
        public void AppendReply(string text) => _panel.AppendReply(text);
        public void AppendAction(string label, string detail) => _panel.AppendAction(label, detail);
        public Task<bool> RequestPermissionAsync(string explanation) => _panel.RequestPermissionAsync(explanation);
        public Task<bool> RequestRecoveryAsync(string reason, CancellationToken token) => _panel.RequestRecoveryAsync(reason, token);
        public void ClearPermission() => _panel.ClearPermission();
    }

    internal sealed class ComputerUsePointerWindow : System.Windows.Window
    {
        private readonly IComputerUsePointer _pointer = Host.Current.Views.CreatePointer();

        public System.Windows.Threading.Dispatcher Dispatcher { get; } = new();
        public override bool IsVisible => _pointer.IsVisible;
        public override nint Handle => _pointer.Handle;
        public override void Show() => _pointer.Show();
        public override void Hide() => _pointer.Hide();
        public void Close() => _pointer.Close();
        public void PlaceAtScreen(int x, int y) => _pointer.PlaceAt(x, y);
    }

    internal sealed class ComputerUseScreenGlowWindow
    {
        private readonly IComputerUseGlow _glow;

        private ComputerUseScreenGlowWindow(IComputerUseGlow glow) => _glow = glow;

        public static ComputerUseScreenGlowWindow? TryShow()
        {
            Host.Current.Glow = Host.Current.Views.CreateGlow();
            return Host.Current.Glow is { } glow ? new ComputerUseScreenGlowWindow(glow) : null;
        }

        public void CoverScreen(int x, int y, int width, int height) => _glow.Cover(x, y, width, height);
        public void Close() => _glow.Close();
    }
}
