using System.Runtime.InteropServices;
using System.Text;

namespace Axiom.Core.ComputerUse.X11;

/// <summary>An X11 desktop: EWMH window list, XGetImage, XTest input, AT-SPI controls and .desktop files.</summary>
public sealed unsafe class X11Desktop : IDesktop, IDisposable
{
    private const int IsViewable = 2, InputOutput = 1, ShapeBounding = 0, ShapeInput = 2, ZPixmap = 2;
    private const nint AnyType = 0;
    private const uint CoreKeyboard = 0x100;

    private readonly nint _display;
    private readonly nint _root;
    private readonly int _screen;
    private readonly bool _composite, _randr;
    private readonly object _gate = new();
    private readonly Dictionary<string, nint> _atoms = [];
    private readonly Dictionary<string, (byte Code, bool Shift)> _held = [];
    private AtSpi? _atSpi;
    private bool _closed;

    private X11Desktop(nint display)
    {
        _display = display;
        _root = X.XDefaultRootWindow(display);
        _screen = X.XDefaultScreen(display);
        _composite = Try(() => X.XCompositeQueryExtension(display, out _, out _) != 0);
        _randr = NativeLibrary.TryLoad("libXrandr.so.2", out _);
    }

    public static X11Desktop? Open()
    {
        X.XInitThreads();
        nint display = X.XOpenDisplay(0);
        if (display == 0)
            return null;
        X.IgnoreErrorsOf(display);
        if (X.XTestQueryExtension(display, out _, out _, out _, out _) == 0)
        {
            X.XCloseDisplay(display);
            return null;
        }
        return new X11Desktop(display);
    }

    private static bool Try(Func<bool> call)
    {
        try { return call(); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    public bool IsAvailable => true;
    public string Status => "@ComputerUse works on this X11 desktop.";
    public bool IsMac => false;
    public string? Prepare() => null;
    public void Dispose()
    {
        _atSpi?.Dispose();
        ReturnKeys(true);
        _return?.Dispose();
        lock (_gate)
        {
            if (!_closed)
                X.XCloseDisplay(_display);
            _closed = true;
        }
    }

    // ── Properties ─────────────────────────────────────────────────────

    private nint Atom(string name)
        => _atoms.TryGetValue(name, out nint atom) ? atom : _atoms[name] = X.XInternAtom(_display, name, 0);

    /// <summary>A property as longs (format 32) or bytes (format 8).</summary>
    private (nint[] Longs, byte[] Bytes) Property(nint window, string name)
    {
        if (X.XGetWindowProperty(_display, window, Atom(name), 0, 4096, 0, AnyType, out _, out int format, out nint count, out _, out nint data) != 0 || data == 0)
            return ([], []);
        try
        {
            if (format == 32)
            {
                var longs = new nint[(int)count];
                for (int i = 0; i < longs.Length; i++)
                    longs[i] = Marshal.ReadIntPtr(data, i * IntPtr.Size);
                return (longs, []);
            }
            var bytes = new byte[format == 8 ? (int)count : 0];
            if (bytes.Length > 0)
                Marshal.Copy(data, bytes, 0, bytes.Length);
            return ([], bytes);
        }
        finally
        {
            X.XFree(data);
        }
    }

    private string Text(nint window, string name) => Encoding.UTF8.GetString(Property(window, name).Bytes).TrimEnd('\0');

    private readonly record struct Attributes(int X, int Y, int Width, int Height, int Border, int Class, int MapState, bool OverrideRedirect);

    private Attributes? Attribute(nint window)
    {
        byte* raw = stackalloc byte[256];
        if (X.XGetWindowAttributes(_display, window, raw) == 0)
            return null;
        return new(*(int*)raw, *(int*)(raw + 4), *(int*)(raw + 8), *(int*)(raw + 12), *(int*)(raw + 16), *(int*)(raw + 40), *(int*)(raw + 92), *(int*)(raw + 120) != 0);
    }

    private nint[] Children(nint window)
    {
        if (X.XQueryTree(_display, window, out _, out _, out nint children, out uint count) == 0 || children == 0)
            return [];
        try
        {
            var result = new nint[count];
            for (int i = 0; i < result.Length; i++)
                result[i] = Marshal.ReadIntPtr(children, i * IntPtr.Size);
            return result;
        }
        finally
        {
            X.XFree(children);
        }
    }

    private nint Parent(nint window)
    {
        if (X.XQueryTree(_display, window, out _, out nint parent, out nint children, out _) == 0)
            return 0;
        if (children != 0)
            X.XFree(children);
        return parent;
    }

    /// <summary>The application's window inside a window manager's frame.</summary>
    private nint ClientWindow(nint window, int depth = 0)
    {
        if (Property(window, "WM_STATE").Longs.Length > 0)
            return window;
        if (depth < 3)
        {
            foreach (nint child in Children(window).Reverse())
            {
                if (ClientWindow(child, depth + 1) is var found && found != 0)
                    return found;
            }
        }
        return depth == 0 ? window : 0;
    }

    // ── Windows ────────────────────────────────────────────────────────

    private (string[] Classes, int Process) Identity(nint window)
    {
        string[] classes = Text(window, "WM_CLASS").Split('\0', StringSplitOptions.RemoveEmptyEntries);
        nint[] pid = Property(window, "_NET_WM_PID").Longs;
        return (classes, pid.Length > 0 ? (int)pid[0] : 0);
    }

    internal static string ProgramName(int process)
    {
        if (process <= 0)
            return "";
        try
        {
            if (new FileInfo($"/proc/{process}/exe").LinkTarget is { } target)
                return Path.GetFileName(target.Replace(" (deleted)", ""));
            return File.ReadAllText($"/proc/{process}/comm").Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    private DesktopWindow? Describe(nint window)
    {
        if (Attribute(window) is not { } at)
            return null;
        X.XTranslateCoordinates(_display, window, _root, 0, 0, out int x, out int y, out _);
        (string[] classes, int process) = Identity(window);
        if (classes.Length == 0 && process == 0)
        {
            // Menus and tooltips often carry no identity: take it from another window of the same connection.
            nint client = window & ~(nint)0xFFFFF;
            foreach (nint other in Children(_root).Concat(Property(_root, "_NET_CLIENT_LIST").Longs))
            {
                nint inner = ClientWindow(other);
                if ((inner & ~(nint)0xFFFFF) != client)
                    continue;
                (classes, process) = Identity(inner);
                if (classes.Length > 0 || process != 0)
                    break;
            }
        }

        string program = ProgramName(process);
        var names = classes.ToList();
        if (program.Length > 0)
            names.Add(program);
        string title = Text(window, "_NET_WM_NAME");
        if (title.Length == 0)
            title = Text(window, "WM_NAME");
        nint[] state = Property(window, "_NET_WM_STATE").Longs;
        return new DesktopWindow(window, title.Trim(),
            AppCatalog.Display(program.Length > 0 ? program : classes.LastOrDefault() ?? ""), process,
            new Area(x, y, at.Width, at.Height), state.Contains(Atom("_NET_WM_STATE_HIDDEN")) || at.MapState != IsViewable)
        {
            Names = names,
            Switchable = Property(window, "WM_TRANSIENT_FOR").Longs.Length == 0,
        };
    }

    public IReadOnlyList<DesktopWindow> Windows()
    {
        lock (_gate)
        {
            nint[] ids = Property(_root, "_NET_CLIENT_LIST_STACKING").Longs;
            if (ids.Length == 0)
                ids = Property(_root, "_NET_CLIENT_LIST").Longs;
            // Without a window manager that lists them, the mapped children of the root are the windows.
            if (ids.Length == 0)
                ids = Children(_root).Where(id => Attribute(id) is { MapState: IsViewable, Class: InputOutput, OverrideRedirect: false }).Select(id => ClientWindow(id)).ToArray();

            var skipped = new[] { "_NET_WM_WINDOW_TYPE_DESKTOP", "_NET_WM_WINDOW_TYPE_DOCK", "_NET_WM_WINDOW_TYPE_NOTIFICATION", "_NET_WM_WINDOW_TYPE_SPLASH" }
                .Select(Atom).ToHashSet();
            var windows = new List<DesktopWindow>();
            for (int i = ids.Length - 1; i >= 0 && windows.Count < 64; i--)
            {
                if (Property(ids[i], "_NET_WM_WINDOW_TYPE").Longs.Any(skipped.Contains)
                    || Property(ids[i], "_NET_WM_STATE").Longs.Contains(Atom("_NET_WM_STATE_SKIP_TASKBAR")))
                    continue;
                if (Describe(ids[i]) is { } window && window.Bounds is { Width: > 1, Height: > 1 } && window.Title.Length > 0)
                    windows.Add(window);
            }
            return windows;
        }
    }

    public DesktopWindow? FrontWindow()
    {
        lock (_gate)
        {
            nint[] active = Property(_root, "_NET_ACTIVE_WINDOW").Longs;
            nint window = active.Length > 0 ? active[0] : 0;
            // The keyboard may be elsewhere than the window manager's idea of the front: a menu, a password prompt that
            // grabbed it. What has the focus is what receives the keys.
            X.XGetInputFocus(_display, out nint focus, out _);
            if (focus > 1 && focus != _root)
            {
                window = 0; // Keys go to a window that says nothing about itself, so it must not pass as the active one.
                nint walk = focus;
                for (int i = 0; i < 8 && walk != 0 && walk != _root; i++, walk = Parent(walk))
                {
                    if (Text(walk, "WM_CLASS").Length > 0 || Property(walk, "_NET_WM_PID").Longs.Length > 0)
                    {
                        window = walk;
                        break;
                    }
                }
            }
            return window > 1 && window != _root ? Describe(window) : null;
        }
    }

    public DesktopWindow? WindowAt(int x, int y)
    {
        lock (_gate)
        {
            nint[] children = Children(_root);
            for (int i = children.Length - 1; i >= 0; i--)
            {
                if (Attribute(children[i]) is not { MapState: IsViewable, Class: InputOutput } at
                    || !new Area(at.X, at.Y, at.Width + 2 * at.Border, at.Height + 2 * at.Border).Contains(x, y)
                    || !TakesInput(children[i], x - at.X - at.Border, y - at.Y - at.Border))
                    continue;
                return Describe(at.OverrideRedirect ? children[i] : ClientWindow(children[i]));
            }
            return null;
        }
    }

    // Overlays such as a compositor's and Axiom's own pointer let clicks through: their input shape is empty there.
    private bool TakesInput(nint window, int x, int y)
    {
        nint rectangles = X.XShapeGetRectangles(_display, window, ShapeInput, out int count, out _);
        if (rectangles == 0)
            return false;
        try
        {
            for (int i = 0; i < count; i++)
            {
                short* r = (short*)(rectangles + i * 8);
                if (x >= r[0] && y >= r[1] && x < r[0] + (ushort)r[2] && y < r[1] + (ushort)r[3])
                    return true;
            }
            return false;
        }
        finally
        {
            X.XFree(rectangles);
        }
    }

    public Area MonitorOf(DesktopWindow? window)
    {
        lock (_gate)
        {
            var all = new Area(0, 0, X.XDisplayWidth(_display, _screen), X.XDisplayHeight(_display, _screen));
            var monitors = new List<(Area Area, bool Primary)>();
            if (_randr)
            {
                nint list = X.XRRGetMonitors(_display, _root, 1, out int count);
                if (list != 0)
                {
                    for (int i = 0; i < count; i++)
                    {
                        byte* m = (byte*)list + i * 56;
                        monitors.Add((new Area(*(int*)(m + 20), *(int*)(m + 24), *(int*)(m + 28), *(int*)(m + 32)), *(int*)(m + 8) != 0));
                    }
                    X.XRRFreeMonitors(list);
                }
            }
            if (monitors.Count == 0)
                return all;
            if (window is { Bounds: var b })
            {
                int centerX = b.X + b.Width / 2, centerY = b.Y + b.Height / 2;
                foreach (var monitor in monitors.Where(monitor => monitor.Area.Contains(centerX, centerY)))
                    return monitor.Area;
            }
            return monitors.OrderByDescending(monitor => monitor.Primary).First().Area;
        }
    }

    // ── Pictures ───────────────────────────────────────────────────────

    public Picture? Grab(Area area)
    {
        lock (_gate)
        {
            // XGetImage fails when any part lies outside the screen.
            int x = Math.Max(0, area.X), y = Math.Max(0, area.Y);
            int width = Math.Min(area.X + area.Width, X.XDisplayWidth(_display, _screen)) - x;
            int height = Math.Min(area.Y + area.Height, X.XDisplayHeight(_display, _screen)) - y;
            if (width <= 0 || height <= 0 || Read(_root, x, y, width, height) is not { } part)
                return null;
            if (width == area.Width && height == area.Height)
                return part;
            var full = new byte[area.Width * area.Height * 4];
            for (int row = 0; row < height; row++)
                Buffer.BlockCopy(part.Bgra, row * width * 4, full, ((row + y - area.Y) * area.Width + (x - area.X)) * 4, width * 4);
            return new Picture(area.Width, area.Height, full);
        }
    }

    public Picture? GrabWindow(DesktopWindow window)
    {
        lock (_gate)
        {
            if (!_composite || Attribute(window.Id) is not { MapState: IsViewable } at)
                return null;
            // The window keeps its own picture while redirected, also where other windows cover it.
            X.XCompositeRedirectWindow(_display, window.Id, 0);
            try
            {
                X.XSync(_display, 0);
                Thread.Sleep(150);
                nint pixmap = X.XCompositeNameWindowPixmap(_display, window.Id);
                try
                {
                    Picture? picture = Read(pixmap, 0, 0, at.Width, at.Height);
                    return picture != null && !IsOneColour(picture) ? picture : null;
                }
                finally
                {
                    X.XFreePixmap(_display, pixmap);
                }
            }
            finally
            {
                X.XCompositeUnredirectWindow(_display, window.Id, 0);
                X.XFlush(_display);
            }
        }
    }

    private static bool IsOneColour(Picture picture)
    {
        ReadOnlySpan<uint> pixels = MemoryMarshal.Cast<byte, uint>(picture.Bgra);
        return pixels.IndexOfAnyExcept(pixels[pixels.Length / 2]) < 0;
    }

    private Picture? Read(nint drawable, int x, int y, int width, int height)
    {
        nint image = X.XGetImage(_display, drawable, x, y, (uint)width, (uint)height, nuint.MaxValue, ZPixmap);
        if (image == 0)
            return null;
        nint data = Marshal.ReadIntPtr(image, 16);
        try
        {
            int stride = Marshal.ReadInt32(image, 44), bits = Marshal.ReadInt32(image, 48);
            var pixels = new byte[width * height * 4];
            for (int row = 0; row < height; row++)
            {
                byte* source = (byte*)data + (long)row * stride;
                var target = new Span<byte>(pixels, row * width * 4, width * 4);
                if (bits == 32)
                {
                    new ReadOnlySpan<byte>(source, width * 4).CopyTo(target);
                    for (int i = 3; i < target.Length; i += 4)
                        target[i] = 255;
                }
                else if (bits is 24 or 16)
                {
                    for (int i = 0; i < width; i++)
                    {
                        if (bits == 24)
                            (target[i * 4], target[i * 4 + 1], target[i * 4 + 2]) = (source[i * 3], source[i * 3 + 1], source[i * 3 + 2]);
                        else
                        {
                            int value = ((ushort*)source)[i];
                            (target[i * 4], target[i * 4 + 1], target[i * 4 + 2]) = ((byte)((value & 31) << 3), (byte)((value >> 5 & 63) << 2), (byte)((value >> 11) << 3));
                        }
                        target[i * 4 + 3] = 255;
                    }
                }
                else
                    return null;
            }
            return new Picture(width, height, pixels);
        }
        finally
        {
            X.XFree(data);
            X.XFree(image);
        }
    }

    // ── Pointer and keys ───────────────────────────────────────────────

    public (int X, int Y) Cursor()
    {
        lock (_gate)
        {
            X.XQueryPointer(_display, _root, out _, out _, out int x, out int y, out _, out _, out _);
            return (x, y);
        }
    }

    public bool MoveCursor(int x, int y, bool buttonHeld = false) => Send(() => X.XTestFakeMotionEvent(_display, -1, x, y, 0));

    public bool Button(MouseButton button, bool down) => Send(() => X.XTestFakeButtonEvent(_display, button == MouseButton.Left ? 1u : 3u, down ? 1 : 0, 0));

    public void Wheel(int dx, int dy)
    {
        // X reports each wheel step as a press of button 4 (up), 5 (down), 6 (left) or 7 (right).
        foreach ((uint button, int steps) in new[] { (dy > 0 ? 4u : 5u, Math.Abs(dy)), (dx > 0 ? 7u : 6u, Math.Abs(dx)) })
        {
            for (int i = 0; i < Math.Min(steps, 60); i++)
            {
                Send(() => X.XTestFakeButtonEvent(_display, button, 1, 0));
                Send(() => X.XTestFakeButtonEvent(_display, button, 0, 0));
            }
        }
    }

    private bool Send(Func<int> call)
    {
        lock (_gate)
        {
            bool sent = call() != 0;
            X.XFlush(_display);
            return sent;
        }
    }

    internal static nint Keysym(string key) => key switch
    {
        Keys.Ctrl => 0xffe3, Keys.Alt => 0xffe9, Keys.Shift => 0xffe1, Keys.Meta => 0xffeb, Keys.Enter => 0xff0d, Keys.Escape => 0xff1b,
        Keys.Tab => 0xff09, Keys.Space => 0x20, "backspace" => 0xff08, "delete" => 0xffff, "home" => 0xff50, "end" => 0xff57,
        "pageup" => 0xff55, "pagedown" => 0xff56, "up" => 0xff52, "down" => 0xff54, "left" => 0xff51, "right" => 0xff53,
        _ when key.Length > 1 && key[0] == 'f' && int.TryParse(key.AsSpan(1), out int n) && n is >= 1 and <= 12 => 0xffbe + n - 1,
        _ when key.Length == 1 => key[0],
        _ => 0,
    };

    private (int First, int PerKeycode, nint[] Symbols) Mapping()
    {
        X.XDisplayKeycodes(_display, out int min, out int max);
        nint data = X.XGetKeyboardMapping(_display, (byte)min, max - min + 1, out int per);
        var symbols = new nint[(max - min + 1) * per];
        for (int i = 0; i < symbols.Length; i++)
            symbols[i] = Marshal.ReadIntPtr(data, i * IntPtr.Size);
        X.XFree(data);
        return (min, per, symbols);
    }

    private static (byte Code, bool Shift)? Find((int First, int PerKeycode, nint[] Symbols) map, nint symbol)
    {
        for (int shift = 0; shift < Math.Min(2, map.PerKeycode); shift++)
        {
            for (int i = 0; i * map.PerKeycode < map.Symbols.Length; i++)
            {
                if (map.Symbols[i * map.PerKeycode + shift] == symbol)
                    return ((byte)(map.First + i), shift == 1);
            }
        }
        return null;
    }

    public bool Key(string key, bool down)
    {
        lock (_gate)
        {
            (byte Code, bool Shift) found;
            if (down)
            {
                if (Find(Mapping(), Keysym(key)) is not { } at)
                    return false;
                found = _held[key] = at;
            }
            else if (!_held.Remove(key, out found))
                return false;
            return Send(() => X.XTestFakeKeyEvent(_display, found.Code, down ? 1 : 0, 0));
        }
    }

    private static nint Symbol(int rune) => rune switch { '\n' or '\r' => 0xff0d, '\t' => 0xff09, < 0x100 => rune, _ => 0x01000000 | rune };

    public bool TypeCharacter(int rune)
    {
        nint symbol = Symbol(rune);
        lock (_gate)
        {
            // The key table is read for the first layout, so that one is selected while typing.
            byte* state = stackalloc byte[32];
            X.XkbGetState(_display, CoreKeyboard, state);
            byte group = state[0];
            if (group != 0)
                X.XkbLockGroup(_display, CoreKeyboard, 0);
            try
            {
                var map = Mapping();
                if (Find(map, symbol) is { } at)
                {
                    int again = _borrowed.FindIndex(key => key.Code == at.Code);
                    if (again >= 0)
                        Borrow(at.Code, symbol, again);
                    return Press(at.Code, at.Shift);
                }
                if (SpareKey(map) is not { } code)
                    return false;
                SetKey(code, symbol);
                Thread.Sleep(30);
                Borrow(code, symbol, _borrowed.FindIndex(key => key.Code == code));
                return Press(code, false);
            }
            finally
            {
                if (group != 0)
                    X.XkbLockGroup(_display, CoreKeyboard, group);
                X.XFlush(_display);
            }
        }
    }

    // Characters that are not on the keyboard are put on its unused keys, as xdotool does. A program looks a key up when it
    // gets to it, and a busy one gets there late: a key keeps its character until nothing was typed for a while. Chromium
    // also takes a moment to learn a changed keyboard and drops what comes before that, so all changes for a text come
    // first, with one wait.
    private static readonly TimeSpan BorrowFor = TimeSpan.FromSeconds(5);
    private readonly List<(byte Code, nint Symbol, long At)> _borrowed = [];
    private Timer? _return;

    private void Borrow(byte code, nint symbol, int before)
    {
        if (before >= 0)
            _borrowed.RemoveAt(before);
        _borrowed.Add((code, symbol, Environment.TickCount64));
        if (_return == null)
        {
            _return = new Timer(_ => ReturnKeys(false));
            AppDomain.CurrentDomain.ProcessExit += (_, _) => ReturnKeys(true);
        }
        _return.Change(BorrowFor, Timeout.InfiniteTimeSpan);
    }

    public int PrepareTyping(string text)
    {
        lock (_gate)
        {
            var map = Mapping();
            var free = new List<byte>();
            for (int i = map.Symbols.Length / map.PerKeycode - 1; i >= 0; i--)
            {
                if (map.Symbols.AsSpan(i * map.PerKeycode, map.PerKeycode).IndexOfAnyExcept((nint)0) < 0)
                    free.Add((byte)(map.First + i));
            }
            var missing = new List<nint>();
            var inUse = new HashSet<byte>(); // Borrowed for an earlier text and needed again.
            int length = 0;
            foreach (System.Text.Rune rune in text.EnumerateRunes())
            {
                nint symbol = Symbol(rune.Value);
                if (Find(map, symbol) is { } at)
                {
                    if (_borrowed.Any(key => key.Code == at.Code) && !inUse.Contains(at.Code))
                    {
                        if (missing.Count >= free.Count + _borrowed.Count - inUse.Count)
                            break;
                        inUse.Add(at.Code);
                    }
                }
                else if (!missing.Contains(symbol))
                {
                    if (missing.Count >= free.Count + _borrowed.Count - inUse.Count)
                        break;
                    missing.Add(symbol);
                }
                length += rune.Utf16SequenceLength;
            }
            if (missing.Count > free.Count)
            {
                List<(byte Code, nint Symbol, long At)> oldest = _borrowed.Where(key => !inUse.Contains(key.Code)).Take(missing.Count - free.Count).ToList();
                Thread.Sleep((int)Math.Clamp(oldest[^1].At + 1000 - Environment.TickCount64, 0, 1000));
                free.AddRange(oldest.Select(key => key.Code));
            }
            for (int i = 0; i < missing.Count; i++)
            {
                SetKey(free[i], missing[i]);
                Borrow(free[i], missing[i], _borrowed.FindIndex(key => key.Code == free[i]));
            }
            if (missing.Count > 0)
                Thread.Sleep(400);
            // No key is free at all: the character itself says that it cannot be typed.
            return length == 0 ? text.Length : length;
        }
    }

    private byte? SpareKey((int First, int PerKeycode, nint[] Symbols) map)
    {
        for (int i = map.Symbols.Length / map.PerKeycode - 1; i >= 0; i--)
        {
            if (map.Symbols.AsSpan(i * map.PerKeycode, map.PerKeycode).IndexOfAnyExcept((nint)0) < 0)
                return (byte)(map.First + i);
        }
        if (_borrowed.Count == 0)
            return null;
        // All in use: the one that was pressed longest ago, once the program had its time.
        Thread.Sleep((int)Math.Clamp(_borrowed[0].At + 1000 - Environment.TickCount64, 0, 1000));
        return _borrowed[0].Code;
    }

    private void SetKey(byte code, nint symbol)
    {
        nint* both = stackalloc nint[] { symbol, symbol };
        X.XChangeKeyboardMapping(_display, code, 2, both, 1);
        X.XSync(_display, 0);
    }

    private void ReturnKeys(bool ending)
    {
        lock (_gate)
        {
            // Something was typed while this waited for its turn.
            if (_closed || !ending && _borrowed.Count > 0 && Environment.TickCount64 - _borrowed[^1].At < BorrowFor.TotalMilliseconds - 200)
                return;
            if (_borrowed.Count == 0)
                return;
            var map = Mapping();
            foreach ((byte code, nint symbol, _) in _borrowed)
            {
                // Another keyboard layout chosen meanwhile may use this key itself.
                if (map.Symbols[(code - map.First) * map.PerKeycode] == symbol)
                    SetKey(code, 0);
            }
            _borrowed.Clear();
        }
    }

    private bool Press(byte code, bool shift)
    {
        byte shiftCode = shift && Find(Mapping(), 0xffe1) is { } at ? at.Code : (byte)0;
        if (shiftCode != 0)
            Send(() => X.XTestFakeKeyEvent(_display, shiftCode, 1, 0));
        bool sent = Send(() => X.XTestFakeKeyEvent(_display, code, 1, 0));
        sent &= Send(() => X.XTestFakeKeyEvent(_display, code, 0, 0));
        if (shiftCode != 0)
            Send(() => X.XTestFakeKeyEvent(_display, shiftCode, 0, 0));
        return sent;
    }

    public bool Activate(DesktopWindow window)
    {
        lock (_gate)
        {
            // The request a taskbar makes (source 2); the window manager restores and raises the window.
            byte* e = stackalloc byte[192];
            new Span<byte>(e, 192).Clear();
            *(int*)e = 33; // ClientMessage
            *(nint*)(e + 32) = window.Id;
            *(nint*)(e + 40) = Atom("_NET_ACTIVE_WINDOW");
            *(int*)(e + 48) = 32;
            *(nint*)(e + 56) = 2;
            X.XSendEvent(_display, _root, 0, (1 << 19) | (1 << 20), e);
            if (Property(_root, "_NET_SUPPORTING_WM_CHECK").Longs.Length == 0)
            {
                X.XRaiseWindow(_display, window.Id);
                X.XSetInputFocus(_display, window.Id, 2, 0);
            }
            X.XFlush(_display);
        }
        for (int attempt = 0; attempt < 12; attempt++)
        {
            if (FrontWindow()?.Id == window.Id)
                return true;
            Thread.Sleep(30);
        }
        return false;
    }

    // ── Controls and apps ──────────────────────────────────────────────

    private AtSpi Accessibility => _atSpi ??= new AtSpi();

    public IReadOnlyList<ScreenControl> Controls(DesktopWindow window)
    {
        nint[] shadow; // Left, right, top, bottom.
        lock (_gate)
            shadow = Property(window.Id, "_GTK_FRAME_EXTENTS").Longs;
        return Accessibility.Controls(window, null, shadow.Length == 4 ? ((int)shadow[0], (int)shadow[2]) : default);
    }
    public FocusKind Focus(DesktopWindow window) => Accessibility.Focus(window);
    public bool Invoke(ScreenControl control) => Accessibility.Invoke(control);
    public bool FocusOn(ScreenControl control) => Accessibility.FocusOn(control);
    public bool SetValue(ScreenControl control, string value) => Accessibility.SetValue(control, value);
    public IReadOnlyList<InstalledApp> Apps() => DesktopEntries.Read(DesktopEntries.Folders());
    public bool Launch(InstalledApp app) => DesktopEntries.Launch(app);

    // ── Axiom's own windows ────────────────────────────────────────────

    public void Hide(nint ownWindow)
    {
        if (ownWindow == 0)
            return;
        // The toolkit's own request may still wait in its buffer; withdrawing twice does no harm. The window
        // manager acts on it later, so wait until it has let go of the window.
        lock (_gate)
        {
            X.XWithdrawWindow(_display, ownWindow, _screen);
            X.XSync(_display, 0);
        }
        for (int tries = 0, gone = 0; tries < 50 && gone < 3; tries++)
        {
            Thread.Sleep(15);
            gone = Windows().Any(window => window.Id == ownWindow) ? 0 : gone + 1;
        }
    }

    public void Overlay(nint ownWindow)
    {
        // XSetWindowAttributes, of which only override_redirect (at 88) is read for this mask.
        byte* attributes = stackalloc byte[112];
        new Span<byte>(attributes, 112).Clear();
        *(int*)(attributes + 88) = 1;
        lock (_gate)
        {
            X.XChangeWindowAttributes(_display, ownWindow, 1 << 9, attributes);
            X.XSync(_display, 0);
        }
    }

    /// <summary>Nothing else keeps an override-redirect window above the others.</summary>
    public bool Place(nint ownWindow, int x, int y)
    {
        lock (_gate)
        {
            X.XRaiseWindow(_display, ownWindow);
            X.XFlush(_display);
        }
        return false;
    }

    public void ClickThrough(nint ownWindow)
    {
        if (ownWindow == 0)
            return;
        lock (_gate)
        {
            X.XShapeCombineRectangles(_display, ownWindow, ShapeInput, 0, 0, 0, 0, 0, 0);
            X.XFlush(_display);
        }
    }

    /// <summary>X11 has no way to leave a window out of a screenshot.</summary>
    public bool ExcludeFromCapture(nint ownWindow) => false;

    public bool Composited
    {
        get { lock (_gate) return X.XGetSelectionOwner(_display, Atom("_NET_WM_CM_S" + _screen)) != 0; }
    }

    public void Shape(nint ownWindow, IReadOnlyList<Area> parts)
    {
        short* rectangles = stackalloc short[parts.Count * 4];
        for (int i = 0; i < parts.Count; i++)
            (rectangles[i * 4], rectangles[i * 4 + 1], rectangles[i * 4 + 2], rectangles[i * 4 + 3]) = ((short)parts[i].X, (short)parts[i].Y, (short)parts[i].Width, (short)parts[i].Height);
        lock (_gate)
        {
            X.XShapeCombineRectangles(_display, ownWindow, ShapeBounding, 0, 0, (nint)rectangles, parts.Count, 0, 0);
            X.XFlush(_display);
        }
    }
}
