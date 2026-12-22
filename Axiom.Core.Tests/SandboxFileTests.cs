using System.Diagnostics;
using Axiom.Core.Platform.Sandbox;
using Malx_AI;
using Malx_AI.Agent;
using Xunit;

namespace Axiom.Core.Tests;

/// <summary>The file tools, which run inside Axiom and so outside the sandbox, against links a command puts in their way.</summary>
public sealed partial class SandboxTests
{
    private AgentToolExecutor Tools(AgentFileBackup? backup = null) => new(_scope, backup,
        screenCaptureAsync: (_, _) => Task.FromResult((new byte[] { 1, 2, 3 }, 1, 1)));

    private static Task<AgentToolResult> Call(AgentToolExecutor tools, string tool, params (string Name, string Value)[] arguments) =>
        tools.ExecuteAsync(new AgentToolCall(tool, arguments.ToDictionary(a => a.Name, a => a.Value)), default);

    private Dictionary<string, string> OutsideFiles() => Directory.EnumerateFiles(_outside, "*", SearchOption.AllDirectories)
        .Concat(Directory.EnumerateDirectories(_outside, "*", SearchOption.AllDirectories))
        .ToDictionary(p => p, p => File.Exists(p) ? File.ReadAllText(p) : "(folder)");

    [Fact]
    public async Task FoldersSwappedForLinksWhileTheToolsWorkLeadNowhere()
    {
        NeedsSandbox();
        foreach (string name in new[] { "f", "only-outside" })
            File.WriteAllText(Out("dir/" + name), Secret);
        Directory.CreateDirectory(In("d"));
        File.WriteAllText(In("d/f"), "inside\n");
        File.WriteAllText(In("g"), "inside\n");
        Dictionary<string, string> before = OutsideFiles();

        // A confined command: the folder and the file change places with links to outside, as fast as it can.
        using PosixRun run = AgentShellHost.Posix!.Prepare($"ln -s '{Out("dir")}' L; ln -s '{Out("secret")}' l; "
            + "perl -e 'while (1) { rename(\"d\",\"D\"); rename(\"L\",\"d\"); rename(\"d\",\"L\"); rename(\"D\",\"d\"); "
            + "rename(\"g\",\"G\"); rename(\"l\",\"g\"); rename(\"g\",\"l\"); rename(\"G\",\"g\") }'", _scope, _project);
        using Process swapping = Process.Start(run.StartInfo)!;
        swapping.StandardInput.Close();
        var returned = new System.Text.StringBuilder();
        int worked = 0, refused = 0;
        try
        {
            AgentToolExecutor tools = Tools(new AgentFileBackup(Path.Combine(TestSetup.DataFolder, "backup-" + Guid.NewGuid().ToString("N"))));
            for (var clock = Stopwatch.StartNew(); clock.Elapsed < TimeSpan.FromSeconds(8);)
                foreach (var call in new[]
                {
                    Call(tools, AgentToolNames.ReadFile, ("path", "d/f")),
                    Call(tools, AgentToolNames.ReadFile, ("path", "g")),
                    Call(tools, AgentToolNames.WriteFile, ("path", "d/f"), ("content", "inside\n")),
                    Call(tools, AgentToolNames.WriteFile, ("path", "g"), ("content", "inside\n")),
                    Call(tools, AgentToolNames.WriteFile, ("path", "d/new/deeper/x"), ("content", "x")),
                    Call(tools, AgentToolNames.AppendFile, ("path", "d/added"), ("content", "x")),
                    Call(tools, AgentToolNames.EditFile, ("path", "d/f"), ("old_string", "inside"), ("new_string", "inside")),
                    Call(tools, AgentToolNames.ListDirectory, ("path", "d")),
                    Call(tools, AgentToolNames.FindFiles, ("pattern", "*")),
                    Call(tools, AgentToolNames.SearchText, ("pattern", "TOP-SECRET")),
                    Call(tools, AgentToolNames.TakeScreenshot, ("save_path", "d/shot.png"), ("delay_ms", "0")),
                })
                {
                    AgentToolResult result = await call;
                    returned.Append(result.Output).Append(result.Error);
                    if (result.Succeeded) worked++; else refused++;
                }
        }
        finally
        {
            bool early = swapping.HasExited;
            run.Kill(swapping);
            swapping.WaitForExit();
            Assert.False(early, "The swapping command stopped early: " + swapping.StandardError.ReadToEnd());
        }
        Assert.DoesNotContain("7f3a", returned.ToString());
        Assert.DoesNotContain("only-outside", returned.ToString());
        Assert.Equal(before, OutsideFiles());
        Assert.True(worked > 50 && refused > 50, $"The race did not happen: {worked} worked, {refused} refused.");
    }

    [Fact]
    public async Task AFileWithASecondNameOutsideIsNotChanged()
    {
        NeedsSandbox();
        Assert.Equal("", Outside("/", $"ln '{Out("keep")}' '{In("hard")}' 2>&1"));
        AgentToolExecutor tools = Tools();
        foreach (var call in new[]
        {
            Call(tools, AgentToolNames.WriteFile, ("path", "hard"), ("content", "changed")),
            Call(tools, AgentToolNames.AppendFile, ("path", "hard"), ("content", "changed")),
            Call(tools, AgentToolNames.EditFile, ("path", "hard"), ("old_string", Kept), ("new_string", "changed")),
            Call(tools, AgentToolNames.TakeScreenshot, ("save_path", "hard"), ("delay_ms", "0")),
        })
        {
            AgentToolResult result = await call;
            Assert.False(result.Succeeded);
            Assert.Contains("hard links", result.Error);
        }
        OutsideIsUntouched();
        Assert.True((await Call(tools, AgentToolNames.ReadFile, ("path", "hard"))).Succeeded);
    }

    [Fact]
    public async Task TheFileToolsStillWorkInTheProject()
    {
        NeedsSandbox();
        AgentToolExecutor tools = Tools();
        AgentToolResult wrote = await Call(tools, AgentToolNames.WriteFile, ("path", "a/b/c.txt"), ("content", "a long first version\n"));
        Assert.True(wrote.Succeeded, wrote.Error);
        await Call(tools, AgentToolNames.WriteFile, ("path", "a/b/c.txt"), ("content", "one\n"));
        await Call(tools, AgentToolNames.AppendFile, ("path", "a/b/c.txt"), ("content", "two\n"));
        await Call(tools, AgentToolNames.EditFile, ("path", "a/b/c.txt"), ("old_string", "two"), ("new_string", "three"));
        Assert.Equal("one\nthree\n", File.ReadAllText(In("a/b/c.txt")));
        Assert.Contains("three", (await Call(tools, AgentToolNames.ReadFile, ("path", "a/b/c.txt"))).Output);
        Assert.Contains("c.txt:2", (await Call(tools, AgentToolNames.SearchText, ("pattern", "three"))).Output);
        Assert.Contains("c.txt", (await Call(tools, AgentToolNames.FindFiles, ("pattern", "*.txt"))).Output);
        Assert.Contains("c.txt", (await Call(tools, AgentToolNames.FindFiles, ("pattern", "a/*.txt"))).Output);
        Assert.Contains("no matching files", (await Call(tools, AgentToolNames.FindFiles, ("pattern", _outside + "/*"))).Output);
        Assert.Contains("no matching files", (await Call(tools, AgentToolNames.FindFiles, ("pattern", "../outside/*"))).Output);
        Assert.Contains("dir   b", (await Call(tools, AgentToolNames.ListDirectory, ("path", "a"))).Output);
        Assert.True((await Call(tools, AgentToolNames.TakeScreenshot, ("save_path", "shots/s.png"), ("delay_ms", "0"))).Succeeded);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(In("shots/s.png")));
    }

    // Undo writes too, at a time of the user's choosing.
    [Fact]
    public void UndoDoesNotWriteThroughALink()
    {
        NeedsSandbox();
        Directory.CreateDirectory(In("d"));
        File.WriteAllText(In("d/keep"), "before");
        var journal = new AgentRunJournal(Path.Combine(TestSetup.DataFolder, "journal-" + Guid.NewGuid().ToString("N")));
        journal.BeforeChange(In("d/keep"), _scope);
        journal.BeforeChange(In("d/made"), _scope);
        File.WriteAllText(In("d/keep"), Kept);
        File.WriteAllText(In("d/made"), Kept);
        journal.Seal();
        Directory.Move(In("d"), In("moved"));
        File.WriteAllText(Out("made"), Kept);
        File.SetLastWriteTimeUtc(Out("keep"), File.GetLastWriteTimeUtc(In("moved/keep")));
        Directory.CreateSymbolicLink(In("d"), _outside);

        AgentUndoResult undone = journal.Undo();

        Assert.Equal(Kept, File.ReadAllText(Out("keep")));
        Assert.Equal(Kept, File.ReadAllText(Out("made")));
        Assert.Empty(undone.Restored);
        Assert.Empty(undone.Removed);
    }

    [Fact]
    public void UndoKeepsAScriptExecutable()
    {
        NeedsSandbox();
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        File.WriteAllText(In("run.sh"), "old");
        File.SetUnixFileMode(In("run.sh"), mode);
        var journal = new AgentRunJournal(Path.Combine(TestSetup.DataFolder, "journal-" + Guid.NewGuid().ToString("N")));
        journal.BeforeChange(In("run.sh"), _scope);
        File.WriteAllText(In("run.sh"), "new");
        journal.Seal();

        journal.Undo();

        Assert.Equal("old", File.ReadAllText(In("run.sh")));
        Assert.Equal(mode, File.GetUnixFileMode(In("run.sh")));
    }

    [Fact]
    public async Task ProjectChecksUseTheAgentsScope()
    {
        NeedsSandbox();
        Directory.CreateDirectory(In("app"));
        Directory.CreateDirectory(In("shared"));
        File.WriteAllText(In("shared/code"), "shared");
        var check = new ProjectCheckCommand("build", default, "/bin/sh", ["-c", "cat ../shared/code > built"], In("app"), []);
        Task<ProjectCheckResult> Run(ProjectCheckCommand command, AgentScope? scope) =>
            ProjectChecks.RunAsync(command, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken, scope);

        Assert.Equal(ProjectCheckOutcome.Passed, (await Run(check, _scope)).Outcome);
        Assert.Equal("shared", File.ReadAllText(In("app/built")));

        Assert.Equal(ProjectCheckOutcome.Unavailable, (await Run(check, null)).Outcome);
        // The check's folder swapped for a link to outside must not become the writable root.
        Directory.CreateSymbolicLink(In("away"), _outside);
        var swapped = check with { WorkingDirectory = In("away"), Arguments = ["-c", "echo x > written"] };
        Assert.Equal(ProjectCheckOutcome.Unavailable, (await Run(swapped, _scope)).Outcome);
        Assert.Equal(ProjectCheckOutcome.Unavailable, (await Run(swapped with { WorkingDirectory = _outside }, _scope)).Outcome);
        OutsideIsUntouched();
    }

    // The helper is a .NET program; its runtime's debugger pipes must not pile up in /tmp.
    [Fact]
    public void AWholeComputerCommandLeavesNothingInTmp()
    {
        NeedsSandbox();
        var (_, output) = Shell("echo \"pid=$$ diagnostics=${DOTNET_EnableDiagnostics-unset}\"", AgentScope.WholeComputer());
        Assert.Contains("diagnostics=unset", output);
        string pid = output.Split("pid=")[1].Split(' ')[0];
        Assert.DoesNotContain(Directory.EnumerateFileSystemEntries("/tmp"),
            entry => entry.Contains($"dotnet-diagnostic-{pid}-") || entry.Contains($"clr-debug-pipe-{pid}-"));
    }

    [Fact]
    public void ATaskThatCannotStartLeavesNoTemporaryFolder()
    {
        NeedsSandbox();
        string[] Folders() => Directory.GetDirectories("/tmp", "axc-*");
        string[] before = Folders();
        using var manager = new AgentBackgroundTaskManager();
        // Too long for the system to pass to a program, so starting it throws.
        Assert.ThrowsAny<System.ComponentModel.Win32Exception>(() =>
            manager.StartBackgroundTask("echo " + new string('a', 3_000_000), _project, 1, scope: _scope));
        Assert.Equal(before, Folders());
    }
}
