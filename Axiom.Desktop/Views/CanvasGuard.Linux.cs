using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Malx_AI;

namespace Axiom.Desktop.Views;

/// <summary>WebKitGTK 4.1 and WPE WebKit 2.0. Their functions are looked up by name; a missing one fails the guard.</summary>
internal static partial class CanvasGuard
{
    private const int CustomProxy = 2; // WEBKIT_NETWORK_PROXY_MODE_CUSTOM
    private const string NowhereProxy = "http://127.0.0.1:1";

    private static IntPtr _filter;

    [SupportedOSPlatform("linux")]
    private static async Task<string?> InstallLinuxAsync(IntPtr view, bool wpe)
    {
        if (view == IntPtr.Zero)
            return "the web view gave no handle";
        IntPtr library = NativeLibrary.Load(wpe ? "libWPEWebKit-2.0.so.1" : "libwebkit2gtk-4.1.so.0");
        IntPtr F(string name) => NativeLibrary.TryGetExport(library, name, out IntPtr address)
            ? address
            : throw new NotSupportedException("this WebKit has no " + name);

        // GTK may be used only on its own thread, which runs the default main loop; WPE runs on it too.
        await OnMainLoopAsync(() => Restrict(view, wpe, F));
        if (_filter == IntPtr.Zero)
            _filter = await CompileRulesAsync(F);
        await OnMainLoopAsync(() => AddRules(view, F));
        return null;
    }

    [SupportedOSPlatform("linux")]
    private static unsafe void AddRules(IntPtr view, Func<string, IntPtr> F)
    {
        var content = ((delegate* unmanaged<IntPtr, IntPtr>)F("webkit_web_view_get_user_content_manager"))(view);
        ((delegate* unmanaged<IntPtr, IntPtr, void>)F("webkit_user_content_manager_add_filter"))(content, _filter);
    }

    [SupportedOSPlatform("linux")]
    private static unsafe void Restrict(IntPtr view, bool wpe, Func<string, IntPtr> F)
    {
        var settings = ((delegate* unmanaged<IntPtr, IntPtr>)F("webkit_web_view_get_settings"))(view);
        if (settings == IntPtr.Zero)
            throw new NotSupportedException("the web view has no settings");
        void Off(string name) => ((delegate* unmanaged<IntPtr, int, void>)F("webkit_settings_set_" + name))(settings, 0);
        foreach (string name in new[]
        {
            "enable_webrtc", "enable_media_stream", "enable_dns_prefetching", "enable_developer_extras",
            "allow_file_access_from_file_urls", "allow_universal_access_from_file_urls", "javascript_can_open_windows_automatically",
            "javascript_can_access_clipboard",
        })
            Off(name);
        if (((delegate* unmanaged<IntPtr, int>)F("webkit_settings_get_enable_webrtc"))(settings) != 0)
            throw new NotSupportedException("WebRTC could not be switched off");

        // Nothing leaves through the network stack, also what asks neither the policy nor the content rules.
        var proxy = ((delegate* unmanaged<byte*, IntPtr, IntPtr>)F("webkit_network_proxy_settings_new"))(Utf8(NowhereProxy), IntPtr.Zero);
        if (proxy == IntPtr.Zero)
            throw new NotSupportedException("no proxy settings");
        IntPtr owner = ((delegate* unmanaged<IntPtr, IntPtr>)F(wpe ? "webkit_web_view_get_network_session" : "webkit_web_view_get_website_data_manager"))(view);
        if (owner == IntPtr.Zero)
            throw new NotSupportedException("the web view has no network session");
        ((delegate* unmanaged<IntPtr, int, IntPtr, void>)F(wpe ? "webkit_network_session_set_proxy_settings" : "webkit_website_data_manager_set_network_proxy_settings"))(owner, CustomProxy, proxy);
        ((delegate* unmanaged<IntPtr, void>)F("webkit_network_proxy_settings_free"))(proxy);

        // Downloads, permissions, the engine's menu, script dialogs and printing are all refused.
        IntPtr downloads = wpe ? owner : ((delegate* unmanaged<IntPtr, IntPtr>)F("webkit_web_view_get_context"))(view);
        Connect(downloads, "download-started", (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&CancelDownload, F("webkit_download_cancel"));
        Connect(view, "permission-request", (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, int>)&Deny, F("webkit_permission_request_deny"));
        Connect(view, "context-menu", (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, int>)&Handled4, IntPtr.Zero);
        Connect(view, "script-dialog", (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, int>)&Handled3, IntPtr.Zero);
        if (!wpe) // window.print() would open GTK's print dialog.
            Connect(view, "print", (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, int>)&Handled3, IntPtr.Zero);

        // The app's message channel: Avalonia adds it to every web view, and a script in any frame can reach it.
        var content = ((delegate* unmanaged<IntPtr, IntPtr>)F("webkit_web_view_get_user_content_manager"))(view);
        if (content == IntPtr.Zero)
            throw new NotSupportedException("the web view has no content manager");
        ((delegate* unmanaged<IntPtr, byte*, IntPtr, void>)F("webkit_user_content_manager_unregister_script_message_handler"))(content, Utf8("postAvWebViewMessage"), IntPtr.Zero);
        ((delegate* unmanaged<IntPtr, void>)F("webkit_user_content_manager_remove_all_scripts"))(content);
    }

    private sealed record Compile(IntPtr Finish, TaskCompletionSource<IntPtr> Done);

    [SupportedOSPlatform("linux")]
    private static async Task<IntPtr> CompileRulesAsync(Func<string, IntPtr> f)
    {
        string folder = Path.Combine(AppDataPaths.Root, "webkit-filters");
        Directory.CreateDirectory(folder);
        var job = new Compile(f("webkit_user_content_filter_store_save_finish"), new(TaskCreationOptions.RunContinuationsAsynchronously));
        IntPtr create = f("webkit_user_content_filter_store_new"), save = f("webkit_user_content_filter_store_save");
        await OnMainLoopAsync(() => SaveRules(folder, create, save, job));
        return await job.Done.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private static unsafe void SaveRules(string folder, IntPtr create, IntPtr save, Compile job)
    {
        IntPtr store = ((delegate* unmanaged<byte*, IntPtr>)create)(Utf8(folder));
        byte[] rules = Encoding.UTF8.GetBytes(Rules);
        IntPtr bytes;
        fixed (byte* data = rules)
            bytes = g_bytes_new(data, (nuint)rules.Length);
        ((delegate* unmanaged<IntPtr, byte*, IntPtr, IntPtr, delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>, IntPtr, void>)save)(
            store, Utf8(RuleName), bytes, IntPtr.Zero, &RulesSaved, GCHandle.ToIntPtr(GCHandle.Alloc(job)));
        g_bytes_unref(bytes);
    }

    [UnmanagedCallersOnly]
    private static unsafe void RulesSaved(IntPtr store, IntPtr result, IntPtr data)
    {
        var handle = GCHandle.FromIntPtr(data);
        var job = (Compile)handle.Target!;
        handle.Free();
        IntPtr error = IntPtr.Zero;
        IntPtr filter = ((delegate* unmanaged<IntPtr, IntPtr, IntPtr*, IntPtr>)job.Finish)(store, result, &error);
        if (filter == IntPtr.Zero)
            job.Done.TrySetException(new NotSupportedException("the content rules did not compile"));
        else
            job.Done.TrySetResult(filter);
    }

    private sealed record Job(Action Work, TaskCompletionSource Done);

    private static unsafe Task OnMainLoopAsync(Action work)
    {
        var job = new Job(work, new(TaskCreationOptions.RunContinuationsAsynchronously));
        g_idle_add_full(0, &Run, GCHandle.ToIntPtr(GCHandle.Alloc(job)), IntPtr.Zero);
        return job.Done.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    [UnmanagedCallersOnly]
    private static unsafe int Run(IntPtr data)
    {
        var handle = GCHandle.FromIntPtr(data);
        var job = (Job)handle.Target!;
        handle.Free();
        try
        {
            job.Work();
            job.Done.TrySetResult();
        }
        catch (Exception ex)
        {
            job.Done.TrySetException(ex);
        }
        return 0; // Run once.
    }

    private static unsafe void Connect(IntPtr instance, string signal, IntPtr callback, IntPtr data)
    {
        if (instance == IntPtr.Zero || g_signal_connect_data(instance, Utf8(signal), callback, data, IntPtr.Zero, 0) == 0)
            throw new NotSupportedException("the web view has no " + signal + " signal");
    }

    [UnmanagedCallersOnly]
    private static unsafe void CancelDownload(IntPtr source, IntPtr download, IntPtr cancel) => ((delegate* unmanaged<IntPtr, void>)cancel)(download);

    [UnmanagedCallersOnly]
    private static unsafe int Deny(IntPtr view, IntPtr request, IntPtr deny)
    {
        ((delegate* unmanaged<IntPtr, void>)deny)(request);
        return 1;
    }

    [UnmanagedCallersOnly] private static int Handled3(IntPtr view, IntPtr subject, IntPtr data) => 1;
    [UnmanagedCallersOnly] private static int Handled4(IntPtr view, IntPtr menu, IntPtr hit, IntPtr data) => 1;

    /// <summary>A constant C string, kept for the life of the app.</summary>
    private static unsafe byte* Utf8(string text) => (byte*)Strings.GetOrAdd(text, Marshal.StringToCoTaskMemUTF8);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, IntPtr> Strings = new();

    private const string GLib = "libglib-2.0.so.0";
    [LibraryImport(GLib)] private static unsafe partial uint g_idle_add_full(int priority, delegate* unmanaged<IntPtr, int> function, IntPtr data, IntPtr notify);
    [LibraryImport(GLib)] private static unsafe partial IntPtr g_bytes_new(byte* data, nuint size);
    [LibraryImport(GLib)] private static partial void g_bytes_unref(IntPtr bytes);
    [LibraryImport("libgobject-2.0.so.0")] private static unsafe partial ulong g_signal_connect_data(IntPtr instance, byte* signal, IntPtr handler, IntPtr data, IntPtr notify, int flags);
}
