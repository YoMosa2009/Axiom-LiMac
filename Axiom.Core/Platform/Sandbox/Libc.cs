using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Axiom.Core.Platform.Sandbox;

/// <summary>The C library calls of the sandbox, taken from the running program so that glibc, musl and macOS all work.</summary>
internal static unsafe class Libc
{
    private static nint Export(string name) => NativeLibrary.GetExport(NativeLibrary.GetMainProgramHandle(), name);

    private static byte* Text(string? value) => (byte*)Marshal.StringToCoTaskMemUTF8(value); // the helper ends soon; nothing is freed

    public static void Check(int result, string what)
    {
        if (result < 0)
            throw new InvalidOperationException($"{what} failed: {new Win32Exception(Marshal.GetLastSystemError()).Message}.");
    }

    // syscall and open are variadic in C; on x64 and arm64 Linux whole-word arguments are passed the same way.
    public static nint Syscall(nint number, nint a = 0, nint b = 0, nint c = 0, nint d = 0, nint e = 0) =>
        ((delegate* unmanaged<nint, nint, nint, nint, nint, nint, nint>)Export("syscall"))(number, a, b, c, d, e);

    public static int Open(string path)
    {
        int handle = ((delegate* unmanaged<byte*, int, int>)Export("open"))(Text(path), 0x200000 | 0x80000); // O_PATH | O_CLOEXEC
        Check(handle, "opening " + path);
        return handle;
    }

    public static void Mount(string? source, string target, string? type, ulong flags, string? options = null) =>
        Check(((delegate* unmanaged<byte*, byte*, byte*, nuint, byte*, int>)Export("mount"))(Text(source), Text(target), Text(type), (nuint)flags, Text(options)),
            "mounting " + target);

    public static int Chdir(string path) => ((delegate* unmanaged<byte*, int>)Export("chdir"))(Text(path));
    public static int Capset(byte* header, byte* data) => ((delegate* unmanaged<byte*, byte*, int>)Export("capset"))(header, data);
    public static int Prctl(int option, nint value) => ((delegate* unmanaged<int, nint, nint, nint, nint, int>)Export("prctl"))(option, value, 0, 0, 0);
    public static int Setsid() => ((delegate* unmanaged<int>)Export("setsid"))();
    public static int Kill(int process, int signal) => ((delegate* unmanaged<int, int, int>)Export("kill"))(process, signal);

    public static List<int> ChildrenOnMac(int parent)
    {
        var list = (delegate* unmanaged<uint, uint, int*, int, int>)Export("proc_listpids");
        for (int room = 256; ; room *= 2)
        {
            int[] found = new int[room];
            fixed (int* start = found)
            {
                int bytes = list(6, (uint)parent, start, room * sizeof(int)); // PROC_PPID_ONLY
                if (bytes < room * sizeof(int))
                    return found.Take(Math.Max(bytes, 0) / sizeof(int)).Where(process => process > 1).ToList();
            }
        }
    }

    /// <summary>Replaces this process, from the calling thread, so its restrictions carry over. Returns only by throwing.</summary>
    public static void Exec(IReadOnlyList<string> command, IEnumerable<string> environment)
    {
        static byte** List(IReadOnlyList<string> items)
        {
            byte** list = (byte**)NativeMemory.AllocZeroed((nuint)(items.Count + 1), (nuint)sizeof(byte*));
            for (int i = 0; i < items.Count; i++)
                list[i] = Text(items[i]);
            return list;
        }
        // .NET ignores SIGPIPE, and a shell would inherit that: "yes | head" would never end quietly.
        ((delegate* unmanaged<int, nint, nint>)Export("signal"))(13, 0);
        Check(((delegate* unmanaged<byte*, byte**, byte**, int>)Export("execve"))(Text(command[0]), List(command), List(environment.ToList())),
            "starting " + command[0]);
    }
}
