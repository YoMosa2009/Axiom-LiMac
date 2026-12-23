using Axiom.Core.ComputerUse.X11;
using Axiom.Core.Platform;
using Malx_AI;
using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;

namespace Axiom.Core.ComputerUse.Wayland;

/// <summary>
/// A Wayland desktop through its portals: RemoteDesktop for input, ScreenCast over PipeWire for pictures, both in one
/// session that the user accepts in the desktop's own dialog and can end there at any time. Nothing is read or sent
/// without such a session. Windows come from KWin or AT-SPI; what cannot be told is refused.
///
/// The Screenshot portal is deliberately not used: after one question the desktop remembers the answer for every
/// unsandboxed program, outside any session, with no sign on screen and no way to take it back from Axiom.
/// </summary>
public sealed class WaylandDesktop : IDesktop
{
    private const int LeftButton = 0x110, RightButton = 0x111; // linux/input-event-codes.h
    private const string AppId = "work.axiominference.axiom";

    private sealed class Screen(PortalStream stream, IFrameSource frames)
    {
        public PortalStream Stream { get; } = stream;
        public IFrameSource Frames { get; } = frames;
        public long Stale = -1;

        public Area Area
        {
            get
            {
                (int x, int y) = Stream.Position ?? (0, 0);
                if (Stream.Size is { } size)
                    return new Area(x, y, size.Width, size.Height);
                Picture? frame = Frames.Latest();
                return new Area(x, y, frame?.Width ?? 0, frame?.Height ?? 0);
            }
        }
    }

    private sealed class Live
    {
        public required PortalSession Portal { get; init; }
        public required IWaylandWindows Windows { get; init; }
        public required AtSpi AtSpi { get; init; }
        public required DBusConnection Bus { get; init; }
        public List<Screen> Screens { get; } = [];
        public CancellationTokenSource Lost { get; } = new();
        public (int X, int Y)? Cursor;
        public volatile bool Ended;
    }

    private readonly string? _address;
    private readonly string _folder;
    private readonly string _desktop;
    private readonly Func<SafeFileHandle, uint, IFrameSource> _frames;
    private Live? _live;
    private CancellationToken _lost;
    private string? _lostReason;

    public WaylandPermission Permission { get; }

    /// <summary>GNOME's keyboard layout, which limits what can be typed there; unset on other desktops.</summary>
    internal Func<GnomeKeymap?>? Keymap { get; set; }

    private (GnomeKeymap? Map, int? Layout, long At)? _keymapRead;

    /// <summary>For tests: the process behind a name on the accessibility bus.</summary>
    internal Func<string, int>? ProcessOf { get; init; }

    internal TimeSpan FirstFrame { get; init; } = TimeSpan.FromSeconds(8);

    internal WaylandDesktop(string? address, string folder, string desktop, ISecretStore secrets, Func<SafeFileHandle, uint, IFrameSource> frames)
    {
        (_address, _desktop, _frames) = (address, desktop, frames);
        (Permission, _folder) = (new WaylandPermission(folder, secrets), folder);
    }

    internal static IDesktop Open(ISecretStore secrets)
        => new WaylandDesktop(DBusAddress.Session, AppDataPaths.Root, Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "", secrets,
            static (remote, node) => new PipeWireStream(remote, node))
        {
            Keymap = (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "").Contains("GNOME", StringComparison.OrdinalIgnoreCase) ? GnomeKeymap.Read : null,
        };

    public bool IsAvailable => _address != null;
    public string Status => _address != null
        ? "@ComputerUse works on this Wayland desktop after you allow screen sharing and remote control in its dialog."
        : "@ComputerUse on Wayland needs the desktop's D-Bus session, and there is none.";
    public bool IsMac => false;
    public bool GrabsWindows => false;
    public CancellationToken Lost => _lost;
    public string? LostReason => _lostReason;
    /// <summary>Which of the signs that a session is over it was; for the log and the tests.</summary>
    internal string? LostBecause { get; private set; }

    public string? Prepare() => _live is { Ended: false }
        ? null
        : "On Wayland, Axiom looks at other programs only during an @ComputerUse session that you allowed in the desktop's dialog.";

    // ── The session ────────────────────────────────────────────────────

    // Off the caller's thread: a D-Bus connection opened on the UI thread would hand its replies to that thread, which
    // waits for them when it sends input.
    public Task<string?> PrepareAsync(CancellationToken token) => Task.Run(async () =>
    {
        string? why = await StartAsync(token).ConfigureAwait(false);
        await Task.Yield(); // Never back to the caller on a thread that reads D-Bus.
        return why;
    }, token);

    private async Task<string?> StartAsync(CancellationToken token)
    {
        Finish();
        (_lost, _lostReason, LostBecause, _keymapRead) = (CancellationToken.None, null, null, null);
        if (_address == null)
            return Status;

        PortalSession? portal = null;
        AtSpi? atSpi = null;
        DBusConnection? bus = null;
        Live? live = null;
        try
        {
            portal = await PortalSession.ConnectAsync(_address, DesktopFileExists() ? AppId : null);
            if (portal == null)
                return Missing("No desktop portal service (xdg-desktop-portal) is running.");
            PortalSupport support = await portal.ProbeAsync();
            var missing = new List<string>();
            if (support.RemoteDesktop == 0 || (support.Devices & (PortalSession.Keyboard | PortalSession.Pointer)) == 0)
                missing.Add("remote control of keyboard and pointer (the RemoteDesktop portal)");
            if (support.ScreenCast == 0 || (support.Sources & 1) == 0)
                missing.Add("screen sharing (the ScreenCast portal)");
            if (missing.Count > 0)
                return Missing($"Your desktop does not offer {string.Join(" or ", missing)}.");

            // Everything that could make the session useless is found out before the user is asked for it.
            bus = new DBusConnection(_address);
            await bus.ConnectAsync().AsTask().WaitAsync(DBusCalls.Limit, token);
            atSpi = new AtSpi(_address) { ProcessOf = ProcessOf };
            AtSpi accessibility = atSpi;
            if (await Task.Run(accessibility.TopLevels, token) == null)
                return "@ComputerUse on Wayland finds windows through the accessibility service (AT-SPI, package at-spi2-core), and it did not answer.";
            DBusConnection lockBus = bus;
            bool Locked() => Task.Run(() => ScreenLock.IsLockedAsync(lockBus)).GetAwaiter().GetResult();
            IWaylandWindows windows = (IWaylandWindows?)await KWinWindows.OpenAsync(bus, atSpi, Locked, _folder) ?? new AtSpiWindows(atSpi, Locked, () => Task.Run(() => OverviewOpenAsync(lockBus)).GetAwaiter().GetResult(),
                () => Task.Run(() => FocusRaisesAsync(lockBus)).GetAwaiter().GetResult());
            if ((support.Devices & PortalSession.Keyboard) == 0 && !windows.Positions)
            {
                windows.Dispose();
                return Missing("Your desktop offers no remote control of the keyboard, and does not say where windows are, so clicks cannot be checked either.");
            }

            string? restore = Permission.Take();
            await portal.StartAsync(support, Permission.Remember, restore, token);
            live = new Live { Portal = portal, Windows = windows, AtSpi = atSpi, Bus = bus };
            (portal, atSpi, bus) = (null, null, null);

            if ((live.Portal.Devices & PortalSession.Keyboard) == 0 && ((live.Portal.Devices & PortalSession.Pointer) == 0 || !windows.Positions))
                return NotAllowed(_desktop);
            // Only a permission that can be used is remembered: a kept one skips the dialog that would let the user put it right.
            Permission.Keep(live.Portal.RestoreToken);

            Live started = live;
            started.Portal.Closed += () => Ended(started);
            if (!started.Portal.Open)
                return "The desktop ended the sharing before it began.";
            foreach (PortalStream stream in started.Portal.Streams)
                started.Screens.Add(new Screen(stream, _frames(await started.Portal.OpenPipeWireAsync(), stream.Node)));
            var until = DateTime.UtcNow + FirstFrame;
            while (started.Screens.Any(screen => screen.Frames.Count == 0))
            {
                if (started.Ended || !started.Portal.Open)
                    return "The desktop ended the sharing before a picture arrived.";
                if (DateTime.UtcNow > until)
                    return "The screen was shared, but no picture arrived through PipeWire, so @ComputerUse cannot see it.";
                await Task.Delay(50, token);
            }
            _lost = started.Lost.Token;
            _live = started;
            live = null;
            return null;
        }
        catch (PortalException ex)
        {
            return ex.Message;
        }
        catch (DllNotFoundException)
        {
            return "@ComputerUse on Wayland needs PipeWire (libpipewire-0.3), which was not found.";
        }
        catch (Exception ex) when (ex is DBusExceptionBase or TimeoutException or IOException or InvalidOperationException or EntryPointNotFoundException)
        {
            return "The screen sharing could not be started: " + ex.Message;
        }
        finally
        {
            if (live != null)
                Close(live);
            if (portal != null)
                await portal.DisposeAsync();
            atSpi?.Dispose();
            bus?.Dispose();
        }
    }

    internal static string NotAllowed(string desktop)
        => "Remote control was not allowed in the dialog, so the session was closed and nothing was sent."
            + (desktop.Contains("GNOME", StringComparison.OrdinalIgnoreCase) ? " In GNOME's dialog, switch on \"Allow Remote Interaction\" before pressing Share." : "");

    private static async Task<bool?> OverviewOpenAsync(DBusConnection bus)
    {
        try
        {
            return await DBusCalls.PropertyAsync(bus, "org.gnome.Shell", "/org/gnome/Shell", "org.gnome.Shell", "OverviewActive").ConfigureAwait(false)
                is { Type: VariantValueType.Bool } value ? value.GetBool() : null;
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    private static async Task CloseOverviewAsync(DBusConnection bus)
    {
        if (await OverviewOpenAsync(bus).ConfigureAwait(false) != true)
            return;
        try
        {
            await DBusCalls.CallAsync(bus, "org.gnome.Shell", "/org/gnome/Shell", "org.freedesktop.DBus.Properties", "Set", "ssv",
                (ref MessageWriter w) => { w.WriteString("org.gnome.Shell"); w.WriteString("OverviewActive"); w.WriteVariantBool(false); }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DBusExceptionBase or TimeoutException) { return; }
        for (int i = 0; i < 20 && await OverviewOpenAsync(bus).ConfigureAwait(false) == true; i++)
            await Task.Delay(100).ConfigureAwait(false);
        await Task.Delay(300).ConfigureAwait(false); // The windows glide back to their places.
    }

    // With the settings GNOME comes with, the window that gets the keyboard is also the top one. "Focus follows the mouse"
    // breaks that. Unknown counts as broken.
    private static async Task<bool> FocusRaisesAsync(DBusConnection bus)
    {
        try
        {
            VariantValue value = await DBusCalls.CallAsync(bus, "org.freedesktop.portal.Desktop", "/org/freedesktop/portal/desktop",
                "org.freedesktop.portal.Settings", "ReadOne", "ss",
                (ref MessageWriter w) => { w.WriteString("org.gnome.desktop.wm.preferences"); w.WriteString("focus-mode"); },
                static (Message m, object? _) => m.GetBodyReader().ReadVariantValue()).ConfigureAwait(false);
            return value.Type == VariantValueType.String && value.GetString() == "click";
        }
        catch (Exception ex) when (ex is DBusExceptionBase or TimeoutException)
        {
            return false;
        }
    }

    private string Missing(string what)
    {
        string name = _desktop.Length > 0 ? _desktop : "this desktop";
        string lower = _desktop.ToLowerInvariant();
        string hint = lower.Contains("gnome") ? "GNOME provides both through xdg-desktop-portal-gnome; install it and log in again."
            : lower.Contains("kde") ? "KDE Plasma provides both through xdg-desktop-portal-kde; install it and log in again."
            : lower.Contains("hyprland") ? "Hyprland's portal (xdg-desktop-portal-hyprland) shares the screen but has no remote control yet."
            : lower.Contains("sway") || lower.Contains("wlroots") || lower.Contains("river") || lower.Contains("wayfire")
                ? "Sway and other wlroots compositors use xdg-desktop-portal-wlr, whose releases share the screen but offer no remote control."
                : "GNOME and KDE Plasma offer what is needed.";
        return $"@ComputerUse cannot work on {name} here. {what} {hint} An X11 (Xorg) session also works.";
    }

    private static bool DesktopFileExists()
    {
        string home = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } set ? set
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        return new[] { home, "/usr/local/share", "/usr/share" }.Any(folder => File.Exists(Path.Combine(folder, "applications", AppId + ".desktop")));
    }

    private void Ended(Live live)
    {
        lock (live)
        {
            if (live.Ended)
                return;
            live.Ended = true;
        }
        _lostReason = "Screen sharing was ended on the desktop, so Computer Use stopped";
        LostBecause = live.Portal.EndedBecause;
        _ = BackendLogService.LogEventAsync("Workplace", "Computer Use: the sharing ended: " + LostBecause);
        // Not on this thread: it reads D-Bus, and what listens may call over D-Bus and wait.
        _ = Task.Run(() =>
        {
            try { live.Lost.Cancel(); }
            catch (ObjectDisposedException) { }
        });
    }

    private static void Close(Live live)
    {
        lock (live)
            live.Ended = true;
        foreach (Screen screen in live.Screens)
            screen.Frames.Dispose();
        live.Windows.Dispose();
        live.AtSpi.Dispose();
        Task.Run(async () => await live.Portal.DisposeAsync()).Wait(TimeSpan.FromSeconds(5));
        live.Bus.Dispose();
    }

    public void Finish()
    {
        if (Interlocked.Exchange(ref _live, null) is { } live)
            Close(live);
    }

    private Live? Current => _live is { Ended: false } live && live.Portal.Open ? live : null;

    // ── Windows ────────────────────────────────────────────────────────

    public IReadOnlyList<DesktopWindow> Windows() => Current?.Windows.Windows() ?? [];
    public DesktopWindow? FrontWindow() => Current?.Windows.Front();
    public DesktopWindow? WindowAt(int x, int y) => Current?.Windows.At(x, y);
    public string? RefusalAt(int x, int y) => Current?.Windows.WhyNotAt(x, y);
    public bool Activate(DesktopWindow window) => Current?.Windows.Activate(window) == true;
    public IReadOnlyList<ScreenControl> Controls(DesktopWindow window) => Current?.Windows.Controls(window) ?? [];
    public FocusKind Focus(DesktopWindow window) => Current?.AtSpi.Focus(window) ?? FocusKind.Unknown;
    public bool Invoke(ScreenControl control) => Current?.AtSpi.Invoke(control) == true;
    public bool SetValue(ScreenControl control, string value) => Current?.AtSpi.SetValue(control, value) == true;
    public bool FocusOn(ScreenControl control) => Current?.AtSpi.FocusOn(control) == true;
    public bool PressesByName => Current is { Windows.Positions: false };
    public string? PressByName(ScreenControl control)
    {
        if (Current is not { } live)
            return _lostReason ?? "The screen sharing is not running, so nothing was sent.";
        // This does not pass through the portal, but what the user did not allow there stays forbidden.
        return (live.Portal.Devices & PortalSession.Pointer) == 0
            ? "The pointer was not allowed in the desktop's dialog, so nothing is pressed. Use the keyboard."
            : live.AtSpi.Press(control);
    }

    public IReadOnlyList<InstalledApp> Apps() => DesktopEntries.Read(DesktopEntries.Folders());
    public bool Launch(InstalledApp app) => DesktopEntries.Launch(app);

    public Area MonitorOf(DesktopWindow? window)
    {
        if (Current is not { } live || live.Screens.Count == 0)
            return default;
        List<Area> areas = live.Screens.Select(screen => screen.Area).ToList();
        if (window is { Bounds: { Width: > 0 } b })
        {
            foreach (Area area in areas.Where(area => area.Contains(b.X + b.Width / 2, b.Y + b.Height / 2)))
                return area;
        }
        // Where the window is not known, everything that was shared.
        int left = areas.Min(a => a.X), top = areas.Min(a => a.Y);
        return new Area(left, top, areas.Max(a => a.X + a.Width) - left, areas.Max(a => a.Y + a.Height) - top);
    }

    // ── Pictures ───────────────────────────────────────────────────────

    public Picture? Grab(Area area)
    {
        if (Current is not { } live || area.Width <= 0 || area.Height <= 0 || (long)area.Width * area.Height > 40_000_000)
            return null;
        var pixels = new byte[area.Width * area.Height * 4];
        bool any = false;
        foreach (Screen screen in live.Screens)
        {
            // After a window was hidden, the picture from before it is not good enough. Nothing may change, so not forever.
            for (var until = DateTime.UtcNow.AddMilliseconds(400); screen.Frames.Count <= screen.Stale && DateTime.UtcNow < until;)
                Thread.Sleep(15);
            screen.Stale = -1;
            Area at = screen.Area;
            if (!at.Overlaps(area) || screen.Frames.Latest() is not { } frame || at.Width <= 0 || at.Height <= 0)
                continue;
            Paste(frame, at, pixels, area);
            any = true;
        }
        return any && Current == live ? new Picture(area.Width, area.Height, pixels) : null;
    }

    /// <summary>A frame in the screen's own pixels, into an area in the compositor's logical units (scaled screens differ).</summary>
    internal static void Paste(Picture frame, Area at, byte[] target, Area area)
    {
        int left = Math.Max(at.X, area.X), right = Math.Min(at.X + at.Width, area.X + area.Width);
        for (int y = Math.Max(at.Y, area.Y); y < Math.Min(at.Y + at.Height, area.Y + area.Height); y++)
        {
            int row = (int)((long)(y - at.Y) * frame.Height / at.Height);
            int to = ((y - area.Y) * area.Width + left - area.X) * 4;
            if (frame.Width == at.Width)
                Buffer.BlockCopy(frame.Bgra, (row * frame.Width + left - at.X) * 4, target, to, (right - left) * 4);
            else
            {
                for (int x = left; x < right; x++, to += 4)
                    Buffer.BlockCopy(frame.Bgra, (row * frame.Width + (int)((long)(x - at.X) * frame.Width / at.Width)) * 4, target, to, 4);
            }
        }
    }

    public Picture? GrabWindow(DesktopWindow window) => null;

    public void Hide(nint ownWindow)
    {
        foreach (Screen screen in Current?.Screens ?? [])
            screen.Stale = screen.Frames.Count;
    }

    // ── Pointer and keys ───────────────────────────────────────────────

    public string? Refusal(bool pointer)
    {
        if (Current is not { } live)
            return _lostReason ?? "The screen sharing is not running, so nothing was sent.";
        if (!pointer)
            return (live.Portal.Devices & PortalSession.Keyboard) != 0 ? null
                : "The keyboard was not allowed in the desktop's dialog, so no key is sent.";
        if ((live.Portal.Devices & PortalSession.Pointer) == 0)
            return "The pointer was not allowed in the desktop's dialog, so no click, drag or scroll is sent. Use the keyboard.";
        if (!live.Windows.Points)
            return $"{(_desktop.Length > 0 ? _desktop : "This desktop")} on Wayland does not tell programs where windows are, so what a click, drag or scroll would reach "
                + "cannot be checked and none is sent. Click a control listed under [ACCESSIBLE TARGETS] by its target_id without x,y, "
                + "or use the keyboard (Tab, arrows, Enter, shortcuts) or type=open.";
        if (live.Screens.Any(screen => screen.Stream.Position == null))
            return "The desktop does not say where the shared screen is, so no click, drag or scroll is sent. Use the keyboard.";
        return null;
    }

    private static T Wait<T>(Func<Task<T>> call) => Task.Run(call).GetAwaiter().GetResult();

    public (int X, int Y) Cursor()
    {
        // Wayland does not tell where the pointer is: the place Axiom last sent it to.
        if (Current is not { } live || live.Screens.Count == 0)
            return default;
        if (live.Cursor is { } at)
            return at;
        Area first = live.Screens[0].Area;
        return (first.X + first.Width / 2, first.Y + first.Height / 2);
    }

    private const int FirstMove = 400;

    public bool MoveCursor(int x, int y, bool buttonHeld = false)
    {
        if (Refusal(pointer: true) != null || Current is not { } live
            || live.Screens.FirstOrDefault(screen => screen.Area.Contains(x, y)) is not { } screen)
            return false;
        Area area = screen.Area;
        bool first = live.Cursor == null;
        bool overviewClosed = first && !live.Windows.Positions && Task.Run(() => OverviewOpenAsync(live.Bus)).GetAwaiter().GetResult() == false;
        if (!Wait(() => live.Portal.MoveAsync(screen.Stream.Node, x - area.X, y - area.Y)))
            return false;
        // On a computer without a mouse, programs learn only from the first movement that there is a pointer, and ask for
        // it then. A click sent before they have it is lost.
        if (first)
            Thread.Sleep(FirstMove);
        // Such a computer has its pointer in the top left corner, where the first movement sets off GNOME's "hot corner":
        // the overview opens. What this movement opened is closed again; the checks before a click see it if that fails.
        if (overviewClosed)
            Task.Run(() => CloseOverviewAsync(live.Bus)).GetAwaiter().GetResult();
        live.Cursor = (x, y);
        return true;
    }

    // The user's own mouse may have moved the pointer since: it is put back where the check was made.
    private bool Return()
    {
        (int x, int y) = Cursor();
        return MoveCursor(x, y);
    }

    public bool Button(MouseButton button, bool down)
    {
        if (Current is not { } live || down && !Return())
            return false;
        return Wait(() => live.Portal.ButtonAsync(button == MouseButton.Left ? LeftButton : RightButton, down));
    }

    public void Wheel(int dx, int dy)
    {
        if (Current is not { } live || !Return())
            return;
        // The portal counts downwards and to the right.
        if (dy != 0)
            Wait(() => live.Portal.AxisAsync(0, -Math.Clamp(dy, -60, 60)));
        if (dx != 0)
            Wait(() => live.Portal.AxisAsync(1, Math.Clamp(dx, -60, 60)));
    }

    private bool Send(int keysym, bool down)
        // A release is always passed on, so that no key stays down.
        => keysym != 0 && Current is { } live && (live.Portal.Devices & PortalSession.Keyboard) != 0 && Wait(() => live.Portal.KeysymAsync(keysym, down));

    public bool Key(string key, bool down) => Send((int)X11Desktop.Keysym(key), down);

    public bool TypeCharacter(int rune)
    {
        int symbol = rune switch { '\n' => 0xff0d, '\t' => 0xff09, < 0x20 => 0, < 0x100 => rune, _ => 0x01000000 | rune };
        if (Keymap != null && rune >= 0x20 && Current is { } live)
        {
            (GnomeKeymap? map, int? layout) = Layout(live);
            symbol = KeysymOnGnome(map, layout, rune)
                ?? throw new ComputerUseRefusedException($"GNOME can type only what the current keyboard layout has, and {GnomeKeymap.Name([rune])} is not on it. "
                    + "Typing stopped there: that character and everything after it were not typed.");
        }
        if (!Send(symbol, true))
            return false;
        return Send(symbol, false);
    }

    /// <summary>Why <paramref name="text"/> cannot be typed whole, naming every character that would be lost; null when it can.</summary>
    public string? TypingRefusal(string text)
    {
        if (Keymap == null || Current is not { } live)
            return null;
        (GnomeKeymap? map, int? layout) = Layout(live);
        int[] missing = text.EnumerateRunes().Select(rune => rune.Value).Where(rune => rune >= 0x20 && KeysymOnGnome(map, layout, rune) == null).Distinct().ToArray();
        return missing.Length == 0 ? null
            : $"GNOME can type only what the current keyboard layout has, so nothing was typed. Not on it: {GnomeKeymap.Name(missing)}. "
                + "Write the text without them, or leave that part to the user.";
    }

    // Without XWayland the layout cannot be read; plain ASCII is what a Latin layout is sure to have.
    private static int? KeysymOnGnome(GnomeKeymap? map, int? layout, int rune)
        => map != null ? map.KeysymFor(rune, layout) : rune < 0x7f ? rune : null;

    // Read once for a run of characters, so that a change of layout is seen at the next text.
    private (GnomeKeymap?, int?) Layout(Live live)
    {
        if (_keymapRead is not { } read || Environment.TickCount64 - read.At > 2000)
        {
            (IReadOnlyList<string>? sources, IReadOnlyList<string>? recent) = Task.Run(async () =>
                (await InputSourcesAsync(live.Bus, "sources").ConfigureAwait(false), await InputSourcesAsync(live.Bus, "mru-sources").ConfigureAwait(false)))
                .GetAwaiter().GetResult();
            _keymapRead = read = (Keymap!(), GnomeKeymap.ActiveLayout(sources, recent), Environment.TickCount64);
        }
        return (read.Map, read.Layout);
    }

    private static async Task<IReadOnlyList<string>?> InputSourcesAsync(DBusConnection bus, string key)
    {
        try
        {
            VariantValue value = await DBusCalls.CallAsync(bus, "org.freedesktop.portal.Desktop", "/org/freedesktop/portal/desktop",
                "org.freedesktop.portal.Settings", "ReadOne", "ss",
                (ref MessageWriter w) => { w.WriteString("org.gnome.desktop.input-sources"); w.WriteString(key); },
                static (Message m, object? _) => m.GetBodyReader().ReadVariantValue()).ConfigureAwait(false);
            return Enumerable.Range(0, value.Count).Select(i => value.GetItem(i).GetItem(0).GetString() + " " + value.GetItem(i).GetItem(1).GetString()).ToList();
        }
        catch (Exception ex) when (ex is DBusExceptionBase or TimeoutException or InvalidOperationException)
        {
            return null;
        }
    }

    // ── Axiom's own windows ────────────────────────────────────────────
    // Axiom draws through XWayland and cannot place or shape windows over other programs, so it shows no pointer and no
    // glow of its own here; the desktop shows that the screen is shared.

    public void ClickThrough(nint ownWindow) { }
    public bool ExcludeFromCapture(nint ownWindow) => false;
}
