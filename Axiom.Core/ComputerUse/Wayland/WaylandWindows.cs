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
    /// <summary>True when <see cref="At"/> can answer, for all windows or only for the one in front.</summary>
    bool Points => Positions;
    /// <summary>Why <see cref="At"/> does not know, when there is more to say than that.</summary>
    string? WhyNotAt(int x, int y) => null;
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
    /// <summary>GNOME Shell by its name on the accessibility bus.</summary>
    public static bool IsShell(string app) => app.Equals("gnome-shell", StringComparison.OrdinalIgnoreCase);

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
/// Any Wayland desktop with accessibility: programs say through AT-SPI which of their windows is active, but not where it is.
/// A shell's own dialogs and search may not take that away from the window below, so the shell is asked as well.
///
/// GNOME Shell's stage says it has the keyboard whenever nothing else inside the shell has it (mutter: a stage without a
/// key focus is its own), also while an application's window gets the keys. So for GNOME only what has the focus inside
/// the stage counts, and then the window below is taken only when the overview is known to be closed, one application
/// window says it is active and something in that program has the focus.
///
/// GNOME Shell also says where it draws each window, in stacking order, but not whose window it is. So a point can be
/// traced only to the window in front (<see cref="FrontPlace"/>), and only there may a click go.
/// </summary>
internal sealed class AtSpiWindows : IWaylandWindows
{
    private static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase) { "gnome-shell", "cinnamon", "budgie-wm", "plasmashell" };
    private readonly Dictionary<string, nint> _ids = [];
    private readonly AtSpi? _atSpi;
    private readonly Func<IReadOnlyList<AtSpi.TopLevel>?> _topLevels;
    private readonly Func<int, bool, bool?> _focusInside;
    private readonly Func<bool> _locked;
    private readonly Func<bool?> _overview;
    private readonly Func<int, IReadOnlyList<AtSpi.StagePart>?> _stage;
    private readonly Func<bool> _raises;
    private (FrontPlace? Place, long At)? _place;

    /// <param name="overview">Whether GNOME's overview is open; null when that cannot be told.</param>
    /// <param name="raises">Whether the window that gets the keyboard also comes to the top, as GNOME does unless told otherwise.</param>
    public AtSpiWindows(AtSpi atSpi, Func<bool> locked, Func<bool?> overview, Func<bool> raises)
        : this(() => atSpi.TopLevels(true), atSpi.HasFocusInside, locked, overview, atSpi.Stage, raises)
        => _atSpi = atSpi;

    internal AtSpiWindows(Func<IReadOnlyList<AtSpi.TopLevel>?> topLevels, Func<int, bool, bool?> focusInside, Func<bool> locked, Func<bool?> overview,
        Func<int, IReadOnlyList<AtSpi.StagePart>?>? stage = null, Func<bool>? raises = null)
        => (_topLevels, _focusInside, _locked, _overview, _stage, _raises) = (topLevels, focusInside, locked, overview, stage ?? (_ => null), raises ?? (() => false));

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
        => (_topLevels() ?? []).Where(frame => frame.Showing).OrderByDescending(frame => frame.Active)
            .Select(Describe).Where(window => !IsShell(window) && window.Title.Length > 0).Take(64).ToList();

    public DesktopWindow? Front() => Front(out _);

    private DesktopWindow? Front(out IReadOnlyList<AtSpi.TopLevel> frames)
    {
        frames = [];
        if (_locked() || _topLevels() is not { } read)
            return null;
        frames = read;
        var described = frames.Select(frame => (Frame: frame, Window: Describe(frame))).ToList();
        DesktopWindow? gnome = null;
        foreach (var shell in described.Where(found => IsShell(found.Window)).DistinctBy(found => found.Frame.ProcessId))
        {
            bool isGnome = shell.Window.Names.Contains("gnome-shell", StringComparer.OrdinalIgnoreCase);
            if (isGnome)
                gnome = shell.Window;
            switch (_focusInside(shell.Frame.ProcessId, isGnome))
            {
                case true: return shell.Window; // The guard refuses typing into the shell.
                case null: return null;
            }
        }
        if (gnome != null)
        {
            // The overview starts a search with the first key, before anything in it has the focus.
            switch (_overview())
            {
                case true: return gnome;
                case null: return null;
            }
        }
        var active = described.Where(found => found.Frame.Active && found.Frame.Showing && !IsShell(found.Window)).ToList();
        if (active.Count == 0 && gnome != null)
            return Silent(described, read);
        // Two windows that both claim to be active: one of them is wrong, and which is not known.
        if (active.Count != 1)
            return null;
        // On GNOME a window's claim alone is not enough: something in it must have the keyboard.
        return gnome == null || _focusInside(active[0].Frame.ProcessId, true) == true ? active[0].Window : null;
    }

    /// <summary>
    /// The window in front on GNOME when none says that it is active. Chromium, and the programs made with it, says so only
    /// after the keyboard has left its window and come back. Two other signs have to agree then: the keyboard is inside this
    /// program and no other one, and its only window is the topmost that the shell draws. Chromium also lists bubbles that
    /// it keeps ready but does not show: without a name, and with nothing of their size on the screen. Those do not count.
    /// </summary>
    private DesktopWindow? Silent(IEnumerable<(AtSpi.TopLevel Frame, DesktopWindow Window)> described, IReadOnlyList<AtSpi.TopLevel> frames)
    {
        if (!_raises() || frames.FirstOrDefault(frame => WindowNames.IsShell(frame.App)) is not { } shell || _stage(shell.ProcessId) is not { } stage)
            return null;
        var showing = described.Where(found => found.Frame.Showing && !IsShell(found.Window)).ToList();
        var top = showing.Where(found => FrontPlace.Find(found.Window, found.Frame, frames, stage) is { OnTop: true }).ToList();
        if (top.Count != 1 || showing.Count(found => found.Frame.ProcessId == top[0].Frame.ProcessId && (found.Frame.Title.Length > 0 || !FrontPlace.NotDrawn(found.Frame, stage))) != 1)
            return null;
        // Every program is asked: one that does not answer could be the one that has the keyboard.
        return showing.Select(found => found.Frame.ProcessId).Distinct().All(process => _focusInside(process, true) == (process == top[0].Frame.ProcessId))
            ? top[0].Window : null;
    }

    // Moving the pointer asks for every step, so an answer is good for a moment.
    private FrontPlace? Place(int milliseconds)
    {
        if (_place is not { } read || Environment.TickCount64 - read.At > milliseconds)
            _place = read = (Find(), Environment.TickCount64);
        return read.Place;

        FrontPlace? Find()
        {
            if (Front(out IReadOnlyList<AtSpi.TopLevel> frames) is not { } front || IsShell(front)
                || frames.FirstOrDefault(frame => WindowNames.IsShell(frame.App)) is not { } shell || !_raises())
                return null;
            return _stage(shell.ProcessId) is { } stage && frames.FirstOrDefault(frame => Id(frame.Id) == front.Id) is { } mine
                ? FrontPlace.Find(front, mine, frames, stage) : null;
        }
    }

    public bool Points => Place(2000) != null;
    public DesktopWindow? At(int x, int y) => Place(250) is { } place && place.Has(x, y) ? place.Window : null;
    public string? WhyNotAt(int x, int y) => At(x, y) != null ? null
        : "On GNOME only the window in front can be clicked, dragged or scrolled by position, and this point is not surely in it, so nothing was sent. "
            + "Use a target_id from [ACCESSIBLE TARGETS], the keyboard, or type=open to bring another program to the front.";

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

    public IReadOnlyList<ScreenControl> Controls(DesktopWindow window) => _atSpi?.Controls(window, new AtSpi.Origin(null)) ?? [];
    public void Dispose() { }
}
