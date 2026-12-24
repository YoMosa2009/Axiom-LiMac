using System.Text.Json;
using Axiom.Core.ComputerUse;
using Axiom.Core.Local;
using Axiom.Core.Workplace;
using Malx_AI;
using Malx_AI.Agent;
using Xunit;
using static Axiom.Core.Tests.FakeChatServer;

namespace Axiom.Core.Tests;

/// <summary>The agent's background browser, its screenshots, and the user's own browser.</summary>
[Collection("computer use")] // With WorkplaceTests: both use the saved approval mode, so they run one after another.
public sealed class AgentBrowserTests
{
    private readonly string _folder = TestSetup.NewFolder();

    private static void NeedsPosix() => Assert.SkipWhen(OperatingSystem.IsWindows(), "Linux and macOS only.");

    [Fact]
    public void LinuxBrowsersAreFoundAtFixedPathsSnapAndFlatpakToo()
    {
        string[] there =
        [
            "/usr/bin/chromium-browser", "/snap/bin/chromium", "/var/lib/flatpak/exports/bin/com.brave.Browser",
            "/home/u/.local/share/flatpak/exports/bin/com.microsoft.Edge", "/usr/bin/firefox",
        ];
        var found = BrowserControlService.UnixBrowsers("/home/u", mac: false, there.Contains);

        Assert.Equal(["edge", "chrome", "brave", "firefox"], found.Select(browser => browser.BrowserId));
        // On Ubuntu /usr/bin/chromium-browser only starts the snap.
        Assert.Equal("/snap/bin/chromium", found[1].ExecutablePath);
        Assert.Empty(BrowserControlService.UnixBrowsers("/home/u", mac: false, _ => false));
        List<string> looked = [];
        BrowserControlService.UnixBrowsers("/home/u", mac: false, path => { looked.Add(path); return false; });
        Assert.All(looked, path => Assert.StartsWith("/", path));
    }

    [Fact]
    public void MacBrowsersAreFoundInBothApplicationsFolders()
    {
        string[] there =
        [
            "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
            "/Users/u/Applications/Chromium.app/Contents/MacOS/Chromium",
            "/Users/u/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge",
            "/Applications/Brave Browser.app/Contents/MacOS/Brave Browser",
        ];
        var found = BrowserControlService.UnixBrowsers("/Users/u", mac: true, there.Contains);

        Assert.Equal(["Google Chrome", "Chromium", "Brave", "Microsoft Edge"], found.Select(browser => browser.DisplayName));
    }

    [Fact]
    public void ASnapOrFlatpakBrowserGetsAFolderItCanSee()
    {
        Assert.Equal("/home/u/snap/chromium/common/x", BrowserControlService.ScratchFolder("/snap/bin/chromium", "x", "/home/u"));
        Assert.Equal("/home/u/.var/app/com.google.Chrome/cache/x",
            BrowserControlService.ScratchFolder("/var/lib/flatpak/exports/bin/com.google.Chrome", "x", "/home/u"));
        Assert.Equal(OperatingSystem.IsLinux() ? "/home/u/.cache/x" : Path.Combine(Path.GetTempPath(), "x"), BrowserControlService.ScratchFolder("/usr/bin/chromium", "x", "/home/u"));
    }

    [Fact]
    public void APosixPathIsAFileAndNotAHostName()
    {
        NeedsPosix();
        string page = Path.Combine(_folder, "index.html");
        File.WriteAllText(page, "x");
        Assert.Equal("", BrowserControlService.NormalizeHttpUrl(page));
        Assert.StartsWith("file:///", BrowserControlService.LocalPageUrl(page));
    }

    [Fact]
    public async Task ALocalPageIsServedOnlyFromInsideTheProject()
    {
        NeedsPosix();
        CancellationToken token = TestContext.Current.CancellationToken;
        string outside = TestSetup.NewFolder();
        File.WriteAllText(Path.Combine(outside, "secret.html"), "TOP-SECRET");
        File.WriteAllText(Path.Combine(_folder, "index.html"), "inside");
        Directory.CreateDirectory(Path.Combine(_folder, "my pages"));
        File.WriteAllText(Path.Combine(_folder, "my pages", "a#b.html"), "spaced");
        File.CreateSymbolicLink(Path.Combine(_folder, "link.html"), Path.Combine(outside, "secret.html"));
        Directory.CreateSymbolicLink(Path.Combine(_folder, "linked"), outside);

        AgentScope scope = AgentScope.Folder(_folder) with { ReadableAttachments = [Path.Combine(outside, "secret.html")] };
        using var server = new ConfinedPageServer(scope);
        using var web = new HttpClient();
        string address = server.Address(new Uri(Path.Combine(_folder, "index.html")));
        string root = address[..^"index.html".Length];

        Assert.Equal("inside", await web.GetStringAsync(address, token));
        Assert.Equal("spaced", await web.GetStringAsync(server.Address(new Uri(Path.Combine(_folder, "my pages", "a#b.html"))), token));
        Assert.Equal(new Uri(Path.Combine(_folder, "index.html")).AbsoluteUri, server.Shown(address));

        string up = "..%2F" + Path.GetFileName(outside) + "%2Fsecret.html";
        foreach (string refused in new[] { "link.html", "linked/secret.html", up, "%2E%2E%2F%2E%2E%2Fetc%2Fpasswd", "%2Fetc%2Fpasswd", "" })
        {
            using HttpResponseMessage answer = await web.GetAsync(root + refused, token);
            Assert.False(answer.IsSuccessStatusCode, refused);
        }
        using HttpResponseMessage guessed = await web.GetAsync(new Uri(new Uri(address), "/0000/index.html"), token);
        Assert.False(guessed.IsSuccessStatusCode, "guessed: " + guessed);
        using var fetch = new HttpRequestMessage(HttpMethod.Get, address) { Headers = { { "Sec-Fetch-Dest", "empty" } } };
        using HttpResponseMessage fetched = await web.SendAsync(fetch, token);
        Assert.False(fetched.IsSuccessStatusCode, "fetched: " + fetched); // as from a file: page

        Assert.Throws<ArgumentException>(() => server.Address(new Uri(Path.Combine(_folder, "link.html"))));
        Assert.Throws<ArgumentException>(() => server.Address(new Uri(Path.Combine(outside, "secret.html"))));
    }

    [Fact]
    public async Task ARequestRightAfterARefusedOneGetsItsPage()
    {
        NeedsPosix();
        CancellationToken token = TestContext.Current.CancellationToken;
        File.WriteAllText(Path.Combine(_folder, "index.html"), "inside");
        using var server = new ConfinedPageServer(AgentScope.Folder(_folder));
        using var web = new HttpClient();
        string address = server.Address(new Uri(Path.Combine(_folder, "index.html")));
        int wrong = 0;
        for (int i = 0; i < 1000; i++)
        {
            using HttpResponseMessage icon = await web.GetAsync(new Uri(new Uri(address), "/favicon.ico"), token);
            Assert.Equal(System.Net.HttpStatusCode.NotFound, icon.StatusCode);
            string page;
            try { page = await web.GetStringAsync(address, token); }
            catch (HttpRequestException ex) { page = ex.Message; }
            if (page != "inside")
                wrong++;
        }
        Assert.Equal(0, wrong);
    }

    [Fact]
    public async Task AFilePageOutsideTheProjectOrBehindALinkIsRefused()
    {
        NeedsPosix();
        CancellationToken token = TestContext.Current.CancellationToken;
        string outside = Path.Combine(TestSetup.NewFolder(), "secret.html");
        File.WriteAllText(outside, "TOP-SECRET");
        string link = Path.Combine(_folder, "link.html");
        File.CreateSymbolicLink(link, outside);
        AgentScope scope = AgentScope.Folder(_folder);
        var browser = new AgentBackgroundBrowser((_, _) => Task.FromResult(false), () => false,
            _ => throw new InvalidOperationException("Nothing may be opened."));

        foreach (string url in new[] { outside, new Uri(outside).AbsoluteUri, link, new Uri(link).AbsoluteUri })
        {
            Assert.Throws<ArgumentException>(() => AgentPageCapture.ResolveUrl(new Uri(url).AbsoluteUri, scope));
            AgentToolResult opened = await browser.OpenAsync(url, token, scope);
            Assert.False(opened.Succeeded);
            Assert.Equal("The page is outside the selected local project scope.", opened.Error);
        }
    }

    [Fact]
    public async Task TheBackgroundBrowserShowsALocalPageAndLeavesNothingBehind()
    {
        DetectedBrowserInfo? found = HeadlessBrowserSession.FindBrowser();
        Assert.SkipWhen(found == null, "No Chrome, Chromium, Edge or Brave on this computer.");
        CancellationToken token = TestContext.Current.CancellationToken;
        File.WriteAllText(Path.Combine(_folder, "style.css"), "h1 { color: rgb(1, 2, 3) }");
        string page = Path.Combine(_folder, "index.html");
        File.WriteAllText(page, "<!doctype html><link rel=stylesheet href=style.css><title>Counter</title><h1 id=n>0</h1>"
            + "<button onclick=\"n.textContent++;n.textContent+=' '+getComputedStyle(n).color\">Add one</button><input placeholder=Name>");
        string scratch = BrowserControlService.ScratchFolder(found!.ExecutablePath, "AxiomHeadless");
        string[] Profiles() => Directory.Exists(scratch) ? Directory.GetDirectories(scratch) : [];
        string[] before = Profiles();
        AgentScope scope = AgentScope.Folder(_folder);
        var browser = new AgentBackgroundBrowser((_, _) => Task.FromResult(true), () => false,
            _ => throw new InvalidOperationException("No visible browser."));
        string profile;
        try
        {
            AgentToolResult opened = await browser.OpenAsync(page, token, scope);
            Assert.True(opened.Succeeded, opened.Error);
            profile = Assert.Single(Profiles().Except(before));
            Assert.Contains(new Uri(page).AbsoluteUri, opened.Output);
            Assert.DoesNotContain("127.0.0.1", opened.Output);
            Assert.Contains("b1 [click] Add one", opened.Output);
            AgentToolResult clicked = await browser.ActAsync("click", "b1", "", token);
            Assert.Contains("rgb(1, 2, 3)", clicked.Output);
            Assert.True((await browser.ActAsync("fill", "b2", "Sam", token)).Succeeded);
            AgentToolResult? shot = await browser.TryScreenshotAsync(
                new AgentToolCall(AgentToolNames.TakeScreenshot, new Dictionary<string, string> { ["url"] = page }), token);
            Assert.True(shot?.Succeeded, shot?.Error);
            Assert.DoesNotContain("127.0.0.1", shot!.Output);
            Assert.True(File.Exists(shot.ImagePath));
        }
        finally
        {
            await browser.CloseAsync();
        }
        Assert.False(browser.HasPage);
        // The folder can only be removed once the browser's processes are gone.
        Assert.False(Directory.Exists(profile));
        if (OperatingSystem.IsLinux())
            Assert.DoesNotContain(Directory.GetDirectories("/proc"), process =>
                int.TryParse(Path.GetFileName(process), out _) && CommandLine(process).Contains(profile, StringComparison.Ordinal));

        static string CommandLine(string process)
        {
            try { return File.ReadAllText(process + "/cmdline"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return string.Empty; }
        }
    }

    [Fact]
    public async Task ALocalPageIsRenderedOnItsOwn() // take_screenshot with a url
    {
        Assert.SkipWhen(HeadlessBrowserSession.FindBrowser() == null, "No Chrome, Chromium, Edge or Brave on this computer.");
        string page = Path.Combine(_folder, "index.html");
        File.WriteAllText(page, "<!doctype html><title>Render</title><h1>Hello</h1>");
        // Ten times on GitHub's computers: on a Mac there it failed once, with exit code 2 and no reason given.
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
                    "uptime; ps -axo pid,ppid,stat,etime,time,command | grep -i 'AxiomPageCapture\\|Chrome' | grep -v grep | cut -c1-230; ps -Aro %cpu,comm | head -8"]) { RedirectStandardOutput = true })!;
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

    [Fact]
    public void OnlyAPictureThatIsCompleteCountsWhenTheBrowserEndedBadly()
    {
        byte[] whole = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");
        string png = Path.Combine(_folder, "p.png");
        Assert.False(AgentPageCapture.IsWhole(png));
        File.WriteAllBytes(png, whole);
        Assert.True(AgentPageCapture.IsWhole(png));
        File.WriteAllBytes(png, whole[..^6]);
        Assert.False(AgentPageCapture.IsWhole(png));
    }

    // ── Windows of other programs ───────────────────────────────────────

    private static Task<AgentScreenshot> Capture(IDesktop desktop, string window) =>
        new AgentWindowCapture(desktop, new FakeEncoder()).CaptureAsync(window, 1280, TestContext.Current.CancellationToken);

    [Fact]
    public async Task AWindowScreenshotIsOfTheNamedOrTopApplication()
    {
        var desktop = new FakeDesktop();
        desktop.Open.Add(FakeDesktop.Window(1, "axiom", "Axiom", Environment.ProcessId));
        desktop.Open.Add(FakeDesktop.Window(2, "gedit", "Notes - Text Editor", 500, new Area(0, 0, 2560, 1000)));
        desktop.Open.Add(FakeDesktop.Window(3, "eog", "photo.png", 600) with { Minimized = true });

        AgentScreenshot top = await Capture(desktop, "");
        Assert.StartsWith("the window 'Notes - Text Editor'", top.Description);
        Assert.Equal((1280, 500), (top.Width, top.Height));
        Assert.DoesNotContain(top.OpenWindows, window => window.Contains("Axiom"));

        AgentScreenshot minimized = await Capture(desktop, "PHOTO");
        Assert.Empty(minimized.PngBytes);
        Assert.Contains("could not render a capture", minimized.Description);

        AgentScreenshot none = await Capture(desktop, "blender");
        Assert.Empty(none.PngBytes);
        Assert.Equal("", none.Description);
        Assert.Equal(2, none.OpenWindows.Count);
    }

    private const string NoScreen = "No screen here.";

    [Fact]
    public async Task AWindowScreenshotSaysWhyItCannotBeTaken()
    {
        AgentScreenshot wayland = await Capture(new UnavailableDesktop(NoScreen), "");
        Assert.Empty(wayland.PngBytes);
        Assert.Equal(NoScreen, wayland.Description);

        var mac = new FakeDesktop { Missing = "@ComputerUse needs Screen Recording." };
        mac.Open.Add(FakeDesktop.Editor);
        AgentScreenshot refused = await Capture(mac, "");
        Assert.Empty(refused.PngBytes);
        Assert.Equal("@ComputerUse needs Screen Recording.", refused.Description);
    }

    // ── A run ───────────────────────────────────────────────────────────

    private AgentWorkspace WorkplaceFor(FakeChatServer server, FakeDesktop desktop, List<string> opened)
    {
        var service = new OpenRouterChatService();
        service.SetCustomEndpoint(server.Url, "test-key-not-real-123", "test-model", contextWindowTokens: 32768);
        var workplace = new AgentWorkspace(service, new LocalChatEngine(), new AxiomCapabilityRegistry(Path.Combine(TestSetup.NewFolder(), "skills.json")))
        {
            SearchWeb = (_, _) => throw new InvalidOperationException("A test must not search the real web."),
            OpenPage = url => { opened.Add(url); return AgentToolResult.Ok($"Opened {url} in Test Browser."); },
        };
        workplace.UseDesktop(desktop, new FakeEncoder());
        workplace.StartNew(_folder);
        workplace.UseModel(WorkplaceBackend.Hybrid);
        workplace.SetReviewMode(CommandReviewMode.AutoReview);
        return workplace;
    }

    private static Reply Browse(object arguments) => Call("browser_control", JsonSerializer.Serialize(arguments));

    private static async Task Until(Func<bool> condition)
    {
        for (int i = 0; i < 400 && !condition(); i++)
            await Task.Delay(25);
        Assert.True(condition(), "Waited 10 seconds.");
    }

    [Fact]
    public async Task APageShownToTheUserIsReadAndClickedInTheirBrowserAfterApproval()
    {
        var desktop = new FakeDesktop();
        desktop.Open.Add(FakeDesktop.Window(1, "firefox", "Shop - Mozilla Firefox", 100));
        desktop.ControlsNow.AddRange(
        [
            new ScreenControl("Document", "Shop", new Area(0, 0, 800, 600)) { Id = "doc", Showing = true, Address = "https://example.com/" },
            new ScreenControl("Button", "Next page", new Area(10, 10, 100, 20)) { Id = "next", InDocument = true, Enabled = true, Showing = true },
        ]);
        using var server = new FakeChatServer(
            Browse(new { action = "open", url = "https://example.com", visible = "true" }),
            Browse(new { action = "inspect" }),
            Browse(new { action = "click", target_id = "b1" }),
            new Reply(["Done."]), new Reply(["Done."]));
        List<string> opened = [];
        AgentWorkspace workplace = WorkplaceFor(server, desktop, opened);

        Task<bool> run = workplace.SendAsync("Open the shop where I can see it and go to the next page");
        await Until(() => workplace.Approval != null);
        Assert.Equal("Browser interaction", workplace.Approval!.Reason);
        Assert.Contains("click “Next page” on “Shop - Mozilla Firefox”", workplace.Approval.Detail);
        Assert.Empty(desktop.Sent);
        workplace.Approval.Resolve(AgentApprovalOutcome.Approve);
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(["https://example.com"], opened);
        Assert.Equal(["invoke Next page"], desktop.Sent);
        Assert.Contains("b1 [click] Next page", server.Requests[2].GetProperty("messages").ToString());
    }

    [Fact]
    public async Task AWindowScreenshotOfARunIsSavedAndShownOnItsCard()
    {
        var desktop = new FakeDesktop();
        desktop.Open.Add(FakeDesktop.Editor);
        using var server = new FakeChatServer(Call("take_screenshot", """{"delay_ms":"0"}"""), new Reply(["Seen."]), new Reply(["Seen."]));
        AgentWorkspace workplace = WorkplaceFor(server, desktop, []);

        await workplace.SendAsync("Look at my editor");

        string picture = Assert.Single(workplace.Cards.SelectMany(WorkplaceTranscript.OpenablePictures));
        Assert.True(File.Exists(picture));
        Assert.EndsWith(".png", picture);
    }

    [Fact]
    public async Task AVisibleOpenOfAFileOutsideTheProjectIsRefused()
    {
        NeedsPosix();
        string outside = Path.Combine(TestSetup.NewFolder(), "secret.html");
        File.WriteAllText(outside, "x");
        using var server = new FakeChatServer(Browse(new { action = "open", url = outside, visible = "true" }), new Reply(["No."]), new Reply(["No."]));
        List<string> opened = [];
        AgentWorkspace workplace = WorkplaceFor(server, new FakeDesktop(), opened);

        await workplace.SendAsync("Open that file");

        Assert.Empty(opened);
    }

    [Fact]
    public async Task ABuildCheckStartsNothingWhileCommandsAreOff()
    {
        NeedsPosix();
        File.WriteAllText(Path.Combine(_folder, "go.mod"), "module x");
        ProjectCheckCommand check = Assert.IsType<ProjectCheckCommand>(ProjectChecks.Detect(_folder));
        ProjectCheckCommand marker = check with { FileName = "/bin/sh", Arguments = ["-c", "touch ran"] };

        ProjectCheckResult result = await ProjectChecks.RunAsync(marker, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken, AgentScope.Folder(_folder));

        Assert.Equal(ProjectCheckOutcome.Unavailable, result.Outcome);
        Assert.False(File.Exists(Path.Combine(_folder, "ran")));
    }
}
