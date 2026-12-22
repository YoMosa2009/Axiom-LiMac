using Axiom.Core.ComputerUse;
using Xunit;

public class LiveBrowserSessionTests
{
    private static ScreenControl Control(string role, string name, string id, bool inPage = true)
        => new(role, name, new Area(10, 10, 100, 20)) { Id = id, InDocument = inPage, Editable = role == "Edit", Enabled = true, Showing = true };

    private static FakeDesktop Page()
    {
        var desktop = new FakeDesktop();
        desktop.Open.Add(FakeDesktop.Window(1, "firefox", "Shop - Mozilla Firefox", 100));
        desktop.ControlsNow.AddRange(
        [
            Control("Document", "Shop", "doc", inPage: false),
            Control("Button", "Next page", "next"),
            Control("Edit", "Search", "search"),
            Control("Edit", "Password", "secret") with { Password = true },
            Control("Button", "Reload", "reload", inPage: false),
        ]);
        return desktop;
    }

    private static Func<string, CancellationToken, Task<bool>> Says(bool yes) => (_, _) => Task.FromResult(yes);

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

        desktop.ControlsNow[0] = desktop.ControlsNow[0] with { Id = "another page" };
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
    public void GuidesMarkEveryHundredPixels()
    {
        CoordinateGuides.Layout layout = CoordinateGuides.For(1280, 800);

        Assert.Equal(100, layout.Columns[0]);
        Assert.Equal(1200, layout.Columns[^1]);
        Assert.Equal(720, layout.LineBottom);
        Assert.Contains(layout.Labels, label => label.Text == "x=1279");
    }
}
