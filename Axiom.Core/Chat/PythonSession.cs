using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Axiom.Core.Platform.Sandbox;
using Malx_AI;
using Malx_AI.Agent;

namespace Axiom.Core.Chat;

/// <summary>Finds the computer's own Python 3. The Windows app brings one along; here the system's is used.</summary>
public static class PythonInterpreter
{
    public const string MissingMessage = "Python 3 was not found on this computer. Install it (Linux: the package python3; macOS: python.org, Homebrew, or the command line tools with xcode-select --install) to let Axiom run code.";

    public static string? Find() => Find(OperatingSystem.IsMacOS(), OperatingSystem.IsWindows(),
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries),
        File.Exists, HasCommandLineTools);

    internal static string? Find(bool mac, bool windows, IEnumerable<string> pathFolders, Func<string, bool> exists, Func<bool> hasCommandLineTools)
    {
        if (windows) // Development only. The WindowsApps entry opens the Store.
            return pathFolders.Where(folder => !folder.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase))
                .Select(folder => Path.Combine(folder, "python.exe")).FirstOrDefault(exists);

        IEnumerable<string> folders = mac ? ["/opt/homebrew/bin", "/usr/local/bin", .. pathFolders] : [.. pathFolders, "/usr/local/bin", "/usr/bin"];
        // Unix paths are joined by hand so that the rules can be tested on any system.
        string? found = folders
            .Where(folder => folder.StartsWith('/'))
            .Select(folder => folder.TrimEnd('/'))
            .Where(folder => !(mac && folder == "/usr/bin"))
            .Select(folder => folder + "/python3")
            .FirstOrDefault(exists);
        if (found != null || !mac)
            return found;
        // Without the command line tools, /usr/bin/python3 only opens a dialog that offers to install them.
        return exists("/usr/bin/python3") && hasCommandLineTools() ? "/usr/bin/python3" : null;
    }

    private static bool HasCommandLineTools()
    {
        try
        {
            using Process? process = Process.Start(new ProcessStartInfo("/usr/bin/xcode-select", "-p")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            });
            if (process == null)
                return false;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return process.WaitForExit(5000) && process.ExitCode == 0;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}

/// <summary>
/// One turn's Python: a child process that keeps its variables from one run to the next, as the Windows app's session
/// does. It has the Windows time limit and input() handling. The code comes from a model, so it runs in a private
/// temporary folder with a reduced environment, and it is killed with everything it started when it takes too long.
/// Unlike on Windows it also cannot reach the user's files, where the system lets Axiom make a sandbox; the network stays open.
/// </summary>
public sealed class PythonSession(string interpreter) : IAsyncDisposable
{
    public const int DefaultTimeoutMs = 10000;
    private const int OutputCharacterLimit = 200_000;
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(10);
    private static readonly string[] PassedVariables = ["PATH", "HOME", "LANG", "LANGUAGE", "LC_ALL", "LC_CTYPE", "TMPDIR", "TEMP", "TMP", "SystemRoot", "USERPROFILE"];

    private readonly List<string> _history = [];
    private Process? _process;
    private PosixRun? _confined;
    private string? _folder;
    private string _startError = string.Empty;

    /// <summary>What earlier runs of this turn printed, for a repair request.</summary>
    public string PriorOutput => _history.Count == 0 ? string.Empty : "Prior computation results\n" + string.Join("\n\n", _history);

    public async Task<PythonExecutionResult> RunAsync(string code, int timeoutMs = DefaultTimeoutMs, CancellationToken token = default)
    {
        ConversationEvidence.Current?.Record("Python code", "\n" + code);
        PythonExecutionResult result = await RunCoreAsync(code, timeoutMs, token).ConfigureAwait(false);
        ConversationEvidence.Current?.Record("Python result", JsonSerializer.Serialize(result));
        return result;
    }

    private async Task<PythonExecutionResult> RunCoreAsync(string code, int timeoutMs, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(code))
            return PythonExecutionResult.Fail("Python code is empty.", TimeSpan.Zero);

        var sanitizer = new PythonInputSanitizer();
        string sanitized = sanitizer.Sanitize(ArtifactRenderService.AppendChartCaptureScriptIfNeeded(code));
        if (sanitizer.Count > 0)
            await BackendLogService.LogEventAsync("SandboxInputSubstitution", $"Count:{sanitizer.Count}\n" + string.Join("\n", sanitizer.Details)).ConfigureAwait(false);

        var clock = Stopwatch.StartNew();
        PythonExecutionResult Failed(string error, string type, bool timedOut = false) =>
            PythonExecutionResult.Fail(error, clock.Elapsed, sanitized, sanitizer.Count, timedOut, type);
        try
        {
            if (_process is not { HasExited: false })
                await StartAsync(token).ConfigureAwait(false);
            clock.Restart();

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(timeoutMs);
            string? line;
            try
            {
                await _process!.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { code = sanitized }).AsMemory(), limit.Token).ConfigureAwait(false);
                await _process.StandardInput.FlushAsync(limit.Token).ConfigureAwait(false);
                line = await _process.StandardOutput.ReadLineAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Kill();
                token.ThrowIfCancellationRequested();
                return Failed($"Python execution timed out after {timeoutMs}ms.", "Timeout", timedOut: true);
            }
            if (line == null)
            {
                Kill();
                return Failed("Python stopped unexpectedly while running the code.", "ProcessExit");
            }

            using JsonDocument reply = JsonDocument.Parse(line);
            JsonElement root = reply.RootElement;
            if (!root.GetProperty("ok").GetBoolean())
                return Failed(root.GetProperty("error").GetString() ?? "Python execution failed.", root.GetProperty("type").GetString() ?? string.Empty);

            string stdout = root.GetProperty("out").GetString() ?? string.Empty, stderr = root.GetProperty("err").GetString() ?? string.Empty;
            string combined = string.IsNullOrWhiteSpace(stderr) ? stdout
                : string.IsNullOrWhiteSpace(stdout) ? stderr
                : stdout.TrimEnd() + "\n" + stderr.Trim();
            string output = string.IsNullOrWhiteSpace(combined) ? "Python completed with no printed output. Use print() to emit final answer." : combined.Trim();
            _history.Add(output);
            return PythonExecutionResult.Ok(output, clock.Elapsed, sanitized, sanitizer.Count);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or JsonException or KeyNotFoundException)
        {
            Kill();
            return Failed("Python could not run: " + ex.Message, ex.GetType().Name);
        }
    }

    private async Task StartAsync(CancellationToken token)
    {
        Kill();
        _folder ??= Directory.CreateTempSubdirectory("axiom-python-").FullName;
        string[] arguments = ["-I", "-B", "-X", "utf8", "-c", Driver];
        ProcessStartInfo start;
        string folder = _folder;
        if (await Task.Run(() => CodeSandbox.IsAvailable ? CodeSandbox.Python(interpreter, arguments, folder) : null, token).ConfigureAwait(false) is { } confined)
        {
            _confined = confined;
            start = _confined.StartInfo;
        }
        else
        {
            start = new ProcessStartInfo(interpreter)
            {
                WorkingDirectory = _folder,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            foreach (string argument in arguments)
                start.ArgumentList.Add(argument);
            start.Environment.Clear();
            foreach (string name in PassedVariables)
                if (Environment.GetEnvironmentVariable(name) is { } value)
                    start.Environment[name] = value;
        }
        start.StandardInputEncoding = new UTF8Encoding(false);

        _startError = string.Empty;
        _process = Process.Start(start) ?? throw new InvalidOperationException("Python did not start.");
        _process.ErrorDataReceived += (_, line) => _startError = string.IsNullOrWhiteSpace(line.Data) ? _startError : line.Data;
        _process.BeginErrorReadLine(); // Only start failures go there.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(StartTimeout);
        try
        {
            await _process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { prelude = PythonSandboxCode.Prelude, limit = OutputCharacterLimit }).AsMemory(), limit.Token).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync(limit.Token).ConfigureAwait(false);
            if (await _process.StandardOutput.ReadLineAsync(limit.Token).ConfigureAwait(false) != "ready")
                throw new InvalidOperationException(("Python did not start. " + _startError).TrimEnd());
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException("Python did not start in time.");
        }
    }

    /// <summary>Ends the process and everything it started.</summary>
    private void Kill()
    {
        PosixRun? confined = _confined;
        _confined = null;
        if (_process is not { } process)
        {
            confined?.Dispose();
            return;
        }
        _process = null;
        try
        {
            confined?.Kill(process);
            // The driver leads its own process group, which also holds children that outlived their parent.
            if (confined == null && !OperatingSystem.IsWindows())
                _ = kill(-process.Id, SigKill);
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            process.WaitForExit(2000);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException)
        {
            // Already gone.
        }
        process.Dispose();
        confined?.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Kill();
        if (_folder != null)
            try { Directory.Delete(_folder, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        _folder = null;
        return ValueTask.CompletedTask;
    }

    private const int SigKill = 9;

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);

    // Reads one request per line and answers with one line. The pipes are moved away from the standard streams, so the
    // model's code cannot read requests or write into replies by accident.
    private const string Driver = """
        import io, json, os, sys
        try:
            os.setsid()
        except (AttributeError, OSError):
            pass  # Windows, or already at the head of its own session
        requests = os.fdopen(os.dup(0), 'r', encoding='utf-8', newline='\n')
        replies = os.fdopen(os.dup(1), 'w', encoding='utf-8', newline='\n')
        null = os.open(os.devnull, os.O_RDWR)
        for stream in (0, 1, 2):
            os.dup2(null, stream)
        setup = json.loads(requests.readline())

        class Captured(io.StringIO):
            def write(self, text):
                room = setup['limit'] - self.tell()
                if room > 0:
                    super().write(text[:room])
                    if len(text) > room:
                        super().write('\n[output truncated]')
                return len(text)

        scope = {'__name__': '__main__', '__builtins__': __builtins__}
        replies.write('ready\n')
        replies.flush()
        for line in requests:
            code = json.loads(line)['code']
            out, err = Captured(), Captured()
            sys.stdout, sys.stderr = out, err
            try:
                exec(setup['prelude'], scope)
                exec(code, scope)
                reply = {'ok': True, 'out': out.getvalue(), 'err': err.getvalue()}
            except BaseException as error:
                reply = {'ok': False, 'error': str(error)[:setup['limit']], 'type': str(type(error))}
            finally:
                sys.stdout, sys.stderr = sys.__stdout__, sys.__stderr__
            replies.write(json.dumps(reply) + '\n')
            replies.flush()
        """;
}
