using System.Diagnostics;

namespace Malx_AI
{
    /// <summary>Ends a program and everything it started. Linux and macOS have their own version of this file.</summary>
    internal static class ProcessTree
    {
        public static void Kill(Process process) => process.Kill(entireProcessTree: true);
    }
}
