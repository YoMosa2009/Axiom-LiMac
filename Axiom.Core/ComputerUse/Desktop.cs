using Axiom.Core.Platform;

namespace Axiom.Core.ComputerUse;

/// <summary>A rectangle in screen units: pixels on X11, points on macOS. The same units as mouse input.</summary>
public readonly record struct Area(int X, int Y, int Width, int Height)
{
    public bool Contains(int x, int y) => x >= X && y >= Y && x < X + Width && y < Y + Height;
    public bool Overlaps(Area other) => other.X < X + Width && X < other.X + other.Width && other.Y < Y + Height && Y < other.Y + other.Height;
}

/// <summary>A window of the desktop. <paramref name="App"/> is the program's name, shown to the model.</summary>
public sealed record DesktopWindow(nint Id, string Title, string App, int ProcessId, Area Bounds, bool Minimized = false)
{
    /// <summary>Every name the system knows the program by (window class, program file, bundle id), for refusals.</summary>
    public IReadOnlyList<string> Names { get; init; } = [];

    /// <summary>False for dialogs and palettes, which belong to another window.</summary>
    public bool Switchable { get; init; } = true;
}

/// <summary>Pixels, four bytes each (blue, green, red, unused), row after row.</summary>
public sealed record Picture(int Width, int Height, byte[] Bgra);

public enum MouseButton { Left, Right }

/// <summary>What has the keyboard inside a window. Unknown when the program tells the system nothing.</summary>
public enum FocusKind { Unknown, Normal, Password, Terminal }

/// <summary>A control read through the system's accessibility. Roles use the names of the Windows app.</summary>
public sealed record ScreenControl(string Role, string Name, Area Bounds)
{
    public string Value { get; init; } = "";
    public bool Enabled { get; init; } = true;
    public bool Showing { get; init; } = true;
    public bool? Selected { get; init; }
    public bool? Checked { get; init; }
    public bool Focused { get; init; }
    public bool Password { get; init; }
    /// <summary>Part of a web page, not of the browser around it.</summary>
    public bool InDocument { get; init; }
    public bool Editable { get; init; }
    public string Id { get; init; } = "";
    /// <summary>The loaded address of a web document.</summary>
    public string Address { get; init; } = "";
    public object? Handle { get; init; }
}

/// <summary>A program that can be started: its names, and what the system needs to start it.</summary>
public sealed record InstalledApp(string Name, string Path, IReadOnlyList<string> Command)
{
    public IReadOnlyList<string> OtherNames { get; init; } = [];
    public bool Terminal { get; init; }
}

/// <summary>Screen, windows, input and controls of one operating system. Members block; call them from one thread at a time.</summary>
public interface IDesktop : IScreenAndInput
{
    bool IsMac { get; }

    /// <summary>Asks the system for what is missing (macOS permissions). Returns null when ready, otherwise what to do.</summary>
    string? Prepare();

    /// <summary>
    /// Before a session: asks the user for whatever is granted per session (the Wayland portal dialog). Returns null when
    /// ready, otherwise why not. <see cref="Finish"/> ends what it opened.
    /// </summary>
    Task<string?> PrepareAsync(CancellationToken token) => Task.FromResult(Prepare());
    /// <summary>The session is over: gives back what <see cref="PrepareAsync"/> was granted.</summary>
    void Finish() { }
    /// <summary>Cancelled when the system takes the grant back during a session; <see cref="LostReason"/> says why.</summary>
    CancellationToken Lost => CancellationToken.None;
    string? LostReason => null;

    /// <summary>Why no click, drag or scroll can be checked and sent here (<paramref name="pointer"/>) or no key, or null.</summary>
    string? Refusal(bool pointer) => null;
    /// <summary>Why this point gets no click, when the desktop can say more than that no window is known there.</summary>
    string? RefusalAt(int x, int y) => null;
    /// <summary>False when one window cannot be pictured on its own, so only the screen as it is can be.</summary>
    bool GrabsWindows => true;

    /// <summary>Application windows, front to back.</summary>
    IReadOnlyList<DesktopWindow> Windows();
    DesktopWindow? FrontWindow();
    /// <summary>The window a click at this point would reach, whatever kind it is.</summary>
    DesktopWindow? WindowAt(int x, int y);
    Area MonitorOf(DesktopWindow? window);

    Picture? Grab(Area area);
    /// <summary>One window, also when others cover it. Null when that cannot be done.</summary>
    Picture? GrabWindow(DesktopWindow window);

    (int X, int Y) Cursor();
    bool MoveCursor(int x, int y, bool buttonHeld = false);
    bool Button(MouseButton button, bool down);
    /// <summary>Wheel steps with the Windows meaning: dy above 0 scrolls up, dx above 0 scrolls right.</summary>
    void Wheel(int dx, int dy);
    /// <summary>Key names of <see cref="Keys"/>.</summary>
    bool Key(string key, bool down);
    bool TypeCharacter(int rune);
    /// <summary>Why <paramref name="text"/> cannot be typed whole, naming what would be lost; null when it can.</summary>
    string? TypingRefusal(string text) => null;
    bool Activate(DesktopWindow window);

    IReadOnlyList<ScreenControl> Controls(DesktopWindow window);
    FocusKind Focus(DesktopWindow window);
    bool Invoke(ScreenControl control);
    bool SetValue(ScreenControl control, string value);

    /// <summary>Gets ready to type this text; says how much of it can be typed before the next call.</summary>
    int PrepareTyping(string text) => text.Length;

    /// <summary>Gives this control the keyboard, in the window it is in.</summary>
    bool FocusOn(ScreenControl control) => false;

    /// <summary>
    /// True when controls have no known place (GNOME on Wayland). A click on one then goes through the accessibility service
    /// instead of to a point on the screen.
    /// </summary>
    bool PressesByName => false;
    /// <summary>Presses exactly this control, or gives a text field the keyboard. Returns null when done, otherwise why not.</summary>
    string? PressByName(ScreenControl control) => "Controls are not pressed by name on this desktop.";

    IReadOnlyList<InstalledApp> Apps();
    bool Launch(InstalledApp app);

    /// <summary>Takes one of Axiom's own windows off the screen now, before a picture or a click.</summary>
    void Hide(nint ownWindow);
    /// <summary>Before the first show: keeps a pointer or glow window out of the window manager's hands.</summary>
    void Overlay(nint ownWindow) { }
    /// <summary>Lets clicks pass through one of Axiom's own windows.</summary>
    void ClickThrough(nint ownWindow);
    /// <summary>Moves one of Axiom's own windows (top left corner); false where the toolkit does that in these units.</summary>
    bool Place(nint ownWindow, int x, int y) => false;
    /// <summary>Limits one of Axiom's windows to these parts, so it needs no compositor to look right.</summary>
    void Shape(nint ownWindow, IReadOnlyList<Area> parts) { }
    /// <summary>False when transparent parts of a window would show as black.</summary>
    bool Composited => true;
    /// <summary>Keeps one of Axiom's own windows out of screenshots; false when the system cannot.</summary>
    bool ExcludeFromCapture(nint ownWindow);
}

/// <summary>Where Computer Use cannot work, such as a session without a display. It says why and does nothing.</summary>
public sealed class UnavailableDesktop(string why, bool isMac = false) : IDesktop
{
    public bool IsAvailable => false;
    public string Status => why;
    public bool IsMac => isMac;
    public string? Prepare() => why;
    public IReadOnlyList<DesktopWindow> Windows() => [];
    public DesktopWindow? FrontWindow() => null;
    public DesktopWindow? WindowAt(int x, int y) => null;
    public Area MonitorOf(DesktopWindow? window) => default;
    public Picture? Grab(Area area) => null;
    public Picture? GrabWindow(DesktopWindow window) => null;
    public (int X, int Y) Cursor() => default;
    public bool MoveCursor(int x, int y, bool buttonHeld = false) => false;
    public bool Button(MouseButton button, bool down) => false;
    public void Wheel(int dx, int dy) { }
    public bool Key(string key, bool down) => false;
    public bool TypeCharacter(int rune) => false;
    public bool Activate(DesktopWindow window) => false;
    public IReadOnlyList<ScreenControl> Controls(DesktopWindow window) => [];
    public FocusKind Focus(DesktopWindow window) => FocusKind.Unknown;
    public bool Invoke(ScreenControl control) => false;
    public bool SetValue(ScreenControl control, string value) => false;
    public IReadOnlyList<InstalledApp> Apps() => [];
    public bool Launch(InstalledApp app) => false;
    public void Hide(nint ownWindow) { }
    public void ClickThrough(nint ownWindow) { }
    public bool ExcludeFromCapture(nint ownWindow) => false;
}

public static class SystemDesktop
{
    /// <summary>The desktop of this computer. Never pretends: whatever cannot work says so.</summary>
    public static IDesktop Create(Platform.ISecretStore secrets)
    {
        if (OperatingSystem.IsMacOS())
            return new Mac.MacDesktop();
        if (!OperatingSystem.IsLinux())
            return new UnavailableDesktop("This build is for Linux and macOS.");
        // XWayland also sets DISPLAY, but it only sees X programs and its input does not reach the others.
        if (IsWayland(Environment.GetEnvironmentVariable))
            return Wayland.WaylandDesktop.Open(secrets);
        if (LinuxRefusal(Environment.GetEnvironmentVariable) is { } why)
            return new UnavailableDesktop(why);
        try
        {
            return X11.X11Desktop.Open() is { } desktop ? desktop : new UnavailableDesktop("@ComputerUse could not reach the X11 display, or its XTest extension is missing.");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return new UnavailableDesktop("@ComputerUse needs the X11 libraries libX11, libXtst and libXext: " + ex.Message);
        }
    }

    internal static bool IsWayland(Func<string, string?> variable)
        => string.Equals(variable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase) || !string.IsNullOrEmpty(variable("WAYLAND_DISPLAY"));

    internal static string? LinuxRefusal(Func<string, string?> variable)
        => IsWayland(variable) || !string.IsNullOrEmpty(variable("DISPLAY")) ? null : "@ComputerUse needs a graphical session; none was found.";
}
