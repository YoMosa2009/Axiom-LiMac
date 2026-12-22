using System.Diagnostics;
using Axiom.Core.Platform;
using Axiom.Core.Platform.Sandbox;
using Xunit;

namespace Axiom.Core.Tests;

/// <summary>
/// Whether macOS answers as the clean-up after a command needs it. Kills nothing but its own child. mac-test.sh runs this
/// first, and leaves the sandbox tests out when it fails: a wrong answer there would end other programs of the user.
/// </summary>
public sealed class MacSandboxProbeTests
{
    [Fact]
    public void OnlyTheConfinedProcessIsFound()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "macOS only.");
        string folder = AgentRealPath(Directory.CreateTempSubdirectory("axp-").FullName);
        string inside = Path.Combine(folder, "in"), outside = Path.Combine(folder, "out"), missing = Path.Combine(folder, "missing");
        Directory.CreateDirectory(inside);
        File.WriteAllText(outside, "");
        DateTime since = DateTime.UtcNow;
        using Process free = Process.Start("/bin/sleep", "60");
        using Process confined = Process.Start(MacSandbox.Tool,
            ["-p", $"(version 1)(allow default)(deny file-write*)(allow file-write* (subpath {MacSandbox.Quote(inside)}))", "/bin/sleep", "60"]);
        try
        {
            Thread.Sleep(1500);
            int self = Environment.ProcessId;
            string Answers(int id) => $"confined={MacSandbox.IsConfined(id)} inside={MacSandbox.MayWrite(id, inside)} "
                + $"outside={MacSandbox.MayWrite(id, outside)} missing={MacSandbox.MayWrite(id, missing)}";
            int[] all = [.. Process.GetProcesses().Select(p => p.Id)];
            int before = all.Count(id => id != self && MacSandbox.MayWrite(id, inside) && !MacSandbox.MayWrite(id, missing));
            string report = $"self: {Answers(self)}\nfree: {Answers(free.Id)}\nconfined: {Answers(confined.Id)}\n"
                + $"processes: {all.Length}; the earlier rule, with a missing file, picks {before}";
            Console.WriteLine("PROBE " + report.Replace("\n", "\nPROBE "));

            Assert.True(MacSandbox.Carrying(inside, outside, since) is [int only] && only == confined.Id, report);
            Assert.Empty(MacSandbox.Carrying(inside, missing, since));
            // One that ran before the sandbox was made is never picked, whatever the system says about it.
            Assert.Empty(MacSandbox.Carrying(inside, outside, DateTime.UtcNow.AddSeconds(3)));
            MacSandbox.Spared = 0;
        }
        finally
        {
            free.Kill();
            confined.Kill();
            Directory.Delete(folder, recursive: true);
        }
    }

    private static string AgentRealPath(string path) => Malx_AI.Agent.AgentScope.RealPath(path);
}
