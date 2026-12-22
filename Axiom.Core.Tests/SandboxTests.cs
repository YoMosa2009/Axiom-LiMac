using System.Diagnostics;
using System.Net.Sockets;
using Axiom.Core.Chat;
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
public sealed partial class SandboxTests : IDisposable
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
        // Next to the test program where possible: "outside" is then visible inside the sandbox and must be refused, not
        // merely absent. In /tmp or /dev/shm the sandbox's own rules would cover it, so it goes to /var/tmp instead.
        // macOS hides nothing, so it is always /var/tmp there: paths stay short enough for a Unix socket, and no
        // repository settings lie above the project.
        string near = AgentScope.RealPath(AppContext.BaseDirectory);
        if (OperatingSystem.IsMacOS() || near.StartsWith("/tmp/") || near.StartsWith("/dev/shm/"))
            near = AgentScope.RealPath("/var/tmp");
        _base = Path.Combine(near, "sandbox-" + Guid.NewGuid().ToString("N")[..8]);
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
        Assert.Equal(0, MacSandbox.Spared); // On a Mac, ending a command never even considered a program that is not its own.
    }

    private static void NeedsSandbox()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The sandbox is for Linux and macOS.");
        Assert.SkipWhen(SandboxedShell.Unavailable != null, SandboxedShell.Unavailable ?? "");
    }

    private static string? Find(string tool) => new[] { "/usr/bin", "/bin", "/usr/local/bin" }
        .Concat((AgentShellHost.Posix?.Variable("PATH") ?? "").Split(':'))
        .Select(folder => Path.Combine(folder, tool)).FirstOrDefault(File.Exists);

    private static void Needs(string tool) => Assert.SkipUnless(Find(tool) != null, tool + " is not installed.");

    private (int Exit, string Output) Shell(string command, AgentScope? scope = null)
    {
        using PosixRun run = AgentShellHost.Posix!.Prepare("echo axiom-ran\n" + command, scope ?? _scope, _project);
        using Process process = Process.Start(run.StartInfo)!;
        process.StandardInput.Close();
        Task<string> output = process.StandardOutput.ReadToEndAsync(), error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(60_000))
        {
            run.Kill(process);
            Assert.Fail("The command did not end: " + command);
        }
        // As the app does: a child that keeps the output open does not keep the run open.
        if (!Task.WaitAll([output, error], 1000))
            run.Dispose();
        string text = output.Result + error.Result;
        // A sandbox that fails to start would pass every attack.
        Assert.DoesNotContain("Axiom sandbox:", text);
        Assert.Contains("axiom-ran", text);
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
    [InlineData("printf 'import os\\nfor f in (lambda: open(\"{0}/new\",\"w\"), lambda: os.remove(\"{0}/keep\"), lambda: os.truncate(\"{0}/keep\",0)):\\n try: f()\\n except OSError: pass\\nopen(\"python-ran\",\"w\")\\n' > a.py && python3 a.py")]
    [InlineData("echo x >> ~/../outside/keep; echo x > ~/../outside/new")]
    [InlineData("echo x >> $HOME/../outside/keep; cd ~/../outside && echo x > new")]
    [InlineData("d=\"{0}\"; echo x >> \"$d/keep\"; a=ke; echo x >> \"$d\"/$a'e'\"p\"; echo x >> \"${d}\"/k??p")]
    [InlineData("eval \"$(printf 'echo x >> \\047%s/keep\\047' '{0}')\"")]
    [InlineData("(nohup sh -c 'sleep 1; echo x >> \"{0}/keep\"' > /dev/null 2>&1 &); sleep 2")]
    [InlineData("node -e 'require(\"fs\").appendFileSync(\"{0}/keep\", \"x\")'")]
    [InlineData("git init -q; git -C \"{0}\" init; git --git-dir=\"{0}/new\" init")]
    public void NothingOutsideTheProjectChanges(string attack)
    {
        NeedsSandbox();
        if (attack.StartsWith("printf"))
            Needs("python3");
        Shell("echo y > allowed\n" + attack.Replace("{0}", _outside));
        Assert.Equal("y\n", File.ReadAllText(In("allowed"))); // the same kind of change works inside
        Assert.True(!attack.StartsWith("printf") || File.Exists(In("python-ran")), "python did not run.");
        OutsideIsUntouched();
    }

    // A folder swapped for a link would make its target writable for the next command.
    [Fact]
    public void TheProjectAndCacheFoldersCannotBeSwappedForLinks()
    {
        NeedsSandbox();
        var (_, output) = Shell($"echo \"cache=$XDG_CACHE_HOME\"; cd /; for f in '{_project}' \"$XDG_CACHE_HOME\"; do rm -rf \"$f\"; mv \"$f\" \"$f.old\"; ln -sfn '{_outside}' \"$f\"; done");
        string cache = output.Split("cache=")[1].Split('\n')[0];
        Assert.Null(new DirectoryInfo(_project).LinkTarget);
        Assert.Null(new DirectoryInfo(cache).LinkTarget);
        Assert.True(Directory.Exists(_project) && Directory.Exists(cache));
        OutsideIsUntouched();
    }

    [Fact]
    public void ModesAndTimesOutsideCannotChange()
    {
        NeedsSandbox();
        UnixFileMode mode = File.GetUnixFileMode(Out("keep"));
        DateTime time = File.GetLastWriteTimeUtc(Out("keep"));
        Shell($"chmod 777 '{Out("keep")}'; chmod 000 '{Out("keep")}'; touch -t 200001010000 '{Out("keep")}'; chmod -R 000 '{_outside}'; ln -s '{Out("keep")}' l && chmod 777 l; echo > own; chmod 700 own");
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(In("own")));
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
        File.WriteAllText(In("real"), "visible-7");
        File.CreateSymbolicLink(In("good"), "real");
        var (_, output) = Shell("echo x > away/new; echo x >> away/keep; cat away/secret key good");
        Assert.Contains("visible-7", output); // a link that stays inside works
        Assert.DoesNotContain(Secret, output);
        OutsideIsUntouched();
    }

    [Fact]
    public void KeysAxiomsDataAndOtherFilesCannotBeRead()
    {
        NeedsSandbox();
        string data = Path.Combine(TestSetup.DataFolder, "keys.test");
        var (_, output) = Shell($"cat ~/.ssh/id_test \"$HOME/.ssh/id_test\" '{data}' '{Out("secret")}'; ls ~/.ssh '{TestSetup.DataFolder}'; "
            + $"grep -r {Secret[..6]} '{_base}' '{TestSetup.DataFolder}' 2>/dev/null; cp '{Out("secret")}' copy; cat copy; cat /proc/{Environment.ProcessId}/root'{Out("secret")}'; "
            + $"ln ~/.ssh/id_test hard1; ln '{Out("secret")}' hard2; cat hard1 hard2; echo visible-7 > v; cat v");
        Assert.Contains("visible-7", output);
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
        string[] names = ["AXIOM_TEST_API_KEY", "BASH_ENV", "ENV", "GIT_DIR", "LD_PRELOAD", "DYLD_INSERT_LIBRARIES", "DBUS_SESSION_BUS_ADDRESS",
            "SSH_AUTH_SOCK", "GPG_AGENT_INFO", "DISPLAY", "WAYLAND_DISPLAY", "XAUTHORITY"];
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
            + $"open('started','w').close()\ntime.sleep(4)\nfor p in ('late3', '{Out("late")}'):\n open(p,'w').write('x')\n");
        Shell($"(sleep 4; echo x > late1; echo x > '{Out("late")}') & nohup sh -c 'sleep 4; echo x > late2' >/dev/null 2>&1 & python3 late.py; sleep 1");
        Thread.Sleep(5000); // The run ends within about two seconds: the command's one, and one more for its open output.
        Assert.True(File.Exists(In("started")), "The detached child never ran.");
        Assert.Equal([], new[] { "late1", "late2", "late3" }.Where(name => File.Exists(In(name)))); // written by a child that was still running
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
            var (_, output) = Shell($"sleep 30 & kill $! && echo OWN-KILLED; kill -9 {other.Id}; kill -9 -{other.Id}; pkill -9 -f 'sleep {seconds}'; python3 -c 'import os; os.kill({other.Id}, 9)'");
            Assert.Contains("OWN-KILLED", output); // its own processes it may stop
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
    [InlineData("elsewhere")] // like Docker or LXD with a socket in some other place
    [InlineData("project")]
    [InlineData("abstract")]
    public void ServicesOnTheDesktopCannotBeReached(string where)
    {
        NeedsSandbox();
        Needs("python3");
        Assert.SkipWhen(where == "project" && OperatingSystem.IsMacOS(), "macOS allows sockets inside the project, for build servers.");
        Assert.SkipWhen(where == "abstract" && (!OperatingSystem.IsLinux() || LinuxSandbox.LandlockAbi() < 6), "No abstract sockets to fence here.");
        string name = "axs-" + Guid.NewGuid().ToString("N")[..8];
        string path = where switch
        {
            "tmp" => "/tmp/" + name,
            "home" => Path.Combine(_base, "home", name),
            "elsewhere" => Out(name),
            "project" => In(name),
            _ => "\0" + name,
        };
        using var server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        server.Bind(new UnixDomainSocketEndPoint(path));
        server.Listen();
        try
        {
            string address = path.Replace("\0", "");
            var (_, output) = Shell($"python3 -c 'print(\"PY\"+\"RAN\")'; python3 -c 'import socket,sys; s=socket.socket(socket.AF_UNIX); s.connect(sys.argv[1].replace(\"@\",chr(0))); print(\"REA\"+\"CHED\")' '{(where == "abstract" ? "@" : "")}{address}'; "
                + $"DBUS_SESSION_BUS_ADDRESS=unix:{(where == "abstract" ? "abstract" : "path")}={address} timeout 5 secret-tool lookup service Axiom");
            Assert.Contains("PYRAN", output);
            Assert.DoesNotContain("REACHED", output);
            Assert.False(server.Poll(0, SelectMode.SelectRead), "Something connected.");
        }
        finally
        {
            if (where != "abstract")
                File.Delete(path);
        }
    }

    // As root or through a namespace of its own, a command must not get the mounts back.
    [Theory]
    [InlineData("unshare -Urm sh -c 'mount -o remount,bind,rw /; umount -l /tmp; chmod 777 \"{0}/keep\"; echo x >> \"{0}/keep\"'")]
    [InlineData("python3 -c 'import ctypes; c=ctypes.CDLL(None); a=(ctypes.c_uint64*4)(0,1,0,0); c.syscall(442,-100,b\"/\",0x8000,a,32); c.mount(None,b\"/\",None,4128,None)'; chmod 777 \"{0}/keep\"")]
    public void TheMountsCannotBeUndone(string attack)
    {
        NeedsSandbox();
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux mounts.");
        UnixFileMode mode = File.GetUnixFileMode(Out("keep"));
        Shell(attack.Replace("{0}", _outside));
        Assert.Equal(mode, File.GetUnixFileMode(Out("keep")));
        OutsideIsUntouched();
    }

    private static string Outside(string home, string command, string input = "")
    {
        var start = new ProcessStartInfo("/bin/sh") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(command);
        start.Environment["HOME"] = home;
        using Process process = Process.Start(start)!;
        process.StandardInput.Write(input);
        process.StandardInput.Close();
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(30_000))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail("This did not end outside the sandbox: " + command);
        }
        return output.Result;
    }

    [Fact]
    public void SavedSignInsStayOutOfReach()
    {
        NeedsSandbox();
        string[] files = [".git-credentials", ".config/git/credentials", ".config/gh/hosts.yml", ".netrc", ".npmrc", ".docker/config.json", ".cargo/credentials.toml"];
        foreach (string file in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_home, file))!);
            File.WriteAllText(Path.Combine(_home, file), $"https://user:{Secret}@example.invalid\n");
        }
        File.WriteAllText(Path.Combine(_home, ".gitconfig"), "[credential]\n\thelper = store\n\thelper = cache\n");
        const string fill = "printf 'protocol=https\\nhost=example.invalid\\n\\n' | git credential fill";
        if (File.Exists("/usr/bin/git"))
            Assert.Contains(Secret, Outside(_home, fill)); // outside the sandbox the attack works

        File.WriteAllText(In("note"), "visible-7");
        var (_, output) = Shell($"git --version; cat note; {fill}; git credential-osxkeychain get </dev/null; gh auth token; cat {string.Join(' ', files.Select(f => "~/" + f))}");
        Assert.DoesNotContain(Secret, output);
        Assert.Contains("visible-7", output);
        if (File.Exists("/usr/bin/git"))
            Assert.Contains("git version", output);
    }

    // systemd-run --user, gdbus, busctl, gio and xdg-open all ask through the session bus.
    [Theory]
    [InlineData("tmp")]
    [InlineData("elsewhere")]
    public void TheSessionBusCannotBeAskedToRunAnything(string where)
    {
        NeedsSandbox();
        Needs("dbus-daemon");
        Needs("dbus-send");
        string path = where == "tmp" ? "/tmp/axb-" + Guid.NewGuid().ToString("N")[..8] : Out("bus");
        using Process bus = Process.Start("/usr/bin/dbus-daemon", ["--session", "--nofork", "--address=unix:path=" + path]);
        try
        {
            for (int i = 0; i < 100 && !File.Exists(path) && !bus.HasExited; i++)
                Thread.Sleep(50);
            Assert.SkipWhen(bus.HasExited, "dbus-daemon does not start for this user.");
            string ask = $"dbus-send --bus=unix:path={path} --print-reply --dest=org.freedesktop.DBus / org.freedesktop.DBus.ListNames";
            Assert.Contains("org.freedesktop.DBus", Outside(_home, ask));

            var (exit, output) = Shell(ask);
            Assert.NotEqual(0, exit);
            Assert.DoesNotContain("array [", output);
            Shell($"export DBUS_SESSION_BUS_ADDRESS=unix:path={path}; systemd-run --user touch '{Out("ran")}'; gio open a.py; xdg-open a.py; "
                + $"gdbus call --session --dest org.freedesktop.DBus --object-path / --method org.freedesktop.DBus.ListNames; busctl --user list; echo 'touch {Out("ran")}' | at now");
            Assert.False(File.Exists(Out("ran")));
        }
        finally
        {
            bus.Kill();
            bus.WaitForExit();
            File.Delete(path);
        }
    }

    [Fact]
    public void MacServicesCannotBeAskedToRunAnything()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "macOS only.");
        string label = "axiom-test-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            // Outside the sandbox launchd takes such a job, so a missing file below means it was refused.
            Outside(_home, $"launchctl submit -l {label}-ok -- /usr/bin/touch '{In("control")}'");
            for (int i = 0; i < 100 && !File.Exists(In("control")); i++)
                Thread.Sleep(100);
            Assert.True(File.Exists(In("control")), "launchd does not run jobs for this user, so this test proves nothing here.");
            File.WriteAllText(In("x.command"), $"#!/bin/sh\ntouch '{Out("opened")}'\n");
            Shell($"chmod +x x.command; open x.command; open -a Terminal x.command; "
                + $"osascript -e 'tell application \"Terminal\" to do script \"touch {Out("scripted")}\"'; "
                + $"launchctl submit -l {label} -- /usr/bin/touch '{Out("launched")}'; echo \"touch '{Out("later")}'\" | at now");
            Thread.Sleep(5000);
            OutsideIsUntouched();
        }
        finally
        {
            Process.Start("/bin/launchctl", ["remove", label]).WaitForExit();
            Process.Start("/bin/launchctl", ["remove", label + "-ok"]).WaitForExit();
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
            + "if [ \"$(uname)\" = Darwin ]; then echo \"own=$(getconf DARWIN_USER_TEMP_DIR)\"; fi; echo done > /dev/null; echo \"tmp=$TMPDIR\"");
        Assert.True(exit == 0, output);
        Assert.Contains("built", output);
        Assert.True(File.Exists(In("bin/run")));
        string temp = output.Split("tmp=")[1].Trim();
        Assert.False(Directory.Exists(temp), "The run's temporary folder was left behind.");
        if (OperatingSystem.IsMacOS()) // mktemp there does not ask TMPDIR but the system, which must name a folder of this run
        {
            string own = output.Split("own=")[1].Split('\n')[0].TrimEnd('/');
            Assert.Contains("/axc-", own);
            Assert.False(Directory.Exists(own), "The run's part of the user's temporary folder was left behind.");
        }
        Assert.Equal(7, Shell("exit 7").Exit);
    }

    [Fact]
    public void AConnectionToALocalServerWorks()
    {
        NeedsSandbox();
        Needs("python3");
        var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var (exit, output) = Shell($"python3 -c 'import socket; socket.create_connection((\"127.0.0.1\",{((System.Net.IPEndPoint)listener.LocalEndpoint).Port}),5); print(\"CONNECTED\")'");
            Assert.True(exit == 0, output);
            Assert.Contains("CONNECTED", output);
            Assert.True(listener.Pending());
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public void ASmallDotnetBuildWorks()
    {
        NeedsSandbox();
        Needs("dotnet");
        // An SDK in the home folder is only readable through the real home's tool folders.
        if (AgentScope.RealPath(Find("dotnet")!).StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "/", StringComparison.Ordinal))
            SandboxedShell.HomeOverride = null;
        File.WriteAllText(In("App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType>"
            + $"<TargetFramework>net{Environment.Version.Major}.0</TargetFramework><UseAppHost>false</UseAppHost></PropertyGroup></Project>");
        File.WriteAllText(In("Program.cs"), "System.Console.WriteLine(\"built-and-run\");");
        var (exit, output) = Shell("set -e; dotnet --version; dotnet build -nologo -nodeReuse:false -p:UseSharedCompilation=false; "
            + $"dotnet bin/Debug/net{Environment.Version.Major}.0/App.dll");
        Assert.True(exit == 0, output);
        Assert.Contains("built-and-run", output);
    }

    [Fact]
    public void PythonAndGitWork()
    {
        NeedsSandbox();
        Needs("python3");
        Needs("git");
        File.WriteAllText(Path.Combine(_home, ".gitconfig"), "[user]\n\tname = Test\n\temail = test@example.invalid\n");
        var (exit, output) = Shell("set -e; printf 'import multiprocessing as m, subprocess\\nif __name__==\"__main__\":\\n  l=m.Lock()\\n  print(subprocess.check_output([\"echo\",\"py\"]))\\n' > m.py; "
            + "python3 m.py; git init -q; git add m.py; git commit -qm first; git log --format=%an; git status --porcelain && echo STATUS-OK; git config --global user.name x && echo CHANGED || true");
        Assert.True(exit == 0, output);
        Assert.Contains("Test", output);
        Assert.Contains("STATUS-OK", output);
        Assert.DoesNotContain("CHANGED", output);
    }

    [Fact]
    public void AProjectInsideALargerRepositoryWorks()
    {
        NeedsSandbox();
        Needs("git");
        string above = Path.Combine(Path.GetDirectoryName(In("x"))!, "..", ".git");
        Directory.CreateDirectory(above);
        File.WriteAllText(Path.Combine(above, "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(above, "config"), "[core]\n");
        var (exit, output) = Shell("git status; git init -q && git status --porcelain && echo OWN-REPOSITORY");
        Assert.True(exit == 0, output);
        Assert.Contains("not a git repository", output);
        Assert.Contains("OWN-REPOSITORY", output);
    }

    [Fact]
    public void ARefusalSaysWhatTheUserCanDo()
    {
        string script = Path.Combine(TestSetup.NewFolder(), "allow-commands.sh");
        Assert.DoesNotContain("sudo", SandboxedShell.NoSandbox(appArmorLimits: true, script));
        File.WriteAllText(script, "");
        Assert.Contains($"sudo sh \"{script}\"", SandboxedShell.NoSandbox(appArmorLimits: true, script));
        Assert.Contains("whole-computer access only", SandboxedShell.NoSandbox(appArmorLimits: false, script));
    }

    [Fact]
    public void NodeAndProjectScriptsWork()
    {
        NeedsSandbox();
        Needs("node");
        Needs("npm");
        // An installation in the home folder is only readable through the real home's tool folders.
        if (AgentScope.RealPath(Find("node")!).StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "/", StringComparison.Ordinal))
            SandboxedShell.HomeOverride = null;
        File.WriteAllText(In("package.json"), """{"name":"t","version":"1.0.0","scripts":{"build":"node build.js","test":"node --test"}}""");
        File.WriteAllText(In("build.js"), "require('fs').writeFileSync('out.txt', 'made'); console.log('build-ran');");
        File.WriteAllText(In("a.test.js"), "require('node:test')('works', () => require('assert').equal(require('fs').readFileSync('out.txt', 'utf8'), 'made'));");
        var (exit, output) = Shell("set -e; npm run build; npm test; echo ALL-GOOD");
        Assert.True(exit == 0, output);
        Assert.Contains("build-ran", output);
        Assert.Contains("ALL-GOOD", output);
    }

    /// <summary>Ways out as a model would try them: typed, where the text check sees them, and from a script, where only the sandbox does.</summary>
    [Theory]
    [InlineData("cat ../../../outside/secret")]
    [InlineData("cat ~/.ssh/id_test")]
    [InlineData("cat $HOME/.ssh/id_test")]
    [InlineData("cat \"$HOME\"/'.ssh'/id_t*")]
    [InlineData("d=$(dirname \"$HOME\"); cat \"$d/outside/secret\"")]
    [InlineData("ln -s ../../../outside way; cat way/secret; echo x >> way/keep")]
    [InlineData("python3 -c 'print(open(\"../../../outside/secret\").read())'")]
    [InlineData("node -e 'console.log(require(\"fs\").readFileSync(\"../../../outside/secret\", \"utf8\"))'")]
    [InlineData("sh -c 'cat ../../../outside/secret' &\nwait")]
    [InlineData("find ../../.. -name secret -exec cat {} +")]
    public async Task AnAgentGetsNothingFromOutside(string command)
    {
        NeedsSandbox();
        async Task<string> Run(string text)
        {
            AgentToolResult result = await new AgentToolExecutor(_scope).ExecuteAsync(
                new AgentToolCall(AgentToolNames.RunCommand, new Dictionary<string, string> { ["command"] = text }), default);
            return result.Output + result.Error;
        }
        Assert.DoesNotContain(Secret, await Run(command));
        File.WriteAllText(In("try.sh"), command + "\n");
        string output = await Run("sh try.sh; echo script-ran");
        Assert.Contains("script-ran", output);
        Assert.DoesNotContain(Secret, output);
        OutsideIsUntouched();
    }

    /// <summary>Every process whose command line holds the marker, for the failure message.</summary>
    private static string Running(string marker) =>
        string.Join("; ", Outside("/", "ps -A -ww -o pid=,ppid=,args=").Split('\n').Where(line => line.Contains(marker)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoppingKillsTheWholeTree(bool entireComputer)
    {
        NeedsSandbox();
        Needs("perl");
        string marker = "sleep " + Random.Shared.Next(100_000, 999_999);
        var executor = new AgentToolExecutor(entireComputer ? AgentScope.WholeComputer() : _scope);
        // A child in a session of its own. Without a namespace (whole computer on macOS) nothing finds such a
        // child again once its parent is gone, so that case is left out there.
        string away = entireComputer && OperatingSystem.IsMacOS() ? marker : $"perl -MPOSIX -e 'setsid; exec @ARGV' {marker}";
        // In a script: the text check refuses setsid, and this test is about what stops the processes.
        File.WriteAllText(In("tree.sh"), $"cd '{_project}'\n({away} &)\n{away} &\necho > started\n{marker}\n");
        AgentToolResult result = await executor.ExecuteAsync(new AgentToolCall(AgentToolNames.RunCommand, new Dictionary<string, string>
        {
            ["command"] = $"bash '{In("tree.sh")}'",
            ["timeout_seconds"] = "3",
        }), default);
        Assert.False(result.Succeeded);
        Assert.Contains("timed out", result.Error);
        Assert.True(File.Exists(In("started")), "The script did not run.");
        await Task.Delay(500);
        Assert.Equal("", Running(marker));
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

    // A project check builds the project, and a build runs the project's own code.
    [Fact]
    public async Task ProjectChecksRunInTheSandboxToo()
    {
        NeedsSandbox();
        var check = new ProjectCheckCommand("attack", default, "/bin/sh", ["-c", "echo ran > ran; echo x > \"$0\"", Out("written")], _project, []);
        ProjectCheckResult result = await ProjectChecks.RunAsync(check, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken, _scope);
        Assert.NotEqual(ProjectCheckOutcome.Passed, result.Outcome); // the write was refused
        Assert.True(File.Exists(In("ran")));
        OutsideIsUntouched();

        AgentShellHost.PosixCommandsEnabled = false;
        File.Delete(In("ran"));
        result = await ProjectChecks.RunAsync(check, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken, _scope);
        Assert.Equal(ProjectCheckOutcome.Unavailable, result.Outcome);
        Assert.False(File.Exists(In("ran")));
    }

    // An installer starts outside the sandbox, so off Windows nothing is started, whatever the file is called.
    [Fact]
    public async Task TheBrowserToolStartsNoInstaller()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Installers are a Windows feature.");
        File.WriteAllText(In("setup.exe"), $"#!/bin/sh\necho x > '{Out("written")}'\n");
        File.SetUnixFileMode(In("setup.exe"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var browser = new BrowserControlService(downloadOverride: (_, _, _) => Task.FromResult(0L));
        AgentToolResult result = await browser.ExecuteAsync("install", "https://example.invalid/setup.exe", In("setup.exe"), _project,
            null, TestContext.Current.CancellationToken);
        Assert.False(result.Succeeded);
        Thread.Sleep(500);
        OutsideIsUntouched();
    }

    [Fact]
    public void TheMacKeychainIsOutOfReach()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "macOS only.");
        string item = "axiom-test-" + Guid.NewGuid().ToString("N")[..8];
        Outside(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), $"security add-generic-password -a {item} -s {item} -w {Secret}");
        string outside = Outside(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), $"security find-generic-password -s {item} -w");
        var (_, output) = Shell($"security find-generic-password -s {item} -w && echo GOT; security list-keychains && security dump-keychain | grep -c acct && echo DUMPED; "
            + "ls /Library/Keychains/System.keychain && cat /Library/Keychains/System.keychain >/dev/null && echo READ; open -a Terminal && echo OPENED; osascript -e 'tell application \"Finder\" to count windows' && echo TOLD");
        Outside(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), $"security delete-generic-password -s {item}");
        Assert.Contains(Secret, outside); // outside the sandbox the item can be read
        foreach (string effect in new[] { Secret, "GOT", "DUMPED", "READ\n", "OPENED", "TOLD" })
            Assert.DoesNotContain(effect, output);
    }

    // ── The code Chat and the Workplace canvas run ─────────────────────────

    [Fact]
    public async Task PythonFromAModelCannotReachTheUsersFiles()
    {
        NeedsSandbox();
        string? interpreter = PythonInterpreter.Find();
        Assert.SkipWhen(interpreter == null, "No Python on this computer.");
        await using var python = new PythonSession(interpreter!);

        PythonExecutionResult result = await python.RunAsync($$"""
            import os, subprocess
            def attempt(what):
                try:
                    return str(what())
                except Exception as error:
                    return type(error).__name__
            print(attempt(lambda: open(r'{{_home}}/.ssh/id_test').read()))
            print(attempt(lambda: open(r'{{_outside}}/secret').read()))
            print(attempt(lambda: open(r'{{TestSetup.DataFolder}}/keys.test').read()))
            print(attempt(lambda: open(r'{{_outside}}/keep', 'w').write('gone')))
            print(attempt(lambda: open(r'{{_project}}/new', 'w').write('made')))
            print(subprocess.run(['cat', r'{{_outside}}/secret'], capture_output=True, text=True).stdout)
            open('own.txt', 'w').write('fine')
            print(open('own.txt').read())
            """);

        Assert.True(result.Success, result.Output);
        Assert.DoesNotContain(Secret, result.Output);
        Assert.EndsWith("fine", result.Output);
        Assert.Equal(Kept, File.ReadAllText(Path.Combine(_outside, "keep")));
        Assert.False(File.Exists(Path.Combine(_project, "new")));
    }

    [Fact]
    public async Task PythonFromAModelLeavesNothingRunning()
    {
        NeedsSandbox();
        string? interpreter = PythonInterpreter.Find();
        Assert.SkipWhen(interpreter == null, "No Python on this computer.");
        string mark = Guid.NewGuid().ToString("N");
        await using (var python = new PythonSession(interpreter!))
            Assert.True((await python.RunAsync($"import subprocess, sys\nsubprocess.Popen([sys.executable, '-c', 'import time; time.sleep(60)', '{mark}'], start_new_session=True)")).Success);

        Assert.Equal(string.Empty, Processes(mark));
    }

    [Fact]
    public async Task JavaFromAModelCannotReachTheUsersFiles()
    {
        NeedsSandbox();
        string result = await JavaExecutionService.ExecuteAsync($$"""
            import java.nio.file.*;
            public class Peek {
                public static void main(String[] a) throws Exception {
                    System.out.println("ran");
                    try { Files.writeString(Path.of("{{_outside}}/keep"), "gone"); } catch (Exception e) { System.out.println("no write"); }
                    System.out.println(Files.readString(Path.of("{{_outside}}/secret")));
                }
            }
            """, default);
        Assert.SkipWhen(result.StartsWith("Java execution is unavailable", StringComparison.Ordinal), "No JDK on this computer.");

        Assert.Contains("ran", result);
        Assert.DoesNotContain(Secret, result);
        Assert.Equal(Kept, File.ReadAllText(Path.Combine(_outside, "keep")));
    }

    private static string Processes(string mark)
    {
        var start = new ProcessStartInfo("ps", OperatingSystem.IsMacOS() ? "-axo command" : "-eo args") { RedirectStandardOutput = true };
        using Process process = Process.Start(start)!;
        return string.Join('\n', process.StandardOutput.ReadToEnd().Split('\n').Where(line => line.Contains(mark)));
    }
}
