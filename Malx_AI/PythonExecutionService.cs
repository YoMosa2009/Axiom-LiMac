using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Python.Included;
using Python.Runtime;

namespace Malx_AI
{
    public sealed class PythonExecutionService
    {
        private const int DefaultTimeoutMs = 10000;
        private static readonly TimeSpan SessionGilTimeout = TimeSpan.FromSeconds(10);
        private static readonly SemaphoreSlim PythonInitGate = new(1, 1);
        private static readonly SemaphoreSlim PythonExecGate = new(1, 1);
        private static bool _pythonReady;
        private static bool _pythonEngineInitialized;
        private static PythonSessionState? _persistentSession;
        private readonly List<string> _persistentStdoutHistory = new();

        private sealed class PythonSessionState : IDisposable
        {
            public required PyDict Globals { get; init; }
            public DateTime StartedAt { get; init; } = DateTime.UtcNow;

            public void Dispose()
            {
                try
                {
                    Globals.Dispose();
                }
                catch
                {
                }
            }
        }

        public async Task InitializeAsync(CancellationToken token = default)
        {
            if (_pythonReady)
                return;

            await PythonInitGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (_pythonReady)
                    return;

                await Task.Run(() => Installer.SetupPython(), token).ConfigureAwait(false);
                if (!_pythonEngineInitialized)
                {
                    // Initialize() leaves the GIL held by the calling thread. It runs on a thread-pool
                    // thread that then goes back to the pool still owning the GIL, so every later
                    // Py.GIL() on any other thread blocked forever: the first run_python call hung the
                    // whole turn ("generating" forever with an idle model). Release it here.
                    await Task.Run(() =>
                    {
                        PythonEngine.Initialize();
                        PythonEngine.BeginAllowThreads();
                    }, token).ConfigureAwait(false);
                    _pythonEngineInitialized = true;
                }

                _pythonReady = true;
                await BackendLogService.LogEventAsync("PythonExecutionService.Initialize", "Portable Python runtime initialized.").ConfigureAwait(false);
            }
            finally
            {
                PythonInitGate.Release();
            }
        }

        /// <summary>
        /// Releases the embedded CPython runtime. Safe to call when Python was never started.
        /// </summary>
        /// <remarks>
        /// PythonEngine.Initialize() starts a real CPython interpreter inside this process, with
        /// its own threads. Without a matching Shutdown() those threads keep the process alive
        /// after every window has closed, leaving an invisible Axiom holding its own executable
        /// open — which blocks the next build and, worse, the next update.
        /// </remarks>
        public static void ShutdownRuntime()
        {
            if (!_pythonEngineInitialized)
                return;

            _pythonEngineInitialized = false;
            _pythonReady = false;

            // Bounded on purpose. PythonEngine.Shutdown() blocks until every Python thread yields
            // the GIL, and a sandbox script still running never will — so waiting on it turns
            // application exit itself into the hang. Give it a moment on a background thread and
            // move on regardless; MainWindow's watchdog guarantees the process ends either way.
            var shutdown = new Thread(() =>
            {
                try { PythonEngine.Shutdown(); }
                catch (Exception ex) { Debug.WriteLine($"Python runtime shutdown error: {ex.Message}"); }
            })
            {
                IsBackground = true,
                Name = "PythonRuntimeShutdown"
            };
            shutdown.Start();
            shutdown.Join(TimeSpan.FromSeconds(2));
        }

        public async Task StartPersistentSessionAsync(CancellationToken token = default)
        {
            await InitializeAsync(token).ConfigureAwait(false);
            await PythonExecGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                _persistentStdoutHistory.Clear();
                if (_persistentSession != null)
                    return;

                // Bounded: a session is an optimisation, so if the interpreter is wedged the tool
                // call must still get an answer (ExecuteMathScriptAsync works without globals)
                // instead of hanging the chat turn on an unbounded Py.GIL() wait.
                Task<PythonSessionState> createTask = Task.Run(() =>
                {
                    using var gil = Py.GIL();
                    var globals = new PyDict();
                    using var builtins = Py.Import("builtins");
                    globals.SetItem("__builtins__", builtins);
                    using var mainName = new PyString("__main__");
                    globals.SetItem("__name__", mainName);
                    PythonEngine.Exec(PythonSandboxCode.Prelude, globals, globals);
                    return new PythonSessionState
                    {
                        Globals = globals,
                        StartedAt = DateTime.UtcNow
                    };
                });

                if (await Task.WhenAny(createTask, Task.Delay(SessionGilTimeout, token)).ConfigureAwait(false) != createTask)
                {
                    token.ThrowIfCancellationRequested();
                    await BackendLogService.LogEventAsync("PythonExecutionService.SessionStartTimeout",
                        $"Could not acquire the Python GIL within {SessionGilTimeout.TotalSeconds:F0}s; continuing without a persistent session.").ConfigureAwait(false);
                    return;
                }

                _persistentSession = await createTask.ConfigureAwait(false);
            }
            finally
            {
                PythonExecGate.Release();
            }
        }

        public async Task EndPersistentSessionAsync(CancellationToken token = default)
        {
            await PythonInitGate.WaitAsync(token).ConfigureAwait(false);
            await PythonExecGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (_persistentSession == null)
                    return;

                try
                {
                    PythonSessionState session = _persistentSession;
                    Task disposeTask = Task.Run(() =>
                    {
                        using var gil = Py.GIL();
                        session.Dispose();
                    });
                    // Never let cleanup hold the finished turn hostage: a script that outlived its
                    // timeout can still own the GIL. The session is dropped either way.
                    await Task.WhenAny(disposeTask, Task.Delay(SessionGilTimeout)).ConfigureAwait(false);
                }
                catch
                {
                }
                finally
                {
                    _persistentSession = null;
                    _persistentStdoutHistory.Clear();
                }
            }
            finally
            {
                PythonExecGate.Release();
                PythonInitGate.Release();
            }
        }

        public async Task<PythonExecutionResult> ExecuteMathScriptAsync(string code, int timeoutMs = DefaultTimeoutMs, CancellationToken token = default, bool sanitizeInput = true)
        {
            return await ExecuteMathScriptAsync(code, string.Empty, timeoutMs, token, sanitizeInput).ConfigureAwait(false);
        }

        public async Task<PythonExecutionResult> ExecuteMathScriptAsync(string code, string preamble, int timeoutMs = DefaultTimeoutMs, CancellationToken token = default, bool sanitizeInput = true)
        {
            ConversationEvidence.Current?.Record("Python code", preamble + "\n" + code);
            var result = await ExecuteMathScriptCoreAsync(code, preamble, timeoutMs, token, sanitizeInput).ConfigureAwait(false);
            ConversationEvidence.Current?.Record("Python result", System.Text.Json.JsonSerializer.Serialize(result));
            return result;
        }

        private async Task<PythonExecutionResult> ExecuteMathScriptCoreAsync(string code, string preamble, int timeoutMs, CancellationToken token, bool sanitizeInput)
        {
            if (string.IsNullOrWhiteSpace(code))
                return PythonExecutionResult.Fail("Python code is empty.", TimeSpan.Zero);

            string instrumentedCode = ArtifactRenderService.AppendChartCaptureScriptIfNeeded(code);

            string fullCode = string.IsNullOrWhiteSpace(preamble)
                ? instrumentedCode
                : preamble.TrimEnd() + "\n\n" + instrumentedCode;
            var sanitizer = new PythonInputSanitizer();
            string sanitizedCode = sanitizeInput ? sanitizer.Sanitize(fullCode) : fullCode;
            int substitutionCount = sanitizer.Count;
            List<string> substitutionDetails = sanitizer.Details;

            if (substitutionCount > 0)
            {
                await BackendLogService.LogEventAsync("SandboxInputSubstitution",
                    $"Count:{substitutionCount}\n" + string.Join("\n", substitutionDetails)).ConfigureAwait(false);
            }

            await InitializeAsync(token).ConfigureAwait(false);

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            linkedCts.CancelAfter(timeoutMs);
            var sw = Stopwatch.StartNew();
            ulong workerThreadId = 0;

            await PythonExecGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                PyDict? globals = _persistentSession?.Globals;
                var pythonTask = Task.Run(() => ExecuteInternal(sanitizedCode, linkedCts.Token, id => workerThreadId = id, globals), linkedCts.Token);
                Task completed = await Task.WhenAny(pythonTask, Task.Delay(timeoutMs, token)).ConfigureAwait(false);
                if (completed != pythonTask)
                {
                    if (workerThreadId != 0)
                    {
                        try { PythonEngine.Interrupt(workerThreadId); } catch { }
                    }

                    linkedCts.Cancel();
                    sw.Stop();
                    return PythonExecutionResult.Fail($"Python execution timed out after {timeoutMs}ms.", sw.Elapsed, sanitizedCode, substitutionCount, true, "Timeout");
                }

                string output = await pythonTask.ConfigureAwait(false);
                sw.Stop();
                if (_persistentSession != null && !string.IsNullOrWhiteSpace(output))
                    _persistentStdoutHistory.Add(output.Trim());
                return PythonExecutionResult.Ok(output, sw.Elapsed, sanitizedCode, substitutionCount);
            }
            catch (OperationCanceledException)
            {
                sw.Stop();
                return PythonExecutionResult.Fail($"Python execution timed out after {timeoutMs}ms.", sw.Elapsed, sanitizedCode, substitutionCount, true, "Timeout");
            }
            catch (PythonException pyEx)
            {
                sw.Stop();
                return PythonExecutionResult.Fail(pyEx.Message, sw.Elapsed, sanitizedCode, substitutionCount, false, pyEx.Type?.ToString() ?? nameof(PythonException));
            }
            catch (Exception ex)
            {
                sw.Stop();
                return PythonExecutionResult.Fail(ex.Message, sw.Elapsed, sanitizedCode, substitutionCount, false, ex.GetType().Name);
            }
            finally
            {
                PythonExecGate.Release();
            }
        }

        public string GetPersistentStdoutHistoryBlock()
        {
            if (_persistentStdoutHistory.Count == 0)
                return string.Empty;

            return "Prior computation results\n" + string.Join("\n\n", _persistentStdoutHistory);
        }

        private static string ExecuteInternal(string code, CancellationToken token, Action<ulong>? onThreadId, PyDict? globals)
        {
            token.ThrowIfCancellationRequested();

            using var gil = Py.GIL();
            onThreadId?.Invoke(PythonEngine.GetPythonThreadID());
            using var ioModule = Py.Import("io");
            using var sysModule = Py.Import("sys");
            using var stdoutIo = ioModule.InvokeMethod("StringIO");
            using var stderrIo = ioModule.InvokeMethod("StringIO");
            using var oldStdout = sysModule.GetAttr("stdout");
            using var oldStderr = sysModule.GetAttr("stderr");

            sysModule.SetAttr("stdout", stdoutIo);
            sysModule.SetAttr("stderr", stderrIo);
            try
            {
                if (globals != null)
                    PythonEngine.Exec(PythonSandboxCode.Prelude, globals, globals);
                else
                    PythonEngine.Exec(PythonSandboxCode.Prelude);

                if (globals != null)
                    PythonEngine.Exec(code, globals, globals);
                else
                    PythonEngine.Exec(code);

                string capturedStdout = stdoutIo.InvokeMethod("getvalue").ToString();
                string capturedStderr = stderrIo.InvokeMethod("getvalue").ToString();
                string combined = string.IsNullOrWhiteSpace(capturedStderr)
                    ? capturedStdout
                    : string.IsNullOrWhiteSpace(capturedStdout)
                        ? capturedStderr
                        : capturedStdout.TrimEnd() + "\n" + capturedStderr.Trim();

                return string.IsNullOrWhiteSpace(combined)
                    ? "Python completed with no printed output. Use print() to emit final answer."
                    : combined.Trim();
            }
            finally
            {
                sysModule.SetAttr("stdout", oldStdout);
                sysModule.SetAttr("stderr", oldStderr);
            }
        }
    }
}
