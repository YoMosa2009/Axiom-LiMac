using System.Runtime.InteropServices;

namespace Axiom.Core.Platform;

/// <summary>
/// Linux: ties Axiom's own native libraries to their own functions before the desktop's libraries come in. WebKit and GTK
/// bring the system's HarfBuzz and SQLite, whose functions have the same names; a library that looks its names up after
/// that gets the system's version, and the app crashed on the first text it drew.
/// </summary>
public static class OwnLibraries
{
    private const int Now = 2; // RTLD_NOW, and local: every name is looked up here, not at its first use

    [DllImport("libc", EntryPoint = "dlopen")]
    private static extern nint Open([MarshalAs(UnmanagedType.LPUTF8Str)] string file, int flags);

    // Before glibc 2.34 the function has a library of its own.
    [DllImport("libdl.so.2", EntryPoint = "dlopen")]
    private static extern nint OpenOld([MarshalAs(UnmanagedType.LPUTF8Str)] string file, int flags);

    /// <summary>Call first in Main. Gives the libraries that are there but did not load.</summary>
    public static IReadOnlyList<string> Load(string folder)
    {
        var failed = new List<string>();
        if (!OperatingSystem.IsLinux())
            return failed;
        foreach (string name in new[] { "libHarfBuzzSharp.so", "libSkiaSharp.so", "libe_sqlite3.so" })
        {
            string file = Path.Combine(folder, name);
            if (File.Exists(file) && Bind(file) == 0)
                failed.Add(name);
        }
        return failed;
    }

    private static nint Bind(string file)
    {
        try { return Open(file, Now); }
        catch (EntryPointNotFoundException) { return OpenOld(file, Now); }
    }
}
