using System.Runtime.InteropServices;

namespace Axiom.Core.ComputerUse.X11;

/// <summary>libX11 and its extensions, 64-bit Linux only. A C long is as wide as nint there.</summary>
internal static unsafe partial class X
{
    private const string LibX = "libX11.so.6", LibTst = "libXtst.so.6", LibExt = "libXext.so.6", LibRandr = "libXrandr.so.2", LibComposite = "libXcomposite.so.1";

    [DllImport(LibX)] public static extern int XInitThreads();
    [DllImport(LibX)] public static extern nint XOpenDisplay(nint name);
    [DllImport(LibX)] public static extern int XCloseDisplay(nint display);
    [DllImport(LibX)] public static extern nint XDefaultRootWindow(nint display);
    [DllImport(LibX)] public static extern int XDefaultScreen(nint display);
    [DllImport(LibX)] public static extern int XDisplayWidth(nint display, int screen);
    [DllImport(LibX)] public static extern int XDisplayHeight(nint display, int screen);
    [DllImport(LibX)] public static extern nint XInternAtom(nint display, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int onlyIfExists);
    [DllImport(LibX)] public static extern int XGetWindowProperty(nint display, nint window, nint property, nint offset, nint length, int delete, nint requiredType,
        out nint type, out int format, out nint count, out nint bytesAfter, out nint data);
    [DllImport(LibX)] public static extern int XFree(nint data);
    [DllImport(LibX)] public static extern int XQueryTree(nint display, nint window, out nint root, out nint parent, out nint children, out uint count);
    [DllImport(LibX)] public static extern int XGetWindowAttributes(nint display, nint window, byte* attributes);
    [DllImport(LibX)] public static extern int XTranslateCoordinates(nint display, nint from, nint to, int x, int y, out int toX, out int toY, out nint child);
    [DllImport(LibX)] public static extern int XQueryPointer(nint display, nint window, out nint root, out nint child, out int rootX, out int rootY, out int x, out int y, out uint mask);
    [DllImport(LibX)] public static extern int XFlush(nint display);
    [DllImport(LibX)] public static extern int XSync(nint display, int discard);
    [DllImport(LibX)] public static extern nint XGetImage(nint display, nint drawable, int x, int y, uint width, uint height, nuint planes, int format);
    [DllImport(LibX)] public static extern nint XSetErrorHandler(delegate* unmanaged<nint, nint, int> handler);
    [DllImport(LibX)] public static extern int XGetInputFocus(nint display, out nint focus, out int revertTo);
    [DllImport(LibX)] public static extern int XSetInputFocus(nint display, nint window, int revertTo, nint time);
    [DllImport(LibX)] public static extern int XRaiseWindow(nint display, nint window);
    [DllImport(LibX)] public static extern int XChangeWindowAttributes(nint display, nint window, nuint mask, byte* attributes);
    [DllImport(LibX)] public static extern int XChangeProperty(nint display, nint window, nint property, nint type, int format, int mode, nint* data, int count);
    [DllImport(LibX)] public static extern int XUnmapWindow(nint display, nint window);
    [DllImport(LibX)] public static extern int XWithdrawWindow(nint display, nint window, int screen);
    [DllImport(LibX)] public static extern int XSendEvent(nint display, nint window, int propagate, nint mask, byte* xevent);
    [DllImport(LibX)] public static extern int XDisplayKeycodes(nint display, out int min, out int max);
    [DllImport(LibX)] public static extern nint XGetKeyboardMapping(nint display, byte first, int count, out int perKeycode);
    [DllImport(LibX)] public static extern int XChangeKeyboardMapping(nint display, int first, int perKeycode, nint* keysyms, int count);
    [DllImport(LibX)] public static extern nint XGetSelectionOwner(nint display, nint selection);
    [DllImport(LibX)] public static extern int XFreePixmap(nint display, nint pixmap);
    [DllImport(LibX)] public static extern int XkbGetState(nint display, uint device, byte* state);
    [DllImport(LibX)] public static extern int XkbLockGroup(nint display, uint device, uint group);

    [DllImport(LibTst)] public static extern int XTestQueryExtension(nint display, out int eventBase, out int errorBase, out int major, out int minor);
    [DllImport(LibTst)] public static extern int XTestFakeMotionEvent(nint display, int screen, int x, int y, nint delay);
    [DllImport(LibTst)] public static extern int XTestFakeButtonEvent(nint display, uint button, int isPress, nint delay);
    [DllImport(LibTst)] public static extern int XTestFakeKeyEvent(nint display, uint keycode, int isPress, nint delay);

    [DllImport(LibExt)] public static extern nint XShapeGetRectangles(nint display, nint window, int kind, out int count, out int ordering);
    [DllImport(LibExt)] public static extern void XShapeCombineRectangles(nint display, nint window, int kind, int x, int y, nint rectangles, int count, int operation, int ordering);

    [DllImport(LibRandr)] public static extern nint XRRGetMonitors(nint display, nint window, int active, out int count);
    [DllImport(LibRandr)] public static extern void XRRFreeMonitors(nint monitors);

    [DllImport(LibComposite)] public static extern int XCompositeQueryExtension(nint display, out int eventBase, out int errorBase);
    [DllImport(LibComposite)] public static extern void XCompositeRedirectWindow(nint display, nint window, int update);
    [DllImport(LibComposite)] public static extern void XCompositeUnredirectWindow(nint display, nint window, int update);
    [DllImport(LibComposite)] public static extern nint XCompositeNameWindowPixmap(nint display, nint window);

    // ── Errors ─────────────────────────────────────────────────────────
    // Without a handler Xlib ends the whole program when a window closes between two calls.

    private static readonly HashSet<nint> Ours = [];
    private static nint _previousHandler;

    public static void IgnoreErrorsOf(nint display)
    {
        lock (Ours)
        {
            Ours.Add(display);
            nint previous = XSetErrorHandler(&OnError);
            if (previous != (nint)(delegate* unmanaged<nint, nint, int>)&OnError)
                _previousHandler = previous;
        }
    }

    [UnmanagedCallersOnly]
    private static int OnError(nint display, nint error)
    {
        // Other connections (the UI toolkit's) keep their own handler.
        lock (Ours)
        {
            if (!Ours.Contains(display) && _previousHandler != 0)
                return ((delegate* unmanaged<nint, nint, int>)_previousHandler)(display, error);
        }
        return 0;
    }
}
