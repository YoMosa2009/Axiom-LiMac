using System.Buffers.Binary;
using Axiom.Core.ComputerUse;
using Axiom.Core.ComputerUse.Wayland;
using Axiom.Core.ComputerUse.X11;
using Axiom.Core.Platform;
using Axiom.Core.Tests;
using Axiom.Core.Workplace;
using Malx_AI;
using Malx_AI.ComputerUse;
using Xunit;

/// <summary>What of the Wayland code needs no bus.</summary>
public class WaylandFormatTests
{
    private static byte[] Words(params uint[] words) => words.SelectMany(BitConverter.GetBytes).ToArray();
    private static uint Word(byte[] bytes, int at) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at));

    [Fact]
    public void TheVideoOfferIsAWellFormedFormatObject()
    {
        byte[] offer = SpaPod.VideoOffer();
        Assert.Equal(offer.Length - 8, (int)Word(offer, 0));
        Assert.Equal((15u, 0x40003u, 3u), (Word(offer, 4), Word(offer, 8), Word(offer, 12))); // Object, Format, EnumFormat
        // First property: mediaType, an Id of value video, padded to 8 bytes.
        Assert.Equal([1u, 0u, 4u, 3u, 2u, 0u], Enumerable.Range(0, 6).Select(i => Word(offer, 16 + i * 4)));
        // The defaults of the choices are read back.
        Assert.Equal((SpaPod.BgrX, 1920, 1080), SpaPod.ReadFormat(offer));
    }

    [Fact]
    public void TheNegotiatedFormatIsReadAndNonsenseIsNot()
    {
        byte[] body = Words(0x40003, 4,
            0x20001, 0, 4, 3, SpaPod.RgbA, 0,
            0x20003, 0, 8, 10, 1280, 720);
        byte[] pod = [.. Words((uint)body.Length, 15), .. body];
        Assert.Equal((SpaPod.RgbA, 1280, 720), SpaPod.ReadFormat(pod));
        Assert.Null(SpaPod.ReadFormat(pod.AsSpan(0, pod.Length - 8)));
        Assert.Null(SpaPod.ReadFormat(Words(8, 4, 1, 0)));
        Assert.Null(SpaPod.ReadFormat(SpaPod.MemoryBuffers()));
        byte[] buffers = SpaPod.MemoryBuffers();
        Assert.Equal((0x40004u, 5u, 6u), (Word(buffers, 8), Word(buffers, 12), Word(buffers, 16)));
        Assert.Equal(6u, Word(buffers, 48)); // MemPtr and MemFd only
    }

    [Fact]
    public void FramesBecomeBlueGreenRed()
    {
        byte[] rgba = [1, 2, 3, 0, 9, 9, 9, 9, 4, 5, 6, 0, 9, 9, 9, 9]; // one pixel wide, two rows, with padding
        var target = new byte[8];
        Assert.True(SpaPod.CopyFrame(SpaPod.RgbA, rgba, 8, 1, 2, target));
        Assert.Equal([3, 2, 1, 255, 6, 5, 4, 255], target);
        Assert.False(SpaPod.CopyFrame(SpaPod.RgbA, rgba.AsSpan(0, 8), 8, 1, 2, target));
        Assert.False(SpaPod.CopyFrame(99, rgba, 8, 1, 2, target));
    }

    [Fact]
    public void AScaledScreenIsBroughtToTheCompositorsUnits()
    {
        // A screen of 2x1 units that renders 4x2 pixels, placed right of another one.
        var pixels = new byte[4 * 2 * 4];
        for (int i = 0; i < 8; i++)
            pixels[i * 4] = (byte)(i + 1);
        var target = new byte[4 * 1 * 4];
        WaylandDesktop.Paste(new Picture(4, 2, pixels), new Area(2, 0, 2, 1), target, new Area(0, 0, 4, 1));
        Assert.Equal([0, 0, 1, 3], Enumerable.Range(0, 4).Select(i => (int)target[i * 4]));
    }

    [Fact]
    public async Task ThePermissionIsOffByDefaultAndCanBeForgotten()
    {
        string folder = TestSetup.NewFolder();
        var secrets = new MemorySecretStore("Test.");
        var permission = new WaylandPermission(folder, secrets);
        permission.Keep("token-1");
        Assert.False(permission.IsRemembered);

        permission.Remember = true;
        permission.Keep("token-2");
        Assert.True(permission.IsRemembered);
        // The token skips a safety question: it is in the key store and in no file.
        Assert.Equal("token-2", secrets.Load(WaylandPermission.SecretName));
        Assert.DoesNotContain(Directory.GetFiles(folder), file => File.ReadAllText(file).Contains("token-2"));
        Assert.Equal("token-2", permission.Take());
        Assert.Null(permission.Take()); // It works once.

        permission.Keep("token-3");
        permission.Forget();
        Assert.False(permission.IsRemembered);
        await permission.Forgotten;
        Assert.Null(secrets.Load(WaylandPermission.SecretName));
        permission.Keep("token-4");
        permission.Remember = false;
        Assert.False(permission.IsRemembered);
        await permission.Forgotten;
        Assert.Null(secrets.Load(WaylandPermission.SecretName));
    }
}

/// <summary>Which window gets the keys on a desktop that only AT-SPI describes; no bus is needed to decide it.</summary>
public class WaylandFrontWindowTests
{
    private const int Editor = 4_200_001, Other = 4_200_002, Shell = 4_200_003;

    private static AtSpi.TopLevel Window(string app, int process, string title, bool active) => new(app + title, app, title, process, active, true);

    /// <param name="below">The programs in which something inside a window has the focus; a value of null: no answer.</param>
    private static string? Front(Dictionary<int, bool?> below, bool? overview = false, bool locked = false, string shell = "gnome-shell",
        bool editorActive = true, bool otherActive = false)
    {
        var windows = new AtSpiWindows(
            () => [Window("gedit", Editor, "Notes", editorActive), Window("files", Other, "Home", otherActive), Window(shell, Shell, "Main stage", false)],
            // The shell's own window (GNOME's stage) always says it has the focus.
            (process, belowWindows) => below.TryGetValue(process, out bool? answer) ? answer : process == Shell && !belowWindows,
            () => locked, () => overview);
        return windows.Front()?.Title;
    }

    [Fact]
    public void GnomesFocusedStageLeavesTheKeyboardWithTheActiveWindow()
        => Assert.Equal("Notes", Front(new() { [Editor] = true }));

    [Fact]
    public void AnOpenOverviewIsTheShells()
        => Assert.Equal("Main stage", Front(new() { [Editor] = true }, overview: true));

    [Fact]
    public void ARunDialogSearchBoxOrMenuIsTheShells()
        => Assert.Equal("Main stage", Front(new() { [Editor] = true, [Shell] = true }));

    [Fact]
    public void WhatCannotBeToldIsNobodys()
    {
        Assert.Null(Front(new() { [Editor] = true }, overview: null));
        Assert.Null(Front(new() { [Editor] = true, [Shell] = null }));
        Assert.Null(Front(new() { [Editor] = null }));
        Assert.Null(Front(new() { [Editor] = false })); // Says it is active, but nothing in it has the keyboard.
        Assert.Null(Front(new() { [Editor] = true }, editorActive: false));
        Assert.Null(Front(new() { [Editor] = true, [Other] = true }, otherActive: true));
    }

    [Fact]
    public void ALockedScreenIsNobodys()
        => Assert.Null(Front(new() { [Editor] = true }, locked: true));

    [Fact]
    public void OtherShellsAreReadAsBefore()
        => Assert.Equal("Main stage", Front(new() { [Editor] = true }, shell: "plasmashell"));

    [Fact]
    public void ARefusedRemoteControlNamesGnomesSwitch()
    {
        Assert.Contains("Allow Remote Interaction", WaylandDesktop.NotAllowed("ubuntu:GNOME"));
        Assert.DoesNotContain("Allow Remote Interaction", WaylandDesktop.NotAllowed("KDE"));
        Assert.Contains("not allowed", WaylandDesktop.NotAllowed("KDE"));
    }
}

/// <summary>A Wayland desktop against a fake portal, accessibility bus and KWin on a private dbus-daemon.</summary>
[Collection("computer use")]
public class WaylandTests : IDisposable
{
    // The stand-in services live in this process and answer from the pool, while the code under test blocks pool threads
    // to wait for them; a small machine starts new ones too slowly for the time limits.
    static WaylandTests()
    {
        ThreadPool.GetMinThreads(out int workers, out int io);
        ThreadPool.SetMinThreads(Math.Max(workers, 32), io);
    }

    private const int Editor = 4_100_001, Terminal = 4_100_002, Shell = 4_100_003;

    private readonly PrivateBus? _bus = PrivateBus.Start();
    private readonly string _folder = TestSetup.NewFolder();
    private readonly List<IDisposable> _fakes = [];
    private readonly List<FakeFrames> _frames = [];
    private FakePortal _portal = null!;
    private FakeAccessibility _accessibility = null!;
    private WaylandDesktop _desktop = null!;

    public void Dispose()
    {
        _desktop?.Finish();
        foreach (IDisposable fake in _fakes)
            fake.Dispose();
        _bus?.Dispose();
    }

    private void Start(string desktop = "GNOME", bool portal = true, FakeKWin.Window[]? kwin = null)
    {
        Assert.SkipWhen(_bus == null, "Needs Linux with dbus-daemon.");
        if (portal)
            _fakes.Add(_portal = new FakePortal(_bus!));
        _fakes.Add(_accessibility = new FakeAccessibility(_bus!));
        if (kwin != null)
        {
            var fake = new FakeKWin(_bus!);
            fake.Windows.AddRange(kwin);
            _fakes.Add(fake);
        }
        _desktop = new WaylandDesktop(_bus!.Address, _folder, desktop, new MemorySecretStore("Test."), (handle, _) =>
        {
            handle.Dispose();
            var frames = new FakeFrames(800, 600);
            _frames.Add(frames);
            return frames;
        })
        { ProcessOf = _accessibility.ProcessOf, FirstFrame = TimeSpan.FromSeconds(2) };
    }

    private Task<string?> Prepare() => _desktop.PrepareAsync(CancellationToken.None);

    private DesktopInput Input => new(_desktop);

    private async Task WaitFor(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++)
            await Task.Delay(25);
        Assert.True(condition());
    }

    [Fact]
    public async Task TheCallsComeInOrderAndNothingIsSentOrReadBeforeTheDialogIsAccepted()
    {
        Start();
        _accessibility.Add("gedit", Editor, "Notes", active: true);
        Assert.Empty(_desktop.Windows());
        Assert.Null(_desktop.FrontWindow());
        Assert.Null(_desktop.Grab(new Area(0, 0, 10, 10)));
        Assert.False(_desktop.Key("enter", true));
        Assert.False(_desktop.TypeCharacter('a'));
        Assert.NotNull(_desktop.Prepare());
        Assert.Empty(_portal.All);

        Assert.Null(await Prepare());

        Assert.Equal(["CreateSession", "SelectDevices", "SelectSources", "Start", "OpenPipeWireRemote"], _portal.All.Where(c => !c.StartsWith("Register", StringComparison.Ordinal)));
        Assert.Equal(3u, _portal.Options["SelectDevices"]["types"].GetUInt32());
        Assert.False(_portal.Options["SelectDevices"].ContainsKey("persist_mode"));
        Assert.False(_portal.Options["SelectSources"].ContainsKey("persist_mode"));
        Assert.Equal(1u, _portal.Options["SelectSources"]["types"].GetUInt32());
        Assert.Equal(1u, _portal.Options["SelectSources"]["cursor_mode"].GetUInt32());
        Assert.Equal(800, _desktop.Grab(new Area(0, 0, 800, 600))!.Width);
        Assert.Null(_desktop.Prepare());

        _desktop.Finish();
        Assert.Contains("Session.Close", _portal.All);
        Assert.True(_frames.Single().Disposed);
        Assert.Null(_desktop.Grab(new Area(0, 0, 10, 10)));
        Assert.Null(_desktop.LostReason);
    }

    [Fact]
    public async Task ADeclinedDialogSendsNothing()
    {
        Start();
        _portal.Answer = 1;
        string? why = await Prepare();

        Assert.True(why!.Contains("declined"), why);
        Assert.DoesNotContain("OpenPipeWireRemote", _portal.All);
        Assert.Contains("Session.Close", _portal.All);
        Assert.Throws<ComputerUseRefusedException>(() => Input.Press("Enter"));
        Assert.Empty(_portal.Sent);
        Assert.Empty(_frames);
    }

    [Fact]
    public async Task StopWhileTheDialogIsOpenClosesIt()
    {
        Start();
        _portal.Answer = null;
        using var stop = new CancellationTokenSource();
        Task<string?> preparing = _desktop.PrepareAsync(stop.Token);
        await WaitFor(() => _portal.All.Contains("Start"));
        stop.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preparing);
        Assert.Contains("Request.Close", _portal.All);
        Assert.Contains("Session.Close", _portal.All);
        Assert.Null(_desktop.Grab(new Area(0, 0, 10, 10)));
    }

    [Fact]
    public async Task EndingTheSharingFromTheDesktopStopsEverything()
    {
        Start();
        _accessibility.Add("gedit", Editor, "Notes", active: true);
        Assert.Null(await Prepare());
        Input.Press("Enter");
        int sent = _portal.Sent.Count;

        _portal.EndSharing();
        await WaitFor(() => _desktop.Lost.IsCancellationRequested);

        Assert.Contains("ended on the desktop", _desktop.LostReason);
        Assert.Contains("ended on the desktop", Assert.Throws<ComputerUseRefusedException>(() => Input.Press("Enter")).Message);
        Assert.False(_desktop.TypeCharacter('a'));
        Assert.Null(_desktop.Grab(new Area(0, 0, 10, 10)));
        Assert.Equal(sent, _portal.Sent.Count);
    }

    [Theory]
    [InlineData("GNOME", "xdg-desktop-portal-gnome")]
    [InlineData("sway", "xdg-desktop-portal-wlr")]
    [InlineData("Hyprland", "no remote control")]
    public async Task AMissingPortalIsNamedForTheDesktop(string desktop, string expected)
    {
        Start(desktop);
        _portal.RemoteDesktop = 0;
        string? why = await Prepare();

        Assert.Contains(desktop, why);
        Assert.Contains("remote control", why);
        Assert.Contains(expected, why);
        Assert.DoesNotContain("CreateSession", _portal.All);
    }

    [Fact]
    public async Task NoPortalAtAllIsSaid()
    {
        Start("KDE", portal: false);
        Assert.Contains("xdg-desktop-portal", await Prepare());
    }

    [Fact]
    public async Task APointerOnlyPortalWithoutWindowPositionsIsNotEvenAsked()
    {
        Start("sway");
        _portal.Available = 2;
        Assert.Contains("keyboard", await Prepare());
        Assert.DoesNotContain("CreateSession", _portal.All);
    }

    [Fact]
    public async Task RemoteControlUntickedInTheDialogEndsTheSession()
    {
        Start();
        _portal.Granted = 0;
        Assert.Contains("not allowed", await Prepare());
        Assert.Contains("Session.Close", _portal.All);
        Assert.DoesNotContain("OpenPipeWireRemote", _portal.All);
    }

    [Fact]
    public async Task ARememberedPermissionIsKeptOnlyWhenTurnedOn()
    {
        Start();
        _portal.Token = "first";
        _desktop.Permission.Remember = true;
        Assert.Null(await Prepare());
        Assert.Equal(2u, _portal.Options["SelectDevices"]["persist_mode"].GetUInt32());
        Assert.False(_portal.Options["SelectDevices"].ContainsKey("restore_token"));
        Assert.True(_desktop.Permission.IsRemembered);

        _portal.Token = "second";
        Assert.Null(await Prepare());
        Assert.Equal("first", _portal.Options["SelectDevices"]["restore_token"].GetString());

        _desktop.Permission.Forget();
        _portal.Token = null;
        Assert.Null(await Prepare());
        Assert.False(_portal.Options["SelectDevices"].ContainsKey("restore_token"));
        Assert.False(_desktop.Permission.IsRemembered);
    }

    [Fact]
    public async Task OnGnomeKeysGoToTheActiveWindowAndClicksAreRefused()
    {
        Start();
        _accessibility.Add("gedit", Editor, "Notes", active: true);
        _accessibility.Add("xterm", Terminal, "shell", active: false);
        Assert.Null(await Prepare());

        Assert.Equal("Notes", _desktop.FrontWindow()!.Title);
        await Input.TypeAsync("aé€", default);
        Assert.Equal(
        [
            "NotifyKeyboardKeysym 97 1", "NotifyKeyboardKeysym 97 0", "NotifyKeyboardKeysym 233 1", "NotifyKeyboardKeysym 233 0",
            $"NotifyKeyboardKeysym {0x010020AC} 1", $"NotifyKeyboardKeysym {0x010020AC} 0",
        ], _portal.Sent);

        int sent = _portal.Sent.Count;
        Assert.Contains("where windows are", Assert.Throws<ComputerUseRefusedException>(() => Input.Click(10, 10)).Message);
        Assert.Throws<ComputerUseRefusedException>(() => Input.Scroll(0, -1));
        await Assert.ThrowsAsync<ComputerUseRefusedException>(() => Input.DragAsync([(1, 1), (50, 50)], null, default));
        Assert.False(_desktop.MoveCursor(10, 10));
        Assert.Throws<ComputerUseRefusedException>(() => Input.Press("Ctrl+Alt+T"));
        Assert.Equal(sent, _portal.Sent.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABrowserThatHidesItsControlsIsAskedForThem(bool wasOn)
    {
        Start();
        _accessibility.SwitchedOn = wasOn;
        (FakeAccessibility.Node window, FakeAccessibility.Node field) = _accessibility.Add("chromium", Editor, "Notes", active: true);
        (field.Name, window.Asleep) = ("City", true);
        Assert.Null(await Prepare());

        Assert.Equal(["City"], _desktop.Controls(_desktop.FrontWindow()!).Select(control => control.Name));
        Assert.True(_accessibility.SwitchedOn);
        AccessibilitySwitch.AtExit();
        Assert.Equal(wasOn, _accessibility.SwitchedOn); // Somebody else's setting stays.
    }

    [Fact]
    public async Task OnGnomeAControlIsPressedByNameAndOnlyThatOne()
    {
        Start();
        const ulong Usable = FakeAccessibility.Showing | FakeAccessibility.Sensitive;
        (FakeAccessibility.Node window, FakeAccessibility.Node field) = _accessibility.Add("gedit", Editor, "Notes", active: true);
        (field.Name, field.States) = ("Text", field.States | FakeAccessibility.Sensitive);
        var save = new FakeAccessibility.Node("Save", 43, Usable) { Actions = ["menu.popup", "click"] };
        var odd = new FakeAccessibility.Node("Odd", 43, Usable) { Actions = ["clipboard.paste"] };
        var grey = new FakeAccessibility.Node("Grey", 43, FakeAccessibility.Showing) { Actions = ["click"] };
        var nameless = new FakeAccessibility.Node("Nameless", 43, Usable) { Actions = ["", ""] }; // Chromium's.
        window.Children.AddRange([save, odd, grey, nameless]);
        Assert.Null(await Prepare());

        Assert.True(_desktop.PressesByName);
        DesktopWindow front = _desktop.FrontWindow()!;
        IReadOnlyList<ScreenControl> controls = _desktop.Controls(front);
        Assert.Equal(["Nameless", "Odd", "Save", "Text"], ControlCatalog.NamedTargets(controls).Select(target => target.Name).Order());
        ScreenControl Control(string name) => controls.First(control => control.Name == name);
        string Refused(string name) => Assert.Throws<ComputerUseRefusedException>(() => Input.Press(front, Control(name))).Message;

        Input.Press(front, Control("Save"));
        Input.Press(front, Control("Text"));
        Assert.Equal(["click"], save.Done);
        Assert.Equal(["focus"], field.Done);
        Input.Press(front, Control("Nameless"));
        Assert.Equal([""], nameless.Done);
        Assert.Contains("cannot be pressed", Refused("Odd"));
        Assert.Contains("changed or is gone", Refused("Grey"));
        save.Name = "Delete everything"; // The program put another button in the same place.
        Assert.Contains("changed or is gone", Refused("Save"));
        (save.Name, save.Role) = ("Save", 37);
        Assert.Contains("changed or is gone", Refused("Save"));
        Assert.Equal((1, 0, 0), (save.Done.Count, odd.Done.Count, grey.Done.Count));
        Assert.Empty(_portal.Sent);

        save.Role = 43;
        _desktop.Finish();
        Assert.Throws<ComputerUseRefusedException>(() => Input.Press(front, Control("Save")));
        Assert.NotNull(_desktop.PressByName(Control("Save")));
        Assert.Single(save.Done);
    }

    [Fact]
    public async Task OnGnomeWhatTheLayoutLacksIsNamedAndNotSent()
    {
        Start();
        _accessibility.Add("gedit", Editor, "Notes", active: true);
        Assert.Null(await Prepare());
        _desktop.Keymap = () => new GnomeKeymap(12, 14, (key, layout, level) => key == 12 && layout == 0 && level == 0 ? (uint)'e' : 0, keysym => keysym);

        string refusal = _desktop.TypingRefusal("e\u00e9\u00bde")!;
        Assert.Contains("U+00E9", refusal);
        Assert.Contains("U+00BD", refusal);
        Assert.DoesNotContain("U+0065", refusal);
        var thrown = Assert.Throws<ComputerUseRefusedException>(() => _desktop.TypeCharacter(0xe9));
        Assert.Contains("U+00E9", thrown.Message);
        Assert.Empty(_portal.Sent);
    }

    [Theory]
    [InlineData("terminal")]
    [InlineData("password")]
    [InlineData("two active")]
    [InlineData("shell")]
    [InlineData("none")]
    public async Task OnGnomeNothingIsTypedWhereItMustNot(string situation)
    {
        Start();
        switch (situation)
        {
            case "terminal":
                _accessibility.Add("xterm", Terminal, "shell", active: true);
                break;
            case "password":
                _accessibility.Add("gedit", Editor, "Notes", active: true, fieldRole: 40);
                break;
            case "two active":
                _accessibility.Add("gedit", Editor, "Notes", active: true);
                _accessibility.Add("xterm", Terminal, "shell", active: true);
                break;
            case "shell": // The shell's own dialog: the window below still says it is active.
                _accessibility.Add("gedit", Editor, "Notes", active: true);
                (_, FakeAccessibility.Node field) = _accessibility.Add("gnome-shell", Shell, "", active: false, fieldRole: 40);
                field.States |= FakeAccessibility.Focused;
                break;
            default: // A program without accessibility has the keyboard.
                _accessibility.Add("gedit", Editor, "Notes", active: false);
                break;
        }
        Assert.Null(await Prepare());

        await Assert.ThrowsAsync<ComputerUseRefusedException>(() => Input.TypeAsync("secret", default));
        Assert.Throws<ComputerUseRefusedException>(() => Input.Press("Enter"));
        Assert.Empty(_portal.Sent);
    }

    [Fact]
    public async Task OnGnomeTheStageHavingTheFocusIsNotTheShellHavingTheKeyboard()
    {
        Start();
        var shell = new FakeGnomeShell(_bus!);
        _fakes.Add(shell);
        _accessibility.Add("gedit", Editor, "Notes", active: true);
        (FakeAccessibility.Node stage, _) = _accessibility.Add("gnome-shell", Shell, "Main stage", active: false);
        stage.States |= FakeAccessibility.Focused; // As GNOME says whenever nothing inside the shell has the focus.
        Assert.Null(await Prepare());

        Assert.Equal("Notes", _desktop.FrontWindow()!.Title);
        await Input.TypeAsync("a", default);
        Assert.Equal(2, _portal.Sent.Count);

        shell.OverviewActive = true;
        await Assert.ThrowsAsync<ComputerUseRefusedException>(() => Input.TypeAsync("b", default));
        Assert.Equal(2, _portal.Sent.Count);
    }

    // The parts of the shell's tree as GNOME 48 to 50 have them.
    private FakeGnomeShell Stage(params (string Name, Area Place)[] windows)
    {
        var shell = new FakeGnomeShell(_bus!);
        _fakes.Add(shell);
        (FakeAccessibility.Node stage, _) = _accessibility.Add("gnome-shell", Shell, "Main stage", active: false);
        static FakeAccessibility.Node Part(string name, Area place, params FakeAccessibility.Node[] inside)
        {
            var node = new FakeAccessibility.Node(name, 39, FakeAccessibility.Showing) { Place = place };
            node.Children.AddRange(inside);
            return node;
        }
        var screen = new Area(0, 0, 800, 600);
        stage.Children.Clear();
        stage.Children.Add(Part("", screen,
            Part("Window group", screen, [Part("", screen), .. windows.Select(window => Part(window.Name, window.Place))]),
            new FakeAccessibility.Node("Overview", 39) { Place = new Area(int.MinValue, int.MinValue, 0, 0) },
            Part("", new Area(0, 0, 800, 32)),
            Part("Top window group", default)));
        return shell;
    }

    [Fact]
    public async Task OnGnomeAClickGoesOnlyIntoTheWindowInFront()
    {
        Start();
        _portal.FocusMode = "click";
        _accessibility.Add("gedit", Editor, "Notes", active: true).Window.Place = new Area(0, 0, 400, 300);
        _accessibility.Add("files", Terminal, "Home", active: false).Window.Place = new Area(0, 0, 500, 400);
        FakeGnomeShell shell = Stage(("Wayland window", new Area(50, 50, 500, 400)), ("Wayland window", new Area(200, 200, 400, 300)));
        Assert.Null(await Prepare());
        Assert.Null(_desktop.Refusal(pointer: true));

        Input.Click(400, 350);
        Assert.Equal(["NotifyPointerMotionAbsolute 42 400 350", "NotifyPointerMotionAbsolute 42 400 350", "NotifyPointerButton 272 1", "NotifyPointerButton 272 0"], _portal.Sent);
        foreach ((int x, int y) in new[] { (100, 100), (400, 10), (700, 550), (210, 210) }) // The other window, the bar, the desktop, the shadow over the other window.
            Assert.Contains("only the window in front", Assert.Throws<ComputerUseRefusedException>(() => Input.Click(x, y)).Message);
        Assert.Equal(4, _portal.Sent.Count);

        shell.OverviewActive = true;
        await Task.Delay(300);
        Assert.Throws<ComputerUseRefusedException>(() => Input.Click(400, 350));
        Assert.Equal(4, _portal.Sent.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOverviewOpenedByTheFirstMovementIsClosedOrStopsTheClick(bool stuck)
    {
        Start();
        _portal.FocusMode = "click";
        _accessibility.Add("gedit", Editor, "Notes", active: true).Window.Place = new Area(0, 0, 400, 300);
        FakeGnomeShell shell = Stage(("Wayland window", new Area(200, 200, 400, 300)));
        shell.Stuck = stuck;
        Assert.Null(await Prepare());
        _portal.Moved = () => { _portal.Moved = null; shell.OverviewActive = true; };

        if (stuck)
            Assert.Throws<ComputerUseRefusedException>(() => Input.Click(400, 350));
        else
            Input.Click(400, 350);
        Assert.Equal(stuck, shell.OverviewActive);
        Assert.Equal(stuck ? 0 : 2, _portal.Sent.Count(call => call.StartsWith("NotifyPointerButton", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("sloppy")]
    public async Task WhereTheWindowWithTheKeyboardMayLieBelowAnotherNothingIsClicked(string? focusMode)
    {
        Start();
        _portal.FocusMode = focusMode;
        _accessibility.Add("gedit", Editor, "Notes", active: true).Window.Place = new Area(0, 0, 400, 300);
        Stage(("Wayland window", new Area(200, 200, 400, 300)));
        Assert.Null(await Prepare());

        Assert.Contains("target_id", _desktop.Refusal(pointer: true));
        Assert.Throws<ComputerUseRefusedException>(() => Input.Click(400, 350));
        Assert.Empty(_portal.Sent);
    }

    [Fact]
    public async Task ALateEndOfAnEarlierSessionDoesNotEndTheNextOne()
    {
        Start();
        Assert.Null(await Prepare());
        string first = _portal.Session;
        _desktop.Finish();
        Assert.Null(await Prepare());
        Assert.NotEqual(first, _portal.Session);

        _portal.EndSharing(first);
        await Task.Delay(500);

        Assert.False(_desktop.Lost.IsCancellationRequested);
        Assert.Null(_desktop.Prepare());
    }

    private static FakeKWin.Window[] Plasma() =>
    [
        new("{a1}", Terminal, "konsole", "shell", 400, 0, 400, 600, false),
        new("{b2}", Editor, "kate", "Notes", 100, 100, 200, 200, true),
    ];

    [Fact]
    public async Task OnPlasmaAClickIsCheckedAgainstTheWindowUnderIt()
    {
        Start("KDE", kwin: Plasma());
        _portal.Streams = [(42, 0, 0, 500, 600), (43, 500, 0, 300, 600)];
        Assert.Null(await Prepare());

        Input.Click(150, 120);
        Assert.Equal(["NotifyPointerMotionAbsolute 42 150 120", "NotifyPointerMotionAbsolute 42 150 120", "NotifyPointerButton 272 1", "NotifyPointerButton 272 0"], _portal.Sent);

        int sent = _portal.Sent.Count;
        Assert.Contains("terminal", Assert.Throws<ComputerUseRefusedException>(() => Input.Click(600, 100)).Message);
        Assert.Throws<ComputerUseRefusedException>(() => Input.Click(50, 500)); // no window there
        Assert.Equal(sent, _portal.Sent.Count);

        // The second screen has its own stream; its coordinates begin at its corner.
        Assert.True(_desktop.MoveCursor(600, 10));
        Assert.Equal("NotifyPointerMotionAbsolute 43 100 10", _portal.Sent[^1]);
    }

    [Fact]
    public async Task OnPlasmaTheWheelFollowsTheWindowsDirections()
    {
        Start("KDE", kwin: Plasma());
        Assert.Null(await Prepare());
        Assert.True(_desktop.MoveCursor(150, 150));
        Input.Scroll(2, 3);
        Assert.Equal(["NotifyPointerAxisDiscrete 0 -3", "NotifyPointerAxisDiscrete 1 2"], _portal.Sent.TakeLast(2));
    }

    [Fact]
    public async Task ARunStopsAndSaysSoWhenTheSharingIsEnded()
    {
        Start();
        _accessibility.Add("gedit", Editor, "Notes", active: true);
        var views = new FakeViews();
        var notices = new List<string>();
        string final = "";
        using var stop = new CancellationTokenSource();
        int turns = 0;
        var agent = new ComputerUseAgent(_desktop, views, new FakeEncoder())
        {
            ModelHealth = _ => Task.FromResult(new OpenRouterModelHealth(true, 99, 99, 99, false, "TestProvider")),
            Complete = async (_, payload, _, token) =>
            {
                if (!payload.StartsWith("[COMPUTER USE GOAL]", StringComparison.Ordinal))
                    return ("no plan", "");
                turns++;
                _portal.EndSharing();
                await Task.Delay(TimeSpan.FromSeconds(20), token);
                return ("", "");
            },
        };
        await agent.RunAsync(new ComputerUseRequestContext
        {
            Cloud = new OpenRouterChatService(), Backend = WorkplaceBackend.Cloud, ModelId = OpenRouterChatService.DefaultModelId,
            ModelLabel = "seen/model", Autopilot = true, EvidenceKey = "test-" + Guid.NewGuid().ToString("N"),
            Notice = notices.Add, Started = _ => _ => { }, Finished = text => final = text,
        }, "@ComputerUse type hi in the text editor", stop.Cancel, stop.Token);

        Assert.Equal(1, turns);
        Assert.True(stop.IsCancellationRequested);
        Assert.Contains("ended on the desktop", final);
        Assert.Empty(_portal.Sent);
        Assert.True(views.Closed);
        Assert.NotNull(_desktop.Prepare()); // The session is over.
    }
}
