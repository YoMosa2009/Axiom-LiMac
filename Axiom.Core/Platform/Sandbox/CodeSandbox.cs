using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using Malx_AI;
using Malx_AI.Agent;

namespace Axiom.Core.Platform.Sandbox;

/// <summary>
/// The agent shell's sandbox for the Python and Java that Chat and the Workplace canvas run. The system's programs and
/// the language's own folders can be read, the run's folder can be written, and the user's files stay out of reach.
/// Where the system cannot make a sandbox (see <see cref="SandboxedShell.Unavailable"/>) the code runs as on Windows.
/// </summary>
internal static class CodeSandbox
{
    // Of a language's folder only these: it can be ~/.local, which also holds the keyring.
    private static readonly string[] LanguageFolders = ["bin", "lib", "lib64", "libexec", "ssl", "conf", "jre", "pyvenv.cfg", "release"];

    private static readonly ConcurrentDictionary<string, string[]> Asked = new();

    private static readonly Lazy<bool> Available = new(() =>
    {
        if (SandboxedShell.Unavailable is not { } reason)
            return true;
        _ = BackendLogService.LogEventAsync("CodeSandbox", "Code runs without a sandbox: " + reason);
        return false;
    });

    public static bool IsAvailable => !OperatingSystem.IsWindows() && Available.Value;

    public static PosixRun Python(string interpreter, string[] arguments, string folder)
    {
        // The interpreter can be a stand-in of pyenv, mise or a virtual environment, so it is asked what it really is.
        string[] real = Ask(interpreter, ["-I", "-c", "import sys; print(sys.executable); print(sys.prefix); print(sys.base_prefix)"], output => output);
        return real is [{ Length: > 0 } program, ..]
            ? SandboxedShell.PrepareProgram([program, .. arguments], folder, Folders(real[1..]))
            : throw new InvalidOperationException("it did not answer when asked where it is installed.");
    }

    public static PosixRun? Java(string program, string[] arguments, string folder)
    {
        if (!IsAvailable)
            return null;
        string java = Path.Combine(Path.GetDirectoryName(program)!, "java");
        string[] home = Ask(java, ["-XshowSettings:properties", "-version"], output =>
            output.Where(line => line.StartsWith("java.home = ", StringComparison.Ordinal)).Select(line => line[12..]));
        if (home is not [{ Length: > 0 } jdk, ..])
            throw new InvalidOperationException("Java did not answer when asked where it is installed.");
        string real = Path.Combine(jdk, "bin", Path.GetFileName(program));
        return SandboxedShell.PrepareProgram([File.Exists(real) ? real : program, .. arguments], folder, Folders([jdk]));
    }

    private static IEnumerable<string> Folders(IEnumerable<string> prefixes) =>
        prefixes.Where(prefix => prefix.StartsWith('/')).SelectMany(prefix => LanguageFolders.Select(name => Path.Combine(prefix, name)));

    /// <summary>Runs the user's own program, never a model's code. The answer is kept for this run of Axiom.</summary>
    private static string[] Ask(string program, string[] arguments, Func<IEnumerable<string>, IEnumerable<string>> pick)
    {
        if (Asked.TryGetValue(program, out string[]? known))
            return known;
        var start = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        try
        {
            using Process process = Process.Start(start)!;
            process.StandardInput.Close();
            Task<string> output = process.StandardOutput.ReadToEndAsync(), error = process.StandardError.ReadToEndAsync();
            if (!Task.WaitAll([output, error], 15_000))
            {
                process.Kill(entireProcessTree: true);
                return [];
            }
            string[] answer = [.. pick((output.Result + "\n" + error.Result).Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0))];
            return answer.Length == 0 ? answer : Asked[program] = answer;
        }
        catch (Win32Exception)
        {
            return [];
        }
    }
}
