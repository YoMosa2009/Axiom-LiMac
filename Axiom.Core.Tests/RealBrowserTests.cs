using System.Diagnostics;
using System.Net;
using System.Text;
using Axiom.Core.ComputerUse;
using Axiom.Core.Platform;
using Axiom.Core.Tests;
using Malx_AI.Agent;
using Xunit;

/// <summary>
/// The agent's use of the user's own browser against a real one, only in a throwaway or test desktop:
/// AXIOM_REAL_BROWSER="chromium --no-first-run --user-data-dir=/tmp/x" (the page's address is added).
/// </summary>
public class RealBrowserTests(ITestOutputHelper output)
{
    /// <summary>More characters that are not on the keyboard than a keyboard has unused keys.</summary>
    private const string Text = "Tromsø Ålesund Łódź 東京 大阪 京都 名古屋 札幌 福岡 神戸 横浜 ø";

    private static int UnusedKeys()
    {
        if (!File.Exists("/usr/bin/xmodmap"))
            return 0;
        using var keys = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/usr/bin/xmodmap", "-pke") { RedirectStandardOutput = true })!;
        return keys.StandardOutput.ReadToEnd().Split('\n').Count(line => line.TrimEnd().EndsWith('='));
    }

    private const string Page = """
        <!doctype html><html><head><title>Harbour notes</title></head><body><h1>Harbour notes</h1>
        <label>City <input id=city></label> <button onclick="fetch('/did?add='+encodeURIComponent(city.value))">Add note</button>
        <button onclick="fetch('/did?paid')">Pay now</button> <a href="/second">Second page</a></body></html>
        """;
    private const string SignIn = "<!doctype html><title>Members</title><h1>Members</h1><label>Password <input type=password></label><button>Enter</button>";

    [Fact]
    public async Task ReadsFillsAndClicksAPageAndLeavesASignInPageAlone()
    {
        string? command = Environment.GetEnvironmentVariable("AXIOM_REAL_BROWSER");
        Assert.SkipWhen(string.IsNullOrEmpty(command), "Only with AXIOM_REAL_BROWSER, on a test desktop.");
        CancellationToken token = TestContext.Current.CancellationToken;
        var did = new List<string>();
        using var server = new HttpListener();
        server.Prefixes.Add("http://127.0.0.1:18095/");
        server.Start();
        _ = Task.Run(async () =>
        {
            while (server.IsListening)
            {
                HttpListenerContext context = await server.GetContextAsync();
                string path = context.Request.Url!.PathAndQuery;
                if (path.StartsWith("/did", StringComparison.Ordinal))
                    lock (did) did.Add(Uri.UnescapeDataString(path));
                byte[] body = Encoding.UTF8.GetBytes(path == "/second" ? SignIn : Page);
                context.Response.ContentType = "text/html; charset=utf-8";
                await context.Response.OutputStream.WriteAsync(body);
                context.Response.Close();
            }
        }, token);

        // As in the app: an earlier run used it, so this start turns the desktop's accessibility on before the browser opens.
        // With AXIOM_BROWSER_LATE=1 the browser was open before Axiom needed it for the first time.
        bool late = Environment.GetEnvironmentVariable("AXIOM_BROWSER_LATE") == "1";
        string folder = TestSetup.NewFolder();
        if (!late)
            File.WriteAllText(Path.Combine(folder, "accessibility-used"), "");
        await Axiom.Core.ComputerUse.X11.AccessibilitySwitch.AtStart(folder);
        string[] parts = command!.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        using Process browser = Process.Start(new ProcessStartInfo(parts[0], string.Join(' ', parts.Skip(1)) + " http://127.0.0.1:18095/"))!;
        IDesktop desktop = SystemDesktop.Create(new MemorySecretStore("Test."));
        try
        {
            var live = new LiveBrowserSession(desktop);
            AgentToolResult seen = AgentToolResult.Fail("never looked");
            async Task Look(string until)
            {
                var clock = Stopwatch.StartNew();
                do
                {
                    await Task.Delay(1500, token);
                    seen = await live.InspectAsync(token);
                }
                while (clock.Elapsed < TimeSpan.FromSeconds(60) && !seen.ToObservation().Contains(until, StringComparison.Ordinal));
                output.WriteLine($"after {clock.Elapsed.TotalSeconds:0} s: {seen.ToObservation()}");
                using var atSpi = new Axiom.Core.ComputerUse.X11.AtSpi();
                output.WriteLine("accessible: " + string.Join("; ", (atSpi.TopLevels() ?? []).Select(top => $"{top.App} '{top.Title}' pid {top.ProcessId} showing {top.Showing}")));
                foreach (DesktopWindow window in desktop.Windows())
                {
                    IReadOnlyList<ScreenControl> controls = desktop.Controls(window);
                    output.WriteLine($"{window.Title} pid {window.ProcessId}: {controls.Count} controls: "
                        + string.Join(", ", controls.Take(60).Select(c => $"{c.Role} '{c.Name}'{(c.InDocument ? " in page" : "")}{(c.Showing ? "" : " hidden")}{(c.Address.Length > 0 ? " " + c.Address : "")}")));
                }
                output.WriteLine("windows: " + string.Join("; ", desktop.Windows().Select(w => $"{w.Title} [{string.Join(',', w.Names)}]")));
            }
            string Id(string name) => seen.ToObservation().Split('\n').First(line => line.EndsWith("] " + name, StringComparison.Ordinal)).Split(' ')[0];
            Task<bool> Yes(string _, CancellationToken __) => Task.FromResult(true);

            if (late)
            {
                await Look("open it again");
                Assert.Contains("open it again", seen.ToObservation());
                Assert.True(File.Exists(Path.Combine(folder, "accessibility-used")));
                return;
            }
            await Look("Browser page: Harbour notes");
            Assert.Contains("Harbour notes", seen.ToObservation());
            int unused = UnusedKeys();
            AgentToolResult filled = await live.ActAsync("fill", Id("City"), Text, Yes, token);
            output.WriteLine(filled.ToObservation());
            output.WriteLine("the field holds: " + string.Join("|", desktop.Windows().SelectMany(desktop.Controls).Where(c => c.Name == "City" && c.Role == "Edit").Select(c => c.Value)));
            Assert.True(filled.Succeeded, filled.ToObservation());
            if (File.Exists("/usr/bin/xmodmap"))
            {
                // Firefox takes the text as it is; only Chromium needs it typed.
                Assert.True(UnusedKeys() < unused || !command.Contains("chromium", StringComparison.Ordinal), "no key was borrowed");
                await Task.Delay(6000, token);
                Assert.Equal(unused, UnusedKeys());
            }

            await Look("Add note");
            AgentToolResult pay = await live.ActAsync("click", Id("Pay now"), "", Yes, token);
            Assert.False(pay.Succeeded);
            AgentToolResult clicked = await live.ActAsync("click", Id("Add note"), "", Yes, token);
            output.WriteLine(clicked.ToObservation());
            await Task.Delay(1500, token);
            lock (did)
                Assert.Equal(["/did?add=" + Text], did);

            await Look("Second page");
            Assert.True((await live.ActAsync("click", Id("Second page"), "", Yes, token)).Succeeded);
            await Look("sign-in page");
            Assert.False(seen.Succeeded);
            Assert.DoesNotContain("Enter", seen.ToObservation());
        }
        finally
        {
            desktop.Finish();
            Axiom.Core.ComputerUse.X11.AccessibilitySwitch.AtExit();
            browser.Kill(entireProcessTree: true);
            server.Stop();
        }
    }
}
