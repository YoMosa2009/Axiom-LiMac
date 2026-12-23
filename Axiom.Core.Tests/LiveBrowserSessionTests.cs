using Axiom.Core.ComputerUse;
using Axiom.Core.Tests;
using Xunit;

public class LiveBrowserSessionTests
{
    private static ScreenControl Control(string role, string name, string id, bool inPage = true)
        => new(role, name, new Area(10, 10, 100, 20)) { Id = id, InDocument = inPage, Editable = role == "Edit", Enabled = true, Showing = true };

    private static FakeDesktop Page(bool onlyTyping = false)
    {
        var desktop = new FakeDesktop { OnlyTyping = onlyTyping };
        desktop.Open.Add(FakeDesktop.Window(1, "firefox", "Shop - Mozilla Firefox", 100));
        desktop.ControlsNow.AddRange(
        [
            Control("Edit", "Address and search bar", "bar", inPage: false) with { Value = "https://shop.example/" },
            Control("Document", "Shop", "doc", inPage: false),
            Control("Button", "Next page", "next"),
            Control("Edit", "Search", "search"),
            Control("Button", "Reload", "reload", inPage: false),
        ]);
        return desktop;
    }

    private static Func<string, CancellationToken, Task<bool>> Says(bool yes) => (_, _) => Task.FromResult(yes);

    private static ScreenControl PasswordField => Control("Edit", "Password", "secret") with { Password = true };

    private static async Task<string> Look(FakeDesktop desktop)
        => (await new LiveBrowserSession(desktop).InspectAsync(TestContext.Current.CancellationToken)).ToObservation();

    [Theory]
    [InlineData("nothing", "could not be told")]
    [InlineData("polkit-gnome-authentication-agent-1", "system window")]
    [InlineData("gnome-shell", "system window")]
    [InlineData("i3lock", "system window")]
    [InlineData("", "could not be identified")]
    public async Task NothingIsReadBehindASystemWindowOrWhereTheFrontIsUnknown(string front, string why)
    {
        FakeDesktop desktop = Page();
        desktop.Front = () => front == "nothing" ? null : FakeDesktop.Window(9, front, "", 900);
        string output = await Look(desktop);
        Assert.Contains(why, output);
        Assert.DoesNotContain("Next page", output);
    }

    [Fact]
    public async Task ASignInPageIsNeitherReadNorUsed()
    {
        FakeDesktop withField = Page();
        withField.ControlsNow.Add(PasswordField);
        Assert.Contains("sign-in page", await Look(withField));

        FakeDesktop ownBox = Page(); // The browser's own box for a protected site, outside the page.
        ownBox.ControlsNow.Add(PasswordField with { InDocument = false });
        Assert.Contains("sign-in page", await Look(ownBox));

        FakeDesktop firstStep = Page();
        firstStep.Open[0] = FakeDesktop.Window(1, "firefox", "Sign in - Accounts - Mozilla Firefox", 100);
        Assert.Contains("sign-in page", await Look(firstStep));
    }

    [Fact]
    public async Task APageWhoseAddressCannotBeReadIsLeftAlone()
    {
        FakeDesktop desktop = Page();
        desktop.ControlsNow.RemoveAll(control => control.Id == "bar");
        Assert.Contains("address of the page could not be read", await Look(desktop));
    }

    [Theory]
    [InlineData("password")]
    [InlineData("front")]
    [InlineData("address")]
    public async Task WhatChangesWhileTheUserIsAskedStopsTheAction(string change)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        FakeDesktop desktop = Page();
        var session = new LiveBrowserSession(desktop);
        await session.InspectAsync(token);

        var result = await session.ActAsync("click", "b1", "", (_, _) =>
        {
            if (change == "password")
                desktop.ControlsNow.Add(PasswordField);
            else if (change == "front")
                desktop.Front = () => null;
            else
                desktop.ControlsNow[0] = desktop.ControlsNow[0] with { Value = "https://elsewhere.example/" };
            return Task.FromResult(true);
        }, token);

        Assert.False(result.Succeeded);
        Assert.Empty(desktop.Sent);
    }

    [Fact]
    public async Task OnWaylandTheBrowserIsOutOfReachWithoutAGrantedSession()
    {
        var desktop = new Axiom.Core.ComputerUse.Wayland.WaylandDesktop("unix:path=/nonexistent", TestSetup.NewFolder(), "GNOME", new Axiom.Core.Platform.MemorySecretStore("test"),
            (_, _) => throw new InvalidOperationException());
        var seen = await new LiveBrowserSession(desktop).InspectAsync(TestContext.Current.CancellationToken);
        Assert.False(seen.Succeeded);
        Assert.Contains("@ComputerUse session", seen.Error);
    }

    [Fact]
    public async Task OnlyControlsOfThePageAreOfferedAndNeverAPasswordField()
    {
        var session = new LiveBrowserSession(Page());
        var seen = await session.InspectAsync(TestContext.Current.CancellationToken);

        Assert.Contains("b1 [click] Next page", seen.Output);
        Assert.Contains("b2 [field] Search", seen.Output);
        Assert.DoesNotContain("Password", seen.Output);
        Assert.DoesNotContain("Reload", seen.Output);
    }

    [Fact]
    public async Task NothingIsDoneWithoutApprovalOrOnAChangedPage()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        FakeDesktop desktop = Page();
        var session = new LiveBrowserSession(desktop);

        await session.InspectAsync(token);
        await session.ActAsync("click", "b1", "", Says(false), token);
        Assert.Empty(desktop.Sent);

        await session.ActAsync("fill", "b2", "two\nlines", Says(true), token);
        await session.ActAsync("click", "b9", "", Says(true), token);
        Assert.Empty(desktop.Sent);

        desktop.ControlsNow[1] = desktop.ControlsNow[1] with { Id = "another page" };
        await session.ActAsync("click", "b1", "", Says(true), token);
        Assert.Empty(desktop.Sent);
    }

    [Fact]
    public async Task AnApprovedActionUsesTheControlOnce()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        FakeDesktop desktop = Page();
        var session = new LiveBrowserSession(desktop);
        await session.InspectAsync(token);

        await session.ActAsync("fill", "b2", "shoes", Says(true), token);
        await session.ActAsync("click", "b1", "", Says(true), token); // Needs a new look first.

        Assert.Equal(["set Search=shoes"], desktop.Sent);
    }

    [Fact]
    public async Task ABrowserThatLetsNobodySetAFieldGetsTheTextTypedIntoIt()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        FakeDesktop desktop = Page(onlyTyping: true);
        int field = desktop.ControlsNow.FindIndex(control => control.Id == "search");
        desktop.TakesFocus = control =>
        {
            Assert.Equal("search", control.Id);
            desktop.ControlsNow[field] = desktop.ControlsNow[field] with { Focused = true };
            return true;
        };
        desktop.Typed = () => desktop.ControlsNow[field] = desktop.ControlsNow[field] with { Value = string.Concat(desktop.Sent.Where(s => s.StartsWith("char ")).Select(s => s[5..])) };
        var session = new LiveBrowserSession(desktop);
        await session.InspectAsync(token);
        Assert.True((await session.ActAsync("fill", "b2", "shø", Says(true), token)).Succeeded);
        Assert.Equal("shø", desktop.ControlsNow[field].Value);
    }

    [Theory]
    [InlineData(false)] // It says that it cannot have the keyboard.
    [InlineData(true)]  // It says yes, but the keyboard stays elsewhere, such as in the address bar.
    public async Task NothingIsTypedUnlessThatFieldHasTheKeyboard(bool saysYes)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        FakeDesktop desktop = Page(onlyTyping: true);
        desktop.TakesFocus = _ => saysYes;
        var session = new LiveBrowserSession(desktop);
        await session.InspectAsync(token);
        Assert.Contains("nothing was typed", (await session.ActAsync("fill", "b2", "shoes", Says(true), token)).ToObservation());
        Assert.Empty(desktop.Sent);
    }

    [Fact]
    public async Task ABrowserThatShowsNothingMustBeOpenedAgain()
    {
        FakeDesktop desktop = Page();
        desktop.ControlsNow.Clear();
        Assert.Contains("open it again", await Look(desktop));
    }

    [Fact]
    public async Task ALongTextIsPreparedInPortions()
    {
        var desktop = new FakeDesktop { Portion = 2 };
        desktop.Open.Add(FakeDesktop.Editor);
        await new DesktopInput(desktop).TypeAsync("abcde", TestContext.Current.CancellationToken);
        Assert.Equal(["prepare abcde", "char a", "char b", "prepare cde", "char c", "char d", "prepare e", "char e"], desktop.Sent);
    }

    [Fact]
    public void GuidesMarkEveryHundredPixels()
    {
        CoordinateGuides.Layout layout = CoordinateGuides.For(1280, 800);

        Assert.Equal(100, layout.Columns[0]);
        Assert.Equal(1200, layout.Columns[^1]);
        Assert.Equal(720, layout.LineBottom);
        Assert.Contains(layout.Labels, label => label.Text == "x=1279");
    }
}
