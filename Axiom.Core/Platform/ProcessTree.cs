using System.Diagnostics;
using System.Globalization;
using Axiom.Core.Platform.Sandbox;

namespace Malx_AI;

/// <summary>
/// Ends a program and everything it started. .NET's Kill(entireProcessTree: true) halts each process before it kills it.
/// Such a child still belongs to Axiom's process group, and when it dies halted, macOS can take the group for one that lost
/// its terminal and send SIGHUP to all of it: Axiom, or whatever started it, ends too. So nothing is halted here. A child
/// that is started in the instant between looking and killing can be missed; model commands do not rely on this, they
/// have a session and a sandbox of their own.
/// </summary>
internal static class ProcessTree
{
    public static void Kill(Process process)
    {
        if (OperatingSystem.IsWindows())
            process.Kill(entireProcessTree: true);
        else if (!process.HasExited)
            Kill(process.Id);
    }

    private static void Kill(int process)
    {
        // The children are looked up first: once the parent is gone they are nobody's.
        List<int> children = Children(process);
        _ = Libc.Kill(process, 9);
        foreach (int child in children)
            Kill(child);
    }

    internal static List<int> Children(int parent)
    {
        if (OperatingSystem.IsMacOS())
            return Libc.ChildrenOnMac(parent);
        var found = new List<int>();
        foreach (string folder in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(folder), NumberStyles.None, CultureInfo.InvariantCulture, out int process))
                continue;
            try
            {
                // "12 (name) S 1 ...": the name may hold spaces and brackets.
                string stat = File.ReadAllText(folder + "/stat");
                if (stat[(stat.LastIndexOf(')') + 2)..].Split(' ') is [_, var started, ..] && started == parent.ToString(CultureInfo.InvariantCulture))
                    found.Add(process);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // it ended meanwhile
        }
        return found;
    }
}
