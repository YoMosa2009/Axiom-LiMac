using System.Runtime.InteropServices;

namespace Axiom.Core.Updates;

/// <summary>
/// Swaps two folders in one step, so that a power cut can never leave the computer without Axiom. Runs as its own short
/// process, "Axiom --axiom-exchange A B", from one of the two folders. It therefore leaves the process at once
/// afterwards: .NET would load any further file from a folder that now holds another version.
/// </summary>
internal static unsafe class FolderExchange
{
    public const string Argument = "--axiom-exchange";
    private const int CurrentFolder = -100, Exchange = 2;

    public static int Run(string first, string second)
    {
        if (OperatingSystem.IsWindows() || !Directory.Exists(first) || !Directory.Exists(second))
            return 2;
        IntPtr program = NativeLibrary.GetMainProgramHandle();
        var rename = (delegate* unmanaged<byte*, byte*, int>)NativeLibrary.GetExport(program, "rename");
        var leave = (delegate* unmanaged<int, void>)NativeLibrary.GetExport(program, "_exit");
        bool mac = OperatingSystem.IsMacOS();
        IntPtr swap = NativeLibrary.GetExport(program, mac ? "renamex_np" : "syscall");
        nint call = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 276 : 316; // renameat2, which older C libraries do not offer by name
        byte* a = (byte*)Marshal.StringToCoTaskMemUTF8(first), b = (byte*)Marshal.StringToCoTaskMemUTF8(second);
        byte* spare = (byte*)Marshal.StringToCoTaskMemUTF8(second.TrimEnd('/') + ".swap");

        nint failed = mac
            ? ((delegate* unmanaged<byte*, byte*, uint, int>)swap)(a, b, Exchange)
            : ((delegate* unmanaged<nint, nint, byte*, nint, byte*, nint, nint>)swap)(call, CurrentFolder, a, CurrentFolder, b, Exchange);
        if (failed != 0 && rename(a, spare) == 0) // A file system without the exchange: three renames, undone when one fails.
        {
            if (rename(b, a) != 0)
                rename(spare, a);
            else
            {
                rename(spare, b);
                failed = 0;
            }
        }
        leave(failed == 0 ? 0 : 1);
        return 1;
    }
}
