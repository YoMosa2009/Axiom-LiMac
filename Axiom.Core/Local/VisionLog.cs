using System.Reflection;
using System.Runtime.InteropServices;
using LLama.Native;
using Malx_AI;

namespace Axiom.Core.Local;

/// <summary>
/// The picture library (mtmd) writes the whole prompt to the error output unless it is given another place for its log.
/// On Linux the desktop keeps that output in the system's journal, where a chat must never end up. LLamaSharp does not
/// offer this setting, so the library is called directly. Warnings and errors go to Axiom's own log.
/// </summary>
internal static class VisionLog
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Receive(int level, nint text, nint data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Set(Receive receive, nint data);

    private static readonly Receive Keep = OnMessage; // held here, because native code keeps calling it
    private static bool _set;

    /// <summary>Call before a projector is loaded. Throws when the log cannot be redirected: then no pictures.</summary>
    public static void Redirect()
    {
        if (_set)
            return;
        MtmdContextParams.Default(); // LLamaSharp loads the library with the first call into it
        object? handle = typeof(NativeApi).GetField("_loadedMtmdHandle", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null);
        if (handle is not nint library || library == 0)
            throw new InvalidOperationException("The picture library is not available.");
        foreach (string name in new[] { "mtmd_log_set", "mtmd_helper_log_set" })
            Marshal.GetDelegateForFunctionPointer<Set>(NativeLibrary.GetExport(library, name))(Keep, 0);
        _set = true;
    }

    private static void OnMessage(int level, nint text, nint data)
    {
        try
        {
            if (level is 3 or 4 && Marshal.PtrToStringUTF8(text) is { Length: > 0 } message) // GGML_LOG_LEVEL_WARN, _ERROR
                _ = BackendLogService.LogEventAsync("LocalVision", message.Trim());
        }
        catch
        {
            // Never throw into native code.
        }
    }
}
