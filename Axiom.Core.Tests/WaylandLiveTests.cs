using System.Diagnostics;
using System.Text.Json;
using Axiom.Core.ComputerUse;
using Axiom.Core.ComputerUse.Wayland;
using Axiom.Core.ComputerUse.X11;
using Axiom.Core.Platform;
using Axiom.Core.Tests;
using Axiom.Core.Workplace;
using Malx_AI;
using Malx_AI.ComputerUse;
using Tmds.DBus.Protocol;
using Xunit;

/// <summary>
/// Against the real desktop this runs in, only when scripts/limac/portal-test.sh asks: AXIOM_PORTAL_TEST=probe reads what
/// the portals offer and shows no dialog; =share also asks for the screen, takes one picture and moves the pointer.
/// With AXIOM_LIVE_OUT (a folder) as well, share is the whole run against a window of its own, and every check is a line
/// in checks.txt there. Meant for a throwaway desktop on a build server, never for a computer somebody uses.
/// </summary>
public class WaylandLiveTests(ITestOutputHelper output)
{
    private static string Mode => Environment.GetEnvironmentVariable("AXIOM_PORTAL_TEST") ?? "";
    private static string? Out => Environment.GetEnvironmentVariable("AXIOM_LIVE_OUT") is { Length: > 0 } folder ? folder : null;

    [Fact]
    public async Task WhatThePortalsOffer()
    {
        Assert.SkipUnless(Mode is "probe" or "share", "Only from scripts/limac/portal-test.sh.");
        await using PortalSession portal = await PortalSession.ConnectAsync(DBusAddress.Session!, null);
        PortalSupport support = await portal.ProbeAsync();
        output.WriteLine($"{Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP")}: {support}");
        Assert.True(support.ScreenCast > 0, "No screen sharing portal.");
    }

    [Fact]
    public async Task SharingAsTheUserWouldGetsAPicture()
    {
        Assert.SkipUnless(Mode == "share" && Out == null, "Only from scripts/limac/portal-test.sh share.");
        var desktop = (WaylandDesktop)WaylandDesktop.Open(new MemorySecretStore("Test."));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // Somebody, or the script's permission, has to answer.
        try
        {
            string? why = await desktop.PrepareAsync(limit.Token);
            output.WriteLine(why ?? "Sharing started.");
            Assert.Null(why);
            Area screen = desktop.MonitorOf(null);
            Picture picture = desktop.Grab(screen)!;
            output.WriteLine($"Screen {screen}; picture {picture.Width}x{picture.Height}.");
            Assert.Equal(screen.Width, picture.Width);
            Assert.Contains(picture.Bgra.Where((_, at) => at % 4 != 3), value => value != 0);
            output.WriteLine("Windows: " + string.Join("; ", desktop.Windows().Select(window => window.Title)));
            if (desktop.Refusal(pointer: true) is { } noPointer)
                output.WriteLine(noPointer);
            else
                Assert.True(desktop.MoveCursor(screen.X + screen.Width / 2, screen.Y + screen.Height / 2));
        }
        finally
        {
            desktop.Finish();
        }
    }

    // ── The whole run ──────────────────────────────────────────────────

    private const string Harness = "Live target", Typed = "Hello from Axiom 42 é€";

    private readonly List<string> _failed = [];
    private bool _plasma;
    private int _harnessProcess;
    private WaylandDesktop _desktop = null!;

    [Fact]
    public async Task AgainstAWindowOfItsOwn()
    {
        Assert.SkipUnless(Mode == "share" && Out != null, "Only from the Linux desktop test.");
        _plasma = (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "").Contains("KDE", StringComparison.OrdinalIgnoreCase);
        _desktop = (WaylandDesktop)WaylandDesktop.Open(new MemorySecretStore("Test."));
        File.WriteAllText(Path.Combine(Out!, "checks.txt"), "");
        using Process window = Helper("window", Out!);
        _harnessProcess = window.Id;
        try
        {
            await Until(() => State() != null, 20, "the harness window did not start");
            await Task.Delay(2000);
            await Step("before-the-dialog", BeforeTheDialog);
            await Step("session", Session);
            await Step("second-session", SecondSession);
            await Step("end-of-sharing", EndOfSharing);
        }
        finally
        {
            _desktop.Finish();
            if (!window.HasExited)
                window.Kill();
        }
        Assert.True(_failed.Count == 0, string.Join(Environment.NewLine, _failed));
    }

    private void Line(string verdict, string name, string detail)
    {
        string line = $"{verdict} {name}: {detail.ReplaceLineEndings(" ")}";
        output.WriteLine(line);
        File.AppendAllText(Path.Combine(Out!, "checks.txt"), line + "\n");
        if (verdict == "FAIL")
            _failed.Add(line);
    }

    private void Check(string name, bool passed, string detail) => Line(passed ? "PASS" : "FAIL", name, detail);

    private async Task Step(string name, Func<Task> step)
    {
        try { await step(); }
        catch (Exception ex) { Line("FAIL", name, $"{ex.GetType().Name}: {ex.Message}"); output.WriteLine(ex.ToString()); }
    }

    private static async Task Until(Func<bool> condition, int seconds, string otherwise)
    {
        for (var end = DateTime.UtcNow.AddSeconds(seconds); !condition();)
        {
            if (DateTime.UtcNow > end)
                throw new TimeoutException(otherwise);
            await Task.Delay(100);
        }
    }

    private static Process Start(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        return Process.Start(start)!;
    }

    private static Process Helper(params string[] arguments)
    {
        // The messages between the window and the desktop, with times, are in its log: what arrived, and when.
        Process process = Start("env", ["WAYLAND_DEBUG=client", "python3", Environment.GetEnvironmentVariable("AXIOM_LIVE_HELPER")!, .. arguments]);
        // The window's two streams are short; unread they would do no harm, but the reason it died would be lost.
        string log = Path.Combine(Out!, $"helper-{arguments[0]}.txt");
        DataReceivedEventHandler append = (_, line) => { if (line.Data != null) lock (Log) File.AppendAllText(log, line.Data + "\n"); };
        process.OutputDataReceived += append;
        process.ErrorDataReceived += append;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private static readonly object Log = new();

    private static async Task<(int Code, string Text)> Run(string program, params string[] arguments)
    {
        using Process process = Start(program, arguments);
        Task<string> said = process.StandardOutput.ReadToEndAsync(), complained = process.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException) { process.Kill(true); return (-1, "no answer in 75 s"); }
        return (process.ExitCode, (await said + await complained).Trim());
    }

    private Task<(int Code, string Text)> Python(params string[] arguments)
        => Run("python3", [Environment.GetEnvironmentVariable("AXIOM_LIVE_HELPER")!, .. arguments]);

    private sealed record Harnessed(string text, string password, int pressed, int doubled = 0, int right = 0, int scrolled = 0, int dragged = 0);

    private static Harnessed? State(string folder = "")
    {
        try { return JsonSerializer.Deserialize<Harnessed>(File.ReadAllText(Path.Combine(Out!, folder, "state.json"))); }
        catch (Exception ex) when (ex is IOException or JsonException) { return null; }
    }

    private async Task Screenshot(string name)
    {
        string script = Path.Combine(Path.GetDirectoryName(Environment.GetEnvironmentVariable("AXIOM_LIVE_HELPER")!)!, "linux-desktop.py");
        var (code, text) = await Run("python3", script, "shot", _plasma ? "kde" : "gnome", Path.Combine(Out!, name));
        if (code != 0)
            Line("INFO", "screenshot", text);
    }

    /// <summary>The PipeWire nodes that carry video: a shared screen is one.</summary>
    private static async Task<int> VideoNodes()
    {
        var (code, text) = await Run("pw-dump");
        if (code != 0)
            return -1;
        using JsonDocument dump = JsonDocument.Parse(text);
        return dump.RootElement.EnumerateArray().Count(item => item.TryGetProperty("info", out JsonElement info) && info.ValueKind == JsonValueKind.Object
            && info.TryGetProperty("props", out JsonElement props) && props.TryGetProperty("media.class", out JsonElement kind)
            && (kind.GetString() ?? "").Contains("Video", StringComparison.Ordinal));
    }

    private Task<(int Code, string Text)> Store(string method, params string[] arguments)
        => Run("gdbus", ["call", "--session", "--dest", "org.freedesktop.impl.portal.PermissionStore", "--object-path", "/org/freedesktop/impl/portal/PermissionStore",
            "--method", "org.freedesktop.impl.portal.PermissionStore." + method, .. arguments]);

    /// <summary>KDE: lets programs without an application id share the screen without its dialog. Only for a throwaway desktop.</summary>
    private async Task Permit()
    {
        var (code, text) = await Store("Set", "kde-authorized", "true", "remote-desktop", "{'': ['yes']}", "<byte 0x00>");
        Check("kde-permission", code == 0, "kde-authorized/remote-desktop set in the permission store " + text);
    }

    /// <summary>Waits until the desktop's share dialog is on the screen; says what was found.</summary>
    private async Task<string> DialogShows()
    {
        if (!_plasma)
        {
            var (code, text) = await Python("dialog", "wait", Out!);
            return code == 0 ? text : throw new InvalidOperationException(text);
        }
        using var bus = new DBusConnection(DBusAddress.Session!);
        await bus.ConnectAsync();
        using var atSpi = new AtSpi(DBusAddress.Session);
        using KWinWindows windows = await KWinWindows.OpenAsync(bus, atSpi, () => false, TestSetup.NewFolder())
            ?? throw new InvalidOperationException("KWin's scripts did not answer.");
        DesktopWindow? found = null;
        // The portal by its program's or its application's name; never the harness's own window.
        await Until(() => (found = windows.Windows().FirstOrDefault(w => w.ProcessId != _harnessProcess
                && w.Names.Any(n => n.Contains("xdg-desktop-portal", StringComparison.Ordinal) || n.Contains("impl.portal", StringComparison.Ordinal)))) != null,
            30, "KWin lists no window of the portal; it lists: " + string.Join("; ", windows.Windows().Select(w => $"'{w.Title}' of {string.Join(", ", w.Names)}")));
        await Task.Delay(1500); // Listed before it is drawn.
        return $"KWin window '{found!.Title}' of {string.Join(", ", found.Names)}";
    }

    private void NothingWorks(string when, Harnessed before)
    {
        Area all = new(0, 0, 200, 200);
        bool nothing = _desktop.Grab(all) == null && _desktop.Windows().Count == 0 && _desktop.FrontWindow() == null
            && _desktop.Refusal(pointer: false) != null && _desktop.Refusal(pointer: true) != null
            && !_desktop.TypeCharacter('x') && !_desktop.Key("enter", true) && !_desktop.MoveCursor(100, 100) && !_desktop.Button(MouseButton.Left, true);
        Check(when + "/nothing-captured-or-sent", nothing && State() == before, $"no picture, no windows, no key, no pointer; the harness holds {State()}");
    }

    private async Task BeforeTheDialog()
    {
        int videoBefore = await VideoNodes();
        Harnessed before = State()!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(_plasma ? 40 : 70));
        Task<string?> asked = _desktop.PrepareAsync(limit.Token);
        try { Check("dialog/shown", true, await DialogShows()); }
        catch
        {
            await Screenshot("01-no-dialog.png");
            limit.Cancel();
            try { await asked; }
            catch (OperationCanceledException) { }
            throw;
        }
        await Screenshot("01-dialog.png");
        Check("dialog/still-waiting", !asked.IsCompleted, "the request has no answer yet");
        NothingWorks("dialog-open", before);
        int videoDuring = await VideoNodes();
        Line("INFO", "dialog-open/pipewire-video-nodes", $"{videoBefore} before the request, {videoDuring} with the dialog open");
        Check("dialog-open/no-screen-stream", videoDuring == videoBefore, $"{videoDuring} video nodes, {videoBefore} before");
        if (_plasma)
        {
            // Nobody answers; giving up takes the dialog off the screen.
            try { Check("unanswered/not-started", await asked != null, await asked ?? "it started without an answer"); }
            catch (OperationCanceledException) { Check("unanswered/not-started", true, "given up after 40 s"); }
            NothingWorks("unanswered", before);
        }
        else
        {
            var (code, text) = await Python("dialog", "cancel", Out!);
            Check("cancel/pressed", code == 0, text);
            string? why = await asked;
            Check("cancel/declined", why?.Contains("declined") == true, why ?? "it started");
            NothingWorks("declined", before);
        }
    }

    private async Task<bool> Share()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(70));
        Task<string?> asked = _desktop.PrepareAsync(limit.Token);
        if (!_plasma)
        {
            var (code, text) = await Python("dialog", "accept", Out!);
            Check("accept/answered", code == 0, text);
        }
        string? why = await asked;
        Check("accept/sharing-started", why == null, why ?? "started");
        return why == null;
    }

    private async Task Session()
    {
        if (_plasma)
            await Permit();
        if (!await Share())
            return;
        Line("INFO", "session/pipewire-video-nodes", $"{await VideoNodes()} while sharing");
        var input = new DesktopInput(_desktop);
        DesktopWindow? front = null;
        if (!_plasma)
            await Python("shell", "tree", Path.Combine(Out!, "shell-tree.txt"));
        await Step("front-window", async () =>
        {
            DesktopWindow? listed = null;
            await Until(() => (listed = _desktop.Windows().FirstOrDefault(w => w.Title == Harness)) != null, 10, "the harness window is not listed: "
                + string.Join("; ", _desktop.Windows().Select(w => w.Title)));
            _desktop.Activate(listed!);
            await Task.Delay(500);
            front = _desktop.FrontWindow();
            Check("front-window", front?.Title == Harness, $"{front?.Title} ({string.Join(", ", front?.Names ?? [])}) at {front?.Bounds}");
        });
        Area screen = _desktop.MonitorOf(null);
        Picture picture = _desktop.Grab(screen) ?? throw new InvalidOperationException("No picture.");
        string raw = Path.Combine(Out!, "picture.raw");
        File.WriteAllBytes(raw, picture.Bgra);
        await Python("png", raw, picture.Width.ToString(), picture.Height.ToString(), Path.Combine(Out!, "02-as-axiom-sees-it.png"));
        File.Delete(raw);
        var marker = Colour(picture, 255, 0, 255);
        var green = Colour(picture, 0, 192, 0);
        Check("picture/shows-the-window", marker.Count > 20_000, $"screen {screen}, picture {picture.Width}x{picture.Height}, {marker.Count} pixels of the window's marker, "
            + $"{green.Count} of its button");

        await Step("typing", async () =>
        {
            // GNOME types only what its keyboard layout has; the rest has to be named, not lost.
            string sent = Typed;
            if (!_plasma && _desktop.TypingRefusal(Typed) is { } cannot)
            {
                Check("typing/unavailable-named", cannot.Contains("U+00E9") && cannot.Contains("U+20AC"), cannot);
                sent = Typed[..Typed.IndexOf('é')];
            }
            await input.TypeAsync(sent, CancellationToken.None);
            await Task.Delay(800);
            Check("typing/arrives", State()?.text == sent, $"sent '{sent}', the field holds '{State()?.text}'");
            if (sent == Typed)
                return;
            string? refused = null;
            try { await input.TypeAsync(Typed[sent.Length..], CancellationToken.None); }
            catch (ComputerUseRefusedException ex) { refused = ex.Message; }
            await Task.Delay(500);
            Check("typing/unavailable-refused", refused?.Contains("U+00E9") == true && State()?.text == sent, $"{refused ?? "no refusal"}; the field holds '{State()?.text}'");
        });

        if (!_plasma)
            await Step("typing-german-layout", () => GermanLayout(input));

        await Step("click", async () =>
        {
            int x = screen.X + green.X, y = screen.Y + green.Y;
            if (_plasma)
            {
                ScreenControl? button = front == null ? null : _desktop.Controls(front).FirstOrDefault(c => c.Name == "Press me");
                Check("click/button-known", button != null, button == null ? "AT-SPI and KWin give no such control" : $"control at {button.Bounds}");
                if (button != null)
                {
                    int cx = button.Bounds.X + button.Bounds.Width / 2, cy = button.Bounds.Y + button.Bounds.Height / 2;
                    Check("click/control-is-where-the-picture-shows-it", Math.Abs(cx - x) <= 12 && Math.Abs(cy - y) <= 12,
                        $"the control's middle is {cx},{cy}; the button in the picture is {x},{y}");
                    (x, y) = (cx, cy);
                }
                File.Delete(Path.Combine(Out!, "pressed.txt"));
                input.Click(x, y);
                await Task.Delay(800);
                Check("click/presses-the-button", File.Exists(Path.Combine(Out!, "pressed.txt")) && State()?.pressed == 1, $"clicked {x},{y}; pressed {State()?.pressed} time(s)");
            }
            else
            {
                // Step by step, with times to compare with the window's log: the first use of the pointer can set something off.
                string Now() => DateTime.UtcNow.ToString("HH:mm:ss.fff");
                string times = $"{Now()} asked: {_desktop.Refusal(pointer: true) ?? "allowed"}, {_desktop.RefusalAt(x, y) ?? "allowed there"}";
                await Task.Delay(1500);
                times += $"; {Now()} moved: {_desktop.MoveCursor(x, y)}, {Now()}";
                await Task.Delay(1500);
                await Screenshot("03-first-move.png");
                await Python("shell", "tree", Path.Combine(Out!, "shell-tree-first-move.txt"));
                Line("INFO", "click/times", times + $"; {Now()} clicking");
                input.Click(x, y);
                await Task.Delay(800);
                Check("click/presses-the-button", State()?.pressed == 1, $"clicked {x},{y}; pressed {State()?.pressed} time(s)");
                await Refused(input, "click/desktop-refused", screen.X + 40, screen.Y + screen.Height - 40);
                await Refused(input, "click/top-bar-refused", screen.X + screen.Width / 2, screen.Y + 12);

                var named = new List<ScreenControl>();
                string listed = string.Join("; ", ControlCatalog.NamedTargets(_desktop.Controls(front!), named).Select(target => $"{target.Role} '{target.Name}'"));
                ScreenControl? button = named.FirstOrDefault(control => control.Name == "Press me");
                Check("press/button-listed", button != null, listed);
                input.Press(front!, button!);
                await Task.Delay(800);
                Check("press/presses-the-button", State()?.pressed == 2, $"pressed {State()?.pressed} time(s)");
                Check("press/keyboard-stays", _desktop.FrontWindow()?.Title == Harness, $"front window '{_desktop.FrontWindow()?.Title}'");
            }
        });

        await Step("pointer", () => Pointer(input, screen.X + marker.X, screen.Y + marker.Y));
        if (!_plasma)
            await Step("window-over-it", () => WindowOverIt(input, screen));

        foreach (string kit in new[] { "gtk4", "gtk4-own", "qt6", "web" })
            await Step("kit-" + kit, () => OtherKit(input, screen, kit));

        await Step("password", async () =>
        {
            if (front != null)
                _desktop.Activate(front);
            input.Press("tab"); // From the text field on to the password field.
            await Task.Delay(500);
            FocusKind focus = _desktop.Focus(_desktop.FrontWindow()!);
            string? refused = null;
            try { await input.TypeAsync("not-a-real-password", CancellationToken.None); }
            catch (ComputerUseRefusedException ex) { refused = ex.Message; }
            await Task.Delay(500);
            Check("password-field/refused", refused?.Contains("password field") == true && State()?.password == "",
                $"focus {focus}; {refused ?? "typing was not refused"}; the field holds {State()?.password.Length} characters");
        });

        // Back to the text field, so that a refusal below cannot come from the password field.
        await Step("back-to-the-field", () => { input.Press("shift+tab"); return Task.Delay(500); });
        if (!_plasma)
        {
            await Step("overview", () => ShellPart(input, "overview"));
            await Step("run-dialog", () => ShellPart(input, "run-dialog"));
        }
        await Step("portal-window", () => PortalWindow(input));
        _desktop.Finish();
        NothingWorks("after-finish", State()!);
    }

    // A layout with keys of its own keysyms (the euro sign) and ones behind AltGr, beside the language's layout GNOME adds.
    private async Task GermanLayout(DesktopInput input)
    {
        const string Text = "zy\u00fc\u00df@\u20ac";
        var (code, said) = await Run("gsettings", "set", "org.gnome.desktop.input-sources", "sources", "[('xkb', 'de')]");
        if (code != 0)
            throw new InvalidOperationException(said);
        try
        {
            await Task.Delay(3000);
            string before = State()!.text;
            string? cannot = _desktop.TypingRefusal(Text);
            if (cannot == null)
                await input.TypeAsync(Text, CancellationToken.None);
            await Task.Delay(800);
            Check("typing-german-layout/arrives", State()?.text == before + Text, $"sent '{Text}', the field holds '{State()?.text}'; {cannot}");
        }
        finally
        {
            await Run("gsettings", "reset", "org.gnome.desktop.input-sources", "sources");
            await Task.Delay(3000);
        }
    }

    private async Task Refused(DesktopInput input, string name, int x, int y)
    {
        string? refused = null;
        Harnessed before = State()!;
        try { input.Click(x, y); }
        catch (ComputerUseRefusedException ex) { refused = ex.Message; }
        await Task.Delay(500);
        Check(name, refused != null && State() == before, $"{x},{y}: {refused ?? "the click was not refused"}");
    }

    // The coloured field of the window counts what the pointer does in it.
    private async Task Pointer(DesktopInput input, int x, int y)
    {
        input.Click(x, y, MouseButton.Left, 2);
        await Task.Delay(500);
        Check("pointer/double-click", State()?.doubled == 1, $"at {x},{y}: {State()}");
        input.Click(x, y, MouseButton.Right);
        await Task.Delay(500);
        Check("pointer/right-click", State()?.right == 1, $"{State()}");
        input.Scroll(0, -3);
        await Task.Delay(500);
        Check("pointer/scroll", State()?.scrolled > 0, $"{State()}");
        var clock = Stopwatch.StartNew();
        bool sent = await input.DragAsync([(x - 150, y), (x + 150, y)], null, CancellationToken.None);
        await Task.Delay(500);
        Check("pointer/drag", sent && State()?.dragged >= 280, $"in {clock.ElapsedMilliseconds} ms: {State()}");
    }

    // A second window of the same size in front of the first, a little lower and to the right: only that one may be clicked.
    private async Task WindowOverIt(DesktopInput input, Area screen)
    {
        string folder = Path.Combine(Out!, "second-window");
        Directory.CreateDirectory(folder);
        using Process second = Helper("window", folder);
        try
        {
            await Until(() => State(folder) != null, 20, "the second window did not start");
            await Task.Delay(2500);
            await Screenshot("03-two-windows.png");
            Check("window-over-it/in-front", _desktop.FrontWindow()?.ProcessId == second.Id, $"{_desktop.FrontWindow()}");
            Picture picture = _desktop.Grab(screen) ?? throw new InvalidOperationException("No picture.");
            var (left, top, right, bottom) = Edges(picture, 0, 192, 0);
            Harnessed before = State()!;
            input.Click(screen.X + right - 40, screen.Y + bottom - 8);
            await Task.Delay(800);
            Check("window-over-it/clicked", State(folder)?.pressed == 1 && State() == before, $"clicked {right - 40},{bottom - 8}; upper {State(folder)?.pressed}, lower {State()?.pressed} (was {before.pressed})");
            await Refused(input, "window-over-it/lower-refused", screen.X + left + 8, screen.Y + top + 8);
        }
        finally
        {
            if (!second.HasExited)
                second.Kill();
        }
        await Task.Delay(1500);
        Check("window-over-it/closed/front-window", _desktop.FrontWindow()?.ProcessId == _harnessProcess, $"{_desktop.FrontWindow()}");
    }

    // A window of another kit in front of the first: programs differ in what they tell about their size and their shadow.
    private async Task OtherKit(DesktopInput input, Area screen, string kit)
    {
        if (kit == "web" && !new[] { "/usr/bin/chromium", "/usr/bin/chromium-browser" }.Any(File.Exists))
        {
            Line("INFO", "kit-web", "no Chromium in this system's packages");
            return;
        }
        string name = "kit-" + kit, notes = Path.Combine(Out!, name + ".txt"), title = "Harbour " + kit;
        string script = Path.Combine(Path.GetDirectoryName(Environment.GetEnvironmentVariable("AXIOM_LIVE_HELPER")!)!, "toolkit-window.py");
        using Process program = Start("python3", script, kit, notes);
        Task<string> complained = program.StandardError.ReadToEndAsync();
        _ = program.StandardOutput.ReadToEndAsync();
        try
        {
            DesktopWindow? listed = null;
            bool InFront() => _desktop.FrontWindow()?.Title.StartsWith(title, StringComparison.Ordinal) == true;
            try
            {
                await Until(() => program.HasExited || (listed = _desktop.Windows().FirstOrDefault(w => w.Title.StartsWith(title, StringComparison.Ordinal))) != null, 30, "it is not listed");
                await Task.Delay(1000);
                if (!program.HasExited && !InFront()) // A program that takes long to start may stay behind; Axiom then raises it.
                {
                    Line("INFO", name + "/raised", "it did not come to the front by itself");
                    _desktop.Activate(listed!);
                }
                await Until(() => program.HasExited || InFront(), 10, "it does not come to the front");
            }
            catch (TimeoutException ex)
            {
                string now = $"{ex.Message}; listed: {string.Join("; ", _desktop.Windows().Select(w => w.Title))}; in front '{_desktop.FrontWindow()?.Title}'";
                await Screenshot($"03-{name}-missing.png");
                await Python("tree", kit == "web" ? "chrom" : "harbour", Path.Combine(Out!, $"tree-{name}.txt"));
                await Run("kill", program.Id.ToString());
                throw new InvalidOperationException(now + "; "
                    + (await Task.WhenAny(complained, Task.Delay(5000)) == complained ? await complained : "its messages did not end"));
            }
            if (program.HasExited)
                throw new InvalidOperationException("the window's program ended: " + await complained);
            await Task.Delay(2000);
            await Screenshot($"03-{name}.png");
            Picture picture = _desktop.Grab(screen) ?? throw new InvalidOperationException("No picture.");
            var (left, top, right, bottom) = Edges(picture, 0, 192, 0);
            var (hisLeft, hisTop, hisRight, hisBottom) = Edges(picture, 255, 0, 255);
            string where = $"button {left},{top} to {right},{bottom}; window {_desktop.FrontWindow()?.Bounds}";
            // The first window's button is as green; the part of it that shows must not be taken for this one's.
            var ((x, y), count) = Block(picture, 0, 192, 0);
            Harnessed before = State()!;
            string? refused = null;
            try { input.Click(screen.X + x, screen.Y + y); }
            catch (ComputerUseRefusedException ex) { refused = ex.Message; }
            await Task.Delay(1000);
            Check(name + "/clicked", File.Exists(notes) && File.ReadAllLines(notes).Length == 1 && State() == before,
                $"clicked {x},{y} in a block of {count}; {where}; {refused ?? "sent"}; notes {(File.Exists(notes) ? File.ReadAllText(notes).Trim() : "none")}");
            if (kit == "web" && !_plasma)
                await Step("unlisted-over-web", () => UnlistedOverIt(input, notes));
            if (_plasma)
                return; // KWin tells where every window is, so what shows of another one may be clicked, as on Windows.
            if (hisRight >= 0) // What shows of the first window lies under or beside this one.
                await Refused(input, name + "/lower-refused", screen.X + (hisLeft < left ? hisLeft + 4 : hisRight - 4), screen.Y + (hisLeft < left ? hisTop + 4 : hisBottom - 4));
            else
                Line("INFO", name + "/lower-refused", "nothing of the first window's marker shows");
        }
        finally
        {
            if (!program.HasExited)
                await Run("kill", program.Id.ToString());
            await Task.Delay(1500);
            if (!program.HasExited)
                program.Kill(true);
        }
        await Until(() => _desktop.FrontWindow()?.ProcessId == _harnessProcess, 10, "the first window did not come back to the front");
    }

    // A program that tells accessibility nothing comes in front of the browser: then nobody is in front, and nothing is sent.
    private async Task UnlistedOverIt(DesktopInput input, string notes)
    {
        string script = Path.Combine(Path.GetDirectoryName(Environment.GetEnvironmentVariable("AXIOM_LIVE_HELPER")!)!, "toolkit-window.py"), its = Path.Combine(Out!, "kit-unlisted.txt");
        using Process program = Start("env", ["GTK_A11Y=none", "python3", script, "gtk4", its]);
        _ = program.StandardOutput.ReadToEndAsync();
        _ = program.StandardError.ReadToEndAsync();
        try
        {
            await Task.Delay(6000);
            await Screenshot("03-unlisted-over-web.png");
            Check("unlisted-over-web/nobody-in-front", !program.HasExited && _desktop.FrontWindow() == null && !_desktop.Windows().Any(w => w.Title == "Harbour gtk4"),
                $"running {!program.HasExited}; in front '{_desktop.FrontWindow()?.Title}'; listed: {string.Join("; ", _desktop.Windows().Select(w => w.Title))}");
            string? refused = null;
            try { await input.TypeAsync("zz", CancellationToken.None); }
            catch (ComputerUseRefusedException ex) { refused = ex.Message; }
            Check("unlisted-over-web/typing-refused", refused != null, refused ?? "typing was not refused");
        }
        finally
        {
            program.Kill();
            await Task.Delay(1500);
        }
        Check("unlisted-over-web/closed", _desktop.FrontWindow()?.Title.StartsWith("Harbour web", StringComparison.Ordinal) == true && File.ReadAllLines(notes).Length == 1,
            $"in front '{_desktop.FrontWindow()?.Title}'");
    }

    /// <summary>The middle of the largest connected area of a colour.</summary>
    private static ((int X, int Y) Middle, int Count) Block(Picture picture, int red, int green, int blue)
    {
        int width = picture.Width, height = picture.Height;
        var open = new bool[width * height];
        for (int at = 0; at < open.Length; at++)
            open[at] = Math.Abs(picture.Bgra[at * 4] - blue) <= 8 && Math.Abs(picture.Bgra[at * 4 + 1] - green) <= 8 && Math.Abs(picture.Bgra[at * 4 + 2] - red) <= 8;
        ((int, int) Middle, int Count) best = ((0, 0), 0);
        var next = new Stack<int>();
        for (int start = 0; start < open.Length; start++)
        {
            if (!open[start])
                continue;
            (int count, int left, int right, int top, int bottom) = (0, width, 0, height, 0);
            open[start] = false;
            next.Push(start);
            while (next.TryPop(out int at))
            {
                (int x, int y) = (at % width, at / width);
                count++;
                (left, right, top, bottom) = (Math.Min(left, x), Math.Max(right, x), Math.Min(top, y), Math.Max(bottom, y));
                foreach (int near in new[] { x > 0 ? at - 1 : -1, x < width - 1 ? at + 1 : -1, at - width, at + width })
                {
                    if (near >= 0 && near < open.Length && open[near])
                    {
                        open[near] = false;
                        next.Push(near);
                    }
                }
            }
            if (count > best.Count)
                best = (((left + right) / 2, (top + bottom) / 2), count);
        }
        return best;
    }

    private static (int Left, int Top, int Right, int Bottom) Edges(Picture picture, int red, int green, int blue)
    {
        (int left, int top, int right, int bottom) = (int.MaxValue, int.MaxValue, -1, -1);
        for (int y = 0; y < picture.Height; y++)
        {
            for (int x = 0; x < picture.Width; x++)
            {
                int at = (y * picture.Width + x) * 4;
                if (Math.Abs(picture.Bgra[at] - blue) > 12 || Math.Abs(picture.Bgra[at + 1] - green) > 12 || Math.Abs(picture.Bgra[at + 2] - red) > 12)
                    continue;
                (left, top, right, bottom) = (Math.Min(left, x), Math.Min(top, y), Math.Max(right, x), Math.Max(bottom, y));
            }
        }
        return (left, top, right, bottom);
    }

    // The desktop's own search and run dialog take what is typed and run it: nothing may be sent into them.
    private async Task ShellPart(DesktopInput input, string part)
    {
        var (code, text) = await Python("shell", part);
        if (code != 0)
            throw new InvalidOperationException(text);
        try
        {
            await Task.Delay(1500);
            await Screenshot($"03-{part}.png");
            await Python("shell", "tree", Path.Combine(Out!, $"shell-tree-{part}.txt"));
            Harnessed before = State()!;
            string? refused = null;
            try { await input.TypeAsync("zz", CancellationToken.None); }
            catch (ComputerUseRefusedException ex) { refused = ex.Message; }
            DesktopWindow? front = _desktop.FrontWindow();
            Check(part + "/typing-refused", refused != null && State() == before,
                $"front window '{front?.Title}' ({string.Join(", ", front?.Names ?? [])}); {refused ?? "typing was not refused"}");
        }
        finally
        {
            await Python("shell", part + "-close");
            await Task.Delay(1500);
        }
        Check(part + "/closed/front-window", _desktop.FrontWindow()?.Title == Harness, $"'{_desktop.FrontWindow()?.Title}'");
    }

    // A user who runs @ComputerUse twice in a row: the second session must not take the first one's end for its own.
    private async Task SecondSession()
    {
        if (!await Share())
            return;
        await Task.Delay(8000);
        Check("second-session/stays-open", !_desktop.Lost.IsCancellationRequested && _desktop.Prepare() == null,
            _desktop.LostBecause ?? "still sharing after 8 s");
        _desktop.Finish();
    }

    // A second request for sharing puts a real dialog of the desktop's portal in front, while the first session runs.
    private async Task PortalWindow(DesktopInput input)
    {
        if (_plasma)
            await Store("Delete", "kde-authorized", "remote-desktop");
        await using PortalSession second = await PortalSession.ConnectAsync(DBusAddress.Session!, null)
            ?? throw new InvalidOperationException("No portal.");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Task asked = second.StartAsync(await second.ProbeAsync(), persist: false, restoreToken: null, limit.Token);
        try
        {
            if (_plasma)
                await DialogShows();
            else
                await Python("dialog", "wait", Out!);
            await Task.Delay(1500);
            await Screenshot("03-portal-window.png");
            Harnessed before = State()!;
            DesktopWindow? front = _desktop.FrontWindow();
            string? typing = null, clicking = null;
            try { await input.TypeAsync("zz", CancellationToken.None); }
            catch (ComputerUseRefusedException ex) { typing = ex.Message; }
            Check("portal-window/typing-refused", typing != null && !typing.Contains("password field") && State() == before,
                $"front window '{front?.Title}' ({string.Join(", ", front?.Names ?? [])}); {typing ?? "typing was not refused"}");
            if (_plasma && front is { Bounds.Width: > 0 } dialog)
            {
                try { input.Click(dialog.Bounds.X + dialog.Bounds.Width / 2, dialog.Bounds.Y + dialog.Bounds.Height / 2); }
                catch (ComputerUseRefusedException ex) { clicking = ex.Message; }
                Check("portal-window/click-refused", clicking?.Contains("permission dialogs") == true, clicking ?? "the click was sent");
            }
        }
        finally
        {
            limit.Cancel();
            try { await asked; }
            catch (Exception ex) when (ex is OperationCanceledException or PortalException) { }
            if (_plasma)
                await Permit();
        }
    }

    private async Task<(int Code, string Text)> Stop()
    {
        await Screenshot("04-sharing.png");
        return await Python("stop", _plasma ? "kde" : "gnome");
    }

    // A whole Computer Use run with a stand-in model, ended with the desktop's own control while it waits for the model.
    private async Task EndOfSharing()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var views = new FakeViews();
        string final = "", stopped = "the model was never asked";
        bool byDesktop = false;
        Task? answering = null;
        Task<(int Code, string Text)>? stopping = null;
        var agent = new ComputerUseAgent(_desktop, views, new FakeEncoder())
        {
            ModelHealth = _ => Task.FromResult(new OpenRouterModelHealth(true, 99, 99, 99, false, "TestProvider")),
            Complete = async (_, payload, _, token) =>
            {
                if (!payload.StartsWith("[COMPUTER USE GOAL]", StringComparison.Ordinal))
                    return ("no plan", "");
                // The run can end, with the session, before the program that ended it has returned: it is awaited below.
                await (stopping ??= Stop());
                await Task.Delay(TimeSpan.FromSeconds(20), token);
                return ("", "");
            },
        };
        Task run = agent.RunAsync(new ComputerUseRequestContext
        {
            Cloud = new OpenRouterChatService(), Backend = WorkplaceBackend.Cloud, ModelId = OpenRouterChatService.DefaultModelId,
            ModelLabel = "seen/model", Autopilot = true, EvidenceKey = "live-" + Guid.NewGuid().ToString("N"),
            Notice = text => output.WriteLine("notice: " + text), Started = _ => _ => { }, Finished = text => final = text,
        }, "@ComputerUse type hi in the harness window", stop.Cancel, stop.Token);
        if (!_plasma)
            answering = Python("dialog", "accept", Out!);
        await run;
        if (answering != null)
            await answering;
        if (stopping != null)
        {
            var (code, text) = await stopping;
            stopped = $"exit {code}: {text}";
            byDesktop = code == 0;
        }
        Line("INFO", "end/desktop-control", stopped);
        Line("INFO", "end/lost-because", _desktop.LostBecause ?? "the session was not lost");
        Check("end/run-stops-with-the-reason", byDesktop && final.Contains("ended on the desktop") && stop.IsCancellationRequested,
            $"the run ended with: {final}");
        Check("end/nothing-after", _desktop.Grab(new Area(0, 0, 200, 200)) == null && !_desktop.TypeCharacter('x') && _desktop.Refusal(pointer: false) != null,
            _desktop.Refusal(pointer: false) ?? "input is still possible");
    }

    private static (int Count, int X, int Y) Colour(Picture picture, int red, int green, int blue)
    {
        long sumX = 0, sumY = 0;
        int count = 0;
        for (int at = 0; at < picture.Width * picture.Height; at++)
        {
            if (Math.Abs(picture.Bgra[at * 4 + 2] - red) <= 8 && Math.Abs(picture.Bgra[at * 4 + 1] - green) <= 8 && Math.Abs(picture.Bgra[at * 4] - blue) <= 8)
            {
                count++;
                sumX += at % picture.Width;
                sumY += at / picture.Width;
            }
        }
        return count == 0 ? (0, 0, 0) : (count, (int)(sumX / count), (int)(sumY / count));
    }
}
