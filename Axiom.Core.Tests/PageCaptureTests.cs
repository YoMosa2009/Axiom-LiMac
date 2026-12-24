using Malx_AI;
using Malx_AI.Agent;
using Xunit;

namespace Axiom.Core.Tests;

/// <summary>
/// The page screenshot with the computer's own Chrome. It runs when the other tests are done: next to them a Mac at
/// GitHub had a load of 60 to 96 on three cores, and Chrome did not get to its picture within a minute.
/// </summary>
[CollectionDefinition(nameof(PageCaptureTests), DisableParallelization = true)]
[Collection(nameof(PageCaptureTests))]
public sealed class PageCaptureTests : IDisposable
{
    private readonly string _folder = AgentScope.RealPath(Directory.CreateTempSubdirectory("axiom-page-").FullName); // macOS: /var is a link

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task ALocalPageIsRenderedOnItsOwn() // take_screenshot with a url
    {
        Assert.SkipWhen(HeadlessBrowserSession.FindBrowser() == null, "No Chrome, Chromium, Edge or Brave on this computer.");
        string page = Path.Combine(_folder, "index.html");
        File.WriteAllText(page, "<!doctype html><title>Render</title><h1>Hello</h1>");
        // Ten times on GitHub's computers: on a Mac there Chrome was once ended while closing, its picture already written.
        var failures = new List<string>();
        for (int i = Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" ? 10 : 1; i > 0; i--)
        {
            // On a Mac: what the browser's processes are doing when it takes long, and what the sandbox's clean-up ended.
            string looked = "";
            using var done = new CancellationTokenSource();
            Task look = OperatingSystem.IsMacOS() ? Task.Run(async () =>
            {
                try { await Task.Delay(9000, done.Token); } catch (OperationCanceledException) { return; }
                using var ps = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/bin/sh", ["-c",
                    "uptime; ps -axo stat,comm | grep '^R' | sort | uniq -c | sort -rn | head -12; ps -axo pid,ppid,stat,etime,time,command | grep -i 'AxiomPageCapture\\|Chrome' | grep -v grep | cut -c1-230; ps -Aro %cpu,comm | head -8"]) { RedirectStandardOutput = true })!;
                looked = await ps.StandardOutput.ReadToEndAsync();
            }) : Task.CompletedTask;
            DateTime began = DateTime.UtcNow;
            try
            {
                AgentScreenshot render = await AgentPageCapture.CaptureAsync(new Uri(page).AbsoluteUri, AgentScope.Folder(_folder), TestContext.Current.CancellationToken);
                Assert.Contains(new Uri(page).AbsoluteUri, render.Description);
                Assert.True(render.Width > 0 && render.PngBytes.Length > 100);
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
            {
                failures.Add($"{i}: {began:HH:mm:ss} to {DateTime.UtcNow:HH:mm:ss} {ex.Message}\n{ex.Data["browser"]}\n{looked}\nended: "
                    + string.Join("; ", Axiom.Core.Platform.Sandbox.MacSandbox.Ended.Where(line => string.CompareOrdinal(line, $"{began:HH:mm:ss}") >= 0).Take(60)));
            }
            finally { done.Cancel(); await look; }
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }
}
