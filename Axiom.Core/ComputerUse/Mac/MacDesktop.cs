using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using static Axiom.Core.ComputerUse.Mac.Native;

namespace Axiom.Core.ComputerUse.Mac;

/// <summary>
/// macOS: CGWindowList for windows and pictures, CGEvent for input, AXUIElement for controls, NSWorkspace for apps.
/// Coordinates are points. Needs the Screen Recording and Accessibility permissions.
/// </summary>
public sealed unsafe class MacDesktop : IDesktop
{
    private const uint OnScreenOnly = 1, IncludingWindow = 1 << 3, ExcludeDesktop = 1 << 4, BoundsIgnoreFraming = 1, NominalResolution = 1 << 4;
    private const string Permissions = "Allow Axiom in System Settings > Privacy & Security";

    private readonly Dictionary<nint, int> _windowProcess = [];
    private readonly HashSet<string> _held = [];
    private bool _leftDown;

    public bool IsAvailable => true;
    public string Status => "@ComputerUse works on macOS once Screen Recording and Accessibility are allowed.";
    public bool IsMac => true;

    public string? Prepare()
    {
        var missing = new List<string>();
        if (CGPreflightScreenCaptureAccess() == 0 && CGRequestScreenCaptureAccess() == 0)
            missing.Add("Screen Recording");
        if (!Trusted())
            missing.Add("Accessibility");
        return missing.Count == 0 ? null
            : $"@ComputerUse needs {string.Join(" and ", missing)}. {Permissions} > {string.Join(" and ", missing)}, then quit and reopen Axiom.";
    }

    // Asking with the prompt option shows the system's own dialog, which leads to the settings page.
    private static bool Trusted()
    {
        nint key = Text("AXTrustedCheckOptionPrompt");
        nint yes = Constant("kCFBooleanTrue");
        nint keyCallbacks = NativeLibrary.GetExport(Foundation, "kCFTypeDictionaryKeyCallBacks");
        nint valueCallbacks = NativeLibrary.GetExport(Foundation, "kCFTypeDictionaryValueCallBacks");
        nint options = CFDictionaryCreate(0, &key, &yes, 1, keyCallbacks, valueCallbacks);
        try { return AXIsProcessTrustedWithOptions(options) != 0; }
        finally { CFRelease(options); CFRelease(key); }
    }

    private static nint Foundation => NativeLibrary.Load("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation");
    private static nint Constant(string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(Foundation, name));

    // ── Windows ────────────────────────────────────────────────────────

    private static string ProgramPath(int process)
    {
        byte* buffer = stackalloc byte[4096];
        int length = proc_pidpath(process, buffer, 4096);
        return length > 0 ? System.Text.Encoding.UTF8.GetString(buffer, length) : "";
    }

    private static nint Value(nint dictionary, string key)
    {
        nint name = Text(key);
        try { return CFDictionaryGetValue(dictionary, name); }
        finally { CFRelease(name); }
    }

    /// <summary>All windows on screen, front to back, of every layer.</summary>
    private List<(DesktopWindow Window, long Layer, double Alpha)> All(bool onScreenOnly)
    {
        var result = new List<(DesktopWindow, long, double)>();
        nint list = CGWindowListCopyWindowInfo(ExcludeDesktop | (onScreenOnly ? OnScreenOnly : 0), 0);
        if (list == 0)
            return result;
        try
        {
            for (nint i = 0; i < CFArrayGetCount(list); i++)
            {
                nint info = CFArrayGetValueAtIndex(list, i);
                nint id = (nint)Number(Value(info, "kCGWindowNumber"));
                int process = (int)Number(Value(info, "kCGWindowOwnerPID"));
                if (id == 0 || CGRectMakeWithDictionaryRepresentation(Value(info, "kCGWindowBounds"), out Rect r) == 0)
                    continue;
                string owner = Read(Value(info, "kCGWindowOwnerName"));
                string path = ProgramPath(process);
                double alpha = 1;
                if (Value(info, "kCGWindowAlpha") is var number && number != 0)
                    CFNumberGetValue(number, 13, &alpha); // kCFNumberDoubleType
                // The bundle folder's name is stable across languages; the owner name is what the user sees.
                string bundle = path.IndexOf(".app/", StringComparison.Ordinal) is > 0 and var at ? Path.GetFileName(path[..at]) : "";
                string title = Read(Value(info, "kCGWindowName"));
                _windowProcess[id] = process;
                result.Add((new DesktopWindow(id, title.Length > 0 ? title : owner, AppCatalog.Display(owner), process,
                    new Area((int)r.X, (int)r.Y, (int)r.Width, (int)r.Height))
                {
                    Names = new[] { owner, bundle, Path.GetFileName(path) }.Where(name => name.Length > 0).Distinct().ToList(),
                }, Number(Value(info, "kCGWindowLayer")), alpha));
            }
        }
        finally
        {
            CFRelease(list);
        }
        return result;
    }

    public IReadOnlyList<DesktopWindow> Windows()
    {
        var visible = All(onScreenOnly: true).Where(w => w.Layer == 0 && w.Alpha > 0 && w.Window.Bounds is { Width: > 40, Height: > 40 }).Select(w => w.Window).ToList();
        // Minimized windows are off screen; they are listed so the controller can say the app must be restored.
        var minimized = All(onScreenOnly: false).Where(w => w.Layer == 0 && w.Window.Bounds is { Width: > 40, Height: > 40 }
                && !visible.Any(v => v.ProcessId == w.Window.ProcessId) && IsMinimized(w.Window.ProcessId))
            .Select(w => w.Window with { Minimized = true });
        return visible.Concat(minimized).Take(64).ToList();
    }

    public DesktopWindow? FrontWindow()
    {
        int process = FrontProcess();
        var all = All(onScreenOnly: true).Where(w => w.Alpha > 0).ToList();
        // A dialog of the system (password, permission) sits above the front application and takes the keyboard.
        // Spotlight's icon in the menu bar is a window of its own, and always there.
        var above = all.Where(w => w.Layer > 0 && w.Window.Bounds is { Width: > 60, Height: > 40 } && w.Window.Names.Any(name => name is "SecurityAgent" or "loginwindow" or "coreautha" or "UserNotificationCenter" or "universalAccessAuthWarn" or "Spotlight")).Select(w => w.Window).FirstOrDefault();
        return above ?? all.Where(w => w.Window.ProcessId == process && w.Layer == 0 && w.Window.Bounds is { Width: > 40, Height: > 40 }).Select(w => w.Window).FirstOrDefault()
            ?? (process > 0 ? new DesktopWindow(0, "", AppCatalog.Display(Path.GetFileName(ProgramPath(process))), process, default) { Names = [Path.GetFileName(ProgramPath(process))] } : null);
    }

    public DesktopWindow? WindowAt(int x, int y)
    {
        var all = All(onScreenOnly: true).Where(w => w.Alpha > 0).ToList();
        // The window list cannot tell where a window is see-through (the Dock's covers the whole screen), so ask
        // accessibility what a click there would reach.
        int process = ProcessAt(x, y);
        if (process == Environment.ProcessId && ProcessAt(x - 12, y - 12) is var beside && all.Any(w => w.Window.ProcessId == beside && w.Window.Names.Contains("Dock")))
            process = beside; // The answer was Axiom's own pointer, over the Dock.
        if (process > 0 && process != Environment.ProcessId)
            return all.Where(w => w.Window.ProcessId == process && w.Window.Bounds.Contains(x, y)).Select(w => w.Window).FirstOrDefault()
                ?? new DesktopWindow(0, "", AppCatalog.Display(Path.GetFileName(ProgramPath(process))), process, default) { Names = [Path.GetFileName(ProgramPath(process))] };
        foreach ((DesktopWindow window, long layer, _) in all)
        {
            // The menu bar belongs to the front application; its layer and Window Server's are passed through to it.
            if (!window.Bounds.Contains(x, y) || window.Names.Contains("Window Server"))
                continue;
            if (window.ProcessId == Environment.ProcessId && layer > 0)
                continue; // Axiom's click-through pointer and glow.
            // The Dock's screen-wide window says nothing about what is under it: without an answer, send nothing.
            if (window.Names.Contains("Dock") && window.Bounds == MonitorOf(window))
                return process == Environment.ProcessId ? Below(all, x, y) : null;
            return window;
        }
        return null;
    }

    private static DesktopWindow? Below(List<(DesktopWindow Window, long Layer, double Alpha)> all, int x, int y)
        => all.Where(w => w.Layer == 0 && w.Window.Bounds.Contains(x, y)).Select(w => w.Window).FirstOrDefault();

    /// <summary>The program whose control is at this point, or 0.</summary>
    private static int ProcessAt(int x, int y)
    {
        nint system = SystemWide(), element = 0;
        try
        {
            return system != 0 && AXUIElementCopyElementAtPosition(system, x, y, out element) == 0 && element != 0
                && AXUIElementGetPid(element, out int process) == 0 ? process : 0;
        }
        finally
        {
            if (element != 0) CFRelease(element);
            if (system != 0) CFRelease(system);
        }
    }

    [DllImport("/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices")]
    private static extern int AXUIElementCopyElementAtPosition(nint application, float x, float y, out nint element);

    internal int FrontProcess()
    {
        nint element = 0, application = 0;
        // NSWorkspace only updates on the main run loop, so ask accessibility first.
        nint system = SystemWide();
        nint attribute = Text("AXFocusedApplication");
        try
        {
            if (system != 0 && AXUIElementCopyAttributeValue(system, attribute, out application) == 0 && application != 0
                && AXUIElementGetPid(application, out int process) == 0)
                return process;
        }
        finally
        {
            if (application != 0) CFRelease(application);
            if (system != 0) CFRelease(system);
            CFRelease(attribute);
        }
        // macOS does not always answer that. Then the programs with a window are asked, the frontmost window's first.
        foreach (int owner in All(onScreenOnly: true).Where(w => w.Layer == 0 && w.Alpha > 0).Select(w => w.Window.ProcessId).Distinct().Take(8))
        {
            using MacAccessibility accessibility = new(owner);
            if (accessibility.IsFront)
                return owner;
        }
        nint pool = objc_autoreleasePoolPush();
        try
        {
            element = Send(Send(objc_getClass("NSWorkspace"), sel_registerName("sharedWorkspace")), sel_registerName("frontmostApplication"));
            return element == 0 ? 0 : (int)Send(element, sel_registerName("processIdentifier"));
        }
        finally
        {
            objc_autoreleasePoolPop(pool);
        }
    }

    [DllImport("/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices", EntryPoint = "AXUIElementCreateSystemWide")]
    private static extern nint SystemWide();

    [DllImport("/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices")]
    private static extern int AXUIElementGetPid(nint element, out int process);

    public Area MonitorOf(DesktopWindow? window)
    {
        uint display = CGMainDisplayID();
        if (window is { Bounds.Width: > 0 })
        {
            uint found;
            var center = new Point(window.Bounds.X + window.Bounds.Width / 2, window.Bounds.Y + window.Bounds.Height / 2);
            if (CGGetDisplaysWithPoint(center, 1, &found, out uint count) == 0 && count > 0)
                display = found;
        }
        Rect r = CGDisplayBounds(display);
        return new Area((int)r.X, (int)r.Y, (int)r.Width, (int)r.Height);
    }

    // ── Pictures ───────────────────────────────────────────────────────
    // Without the permission the system returns the desktop without other programs' windows, so it is checked first.

    public Picture? Grab(Area area) => CGPreflightScreenCaptureAccess() == 0 ? null
        : Draw(CGWindowListCreateImage(new Rect(area.X, area.Y, area.Width, area.Height), OnScreenOnly, 0, NominalResolution));

    public Picture? GrabWindow(DesktopWindow window) => CGPreflightScreenCaptureAccess() == 0 || window.Id == 0 ? null
        : Draw(CGWindowListCreateImage(new Rect(window.Bounds.X, window.Bounds.Y, window.Bounds.Width, window.Bounds.Height),
            IncludingWindow, (uint)window.Id, BoundsIgnoreFraming | NominalResolution));

    private static Picture? Draw(nint image)
    {
        if (image == 0)
            return null;
        nint space = CGColorSpaceCreateDeviceRGB();
        try
        {
            int width = (int)CGImageGetWidth(image), height = (int)CGImageGetHeight(image);
            if (width <= 0 || height <= 0)
                return null;
            var pixels = new byte[width * height * 4];
            fixed (byte* data = pixels)
            {
                // Little-endian 32 bits, alpha ignored: blue, green, red, unused.
                nint context = CGBitmapContextCreate(data, width, height, 8, width * 4, space, (2u << 12) | 6u);
                if (context == 0)
                    return null;
                CGContextDrawImage(context, new Rect(0, 0, width, height), image);
                CGContextRelease(context);
            }
            return new Picture(width, height, pixels);
        }
        finally
        {
            CFRelease(space);
            CGImageRelease(image);
        }
    }

    // ── Input ──────────────────────────────────────────────────────────

    private static bool Post(nint theEvent)
    {
        if (theEvent == 0)
            return false;
        CGEventPost(0, theEvent); // kCGHIDEventTap
        CFRelease(theEvent);
        return true;
    }

    public (int X, int Y) Cursor()
    {
        nint theEvent = CGEventCreate(0);
        Point at = CGEventGetLocation(theEvent);
        CFRelease(theEvent);
        return ((int)at.X, (int)at.Y);
    }

    private Point Here()
    {
        (int x, int y) = Cursor();
        return new Point(x, y);
    }

    public bool MoveCursor(int x, int y, bool buttonHeld = false)
        => Post(CGEventCreateMouseEvent(0, buttonHeld || _leftDown ? 6u : 5u, new Point(x, y), 0));

    private long _lastClick;
    private int _clickCount;
    private (int X, int Y) _lastClickAt;

    public bool Button(MouseButton button, bool down)
    {
        (int x, int y) = Cursor();
        if (down)
        {
            // macOS marks a double click in the event itself.
            _clickCount = button == MouseButton.Left && Stopwatch.GetElapsedTime(_lastClick).TotalMilliseconds < 400 && _lastClickAt == (x, y) ? _clickCount + 1 : 1;
            _lastClick = Stopwatch.GetTimestamp();
            _lastClickAt = (x, y);
        }
        if (button == MouseButton.Left)
            _leftDown = down;
        uint type = button == MouseButton.Left ? down ? 1u : 2u : down ? 3u : 4u;
        nint theEvent = CGEventCreateMouseEvent(0, type, new Point(x, y), button == MouseButton.Left ? 0u : 1u);
        if (theEvent != 0)
            CGEventSetIntegerValueField(theEvent, 1, Math.Max(1, _clickCount)); // kCGMouseEventClickState
        return Post(theEvent);
    }

    public void Wheel(int dx, int dy)
    {
        // Line units: positive is up and left.
        nint theEvent = CGEventCreateScrollWheelEvent2(0, 1, 2, dy * 3, -dx * 3, 0);
        if (theEvent != 0 && _held.Contains(Keys.Meta))
            CGEventSetFlags(theEvent, Flags());
        Post(theEvent);
    }

    // Virtual key codes of the ANSI layout.
    private static readonly Dictionary<string, ushort> Codes = new()
    {
        ["a"] = 0, ["s"] = 1, ["d"] = 2, ["f"] = 3, ["h"] = 4, ["g"] = 5, ["z"] = 6, ["x"] = 7, ["c"] = 8, ["v"] = 9, ["b"] = 11, ["q"] = 12,
        ["w"] = 13, ["e"] = 14, ["r"] = 15, ["y"] = 16, ["t"] = 17, ["1"] = 18, ["2"] = 19, ["3"] = 20, ["4"] = 21, ["6"] = 22, ["5"] = 23,
        ["9"] = 25, ["7"] = 26, ["8"] = 28, ["0"] = 29, ["o"] = 31, ["u"] = 32, ["i"] = 34, ["p"] = 35, ["l"] = 37, ["j"] = 38, ["k"] = 40,
        ["n"] = 45, ["m"] = 46, [Keys.Enter] = 36, [Keys.Tab] = 48, [Keys.Space] = 49, ["backspace"] = 51, [Keys.Escape] = 53,
        [Keys.Meta] = 55, [Keys.Shift] = 56, [Keys.Alt] = 58, [Keys.Ctrl] = 59, ["f5"] = 96, ["f6"] = 97, ["f7"] = 98, ["f3"] = 99,
        ["f8"] = 100, ["f9"] = 101, ["f11"] = 103, ["f10"] = 109, ["f12"] = 111, ["home"] = 115, ["pageup"] = 116, ["delete"] = 117,
        ["f4"] = 118, ["end"] = 119, ["f2"] = 120, ["pagedown"] = 121, ["f1"] = 122, ["left"] = 123, ["right"] = 124, ["down"] = 125, ["up"] = 126,
    };

    private ulong Flags()
        => (_held.Contains(Keys.Shift) ? 1UL << 17 : 0) | (_held.Contains(Keys.Ctrl) ? 1UL << 18 : 0)
            | (_held.Contains(Keys.Alt) ? 1UL << 19 : 0) | (_held.Contains(Keys.Meta) ? 1UL << 20 : 0);

    public bool Key(string key, bool down)
    {
        if (!Codes.TryGetValue(key, out ushort code))
            return false;
        if (down)
            _held.Add(key);
        else
            _held.Remove(key);
        nint theEvent = CGEventCreateKeyboardEvent(0, code, down ? (byte)1 : (byte)0);
        if (theEvent != 0)
            CGEventSetFlags(theEvent, Flags());
        return Post(theEvent);
    }

    public bool TypeCharacter(int rune)
    {
        if (rune is '\n' or '\t')
        {
            string name = rune == '\n' ? Keys.Enter : Keys.Tab;
            return Key(name, true) & Key(name, false);
        }
        string text = char.ConvertFromUtf32(rune);
        bool sent = true;
        foreach (byte down in new byte[] { 1, 0 })
        {
            nint theEvent = CGEventCreateKeyboardEvent(0, 0, down);
            if (theEvent == 0)
                return false;
            CGEventSetFlags(theEvent, 0);
            fixed (char* characters = text)
                CGEventKeyboardSetUnicodeString(theEvent, text.Length, characters);
            sent &= Post(theEvent);
        }
        return sent;
    }

    public bool Activate(DesktopWindow window)
    {
        if (window.ProcessId <= 0)
            return false;
        nint pool = objc_autoreleasePoolPush();
        try
        {
            nint running = SendInt(objc_getClass("NSRunningApplication"), sel_registerName("runningApplicationWithProcessIdentifier:"), window.ProcessId);
            if (running != 0)
            {
                Send(running, sel_registerName("unhide"));
                // NSApplicationActivateAllWindows | NSApplicationActivateIgnoringOtherApps
                Send(running, sel_registerName("activateWithOptions:"), 3);
            }
        }
        finally
        {
            objc_autoreleasePoolPop(pool);
        }
        using (MacAccessibility accessibility = new(window.ProcessId))
        {
            accessibility.Raise(window.Title);
            accessibility.BringToFront();
        }
        for (int attempt = 0; attempt < 30; attempt++)
        {
            if (FrontProcess() == window.ProcessId)
                return true;
            Thread.Sleep(30);
        }
        return false;
    }

    // ── Controls ───────────────────────────────────────────────────────

    private MacAccessibility? _last;

    private static bool IsMinimized(int process)
    {
        using MacAccessibility accessibility = new(process);
        return accessibility.HasMinimizedWindow();
    }

    public IReadOnlyList<ScreenControl> Controls(DesktopWindow window)
    {
        // The handles of the last reading stay valid until the next one.
        _last?.Dispose();
        _last = new MacAccessibility(window.ProcessId);
        IReadOnlyList<ScreenControl> controls = _last.Controls(window.Title);
        if (_shown.Contains(window.ProcessId) || controls.Any(control => control.Role == "Document") || !HoldsPages(ProgramPath(window.ProcessId)))
            return controls;
        _shown.Add(window.ProcessId);
        if (!_last.ShowPages(true))
            return controls;
        if (!_atExit)
        {
            _atExit = true;
            AppDomain.CurrentDomain.ProcessExit += (_, _) => HidePages();
        }
        // It builds them now.
        for (int attempt = 0; attempt < 10 && !controls.Any(control => control.Role == "Document"); attempt++)
        {
            Thread.Sleep(200);
            controls = _last.Controls(window.Title);
        }
        return controls;
    }

    // The programs that were asked to show their pages, which costs them some speed: asked back at the end.
    private readonly HashSet<int> _shown = [];
    private bool _atExit;

    private void HidePages()
    {
        foreach (int process in _shown)
        {
            using MacAccessibility accessibility = new(process);
            accessibility.ShowPages(false);
        }
        _shown.Clear();
    }

    /// <summary>Chrome, its relatives and Electron programs carry their engine as "Google Chrome Framework.framework" and such.</summary>
    internal static bool HoldsPages(string program)
    {
        int bundle = program.IndexOf(".app/", StringComparison.Ordinal);
        try { return bundle > 0 && Directory.EnumerateDirectories(program[..(bundle + 5)] + "Contents/Frameworks", "* Framework.framework").Any(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public bool FocusOn(ScreenControl control) => _last?.FocusOn(control) == true;

    public FocusKind Focus(DesktopWindow window)
    {
        using MacAccessibility accessibility = new(window.ProcessId);
        return accessibility.Focus();
    }

    public bool Invoke(ScreenControl control) => _last?.Invoke(control) == true;
    public bool SetValue(ScreenControl control, string value) => _last?.SetValue(control, value) == true;

    // ── Apps ───────────────────────────────────────────────────────────

    public IReadOnlyList<InstalledApp> Apps()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var apps = new List<InstalledApp>();
        foreach (string folder in new[] { "/Applications", "/Applications/Utilities", "/System/Applications", "/System/Applications/Utilities",
                     "/System/Library/CoreServices", Path.Combine(home, "Applications") })
        {
            try
            {
                if (!Directory.Exists(folder))
                    continue;
                foreach (string bundle in Directory.GetDirectories(folder, "*.app"))
                    apps.Add(new InstalledApp(Path.GetFileNameWithoutExtension(bundle), bundle, [bundle]));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        // Safari lives outside these folders on recent systems.
        if (Directory.Exists("/System/Volumes/Preboot/Cryptexes/App/System/Applications/Safari.app") && !apps.Any(app => app.Name == "Safari"))
            apps.Add(new InstalledApp("Safari", "/System/Volumes/Preboot/Cryptexes/App/System/Applications/Safari.app", []));
        return apps;
    }

    public bool Launch(InstalledApp app)
    {
        nint pool = objc_autoreleasePoolPush();
        nint path = Text(app.Path);
        try
        {
            nint url = Send(objc_getClass("NSURL"), sel_registerName("fileURLWithPath:"), path);
            nint workspace = Send(objc_getClass("NSWorkspace"), sel_registerName("sharedWorkspace"));
            return url != 0 && (Send(workspace, sel_registerName("openURL:"), url) & 0xFF) != 0;
        }
        finally
        {
            CFRelease(path);
            objc_autoreleasePoolPop(pool);
        }
    }

    // ── Axiom's own windows (the handles are NSWindow pointers) ────────

    public void Hide(nint ownWindow)
    {
        if (ownWindow != 0)
            Send(ownWindow, sel_registerName("orderOut:"), 0);
    }

    public void ClickThrough(nint ownWindow)
    {
        if (ownWindow != 0)
            Send(ownWindow, sel_registerName("setIgnoresMouseEvents:"), 1);
    }

    public bool Place(nint ownWindow, int x, int y)
    {
        if (ownWindow == 0)
            return false;
        // Cocoa counts upwards from the bottom of the main display.
        SendPoint(ownWindow, sel_registerName("setFrameTopLeftPoint:"), new Point(x, CGDisplayBounds(CGMainDisplayID()).Height - y));
        return true;
    }

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern void SendPoint(nint receiver, nint selector, Point point);

    public bool ExcludeFromCapture(nint ownWindow)
    {
        if (ownWindow == 0)
            return false;
        Send(ownWindow, sel_registerName("setSharingType:"), 0); // NSWindowSharingNone
        return true;
    }
}
