using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using Malx_AI;
using Malx_AI.Agent;

namespace Axiom.Core.Platform.Sandbox;

/// <summary>bash or sh on Linux, zsh on macOS; confined to the project in a folder scope.</summary>
internal sealed class SandboxedShell : IAgentShell, IPosixShell
{
    private const string Unshare = "/usr/bin/unshare";
    private static readonly string[] Namespaces =
        ["--user", "--map-current-user", "--keep-caps", "--mount", "--pid", "--ipc", "--fork", "--kill-child"];

    // Nothing else of the app's environment reaches a command: no keys, BASH_ENV, ENV, GIT_DIR, LD_* or DYLD_*.
    private static readonly string[] Passed =
    [
        "HOME", "USER", "LOGNAME", "SHELL", "LANG", "LANGUAGE", "LC_ALL", "LC_CTYPE", "LC_MESSAGES", "TZ", "DOTNET_ROOT",
        "JAVA_HOME", "GOROOT", "ANDROID_HOME", "RUSTUP_HOME", "NVM_DIR", "PYENV_ROOT", "VOLTA_HOME", "HTTP_PROXY", "HTTPS_PROXY",
        "NO_PROXY", "http_proxy", "https_proxy", "no_proxy", "SSL_CERT_FILE", "SSL_CERT_DIR", "NODE_EXTRA_CA_CERTS",
    ];

    // Without a sandbox (whole computer) the desktop is reachable too, as on Windows.
    private static readonly string[] Desktop =
        ["DISPLAY", "WAYLAND_DISPLAY", "XAUTHORITY", "XDG_RUNTIME_DIR", "XDG_CURRENT_DESKTOP", "DBUS_SESSION_BUS_ADDRESS", "SSH_AUTH_SOCK"];

    private static readonly Lazy<string?> LinuxUnavailable = new(CheckLinux);
    private static readonly Lazy<string> SearchPath = new(ReadSearchPath);

    public bool IsEnabled => AgentShellHost.PosixCommandsEnabled;
    public string DisabledReason => "Agent commands are not turned on for this system yet.";
    public string ShellName => OperatingSystem.IsMacOS() ? "zsh" : File.Exists("/bin/bash") ? "bash" : "sh";

    public string? Variable(string name) => CommandEnvironment(entireComputer: false).GetValueOrDefault(name);

    /// <summary>Tests use a made-up home folder; the app never sets this.</summary>
    internal static string? HomeOverride { get; set; }

    private static string Home => HomeOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Why this Linux cannot confine a command, or null.</summary>
    internal static string? Unavailable => OperatingSystem.IsLinux() ? LinuxUnavailable.Value : null;

    internal static Dictionary<string, string> CommandEnvironment(bool entireComputer)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string name in entireComputer ? [.. Passed, .. Desktop] : Passed)
            // A proxy address can carry a password.
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value && !(value.Contains("://") && value.Contains('@')))
                environment[name] = value;
        environment["HOME"] = Home;
        environment["PATH"] = SearchPath.Value;
        environment["TERM"] = "dumb";
        return environment;
    }

    public PosixRun Prepare(string command, AgentScope scope, string workingDirectory)
    {
        string[] shell = OperatingSystem.IsMacOS() ? ["/bin/zsh", "-f", "-c", command]
            : ShellName == "bash" ? ["/bin/bash", "--noprofile", "--norc", "-c", command]
            : ["/bin/sh", "-c", command];
        return Prepare(shell, workingDirectory,
            scope.EntireComputer ? null : temp => SandboxPolicy.Create(scope, Home, AppDataPaths.Root, temp));
    }

    /// <summary>
    /// A program that runs code a model wrote for Chat: it may write to its own folder and read the system and
    /// <paramref name="read"/>, nothing else of the user's. Check <see cref="Unavailable"/> first.
    /// </summary>
    internal static PosixRun PrepareProgram(string[] program, string folder, IEnumerable<string> read) =>
        Prepare(program, folder, temp =>
        {
            string real = AgentScope.RealPath(temp), cache = Path.Combine(real, "cache");
            Directory.CreateDirectory(cache);
            return new SandboxPolicy([AgentScope.RealPath(folder), real, cache],
                [.. read.Where(Path.Exists).SelectMany(path => new[] { path, AgentScope.RealPath(path) }).Distinct()],
                AgentScope.RealPath(Home), AgentScope.RealPath(AppDataPaths.Root));
        });

    private static PosixRun Prepare(string[] program, string workingDirectory, Func<string, SandboxPolicy>? confine, bool trial = false)
    {
        Dictionary<string, string> environment = CommandEnvironment(confine == null);
        var start = new ProcessStartInfo
        {
            WorkingDirectory = AgentScope.RealPath(workingDirectory),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        string? temp = null, never = null;
        string[] own = [];
        List<string> line = [.. Self(), SandboxHelper.Argument];
        if (confine == null)
            line.AddRange(["--", .. program]);
        else
        {
            if (OperatingSystem.IsLinux() && !trial && LinuxUnavailable.Value is { } reason)
                throw new InvalidOperationException("The command did not run: " + reason);
            // /tmp and short: a socket path has room for about 100 characters.
            temp = Path.Combine(AgentScope.RealPath("/tmp"), "axc-" + Path.GetRandomFileName()[..8]);
            never = temp + "-never";
            Directory.CreateDirectory(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            try
            {
                own = MacSandbox.PrivateFolders(Path.GetFileName(temp));
                SandboxPolicy policy = confine(temp);
                policy = policy with { Write = [.. policy.Write, .. own] };
                Redirect(environment, policy, temp);
                if (OperatingSystem.IsMacOS())
                {
                    File.WriteAllText(never, string.Empty); // asked about later, and only an existing file gets a true answer
                    environment[MacSandbox.PrivateFoldersVariable] = Path.GetFileName(temp);
                    line.AddRange(["--", MacSandbox.Tool, "-p", MacSandbox.Profile(policy), .. program]);
                }
                else
                {
                    line.InsertRange(0, [Unshare, .. Namespaces, "--"]);
                    line.AddRange(policy.Write.Select(p => "w:" + p));
                    line.AddRange(policy.Read.Concat(SystemFiles()).Select(p => "r:" + p));
                    line.AddRange(AppFolders().Select(p => "a:" + p));
                    // The shell is not process 1, which would ignore signals: sh waits for it and passes its exit code on.
                    line.AddRange(["h:" + policy.Home, "d:" + policy.Data, "--", "/bin/sh", "-c", "\"$0\" \"$@\"; exit $?", .. program]);
                }
            }
            catch
            {
                Delete(temp);
                File.Delete(never);
                Array.ForEach(own, Delete);
                throw;
            }
        }

        start.FileName = line[0];
        foreach (string argument in line.Skip(1))
            start.ArgumentList.Add(argument);
        start.Environment.Clear();
        foreach (var (name, value) in environment)
            start.Environment[name] = value;
        // The helper is a .NET program: without this its runtime leaves debugger pipes in /tmp, which exec never removes.
        start.Environment[SandboxHelper.NoDiagnostics] = "0";
        return new Run(start, temp, never, own);
    }

    /// <summary>Points every cache and temporary folder at places the command may write.</summary>
    private static void Redirect(Dictionary<string, string> environment, SandboxPolicy policy, string temp)
    {
        string cache = policy.Write[2];
        environment["TMPDIR"] = policy.Write[1];
        // .NET 11 keeps its named locks here, and without it in ~/.dotnet, where no command may write.
        if (OperatingSystem.IsLinux())
            environment["XDG_RUNTIME_DIR"] = policy.Write[1];
        environment["TMPPREFIX"] = Path.Combine(policy.Write[1], "zsh"); // zsh writes here-documents to /tmp/zsh… whatever TMPDIR says
        environment["XDG_CACHE_HOME"] = cache;
        environment["XDG_DATA_HOME"] = Path.Combine(cache, "data");
        environment["DOTNET_CLI_HOME"] = Path.Combine(cache, "dotnet");
        environment["NUGET_PACKAGES"] = Path.Combine(cache, "nuget");
        environment["NUGET_HTTP_CACHE_PATH"] = Path.Combine(cache, "nuget-http");
        environment["npm_config_cache"] = Path.Combine(cache, "npm");
        environment["CARGO_HOME"] = Path.Combine(cache, "cargo");
        environment["GOMODCACHE"] = Path.Combine(cache, "go-mod");
        environment["GOCACHE"] = Path.Combine(cache, "go-build");
        environment["GRADLE_USER_HOME"] = Path.Combine(cache, "gradle");
        environment["MAVEN_ARGS"] = $"-Dmaven.repo.local={Path.Combine(cache, "maven")}";
        environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        environment["MPLCONFIGDIR"] = Path.Combine(cache, "matplotlib"); // it complains in the output when it finds no place
        environment["GIT_TERMINAL_PROMPT"] = "0"; // a sign-in that cannot be read fails at once
        // A project inside a larger repository: that repository's .git is out of reach, so git and .NET (which fails the
        // build over it) are told not to look for one above the project.
        if (!Directory.Exists(Path.Combine(policy.Write[0], ".git")))
        {
            environment["GIT_CEILING_DIRECTORIES"] = Path.GetDirectoryName(policy.Write[0]) ?? "/";
            environment["EnableSourceControlManagerQueries"] = "false";
        }
        // Packages the user already has are used from where they are, without write access.
        string packages = Path.Combine(policy.Home, ".nuget/packages");
        if (Directory.Exists(packages))
            environment["NUGET_FALLBACK_PACKAGES"] = packages;
    }

    /// <summary>The resolver file often lives under /run, which the sandbox otherwise empties.</summary>
    private static IEnumerable<string> SystemFiles()
    {
        string resolver = AgentScope.RealPath("/etc/resolv.conf");
        return resolver.StartsWith("/run/", StringComparison.Ordinal) && File.Exists(resolver) ? [resolver] : [];
    }

    private static IEnumerable<string> AppFolders() =>
        new[] { AppContext.BaseDirectory, Path.GetDirectoryName(Environment.ProcessPath), Environment.GetEnvironmentVariable("DOTNET_ROOT") }
            .OfType<string>().Where(Directory.Exists).Select(AgentScope.RealPath);

    private static string[] Self()
    {
        string program = Environment.ProcessPath ?? throw new InvalidOperationException("The command did not run: Axiom's own path is unknown.");
        return Path.GetFileName(program) == "dotnet" ? [program, Assembly.GetEntryAssembly()!.Location] : [program];
    }

    private static string? CheckLinux()
    {
        if (LinuxSandbox.LandlockAbi() < LinuxSandbox.MinimumAbi)
            return "this kernel cannot confine it (Landlock version 3, Linux 6.2, or newer is needed). Commands work with whole-computer access only.";
        if (File.Exists(Unshare))
        {
            using Process? process = SystemTool.Start(Unshare, [.. Namespaces, "--", "/bin/sh", "-c", ":"]);
            if (process != null && process.WaitForExit(10_000) && process.ExitCode == 0)
                return TrySandbox();
        }
        return NoSandbox(AppArmorLimits(), Path.Combine(AppContext.BaseDirectory, "allow-commands.sh"));
    }

    internal static string NoSandbox(bool appArmorLimits, string script) => appArmorLimits && File.Exists(script)
        ? $"Ubuntu does not let Axiom make the sandbox that keeps commands inside the project folder. To allow it, run this once in a terminal and restart Axiom: sudo sh \"{script}\""
        : "this system does not let Axiom make a sandbox (it needs /usr/bin/unshare and unprivileged user namespaces"
            + (appArmorLimits ? "; Ubuntu 23.10 and later turn these off for apps without an AppArmor profile" : "")
            + "). Commands work with whole-computer access only.";

    private static bool AppArmorLimits()
    {
        try { return File.ReadAllText("/proc/sys/kernel/apparmor_restrict_unprivileged_userns").Trim() == "1"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// The whole sandbox once, around a command that does nothing. Some systems allow the namespaces and then refuse the
    /// mounts inside them; better one clear answer here than an odd one from every command.
    /// </summary>
    private static string? TrySandbox()
    {
        string folder = Path.Combine(AgentScope.RealPath("/tmp"), "axc-try-" + Path.GetRandomFileName()[..8]);
        try
        {
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using PosixRun run = Prepare(["/bin/sh", "-c", ":"], folder, temp =>
                new SandboxPolicy([folder, temp, temp], [], AgentScope.RealPath(Home), AgentScope.RealPath(AppDataPaths.Root)), trial: true);
            using Process process = Process.Start(run.StartInfo)!;
            process.StandardInput.Close();
            Task<string> error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(20_000))
                run.Kill(process);
            else if (process.ExitCode == 0)
                return null;
            string said = error.Wait(2000) ? error.Result.Trim() : "no answer";
            return "this system does not let Axiom confine it (" + (said.Length > 300 ? said[..300] : said) + "). Commands work with whole-computer access only.";
        }
        catch (Exception ex)
        {
            return "this system does not let Axiom confine it (" + ex.GetBaseException().Message + "). Commands work with whole-computer access only.";
        }
        finally
        {
            Delete(folder);
        }
    }

    /// <summary>A Mac app gets a short PATH, so the login shell is asked once. The answer is only ever used as text.</summary>
    private static string ReadSearchPath()
    {
        string? path = Environment.GetEnvironmentVariable("PATH");
        if (OperatingSystem.IsMacOS())
        {
            var start = new ProcessStartInfo("/bin/zsh") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true };
            start.ArgumentList.Add("-lc");
            start.ArgumentList.Add("printf '\\n%s' \"$PATH\"");
            using Process process = Process.Start(start)!;
            process.StandardInput.Close();
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            if (output.Wait(5000))
                path = output.Result.Split('\n')[^1] is { Length: > 0 } found ? found : path;
            else
                process.Kill(entireProcessTree: true);
        }
        // Relative entries would let a file in the project stand in for a system command.
        return string.Join(':', (path ?? "/usr/local/bin:/usr/bin:/bin").Split(':').Where(p => p.StartsWith('/')));
    }

    private static void Delete(string folder)
    {
        try { Directory.Delete(folder, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private sealed class Run(ProcessStartInfo start, string? temp, string? never, string[] own) : PosixRun(start)
    {
        private readonly DateTime _made = DateTime.UtcNow;

        public override void Kill(Process process)
        {
            Sweep(); // first, while nothing has been told that a child ended
            try
            {
                // Linux sandbox: unshare takes its whole PID namespace with it.
                if (!(temp != null && OperatingSystem.IsLinux()))
                {
                    process.Kill(entireProcessTree: true);
                    Libc.Kill(-process.Id, 9); // the process group, for children whose parent has gone
                }
                else
                    process.Kill();
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            Sweep();
        }

        // Nothing a confined command started stays behind: Linux ends the namespace itself, macOS is swept.
        private void Sweep()
        {
            if (temp != null && OperatingSystem.IsMacOS())
                MacSandbox.KillAll(temp, never!, _made);
        }

        public override void Dispose()
        {
            Sweep();
            if (temp != null)
            {
                Delete(temp);
                File.Delete(never!);
                Array.ForEach(own, SandboxedShell.Delete);
            }
        }
    }
}
