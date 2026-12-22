using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Axiom.Desktop.Views;

/// <summary>
/// WKWebView, through the Objective-C runtime. The same layers: WKContentRuleList, WebRTC off, a WKWebsiteDataStore
/// proxy that leads nowhere (macOS 14 and later), no preconnect and no script message handler.
/// </summary>
internal static partial class CanvasGuard
{
    private static IntPtr _ruleList;
    private static TaskCompletionSource<IntPtr>? _compiling;

    [SupportedOSPlatform("macos")]
    private static async Task<string?> InstallMacAsync(IntPtr view)
    {
        if (view == IntPtr.Zero)
            return "the web view gave no handle";
        NativeLibrary.Load("/System/Library/Frameworks/WebKit.framework/WebKit");
        IntPtr network = NativeLibrary.Load("/System/Library/Frameworks/Network.framework/Network");
        if (!OperatingSystem.IsMacOSVersionAtLeast(14))
            return "blocking connections needs macOS 14 or later";

        if (RestrictMac(view, network) is { } refusal)
            return refusal;
        IntPtr content = Send(Send(view, "configuration"), "userContentController");

        if (_ruleList == IntPtr.Zero)
            _ruleList = await CompileMacRulesAsync();
        Send(content, "addContentRuleList:", _ruleList);
        return null;
    }

    [SupportedOSPlatform("macos")]
    private static unsafe string? RestrictMac(IntPtr view, IntPtr network)
    {
        IntPtr configuration = Send(view, "configuration");
        IntPtr content = Send(configuration, "userContentController");
        IntPtr preferences = Send(configuration, "preferences");
        IntPtr store = Send(configuration, "websiteDataStore");
        if (content == IntPtr.Zero || preferences == IntPtr.Zero || store == IntPtr.Zero)
            return "the web view has no configuration to lock down";

        // WebKit keeps the WebRTC switch out of its public interface, so it is asked for first and read back.
        if (!Responds(preferences, "_setPeerConnectionEnabled:") || !Responds(preferences, "_peerConnectionEnabled"))
            return "WebRTC cannot be switched off on this macOS";
        SendBool(preferences, "_setPeerConnectionEnabled:", 0);
        if (SendGetBool(preferences, "_peerConnectionEnabled") != 0)
            return "WebRTC could not be switched off";
        SendBool(preferences, "setJavaScriptCanOpenWindowsAutomatically:", 0);

        // <link rel="preconnect"> asks neither the content rules nor the proxy here and opened a connection in the
        // attack test. WebKit offers no switch in Objective-C, only this one, and WKPreferences is the object it takes.
        IntPtr webKit = NativeLibrary.Load("/System/Library/Frameworks/WebKit.framework/WebKit");
        if (!NativeLibrary.TryGetExport(webKit, "WKPreferencesSetBoolValueForKeyForTesting", out IntPtr setSwitch))
            return "early connections cannot be switched off on this macOS";
        IntPtr key = ((delegate* unmanaged<byte*, IntPtr>)NativeLibrary.GetExport(webKit, "WKStringCreateWithUTF8CString"))(Utf8("LinkPreconnect"));
        ((delegate* unmanaged<IntPtr, byte, IntPtr, void>)setSwitch)(preferences, 0, key);
        if (NativeLibrary.TryGetExport(webKit, "WKPreferencesGetBoolValueForKeyForTesting", out IntPtr getSwitch)
            && ((delegate* unmanaged<IntPtr, IntPtr, byte>)getSwitch)(preferences, key) != 0)
            return "early connections could not be switched off";

        if (!Responds(store, "setProxyConfigurations:"))
            return "this macOS cannot block connections";
        var endpoint = (delegate* unmanaged<byte*, byte*, IntPtr>)NativeLibrary.GetExport(network, "nw_endpoint_create_host");
        var connect = (delegate* unmanaged<IntPtr, IntPtr, IntPtr>)NativeLibrary.GetExport(network, "nw_proxy_config_create_http_connect");
        IntPtr proxy = connect(endpoint(Utf8("127.0.0.1"), Utf8("1")), IntPtr.Zero);
        if (proxy == IntPtr.Zero)
            return "this macOS cannot block connections";
        Send(store, "setProxyConfigurations:", Send(Class("NSArray"), "arrayWithObject:", proxy));

        Send(content, "removeAllScriptMessageHandlers");
        Send(content, "removeAllUserScripts");
        return null;
    }

    [SupportedOSPlatform("macos")]
    private static Task<IntPtr> CompileMacRulesAsync()
    {
        var done = _compiling = new TaskCompletionSource<IntPtr>(TaskCreationOptions.RunContinuationsAsynchronously);
        IntPtr ruleStore = Send(Class("WKContentRuleListStore"), "defaultStore");
        Send(ruleStore, "compileContentRuleListForIdentifier:encodedContentRuleList:completionHandler:",
            Text(RuleName), Text(Rules), CompletionBlock());
        return done.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    // An Objective-C block that captures nothing: void (^)(WKContentRuleList *, NSError *).
    [StructLayout(LayoutKind.Sequential)]
    private struct Block
    {
        public IntPtr Isa;
        public int Flags, Reserved;
        public IntPtr Invoke, Descriptor;
    }

    [SupportedOSPlatform("macos")]
    private static unsafe IntPtr CompletionBlock()
    {
        const int global = 1 << 28;
        IntPtr system = NativeLibrary.Load("/usr/lib/libSystem.dylib");
        ulong* descriptor = (ulong*)NativeMemory.Alloc(2, sizeof(ulong));
        descriptor[0] = 0;
        descriptor[1] = (ulong)sizeof(Block);
        var block = (Block*)NativeMemory.Alloc((nuint)sizeof(Block));
        *block = new Block
        {
            Isa = NativeLibrary.GetExport(system, "_NSConcreteGlobalBlock"),
            Flags = global,
            Invoke = (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&RulesCompiled,
            Descriptor = (IntPtr)descriptor,
        };
        return (IntPtr)block; // Kept for the life of the app; compiled once.
    }

    [UnmanagedCallersOnly]
    private static unsafe void RulesCompiled(IntPtr block, IntPtr list, IntPtr error)
    {
        if (list == IntPtr.Zero)
            _compiling?.TrySetException(new NotSupportedException("the content rules did not compile"));
        else
            _compiling?.TrySetResult(objc_retain(list));
    }

    private static unsafe IntPtr Text(string value) => Send(Class("NSString"), "stringWithUTF8String:", (IntPtr)Utf8(value));
    private static IntPtr Class(string name) => objc_getClass(name) is var found && found != IntPtr.Zero ? found : throw new NotSupportedException("no " + name);
    private static bool Responds(IntPtr target, string selector) => SendSelector(target, sel_registerName("respondsToSelector:"), sel_registerName(selector)) != 0;
    private static IntPtr Send(IntPtr target, string selector) => objc_msgSend(target, sel_registerName(selector));
    private static IntPtr Send(IntPtr target, string selector, IntPtr a) => objc_msgSend(target, sel_registerName(selector), a);
    private static IntPtr Send(IntPtr target, string selector, IntPtr a, IntPtr b, IntPtr c) => objc_msgSend(target, sel_registerName(selector), a, b, c);
    private static void SendBool(IntPtr target, string selector, byte value) => objc_msgSendBool(target, sel_registerName(selector), value);
    private static byte SendGetBool(IntPtr target, string selector) => objc_msgSendGetBool(target, sel_registerName(selector));

    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    [LibraryImport(ObjC, StringMarshalling = StringMarshalling.Utf8)] private static partial IntPtr objc_getClass(string name);
    [LibraryImport(ObjC, StringMarshalling = StringMarshalling.Utf8)] private static partial IntPtr sel_registerName(string name);
    [LibraryImport(ObjC)] private static partial IntPtr objc_retain(IntPtr value);
    [LibraryImport(ObjC)] private static partial IntPtr objc_msgSend(IntPtr target, IntPtr selector);
    [LibraryImport(ObjC)] private static partial IntPtr objc_msgSend(IntPtr target, IntPtr selector, IntPtr a);
    [LibraryImport(ObjC)] private static partial IntPtr objc_msgSend(IntPtr target, IntPtr selector, IntPtr a, IntPtr b, IntPtr c);
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")] private static partial void objc_msgSendBool(IntPtr target, IntPtr selector, byte value);
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")] private static partial byte objc_msgSendGetBool(IntPtr target, IntPtr selector);
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")] private static partial byte SendSelector(IntPtr target, IntPtr selector, IntPtr argument);
}
