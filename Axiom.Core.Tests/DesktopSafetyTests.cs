using Axiom.Core.ComputerUse;
using Malx_AI.ComputerUse;
using Xunit;

public class DesktopSafetyTests
{
    private static DesktopWindow Of(string program, string title = "Window") => FakeDesktop.Window(1, program, title, 1234);

    [Theory]
    [InlineData("xterm")]
    [InlineData("gnome-terminal-server")]
    [InlineData("org.gnome.Console")]
    [InlineData("konsole")]
    [InlineData("kitty")]
    [InlineData("Terminal")]
    [InlineData("iTerm2")]
    [InlineData("xfce4-terminal")]
    [InlineData("mlterm")]
    [InlineData("cosmic-term")]
    [InlineData("zutty")]
    [InlineData("krunner")]
    [InlineData("rofi")]
    [InlineData("Spotlight")]
    [InlineData("Script Editor")]
    [InlineData("gcr-prompter")]
    [InlineData("xdg-desktop-portal-gnome")]
    [InlineData("org.freedesktop.impl.portal.desktop.kde")]
    [InlineData("polkit-gnome-authentication-agent-1")]
    [InlineData("lxqt-policykit-agent")]
    [InlineData("pinentry-gnome3")]
    [InlineData("ssh-askpass")]
    [InlineData("seahorse")]
    [InlineData("kwalletmanager5")]
    [InlineData("keepassxc")]
    [InlineData("SecurityAgent")]
    [InlineData("loginwindow")]
    [InlineData("Keychain Access")]
    [InlineData("axiom")]
    public void RefusedPrograms(string program) => Assert.NotNull(DesktopGuard.Window(Of(program)));

    [Theory]
    [InlineData("gedit")]
    [InlineData("firefox")]
    [InlineData("nautilus")]
    [InlineData("Safari")]
    [InlineData("libreoffice")]
    [InlineData("xfdesktop")]
    public void OrdinaryPrograms(string program) => Assert.Null(DesktopGuard.Window(Of(program)));

    [Fact]
    public void WhatCannotBeIdentifiedIsRefused()
    {
        Assert.NotNull(DesktopGuard.Window(null));
        Assert.NotNull(DesktopGuard.Window(new DesktopWindow(1, "Window", "", 0, default)));
        Assert.NotNull(DesktopGuard.Window(Of("gedit") with { ProcessId = Environment.ProcessId }));
        Assert.NotNull(DesktopGuard.Window(Of("gnome-shell", "Authentication Required")));
        Assert.NotNull(DesktopGuard.Window(Of("System Settings", "Privacy & Security")));
    }

    [Fact]
    public void TypingNeedsAKnownPlaceInEditorsWithTerminals()
    {
        Assert.Null(DesktopGuard.Typing(Of("gedit"), FocusKind.Unknown));
        Assert.NotNull(DesktopGuard.Typing(Of("gedit"), FocusKind.Password));
        Assert.Null(DesktopGuard.Typing(Of("gedit"), FocusKind.Password, onlyMovesFocus: true));
        Assert.NotNull(DesktopGuard.Typing(Of("kate"), FocusKind.Unknown));
        Assert.NotNull(DesktopGuard.Typing(Of("code"), FocusKind.Unknown));
        Assert.NotNull(DesktopGuard.Typing(Of("code"), FocusKind.Terminal));
        Assert.Null(DesktopGuard.Typing(Of("code"), FocusKind.Normal));
        Assert.NotNull(DesktopGuard.Typing(Of("gnome-shell"), FocusKind.Normal)); // its search starts programs
        Assert.NotNull(DesktopGuard.Typing(Of("plasmashell"), FocusKind.Unknown));
        Assert.Null(DesktopGuard.Window(Of("plasmashell"))); // clicking it is fine
    }

    [Theory]
    [InlineData("Win+R", false)]
    [InlineData("Win+E", false)]
    [InlineData("Super", false)]
    [InlineData("Alt+F2", false)]
    [InlineData("Alt+F4", false)]
    [InlineData("Ctrl+Alt+T", false)]
    [InlineData("Ctrl+Alt+Delete", false)]
    [InlineData("Ctrl+Shift+Esc", false)]
    [InlineData("Ctrl+Q", true)]
    [InlineData("Win+Space", true)]
    [InlineData("Cmd+Alt+Esc", true)]
    public void RefusedKeys(string combo, bool mac)
    {
        List<string> keys = Keys.Parse(combo);
        Assert.NotNull(DesktopGuard.Combination(mac ? Keys.ForMac(keys) : keys, mac));
    }

    [Theory]
    [InlineData("Ctrl+S", false)]
    [InlineData("Ctrl+T", false)]
    [InlineData("Alt+Tab", false)]
    [InlineData("Ctrl+Shift+T", false)]
    [InlineData("Enter", false)]
    [InlineData("Ctrl+S", true)]
    public void AllowedKeys(string combo, bool mac)
    {
        List<string> keys = Keys.Parse(combo);
        Assert.Null(DesktopGuard.Combination(mac ? Keys.ForMac(keys) : keys, mac));
    }

    [Fact]
    public async Task InputNeverReachesARefusedWindow()
    {
        var desktop = new FakeDesktop();
        desktop.Open.Add(FakeDesktop.Terminal);
        var input = new DesktopInput(desktop);

        Assert.Throws<ComputerUseRefusedException>(() => input.Click(10, 10));
        Assert.Throws<ComputerUseRefusedException>(() => input.Press("Enter"));
        Assert.Throws<ComputerUseRefusedException>(() => input.Scroll(0, -3));
        Assert.Throws<ComputerUseRefusedException>(() => input.Zoom(1));
        await Assert.ThrowsAsync<ComputerUseRefusedException>(() => input.TypeAsync("ls", default));
        await Assert.ThrowsAsync<ComputerUseRefusedException>(() => input.DragAsync([(5, 5), (60, 60)], null, default));
        Assert.Empty(desktop.Sent);
    }

    [Fact]
    public async Task ADragThatEndsOnATerminalIsNotStarted()
    {
        var desktop = new FakeDesktop { Hit = (x, _) => x < 100 ? FakeDesktop.Editor : FakeDesktop.Terminal };
        var input = new DesktopInput(desktop);
        await Assert.ThrowsAsync<ComputerUseRefusedException>(() => input.DragAsync([(10, 10), (200, 10)], null, default));
        Assert.Empty(desktop.Sent);
    }

    [Fact]
    public async Task TypingStopsWhenAnotherWindowTakesTheKeyboard()
    {
        var desktop = new FakeDesktop();
        desktop.Open.Add(FakeDesktop.Editor);
        desktop.Typed = () =>
        {
            if (desktop.Sent.Count == 2)
                desktop.Open.Insert(0, FakeDesktop.Window(5, "gcr-prompter", "Unlock keyring", 90));
        };
        await Assert.ThrowsAsync<ComputerUseRefusedException>(() => new DesktopInput(desktop).TypeAsync("secret", default));
        Assert.Equal(["char s", "char e"], desktop.Sent);
    }

    [Fact]
    public async Task APasswordFieldReachedWithTabGetsNothing()
    {
        var desktop = new FakeDesktop();
        desktop.Open.Add(FakeDesktop.Editor);
        desktop.Typed = () => { if (desktop.Sent[^1] == "char \t") desktop.FocusNow = FocusKind.Password; };
        await Assert.ThrowsAsync<ComputerUseRefusedException>(() => new DesktopInput(desktop).TypeAsync("me\tpw", default));
        Assert.DoesNotContain("char p", desktop.Sent);
    }

    [Fact]
    public void MacSendsCommandForCtrl()
    {
        var desktop = new FakeDesktop { IsMac = true };
        desktop.Open.Add(FakeDesktop.Editor);
        new DesktopInput(desktop).Press("Ctrl+T");
        Assert.Equal(["key meta down", "key t down", "key t up", "key meta up"], desktop.Sent);
    }

    [Theory]
    [InlineData("Windows Terminal")]
    [InlineData("PowerShell")]
    [InlineData("cmd")]
    [InlineData("Command Prompt")]
    [InlineData("xterm")]
    [InlineData("Run me")]
    public async Task TerminalsAreNeverOpened(string name)
    {
        var desktop = new FakeDesktop();
        desktop.Installed.Add(new InstalledApp("Run me", "", ["run-me"]) { Terminal = true });
        desktop.Installed.Add(new InstalledApp("XTerm", "", ["xterm"]));
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => new DesktopInput(desktop).OpenAsync(name, default));
        Assert.Empty(desktop.Sent);
    }

    [Fact]
    public void WindowsAppNamesFindTheirEquivalent()
    {
        InstalledApp editor = new("Text Editor", "", ["gnome-text-editor"]), files = new("Files", "", ["nautilus", "--new-window"]);
        Assert.Same(editor, AppCatalog.Find("Notepad", [files, editor]));
        Assert.Same(files, AppCatalog.Find("File Explorer", [editor, files]));
        Assert.Null(AppCatalog.Find("Photoshop", [editor, files]));
        Assert.True(ComputerUseApplicationVerification.Matches("Notepad", AppCatalog.Display("gedit") + " Untitled"));
    }

    [Fact]
    public void MenuEntries()
    {
        string folder = Directory.CreateTempSubdirectory("axiom-cu").FullName;
        try
        {
            void Entry(string file, string body) => File.WriteAllText(Path.Combine(folder, file), "[Desktop Entry]\nType=Application\n" + body);
            Entry("a.desktop", "Name=Editor\nExec=gedit --new \"%U\" \"two words\"\nCategories=Utility;\n[Desktop Action x]\nExec=other\n");
            Entry("b.desktop", "Name=Console\nExec=xfce4-terminal\nCategories=System;TerminalEmulator;\n");
            Entry("c.desktop", "Name=Script\nExec=sh -c \"do things\"\n");
            Entry("d.desktop", "Name=Hidden\nExec=x\nNoDisplay=true\n");
            var apps = Axiom.Core.ComputerUse.X11.DesktopEntries.Read([folder]).OrderBy(app => app.Name).ToList();
            Assert.Equal(["Console", "Editor", "Script"], apps.Select(app => app.Name));
            Assert.Equal(["gedit", "--new", "", "two words"], apps[1].Command);
            Assert.True(apps[0].Terminal && apps[2].Terminal && !apps[1].Terminal);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Theory]
    [InlineData("sudo apt remove everything", true)]
    [InlineData("please reboot now", true)]
    [InlineData("write a short poem", false)]
    public void UnixPhrasesAddToTheSharedGate(string text, bool ask)
    {
        var verdict = ComputerUseSafety.Evaluate(new ComputerUseAction { Type = ComputerUseActionType.Type, Text = text },
            new ComputerUseSafetyVerdict { Ok = true, Causes = "c", Effects = "e", Risk = "low" });
        Assert.Equal(ask, verdict.RequiresAsk);
    }

    [Fact]
    public void WaylandIsRecognisedAndGetsItsOwnDesktop()
    {
        static Func<string, string?> Variables(params (string Name, string Value)[] set) => name => set.FirstOrDefault(v => v.Name == name).Value;
        // XWayland sets DISPLAY too, so Wayland must win.
        Assert.True(SystemDesktop.IsWayland(Variables(("WAYLAND_DISPLAY", "wayland-0"), ("DISPLAY", ":0"))));
        Assert.True(SystemDesktop.IsWayland(Variables(("XDG_SESSION_TYPE", "wayland"), ("DISPLAY", ":0"))));
        Assert.False(SystemDesktop.IsWayland(Variables(("DISPLAY", ":0"), ("XDG_SESSION_TYPE", "x11"))));
        Assert.NotNull(SystemDesktop.LinuxRefusal(Variables()));
        Assert.Null(SystemDesktop.LinuxRefusal(Variables(("DISPLAY", ":0"), ("XDG_SESSION_TYPE", "x11"))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryWindowsSentenceOfThePromptIsReplaced(bool mac)
    {
        var capture = new ComputerUseCapture { JpegBytes = [] };
        string prompt = ComputerUseSessionController.BuildSystemPrompt(capture, ComputerUseMode.Ask)
            + ComputerUseSessionController.BuildUserPayload("goal", "", capture, null, [], new ComputerUseTaskProgress(), new ComputerUseExecutionLedger(), 1, ComputerUseMode.Ask);
        // The last pair rewrites an action result, which is not part of these two.
        foreach ((string windows, _) in PlatformPrompt.Replacements(mac).SkipLast(1))
            Assert.Contains(windows, prompt);
        Assert.Contains(PlatformPrompt.ByName.Windows, prompt);
        string here = PlatformPrompt.Adapt(prompt, mac);
        foreach (string word in new[] { "Windows", "Win+", "Edge", "Notepad" })
            Assert.DoesNotContain(word, here);
    }

    [Fact]
    public void TargetsAreNamedOrderedAndPasswordsUnread()
    {
        var screen = new Area(100, 0, 800, 600);
        var targets = ControlCatalog.Targets(
        [
            new ScreenControl("Edit", "Password", new Area(200, 100, 100, 20)) { Password = true, Value = "hunter2" },
            new ScreenControl("Button", "Signed in as Someone", new Area(200, 200, 40, 40)),
            new ScreenControl("Button", "New tab", new Area(200, 500, 40, 40)),
            new ScreenControl("Button", "Gone", new Area(200, 300, 40, 40)) { Showing = false },
        ], screen);
        Assert.Equal(["New tab", "Account", "Password"], targets.Select(t => t.Name));
        Assert.Equal("", targets[2].Value);
        Assert.Equal((120, 520), (targets[0].ImageX, targets[0].ImageY));
    }
}
