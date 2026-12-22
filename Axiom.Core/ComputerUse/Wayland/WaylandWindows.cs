using Axiom.Core.ComputerUse.X11;
using Tmds.DBus.Protocol;

namespace Axiom.Core.ComputerUse.Wayland;

/// <summary>
/// What Wayland itself does not tell a program: which windows there are, which has the keyboard and where they are.
/// Whatever a source cannot tell stays unknown, and unknown means no input.
/// </summary>
internal interface IWaylandWindows : IDisposable
{
    /// <summary>True when screen positions are known, so that a point can be traced to its window.</summary>
    bool Positions { get; }
    /// <summary>Front to back as far as known.</summary>
    IReadOnlyList<DesktopWindow> Windows();
    /// <summary>The window that gets the keys, or null when that cannot be told for certain.</summary>
    DesktopWindow? Front();
    /// <summary>The window a click would reach, or null when unknown.</summary>
    DesktopWindow? At(int x, int y);
    bool Activate(DesktopWindow window);
    IReadOnlyList<ScreenControl> Controls(DesktopWindow window);
}

/// <summary>Is the screen locked? Input would then go into the lock screen's password field.</summary>
internal static class ScreenLock
{
    public static async Task<bool> IsLockedAsync(DBusConnection bus)
    {
        foreach ((string name, string path) in new[] { ("org.freedesktop.ScreenSaver", "/org/freedesktop/ScreenSaver"), ("org.gnome.ScreenSaver", "/org/gnome/ScreenSaver") })
        {
            try
            {
                if (await DBusCalls.CallAsync(bus, name, path, name, "GetActive", null, null, static (Message m, object? _) => m.GetBodyReader().ReadBool()).ConfigureAwait(false))
                    return true;
            }
            catch (Exception ex) when (ex is DBusExceptionBase or TimeoutException) { }
        }
        return false;
    }
}

/// <summary>A window as AT-SPI or KWin describes it, named the way <see cref="DesktopGuard"/> reads it.</summary>
internal static class WindowNames
{
    public static DesktopWindow Describe(nint id, string title, int process, Area bounds, bool minimized, params string[] known)
    {
        string program = X11Desktop.ProgramName(process);
        // The proxy that stands between a Flatpak program and the accessibility bus says nothing about the program.
        if (program is "xdg-dbus-proxy" or "bwrap")
            program = "";
        List<string> names = known.Append(program).Where(name => !string.IsNullOrWhiteSpace(name)).Distinct().ToList();
        return new DesktopWindow(id, title.Trim(), AppCatalog.Display(program.Length > 0 ? program : names.FirstOrDefault() ?? ""), process, bounds, minimized) { Names = names };
    }
}

/// <summary>
/// Any Wayland desktop with accessibility: programs say through AT-SPI which of their windows is active. No positions.
/// GNOME Shell's own dialogs and search do not take that away from the window below, so the shell is asked as well.
/// </summary>
internal sealed class AtSpiWindows(AtSpi atSpi, Func<bool> locked) : IWaylandWindows
{
    private static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase) { "gnome-shell", "cinnamon", "budgie-wm", "plasmashell" };
    private readonly Dictionary<string, nint> _ids = [];

    public bool Positions => false;

    private nint Id(string key)
    {
        lock (_ids)
            return _ids.TryGetValue(key, out nint id) ? id : _ids[key] = _ids.Count + 1;
    }

    private DesktopWindow Describe(AtSpi.TopLevel frame)
        => WindowNames.Describe(Id(frame.Id), frame.Title, frame.ProcessId, default, false, frame.App);

    private static bool IsShell(DesktopWindow window) => window.Names.Any(Shells.Contains);

    public IReadOnlyList<DesktopWindow> Windows()
        => (atSpi.TopLevels() ?? []).Where(frame => frame.Showing).OrderByDescending(frame => frame.Active)
            .Select(Describe).Where(window => !IsShell(window) && window.Title.Length > 0).Take(64).ToList();

    public DesktopWindow? Front()
    {
        if (locked() || atSpi.TopLevels() is not { } frames)
            return null;
        var described = frames.Select(frame => (Frame: frame, Window: Describe(frame))).ToList();
        foreach (var shell in described.Where(found => IsShell(found.Window)).DistinctBy(found => found.Frame.ProcessId))
        {
            switch (atSpi.HasFocusInside(shell.Frame.ProcessId))
            {
                case true: return shell.Window; // The guard refuses typing into the shell.
                case null: return null;
            }
        }
        var active = described.Where(found => found.Frame.Active && found.Frame.Showing && !IsShell(found.Window)).ToList();
        // Two windows that both claim to be active: one of them is wrong, and which is not known.
        return active.Count == 1 ? active[0].Window : null;
    }

    public DesktopWindow? At(int x, int y) => null;

    public bool Activate(DesktopWindow window)
    {
        // Nothing may raise another program's window; a hidden panel gives the keyboard back a moment later.
        for (int attempt = 0; attempt < 12; attempt++)
        {
            if (Front()?.Id == window.Id)
                return true;
            Thread.Sleep(40);
        }
        return false;
    }

    public IReadOnlyList<ScreenControl> Controls(DesktopWindow window) => atSpi.Controls(window, new AtSpi.Origin(null));
    public void Dispose() { }
}
