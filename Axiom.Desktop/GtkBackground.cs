using System.Runtime.InteropServices;
using System.Text;
using Malx_AI;

namespace Axiom.Desktop;

/// <summary>
/// WebKitGTK sits in a GTK window, which paints GTK's own light grey for seconds until the page is first drawn.
/// This gives that window the theme's background.
/// </summary>
internal static unsafe partial class GtkBackground
{
    private const string Gtk = "libgtk-3.so.0", Gdk = "libgdk-3.so.0", GLib = "libglib-2.0.so.0";
    private const uint UserPriority = 800;
    private const int HighPriority = -100; // Before GTK draws.
    private static IntPtr _provider;

    /// <summary>GTK may be used only on its own thread, so the change is queued on its main loop.</summary>
    public static void Apply() => g_idle_add_full(HighPriority, &OnGtkThread, IntPtr.Zero, IntPtr.Zero);

    [UnmanagedCallersOnly]
    private static int OnGtkThread(IntPtr _)
    {
        if (gdk_screen_get_default() is var screen && screen != IntPtr.Zero)
        {
            if (_provider == IntPtr.Zero)
                gtk_style_context_add_provider_for_screen(screen, _provider = gtk_css_provider_new(), UserPriority);
            byte[] css = Encoding.UTF8.GetBytes($"window {{ background: {AppTheme.Current.Background}; }}");
            gtk_css_provider_load_from_data(_provider, css, css.Length, IntPtr.Zero);
        }
        return 0; // Run once.
    }

    [LibraryImport(GLib)] private static partial uint g_idle_add_full(int priority, delegate* unmanaged<IntPtr, int> function, IntPtr data, IntPtr notify);
    [LibraryImport(Gdk)] private static partial IntPtr gdk_screen_get_default();
    [LibraryImport(Gtk)] private static partial IntPtr gtk_css_provider_new();
    [LibraryImport(Gtk)] private static partial int gtk_css_provider_load_from_data(IntPtr provider, byte[] data, nint length, IntPtr error);
    [LibraryImport(Gtk)] private static partial void gtk_style_context_add_provider_for_screen(IntPtr screen, IntPtr provider, uint priority);
}
