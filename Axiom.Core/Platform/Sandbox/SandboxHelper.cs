using System.Collections;

namespace Axiom.Core.Platform.Sandbox;

/// <summary>
/// "Axiom --axiom-sandbox [w:|r:|a: path, h: home, d: data] -- program arguments". Runs before anything else in Main,
/// restricts itself and becomes the program. When any step fails it says why, exits 126 and the command never runs.
/// </summary>
internal static class SandboxHelper
{
    public const string Argument = "--axiom-sandbox";

    /// <summary>Set for the helper only; it is not passed on, so the user's own dotnet commands do not see it.</summary>
    public const string NoDiagnostics = "DOTNET_EnableDiagnostics";

    public static int Run(string[] args)
    {
        try
        {
            int end = Array.IndexOf(args, "--");
            if (OperatingSystem.IsWindows() || end < 1 || args[0] != Argument || end == args.Length - 1)
                throw new InvalidOperationException("bad arguments.");
            var rules = args[1..end];
            List<string> Paths(string kind) => rules.Where(r => r.StartsWith(kind, StringComparison.Ordinal)).Select(r => r[2..]).ToList();

            Libc.Check(Libc.Setsid(), "a new session"); // its own process group, and no controlling terminal
            if (rules.Length > 0)
            {
                if (!OperatingSystem.IsLinux() || Environment.ProcessId != 1)
                    throw new InvalidOperationException("not in its own namespaces.");
                LinuxSandbox.Restrict(Paths("w:"), Paths("r:"), Paths("a:"), Paths("h:").Single(), Paths("d:").Single());
            }
            else if (OperatingSystem.IsLinux())
                Libc.Check(Libc.Prctl(36, 1), "adopting orphans"); // whole computer: re-parented grandchildren stay in the tree

            Libc.Exec(args[(end + 1)..], Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
                .Where(e => (string)e.Key != NoDiagnostics).Select(e => $"{e.Key}={e.Value}"));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Axiom sandbox: the command did not run: " + ex.Message);
        }
        return 126;
    }
}
