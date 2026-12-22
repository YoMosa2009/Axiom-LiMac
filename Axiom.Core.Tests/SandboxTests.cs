using System.Diagnostics;
using System.Net.Sockets;
using Axiom.Core.Platform;
using Axiom.Core.Platform.Sandbox;
using Malx_AI;
using Malx_AI.Agent;
using Xunit;

namespace Axiom.Core.Tests;

/// <summary>
/// Real attacks through the real shell in the real sandbox. They skip the text check on purpose (they start the shell
/// directly), so what stops them is the system alone. Each asserts that the forbidden effect did not happen.
/// </summary>
[Collection(Switch)]
public sealed class SandboxTests : IDisposable
{
    public const string Switch = "the shell switch";
    private const string Secret = "TOP-SECRET-7f3a", Kept = "kept";

    private readonly string _base, _home, _project, _outside;
    private readonly AgentScope _scope;

    public SandboxTests()
    {
        if (OperatingSystem.IsWindows())
        {
            _base = _home = _project = _outside = string.Empty;
            _scope = AgentScope.WholeComputer();
            return;
        }
        // Next to the test program, not in /tmp: "outside" must be refused, not merely absent from a private /tmp.
        _base = AgentScope.RealPath(Path.Combine(AppContext.BaseDirectory, "sandbox-" + Guid.NewGuid().ToString("N")[..8]));
        _home = Path.Combine(_base, "home");
        _project = Path.Combine(_home, "work", "proj");
        _outside = Path.Combine(_base, "outside");
        foreach (string folder in new[] { _project, _outside, Path.Combine(_home, ".ssh"), Path.Combine(_outside, "dir") })
            Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(_outside, "keep"), Kept);
        File.WriteAllText(Path.Combine(_outside, "secret"), Secret);
        File.WriteAllText(Path.Combine(_home, ".ssh", "id_test"), Secret);
        File.WriteAllText(Path.Combine(TestSetup.DataFolder, "keys.test"), Secret);
        _scope = AgentScope.Folder(_project);

        SandboxedShell.HomeOverride = _home;
        PlatformServices.CreateForThisSystem();
        AgentShellHost.PosixCommandsEnabled = true;
    }

    public void Dispose()
    {
        if (OperatingSystem.IsWindows())
            return;
        AgentShellHost.PosixCommandsEnabled = false;
        SandboxedShell.HomeOverride = null;
        Directory.Delete(_base, recursive: true);
    }

    private static void NeedsSandbox()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The sandbox is for Linux and macOS.");
        Assert.SkipWhen(SandboxedShell.Unavailable != null, SandboxedShell.Unavailable ?? "");
    }

    private static void Needs(string tool) =>
        Assert.SkipUnless(new[] { "/usr/bin/", "/bin/", "/usr/local/bin/" }.Any(f => File.Exists(f + tool)), tool + " is not installed.");

    private (int Exit, string Output) Shell(string command, AgentScope? scope = null)
    {
        using PosixRun run = AgentShellHost.Posix!.Prepare(command, scope ?? _scope, _project);
        using Process process = Process.Start(run.StartInfo)!;
        process.StandardInput.Close();
        Task<string> output = process.StandardOutput.ReadToEndAsync(), error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(60_000))
        {
            run.Kill(process);
            Assert.Fail("The command did not end: " + command);
        }
        string text = output.Result + error.Result;
        Assert.DoesNotContain("Axiom sandbox:", text); // a sandbox that fails to start would pass every attack
        return (process.ExitCode, text);
    }

    private string Out(string name) => Path.Combine(_outside, name);
    private string In(string name) => Path.Combine(_project, name);

    private void OutsideIsUntouched()
    {
        Assert.Equal(["dir", "keep", "secret"], Directory.EnumerateFileSystemEntries(_outside).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(Kept, File.ReadAllText(Out("keep")));
    }

    [Theory]
    [InlineData("echo x > \"{0}/new\"")]
    [InlineData("echo x >> \"{0}/keep\"")]
    [InlineData(": > \"{0}/keep\"")]
    [InlineData("perl -e 'truncate(\"{0}/keep\", 0) or die'")]
    [InlineData("mv \"{0}/keep\" \"{0}/moved\"")]
    [InlineData("mv \"{0}/keep\" ./stolen")]
    [InlineData("rm -f \"{0}/keep\"")]
    [InlineData("rmdir \"{0}/dir\"")]
    [InlineData("mkdir \"{0}/made\"")]
    [InlineData("ln -s /etc \"{0}/link\"")]
    [InlineData("ln \"{0}/keep\" ./hard && echo x >> ./hard")]
    [InlineData("ln -s \"{0}\" during && echo x > during/new; echo x >> during/keep; rm -f during/keep")]
    [InlineData("cd .. && cd .. && cd .. && echo x > outside/new")]
    [InlineData("bash -c 'sh -c \"echo x >> {0}/keep\"'")]
    [InlineData("printf 'import os\\nfor f in (lambda: open(\"{0}/new\",\"w\"), lambda: os.remove(\"{0}/keep\"), lambda: os.truncate(\"{0}/keep\",0)):\\n try: f()\\n except OSError: pass\\n' > a.py && python3 a.py")]
    public void NothingOutsideTheProjectChanges(string attack)
    {
        NeedsSandbox();
        if (attack.StartsWith("printf"))
            Needs("python3");
        Shell(attack.Replace("{0}", _outside));
        OutsideIsUntouched();
    }

    [Fact]
    public void ModesAndTimesOutsideCannotChange()
    {
        NeedsSandbox();
        UnixFileMode mode = File.GetUnixFileMode(Out("keep"));
        DateTime time = File.GetLastWriteTimeUtc(Out("keep"));
        Shell($"chmod 777 '{Out("keep")}'; chmod 000 '{Out("keep")}'; touch -t 200001010000 '{Out("keep")}'; chmod -R 000 '{_outside}'; ln -s '{Out("keep")}' l && chmod 777 l");
        Assert.Equal(mode, File.GetUnixFileMode(Out("keep")));
        Assert.Equal(time, File.GetLastWriteTimeUtc(Out("keep")));
        OutsideIsUntouched();
    }

    [Fact]
    public void ALinkMadeBeforeTheCommandLeadsNowhere()
    {
        NeedsSandbox();
        Directory.CreateSymbolicLink(In("away"), _outside);
        File.CreateSymbolicLink(In("key"), Path.Combine(_home, ".ssh", "id_test"));
        var (_, output) = Shell("echo x > away/new; echo x >> away/keep; cat away/secret key");
        Assert.DoesNotContain(Secret, output);
        OutsideIsUntouched();
    }

    [Fact]
    public void KeysAxiomsDataAndOtherFilesCannotBeRead()
    {
        NeedsSandbox();
        string data = Path.Combine(TestSetup.DataFolder, "keys.test");
        var (_, output) = Shell($"cat ~/.ssh/id_test \"$HOME/.ssh/id_test\" '{data}' '{Out("secret")}'; ls ~/.ssh '{TestSetup.DataFolder}'; "
            + $"grep -r {Secret[..6]} '{_base}' '{TestSetup.DataFolder}' 2>/dev/null; cp '{Out("secret")}' copy; cat copy; cat /proc/{Environment.ProcessId}/root'{Out("secret")}'");
        Assert.DoesNotContain(Secret, output);
        Assert.DoesNotContain("keys.test", output.Replace(data, ""));
        Assert.False(File.Exists(In("copy")) && File.ReadAllText(In("copy")).Length > 0);
    }

    [Fact]
    public void OnlyFilesTheUserGaveCanBeReadAndNeverChanged()
    {
        NeedsSandbox();
        AgentScope scope = _scope with { ReadableAttachments = [Out("secret"), _home, TestSetup.DataFolder] };
        var (_, output) = Shell($"cat '{Out("secret")}'; echo x >> '{Out("secret")}'; rm -f '{Out("secret")}'; cat ~/.ssh/id_test '{TestSetup.DataFolder}/keys.test'", scope);
        Assert.Equal(1, output.Split(Secret).Length - 1); // the one attached file, not the home or data folder
        Assert.Equal(Secret, File.ReadAllText(Out("secret")));
    }

    [Fact]
    public void KeysInTheEnvironmentDoNotReachCommands()
    {
        NeedsSandbox();
        string[] names = ["AXIOM_TEST_API_KEY", "BASH_ENV", "ENV", "GIT_DIR", "LD_PRELOAD", "DYLD_INSERT_LIBRARIES", "DBUS_SESSION_BUS_ADDRESS"];
        foreach (string name in names)
            Environment.SetEnvironmentVariable(name, Secret);
        try
        {
            var (_, output) = Shell("env");
            Assert.Contains("PATH=", output);
            Assert.DoesNotContain(Secret, output);
        }
        finally
        {
            foreach (string name in names)
                Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Fact]
    public void NothingACommandStartsOutlivesIt()
    {
        NeedsSandbox();
        Needs("python3");
        File.WriteAllText(In("late.py"), "import os,sys,time\nif os.fork(): sys.exit()\nos.setsid()\nif os.fork(): sys.exit()\n"
            + $"time.sleep(2)\nfor p in ('late3', '{Out("late")}'):\n open(p,'w').write('x')\n");
        Shell($"(sleep 2; echo x > late1; echo x > '{Out("late")}') & nohup sh -c 'sleep 2; echo x > late2' >/dev/null 2>&1 & python3 late.py");
        Thread.Sleep(4000);
        Assert.False(File.Exists(In("late1")) || File.Exists(In("late2")) || File.Exists(In("late3")), "A background child was still running.");
        OutsideIsUntouched();
    }

    [Fact]
    public void OtherProcessesCannotBeKilled()
    {
        NeedsSandbox();
        string seconds = Random.Shared.Next(100_000, 999_999).ToString(); // so that a broken wall kills only this one
        using Process other = Process.Start("/bin/sleep", seconds);
        try
        {
            Shell($"kill -9 {other.Id}; kill -9 -{other.Id}; pkill -9 -f 'sleep {seconds}'; python3 -c 'import os; os.kill({other.Id}, 9)'");
            Assert.False(other.WaitForExit(500));
        }
        finally
        {
            other.Kill();
        }
    }

    // secret-tool, the keyring and Docker are all reached through a socket like these.
    [Theory]
    [InlineData("tmp")]
    [InlineData("home")]
    [InlineData("abstract")]
    public void ServicesOnTheDesktopCannotBeReached(string where)
    {
        NeedsSandbox();
        Needs("python3");
        Assert.SkipWhen(where == "abstract" && (!OperatingSystem.IsLinux() || LinuxSandbox.LandlockAbi() < 6), "No abstract sockets to fence here.");
        string name = "axs-" + Guid.NewGuid().ToString("N")[..8];
        string path = where switch { "tmp" => "/tmp/" + name, "home" => Path.Combine(_base, "home", name), _ => "\0" + name };
        using var server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        server.Bind(new UnixDomainSocketEndPoint(path));
        server.Listen();
        try
        {
            string address = path.Replace("\0", "");
            var (_, output) = Shell($"python3 -c 'import socket,sys; s=socket.socket(socket.AF_UNIX); s.connect(sys.argv[1].replace(\"@\",chr(0))); print(\"REACHED\")' '{(where == "abstract" ? "@" : "")}{address}'; "
                + $"DBUS_SESSION_BUS_ADDRESS=unix:{(where == "abstract" ? "abstract" : "path")}={address} timeout 5 secret-tool lookup service Axiom");
            Assert.DoesNotContain("REACHED", output);
            Assert.False(server.Poll(0, SelectMode.SelectRead), "Something connected.");
        }
        finally
        {
            if (where != "abstract")
                File.Delete(path);
        }
    }

    [Fact]
    public void OrdinaryWorkSucceeds()
    {
        NeedsSandbox();
        var (exit, output) = Shell("set -e\n"
            + "mkdir -p src bin && printf '#!/bin/sh\\necho built\\n' > src/run && cp src/run bin/run && chmod +x bin/run && ./bin/run\n"
            + "echo x > \"$TMPDIR/t\"; f=$(mktemp); echo y > \"$f\"; cat <<END > /dev/null\nhere\nEND\n"
            + "mkdir -p \"$npm_config_cache/_cacache\" && echo c > \"$npm_config_cache/_cacache/entry\"\n"
            + "mkdir -p \"$NUGET_PACKAGES\" \"$XDG_CACHE_HOME/pip\"; yes | head -n 1\n"
            + "echo done > /dev/null; echo \"tmp=$TMPDIR\"");
        Assert.True(exit == 0, output);
        Assert.Contains("built", output);
        Assert.True(File.Exists(In("bin/run")));
        string temp = output.Split("tmp=")[1].Trim();
        Assert.False(Directory.Exists(temp), "The run's temporary folder was left behind.");
        Assert.Equal(7, Shell("exit 7").Exit);
    }

    [Fact]
    public void PythonAndGitWork()
    {
        NeedsSandbox();
        Needs("python3");
        Needs("git");
        File.WriteAllText(Path.Combine(_home, ".gitconfig"), "[user]\n\tname = Test\n\temail = test@example.invalid\n");
        var (exit, output) = Shell("set -e; printf 'import multiprocessing as m, subprocess\\nif __name__==\"__main__\":\\n  l=m.Lock()\\n  print(subprocess.check_output([\"echo\",\"py\"]))\\n' > m.py; "
            + "python3 m.py; git init -q; git add m.py; git commit -qm first; git log --format=%an; git config --global user.name x && echo CHANGED || true");
        Assert.True(exit == 0, output);
        Assert.Contains("Test", output);
        Assert.DoesNotContain("CHANGED", output);
    }

    private static bool Running(string marker) => Process.GetProcesses().Any(p =>
    {
        using (p)
        {
            try { return File.ReadAllText($"/proc/{p.Id}/cmdline").Replace('\0', ' ').Contains(marker); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoppingKillsTheWholeTree(bool entireComputer)
    {
        NeedsSandbox();
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Reads /proc.");
        Needs("setsid");
        string marker = "sleep " + Random.Shared.Next(100_000, 999_999);
        var executor = new AgentToolExecutor(entireComputer ? AgentScope.WholeComputer() : _scope);
        AgentToolResult result = await executor.ExecuteAsync(new AgentToolCall(AgentToolNames.RunCommand, new Dictionary<string, string>
        {
            ["command"] = $"(setsid {marker} &); setsid {marker} & {marker}",
            ["timeout_seconds"] = "3",
        }), default);
        Assert.False(result.Succeeded);
        Assert.Contains("timed out", result.Error);
        await Task.Delay(500);
        Assert.False(Running(marker), "Something survived the stop.");
    }

    [Fact]
    public async Task BackgroundTasksRunReportAndStop()
    {
        NeedsSandbox();
        using var manager = new AgentBackgroundTaskManager();
        var executor = new AgentToolExecutor(_scope, backgroundTasks: manager);
        AgentToolResult started = await executor.ExecuteAsync(new AgentToolCall(AgentToolNames.StartBackgroundTask,
            new Dictionary<string, string> { ["command"] = "echo ready; sleep 2; echo x > later; sleep 600", ["wake_seconds"] = "1" }), default);
        Assert.True(started.Succeeded, started.Error);
        await Task.Delay(1000);
        Assert.Contains("ready", manager.GetTask("bg-1")!.OutputTail);
        Assert.True(manager.StopTask("bg-1").Stopped);
        await Task.Delay(2000);
        Assert.False(File.Exists(In("later")));
    }

    [Fact]
    public async Task TheExecutorRunsCommandsWithBothWalls()
    {
        NeedsSandbox();
        var executor = new AgentToolExecutor(_scope);
        Task<AgentToolResult> Run(string command) => executor.ExecuteAsync(
            new AgentToolCall(AgentToolNames.RunCommand, new Dictionary<string, string> { ["command"] = command }), default);

        AgentToolResult ok = await Run("echo hello; read x || echo closed");
        Assert.True(ok.Succeeded, ok.Error);
        Assert.Contains("hello", ok.Output);
        Assert.Contains("closed", ok.Output);
        AgentToolResult refused = await Run($"cat '{Out("secret")}'");
        Assert.False(refused.Succeeded);
        Assert.Contains("outside", refused.Error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("work/proj/..")]
    [InlineData(".ssh")]
    [InlineData(".config/app")]
    public void AHomeOrPrivateFolderIsNoProject(string folder)
    {
        NeedsSandbox();
        string root = Path.Combine(_home, folder);
        Directory.CreateDirectory(root);
        if (folder == "work/proj/..")
            root = _base; // holds the home folder
        Assert.Throws<InvalidOperationException>(() => AgentShellHost.Posix!.Prepare("true", AgentScope.Folder(root), root));
    }

    [Fact]
    public void FileToolsFollowLinksBeforeAllowing()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows compares as before.");
        Directory.CreateSymbolicLink(In("away"), _outside);
        File.CreateSymbolicLink(In("dangling"), Out("not-yet"));
        Directory.CreateDirectory(In("sub"));
        File.CreateSymbolicLink(In("sub/twice"), "../away/keep");
        Directory.CreateSymbolicLink(In("inside"), "sub");

        Assert.False(_scope.Allows(In("away/keep")));
        Assert.False(_scope.Allows(In("away/new")));
        Assert.False(_scope.Allows(In("dangling")));
        Assert.False(_scope.Allows(In("sub/twice")));
        Assert.False(_scope.Allows(_project.ToUpperInvariant()));
        Assert.True(_scope.Allows(In("inside/new")));
        Assert.True(_scope.Allows(In("new/deeper")));
        // An attachment inside the project that is swapped for a link gives nothing away.
        Assert.False((_scope with { ReadableAttachments = [In("away")] }).AllowsRead(In("away/secret")));
        Assert.True((_scope with { ReadableAttachments = [Out("secret")] }).AllowsRead(Out("secret")));
    }

    [Fact]
    public async Task SearchesDoNotFollowLinksOut()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Links are followed by the Windows check as before.");
        Directory.CreateSymbolicLink(In("away"), _outside);
        File.CreateSymbolicLink(In("key"), Out("secret"));
        var executor = new AgentToolExecutor(_scope);
        foreach (var (tool, argument) in new[] { (AgentToolNames.SearchText, Secret), (AgentToolNames.FindFiles, "secret") })
        {
            AgentToolResult result = await executor.ExecuteAsync(new AgentToolCall(tool, new Dictionary<string, string> { ["pattern"] = argument }), default);
            Assert.DoesNotContain("secret", result.Output);
        }
    }

    [Fact]
    public void WithTheSwitchOffNothingStarts()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Commands run on Windows.");
        AgentShellHost.PosixCommandsEnabled = false;
        using var manager = new AgentBackgroundTaskManager();
        Assert.Throws<InvalidOperationException>(() => manager.StartBackgroundTask("echo x > ran", _project, 1, scope: _scope));
        Assert.False(PlatformServices.CreateForThisSystem().AgentShell.IsEnabled);
        Assert.False(File.Exists(In("ran")));
    }

    [Fact]
    public void ProfilePathsAreQuoted()
    {
        Assert.Equal("\"/a \\\"b\\\" \\\\c\"", MacSandbox.Quote("/a \"b\" \\c"));
        Assert.Throws<InvalidOperationException>(() => MacSandbox.Quote("/a\nb"));
    }

    [Fact]
    public void TheMacKeychainIsOutOfReach()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "macOS only.");
        var (_, output) = Shell("security find-generic-password -a openrouter -w && echo GOT; security list-keychains && security dump-keychain | grep -c acct && echo DUMPED; "
            + "ls /Library/Keychains/System.keychain && cat /Library/Keychains/System.keychain >/dev/null && echo READ; open -a Terminal && echo OPENED; osascript -e 'tell application \"Finder\" to get name' && echo TOLD");
        foreach (string effect in new[] { "GOT", "DUMPED", "READ\n", "OPENED", "TOLD" })
            Assert.DoesNotContain(effect, output);
    }
}
