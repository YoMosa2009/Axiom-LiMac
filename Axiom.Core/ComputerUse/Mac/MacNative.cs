using System.Runtime.InteropServices;

namespace Axiom.Core.ComputerUse.Mac;

/// <summary>CoreFoundation, CoreGraphics, ApplicationServices and the Objective-C runtime, 64-bit macOS.</summary>
internal static unsafe class Native
{
    private const string CF = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string CG = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string AS = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string Proc = "/usr/lib/libproc.dylib";

    [StructLayout(LayoutKind.Sequential)] public struct Point(double x, double y) { public double X = x, Y = y; }
    [StructLayout(LayoutKind.Sequential)] public struct Rect(double x, double y, double width, double height) { public double X = x, Y = y, Width = width, Height = height; }

    [DllImport(CF)] public static extern void CFRelease(nint value);
    [DllImport(CF)] public static extern nint CFHash(nint value);
    [DllImport(CF)] public static extern nint CFRetain(nint value);
    [DllImport(CF)] public static extern nint CFStringCreateWithCharacters(nint allocator, char* characters, nint length);
    [DllImport(CF)] public static extern nint CFStringGetLength(nint text);
    [DllImport(CF)] public static extern void CFStringGetCharacters(nint text, Range range, char* buffer);
    [DllImport(CF)] public static extern nint CFGetTypeID(nint value);
    [DllImport(CF)] public static extern nint CFStringGetTypeID();
    [DllImport(CF)] public static extern nint CFBooleanGetTypeID();
    [DllImport(CF)] public static extern nint CFNumberGetTypeID();
    [DllImport(CF)] public static extern nint CFURLGetTypeID();
    [DllImport(CF)] public static extern nint CFURLGetString(nint url);
    [DllImport(CF)] public static extern byte CFBooleanGetValue(nint value);
    [DllImport(CF)] public static extern byte CFNumberGetValue(nint number, nint type, void* value);
    [DllImport(CF)] public static extern nint CFArrayGetCount(nint array);
    [DllImport(CF)] public static extern nint CFArrayGetValueAtIndex(nint array, nint index);
    [DllImport(CF)] public static extern nint CFDictionaryGetValue(nint dictionary, nint key);
    [DllImport(CF)] public static extern nint CFDictionaryCreate(nint allocator, nint* keys, nint* values, nint count, nint keyCallbacks, nint valueCallbacks);
    [DllImport(CF)] public static extern nint CFDataGetBytePtr(nint data);

    [StructLayout(LayoutKind.Sequential)] public struct Range(nint location, nint length) { public nint Location = location, Length = length; }

    [DllImport(CG)] public static extern nint CGWindowListCopyWindowInfo(uint options, uint relativeTo);
    [DllImport(CG)] public static extern nint CGWindowListCreateImage(Rect bounds, uint options, uint window, uint imageOptions);
    [DllImport(CG)] public static extern byte CGRectMakeWithDictionaryRepresentation(nint dictionary, out Rect rect);
    [DllImport(CG)] public static extern nint CGImageGetWidth(nint image);
    [DllImport(CG)] public static extern nint CGImageGetHeight(nint image);
    [DllImport(CG)] public static extern void CGImageRelease(nint image);
    [DllImport(CG)] public static extern nint CGColorSpaceCreateDeviceRGB();
    [DllImport(CG)] public static extern nint CGBitmapContextCreate(void* data, nint width, nint height, nint bitsPerComponent, nint bytesPerRow, nint space, uint info);
    [DllImport(CG)] public static extern void CGContextDrawImage(nint context, Rect rect, nint image);
    [DllImport(CG)] public static extern void CGContextRelease(nint context);
    [DllImport(CG)] public static extern uint CGMainDisplayID();
    [DllImport(CG)] public static extern Rect CGDisplayBounds(uint display);
    [DllImport(CG)] public static extern int CGGetDisplaysWithPoint(Point point, uint max, uint* displays, out uint count);

    [DllImport(CG)] public static extern nint CGEventCreate(nint source);
    [DllImport(CG)] public static extern Point CGEventGetLocation(nint theEvent);
    [DllImport(CG)] public static extern nint CGEventCreateMouseEvent(nint source, uint type, Point position, uint button);
    [DllImport(CG)] public static extern nint CGEventCreateKeyboardEvent(nint source, ushort key, byte down);
    [DllImport(CG)] public static extern nint CGEventCreateScrollWheelEvent2(nint source, uint units, uint wheels, int wheel1, int wheel2, int wheel3);
    [DllImport(CG)] public static extern void CGEventKeyboardSetUnicodeString(nint theEvent, nint length, char* text);
    [DllImport(CG)] public static extern void CGEventSetFlags(nint theEvent, ulong flags);
    [DllImport(CG)] public static extern void CGEventSetIntegerValueField(nint theEvent, uint field, long value);
    [DllImport(CG)] public static extern void CGEventPost(uint tap, nint theEvent);

    [DllImport(CG)] public static extern byte CGPreflightScreenCaptureAccess();
    [DllImport(CG)] public static extern byte CGRequestScreenCaptureAccess();

    [DllImport(AS)] public static extern byte AXIsProcessTrustedWithOptions(nint options);
    [DllImport(AS)] public static extern nint AXUIElementCreateApplication(int process);
    [DllImport(AS)] public static extern int AXUIElementCopyAttributeValue(nint element, nint attribute, out nint value);
    [DllImport(AS)] public static extern int AXUIElementSetAttributeValue(nint element, nint attribute, nint value);
    [DllImport(AS)] public static extern int AXUIElementPerformAction(nint element, nint action);
    [DllImport(AS)] public static extern int AXUIElementSetMessagingTimeout(nint element, float seconds);
    [DllImport(AS)] public static extern byte AXValueGetValue(nint value, uint type, void* result);

    [DllImport(Proc)] public static extern int proc_pidpath(int process, byte* buffer, uint size);

    [DllImport(ObjC)] public static extern nint objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(ObjC)] public static extern nint sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(ObjC)] public static extern nint objc_autoreleasePoolPush();
    [DllImport(ObjC)] public static extern void objc_autoreleasePoolPop(nint pool);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern nint Send(nint receiver, nint selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern nint Send(nint receiver, nint selector, nint argument);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] public static extern nint SendInt(nint receiver, nint selector, int argument);

    public static nint Text(string value)
    {
        fixed (char* characters = value)
            return CFStringCreateWithCharacters(0, characters, value.Length);
    }

    public static string Read(nint text)
    {
        if (text == 0 || CFGetTypeID(text) != CFStringGetTypeID())
            return "";
        int length = (int)Math.Min(CFStringGetLength(text), 4096);
        var characters = new char[length];
        fixed (char* buffer = characters)
            CFStringGetCharacters(text, new Range(0, length), buffer);
        return new string(characters);
    }

    public static long Number(nint number)
    {
        long value = 0;
        if (number != 0 && CFGetTypeID(number) == CFNumberGetTypeID())
            CFNumberGetValue(number, 4, &value); // kCFNumberSInt64Type
        return value;
    }
}
